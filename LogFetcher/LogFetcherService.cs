using System;
using System.Collections.Generic;
using System.Fabric;
using System.Fabric.Description;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Diagnostics.Tracing;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace LogFetcher
{
    internal sealed class LogFetcherService : StatelessService
    {
        public LogFetcherService(StatelessServiceContext context) : base(context) { }

        protected override IEnumerable<ServiceInstanceListener> CreateServiceInstanceListeners()
        {
            return new[]
            {
                new ServiceInstanceListener(
                    ctx => new HttpCommunicationListener(ctx),
                    "ServiceEndpoint")
            };
        }
    }

    /// <summary>
    /// HTTPS listener (same http.sys / EndpointBindingPolicy model as the HealthMonitoring
    /// dashboard). Owns the process-wide FabricClient, CaptureManager and PeerClient, and
    /// dispatches each request through the right mTLS gate into the Router. Browser requests
    /// use the human allowlist; coordinator→peer /internal/* requests use the node identity.
    /// </summary>
    public sealed class HttpCommunicationListener : ICommunicationListener
    {
        private readonly StatelessServiceContext _ctx;
        private readonly FabricSharkConfig _config;
        private readonly ClientCertGate _gate;
        private readonly CaptureManager _captures;
        private readonly NetworkCaptureManager _net;
        private readonly EtlCaptureManager _etl;
        private readonly FabricClient _fabricClient;
        private readonly Router _router;
        private HttpListener _http;
        private readonly string _scheme;   // "https" normally, "http" for an unsecured-cluster deploy
        private CancellationTokenSource _cts;

        public HttpCommunicationListener(StatelessServiceContext ctx)
        {
            _ctx = ctx;
            _config = FabricSharkConfig.FromEnvironment();

            var identity = new PeerIdentity(_config.PeerCertSubject);
            // Plain-HTTP (unsecured-cluster) mode is driven entirely by the SF endpoint protocol:
            // when the dashboard endpoint is declared http (Deploy-ServiceFabricApp.ps1 -Unsecured),
            // there is no TLS and no client cert on the wire, so the mTLS gate is bypassed and
            // inter-node fan-out runs unauthenticated. See ClientCertGate and PeerClient.
            _scheme = ResolveScheme();
            bool useHttp = _scheme == "http";
            _gate = new ClientCertGate(_config, identity, useHttp);
            var peer = new PeerClient(identity, useHttp);

            FabricClient fc = null;
            try { fc = new FabricClient(); }
            catch (Exception ex) { ServiceEventSource.Current.FabricClientCreationFailed(ex.Message); }
            _fabricClient = fc;

            // Browser-tab label: operator override wins, else the cluster's own name from its
            // manifest (e.g. "DevCluster"), else fall back to identifying by node.
            WebUi.ClusterName = ResolveClusterName(_config, ctx, _fabricClient);

            // URL prefix the browser reaches us under. Behind the SF reverse proxy this is the
            // service's Fabric path (fabric:/FabricShark/LogFetcher -> "/FabricShark/LogFetcher");
            // the app's emitted links carry it so they round-trip back through the proxy. Direct
            // access keeps it empty via the operator override.
            WebUi.PathBase = ResolvePathBase(_config, ctx);

            int ownPid = Environment.ProcessId;
            _captures = new CaptureManager(_config, ownPid, msg => ServiceEventSource.Current.Message(msg));
            _net = new NetworkCaptureManager(_config, _ctx.CodePackageActivationContext.WorkDirectory,
                msg => ServiceEventSource.Current.Message(msg));
            _etl = new EtlCaptureManager(_config, _ctx.CodePackageActivationContext.WorkDirectory,
                msg => ServiceEventSource.Current.Message(msg));
            _router = new Router(_ctx, _config, _captures, new TargetResolver(_fabricClient), peer, ResolvePort(), _scheme, _net, _etl);
        }

        private int ResolvePort()
        {
            try { return _ctx.CodePackageActivationContext.GetEndpoint("ServiceEndpoint").Port; }
            catch { return 8470; }
        }

        // Scheme the listener binds and the published address uses, taken from the SF endpoint
        // declaration. Https unless the package was deployed unsecured (Endpoint Protocol="http").
        private string ResolveScheme()
        {
            try
            {
                var ep = _ctx.CodePackageActivationContext.GetEndpoint("ServiceEndpoint");
                return ep.Protocol == EndpointProtocol.Https ? "https" : "http";
            }
            catch { return "https"; }
        }

        // Cluster label for the browser-tab title. Precedence: explicit FabricShark_ClusterName
        // override -> the <ClusterManifest Name="..."> from the live cluster manifest -> node FQDN
        // -> machine name. The manifest read is bounded and best-effort so it never blocks startup.
        private static string ResolveClusterName(FabricSharkConfig config, StatelessServiceContext ctx, FabricClient fc)
        {
            if (!string.IsNullOrWhiteSpace(config.ClusterName))
                return config.ClusterName.Trim();

            if (fc != null)
            {
                try
                {
                    var xml = fc.ClusterManager
                        .GetClusterManifestAsync(TimeSpan.FromSeconds(10), CancellationToken.None)
                        .GetAwaiter().GetResult();
                    var name = string.IsNullOrWhiteSpace(xml) ? null : XDocument.Parse(xml).Root?.Attribute("Name")?.Value;
                    if (!string.IsNullOrWhiteSpace(name))
                        return name.Trim();
                }
                catch (Exception ex)
                {
                    ServiceEventSource.Current.Message($"Cluster manifest name lookup failed: {ex.Message}");
                }
            }

            return ctx.NodeContext?.IPAddressOrFQDN ?? Environment.MachineName;
        }

        // The public URL prefix for emitted links. Precedence: explicit FabricShark_PublicPathBase
        // override -> the service's own Fabric name path (which is exactly the SF reverse-proxy
        // prefix, e.g. fabric:/FabricShark/LogFetcher -> "/FabricShark/LogFetcher") -> empty (direct
        // access). Normalized to a leading slash and no trailing slash; "" means "served at root".
        private static string ResolvePathBase(FabricSharkConfig config, StatelessServiceContext ctx)
        {
            var raw = !string.IsNullOrWhiteSpace(config.PublicPathBase)
                ? config.PublicPathBase
                : ctx.ServiceName?.AbsolutePath;

            raw = (raw ?? "").Trim().Trim('/');
            return raw.Length == 0 ? "" : "/" + raw;
        }

        public Task<string> OpenAsync(CancellationToken cancellationToken)
        {
            _cts = new CancellationTokenSource();
            int port = ResolvePort();
            var listenOn = $"{_scheme}://+:{port}/";
            var publish = $"{_scheme}://{_ctx.NodeContext.IPAddressOrFQDN ?? "localhost"}:{port}/";

            _http = new HttpListener();
            _http.Prefixes.Add(listenOn);
            _http.Start();
            ServiceEventSource.Current.HttpListenerStarted(publish);

            _ = Task.Run(() => AcceptLoop(_cts.Token));
            return Task.FromResult(publish);
        }

        private async Task AcceptLoop(CancellationToken token)
        {
            while (_http != null && _http.IsListening && !token.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _http.GetContextAsync(); }
                catch (ObjectDisposedException) { break; }
                catch (HttpListenerException) { break; }
                catch (Exception ex) { ServiceEventSource.Current.HttpListenerError(ex.Message); continue; }

                _ = Task.Run(() => Dispatch(context));
            }
        }

        private async Task Dispatch(HttpListenerContext context)
        {
            var path = context.Request.Url?.AbsolutePath ?? "/";
            bool internalCall = path.StartsWith("/internal/", StringComparison.OrdinalIgnoreCase);
            try
            {
                // Pick the trust path before any body is read. /internal/* must present this
                // service's own node cert; everything else uses the human client-cert allowlist.
                var auth = internalCall ? _gate.AuthorizeInternal(context) : _gate.Authorize(context);
                if (!auth.Allowed)
                {
                    ServiceEventSource.Current.AccessDenied(
                        context.Request.RemoteEndPoint?.ToString() ?? "?", path, auth.Reason ?? "");
                    await WriteHtml(context, 403, WebUi.ErrorPage("Access denied",
                        "A valid client certificate on the allowlist is required to use FabricShark."));
                    return;
                }

                await _router.RouteAsync(context, auth);
            }
            catch (Exception ex)
            {
                ServiceEventSource.Current.ServiceRequestFailed(path, ex.Message);
                try { await WriteHtml(context, 500, WebUi.ErrorPage("Request failed", "The request could not be completed. The error was logged.")); }
                catch { }
            }
        }

        internal static async Task WriteHtml(HttpListenerContext ctx, int status, string html)
        {
            var bytes = Encoding.UTF8.GetBytes(html);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        public Task CloseAsync(CancellationToken cancellationToken)
        {
            _cts?.Cancel();
            try { _http?.Stop(); } catch { }
            _captures?.Dispose();
            _net?.Dispose();
            _etl?.Dispose();
            return Task.CompletedTask;
        }

        public void Abort()
        {
            _cts?.Cancel();
            try { _http?.Stop(); } catch { }
            _captures?.Dispose();
            _net?.Dispose();
            _etl?.Dispose();
        }
    }

    /// <summary>
    /// Maps HTTP method + path to an action. A capture is identified by a cluster-wide group
    /// id; the handling instance is an ephemeral coordinator that fans the operation out to
    /// each selected node (locally for its own node, over /internal/* for peers) and merges.
    /// </summary>
    public sealed class Router
    {
        private readonly StatelessServiceContext _ctx;
        private readonly FabricSharkConfig _config;
        private readonly CaptureManager _captures;
        private readonly TargetResolver _resolver;
        private readonly PeerClient _peer;
        private readonly int _port;
        private readonly string _scheme;
        private readonly NetworkCaptureManager _net;
        private readonly EtlCaptureManager _etl;
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { WriteIndented = false };

        // Short-lived cache of node -> base URL; refreshed lazily so fan-out doesn't query the
        // cluster manager on every poll.
        private readonly object _addrLock = new object();
        private Dictionary<string, string> _addrCache;
        private DateTime _addrCacheUtc;

        public Router(StatelessServiceContext ctx, FabricSharkConfig config, CaptureManager captures,
                      TargetResolver resolver, PeerClient peer, int port, string scheme, NetworkCaptureManager net, EtlCaptureManager etl)
        {
            _ctx = ctx; _config = config; _captures = captures; _resolver = resolver; _peer = peer; _port = port; _scheme = scheme; _net = net; _etl = etl;
        }

        private string NodeName => _ctx.NodeContext.NodeName;

        public async Task RouteAsync(HttpListenerContext context, AuthResult auth)
        {
            var req = context.Request;
            var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (path.Length == 0) path = "/";
            var method = req.HttpMethod.ToUpperInvariant();

            switch (path)
            {
                case "/":
                    // Root no longer serves the page; forward to the canonical URL.
                    context.Response.Redirect(WebUi.PathBase + "/fabricshark-dashboard");
                    context.Response.Close();
                    return;
                case "/fabricshark":
                case "/fabricshark-dashboard":
                    await HttpCommunicationListener.WriteHtml(context, 200, WebUi.Home(NodeName)); return;
                case "/apps": await Apps(context); return;
                case "/api/apps": await ApiApps(context); return;
                case "/capture/new": await NewCapture(context); return;
                case "/capture/start" when method == "POST": await StartGroup(context, auth); return;
                case "/capture": await ShowGroup(context); return;
                case "/capture/events": await GroupEvents(context); return;
                case "/capture/stop" when method == "POST": await StopGroupRoute(context); return;
                case "/capture/export": await ExportGroup(context); return;
                case "/health": await Health(context); return;

                // ---- network (packet) capture ----
                case "/netcapture": await ShowNet(context); return;
                case "/netcapture/status": await NetStatus(context); return;
                case "/netcapture/stop" when method == "POST": await NetStopRoute(context); return;
                case "/netcapture/download": await NetDownload(context); return;

                // ---- .etl recording ----
                case "/etlcapture": await ShowEtl(context); return;
                case "/etlcapture/status": await EtlStatus(context); return;
                case "/etlcapture/stop" when method == "POST": await EtlStopRoute(context); return;
                case "/etlcapture/download": await EtlDownload(context); return;

                // ---- internal (coordinator -> peer); reached only via AuthorizeInternal ----
                case "/internal/capture/start" when method == "POST": await InternalStart(context); return;
                case "/internal/capture/events": await InternalEvents(context); return;
                case "/internal/capture/stop" when method == "POST": await InternalStop(context); return;
                case "/internal/net/start" when method == "POST": await InternalNetStart(context); return;
                case "/internal/net/status": await InternalNetStatus(context); return;
                case "/internal/net/stop" when method == "POST": await InternalNetStop(context); return;
                case "/internal/net/download": await InternalNetDownload(context); return;
                case "/internal/etl/start" when method == "POST": await InternalEtlStart(context); return;
                case "/internal/etl/status": await InternalEtlStatus(context); return;
                case "/internal/etl/stop" when method == "POST": await InternalEtlStop(context); return;
                case "/internal/etl/download": await InternalEtlDownload(context); return;

                default:
                    await HttpCommunicationListener.WriteHtml(context, 404, WebUi.ErrorPage("Not found", "No such page."));
                    return;
            }
        }

        // ---------- public pages ----------

        private async Task Apps(HttpListenerContext context)
        {
            var apps = await _resolver.GetApplicationsAsync();
            await HttpCommunicationListener.WriteHtml(context, 200, WebUi.AppsPage(apps, NodeName));
        }

        // JSON feed for the SFX-style left tree (Applications branch).
        private async Task ApiApps(HttpListenerContext context)
        {
            var apps = await _resolver.GetApplicationsAsync();
            var list = apps.Select(a =>
            {
                var name = a.ApplicationName?.ToString() ?? "";
                return new { name, shortName = name.Replace("fabric:/", "") };
            });
            await WriteJson(context, 200, list);
        }

        private async Task NewCapture(HttpListenerContext context)
        {
            var appStr = context.Request.QueryString["app"];
            if (!Uri.TryCreate(appStr, UriKind.Absolute, out var app))
            {
                await HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing or invalid application name."));
                return;
            }
            var placementTask = _resolver.GetReplicaPlacementAsync(app);
            var addrsTask = NodeAddrs();
            await Task.WhenAll(placementTask, addrsTask);
            await HttpCommunicationListener.WriteHtml(context, 200,
                WebUi.NewCapturePage(app, placementTask.Result, addrsTask.Result, NodeName, _config.EnableNetworkCapture));
        }

        private async Task StartGroup(HttpListenerContext context, AuthResult auth)
        {
            var form = await ReadFormMulti(context.Request);
            var appStr = First(form, "app");
            if (!Uri.TryCreate(appStr, UriKind.Absolute, out var app))
            {
                await HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing or invalid application name."));
                return;
            }
            var levels = ParseLevels(AllJoined(form, "level"));   // checkboxes post multiple "level" values
            var levelStr = LevelsToStr(levels);                   // canonical comma list for round-tripping
            var type = (First(form, "type") ?? "logs").ToLowerInvariant();
            var selected = (form.TryGetValue("node", out var ns) ? ns : new List<string>())
                .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (selected.Count == 0) selected.Add(NodeName); // default to the node you're on

            var group = Guid.NewGuid();
            var addrs = await NodeAddrs();
            var nodesParam = Uri.EscapeDataString(string.Join(",", selected));
            var appParam = Uri.EscapeDataString(app.ToString());

            if (type == "network")
            {
                await Task.WhenAll(selected.Select(node => NetStartOnNode(node, group, app, addrs)));
                context.Response.Redirect($"{WebUi.PathBase}/netcapture?group={group:N}&app={appParam}&nodes={nodesParam}");
                context.Response.Close();
                return;
            }

            // "logs" (real-time ETW) or "evtlog" (Windows Event Log) - both flow into the live log
            // view. Every "logs" capture also records a .etl alongside the live stream, so you can
            // always download a PerfView/WPA trace per node after stopping (no longer opt-in).
            var src = type == "evtlog" ? "evtlog" : "logs";
            bool etl = src == "logs";
            await Task.WhenAll(selected.Select(async node =>
            {
                await StartOnNode(node, group, app, levelStr, levels, addrs, auth.Subject, src);
                if (etl) await EtlStartOnNode(node, group, app, addrs);
            }));
            context.Response.Redirect($"{WebUi.PathBase}/capture?group={group:N}&app={appParam}&nodes={nodesParam}&level={Uri.EscapeDataString(levelStr)}&type={Uri.EscapeDataString(src)}&etl={(etl ? "true" : "false")}");
            context.Response.Close();
        }

        private async Task StartOnNode(string node, Guid group, Uri app, string levelStr, IReadOnlySet<TraceEventLevel> levels,
                                       Dictionary<string, string> addrs, string subject, string type)
        {
            try
            {
                if (IsSelf(node))
                {
                    if (type == "evtlog") await EvtStartLocalAsync(group, app, levels, subject);
                    else await StartLocalAsync(group, app, levels, subject);
                    return;
                }
                if (_peer.Enabled && addrs.TryGetValue(node, out var addr))
                    await _peer.StartAsync(addr, group, app, levelStr, type, CancellationToken.None);
                // else: peer unreachable / fan-out disabled - node simply shows no data.
            }
            catch (Exception ex)
            {
                ServiceEventSource.Current.Message($"start fan-out to {node} failed: {ex.Message}");
            }
        }

        private async Task<PeerStartResult> StartLocalAsync(Guid group, Uri app, IReadOnlySet<TraceEventLevel> levels, string subject)
        {
            var procs = await _resolver.ResolveLocalProcessesAsync(app, NodeName);
            var pidMap = procs.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First().ProcessName ?? "");

            // Restart-following: hand the session a way to re-resolve this app's PIDs on this
            // node, so a crash/restart mid-capture is picked up instead of going dark.
            Func<Task<IReadOnlyDictionary<int, string>>> reresolve = async () =>
            {
                var fresh = await _resolver.ResolveLocalProcessesAsync(app, NodeName);
                return fresh.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First().ProcessName ?? "");
            };

            try
            {
                var s = _captures.StartForGroup(group, app, pidMap, levels, reresolve);
                ServiceEventSource.Current.CaptureStarted(s.Id.ToString("N"), app.ToString(), pidMap.Count, subject ?? "");
                return new PeerStartResult { Ok = true, ProviderCount = s.EnabledProviderCount, PidCount = pidMap.Count, State = s.State.ToString() };
            }
            catch (UnauthorizedAccessException)
            {
                return new PeerStartResult { Ok = false, Error = "ETW session requires LocalSystem on this node" };
            }
            catch (InvalidOperationException ex)
            {
                return new PeerStartResult { Ok = false, Error = ex.Message };
            }
        }

        private async Task<PeerStartResult> EvtStartLocalAsync(Guid group, Uri app, IReadOnlySet<TraceEventLevel> levels, string subject)
        {
            // Resolve the target's process names (best-effort scoping for the Application channel).
            var procs = await _resolver.ResolveLocalProcessesAsync(app, NodeName);
            var names = procs.Select(p => p.ProcessName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            try
            {
                var s = _captures.StartForGroupEventLog(group, app, names, levels);
                ServiceEventSource.Current.CaptureStarted(s.Id.ToString("N"), app + " [eventlog]", names.Count, subject ?? "");
                return new PeerStartResult { Ok = true, ProviderCount = s.EnabledProviderCount, PidCount = names.Count, State = s.State.ToString() };
            }
            catch (InvalidOperationException ex)
            {
                return new PeerStartResult { Ok = false, Error = ex.Message };
            }
        }

        private async Task ShowGroup(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group))
            {
                await HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
                return;
            }
            Uri.TryCreate(req.QueryString["app"], UriKind.Absolute, out var app);
            var nodes = SplitCsv(req.QueryString["nodes"]);
            if (nodes.Count == 0) nodes.Add(NodeName);
            var level = req.QueryString["level"] ?? "Critical,Error,Warning,Informational";
            var type = req.QueryString["type"] ?? "logs";
            bool etl = string.Equals(req.QueryString["etl"], "true", StringComparison.OrdinalIgnoreCase);
            await HttpCommunicationListener.WriteHtml(context, 200,
                WebUi.CapturePage(group, app, nodes, NodeName, _config.CaptureAutoStopSeconds, level, type, etl));
        }

        private sealed class NodeSlice
        {
            public string Node; public bool Self; public bool Reachable = true;
            public string State = "Unknown"; public long Captured; public long Dropped; public int Targets;
            public string Error; public List<LogEvent> Events = new();
        }

        private async Task<List<NodeSlice>> CollectSlices(Guid group, List<string> nodes, Dictionary<string, long> cursors)
        {
            var addrs = await NodeAddrs();
            var tasks = nodes.Select(async node =>
            {
                long after = cursors.TryGetValue(node, out var c) ? c : 0;
                try
                {
                    if (IsSelf(node))
                    {
                        var s = _captures.GetByGroup(group);
                        if (s == null) return new NodeSlice { Node = node, Self = true, State = "NotStarted" };
                        var evs = s.Snapshot(after);
                        foreach (var e in evs) e.Node = node;
                        return new NodeSlice { Node = node, Self = true, State = s.State.ToString(), Captured = s.TotalCaptured, Dropped = s.TotalDropped, Targets = s.TargetPids.Count, Events = evs };
                    }
                    if (!_peer.Enabled || !addrs.TryGetValue(node, out var addr))
                        return new NodeSlice { Node = node, Reachable = false, State = _peer.Enabled ? "NoAddress" : "FanOutDisabled" };
                    var r = await _peer.EventsAsync(addr, group, after, CancellationToken.None);
                    var pe = r.Events ?? new List<LogEvent>();
                    foreach (var e in pe) e.Node = node;
                    return new NodeSlice { Node = node, State = r.State, Captured = r.TotalCaptured, Dropped = r.TotalDropped, Targets = r.Targets, Events = pe };
                }
                catch (Exception ex)
                {
                    return new NodeSlice { Node = node, Reachable = false, State = "Error", Error = ex.Message };
                }
            });
            return (await Task.WhenAll(tasks)).ToList();
        }

        private async Task GroupEvents(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group)) { await WriteJson(context, 400, new { error = "bad group" }); return; }
            var nodes = SplitCsv(req.QueryString["nodes"]);
            if (nodes.Count == 0) nodes.Add(NodeName);
            var cursors = ParseCursors(req.QueryString["cursor"]);

            var slices = await CollectSlices(group, nodes, cursors);
            var merged = slices.SelectMany(s => s.Events)
                .OrderBy(e => e.TimeStampUtc).ThenBy(e => e.Node).ThenBy(e => e.Seq).ToList();

            await WriteJson(context, 200, new
            {
                state = slices.Any(s => s.State == "Running") ? "Running" : "Stopped",
                perNode = slices.Select(s => new { node = s.Node, state = s.State, captured = s.Captured, dropped = s.Dropped, targets = s.Targets, reachable = s.Reachable, self = s.Self, error = s.Error }),
                events = merged,
            });
        }

        private async Task StopGroupRoute(HttpListenerContext context)
        {
            var form = await ReadFormMulti(context.Request);
            var groupStr = First(form, "group") ?? context.Request.QueryString["group"];
            var nodes = SplitCsv(First(form, "nodes") ?? context.Request.QueryString["nodes"]);
            var appStr = First(form, "app") ?? context.Request.QueryString["app"];
            var levelStr = First(form, "level") ?? context.Request.QueryString["level"] ?? "Critical,Error,Warning,Informational";
            var type = First(form, "type") ?? context.Request.QueryString["type"] ?? "logs";
            bool etl = string.Equals(First(form, "etl") ?? context.Request.QueryString["etl"], "true", StringComparison.OrdinalIgnoreCase);
            if (Guid.TryParse(groupStr, out var group))
            {
                var addrs = await NodeAddrs();
                await Task.WhenAll(nodes.Select(async node =>
                {
                    try
                    {
                        if (IsSelf(node))
                        {
                            _captures.StopGroup(group);
                            if (etl) _etl.StopGroup(group); // finalize the .etl alongside the live session
                            ServiceEventSource.Current.CaptureStopped(group.ToString("N"));
                        }
                        else if (_peer.Enabled && addrs.TryGetValue(node, out var addr))
                        {
                            await _peer.StopAsync(addr, group, CancellationToken.None);
                            if (etl) await _peer.EtlStopAsync(addr, group, CancellationToken.None);
                        }
                    }
                    catch (Exception ex) { ServiceEventSource.Current.Message($"stop fan-out to {node} failed: {ex.Message}"); }
                }));
            }
            context.Response.Redirect($"{WebUi.PathBase}/capture?group={group:N}&app={Uri.EscapeDataString(appStr ?? "")}&nodes={Uri.EscapeDataString(string.Join(",", nodes))}&level={Uri.EscapeDataString(levelStr)}&type={Uri.EscapeDataString(type)}&etl={(etl ? "true" : "false")}");
            context.Response.Close();
        }

        private async Task ExportGroup(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group))
            {
                await HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
                return;
            }
            var nodes = SplitCsv(req.QueryString["nodes"]);
            if (nodes.Count == 0) nodes.Add(NodeName);

            // Full snapshot from every node (after = 0), merged by time.
            var slices = await CollectSlices(group, nodes, new Dictionary<string, long>());
            var merged = slices.SelectMany(s => s.Events)
                .OrderBy(e => e.TimeStampUtc).ThenBy(e => e.Node).ThenBy(e => e.Seq).ToList();

            var fmt = (req.QueryString["format"] ?? "txt").ToLowerInvariant();
            string body, contentType, ext;
            switch (fmt)
            {
                case "json": body = LogEvent.ToJson(merged); contentType = "application/json"; ext = "json"; break;
                case "csv": body = LogEvent.ToCsv(merged); contentType = "text/csv"; ext = "csv"; break;
                default: body = string.Join("\n", merged.Select(e => e.ToTextLine())); contentType = "text/plain"; ext = "txt"; break;
            }

            Uri.TryCreate(req.QueryString["app"], UriKind.Absolute, out var app);
            var appShort = app?.ToString().Replace("fabric:/", "").Replace('/', '-') ?? "capture";
            var safe = new string(appShort.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            var fileName = $"fabricshark-{safe}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.{ext}";

            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = 200;
            context.Response.ContentType = contentType + "; charset=utf-8";
            context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{fileName}\"");
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            context.Response.OutputStream.Close();
        }

        private async Task Health(HttpListenerContext context)
        {
            await WriteJson(context, 200, new
            {
                status = "healthy",
                product = WebUi.ProductName,
                node = NodeName,
                activeCaptures = _captures.ListActive().Count(s => s.State == CaptureState.Running),
                requireClientCert = _config.RequireClientCert,
                crossNodeEnabled = _peer.Enabled,
                timestampUtc = DateTime.UtcNow.ToString("o"),
            });
        }

        // ---------- network (packet) capture ----------

        private sealed class NetSlice { public string Node; public PeerNetStatus Status; public bool Reachable = true; public bool Self; }

        private Task ShowNet(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group))
                return HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
            Uri.TryCreate(req.QueryString["app"], UriKind.Absolute, out var app);
            var nodes = SplitCsv(req.QueryString["nodes"]);
            if (nodes.Count == 0) nodes.Add(NodeName);
            return HttpCommunicationListener.WriteHtml(context, 200,
                WebUi.NetCapturePage(group, app, nodes, NodeName, _config.CaptureAutoStopSeconds));
        }

        private async Task NetStartOnNode(string node, Guid group, Uri app, Dictionary<string, string> addrs)
        {
            try
            {
                if (IsSelf(node)) { await NetStartLocalAsync(group, app); return; }
                if (_peer.Enabled && addrs.TryGetValue(node, out var addr))
                    await _peer.NetStartAsync(addr, group, app, CancellationToken.None);
            }
            catch (Exception ex) { ServiceEventSource.Current.Message($"net start fan-out to {node} failed: {ex.Message}"); }
        }

        private async Task<PeerNetStatus> NetStartLocalAsync(Guid group, Uri app)
        {
            var procs = await _resolver.ResolveLocalProcessesAsync(app, NodeName);
            var pids = new HashSet<int>(procs.Select(p => p.ProcessId));
            // Scope pktmon to the app's ports:
            //  1. PID-owned listening ports (direct-socket apps),
            //  2. declared/bound endpoint ports from deployed replicas (covers http.sys apps whose
            //     listen socket is owned by the System process), and
            //  3. the remote ports of the app's outbound connections - its dependency services.
            var listening = new HashSet<int>(LocalPorts.ListeningTcpPortsForPids(pids));
            var ports = new HashSet<int>(listening);
            foreach (var p in await _resolver.GetLocalEndpointPortsAsync(app, NodeName)) ports.Add(p);
            foreach (var p in LocalPorts.OutboundTcpPortsForPids(pids, listening)) ports.Add(p);
            try
            {
                _net.StartForGroup(group, app, NodeName, ports);
                ServiceEventSource.Current.CaptureStarted(group.ToString("N"), app + " [network]", ports.Count, "");
                return LocalNetStatus(group);
            }
            catch (InvalidOperationException ex) { return new PeerNetStatus { State = "Faulted", Fault = ex.Message }; }
            catch (UnauthorizedAccessException) { return new PeerNetStatus { State = "Faulted", Fault = "pktmon requires LocalSystem on this node" }; }
        }

        private PeerNetStatus LocalNetStatus(Guid group)
        {
            var s = _net.GetByGroup(group);
            if (s == null) return new PeerNetStatus { State = "NotStarted" };
            int elapsed = s.StartedUtc == default ? 0 : (int)Math.Max(0, (DateTime.UtcNow - s.StartedUtc).TotalSeconds);
            var (pk, by) = s.ReadCounters();
            return new PeerNetStatus
            {
                State = s.State.ToString(),
                FileBytes = s.FileSizeBytes(),
                PcapngReady = s.PcapngReady,
                FilterPorts = s.FilterPorts.Count,
                Fault = s.FaultMessage,
                Packets = pk,
                CaptureBytes = by,
                ElapsedSec = elapsed,
                AutoStopInSec = s.State == CaptureState.Running ? Math.Max(0, _config.CaptureAutoStopSeconds - elapsed) : 0,
            };
        }

        private async Task NetStatus(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group)) { await WriteJson(context, 400, new { error = "bad group" }); return; }
            var nodes = SplitCsv(req.QueryString["nodes"]);
            if (nodes.Count == 0) nodes.Add(NodeName);
            var addrs = await NodeAddrs();

            var tasks = nodes.Select(async node =>
            {
                try
                {
                    if (IsSelf(node)) return new NetSlice { Node = node, Self = true, Status = LocalNetStatus(group) };
                    if (!_peer.Enabled || !addrs.TryGetValue(node, out var addr))
                        return new NetSlice { Node = node, Reachable = false, Status = new PeerNetStatus { State = _peer.Enabled ? "NoAddress" : "FanOutDisabled" } };
                    var r = await _peer.NetStatusAsync(addr, group, CancellationToken.None);
                    return new NetSlice { Node = node, Status = r };
                }
                catch (Exception ex) { return new NetSlice { Node = node, Reachable = false, Status = new PeerNetStatus { State = "Error", Fault = ex.Message } }; }
            });
            var slices = await Task.WhenAll(tasks);

            await WriteJson(context, 200, new
            {
                state = slices.Any(s => s.Status.State == "Running") ? "Running" : "Stopped",
                perNode = slices.Select(s => new
                {
                    node = s.Node, state = s.Status.State, fileBytes = s.Status.FileBytes,
                    pcapngReady = s.Status.PcapngReady, filterPorts = s.Status.FilterPorts,
                    packets = s.Status.Packets, captureBytes = s.Status.CaptureBytes,
                    elapsedSec = s.Status.ElapsedSec, autoStopInSec = s.Status.AutoStopInSec,
                    fault = s.Status.Fault, reachable = s.Reachable, self = s.Self,
                }),
            });
        }

        private async Task NetStopRoute(HttpListenerContext context)
        {
            var form = await ReadFormMulti(context.Request);
            var groupStr = First(form, "group") ?? context.Request.QueryString["group"];
            var nodes = SplitCsv(First(form, "nodes") ?? context.Request.QueryString["nodes"]);
            var appStr = First(form, "app") ?? context.Request.QueryString["app"];
            if (Guid.TryParse(groupStr, out var group))
            {
                var addrs = await NodeAddrs();
                await Task.WhenAll(nodes.Select(async node =>
                {
                    try
                    {
                        if (IsSelf(node)) { _net.StopGroup(group); ServiceEventSource.Current.CaptureStopped(group.ToString("N")); }
                        else if (_peer.Enabled && addrs.TryGetValue(node, out var addr)) await _peer.NetStopAsync(addr, group, CancellationToken.None);
                    }
                    catch (Exception ex) { ServiceEventSource.Current.Message($"net stop fan-out to {node} failed: {ex.Message}"); }
                }));
            }
            context.Response.Redirect($"{WebUi.PathBase}/netcapture?group={group:N}&app={Uri.EscapeDataString(appStr ?? "")}&nodes={Uri.EscapeDataString(string.Join(",", nodes))}");
            context.Response.Close();
        }

        private async Task NetDownload(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group))
            {
                await HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
                return;
            }
            var node = req.QueryString["node"] ?? NodeName;
            if (IsSelf(node)) { await ServeLocalNetFile(context, group); return; }

            var addrs = await NodeAddrs();
            if (!_peer.Enabled || !addrs.TryGetValue(node, out var addr))
            {
                await HttpCommunicationListener.WriteHtml(context, 502, WebUi.ErrorPage("Unavailable", "That node is unreachable for download."));
                return;
            }
            try
            {
                using var resp = await _peer.NetDownloadAsync(addr, group, CancellationToken.None);
                if (!resp.IsSuccessStatusCode)
                {
                    await HttpCommunicationListener.WriteHtml(context, 502, WebUi.ErrorPage("Unavailable", "The node returned no capture file."));
                    return;
                }
                context.Response.StatusCode = 200;
                context.Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
                var cd = resp.Content.Headers.ContentDisposition?.ToString();
                if (!string.IsNullOrEmpty(cd)) context.Response.AddHeader("Content-Disposition", cd);
                if (resp.Content.Headers.ContentLength is long len) context.Response.ContentLength64 = len;
                await resp.Content.CopyToAsync(context.Response.OutputStream);
                context.Response.OutputStream.Close();
            }
            catch (Exception ex)
            {
                ServiceEventSource.Current.Message($"net download proxy to {node} failed: {ex.Message}");
                try { await HttpCommunicationListener.WriteHtml(context, 502, WebUi.ErrorPage("Download failed", "Could not fetch the capture file from that node.")); } catch { }
            }
        }

        private async Task ServeLocalNetFile(HttpListenerContext context, Guid group)
        {
            var s = _net.GetByGroup(group);
            if (s == null)
            {
                await HttpCommunicationListener.WriteHtml(context, 404, WebUi.ErrorPage("Not found", "No network capture for that group on this node."));
                return;
            }
            if (s.State == CaptureState.Running)
            {
                await HttpCommunicationListener.WriteHtml(context, 409, WebUi.ErrorPage("Still running", "Stop the capture before downloading."));
                return;
            }
            var (path, name) = s.DownloadFile();
            if (!File.Exists(path))
            {
                await HttpCommunicationListener.WriteHtml(context, 404, WebUi.ErrorPage("Not found", "The capture file is missing or empty."));
                return;
            }
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/octet-stream";
            context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{name}\"");
            using var fs = File.OpenRead(path);
            context.Response.ContentLength64 = fs.Length;
            await fs.CopyToAsync(context.Response.OutputStream);
            context.Response.OutputStream.Close();
        }

        // ---------- .etl recording ----------

        private sealed class FileSlice { public string Node; public PeerFileStatus Status; public bool Reachable = true; public bool Self; }

        private Task ShowEtl(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group))
                return HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
            Uri.TryCreate(req.QueryString["app"], UriKind.Absolute, out var app);
            var nodes = SplitCsv(req.QueryString["nodes"]);
            if (nodes.Count == 0) nodes.Add(NodeName);
            return HttpCommunicationListener.WriteHtml(context, 200,
                WebUi.EtlCapturePage(group, app, nodes, NodeName, _config.CaptureAutoStopSeconds));
        }

        private async Task EtlStartOnNode(string node, Guid group, Uri app, Dictionary<string, string> addrs)
        {
            try
            {
                if (IsSelf(node)) { await EtlStartLocalAsync(group, app); return; }
                if (_peer.Enabled && addrs.TryGetValue(node, out var addr))
                    await _peer.EtlStartAsync(addr, group, app, CancellationToken.None);
            }
            catch (Exception ex) { ServiceEventSource.Current.Message($"etl start fan-out to {node} failed: {ex.Message}"); }
        }

        private async Task<PeerFileStatus> EtlStartLocalAsync(Guid group, Uri app)
        {
            var procs = await _resolver.ResolveLocalProcessesAsync(app, NodeName);
            var pids = new HashSet<int>(procs.Select(p => p.ProcessId));
            try
            {
                _etl.StartForGroup(group, app, NodeName, pids);
                ServiceEventSource.Current.CaptureStarted(group.ToString("N"), app + " [etl]", pids.Count, "");
                return LocalEtlStatus(group);
            }
            catch (InvalidOperationException ex) { return new PeerFileStatus { State = "Faulted", Fault = ex.Message }; }
            catch (UnauthorizedAccessException) { return new PeerFileStatus { State = "Faulted", Fault = "ETW session requires LocalSystem on this node" }; }
        }

        private PeerFileStatus LocalEtlStatus(Guid group)
        {
            var s = _etl.GetByGroup(group);
            if (s == null) return new PeerFileStatus { State = "NotStarted" };
            return new PeerFileStatus
            {
                State = s.State.ToString(),
                FileBytes = s.FileSizeBytes(),
                Detail = s.EnabledProviderCount + " provider(s)",
                Fault = s.FaultMessage,
            };
        }

        private async Task EtlStatus(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group)) { await WriteJson(context, 400, new { error = "bad group" }); return; }
            var nodes = SplitCsv(req.QueryString["nodes"]);
            if (nodes.Count == 0) nodes.Add(NodeName);
            var addrs = await NodeAddrs();

            var tasks = nodes.Select(async node =>
            {
                try
                {
                    if (IsSelf(node)) return new FileSlice { Node = node, Self = true, Status = LocalEtlStatus(group) };
                    if (!_peer.Enabled || !addrs.TryGetValue(node, out var addr))
                        return new FileSlice { Node = node, Reachable = false, Status = new PeerFileStatus { State = _peer.Enabled ? "NoAddress" : "FanOutDisabled" } };
                    var r = await _peer.EtlStatusAsync(addr, group, CancellationToken.None);
                    return new FileSlice { Node = node, Status = r };
                }
                catch (Exception ex) { return new FileSlice { Node = node, Reachable = false, Status = new PeerFileStatus { State = "Error", Fault = ex.Message } }; }
            });
            var slices = await Task.WhenAll(tasks);

            await WriteJson(context, 200, new
            {
                state = slices.Any(s => s.Status.State == "Running") ? "Running" : "Stopped",
                perNode = slices.Select(s => new
                {
                    node = s.Node, state = s.Status.State, fileBytes = s.Status.FileBytes,
                    detail = s.Status.Detail, ext = "etl", fault = s.Status.Fault, reachable = s.Reachable, self = s.Self,
                }),
            });
        }

        private async Task EtlStopRoute(HttpListenerContext context)
        {
            var form = await ReadFormMulti(context.Request);
            var groupStr = First(form, "group") ?? context.Request.QueryString["group"];
            var nodes = SplitCsv(First(form, "nodes") ?? context.Request.QueryString["nodes"]);
            var appStr = First(form, "app") ?? context.Request.QueryString["app"];
            if (Guid.TryParse(groupStr, out var group))
            {
                var addrs = await NodeAddrs();
                await Task.WhenAll(nodes.Select(async node =>
                {
                    try
                    {
                        if (IsSelf(node)) { _etl.StopGroup(group); ServiceEventSource.Current.CaptureStopped(group.ToString("N")); }
                        else if (_peer.Enabled && addrs.TryGetValue(node, out var addr)) await _peer.EtlStopAsync(addr, group, CancellationToken.None);
                    }
                    catch (Exception ex) { ServiceEventSource.Current.Message($"etl stop fan-out to {node} failed: {ex.Message}"); }
                }));
            }
            context.Response.Redirect($"{WebUi.PathBase}/etlcapture?group={group:N}&app={Uri.EscapeDataString(appStr ?? "")}&nodes={Uri.EscapeDataString(string.Join(",", nodes))}");
            context.Response.Close();
        }

        private async Task EtlDownload(HttpListenerContext context)
        {
            var req = context.Request;
            if (!Guid.TryParse(req.QueryString["group"], out var group))
            {
                await HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
                return;
            }
            var node = req.QueryString["node"] ?? NodeName;
            if (IsSelf(node)) { await ServeLocalEtlFile(context, group); return; }

            var addrs = await NodeAddrs();
            if (!_peer.Enabled || !addrs.TryGetValue(node, out var addr))
            {
                await HttpCommunicationListener.WriteHtml(context, 502, WebUi.ErrorPage("Unavailable", "That node is unreachable for download."));
                return;
            }
            try
            {
                using var resp = await _peer.EtlDownloadAsync(addr, group, CancellationToken.None);
                if (!resp.IsSuccessStatusCode)
                {
                    await HttpCommunicationListener.WriteHtml(context, 502, WebUi.ErrorPage("Unavailable", "The node returned no capture file."));
                    return;
                }
                context.Response.StatusCode = 200;
                context.Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
                var cd = resp.Content.Headers.ContentDisposition?.ToString();
                if (!string.IsNullOrEmpty(cd)) context.Response.AddHeader("Content-Disposition", cd);
                if (resp.Content.Headers.ContentLength is long len) context.Response.ContentLength64 = len;
                await resp.Content.CopyToAsync(context.Response.OutputStream);
                context.Response.OutputStream.Close();
            }
            catch (Exception ex)
            {
                ServiceEventSource.Current.Message($"etl download proxy to {node} failed: {ex.Message}");
                try { await HttpCommunicationListener.WriteHtml(context, 502, WebUi.ErrorPage("Download failed", "Could not fetch the capture file from that node.")); } catch { }
            }
        }

        private async Task ServeLocalEtlFile(HttpListenerContext context, Guid group)
        {
            var s = _etl.GetByGroup(group);
            if (s == null)
            {
                await HttpCommunicationListener.WriteHtml(context, 404, WebUi.ErrorPage("Not found", "No .etl capture for that group on this node."));
                return;
            }
            if (s.State == CaptureState.Running)
            {
                await HttpCommunicationListener.WriteHtml(context, 409, WebUi.ErrorPage("Still running", "Stop the capture before downloading."));
                return;
            }
            var (path, name) = s.DownloadFile();
            if (!File.Exists(path))
            {
                await HttpCommunicationListener.WriteHtml(context, 404, WebUi.ErrorPage("Not found", "The capture file is missing or empty."));
                return;
            }
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/octet-stream";
            context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{name}\"");
            using var fs = File.OpenRead(path);
            context.Response.ContentLength64 = fs.Length;
            await fs.CopyToAsync(context.Response.OutputStream);
            context.Response.OutputStream.Close();
        }

        // ---------- internal (peer-facing) ----------

        private async Task InternalStart(HttpListenerContext context)
        {
            var form = await ReadFormMulti(context.Request);
            var appStr = First(form, "app");
            if (!Guid.TryParse(First(form, "group"), out var group) || !Uri.TryCreate(appStr, UriKind.Absolute, out var app))
            {
                await WriteJson(context, 400, new PeerStartResult { Ok = false, Error = "bad group/app" });
                return;
            }
            var levels = ParseLevels(First(form, "level"));   // peer sends a single comma-joined value
            var type = (First(form, "type") ?? "logs").ToLowerInvariant();
            var result = type == "evtlog"
                ? await EvtStartLocalAsync(group, app, levels, "peer-coordinator")
                : await StartLocalAsync(group, app, levels, "peer-coordinator");
            await WriteJson(context, 200, result);
        }

        private Task InternalEvents(HttpListenerContext context)
        {
            if (!Guid.TryParse(context.Request.QueryString["group"], out var group))
                return WriteJson(context, 400, new { error = "bad group" });

            long after = 0; long.TryParse(context.Request.QueryString["after"], out after);
            var s = _captures.GetByGroup(group);
            if (s == null)
                return WriteJson(context, 200, new PeerEventsResult { State = "NotStarted", Events = new List<LogEvent>() });

            return WriteJson(context, 200, new PeerEventsResult
            {
                State = s.State.ToString(),
                TotalCaptured = s.TotalCaptured,
                TotalDropped = s.TotalDropped,
                Targets = s.TargetPids.Count,
                Events = s.Snapshot(after),
            });
        }

        private Task InternalStop(HttpListenerContext context)
        {
            if (Guid.TryParse(context.Request.QueryString["group"], out var group))
            {
                _captures.StopGroup(group);
                ServiceEventSource.Current.CaptureStopped(group.ToString("N"));
            }
            return WriteJson(context, 200, new { ok = true });
        }

        private async Task InternalNetStart(HttpListenerContext context)
        {
            var form = await ReadFormMulti(context.Request);
            if (!Guid.TryParse(First(form, "group"), out var group) || !Uri.TryCreate(First(form, "app"), UriKind.Absolute, out var app))
            {
                await WriteJson(context, 400, new PeerNetStatus { State = "Faulted", Fault = "bad group/app" });
                return;
            }
            await WriteJson(context, 200, await NetStartLocalAsync(group, app));
        }

        private Task InternalNetStatus(HttpListenerContext context)
        {
            if (!Guid.TryParse(context.Request.QueryString["group"], out var group))
                return WriteJson(context, 400, new { error = "bad group" });
            return WriteJson(context, 200, LocalNetStatus(group));
        }

        private Task InternalNetStop(HttpListenerContext context)
        {
            if (Guid.TryParse(context.Request.QueryString["group"], out var group))
            {
                _net.StopGroup(group);
                ServiceEventSource.Current.CaptureStopped(group.ToString("N"));
            }
            return WriteJson(context, 200, new { ok = true });
        }

        private Task InternalNetDownload(HttpListenerContext context)
        {
            if (!Guid.TryParse(context.Request.QueryString["group"], out var group))
                return HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
            return ServeLocalNetFile(context, group);
        }

        private async Task InternalEtlStart(HttpListenerContext context)
        {
            var form = await ReadFormMulti(context.Request);
            if (!Guid.TryParse(First(form, "group"), out var group) || !Uri.TryCreate(First(form, "app"), UriKind.Absolute, out var app))
            {
                await WriteJson(context, 400, new PeerFileStatus { State = "Faulted", Fault = "bad group/app" });
                return;
            }
            await WriteJson(context, 200, await EtlStartLocalAsync(group, app));
        }

        private Task InternalEtlStatus(HttpListenerContext context)
        {
            if (!Guid.TryParse(context.Request.QueryString["group"], out var group))
                return WriteJson(context, 400, new { error = "bad group" });
            return WriteJson(context, 200, LocalEtlStatus(group));
        }

        private Task InternalEtlStop(HttpListenerContext context)
        {
            if (Guid.TryParse(context.Request.QueryString["group"], out var group))
            {
                _etl.StopGroup(group);
                ServiceEventSource.Current.CaptureStopped(group.ToString("N"));
            }
            return WriteJson(context, 200, new { ok = true });
        }

        private Task InternalEtlDownload(HttpListenerContext context)
        {
            if (!Guid.TryParse(context.Request.QueryString["group"], out var group))
                return HttpCommunicationListener.WriteHtml(context, 400, WebUi.ErrorPage("Bad request", "Missing capture group."));
            return ServeLocalEtlFile(context, group);
        }

        // ---------- helpers ----------

        private bool IsSelf(string node) => string.Equals(node, NodeName, StringComparison.OrdinalIgnoreCase);

        private async Task<Dictionary<string, string>> NodeAddrs()
        {
            lock (_addrLock)
            {
                if (_addrCache != null && (DateTime.UtcNow - _addrCacheUtc) < TimeSpan.FromSeconds(30))
                    return _addrCache;
            }
            var fresh = await _resolver.GetNodeAddressesAsync(_port, _scheme);
            lock (_addrLock) { _addrCache = fresh; _addrCacheUtc = DateTime.UtcNow; }
            return fresh;
        }

        private static List<string> SplitCsv(string s)
            => string.IsNullOrEmpty(s)
                ? new List<string>()
                : s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

        // cursor = "node:seq,node:seq" - per-node local sequence high-water marks.
        private static Dictionary<string, long> ParseCursors(string s)
        {
            var d = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(s)) return d;
            foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                int i = part.LastIndexOf(':');
                if (i > 0 && long.TryParse(part.Substring(i + 1), out var seq))
                    d[part.Substring(0, i)] = seq;
            }
            return d;
        }

        private static string First(Dictionary<string, List<string>> form, string key)
            => form.TryGetValue(key, out var v) && v.Count > 0 ? v[0] : null;

        // Selectable severities, ordered most-severe first (used for canonical ordering).
        private static readonly TraceEventLevel[] SelectableLevels =
        {
            TraceEventLevel.Critical, TraceEventLevel.Error, TraceEventLevel.Warning,
            TraceEventLevel.Informational, TraceEventLevel.Verbose
        };

        // Parse a comma-separated list of level names into the exact set to capture. Empty/garbage
        // falls back to "everything except Verbose" so a capture is never silently empty.
        private static IReadOnlySet<TraceEventLevel> ParseLevels(string s)
        {
            var set = new HashSet<TraceEventLevel>();
            if (!string.IsNullOrWhiteSpace(s))
                foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (Enum.TryParse<TraceEventLevel>(part, true, out var l) && Array.IndexOf(SelectableLevels, l) >= 0)
                        set.Add(l);
            if (set.Count == 0)
            {
                set.Add(TraceEventLevel.Critical); set.Add(TraceEventLevel.Error);
                set.Add(TraceEventLevel.Warning); set.Add(TraceEventLevel.Informational);
            }
            return set;
        }

        // Canonical comma-joined string (severity order) for round-tripping through query/forms.
        private static string LevelsToStr(IReadOnlySet<TraceEventLevel> levels)
            => string.Join(",", SelectableLevels.Where(levels.Contains));

        // Collect ALL values for a multi-valued form key (checkboxes), joined with commas.
        private static string AllJoined(Dictionary<string, List<string>> form, string key)
            => form.TryGetValue(key, out var vs) ? string.Join(",", vs) : "";

        private static async Task WriteJson(HttpListenerContext ctx, int status, object payload)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        // Form parser that preserves repeated keys (the node checkboxes all post as "node").
        private static async Task<Dictionary<string, List<string>>> ReadFormMulti(HttpListenerRequest req)
        {
            var dict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (!req.HasEntityBody) return dict;
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                var key = Uri.UnescapeDataString(kv[0].Replace('+', ' '));
                var val = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
                if (!dict.TryGetValue(key, out var list)) { list = new List<string>(); dict[key] = list; }
                list.Add(val);
            }
            return dict;
        }
    }
}
