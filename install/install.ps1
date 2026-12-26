# idnet client GitHub Release installer (spec #386) - self-contained, safe to pipe into `iex`. Hardened for
# `irm | iex` by spec #462: pure ASCII, TLS 1.2 on Windows PowerShell, no session leak, and the host stays open.
#
#   [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
#   $env:IDNET_JOIN = 'https://<server>/join/<token>'; [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
#
# Reads the official signed release manifest (GitHub Releases, stable channel - releases/latest skips prereleases),
# selects the win-x64 artifact, downloads and SHA-256 verifies it, then hands over to the client's own
# `install-service` (registers the Windows service and restarts it). Re-running the command updates the client in
# place. Keep this file pure ASCII (every byte below 0x80): Windows PowerShell 5.1 reads BOM-less scripts in the ANSI
# code page, where a non-ASCII character can break parsing of a saved copy.
param(
    [string]$Join = $env:IDNET_JOIN,
    [switch]$DryRun
)

function Test-IdnetAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Invoke-IdnetInstaller([string]$Path, [string[]]$Arguments) {
    & $Path @Arguments | Out-Host
    return $LASTEXITCODE
}

function Install-Idnet([string]$Join, [switch]$DryRun) {
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    }
    $ManifestUrl = 'https://github.com/idchrono/id-network/releases/latest/download/manifest.json'

    if (-not (Test-IdnetAdministrator)) {
        throw 'installing the idnet client needs an elevated PowerShell - re-run this command as administrator.'
    }

    try {
        $response = Invoke-WebRequest -Uri $ManifestUrl -UseBasicParsing
    }
    catch {
        throw "could not fetch the official release manifest from $ManifestUrl - check your connection."
    }

    try {
        # Windows PowerShell 5.1: GitHub serves manifest.json as application/octet-stream, so .Content is a byte[] -
        # [string] on it would yield a space-separated decimal byte string, not the JSON. Decode it as UTF-8 instead.
        $raw = if ($response -is [string]) { $response } elseif ($response.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($response.Content) } else { [string]$response.Content }
        $manifest = $raw | ConvertFrom-Json
    }
    catch {
        throw "malformed release manifest from $ManifestUrl."
    }

    if ($null -eq $manifest -or -not $manifest.latest -or $null -eq $manifest.versions) {
        throw "malformed release manifest from $ManifestUrl."
    }

    $latest = [string]$manifest.latest
    $release = @($manifest.versions) | Where-Object { [string]$_.version -eq $latest } | Select-Object -First 1
    if ($null -eq $release) {
        throw "malformed release manifest from ${ManifestUrl}: the latest release entry $latest is missing."
    }

    $artifact = @($release.artifacts) | Where-Object { [string]$_.platform -eq 'win-x64' } | Select-Object -First 1
    if ($null -eq $artifact) {
        throw "no idnet client artifact for win-x64 in release $latest - download a build manually."
    }

    $url = [string]$artifact.url
    $sha256 = ([string]$artifact.sha256).ToLowerInvariant()
    $file = [string]$artifact.file
    if (-not $url -or -not $sha256 -or -not $file) {
        throw "malformed release manifest from ${ManifestUrl}: the win-x64 artifact is missing its url, file or sha256."
    }
    if (-not $url.StartsWith('https://', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "refusing to download win-x64 from a non-https URL ($url)."
    }
    if ($sha256 -notmatch '^[0-9a-f]{64}$') {
        throw "malformed sha256 for win-x64 in the release manifest."
    }

    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("idnet-client-" + [guid]::NewGuid().ToString('N') + ".exe")
    try {
        Write-Host "installing idnet v$latest for win-x64 from GitHub Releases"
        try {
            Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing
        }
        catch {
            throw "could not download $url - check your connection."
        }

        try {
            $actual = (Get-FileHash -Algorithm SHA256 -Path $tmp).Hash
        }
        catch {
            throw "could not compute the SHA-256 of the downloaded file $url."
        }
        if (-not $actual) {
            throw "could not compute the SHA-256 of the downloaded file $url."
        }
        $actual = $actual.ToLowerInvariant()
        if ($actual -ne $sha256) {
            throw "checksum mismatch for $url (expected $sha256, got $actual) - nothing was installed."
        }

        $installerArgs = @('install-service')
        if ($Join) { $installerArgs += @('--join', $Join) }
        if ($DryRun) { $installerArgs += '--dry-run' }

        Invoke-IdnetInstaller -Path $tmp -Arguments $installerArgs
    }
    finally {
        Remove-Item -Force $tmp -ErrorAction SilentlyContinue
    }
}

try { $global:LASTEXITCODE = Install-Idnet -Join $Join -DryRun:$DryRun }
catch { [Console]::Error.WriteLine("error: $($_.Exception.Message) - see https://github.com/idchrono/id-network/releases/latest"); $global:LASTEXITCODE = 1 }
finally { Remove-Item Function:\Install-Idnet, Function:\Test-IdnetAdministrator, Function:\Invoke-IdnetInstaller -ErrorAction SilentlyContinue }
if ($MyInvocation.MyCommand.Path) { exit $LASTEXITCODE }
