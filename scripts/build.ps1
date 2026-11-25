# Build the Windows client: idnet-client-win.exe, self-contained single-file into ./artifacts/, plus wintun.dll
# (WireGuard's pre-signed TUN driver — it installs itself through the API on first adapter creation) next to it.
# Mirrors scripts/build.sh for the other platforms: version stamped inside via InformationalVersion, not in the file name.
#
#   pwsh ./scripts/build.ps1 [options]        (Windows PowerShell 5.1 and pwsh both work; runs on any host — cross-builds)

param(
    [string]$Runtime = "win-x64",          # win-x64 | win-arm64
    [string]$OutDir,                        # default: <repo>/artifacts
    [string]$Version,                       # pin the version string; default $env:BUILD_VERSION or $(date) stamp
    [switch]$FrameworkDependent,            # smaller output that needs .NET on the target (default: self-contained)
    [switch]$NoCompress                     # disable single-file compression
)

$ErrorActionPreference = "Stop"

function Usage {
    @"
Build a self-contained idnet-client-win.exe into ./artifacts/ (+ wintun.dll next to it):
  the Windows mesh client: local web UI, or a headless service (Wintun TUN + IP Helper routing; `idnet-client-win --help`)

Usage: scripts/build.ps1 [options]
  -Runtime RID            win-x64 (default) | win-arm64. Cross-builds from any host with the .NET SDK.
  -OutDir DIR             output directory (default ./artifacts).
  -Version V              pin the version string instead of using the current date.
  -FrameworkDependent     emit portable (smaller) output that needs .NET installed on the target.
  -NoCompress             disable single-file compression.

The build version (YYYY.MM.DD.HHMMSS) is stamped inside via InformationalVersion, not in the file name
(precedence: -Version > $env:BUILD_VERSION > current date). wintun.dll is downloaded from wintun.net on first use
and cached next to the output; pass a prebuilt one with artifacts/wintun-<arch>.dll already present.

Output files: ./artifacts/idnet-client-win.exe, ./artifacts/wintun.dll   (copy both to any Windows machine)
"@
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = if ($OutDir) { (Resolve-Path -ErrorAction SilentlyContinue $OutDir).Path } else { Join-Path $repoRoot "artifacts" }
if (-not $outDir) { $outDir = [IO.Path]::GetFullPath($OutDir) }   # relative or not-yet-existing: resolve against the CWD
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) { Write-Error "'dotnet' not found on PATH — install the .NET SDK (https://dotnet.microsoft.com/download)." ; exit 1 }

$version = if ($Version) { $Version } elseif ($env:BUILD_VERSION) { $env:BUILD_VERSION } else { Get-Date -Format "yyyy.MM.dd.HHmmss" }
Write-Host "== building idnet-client-win for $Runtime (v$version) =="

# ---- publish ----------------------------------------------------------------------------------
# Version lives in InformationalVersion; we avoid -p:Version because its HHMMSS part exceeds the UInt16 limit enforced on
# AssemblyVersion/FileVersion. IncludeSourceRevisionInInformationalVersion=false keeps the string EXACTLY YYYY.MM.DD.HHMMSS.
$publishArgs = @(
    "publish", (Join-Path $repoRoot "src/IdNet.Client.Windows/IdNet.Client.Windows.csproj"),
    "-c", "Release", "-o", $outDir, "--nologo",
    "-p:InformationalVersion=$version",
    "-p:IncludeSourceRevisionInInformationalVersion=false",
    "-p:DebugType=none"
)
if ($FrameworkDependent) {
    $publishArgs += @("--no-self-contained")
} else {
    $compress = if ($NoCompress) { "false" } else { "true" }
    $publishArgs += @("--self-contained", "-r", $Runtime, "-p:PublishSingleFile=true", "-p:EnableCompressionInSingleFile=$compress",
                      "-p:IncludeNativeLibrariesForSelfExtract=true")  # embeds native deps (wintun.dll, e_sqlite3) -> single file
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { Write-Error "dotnet publish failed (exit $LASTEXITCODE)." ; exit 1 }

# ---- wintun.dll (WireGuard's pre-signed TUN driver; the .sys installs itself on first adapter creation) --
$arch = switch ($Runtime) { "win-x64" { "amd64" }; "win-arm64" { "arm64" }; default { Write-Error "-Runtime must be win-x64 or win-arm64 (got '$Runtime')." ; exit 1 } }
$dllDest = Join-Path $outDir "wintun.dll"

if (-not (Test-Path $dllDest)) {
    # The official build archive from wintun.net (the project's own site; the GitHub repo carries no release assets).
    $zipUrl     = "https://www.wintun.net/builds/wintun-0.14.1.zip"
    # #279: pinned SHA-256 of the published zip, verified before unpacking — every other download path in this repo
    # pins a checksum and this one ships into the signed release exe. Bump it together with any version change (the
    # mismatch error prints both hashes so the bump is mechanical); the same zip is pinned upstream by Tailscale
    # (tsconst/wintun) and Firezone, so the published artifact's identity is independently corroborated.
    $zipSha256  = "07C256185D6EE3652E09FA55C0B673E2624B565E02C4B9091C79CA7D2F24EF51"
    $stamp      = [guid]::NewGuid().ToString("N")
    $zipPath    = Join-Path $env:TEMP "idnet-wintun-0.14.1.zip"  # stable cache: a repeat build skips the download — never the verify
    $extractDir = Join-Path $env:TEMP ("idnet-wintun-extract-" + $stamp)
    Write-Host "== wintun 0.14.1 ($arch): $zipUrl =="
    $zipOk = $false
    try {
        if (Test-Path $zipPath) {
            Write-Host "== using the cached zip (still verified against the pin) =="
        } else {
            Invoke-WebRequest -Uri $zipUrl -OutFile $zipPath -UseBasicParsing
        }
        $actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
        if ($actualHash -ne $zipSha256) {
            throw "wintun zip SHA-256 MISMATCH — expected $zipSha256, got $actualHash ($zipUrl). The download is corrupt or tampered; refusing to unpack it. If the upstream build genuinely changed, bump the pin in scripts/build.ps1 together with the version."
        }
        $zipOk = $true
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $extractDir) | Out-Null
        # The archive is laid out bin/<arch>/wintun.dll; fall back to any wintun.dll of the right arch if it ever changes.
        $dllSrc = Get-ChildItem -Path $extractDir -Recurse -Filter "wintun.dll" |
            Where-Object { $_.FullName -match [regex]::Escape($arch) } | Select-Object -First 1
        if (-not $dllSrc) { throw "no wintun.dll for '$arch' inside the archive — layout changed? check https://www.wintun.net/" }
        Copy-Item $dllSrc.FullName $dllDest
    } finally {
        if (-not $zipOk) { Remove-Item $zipPath -Force -ErrorAction SilentlyContinue }  # a bad download/cache never survives the run; the verified zip stays as the cache
        if (Test-Path $extractDir) { Remove-Item $extractDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

Write-Host "done."
if ($FrameworkDependent) { Write-Host "portable binaries (.NET runtime required on target):" } else { Write-Host "standalone (no .NET required on target):" }
Write-Host "  $outDir\idnet-client-win.exe   (+ wintun.dll — keep them together)"
Write-Host ""
Write-Host "run:    idnet-client-win --config FILE|URL ...            (elevated; or install as a service:"
Write-Host "        idnet-client-win.exe install-service, and make join links clickable with"
Write-Host "        scripts/url-scheme-windows.ps1)"
