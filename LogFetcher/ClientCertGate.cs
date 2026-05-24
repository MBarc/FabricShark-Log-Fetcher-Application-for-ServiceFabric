using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;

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
    /// Note: http.sys must be willing to negotiate a client cert for GetClientCertificate()
    /// to return one. SF's EndpointBindingPolicy binds the server cert but does not enable
    /// client-cert negotiation, so on the node run once:
    ///   netsh http show sslcert ipport=0.0.0.0:8443
    ///   netsh http update sslcert ipport=0.0.0.0:8443 certhash=&lt;hash&gt; appid=&lt;guid&gt; clientcertnegotiation=enable
    /// (documented in README). Until then the gate denies with "no client certificate".
    /// </summary>
    public sealed class ClientCertGate
    {
        private readonly FabricSharkConfig _config;
        private readonly PeerIdentity _peer;

        public ClientCertGate(FabricSharkConfig config, PeerIdentity peer)
        {
            _config = config;
            _peer = peer;
        }

        /// <summary>
        /// Authorizes a coordinator to peer /internal/* call. The caller must present this
        /// node's own service cert (same thumbprint we hold). This is a separate, tighter
        /// trust path than the human allowlist; browsers can never reach /internal/*.
        /// </summary>
        public AuthResult AuthorizeInternal(HttpListenerContext context)
        {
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
            if (!_config.RequireClientCert)
                return AuthResult.Allow("anonymous (client cert not required)", "");

            if (_config.AllowedThumbprints.Count == 0 && _config.AllowedIssuers.Count == 0)
                return AuthResult.Deny("client cert required but no thumbprint/issuer allowlist configured (fail-closed)");

            X509Certificate2 cert;
            try { cert = context.Request.GetClientCertificate(); }
            catch (Exception ex) { return AuthResult.Deny("error reading client certificate: " + ex.Message); }

            if (cert == null)
                return AuthResult.Deny("no client certificate presented");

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
