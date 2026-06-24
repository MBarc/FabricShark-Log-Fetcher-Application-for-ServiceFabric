<#
.SYNOPSIS
    Build, package, and deploy FabricShark in one step.

.DESCRIPTION
    Bootstrap script for fresh clones and quick rebuild-redeploy loops.
    Runs `dotnet publish` on LogFetcher.csproj (self-contained, win-x64),
    hand-assembles the Service Fabric application package layout, and invokes
    Deploy-ServiceFabricApp.ps1 against the target cluster. No Visual Studio
    or MSBuild required.

    Passes all secured-cluster auth params and FabricShark app parameters
    straight through to the deploy script.

.EXAMPLE
    .\Build-And-Deploy.ps1 -CertFindValue "localhost" -RequireClientCert "false" -InstanceCount 1

    Local single-node dev cluster, unsecured dashboard gate (no client cert required).

.EXAMPLE
    .\Build-And-Deploy.ps1 `
        -CertFindValue "mycluster.example.com" `
        -AllowedClientCertThumbprints "ABCD1234..." `
        -ClusterEndpoint "mycluster.example.com:19000" `
        -ServerCertThumbprint "EEFF..." `
        -ClientCertThumbprint "1122..."

    Secured cluster: bind the server cert by subject, lock the dashboard to one
    client-cert thumbprint, and authenticate the deploy with X509.

.EXAMPLE
    .\Build-And-Deploy.ps1 -CertFindValue "localhost" -SkipBuild

    Re-deploy whatever is already in FabricShark\pkg\<Configuration> without rebuilding.
#>
param(
    # Subject of the TLS cert SF binds to the dashboard endpoint. Required unless -Unsecured.
    [string]$CertFindValue = "",

    # Plain-HTTP deployment for an unsecured/isolated dev cluster (no endpoint cert, mTLS gate off,
    # dashboard open + unencrypted). Forwarded to the deploy script.
    [switch]$Unsecured,

    [string]$ClusterEndpoint = "localhost:19000",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    # FabricShark application parameters (forwarded to the deploy script).
    [string]$InstanceCount = "-1",
    [string]$RequireClientCert = "true",
    [string]$AllowedClientCertThumbprints = "",
    [string]$AllowedClientCertIssuers = "",
    [string]$ClusterName = "",

    # Reverse-proxy fronting params (forwarded to the deploy script). Set
    # -ReverseProxyCertThumbprints (or -ReverseProxyCertSubject) to the cluster's
    # reverseProxyCertificate to trust the SF reverse proxy's forwarded client cert; see the
    # deploy script's notes and the README's "Behind the Service Fabric reverse proxy" section.
    [string]$ReverseProxyCertThumbprints = "",
    [string]$ReverseProxyCertSubject = "",
    [string]$PublicPathBase = "",

    # Optional secured-cluster auth params (forwarded to the deploy script).
    [string]$ServerCertThumbprint,
    [string]$ClientCertThumbprint,
    [switch]$UseAAD,

    # Non-interactive Azure AD (Entra) auth for CI/CD - the pipeline's service principal context is
    # used to fetch a cluster token. Forwarded to the deploy script. See its help for details.
    [switch]$UseAADServicePrincipal,
    [string]$AadClusterResource = "",
    [string]$SecurityToken = "",

    # Skip `dotnet publish` and package reassembly; redeploy the existing pkg directory.
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"

if (-not $Unsecured -and -not $CertFindValue) {
    throw "-CertFindValue is required unless -Unsecured is passed (plain-HTTP dev deployment)."
}

# Rewrites an already-assembled package in place for an unsecured (plain HTTP, no cert) deploy:
# flips the endpoint to http and strips everything TLS-specific. Idempotent.
function ConvertTo-UnsecuredPackage {
    param(
        [Parameter(Mandatory)][string]$ServiceManifestPath,
        [Parameter(Mandatory)][string]$ApplicationManifestPath
    )
    $ns = 'http://schemas.microsoft.com/2011/01/fabric'

    # ServiceManifest: endpoint http, and drop the client-cert-negotiation SetupEntryPoint (it only
    # reconfigures the TLS sslcert binding, which no longer exists - keeping it would just stall
    # activation ~60s waiting for a binding that never appears).
    [xml]$sm = Get-Content -LiteralPath $ServiceManifestPath
    $nsmSm = New-Object System.Xml.XmlNamespaceManager($sm.NameTable)
    $nsmSm.AddNamespace('f', $ns)
    $endpoint = $sm.SelectSingleNode("//f:Endpoint[@Name='ServiceEndpoint']", $nsmSm)
    if (-not $endpoint) { throw "ServiceEndpoint not found in $ServiceManifestPath" }
    $endpoint.SetAttribute('Protocol', 'http')
    $setup = $sm.SelectSingleNode("//f:SetupEntryPoint", $nsmSm)
    if ($setup) { [void]$setup.ParentNode.RemoveChild($setup) }
    $sm.Save($ServiceManifestPath)

    # ApplicationManifest: drop the cert binding + the EndpointCertificate it references, and narrow
    # RunAsPolicy from "All" (Setup+Main) to "Main" now that the SetupEntryPoint is gone. The main
    # service still needs LocalSystem (real-time ETW capture), so RunAsPolicy itself stays.
    [xml]$am = Get-Content -LiteralPath $ApplicationManifestPath
    $nsmAm = New-Object System.Xml.XmlNamespaceManager($am.NameTable)
    $nsmAm.AddNamespace('f', $ns)
    $binding = $am.SelectSingleNode("//f:EndpointBindingPolicy", $nsmAm)
    if ($binding) { [void]$binding.ParentNode.RemoveChild($binding) }
    $certs = $am.SelectSingleNode("//f:Certificates", $nsmAm)
    if ($certs) { [void]$certs.ParentNode.RemoveChild($certs) }
    $runAs = $am.SelectSingleNode("//f:RunAsPolicy[@EntryPointType='All']", $nsmAm)
    if ($runAs) { $runAs.SetAttribute('EntryPointType', 'Main') }
    $am.Save($ApplicationManifestPath)
}

$scriptDir  = Split-Path -Parent $MyInvocation.MyCommand.Path
$svcProj    = Join-Path $scriptDir "LogFetcher\LogFetcher.csproj"
$svcPkgRoot = Join-Path $scriptDir "LogFetcher\PackageRoot"
$appPkgRoot = Join-Path $scriptDir "FabricShark\ApplicationPackageRoot"
$pkgDir     = Join-Path $scriptDir "FabricShark\pkg\$Configuration"
$svcPkgDir  = Join-Path $pkgDir "LogFetcherPkg"
$codeDir    = Join-Path $svcPkgDir "Code"

Write-Host "=== FabricShark Build and Deploy ===" -ForegroundColor Cyan
Write-Host "  Configuration:   $Configuration" -ForegroundColor Gray
Write-Host "  Target cluster:  $ClusterEndpoint" -ForegroundColor Gray
if ($Unsecured) {
    Write-Host "  Transport:       UNSECURED (plain HTTP, no cert, mTLS gate off)" -ForegroundColor Yellow
} else {
    Write-Host "  Cert subject:    $CertFindValue" -ForegroundColor Gray
}

if (-not $SkipBuild) {
    Write-Host "`n--- Build ---" -ForegroundColor Cyan

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "dotnet CLI not found on PATH. Install the .NET 10 SDK first: winget install Microsoft.DotNet.SDK.10"
    }

    if (Test-Path $codeDir) {
        Write-Host "Cleaning $codeDir..." -ForegroundColor Yellow
        Remove-Item $codeDir -Recurse -Force
    }

    # Clear any compressed packages a previous -CompressPackage deploy left behind.
    if (Test-Path $svcPkgDir) {
        Get-ChildItem $svcPkgDir -Filter "*.zip" -ErrorAction SilentlyContinue | Remove-Item -Force
    }

    Write-Host "Publishing LogFetcher (self-contained, win-x64)..." -ForegroundColor Yellow
    # Setup.bat + Enable-ClientCertNegotiation.ps1 are copied into Code by the csproj, so the
    # SetupEntryPoint scripts ship inside the published Code package automatically.
    dotnet publish $svcProj -c $Configuration -r win-x64 --self-contained true -o $codeDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }

    Write-Host "Assembling SF package layout..." -ForegroundColor Yellow
    New-Item -ItemType Directory -Force -Path $svcPkgDir | Out-Null
    Copy-Item (Join-Path $svcPkgRoot "ServiceManifest.xml") -Destination $svcPkgDir -Force
    Copy-Item (Join-Path $appPkgRoot "ApplicationManifest.xml") -Destination $pkgDir -Force

    if ($Unsecured) {
        Write-Host "Rewriting package for an unsecured (plain HTTP, no cert) deploy..." -ForegroundColor Yellow
        ConvertTo-UnsecuredPackage `
            -ServiceManifestPath (Join-Path $svcPkgDir "ServiceManifest.xml") `
            -ApplicationManifestPath (Join-Path $pkgDir "ApplicationManifest.xml")
    }
}
else {
    Write-Host "`n--- Build skipped (-SkipBuild) ---" -ForegroundColor Cyan
    if (-not (Test-Path (Join-Path $pkgDir "ApplicationManifest.xml"))) {
        throw "Cannot skip build -- no existing package at $pkgDir. Run without -SkipBuild first."
    }
}

