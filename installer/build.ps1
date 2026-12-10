# Builds the Agent Factory installer: publishes a self-contained single-file AgentFactory.exe (win-x64, no
# .NET runtime needed on the target) and wraps it in a per-user MSI. The version comes from <Version> in
# src/AgentFactory.App/AgentFactory.App.csproj, so the app and the MSI never disagree.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File installer/build.ps1
#
# Output: artifacts/AgentFactory-<version>.msi (artifacts/ is git-ignored).
#
# Code signing (optional; without it the build says UNSIGNED and goes on). The exe is signed before it goes into
# the MSI, then the MSI itself. Configure one of:
#   AGENTFACTORY_SIGN_THUMBPRINT  SHA1 thumbprint of a code signing certificate in Cert:\CurrentUser\My
#                                 (a Certum SimplySign cloud certificate appears there while SimplySign Desktop
#                                 is connected)
#   AGENTFACTORY_SIGN_PFX         path to a .pfx, with its password in AGENTFACTORY_SIGN_PFX_PASSWORD
#   AGENTFACTORY_SIGN_TIMESTAMP   RFC 3161 timestamp server (default http://time.certum.pl)
# signtool.exe comes from the Microsoft.Windows.SDK.BuildTools NuGet package (see the wixproj).
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $root 'src/AgentFactory.App/AgentFactory.App.csproj'
$version = ([xml](Get-Content $appProject)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> in $appProject" }

$publishDir = Join-Path $root 'artifacts/publish/'
$artifacts = Join-Path $root 'artifacts'
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }

$wixproj = Join-Path $PSScriptRoot 'AgentFactory.Installer.wixproj'
$thumbprint = $env:AGENTFACTORY_SIGN_THUMBPRINT
$pfx = $env:AGENTFACTORY_SIGN_PFX
$timestamp = if ($env:AGENTFACTORY_SIGN_TIMESTAMP) { $env:AGENTFACTORY_SIGN_TIMESTAMP } else { 'http://time.certum.pl' }
$signing = [bool]($thumbprint -or $pfx)
# The TSA stays http: an RFC 3161 timestamp is itself signed by the TSA, so the transport adds nothing to trust
# (audit GEM-16 suggested https; Certum documents the http endpoint).
$importedThumbprint = $null
# Everything after the PFX import runs inside try, so a failed restore or a missing signtool still removes the imported
# private key from the user's store (agy code review M-10).
try {
if (-not $thumbprint -and $pfx) {
    # The PFX password never goes onto signtool's command line, where process listings and audit logs see it
    # (audit C-09, GEM-16): the certificate is imported into the user's store for this build and removed after.
    $password = if ($env:AGENTFACTORY_SIGN_PFX_PASSWORD) { ConvertTo-SecureString $env:AGENTFACTORY_SIGN_PFX_PASSWORD -AsPlainText -Force } else { New-Object System.Security.SecureString }
    $cert = Import-PfxCertificate -FilePath $pfx -CertStoreLocation Cert:\CurrentUser\My -Password $password
    $thumbprint = $cert.Thumbprint
    $importedThumbprint = $cert.Thumbprint
}
$signtool = $null
# The SDK folder's version as a number: by text "10.0.9…" would sort above "10.0.26…" (agy code review L-18).
function Get-SdkVersion([string]$path) {
    foreach ($part in ($path -split '[\\/]')) { $v = $null; if ([version]::TryParse($part, [ref]$v)) { return $v } }
    return [version]'0.0'
}
if ($signing) {
    dotnet restore $wixproj | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "restore of the installer project failed ($LASTEXITCODE)" }
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $signtool = Get-ChildItem (Join-Path $packages 'microsoft.windows.sdk.buildtools') -Recurse -Filter signtool.exe |
        Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
        Sort-Object { Get-SdkVersion $_.FullName } -Descending | Select-Object -First 1
    if (-not $signtool) { throw "signtool.exe not found in the Microsoft.Windows.SDK.BuildTools package under $packages" }
}

function Invoke-Sign([string]$file) {
    $signArgs = @('sign', '/fd', 'sha256', '/tr', $timestamp, '/td', 'sha256', '/d', 'Agent Factory')
    $signArgs += @('/sha1', $thumbprint)
    & $signtool.FullName @signArgs $file
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $file ($LASTEXITCODE)" }
    $sig = Get-AuthenticodeSignature $file
    # Signed but not valid (untrusted chain, hash mismatch) is a failed build, not a note (agy code review M-11).
    if ($sig.Status -ne 'Valid') { throw "Signature of $(Split-Path -Leaf $file) is $($sig.Status), not Valid." }
    Write-Host "Signed $(Split-Path -Leaf $file): $($sig.SignerCertificate.Subject) [$($sig.Status)]" -ForegroundColor Green
}

Write-Host "Publishing Agent Factory $version ..." -ForegroundColor Cyan
dotnet publish $appProject -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
if ($signing) { Invoke-Sign (Join-Path $publishDir 'AgentFactory.exe') }

Write-Host "Building MSI ..." -ForegroundColor Cyan
dotnet build $wixproj -c Release "-p:ProductVersion=$version" "-p:PublishDir=$publishDir" -o $artifacts
if ($LASTEXITCODE -ne 0) { throw "MSI build failed ($LASTEXITCODE)" }

$msi = Join-Path $artifacts "AgentFactory-$version.msi"
if (-not (Test-Path $msi)) { throw "Expected $msi was not produced" }
if ($signing) { Invoke-Sign $msi }
else {
    Write-Warning "UNSIGNED: no AGENTFACTORY_SIGN_THUMBPRINT / AGENTFACTORY_SIGN_PFX. Unsigned builds get flagged by antivirus heuristics (Bitdefender quarantined one, 2026-11-20)."
}
Write-Host "Done: $msi" -ForegroundColor Green
}
finally {
    if ($importedThumbprint) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$importedThumbprint" -ErrorAction SilentlyContinue }
}
