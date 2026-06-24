# FabricShark - Service Fabric Application Deployment Script
# Place this script at the repo root (same level as the FabricShark and LogFetcher folders).
# Mirrors the sibling HealthMonitoring deploy script; adapted for FabricShark's app name,
# package layout (LogFetcherPkg), mTLS parameters, and compressed upload.

param(
    [string]$Configuration = "Release",
    [string]$AppName = "fabric:/FabricShark",
    [string]$AppTypeName = "FabricSharkType",
    [string]$ClusterEndpoint = "localhost:19000",

    # Subject name (CN value) of the TLS cert SF binds to FabricShark's 8470 endpoint.
    # SF substring-matches certs in LocalMachine\My on the activating node and picks the
    # most recent non-expired match. The cert must exist in LocalMachine\My on every node.
    # Required unless -Unsecured (plain HTTP, no endpoint cert) is passed.
    [string]$CertFindValue = "",

    # Deploy a plain-HTTP package built for an unsecured/isolated dev cluster, and force the mTLS
    # gate off. The package must have been assembled with Build-And-Deploy.ps1 -Unsecured (which
    # rewrites the endpoint to http and strips the cert binding + SetupEntryPoint). The dashboard is
    # then UNENCRYPTED and OPEN, and inter-node /internal endpoints are unauthenticated. Dev only.
    [switch]$Unsecured,

    # FabricShark application parameters (forwarded to New-ServiceFabricApplication).
    # InstanceCount: -1 = one instance per node (default); use 1 for a single-node dev cluster.
    [string]$InstanceCount = "-1",

    # mTLS gate for the human-facing dashboard routes. RequireClientCert is true by default
    # (fail-closed). For an unsecured local dev cluster pass -RequireClientCert "false".
    # For production, leave it true and supply at least one allowlist entry below, or the
    # gate denies everyone.
    [string]$RequireClientCert = "true",
    [string]$AllowedClientCertThumbprints = "",
    [string]$AllowedClientCertIssuers = "",

    # Optional friendly cluster name for the browser-tab title. Blank = read from the cluster
    # manifest at runtime, falling back to the node FQDN.
    [string]$ClusterName = "",

    # ------------------------------------------------------------------
    # Reverse-proxy fronting (recommended for cluster-wide access through a load balancer).
    # FabricShark is reached via the SF reverse proxy at
    #   https://<lb-or-node>:19081/FabricShark/LogFetcher/fabricshark-dashboard
    # on the proxy's LB-facing port, NOT its own per-node 8470 endpoint. The proxy terminates
    # TLS, so the mTLS gate reads the human's cert from the forwarded X-Client-Certificate
    # header - which FabricShark trusts ONLY on a connection presenting the proxy's own cert.
    # Name that cert here (the cluster's reverseProxyCertificate; thumbprint preferred, else
    # subject/CN), or every forwarded header is rejected as a spoof. Also requires
    # ForwardClientCertificate=true in the cluster manifest's ApplicationGateway/Http section.
    # Leave both blank for direct per-node mTLS only (no proxy in front).
    [string]$ReverseProxyCertThumbprints = "",
    [string]$ReverseProxyCertSubject = "",

    # URL prefix emitted in dashboard links when proxied. Blank auto-derives
    # "/FabricShark/LogFetcher" from the service's Fabric name - which is exactly the reverse-proxy
    # path - so normally leave this blank.
    [string]$PublicPathBase = "",

    # ------------------------------------------------------------------
    # Optional cluster-auth params. Omit all three for an unsecured cluster
    # (local dev). For secured clusters, supply exactly ONE auth mode plus
    # -ServerCertThumbprint.
    # ------------------------------------------------------------------
    [string]$ServerCertThumbprint,
    [string]$ClientCertThumbprint,
    # Interactive Azure AD sign-in (browser pop-up). For non-interactive CI/CD use -UseAADServicePrincipal.
    [switch]$UseAAD,

    # Non-interactive Azure AD (Entra) auth for CI/CD - Octopus, Azure DevOps, GitHub Actions.
    # The pipeline has already signed in a service principal (an Az / Azure CLI context exists);
    # this pulls a cluster-scoped token from that context and connects with it, so the SP secret
    # or cert never touches this script (and OIDC / workload-identity federation works too).
    # Requires -ServerCertThumbprint. Mutually exclusive with -UseAAD and -ClientCertThumbprint.
    [switch]$UseAADServicePrincipal,

    # The cluster's AAD resource (App ID URI / audience the admin AD group is assigned to). Leave
    # blank to auto-discover it from the cluster's anonymous GetAadMetadata endpoint.
    [string]$AadClusterResource = "",

    # Escape hatch: a pre-acquired AAD bearer token to connect with, skipping discovery + acquisition.
    [string]$SecurityToken = ""
)