Write-Host "`n--- Deploy ---" -ForegroundColor Cyan
$deployArgs = @{
    ClusterEndpoint               = $ClusterEndpoint
    Configuration                 = $Configuration
    CertFindValue                 = $CertFindValue
    InstanceCount                 = $InstanceCount
    RequireClientCert             = $RequireClientCert
    AllowedClientCertThumbprints  = $AllowedClientCertThumbprints
    AllowedClientCertIssuers      = $AllowedClientCertIssuers
    ClusterName                   = $ClusterName
}
if ($ReverseProxyCertThumbprints) { $deployArgs.ReverseProxyCertThumbprints = $ReverseProxyCertThumbprints }
if ($ReverseProxyCertSubject)     { $deployArgs.ReverseProxyCertSubject     = $ReverseProxyCertSubject }
if ($PublicPathBase)              { $deployArgs.PublicPathBase              = $PublicPathBase }
if ($ServerCertThumbprint)   { $deployArgs.ServerCertThumbprint   = $ServerCertThumbprint }
if ($ClientCertThumbprint)   { $deployArgs.ClientCertThumbprint   = $ClientCertThumbprint }
if ($UseAAD)                 { $deployArgs.UseAAD = $true }
if ($UseAADServicePrincipal) { $deployArgs.UseAADServicePrincipal = $true }
if ($AadClusterResource)     { $deployArgs.AadClusterResource     = $AadClusterResource }
if ($SecurityToken)          { $deployArgs.SecurityToken          = $SecurityToken }
if ($Unsecured)              { $deployArgs.Unsecured = $true }

& (Join-Path $scriptDir "Deploy-ServiceFabricApp.ps1") @deployArgs
