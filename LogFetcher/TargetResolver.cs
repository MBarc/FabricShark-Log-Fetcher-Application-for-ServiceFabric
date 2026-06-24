using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Fabric;
using System.Fabric.Health;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LogFetcher
{
    public sealed class AppInfo
    {
        public Uri ApplicationName { get; set; }
        public string TypeName { get; set; }
        public string TypeVersion { get; set; }
        public HealthState HealthState { get; set; }
    }

    public sealed class TargetProcess
    {
        public int ProcessId { get; set; }
        public string ProcessName { get; set; }
        public string CodePackageName { get; set; }
        public string ServiceManifestName { get; set; }
    }

    /// <summary>
    /// Wraps the FabricClient queries the tool needs: the application picker, the local
    /// node's target PIDs (what an ETW capture actually attaches to), and a best-effort
    /// cluster-wide replica placement so the operator can see which nodes host the app.
    ///
    /// Every query is time-bounded and failure-tolerant - a slow or partially-down cluster
    /// manager during an incident must never hang the dashboard.
    /// </summary>
    public sealed class TargetResolver
    {
        private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);
        private readonly FabricClient _fabricClient;

        public TargetResolver(FabricClient fabricClient)
        {
            _fabricClient = fabricClient;
        }

        public async Task<List<AppInfo>> GetApplicationsAsync()
        {
            try
            {
                if (_fabricClient == null) return new List<AppInfo>();
                var apps = await _fabricClient.QueryManager
                    .GetApplicationListAsync(null, QueryTimeout, CancellationToken.None);
                return apps
                    .Select(a => new AppInfo
                    {
                        ApplicationName = a.ApplicationName,
                        TypeName = a.ApplicationTypeName,
                        TypeVersion = a.ApplicationTypeVersion,
                        HealthState = a.HealthState,
                    })
                    .OrderBy(a => a.ApplicationName.ToString(), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                return new List<AppInfo>();
            }
        }

        /// <summary>
        /// The PIDs an ETW capture should attach to: every code package of the given
        /// application currently activated on <paramref name="nodeName"/>. SF exposes the
        /// host PID directly on the code package's entry point, so no guessing by name.
        /// </summary>
        public async Task<List<TargetProcess>> ResolveLocalProcessesAsync(Uri appName, string nodeName)
        {
            var result = new List<TargetProcess>();
            try
            {
                if (_fabricClient == null) return result;
                var codePackages = await _fabricClient.QueryManager
                    .GetDeployedCodePackageListAsync(nodeName, appName, null, null, QueryTimeout, CancellationToken.None);

                foreach (var cp in codePackages)
                {
                    long pid = cp.EntryPoint?.ProcessId ?? 0;
                    if (pid <= 0) continue; // not currently running (e.g. setup-only entry point)
                    result.Add(new TargetProcess
                    {
                        ProcessId = (int)pid,
                        ProcessName = SafeProcessName((int)pid),
                        CodePackageName = cp.CodePackageName,
                        ServiceManifestName = cp.ServiceManifestName,
                    });
                }
            }
            catch
            {
                // Leave whatever we collected; the UI reports an empty/partial target set.
            }
            return result;
        }

        /// <summary>
        /// TCP ports the application's replicas are bound to on <paramref name="nodeName"/>, read
        /// from their endpoint addresses. Works even for http.sys/HttpListener apps whose listening
        /// socket is owned by the System process (so PID-to-port resolution finds nothing) - that's
        /// what lets a network capture scope to the app instead of the whole node.
        /// </summary>
        public async Task<HashSet<int>> GetLocalEndpointPortsAsync(Uri appName, string nodeName)
        {
            var ports = new HashSet<int>();
            try
            {
                if (_fabricClient == null) return ports;
                var replicas = await _fabricClient.QueryManager.GetDeployedReplicaListAsync(nodeName, appName);
                foreach (var r in replicas) AddPortsFromAddress(r.Address, ports);
            }
            catch
            {
                // Best-effort; empty just means we fall back to PID-resolved listening ports.
            }
            return ports;
        }

        // Replica endpoint addresses are a JSON blob like:
        //   {"Endpoints":{"ServiceEndpoint":"https://host:443/"}}
        private static void AddPortsFromAddress(string address, HashSet<int> ports)
        {
            if (string.IsNullOrEmpty(address)) return;
            try
            {
                using var doc = JsonDocument.Parse(address);
                if (!doc.RootElement.TryGetProperty("Endpoints", out var eps)) return;
                foreach (var ep in eps.EnumerateObject())
                {
                    var v = ep.Value.ValueKind == JsonValueKind.String ? ep.Value.GetString() : null;
                    if (Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Port > 0) ports.Add(u.Port);
                }
            }
            catch { /* non-JSON or non-URI endpoint value; skip */ }
        }

        /// <summary>
        /// Best-effort map of node name -> replica count for the application, so the UI can
        /// tell the operator "this app runs on nodes X and Y; you are connected to Z".
        /// Capture itself is node-local, so this is how they know where to point.
        /// </summary>
        public async Task<Dictionary<string, int>> GetReplicaPlacementAsync(Uri appName)
        {
            var byNode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (_fabricClient == null) return byNode;
                var services = await _fabricClient.QueryManager
                    .GetServiceListAsync(appName, null, QueryTimeout, CancellationToken.None);

                foreach (var svc in services)
                {
                    var partitions = await _fabricClient.QueryManager
                        .GetPartitionListAsync(svc.ServiceName, null, QueryTimeout, CancellationToken.None);
                    foreach (var part in partitions)
                    {
                        var replicas = await _fabricClient.QueryManager
                            .GetReplicaListAsync(part.PartitionInformation.Id);
                        foreach (var r in replicas)
                        {
                            var node = r.NodeName ?? "(unknown)";
                            byNode.TryGetValue(node, out var c);
                            byNode[node] = c + 1;
                        }
                    }
                }
            }
            catch
            {
                // Partial placement is still useful; return what we gathered.
            }
            return byNode;
        }

        /// <summary>
        /// Map of node name -> FabricShark base URL (&lt;scheme&gt;://&lt;ip&gt;:port/). Because the service
        /// runs on every node with the same endpoint, the node list plus the shared port and scheme
        /// is all the coordinator needs to address a peer instance - no service-resolution dance.
        /// Scheme is "https" normally, "http" on an unsecured-cluster deploy.
        /// </summary>
        public async Task<Dictionary<string, string>> GetNodeAddressesAsync(int port, string scheme)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (_fabricClient == null) return map;
                var nodes = await _fabricClient.QueryManager
                    .GetNodeListAsync(null, QueryTimeout, CancellationToken.None);
                foreach (var n in nodes)
                {
                    if (string.IsNullOrEmpty(n.IpAddressOrFQDN)) continue;
                    map[n.NodeName] = $"{scheme}://{n.IpAddressOrFQDN}:{port}/";
                }
            }
            catch
            {
                // Best-effort; an empty/partial map degrades to fewer reachable peers.
            }
            return map;
        }

        private static string SafeProcessName(int pid)
        {
            try { return Process.GetProcessById(pid).ProcessName; }
            catch { return string.Empty; }
        }
    }
}
