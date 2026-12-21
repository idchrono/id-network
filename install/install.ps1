# idnet client GitHub Release installer (spec #386) — self-contained, safe to pipe into `iex`.
#
#   irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
#   $env:IDNET_JOIN = 'https://<server>/join/<token>'; irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
#
# Reads the official signed release manifest (GitHub Releases, stable channel — releases/latest skips prereleases),
# selects the win-x64 artifact, downloads and SHA-256 verifies it, then hands over to the client's own
# `install-service` (registers the Windows service and restarts it). Re-running the command updates the client in
# place.
param(
    [string]$Join = $env:IDNET_JOIN,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$ManifestUrl = 'https://github.com/idchrono/id-network/releases/latest/download/manifest.json'
$ReleasesUrl = 'https://github.com/idchrono/id-network/releases/latest'

function Fail([string]$Message) {
    [Console]::Error.WriteLine("error: $Message — see $ReleasesUrl")
    exit 1
}

function Test-IdnetAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Invoke-IdnetInstaller([string]$Path, [string[]]$Arguments) {
    & $Path @Arguments
    if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

if (-not (Test-IdnetAdministrator)) {
    Fail 'installing the idnet client needs an elevated PowerShell — re-run this command as administrator.'
}

try {
    $response = Invoke-WebRequest -Uri $ManifestUrl -UseBasicParsing
}
catch {
    Fail "could not fetch the official release manifest from $ManifestUrl — check your connection."
}

try {
    $raw = if ($response -is [string]) { $response } else { [string]$response.Content }
    $manifest = $raw | ConvertFrom-Json
}
catch {
    Fail "malformed release manifest from $ManifestUrl."
}

if ($null -eq $manifest -or -not $manifest.latest -or $null -eq $manifest.versions) {
    Fail "malformed release manifest from $ManifestUrl."
}

$latest = [string]$manifest.latest
$release = @($manifest.versions) | Where-Object { [string]$_.version -eq $latest } | Select-Object -First 1
if ($null -eq $release) {
    Fail "malformed release manifest from ${ManifestUrl}: the latest release entry $latest is missing."
}

$artifact = @($release.artifacts) | Where-Object { [string]$_.platform -eq 'win-x64' } | Select-Object -First 1
if ($null -eq $artifact) {
    Fail "no idnet client artifact for win-x64 in release $latest — download a build manually."
}

$url = [string]$artifact.url
$sha256 = ([string]$artifact.sha256).ToLowerInvariant()
$file = [string]$artifact.file
if (-not $url -or -not $sha256 -or -not $file) {
    Fail "malformed release manifest from ${ManifestUrl}: the win-x64 artifact is missing its url, file or sha256."
}
if (-not $url.StartsWith('https://', [System.StringComparison]::OrdinalIgnoreCase)) {
    Fail "refusing to download win-x64 from a non-https URL ($url)."
}
if ($sha256 -notmatch '^[0-9a-f]{64}$') {
    Fail "malformed sha256 for win-x64 in the release manifest."
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("idnet-client-" + [guid]::NewGuid().ToString('N') + ".exe")
try {
    Write-Host "installing idnet v$latest for win-x64 from GitHub Releases"
    try {
        Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing
    }
    catch {
        Fail "could not download $url — check your connection."
    }

    try {
        $actual = (Get-FileHash -Algorithm SHA256 -Path $tmp).Hash
    }
    catch {
        Fail "could not compute the SHA-256 of the downloaded file $url."
    }
    if (-not $actual) {
        Fail "could not compute the SHA-256 of the downloaded file $url."
    }
    $actual = $actual.ToLowerInvariant()
    if ($actual -ne $sha256) {
        Fail "checksum mismatch for $url (expected $sha256, got $actual) — nothing was installed."
    }

    $installerArgs = @('install-service')
    if ($Join) { $installerArgs += @('--join', $Join) }
    if ($DryRun) { $installerArgs += '--dry-run' }

    Invoke-IdnetInstaller -Path $tmp -Arguments $installerArgs
}
finally {
    Remove-Item -Force $tmp -ErrorAction SilentlyContinue
}
