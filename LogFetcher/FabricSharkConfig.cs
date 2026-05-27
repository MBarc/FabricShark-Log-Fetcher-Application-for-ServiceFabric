using System;
using System.Collections.Generic;
using System.Linq;

namespace LogFetcher
{
    /// <summary>
    /// Runtime configuration, sourced from environment variables declared in
    /// ServiceManifest.xml and overridden per-deployment via EnvironmentOverrides in
    /// ApplicationManifest.xml. We deliberately avoid a Settings.xml config package to
    /// match the house style of the sibling HealthMonitoring app.
    ///
    /// Read once at process start. A redeploy (the expected way to change these on an
    /// ad-hoc tool) restarts the process and re-reads them.
    /// </summary>
    public sealed class FabricSharkConfig
    {
        // Friendly cluster name shown in the browser tab title ("FabricShark | <name>"). Set per
        // deployment so tabs across clusters are distinguishable; falls back to the node FQDN.
        public string ClusterName { get; private set; }

        public bool RequireClientCert { get; private set; }
        public IReadOnlyCollection<string> AllowedThumbprints { get; private set; }
        public IReadOnlyCollection<string> AllowedIssuers { get; private set; }
        public int CaptureAutoStopSeconds { get; private set; }
        public int MaxBufferedEventsPerCapture { get; private set; }
        public int MaxConcurrentCaptures { get; private set; }
        public bool RedactSecrets { get; private set; }

        // How often a running log capture re-resolves the target's PIDs to follow restarts.
        // 0 disables restart-following (capture stays pinned to the PIDs present at start).
        public int RestartFollowSeconds { get; private set; }

        // Network (packet) capture via pktmon. Off-switch plus volume guards. Capture is always
        // headers-only; this is the pkt-size truncation length (128 bytes = L2-L4 headers, no
        // payload). Full-payload capture was removed: it's unreadable for TLS and risks
        // capturing cleartext secrets.
        public bool EnableNetworkCapture { get; private set; }
        public int NetworkCaptureMaxFileMB { get; private set; }
        public int NetworkHeadersOnlyBytes { get; private set; }

        // Subject (CN) of this node's TLS cert in LocalMachine\My - the same cert SF binds to
        // the endpoint. Used as the service identity for inter-node (coordinator↔peer) calls:
        // the coordinator presents it as its client cert, and peers only accept /internal/*
        // requests bearing a cert with this subject. Defaults to CertFindValue via manifest
        // override. Empty disables cross-node fan-out (single-node capture still works).
        public string PeerCertSubject { get; private set; }

        // Public URL prefix the app is reached under when behind the SF reverse proxy (e.g.
        // "/FabricShark/LogFetcher" for https://host:19081/FabricShark/LogFetcher/...). The proxy
        // strips it before forwarding, so the app sees root-relative paths inbound, but every link
        // it emits must carry it. Empty => derive from the service's own Fabric name (which is
        // exactly the proxy path); set only to override. Empty + no service name = direct access.
        public string PublicPathBase { get; private set; }

        // Identity of the SF reverse proxy, for authenticating the proxy->service hop. With
        // ForwardClientCertificate=true the proxy terminates TLS and forwards the human's cert in
        // the X-Client-Certificate header; that header is trusted ONLY when the connection presents
        // the proxy's own cert matching one of these. Thumbprint pin is strongest; the subject (CN
        // substring) match is the convenient default when the proxy cert is the cluster cert. Both
        // empty => no forwarded header is ever trusted (fail-closed behind a proxy); direct
        // connections still authenticate normally.
        public IReadOnlyCollection<string> ReverseProxyThumbprints { get; private set; }
        public string ReverseProxyCertSubject { get; private set; }

        public static FabricSharkConfig FromEnvironment()
        {
            return new FabricSharkConfig
            {
                RequireClientCert = Bool("FabricShark_RequireClientCert", true),
                AllowedThumbprints = NormalizedThumbprints(Get("FabricShark_AllowedClientCertThumbprints")),
                AllowedIssuers = SplitList(Get("FabricShark_AllowedClientCertIssuers")),
                // 10 minutes. A forgotten capture must not run an ETW session forever.
                CaptureAutoStopSeconds = Int("FabricShark_CaptureAutoStopSeconds", 600, min: 30, max: 3600),
                MaxBufferedEventsPerCapture = Int("FabricShark_MaxBufferedEventsPerCapture", 50000, min: 1000, max: 1000000),
                MaxConcurrentCaptures = Int("FabricShark_MaxConcurrentCaptures", 3, min: 1, max: 20),
                RedactSecrets = Bool("FabricShark_RedactSecrets", true),
                RestartFollowSeconds = Int("FabricShark_RestartFollowSeconds", 15, min: 0, max: 300),
                ClusterName = (Get("FabricShark_ClusterName") ?? "").Trim(),
                PeerCertSubject = (Get("FabricShark_PeerCertSubject") ?? "").Trim(),
                EnableNetworkCapture = Bool("FabricShark_EnableNetworkCapture", true),
                NetworkCaptureMaxFileMB = Int("FabricShark_NetworkCaptureMaxFileMB", 200, min: 10, max: 8192),
                NetworkHeadersOnlyBytes = Int("FabricShark_NetworkHeadersOnlyBytes", 128, min: 0, max: 65535),
                PublicPathBase = (Get("FabricShark_PublicPathBase") ?? "").Trim(),
                ReverseProxyThumbprints = NormalizedThumbprints(Get("FabricShark_ReverseProxyCertThumbprints")),
                ReverseProxyCertSubject = (Get("FabricShark_ReverseProxyCertSubject") ?? "").Trim(),
            };
        }

        private static string Get(string name) => Environment.GetEnvironmentVariable(name);

        private static bool Bool(string name, bool fallback)
            => bool.TryParse(Get(name), out var v) ? v : fallback;

        private static int Int(string name, int fallback, int min, int max)
        {
            if (!int.TryParse(Get(name), out var v)) return fallback;
            return Math.Min(max, Math.Max(min, v));
        }

        private static List<string> SplitList(string raw)
            => string.IsNullOrWhiteSpace(raw)
                ? new List<string>()
                : raw.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                     .Select(s => s.Trim())
                     .Where(s => s.Length > 0)
                     .ToList();

        // Certificate thumbprints arrive in many shapes (spaces from the cert MMC,
        // colons from OpenSSL, mixed case). Normalize to bare uppercase hex so the
        // allowlist comparison is a plain string match.
        private static List<string> NormalizedThumbprints(string raw)
            => SplitList(raw)
                .Select(t => t.Replace(":", "").Replace(" ", "").ToUpperInvariant())
                .Where(t => t.Length > 0)
                .ToList();
    }
}