if (-not $Unsecured -and -not $CertFindValue) {
    throw "-CertFindValue is required (the subject of the TLS cert SF binds to the dashboard endpoint). Omit it only with -Unsecured for a plain-HTTP dev deployment."
}
if ($Unsecured -and $RequireClientCert -eq "true") {
    # The mTLS gate cannot run over plain HTTP; make the open posture explicit rather than silently ignoring the flag.
    Write-Host "Note: -Unsecured forces RequireClientCert to false (no TLS = no client cert gate)." -ForegroundColor Yellow
    $RequireClientCert = "false"
}
if ($UseAAD -and $ClientCertThumbprint) {
    throw "Cannot combine -UseAAD with -ClientCertThumbprint. Pick one auth mode."
}
if (($UseAAD -or $ClientCertThumbprint) -and -not $ServerCertThumbprint) {
    throw "Secured-cluster auth requires -ServerCertThumbprint so the deploy client can validate the cluster's TLS cert."
}
# Non-interactive AAD (service principal) is one of the auth modes, not a modifier - it can't be
# combined with the others, and it still needs the server cert thumbprint for TLS validation.
if ($UseAADServicePrincipal -and ($UseAAD -or $ClientCertThumbprint)) {
    throw "Pick one auth mode: -UseAADServicePrincipal (non-interactive AAD for CI/CD), -UseAAD (interactive AAD), or -ClientCertThumbprint (X509)."
}
if ($UseAADServicePrincipal -and -not $ServerCertThumbprint) {
    throw "-UseAADServicePrincipal requires -ServerCertThumbprint so the deploy client can validate the cluster's TLS cert."
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "=== FabricShark Deployment Script ===" -ForegroundColor Cyan
Write-Host "Script location: $scriptDir" -ForegroundColor Gray
Write-Host "Configuration: $Configuration" -ForegroundColor Gray
Write-Host "Target cluster: $ClusterEndpoint" -ForegroundColor Gray

# The Service Fabric application project folder.
$appProjectPath = Join-Path $scriptDir "FabricShark"
if (-not (Test-Path $appProjectPath)) {
    Write-Host "ERROR: Could not find the FabricShark folder!" -ForegroundColor Red
    Write-Host "Place this script at the repo root, alongside the FabricShark and LogFetcher folders." -ForegroundColor Red
    exit 1
}

# The assembled package (created by Build-And-Deploy.ps1 or a VS/MSBuild build).
$packagePath = Join-Path $appProjectPath "pkg\$Configuration"
if (-not (Test-Path $packagePath)) {
    Write-Host "ERROR: Could not find application package at: $packagePath" -ForegroundColor Red
    Write-Host "Build it first: run .\Build-And-Deploy.ps1 -CertFindValue '$CertFindValue'" -ForegroundColor Yellow
    Write-Host "  or build FabricShark\FabricShark.sfproj in Visual Studio / MSBuild." -ForegroundColor Yellow
    exit 1
}

$manifestPath = Join-Path $packagePath "ApplicationManifest.xml"
if (-not (Test-Path $manifestPath)) {
    Write-Host "ERROR: ApplicationManifest.xml not found in package!" -ForegroundColor Red
    Write-Host "Package path: $packagePath" -ForegroundColor Red
    exit 1
}

Write-Host "Found application package at: $packagePath" -ForegroundColor Green

$servicePackagePath = Join-Path $packagePath "LogFetcherPkg"
if (-not (Test-Path $servicePackagePath)) {
    Write-Host "ERROR: LogFetcherPkg not found in application package!" -ForegroundColor Red
    Write-Host "Expected path: $servicePackagePath" -ForegroundColor Red
    exit 1
}

$serviceManifestPath = Join-Path $servicePackagePath "ServiceManifest.xml"
if (-not (Test-Path $serviceManifestPath)) {
    Write-Host "ERROR: ServiceManifest.xml not found for the LogFetcher service!" -ForegroundColor Red
    Write-Host "Expected path: $serviceManifestPath" -ForegroundColor Red
    exit 1
}

Write-Host "Found LogFetcher service package." -ForegroundColor Green

# For an unsecured (plain-HTTP) deployment the package is rewritten to http by
# Build-And-Deploy.ps1 -Unsecured (ConvertTo-UnsecuredPackage: endpoint -> http, cert binding +
# SetupEntryPoint dropped, RunAsPolicy narrowed to Main). Verify that happened, so deploying a
# still-secured package with -Unsecured fails here with a clear message instead of stalling on
# activation trying to bind a TLS cert that was never supplied.
if ($Unsecured) {
    [xml]$svcCheck = Get-Content $serviceManifestPath
    $svcCheckNsm = New-Object System.Xml.XmlNamespaceManager($svcCheck.NameTable)
    $svcCheckNsm.AddNamespace("sf", "http://schemas.microsoft.com/2011/01/fabric")
    $epCheck = $svcCheck.SelectSingleNode("//sf:Endpoint[@Name='ServiceEndpoint']", $svcCheckNsm)
    if ($epCheck -and $epCheck.Protocol -ne "http") {
        throw "-Unsecured was passed but the packaged endpoint is still '$($epCheck.Protocol)'. Rebuild the package with Build-And-Deploy.ps1 -Unsecured (it rewrites the endpoint to http), then deploy."
    }
    Write-Host "`nUNSECURED (plain HTTP) deployment - the dashboard will be UNENCRYPTED and OPEN" -ForegroundColor Red
    Write-Host "  (no client-cert gate), and inter-node /internal endpoints unauthenticated." -ForegroundColor Red
    Write-Host "  Use only on isolated/dev clusters." -ForegroundColor Red
}

# Read version from ApplicationManifest.xml
Write-Host "`nReading application version from manifest..." -ForegroundColor Yellow
try {
    [xml]$manifest = Get-Content $manifestPath
    $version = $manifest.ApplicationManifest.ApplicationTypeVersion
    $appTypeNameFromManifest = $manifest.ApplicationManifest.ApplicationTypeName
    Write-Host "Detected version: $version" -ForegroundColor Green
    Write-Host "Application type: $appTypeNameFromManifest" -ForegroundColor Green
    if ($appTypeNameFromManifest -and $appTypeNameFromManifest -ne $AppTypeName) {
        Write-Host "Using application type name from manifest: $appTypeNameFromManifest" -ForegroundColor Yellow
        $AppTypeName = $appTypeNameFromManifest
    }
} catch {
    Write-Host "ERROR: Could not read ApplicationManifest.xml!" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}

# --- Azure AD (Entra) non-interactive auth helpers (CI/CD service principal) -------------------
# The cluster token must be scoped to the cluster's own Entra app (its App ID URI / audience).
# Service Fabric publishes that anonymously at the HTTP gateway, so we discover it rather than
# hardcoding. TLS to the gateway is pinned to -ServerCertThumbprint when the cert isn't already trusted.
function Resolve-SfAadResource {
    param(
        [Parameter(Mandatory)][string]$ClusterEndpoint,
        [string]$ServerCertThumbprint
    )
    $hostName = ($ClusterEndpoint -split ':')[0]
    $metaUrl  = "https://${hostName}:19080/`$/GetAadMetadata?api-version=1.0"

    $prev = [System.Net.ServicePointManager]::ServerCertificateValidationCallback
    if ($ServerCertThumbprint) {
        $allowed = @($ServerCertThumbprint -split '[,;]' | ForEach-Object { ($_ -replace '[^0-9A-Fa-f]','').ToUpper() } | Where-Object { $_ })
        [System.Net.ServicePointManager]::ServerCertificateValidationCallback = {
            param($snd, $cert, $chain, $sslErrors)
            if ($sslErrors -eq [System.Net.Security.SslPolicyErrors]::None) { return $true }
            return $allowed -contains $cert.GetCertHashString().ToUpper()
        }.GetNewClosure()
    }
    try {
        $meta = Invoke-RestMethod -Uri $metaUrl -Method Get
    } finally {
        [System.Net.ServicePointManager]::ServerCertificateValidationCallback = $prev
    }
    $resource = $meta.metadata.cluster
    if (-not $resource) {
        throw "GetAadMetadata at $metaUrl did not return a cluster AAD resource. Pass -AadClusterResource explicitly (the cluster app's App ID URI)."
    }
    return $resource
}

# Pulls a token for $Resource from the pipeline's already-authenticated context: the Az PowerShell
# module first (ADO 'Azure PowerShell' task, GHA azure/login, Octopus Az), then the Azure CLI.
function Get-SfAmbientAadToken {
    param([Parameter(Mandatory)][string]$Resource)

    if (Get-Command Get-AzAccessToken -ErrorAction SilentlyContinue) {
        try {
            $t = Get-AzAccessToken -ResourceUrl $Resource -ErrorAction Stop
            $raw = $t.Token
            if ($raw -is [System.Security.SecureString]) {
                $raw = [System.Net.NetworkCredential]::new('', $raw).Password
            }
            if ($raw) { return $raw }
        } catch {
            Write-Host "  Get-AzAccessToken failed ($($_.Exception.Message)); trying Azure CLI..." -ForegroundColor Yellow
        }
    }
    if (Get-Command az -ErrorAction SilentlyContinue) {
        $tok = az account get-access-token --resource $Resource --query accessToken -o tsv 2>$null
        if ($LASTEXITCODE -eq 0 -and $tok) { return $tok.Trim() }
    }
    throw "No ambient Azure context to get a token from. Run the pipeline's Azure login step first (Connect-AzAccount / az login as the service principal); Az.Accounts or the Azure CLI must be on PATH."
}

# Connect to the cluster
Write-Host "`nConnecting to Service Fabric cluster: $ClusterEndpoint..." -ForegroundColor Yellow
try {
    if ($UseAADServicePrincipal) {
        Write-Host "  Auth mode: Azure AD service principal (non-interactive; ambient pipeline context)" -ForegroundColor Gray
        $token = $SecurityToken
        if (-not $token) {
            $resource = $AadClusterResource
            if (-not $resource) {
                Write-Host "  Discovering cluster AAD resource via GetAadMetadata..." -ForegroundColor Gray
                $resource = Resolve-SfAadResource -ClusterEndpoint $ClusterEndpoint -ServerCertThumbprint $ServerCertThumbprint
            }
            Write-Host "  Cluster AAD resource: $resource" -ForegroundColor Gray
            $token = Get-SfAmbientAadToken -Resource $resource
        }
        Connect-ServiceFabricCluster -ConnectionEndpoint $ClusterEndpoint `
            -AzureActiveDirectory `
            -ServerCertThumbprint $ServerCertThumbprint `
            -SecurityToken $token | Out-Null
    }
    elseif ($UseAAD) {
        Write-Host "  Auth mode: Azure Active Directory (interactive)" -ForegroundColor Gray
        Connect-ServiceFabricCluster -ConnectionEndpoint $ClusterEndpoint `
            -AzureActiveDirectory `
            -ServerCertThumbprint $ServerCertThumbprint | Out-Null
    }
    elseif ($ClientCertThumbprint) {
        $clientCertStore = $null
        if (Test-Path "Cert:\CurrentUser\My\$ClientCertThumbprint") {
            $clientCertStore = "CurrentUser"
        } elseif (Test-Path "Cert:\LocalMachine\My\$ClientCertThumbprint") {
            $clientCertStore = "LocalMachine"
        } else {
            throw "Client certificate with thumbprint $ClientCertThumbprint was not found in CurrentUser\My or LocalMachine\My. Install it (and grant read access to its private key) before deploying."
        }
        Write-Host "  Auth mode: X509 client certificate (from $clientCertStore\My)" -ForegroundColor Gray
        Connect-ServiceFabricCluster -ConnectionEndpoint $ClusterEndpoint `
            -X509Credential `
            -ServerCertThumbprint $ServerCertThumbprint `
            -FindType FindByThumbprint `
            -FindValue $ClientCertThumbprint `
            -StoreLocation $clientCertStore `
            -StoreName My | Out-Null
    }
    else {
        Write-Host "  Auth mode: Unsecured (no credentials)" -ForegroundColor Gray
        Connect-ServiceFabricCluster -ConnectionEndpoint $ClusterEndpoint | Out-Null
    }
    Write-Host "Connected to cluster successfully." -ForegroundColor Green
    try {
        $clusterHealth = Get-ServiceFabricClusterHealth
        Write-Host "Cluster Health: $($clusterHealth.AggregatedHealthState)" -ForegroundColor Green
    } catch {
        Write-Host "Connected, but could not retrieve cluster health details." -ForegroundColor Yellow
    }
} catch {
    Write-Host "ERROR: Failed to connect to Service Fabric cluster!" -ForegroundColor Red
    Write-Host "Cluster endpoint: $ClusterEndpoint" -ForegroundColor Red
    Write-Host "Troubleshooting:" -ForegroundColor Yellow
    Write-Host "  - Confirm the cluster endpoint, network reachability, and that the cluster is running." -ForegroundColor Yellow
    Write-Host "  - For a secured cluster, supply -ServerCertThumbprint plus one of -ClientCertThumbprint" -ForegroundColor Yellow
    Write-Host "    (X509 mode) or -UseAAD (Azure AD mode)." -ForegroundColor Yellow
    Write-Host "Error details: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

# Remove any existing application + all registered versions of the type
Write-Host "`nCleaning up existing application..." -ForegroundColor Yellow
try {
    $existingApp = Get-ServiceFabricApplication -ApplicationName $AppName -ErrorAction SilentlyContinue
    if ($existingApp) {
        Write-Host "Removing existing application: $AppName" -ForegroundColor Yellow
        Remove-ServiceFabricApplication -ApplicationName $AppName -Force
        $attempts = 0
        do {
            Start-Sleep -Seconds 2
            $existingApp = Get-ServiceFabricApplication -ApplicationName $AppName -ErrorAction SilentlyContinue
            $attempts++
            if ($attempts % 5 -eq 0) {
                Write-Host "Still waiting for application removal... (attempt $attempts)" -ForegroundColor Gray
            }
        } while ($existingApp -and $attempts -lt 30)
        if ($existingApp) {
            Write-Host "Warning: Application removal took longer than expected." -ForegroundColor Yellow
        } else {
            Write-Host "Application removed successfully." -ForegroundColor Green
        }
    }

    $existingTypes = Get-ServiceFabricApplicationType -ApplicationTypeName $AppTypeName -ErrorAction SilentlyContinue
    foreach ($existingType in $existingTypes) {
        Write-Host "Unregistering application type: $AppTypeName v$($existingType.ApplicationTypeVersion)" -ForegroundColor Yellow
        try {
            Unregister-ServiceFabricApplicationType -ApplicationTypeName $AppTypeName -ApplicationTypeVersion $existingType.ApplicationTypeVersion -Force
        } catch {
            Write-Host "Warning: Could not unregister version $($existingType.ApplicationTypeVersion)" -ForegroundColor Yellow
        }
    }
    if ($existingTypes) {
        Write-Host "Application types unregistered successfully." -ForegroundColor Green
    }
} catch {
    Write-Host "Note: No existing application to clean up" -ForegroundColor Gray
}

# Upload the package. -CompressPackage zips the (large, self-contained) Code package in place
# before upload, which is much faster for FabricShark's bundled .NET runtime + dependencies.
Write-Host "`nDeploying application package..." -ForegroundColor Yellow
try {
    $imageStorePath = "${AppTypeName}_${version}_$(Get-Date -Format 'yyyyMMdd_HHmmss')"
    Copy-ServiceFabricApplicationPackage -ApplicationPackagePath $packagePath -ApplicationPackagePathInImageStore $imageStorePath -CompressPackage -ShowProgress
    Write-Host "Application package uploaded successfully." -ForegroundColor Green
} catch {
    Write-Host "ERROR: Failed to upload application package!" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}

Write-Host "`nRegistering application type..." -ForegroundColor Yellow
try {
    Register-ServiceFabricApplicationType -ApplicationPathInImageStore $imageStorePath
    Write-Host "Application type registered successfully." -ForegroundColor Green
} catch {
    Write-Host "ERROR: Failed to register application type!" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}

Write-Host "`nCreating application instance..." -ForegroundColor Yellow
Write-Host "  Cert subject name: $CertFindValue" -ForegroundColor Gray
Write-Host "  Instance count:    $InstanceCount" -ForegroundColor Gray
Write-Host "  Require client cert: $RequireClientCert" -ForegroundColor Gray
try {
    # Only override the manifest defaults we actually have values for.
    $appParams = @{
        CertFindValue            = $CertFindValue
        RequireClientCert        = $RequireClientCert
        LogFetcher_InstanceCount = $InstanceCount
    }
    if ($AllowedClientCertThumbprints) { $appParams.AllowedClientCertThumbprints = $AllowedClientCertThumbprints }
    if ($AllowedClientCertIssuers)     { $appParams.AllowedClientCertIssuers     = $AllowedClientCertIssuers }
    if ($ClusterName)                  { $appParams.ClusterName                  = $ClusterName }
    if ($ReverseProxyCertThumbprints)  { $appParams.ReverseProxyCertThumbprints  = $ReverseProxyCertThumbprints }
    if ($ReverseProxyCertSubject)      { $appParams.ReverseProxyCertSubject      = $ReverseProxyCertSubject }
    if ($PublicPathBase)               { $appParams.PublicPathBase               = $PublicPathBase }

    if ($RequireClientCert -eq "true" -and -not $AllowedClientCertThumbprints -and -not $AllowedClientCertIssuers) {
        Write-Host "  WARNING: RequireClientCert is true with no allowlist - the dashboard will be fail-closed" -ForegroundColor Yellow
        Write-Host "           (denies everyone). Pass -AllowedClientCertThumbprints/-AllowedClientCertIssuers," -ForegroundColor Yellow
        Write-Host "           or -RequireClientCert 'false' for an unsecured local dev cluster." -ForegroundColor Yellow
    }

    New-ServiceFabricApplication -ApplicationName $AppName -ApplicationTypeName $AppTypeName -ApplicationTypeVersion $version -ApplicationParameter $appParams
    Write-Host "Application created successfully." -ForegroundColor Green
} catch {
    Write-Host "ERROR: Failed to create application!" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}

Write-Host "`nCleaning up image store..." -ForegroundColor Yellow
try {
    Remove-ServiceFabricApplicationPackage -ApplicationPackagePathInImageStore $imageStorePath
} catch {
    Write-Host "Warning: Could not clean up image store (this is not critical)." -ForegroundColor Yellow
}

Write-Host "`n=== Deployment Complete! ===" -ForegroundColor Cyan
Write-Host "Application Name: $AppName" -ForegroundColor Green
Write-Host "Application Type: $AppTypeName v$version" -ForegroundColor Green
Write-Host "Target Cluster: $ClusterEndpoint" -ForegroundColor Green
$explorerUrl = "https://$($ClusterEndpoint.Replace(':19000', ':19080'))"
Write-Host "Service Fabric Explorer: $explorerUrl" -ForegroundColor Green

Write-Host "`nChecking application status..." -ForegroundColor Yellow
Start-Sleep -Seconds 5
try {
    $app = Get-ServiceFabricApplication -ApplicationName $AppName
    Write-Host "Application Status: $($app.ApplicationStatus)" -ForegroundColor Green
    $services = Get-ServiceFabricService -ApplicationName $AppName
    foreach ($service in $services) {
        Write-Host "Service: $($service.ServiceName) - Status: $($service.ServiceStatus)" -ForegroundColor Green
    }
    $dashScheme = if ($Unsecured) { "http" } else { "https" }
    if ($ReverseProxyCertThumbprints -or $ReverseProxyCertSubject) {
        Write-Host "`nDashboard (via SF reverse proxy): ${dashScheme}://<lb-or-node>:19081/FabricShark/LogFetcher/fabricshark-dashboard" -ForegroundColor Cyan
        Write-Host "  Requires ForwardClientCertificate=true in the cluster manifest's ApplicationGateway/Http section." -ForegroundColor Gray
        Write-Host "Dashboard (direct, per node): ${dashScheme}://<node>:8470/fabricshark-dashboard" -ForegroundColor Gray
    } else {
        Write-Host "`nDashboard (direct, per node): ${dashScheme}://<node>:8470/fabricshark-dashboard" -ForegroundColor Cyan
        Write-Host "  To reach it through a load balancer, front it with the SF reverse proxy: re-deploy with" -ForegroundColor Gray
        Write-Host "  -ReverseProxyCertThumbprints '<cluster reverseProxyCertificate thumbprint>'." -ForegroundColor Gray
    }
} catch {
    Write-Host "Application is still starting up. Check Service Fabric Explorer for details." -ForegroundColor Yellow
}

Write-Host "`nMonitor the deployment in Service Fabric Explorer: $explorerUrl" -ForegroundColor Gray
