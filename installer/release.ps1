# Publishes the installer as a GitHub release, which is what installed copies update from (Core/Updates/AppUpdates.cs:
# they read the newest release of blaSkalda/agent-factory through the user's signed-in gh, download its .msi and
# install it when the app closes).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File installer/release.ps1 [-Notes "what changed"]
#
# Builds the MSI first (installer/build.ps1), then creates the tag v<version> on the remote default branch with the
# MSI attached. Run it after the version's PR is merged; a version that already has a release is refused, so bump
# <Version> in src/AgentFactory.App/AgentFactory.App.csproj first.
#
# Saved as UTF-8 with a BOM on purpose: Windows PowerShell 5.1 reads a script without one in the ANSI code page, which
# garbled the Czech default notes below.
param([string]$Notes = "", [switch]$AllowUnsigned, [string]$Python = "python")
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$repo = 'blaSkalda/agent-factory'
function Test-ReleasePrivacy([string]$Mode, [string]$Target) {
    Push-Location -LiteralPath $root
    try {
        $arguments = @('-I', (Join-Path $root 'tools/privacy.py'), $Mode)
        if ($Target) { $arguments += $Target }
        & $Python @arguments
        if ($LASTEXITCODE -ne 0) { throw "Release privacy check failed ($Mode)." }
    }
    finally { Pop-Location }
}
$appProject = Join-Path $root 'src/AgentFactory.App/AgentFactory.App.csproj'
$version = ([xml](Get-Content $appProject)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> in $appProject" }
$tag = "v$version"

# "release not found" on stderr is the expected answer here; Windows PowerShell 5.1 turns redirected native stderr
# into an error record, which $ErrorActionPreference = 'Stop' would make fatal.
$ErrorActionPreference = 'Continue'
$viewOutput = (gh release view $tag --repo $repo 2>&1 | Out-String)
$viewExit = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($viewExit -eq 0) { throw "Release $tag already exists; bump <Version> first." }
# Any other failure (gh signed out, no network) must stop here, not after a full build at `gh release create`.
if ($viewOutput -notmatch 'release not found') { throw "gh release view failed ($viewExit): $($viewOutput.Trim())" }

# The release is built from what is on GitHub: no uncommitted tracked changes, HEAD equal to the pushed default branch
# (agy code review L-18). Untracked files (local reports) do not go into the build and are ignored.
$dirty = git -C $root status --porcelain --untracked-files=no
if ($dirty) { throw "Uncommitted changes in tracked files; commit and merge them before releasing:`n$dirty" }
git -C $root fetch --quiet --no-tags origin
if ($LASTEXITCODE -ne 0) { throw "Cannot verify origin/master." }
$head = (git -C $root rev-parse HEAD).Trim()
$remote = (git -C $root rev-parse origin/master).Trim()
if ($head -ne $remote) { throw "HEAD ($head) is not origin/master ($remote); release from the merged default branch." }
Test-ReleasePrivacy 'check'

& (Join-Path $PSScriptRoot 'build.ps1')
if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed" }
$msi = Join-Path $root "artifacts/AgentFactory-$version.msi"
Test-ReleasePrivacy 'package' (Join-Path $root 'artifacts/publish/AgentFactory.exe')
$signature = (Get-AuthenticodeSignature $msi).Status
if ($signature -eq 'NotSigned') {
    # Installed copies install releases silently; an unsigned one goes out only on purpose (audit GEM-03).
    if (-not $AllowUnsigned) { throw "The installer is UNSIGNED. Sign it (installer/build.ps1) or pass -AllowUnsigned to publish it anyway." }
    Write-Warning "Publishing an UNSIGNED installer (-AllowUnsigned): antivirus software may quarantine installed copies."
}
elseif ($signature -ne 'Valid') {
    # A broken signature (HashMismatch, NotTrusted) never goes out, not even with -AllowUnsigned (agy code review M-11).
    throw "The installer's signature is $signature, not Valid."
}

if (-not $Notes) { $Notes = "Agent Factory $version. Nainstalované kopie se aktualizují samy při zavření aplikace." }
Write-Host "Publishing $tag ..." -ForegroundColor Cyan
# The notes go through a UTF-8 file, not --notes: Windows PowerShell 5.1 hands a native program's arguments over in the
# console's code page, and Czech notes arrived on GitHub as mojibake (v0.0.41 to v0.0.45 in the private repository).
$notesFile = Join-Path ([IO.Path]::GetTempPath()) "agent-factory-notes-$([guid]::NewGuid().ToString('N')).md"
[IO.File]::WriteAllText($notesFile, $Notes, (New-Object System.Text.UTF8Encoding($false)))
try {
    Test-ReleasePrivacy 'notes' $notesFile
    gh release create $tag $msi --repo $repo --target $head --title "Agent Factory $version" --notes-file $notesFile
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed ($LASTEXITCODE)" }
}
finally { Remove-Item -LiteralPath $notesFile -ErrorAction SilentlyContinue }
Write-Host "Done: https://github.com/$repo/releases/tag/$tag" -ForegroundColor Green
