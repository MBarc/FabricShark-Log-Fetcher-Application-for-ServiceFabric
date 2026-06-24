using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LogFetcher
{
    public readonly struct AuthResult
    {
        public bool Allowed { get; }
        public string Subject { get; }     // for audit logging
        public string Thumbprint { get; }
        public string Reason { get; }      // why denied (never shown to the client verbatim)

        private AuthResult(bool allowed, string subject, string thumbprint, string reason)
        {
            Allowed = allowed; Subject = subject; Thumbprint = thumbprint; Reason = reason;
        }

        public static AuthResult Allow(string subject, string thumbprint) => new AuthResult(true, subject, thumbprint, null);
        public static AuthResult Deny(string reason) => new AuthResult(false, null, null, reason);
    }

    /// <summary>
    /// mTLS gate. Browser requests must present a client certificate that is either pinned by
    /// thumbprint (explicit trust, no chain check) or issued by an allowed CA (issuer match
    /// plus a successful chain build). Fails closed: if client certs are required but no
    /// allowlist is configured, nothing is allowed in.
    ///
    /// Two transports lead to the same allowlist check (ValidateHumanCert): a direct connection
    /// (cert read off the TLS connection) and the SF reverse proxy (TLS terminates at the proxy,
    /// which forwards the human's cert in the X-Client-Certificate header). The header is honored
    /// ONLY when the connection presents the verified reverse-proxy cert (IsTrustedProxy); otherwise
    /// it is rejected as spoofing. Configure the proxy identity via FabricShark_ReverseProxyCert*
    /// and enable the proxy with ForwardClientCertificate=true.
    ///
    /// Note: http.sys must be willing to negotiate a client cert for GetClientCertificate()
    /// to return one. SF's EndpointBindingPolicy binds the server cert but does not enable
    /// client-cert negotiation, so on the node run once:
    ///   netsh http show sslcert ipport=0.0.0.0:8470
    ///   netsh http update sslcert ipport=0.0.0.0:8470 certhash=&lt;hash&gt; appid=&lt;guid&gt; clientcertnegotiation=enable
    /// (documented in README). Until then the gate denies with "no client certificate".
    /// </summary>
    public sealed class ClientCertGate
    {
        private readonly FabricSharkConfig _config;
        private readonly PeerIdentity _peer;
        // True when the dashboard endpoint is plain HTTP (unsecured-cluster deploy). There is no
        // TLS connection to read a client cert from, so neither the human allowlist nor the peer
        // identity check can run: both authorizations are open. The operator opted into this by
        // deploying with -Unsecured; it is intended only for isolated/dev clusters.
        private readonly bool _unsecuredHttp;

        public ClientCertGate(FabricSharkConfig config, PeerIdentity peer, bool unsecuredHttp)
        {
            _config = config;
            _peer = peer;
            _unsecuredHttp = unsecuredHttp;
        }

        /// <summary>
        /// Authorizes a coordinator to peer /internal/* call. The caller must present this
        /// node's own service cert (same thumbprint we hold). This is a separate, tighter
        /// trust path than the human allowlist; browsers can never reach /internal/*.
        /// </summary>
        public AuthResult AuthorizeInternal(HttpListenerContext context)
        {
            // /internal/* is strictly node-to-node. It must never arrive through the reverse proxy:
            // the proxy authenticates with the cluster cert, which (when it equals the node identity)
            // would otherwise pass the peer check and let a browser bypass the human gate. The proxy
            // stamps every forwarded request with X-Client-Certificate (ForwardClientCertificate=true,
            // empty or not); a genuine PeerClient call never sends that header.
            if (context.Request.Headers["X-Client-Certificate"] != null)
                return AuthResult.Deny("/internal/* is not reachable through the reverse proxy");

            // Unsecured HTTP: no client cert on the wire, so peers cannot prove identity. Cross-node
            // fan-out is still wanted on a dev cluster, so accept the call unauthenticated.
            if (_unsecuredHttp)
                return AuthResult.Allow("peer (unsecured HTTP cluster)", "");

            if (!_peer.Enabled)
                return AuthResult.Deny("inter-node identity cert not available (PeerCertSubject unset or no matching cert); cross-node fan-out disabled");

            X509Certificate2 cert;
            try { cert = context.Request.GetClientCertificate(); }
            catch (Exception ex) { return AuthResult.Deny("error reading peer certificate: " + ex.Message); }

            if (cert == null) return AuthResult.Deny("no peer certificate presented");

            var now = DateTime.Now;
            if (now < cert.NotBefore || now > cert.NotAfter)
                return AuthResult.Deny("peer certificate outside validity window");

            var thumb = (cert.Thumbprint ?? "").ToUpperInvariant();
            return _peer.IsKnownThumbprint(thumb)
                ? AuthResult.Allow("peer:" + cert.Subject, thumb)
                : AuthResult.Deny($"peer certificate is not this service's identity (thumbprint={thumb})");
        }

        public AuthResult Authorize(HttpListenerContext context)
        {
            // Plain HTTP has no TLS layer to carry a client cert, so the mTLS gate cannot apply -
            // the dashboard is open. (RequireClientCert is also forced false at deploy time.)
            if (_unsecuredHttp)
                return AuthResult.Allow("anonymous (unsecured HTTP cluster)", "");

            if (!_config.RequireClientCert)
                return AuthResult.Allow("anonymous (client cert not required)", "");

            if (_config.AllowedThumbprints.Count == 0 && _config.AllowedIssuers.Count == 0)
                return AuthResult.Deny("client cert required but no thumbprint/issuer allowlist configured (fail-closed)");

            X509Certificate2 connCert;
            try { connCert = context.Request.GetClientCertificate(); }
            catch (Exception ex) { return AuthResult.Deny("error reading client certificate: " + ex.Message); }

            // Behind the SF reverse proxy, TLS terminates at the proxy: the *connection* cert is the
            // proxy's own identity, and the human's cert rides in the X-Client-Certificate header
            // (base64-encoded PEM, forwarded unvalidated). A cert's public bytes aren't secret, so
            // that header is only trustworthy when the connection proves it is the reverse proxy.
            var forwarded = context.Request.Headers["X-Client-Certificate"];
            bool viaProxy = connCert != null && IsTrustedProxy(connCert);

            if (viaProxy)
            {
                if (string.IsNullOrWhiteSpace(forwarded))
                    return AuthResult.Deny("no client certificate presented (reverse proxy forwarded an empty certificate)");

                var human = ParseForwardedCert(forwarded);
                if (human == null)
                    return AuthResult.Deny("could not parse forwarded client certificate (X-Client-Certificate)");
                return ValidateHumanCert(human);
            }

            // The connection is not the verified proxy. A forwarded header here is a spoof attempt
            // (anyone with a copy of an allowlisted public cert could set it), so never honor it.
            if (!string.IsNullOrEmpty(forwarded))
                return AuthResult.Deny("X-Client-Certificate header on a non-proxy connection (rejected to prevent spoofing)");

            // Direct connection (no proxy in front): the connection cert is the human's own cert.
            if (connCert == null)
                return AuthResult.Deny("no client certificate presented");
            return ValidateHumanCert(connCert);
        }

        // Validates a human client certificate against the operator allowlist. Shared by the direct
        // path (cert read off the TLS connection) and the proxied path (cert from the forwarded
        // header) so both enforce identical rules.
        private AuthResult ValidateHumanCert(X509Certificate2 cert)
        {
            var now = DateTime.Now;
            if (now < cert.NotBefore || now > cert.NotAfter)
                return AuthResult.Deny($"client certificate outside validity window ({cert.NotBefore:u}..{cert.NotAfter:u})");

            var thumb = (cert.Thumbprint ?? "").ToUpperInvariant();

            // 1) Explicit pin by thumbprint: strongest, no chain required.
            if (_config.AllowedThumbprints.Contains(thumb))
                return AuthResult.Allow(cert.Subject, thumb);

            // 2) Issued by an allowed CA: issuer string must match AND the chain must build.
            if (_config.AllowedIssuers.Count > 0 &&
                _config.AllowedIssuers.Any(i => cert.Issuer.IndexOf(i, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                if (ChainBuilds(cert))
                    return AuthResult.Allow(cert.Subject, thumb);
                return AuthResult.Deny($"issuer matched but certificate chain did not build for {cert.Subject}");
            }

            return AuthResult.Deny($"client certificate not on allowlist (subject={cert.Subject}, thumbprint={thumb})");
        }

        // Is this connection certificate the reverse proxy we accept forwarded headers from? Pin by
        // thumbprint (strongest) or match the configured subject (CN substring). Both unset => false,
        // so a forwarded header is never trusted until the operator names the proxy cert.
        private bool IsTrustedProxy(X509Certificate2 cert)
        {
            var now = DateTime.Now;
            if (now < cert.NotBefore || now > cert.NotAfter) return false;

            var thumb = (cert.Thumbprint ?? "").ToUpperInvariant();
            if (_config.ReverseProxyThumbprints.Contains(thumb)) return true;

            return !string.IsNullOrEmpty(_config.ReverseProxyCertSubject)
                && cert.Subject.IndexOf(_config.ReverseProxyCertSubject, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // The reverse proxy forwards the client cert as a base64-encoded PEM string. Decode to the
        // PEM text and load it; fall back to treating the bytes as raw DER for robustness. Returns
        // null on any malformed input (caller denies).
        private static X509Certificate2 ParseForwardedCert(string headerValue)
        {
            try
            {
                var raw = Convert.FromBase64String(headerValue.Trim());
                var text = Encoding.ASCII.GetString(raw);
                if (text.IndexOf("BEGIN CERTIFICATE", StringComparison.Ordinal) >= 0)
                    return X509Certificate2.CreateFromPem(text);
                return X509CertificateLoader.LoadCertificate(raw);
            }
            catch { return null; }
        }

        private static bool ChainBuilds(X509Certificate2 cert)
        {
            using var chain = new X509Chain();
            // Isolated/air-gapped clusters often cannot reach a CRL/OCSP endpoint; skipping
            // revocation keeps the gate usable there. Tighten to Online if your cluster has
            // reliable revocation reachability.
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(cert);
        }
    }
}
