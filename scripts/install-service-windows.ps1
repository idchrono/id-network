# Install idnet-client-win as a LocalSystem Windows service (the idnet-client-linux / -macos service-mode analogue).
# The config is the whole setup (node key + network PSK inside) — nothing else to configure; --Config takes
# a saved config FILE or a one-time join link URL from the server's web UI (the link burns on first fetch).
#
#   powershell -ExecutionPolicy Bypass -File scripts\install-service-windows.ps1 --config <FILE|URL> [options]
#   ... --remove                    stop + remove it
#
# Re-running updates the service in place. Use --dry-run to preview without touching the system (no admin needed).

param(
    [string]$Config,           # REQUIRED on install: web-UI-generated client config FILE or one-time join link URL
    [string]$Bin,              # built idnet-client-win.exe; default ./artifacts/idnet-client-win.exe (built if missing)
    [int]$WebPort = 0,         # embedded web UI port; 0 = default 8788; -1 = disabled
    [string]$WebHost = "127.0.0.1",   # web UI bind address
    [string]$WebToken,          # UI token; empty = generated + printed to the console log on start
    [switch]$Stealth,           # force anti-DPI obfuscation on
    [switch]$DryRun,            # print what would happen; make no changes and need no admin
    [switch]$Remove,            # stop/disable/remove the service
    [switch]$PurgeData          # with --remove: delete LocalSystem's client state too
)

$ErrorActionPreference = "Stop"
$serviceName  = "idnet-client-win"
$installDir   = "C:\Program Files\idnet"
$localSysState = "C:\Windows\System32\config\systemprofile\AppData\Local\idnet"   # %LOCALAPPDATA% of LocalSystem

function Usage {
    @"
Options:
  -Config FILE|URL   REQUIRED on install: the server web UI's one-time join link, or a saved client config file
                     (either carries the device key + network PSK)
  -Bin PATH          built idnet-client-win.exe (default ./artifacts/idnet-client-win.exe; runs scripts/build.ps1 if absent)
  -WebPort PORT      embedded web UI port (default 8788); pass -1 to disable it
  -WebHost HOST      web UI bind address (default 127.0.0.1)
  -WebToken CODE     UI token (default: generated and printed to the console log on start)
  -Stealth           force anti-DPI obfuscation on

Every connection routes ALL of this host's traffic through the mesh's advertised exit node (full tunnel).
  -DryRun            print what would happen; make no changes and need no admin
  -Remove            stop/disable/remove the service (add -PurgeData to also delete LocalSystem's client state)
  -PurgeData         with -Remove: delete $localSysState too

Examples:
  powershell scripts\install-service-windows.ps1 --Config 'http://vps.example.com:8787/join/AbC…'
  powershell scripts\install-service-windows.ps1 --Config C:\idnet\office.json -WebPort 9000
  powershell scripts\install-service-windows.ps1 --Remove

The service runs as LocalSystem (Wintun adapter + routing need elevation). Its console output goes nowhere by
default — run it from an elevated terminal first to see the web UI token, or pass -WebToken. State lives under
$localSysState while running as a service (%LOCALAPPDATA% of LocalSystem).
"@
}

function Test-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not $DryRun -and -not (Test-Admin)) { Write-Error "must run as administrator, or use -DryRun to preview." ; exit 1 }

# ---- remove path -----------------------------------------------------------------------
if ($Remove) {
    Write-Host "== removing the ${serviceName} service =="
    if (-not $DryRun) { Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue | Out-Null; sc.exe delete $serviceName 2>$null | Out-Null }
    else              { Write-Host "+ Stop-Service $serviceName ; sc.exe delete $serviceName" }
    if ($PurgeData) {
        Write-Host "--purge-data: deleting LocalSystem's client state"
        if (-not $DryRun) { Remove-Item -Recurse -Force $localSysState -ErrorAction SilentlyContinue } else { Write-Host "+ remove '$localSysState'" }
    } else {
        Write-Host "(kept $localSysState — pass -PurgeData to delete it)"
    }
    Write-Host "removed."
    exit 0
}

if (-not $Config) { Usage ; Write-Error "-Config FILE|URL is required (the join link / client config carries the key + PSK)." ; exit 2 }

