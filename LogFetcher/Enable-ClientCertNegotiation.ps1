# FabricShark SetupEntryPoint
#
# SF's EndpointBindingPolicy binds the TLS server cert to the endpoint but does NOT enable
# client-certificate negotiation in http.sys. Without it, HttpListener.GetClientCertificate()
# always returns null, so the mTLS gate (browser AND inter-node peer calls) denies everyone.
#
# This runs elevated (LocalSystem) before the main service starts. It waits for the SF-created
# SSL binding to appear, then re-adds it with clientcertnegotiation=enable. It is idempotent
# (no-op if already enabled) and NEVER fails activation: on any problem it logs and exits 0 so
# the service still starts; the operator then sees mTLS denials and can run netsh by hand.

param([int]$Port = 0)

$ErrorActionPreference = 'Continue'
function Log($m) { Write-Output ("[FabricShark Setup] {0} {1}" -f (Get-Date -Format o), $m) }

# Port: prefer the SF-injected endpoint env var, fall back to the manifest default.
if ($Port -le 0) {
    if ($env:Fabric_Endpoint_ServiceEndpoint) { $Port = [int]$env:Fabric_Endpoint_ServiceEndpoint }
    else { $Port = 8443 }
}
$ipport = "0.0.0.0:$Port"
Log "Ensuring client-cert negotiation on $ipport"

# Wait for the EndpointBindingPolicy SSL binding to exist (it is created around activation).
$binding = $null
for ($i = 0; $i -lt 30; $i++) {
    $show = (netsh http show sslcert ipport=$ipport 2>$null) | Out-String
    if ($show -match 'Certificate Hash\s*:\s*([0-9a-fA-F]+)') { $binding = $show; break }
    Start-Sleep -Seconds 2
}
if (-not $binding) {
    Log "No SSL binding on $ipport after waiting; skipping. Run netsh manually if mTLS is required."
    exit 0
}

if ($binding -match 'Negotiate Client Certificate\s*:\s*Enabled') {
    Log "Client-cert negotiation already enabled; nothing to do."
    exit 0
}

$hash  = ([regex]'Certificate Hash\s*:\s*([0-9a-fA-F]+)').Match($binding).Groups[1].Value
$appid = ([regex]'Application ID\s*:\s*\{?([0-9a-fA-F\-]+)\}?').Match($binding).Groups[1].Value
$store = ([regex]'Certificate Store Name\s*:\s*(\S+)').Match($binding).Groups[1].Value
if (-not $store -or $store -eq '(null)') { $store = 'My' }
if (-not $appid) { $appid = [guid]::NewGuid().ToString() }
Log "Found binding (hash=$hash appid=$appid store=$store); re-adding with negotiation enabled."

# delete + add is the most version-robust way to flip clientcertnegotiation. This happens before
# the listener starts, so briefly removing the binding is safe.
netsh http delete sslcert ipport=$ipport | Out-Null
$add = (netsh http add sslcert ipport=$ipport certhash=$hash appid="{$appid}" certstorename=$store clientcertnegotiation=enable 2>&1) | Out-String
if ($LASTEXITCODE -ne 0) {
    Log "add sslcert failed (service will still start; mTLS will deny until fixed): $add"
    exit 0
}
Log "Client-cert negotiation enabled on $ipport."
exit 0
