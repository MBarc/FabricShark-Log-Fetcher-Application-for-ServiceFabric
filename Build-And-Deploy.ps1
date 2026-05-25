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
    [Parameter(Mandatory = $true)]
    [string]$CertFindValue,

    [string]$ClusterEndpoint = "localhost:19000",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    # FabricShark application parameters (forwarded to the deploy script).
    [string]$InstanceCount = "-1",
    [string]$RequireClientCert = "true",
    [string]$AllowedClientCertThumbprints = "",
    [string]$AllowedClientCertIssuers = "",
    [string]$ClusterName = "",

    # Optional secured-cluster auth params (forwarded to the deploy script).
    [string]$ServerCertThumbprint,
    [string]$ClientCertThumbprint,
    [switch]$UseAAD,

    # Skip `dotnet publish` and package reassembly; redeploy the existing pkg directory.
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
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
Write-Host "  Cert subject:    $CertFindValue" -ForegroundColor Gray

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
if ($ServerCertThumbprint) { $deployArgs.ServerCertThumbprint = $ServerCertThumbprint }
if ($ClientCertThumbprint) { $deployArgs.ClientCertThumbprint = $ClientCertThumbprint }
if ($UseAAD)               { $deployArgs.UseAAD = $true }

& (Join-Path $scriptDir "Deploy-ServiceFabricApp.ps1") @deployArgs