# ---- resolve the binary ------------------------------------------------------------------
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $Bin) { $candidate = Join-Path $repoRoot "artifacts/idnet-client-win.exe"; if (Test-Path $candidate) { $Bin = $candidate } }
if (-not $Bin -or -not (Test-Path $Bin)) {
    Write-Host "== building idnet-client-win (no prebuilt binary found) =="
    & powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot "scripts/build.ps1")
    if ($LASTEXITCODE -ne 0) { Write-Error "build failed — pass -Bin PATH to a built idnet-client-win.exe." ; exit 1 }
    $Bin = Join-Path $repoRoot "artifacts/idnet-client-win.exe"
}

# ---- program arguments (raw values — they go into run.ps1, not the service definition) -----
$clientArgs = @("--config", $Config)
if ($Stealth) { $clientArgs += "--stealth" }
if ($WebPort -ne -1) {
    if ($WebPort -gt 0) { $clientArgs += @("--web", "$WebPort") } else { $clientArgs += "--web" }
    if ($WebHost)       { $clientArgs += @("--web-host", $WebHost) }
    if ($WebToken)      { $clientArgs += @("--web-token", $WebToken) }
}

# Escape a value as a PowerShell single-quoted literal (embedded quotes doubled).
function ConvertTo-PsLiteral([string]$value) { "'" + $value.Replace("'", "''") + "'" }

# ---- install path ------------------------------------------------------------------------
$installedBin = Join-Path $installDir "idnet-client-win.exe"
Write-Host "== installing ${serviceName} (LocalSystem, auto-start) =="
if ($DryRun) { Write-Host "+ mkdir '$installDir' ; copy '$Bin' -> '$installedBin'" }
else         { New-Item -ItemType Directory -Force $installDir | Out-Null; Copy-Item $Bin $installedBin -Force }

# wintun.dll must sit next to the executable (the default DllImport search path covers that).
if ($DryRun) { Write-Host "+ copy '$(Join-Path (Split-Path $Bin) wintun.dll)' -> '$installDir' (when present)" }
elseif ((Test-Path (Join-Path (Split-Path $Bin) "wintun.dll"))) { Copy-Item (Join-Path (Split-Path $Bin) "wintun.dll") $installDir -Force }

# The service runs a generated entrypoint (run.ps1) next to the exe instead of carrying the client arguments in its own
# definition — arbitrary values (join-link URLs with & or % etc.) stay out of the SCM's binPath quoting, and re-running
# this script regenerates it. Arguments are single-quoted literals; embedded quotes are doubled.
$runScript = Join-Path $installDir "run.ps1"
$powershellExe = Join-Path $env:SystemRoot "System32\WindowsPowerShell\v1.0\powershell.exe"
$argLines = ($clientArgs | ForEach-Object { "    $(ConvertTo-PsLiteral $_)" }) -join ",`n"

$runScriptContent = @"
# Generated by scripts\install-service-windows.ps1 -- do not edit; re-run the installer to change arguments.
`$exe = $(ConvertTo-PsLiteral $installedBin)
`$clientArgs = @(
$argLines
)
if (-not (Test-Path -LiteralPath `$exe)) { exit 1 }
& `$exe @clientArgs
exit `$LASTEXITCODE
"@

Write-Host "-- service entrypoint: $runScript"
if ($DryRun) { Write-Host "+ write '$runScript' (carries the client arguments):`n$($runScriptContent.TrimEnd())" }
else         { Set-Content -Path $runScript -Value $runScriptContent -Encoding UTF8 }

# The service definition itself carries no user data — just powershell.exe + the fixed entrypoint path.
$binPath = "`"$powershellExe`" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$runScript`""
Write-Host "-- binPath: $binPath"
if ($DryRun) { Write-Host "+ New-Service '$serviceName' (LocalSystem, Automatic) ; Start-Service" }
else {
    # Re-running updates in place: stop + delete first so the new binary/run.ps1 take effect. A fresh machine has no
    # service yet — both calls are then harmless no-ops.
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue | Out-Null
    sc.exe delete $serviceName 2>$null | Out-Null; Start-Sleep -Milliseconds 500   # give the SCM a beat to drop it
    New-Service -Name $serviceName -BinaryPathName $binPath -StartupType Automatic `
        -DisplayName "idnet mesh client" -Description "idnet full-tunnel mesh client (Wintun TUN + IP Helper routing)" | Out-Null
    Start-Service -Name $serviceName
}

Write-Host "done."
@"

  status : Get-Service idnet-client-win        (or: sc.exe query idnet-client-win)
  stop   : Stop-Service idnet-client-win
  remove : powershell scripts\install-service-windows.ps1 --Remove
$(if ($WebPort -ne -1) { "  web ui : the token is printed to the service's console log on start (or pass -WebToken)." })
"@
