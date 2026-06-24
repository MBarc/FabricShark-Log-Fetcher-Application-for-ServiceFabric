using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LogFetcher
{
    /// <summary>
    /// This node's service identity for inter-node calls: its TLS cert from LocalMachine\My
    /// (the same one SF binds to the endpoint), matched by subject. The coordinator presents
    /// it as a client cert to peers; peers accept /internal/* only from this identity.
    /// </summary>
    public sealed class PeerIdentity
    {
        public X509Certificate2 Certificate { get; }
        public IReadOnlyCollection<string> Thumbprints { get; } // all currently-valid matches (rotation)
        public string Subject { get; }
        public bool Enabled => Certificate != null;

        public PeerIdentity(string subject)
        {
            Subject = subject ?? "";
            var thumbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            X509Certificate2 best = null;
            if (!string.IsNullOrWhiteSpace(subject))
            {
                try
                {
                    using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
                    store.Open(OpenFlags.ReadOnly);
                    var now = DateTime.Now;
                    var matches = store.Certificates
                        .Find(X509FindType.FindBySubjectName, subject, validOnly: false)
                        .OfType<X509Certificate2>()
                        .Where(c => c.NotBefore <= now && now <= c.NotAfter && c.HasPrivateKey)
                        .OrderByDescending(c => c.NotBefore)
                        .ToList();
                    foreach (var c in matches) thumbs.Add((c.Thumbprint ?? "").ToUpperInvariant());
                    best = matches.FirstOrDefault();
                }
                catch { /* no usable cert -> cross-node fan-out disabled, single-node still works */ }
            }
            Certificate = best;
            Thumbprints = thumbs;
        }

        public bool IsKnownThumbprint(string thumbprint)
            => !string.IsNullOrEmpty(thumbprint) && Thumbprints.Contains(thumbprint.ToUpperInvariant());
    }

    public sealed class PeerStartResult
    {
        public bool Ok { get; set; }
        public int ProviderCount { get; set; }
        public int PidCount { get; set; }
        public string State { get; set; }
        public string Error { get; set; }
    }

    public sealed class PeerEventsResult
    {
        public string State { get; set; }
        public long TotalCaptured { get; set; }
        public long TotalDropped { get; set; }
        public int Targets { get; set; }   // current target PID count (grows as restarts are followed)
        public List<LogEvent> Events { get; set; }
    }

    public sealed class PeerNetStatus
    {
        public string State { get; set; }
        public long FileBytes { get; set; }
        public bool PcapngReady { get; set; }
        public int FilterPorts { get; set; }
        public string Fault { get; set; }
        public long Packets { get; set; } = -1;       // live, from pktmon counters (-1 = unknown)
        public long CaptureBytes { get; set; } = -1;   // live captured bytes (-1 = unknown)
        public int ElapsedSec { get; set; }
        public int AutoStopInSec { get; set; }
    }

    public sealed class PeerFileStatus
    {
        public string State { get; set; }
        public long FileBytes { get; set; }
        public string Detail { get; set; }
        public string Fault { get; set; }
    }

    /// <summary>
    /// HTTPS client for the coordinator → peer /internal/* calls. Authenticates with this
    /// node's service cert and validates the peer by identity (same cert thumbprint / subject),
    /// because peers are addressed by node IP and their server cert won't match the hostname.
    /// </summary>
    public sealed class PeerClient
    {
        private readonly PeerIdentity _identity;
        private readonly bool _useHttp;
        private readonly HttpClient _http;
        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

        // Cross-node fan-out is possible when we have an identity cert to authenticate with, or
        // when the cluster is unsecured (plain HTTP): there is no client cert then, but the peer
        // accepts /internal/* unauthenticated, so the calls still go through.
        public bool Enabled => _identity.Enabled || _useHttp;

        public PeerClient(PeerIdentity identity, bool useHttp)
        {
            _identity = identity;
            _useHttp = useHttp;
            var handler = new HttpClientHandler
            {
                ClientCertificateOptions = ClientCertificateOption.Manual,
                ServerCertificateCustomValidationCallback = ValidateServer,
            };
            if (identity.Certificate != null) handler.ClientCertificates.Add(identity.Certificate);
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        }

        private bool ValidateServer(HttpRequestMessage _, X509Certificate2 cert, X509Chain __, SslPolicyErrors ___)
        {
            if (cert == null) return false;
            if (_identity.IsKnownThumbprint(cert.Thumbprint)) return true;
            return !string.IsNullOrEmpty(_identity.Subject) &&
                   cert.Subject.IndexOf(_identity.Subject, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public async Task<PeerStartResult> StartAsync(string baseUrl, Guid group, Uri app, string level, string type, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/capture/start";
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["group"] = group.ToString("N"),
                ["app"] = app.ToString(),
                ["level"] = level,
                ["type"] = type,
            });
            using var res = await _http.PostAsync(url, form, ct);
            res.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<PeerStartResult>(await res.Content.ReadAsStringAsync(ct), Json);
        }

        public async Task<PeerEventsResult> EventsAsync(string baseUrl, Guid group, long after, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/capture/events?group={group:N}&after={after}";
            using var res = await _http.GetAsync(url, ct);
            res.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<PeerEventsResult>(await res.Content.ReadAsStringAsync(ct), Json);
        }

        public async Task StopAsync(string baseUrl, Guid group, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/capture/stop?group={group:N}";
            using var res = await _http.PostAsync(url, null, ct);
            res.EnsureSuccessStatusCode();
        }

        // ---- network capture ----

        public async Task<PeerNetStatus> NetStartAsync(string baseUrl, Guid group, Uri app, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/net/start";
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["group"] = group.ToString("N"),
                ["app"] = app.ToString(),
            });
            using var res = await _http.PostAsync(url, form, ct);
            res.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<PeerNetStatus>(await res.Content.ReadAsStringAsync(ct), Json);
        }

        public async Task<PeerNetStatus> NetStatusAsync(string baseUrl, Guid group, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/net/status?group={group:N}";
            using var res = await _http.GetAsync(url, ct);
            res.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<PeerNetStatus>(await res.Content.ReadAsStringAsync(ct), Json);
        }

        public async Task NetStopAsync(string baseUrl, Guid group, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/net/stop?group={group:N}";
            using var res = await _http.PostAsync(url, null, ct);
            res.EnsureSuccessStatusCode();
        }

        /// <summary>
        /// Opens the peer's capture file for proxying to the browser. Caller owns the returned
        /// response and must dispose it after copying the content stream.
        /// </summary>
        public Task<HttpResponseMessage> NetDownloadAsync(string baseUrl, Guid group, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/net/download?group={group:N}";
            return _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        // ---- .etl recording ----

        public async Task<PeerFileStatus> EtlStartAsync(string baseUrl, Guid group, Uri app, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/etl/start";
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["group"] = group.ToString("N"),
                ["app"] = app.ToString(),
            });
            using var res = await _http.PostAsync(url, form, ct);
            res.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<PeerFileStatus>(await res.Content.ReadAsStringAsync(ct), Json);
        }

        public async Task<PeerFileStatus> EtlStatusAsync(string baseUrl, Guid group, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/etl/status?group={group:N}";
            using var res = await _http.GetAsync(url, ct);
            res.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<PeerFileStatus>(await res.Content.ReadAsStringAsync(ct), Json);
        }

        public async Task EtlStopAsync(string baseUrl, Guid group, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/etl/stop?group={group:N}";
            using var res = await _http.PostAsync(url, null, ct);
            res.EnsureSuccessStatusCode();
        }

        public Task<HttpResponseMessage> EtlDownloadAsync(string baseUrl, Guid group, CancellationToken ct)
        {
            var url = $"{baseUrl.TrimEnd('/')}/internal/etl/download?group={group:N}";
            return _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }
}
