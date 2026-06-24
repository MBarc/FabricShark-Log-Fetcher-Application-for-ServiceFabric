# FabricShark

A **real-time log + packet tap for Service Fabric applications** - WireShark for SF, deployed ad-hoc.

When AppDev pulls you into a War Room "we just need to see the logs," your Tier 1 team
deploys FabricShark, AppDev opens the browser UI, picks the troubled application, selects which
nodes to tap, and chooses what to capture:

- **Logs (ETW)** - the app's `EventSource`/ETW events stream into the browser live, merged
  across nodes, exportable as txt/json/csv.
- **Network (packets)** - a `pktmon` capture per node, headers-only, downloadable as a
  `.pcapng` you open in Wireshark.

They reproduce the issue, you watch/collect, and when the incident is over you remove the
application from the cluster.

> ⚠️ **This tool reads other applications' logs and runs as `LocalSystem`.** It is built to be
> deployed during an incident and **removed afterward**, not left running. Treat captured
> output as confidential.

---

## How it works

Every node runs a FabricShark instance (`InstanceCount = -1`). The instance your browser lands
on becomes an **ephemeral coordinator**: it fans the capture out to each selected node and
merges the streams. There is no sticky state - a capture is identified by a cluster-wide
**group id**, and each node indexes its local session by that id, so any instance can coordinate.

```
        Browser ──HTTPS + mTLS──▶ FabricShark @ node A  (coordinator)
                                     │  resolves peer URLs from the node list
                                     ▼
                ┌────────────────────┼────────────────────┐
        local capture         POST /internal/...    POST /internal/...
        (node A)              (node B, mTLS by         (node C)
                               node identity cert)
                └────────────────────┴────────────────────┘
                     coordinator polls each node, tags by
                     node, merges by timestamp → live view / export
```

On each node the capture is WireShark-like - **capture broadly, then filter by PID**:

1. Resolve the target app's code-package PIDs on that node (`FabricClient
   .GetDeployedCodePackageListAsync` → `EntryPoint.ProcessId`).
2. Enumerate the ETW providers those PIDs registered
   (`TraceEventProviders.GetRegisteredProvidersInProcess`).
3. Open a real-time ETW session, enable them all, keep only events whose ProcessID is in the
   target set (and never FabricShark's own).

A running log capture **follows restarts**: every `RestartFollowSeconds` it re-resolves the
app's PIDs on the node, and when a restarted process appears with a new PID it adds it to the
filter and enables the providers that process registered - so a crash/restart mid-capture
doesn't silently go dark.

### What it can and cannot see

| Source | Captured? |
|---|---|
| `EventSource` / ETW (the SF default - e.g. your own `ServiceEventSource`) | ✅ natively |
| Serilog / NLog | ✅ **only if** an ETW/`EventSource` sink is enabled in the app |
| `Console` / stdout / `ILogger` console | ❌ not visible to ETW - SF redirects it to files |

Plain console/stdout is the known gap, addressed by the planned **file-tailing** path.

### Network capture (the "Shark" half)

Choosing **Network** at start runs `pktmon` (in-box on Server 2019+/Win10 1809+) on each selected
node, scoped to the target app's listening TCP ports when resolvable (otherwise the whole node,
header-truncated). Stop the capture, then download each node's file - a `.pcapng` you open in
Wireshark, or a `.etl` on hosts without pcapng conversion (Server 2022 / Win10 2004+ required).

Be aware of what packet capture is good for here:
- Most SF traffic is **TLS-encrypted** - you see connectivity reality (RSTs, retransmits, DNS
  failures, TLS handshake aborts, latency), **not** decrypted payloads.
- Packets are far more sensitive than logs and **cannot be redacted**, so capture is always
  **headers-only** (truncated to L2-L4 headers). Full-payload capture was removed: it's
  unreadable for TLS traffic anyway and would risk recording cleartext secrets.
- `pktmon` is a **singleton per node** - one network capture at a time per node.

---

## Project layout

```
Service-Fabric-Log-Fetcher-Application/
├─ FabricShark/                       SF application project (.sfproj)
│  ├─ ApplicationPackageRoot/ApplicationManifest.xml
│  ├─ ApplicationParameters/{Local.1Node,Local.5Node,Cloud}.xml
│  ├─ PublishProfiles/{Local.1Node,Local.5Node,Cloud}.xml
│  └─ Scripts/Deploy-FabricApplication.ps1
└─ LogFetcher/                        Stateless service (the actual code)
   ├─ Program.cs                      Service host registration
   ├─ LogFetcherService.cs           Listener + Router (public + /internal/* + fan-out/merge)
   ├─ ClientCertGate.cs              mTLS: human allowlist + inter-node identity
   ├─ PeerClient.cs                  Coordinator → peer client + node identity (PeerIdentity)
   ├─ TargetResolver.cs              FabricClient queries (apps, PIDs, placement, node URLs)
   ├─ EtwCaptureSession.cs           Real-time ETW log capture (the core), keyed by group
   ├─ CaptureManager.cs              Log capture lifecycle, concurrency cap, auto-stop, group index
   ├─ NetworkCaptureSession.cs       pktmon packet capture for one node/group
   ├─ NetworkCaptureManager.cs       Network capture lifecycle (pktmon singleton, auto-stop)
   ├─ PktMon.cs                      pktmon CLI wrapper (start/stop/filter/pcapng)
   ├─ LocalPorts.cs                  Maps target PIDs to listening ports (pktmon filters)
   ├─ EtlCaptureSession.cs           ETW-to-.etl recording for one node/group (PerfView/WPA)
   ├─ EtlCaptureManager.cs           .etl recording lifecycle, concurrency cap, auto-stop
   ├─ Redactor.cs                    Best-effort secret masking (logs only)
   ├─ WebUi.cs                       Server-rendered HTML
   ├─ FabricSharkConfig.cs           Env-var config
   ├─ ServiceEventSource.cs          Own ETW + audit trail
   ├─ Setup.bat                      SetupEntryPoint launcher (runs elevated, before main)
   └─ Enable-ClientCertNegotiation.ps1  Enables http.sys client-cert negotiation per node
```

Mirrors the sibling `HealthMonitoring` app's conventions: `net10.0-windows`, self-contained
`win-x64`, stateless at `InstanceCount = -1`, `HttpListener` with the TLS cert bound by
`EndpointBindingPolicy`. Binds an **internal** port (**8470**) and is reached through the SF
reverse proxy on the shared LB-facing port - never 443 directly, which would hijack the node's
shared `0.0.0.0:443` cert (see [Behind the Service Fabric reverse proxy](#behind-the-service-fabric-reverse-proxy)).

---

## Security posture

- **Runs as `LocalSystem`** (`RunAsPolicy` + `Principals`). Opening a real-time ETW session
  requires elevation; there is no lower-privilege path for live capture. This is the central
  tradeoff and the reason to deploy ad-hoc and remove.
- **Two mTLS trust paths** (`ClientCertGate`):
  - *Browser routes* require a human client cert that is **thumbprint-pinned** or from an
    **allowed CA**. **Fail-closed**: required but no allowlist ⇒ everyone denied.
  - *`/internal/*` peer routes* require the node's **own service cert** (`PeerCertSubject`,
    defaulted to `CertFindValue`). Browsers can never reach `/internal/*`.
- **Audit trail** via `ServiceEventSource`: capture start/stop (with the client-cert subject)
  and every access denial.
- **Resource guard rails**: capture **auto-stops** after `CaptureAutoStopSeconds` (default
  600), a bounded ring buffer per node, and a per-node `MaxConcurrentCaptures` cap.
- **Best-effort redaction** of obvious secrets (connection strings, bearer/JWT tokens) - a
  courtesy, not a security boundary.
- Capture **excludes FabricShark's own PID**, so it never feeds on itself.

### Client-cert negotiation (automated)

SF's `EndpointBindingPolicy` binds the *server* cert but does not enable client-cert
negotiation in http.sys - so `GetClientCertificate()` returns nothing (browser **and** peer
calls) until it's enabled. A **`SetupEntryPoint`** (`Enable-ClientCertNegotiation.ps1`, run
elevated before the main service on every node) now does this automatically: it waits for the
SF-created SSL binding, then re-adds it with `clientcertnegotiation=enable`. It's idempotent and
**never fails activation** - on any problem it logs and exits 0, and the mTLS gate's fail-closed
behavior means you'd see denials rather than an open door.

Manual fallback, if the setup step ever can't enable it (check the node's setup log):

```powershell
netsh http show sslcert ipport=0.0.0.0:8470
netsh http delete sslcert ipport=0.0.0.0:8470
netsh http add sslcert ipport=0.0.0.0:8470 certhash=<hash> appid="{<guid>}" certstorename=My clientcertnegotiation=enable
```

For purely local one-box testing, `Local.*.xml` sets `RequireClientCert=false`. **Never** ship
that to a real cluster.

### Unsecured (plain-HTTP) clusters

An *unsecured* Service Fabric cluster (no cluster cert) usually has no TLS server cert on its
nodes either, so there is nothing for `CertFindValue` to bind. For that case, deploy with
`-Unsecured`: the deploy script switches the dashboard endpoint to **http** and strips the
cert binding, and the service follows the endpoint protocol end-to-end (listener, published
address, and inter-node `/internal/*` fan-out all use http).

```powershell
.\Build-And-Deploy.ps1 -Unsecured -InstanceCount 1            # build + deploy, plain HTTP
# or, against an already-built package:
.\Deploy-ServiceFabricApp.ps1 -Unsecured
```

This is **dev/isolated-cluster only**. With no TLS there is no client cert on the wire, so the
mTLS gate is bypassed (`RequireClientCert` is forced `false`) and the `/internal/*` peer routes
are **unauthenticated** - the dashboard is fully open and traffic (logs, packet captures) is
**cleartext**. On any cluster you don't fully control, install a (even self-signed) server cert
on each node and deploy with `-CertFindValue` instead.

---

## Build

```powershell
# the service compiles with the .NET SDK alone:
dotnet build LogFetcher\LogFetcher.csproj -c Release

# the full SF package (.sfproj) builds in Visual Studio with the Service Fabric Tools, or via
# the SF SDK MSBuild targets (which also restore Microsoft.VisualStudio.Azure.Fabric.MSBuild).
```

## Deploy (ad-hoc) and remove

```powershell
.\FabricShark\Scripts\Deploy-FabricApplication.ps1 `
    -PublishProfileFile .\FabricShark\PublishProfiles\Cloud.xml `
    -ApplicationParameter @{
        CertFindValue                = 'mycluster.example.com'
        AllowedClientCertThumbprints = 'AA:BB:CC:...'      # your Tier 1 team's client certs
    }

# Remove when the War Room closes:
Remove-ServiceFabricApplication -ApplicationName fabric:/FabricShark -Force
Unregister-ServiceFabricApplicationType -ApplicationTypeName FabricSharkType `
    -ApplicationTypeVersion 1.0.0 -Force
```

## Using it

1. Browse to `https://<lb-or-node>:19081/FabricShark/LogFetcher/fabricshark-dashboard` (through
   the SF reverse proxy - see below) with a client cert on the allowlist. For a direct per-node
   hit without the proxy, use `https://<node>:8470/`.
2. **Choose an application** → **select the nodes** (defaults to every node hosting the app) →
   choose **Logs**, **Network**, or **ETL recording** → **Start capture**.
3. **Logs:** a live event table merged by node/time, with live **display filters** (provider /
   level / text - they filter the *view*, not what's captured). **Stop** (fans out) and
   **export** (`.txt` / `.json` / `.csv`, merged). **Network / ETL:** per-node status with
   size; **Stop**, then **download** each node's `.pcapng` / `.etl` (open in Wireshark /
   PerfView / WPA).
4. Have AppDev reproduce the issue while the capture runs.

> Cross-node timestamps are subject to per-node clock skew; each event keeps its own node tag
> and timestamp, so the merged order is approximate near simultaneous events.

## Configuration (ApplicationManifest parameters)

| Parameter | Default | Purpose |
|---|---|---|
| `LogFetcher_InstanceCount` | `-1` | One instance per node. |
| `CertFindValue` | _(empty)_ | Subject (CN) of the TLS **server** cert; also the inter-node identity. |
| `RequireClientCert` | `true` | Enforce the browser mTLS gate. |
| `AllowedClientCertThumbprints` | _(empty)_ | Pinned client certs (comma-sep). |
| `AllowedClientCertIssuers` | _(empty)_ | Allowed client-cert CA issuer substrings. |
| `CaptureAutoStopSeconds` | `600` | Auto-stop a running capture. |
| `MaxBufferedEventsPerCapture` | `50000` | Per-node ring-buffer cap (oldest dropped). |
| `MaxConcurrentCaptures` | `3` | Concurrent log captures per node. |
| `RedactSecrets` | `true` | Best-effort secret masking (logs). |
| `RestartFollowSeconds` | `15` | Re-resolve target PIDs to follow a restart (0 = off). |
| `EnableNetworkCapture` | `true` | Allow pktmon packet capture. |
| `NetworkCaptureMaxFileMB` | `200` | Per-node packet capture file cap. |
| `NetworkHeadersOnlyBytes` | `128` | Truncation length for headers-only packets. |
| `PublicPathBase` | _(empty)_ | URL prefix when behind the reverse proxy; empty auto-derives it from the service's Fabric name. |
| `ReverseProxyCertThumbprints` | _(empty)_ | Pinned thumbprint(s) of the reverse-proxy cert whose forwarded client cert is trusted. |
| `ReverseProxyCertSubject` | _(empty)_ | Subject/CN substring of the reverse-proxy cert (alternative to pinning). |

## Behind the Service Fabric reverse proxy

To reach FabricShark on a shared port instead of its internal `:8470`, front it with the
[SF reverse proxy](https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-reverseproxy-setup)
(default port **19081**), which routes by a fixed path:

```
https://<node>:19081/FabricShark/LogFetcher/fabricshark-dashboard
```

The proxy terminates TLS, so for the mTLS gate to keep working:

1. **Forward the client cert** — set `ForwardClientCertificate=true` in the cluster manifest's
   `ApplicationGateway/Http` section. The proxy forwards the browser's cert in the
   `X-Client-Certificate` header; the gate reads it from there instead of the TLS connection.
2. **Name the proxy** — set `ReverseProxyCertThumbprints` (preferred) or `ReverseProxyCertSubject`
   to the cluster's `reverseProxyCertificate`. The forwarded header is trusted **only** on a
   connection presenting that cert; otherwise it is rejected as a spoof, and `/internal/*` peer
   routes refuse proxied requests outright. Leave both blank and FabricShark stays direct-only,
   rejecting any forwarded header.

`PublicPathBase` normally needs no value: emitted links auto-derive the `/FabricShark/LogFetcher`
prefix from the service name.

## Roadmap

1. Run **logs + packets + .etl together** in one group, correlated by time (currently one type
   per capture).

**Intentionally not doing** file-tailing: in production SF, console/stdout usually isn't even
written to disk (`ConsoleRedirection` is a dev-only opt-in), and real file logs are static
artifacts reachable by other means. If file-only logging proves common, the right-sized answer
is a "download the target app's log files" view (reusing the peer download proxy), not live
tailing - and apps can surface file logs to FabricShark for free by enabling an EventSource/ETW
sink.
