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
    [string]$WebToken,          # UI token; empty = generated + persisted to web-token.txt beside the exe (service mode)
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
  -WebToken CODE     UI token (default: generated and persisted to web-token.txt in service mode)
  -Stealth           force anti-DPI obfuscation on

Every connection routes ALL of this host's traffic through the mesh's advertised exit node (full tunnel).
  -DryRun            print what would happen; make no changes and need no admin
  -Remove            stop/disable/remove the service (add -PurgeData to also delete LocalSystem's client state);
                     keeps C:\Program Files\idnet (exe, service-args.json, web-token.txt, wintun.dll) — delete the folder manually if unwanted
  -PurgeData         with -Remove: delete $localSysState too

Examples:
  powershell scripts\install-service-windows.ps1 --Config 'http://vps.example.com:8787/join/AbC…'
  powershell scripts\install-service-windows.ps1 --Config C:\idnet\office.json -WebPort 9000
  powershell scripts\install-service-windows.ps1 --Remove

The service runs the exe directly with --service (SCM dispatch); its arguments live in service-args.json beside it.
It runs as LocalSystem (Wintun adapter + routing need elevation). Its console output goes nowhere by
default — in service mode an auto-generated web UI token is persisted to web-token.txt beside the exe
(SYSTEM/Administrators only), or pass -WebToken. State lives under
$localSysState while running as a service (%LOCALAPPDATA% of LocalSystem).
"@
}

function Test-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# parameter hygiene first — bad arguments should error even without elevation
if ($WebPort -lt -1) { Write-Error "-WebPort $WebPort is invalid — pass a port number, 0 for the default 8788, or -1 to disable the web UI." }
if ($WebPort -eq -1 -and ($WebHost -ne "127.0.0.1" -or $WebToken)) { Write-Warning "-WebPort -1 disables the web UI — ignoring -WebHost/-WebToken." }

if (-not $DryRun -and -not (Test-Admin)) { Write-Error "must run as administrator, or use -DryRun to preview." }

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

if (-not $Config) { Usage ; Write-Error "-Config FILE|URL is required (the join link / client config carries the key + PSK)." }

# the service's CWD is C:\Windows\System32 — a relative config path would break there; embed it as absolute (URLs pass through)
if ($Config -notmatch '^https?://') {
    if (-not (Test-Path $Config)) { Write-Error "-Config '$Config' does not exist — pass a saved config file path or a join-link URL." }
    $Config = (Resolve-Path $Config).Path
}

# ---- resolve the binary ------------------------------------------------------------------
$repoRoot = Split-Path -Parent $PSScriptRoot
$binSupplied = $PSBoundParameters.ContainsKey('Bin')
if ($binSupplied) {
    # an explicitly passed -Bin must exist — no silent build fallback (a typo'd path would otherwise install the default artifact)
    if (-not (Test-Path $Bin)) { Write-Error "-Bin '$Bin' does not exist — pass -Bin PATH to a built idnet-client-win.exe." }
}
else {
    if (-not $Bin) { $candidate = Join-Path $repoRoot "artifacts/idnet-client-win.exe"; if (Test-Path $candidate) { $Bin = $candidate } }
    if (-not $Bin -or -not (Test-Path $Bin)) {
        Write-Host "== building idnet-client-win (no prebuilt binary found) =="
        & powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot "scripts/build.ps1")
        if ($LASTEXITCODE -ne 0) { Write-Error "build failed — pass -Bin PATH to a built idnet-client-win.exe." }
        $Bin = Join-Path $repoRoot "artifacts/idnet-client-win.exe"
    }
}

# ---- program arguments (raw values — they go into service-args.json, not the service definition) -----
$clientArgs = @("--config", $Config)
if ($Stealth) { $clientArgs += "--stealth" }
if ($WebPort -ne -1) {
    if ($WebPort -gt 0) { $clientArgs += @("--web", "$WebPort") } else { $clientArgs += "--web" }
    if ($WebHost)       { $clientArgs += @("--web-host", $WebHost) }
    if ($WebToken)      { $clientArgs += @("--web-token", $WebToken) }
}

# ---- install path ------------------------------------------------------------------------
$installedBin = Join-Path $installDir "idnet-client-win.exe"
Write-Host "== installing ${serviceName} (LocalSystem, auto-start) =="

# Re-running updates in place: stop + delete the old service FIRST — a running service holds the exe image locked and
# Copy-Item -Force would abort. A fresh machine has no service yet — both calls are then harmless no-ops. A machine
# updated from the old powershell-stage scheme also loses its orphaned run.ps1 here.
if ($DryRun) {
    Write-Host "+ Stop-Service $serviceName ; sc.exe delete $serviceName"
    Write-Host "+ remove '$(Join-Path $installDir 'run.ps1')' if present (orphaned entrypoint of the old powershell-stage scheme)"
}
else {
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue | Out-Null
    sc.exe delete $serviceName 2>$null | Out-Null
    # poll until the SCM drops the deleted name (~10 s max), then proceed — New-Service below fails loudly if it lingers
    for ($i = 0; $i -lt 40 -and (Get-Service -Name $serviceName -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
    Remove-Item (Join-Path $installDir "run.ps1") -ErrorAction SilentlyContinue
}

if ($DryRun) { Write-Host "+ mkdir '$installDir' ; copy '$Bin' -> '$installedBin'" }
else         { New-Item -ItemType Directory -Force $installDir | Out-Null; Copy-Item $Bin $installedBin -Force }

# wintun.dll must sit next to the executable (the default DllImport search path covers that).
if ($DryRun) { Write-Host "+ copy '$(Join-Path (Split-Path $Bin) wintun.dll)' -> '$installDir' (when present)" }
elseif ((Test-Path (Join-Path (Split-Path $Bin) "wintun.dll"))) { Copy-Item (Join-Path (Split-Path $Bin) "wintun.dll") $installDir -Force }

# The client arguments travel in a generated service-args.json beside the exe instead of the service definition —
# secrets/URLs with & or % never touch the SCM's binPath quoting (JSON strings are data, not code), and re-running
# this script regenerates it. An empty web-token.txt is pre-created for the service to persist an auto-generated
# web UI token into, so the operator can retrieve it without a service console.
$argsFile  = Join-Path $installDir "service-args.json"
$tokenFile = Join-Path $installDir "web-token.txt"
$argsJson  = ConvertTo-Json -InputObject $clientArgs -Compress

Write-Host "-- service args file: $argsFile ; web token file: $tokenFile"
if ($DryRun) {
    Write-Host "+ write '$argsFile' (carries the client arguments):`n$argsJson"
    Write-Host "+ write empty '$tokenFile' (the service fills it in when it auto-generates the web token)"
    foreach ($file in @($argsFile, $tokenFile)) {
        Write-Host "+ icacls `"$file`" /inheritance:r /grant:r `"*S-1-5-18:F`" `"*S-1-5-32-544:F`" (SYSTEM + Administrators only — the file carries the join link / token)"
    }
}
else {
    Set-Content -Path $argsFile -Value $argsJson -Encoding UTF8
    New-Item -ItemType File -Path $tokenFile -Force | Out-Null
    # best-effort: the join link / web token inside these files must not be world-readable (SIDs, locale-independent)
    foreach ($file in @($argsFile, $tokenFile)) {
        icacls $file /inheritance:r /grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "icacls $file failed (exit $LASTEXITCODE) — $file keeps the inherited Program Files ACL." }
    }
}

# The service definition itself carries no user data — just the exe + its fixed --service switch (the SCM dispatcher
# lives inside the exe; the client arguments live in service-args.json beside it).
$binPath = "`"$installedBin`" --service"
Write-Host "-- binPath: $binPath"
if ($DryRun) {
    Write-Host "+ New-Service '$serviceName' (LocalSystem, Automatic) ; Start-Service"
    Write-Host "+ sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/5000"
    Write-Host "+ sc.exe failureflag $serviceName 1"
}
else {
    New-Service -Name $serviceName -BinaryPathName $binPath -StartupType Automatic `
        -DisplayName "idnet mesh client" -Description "idnet full-tunnel mesh client (Wintun TUN + IP Helper routing)" | Out-Null
    # best-effort: auto-restart the tunnel after a client crash (reset= clears the failure counter after a day)
    sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/5000 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "sc.exe failure $serviceName failed (exit $LASTEXITCODE) — the service will not auto-restart after a crash." }
    # best-effort: run the same actions when the service stops itself with an error (the self-update restart reports
    # STOPPED with (1066, specific 1) — a non-crash failure the SCM ignores unless this flag is set)
    sc.exe failureflag $serviceName 1 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "sc.exe failureflag $serviceName failed (exit $LASTEXITCODE) — the service will not auto-restart after a self-update." }
    Start-Service -Name $serviceName
}

Write-Host @"
done.

  status : Get-Service idnet-client-win        (or: sc.exe query idnet-client-win)
  stop   : Stop-Service idnet-client-win
  remove : powershell scripts\install-service-windows.ps1 --Remove
$(if ($WebPort -ne -1) { "  web ui : an auto-generated token is persisted to $installDir\web-token.txt (or pass -WebToken)." })
"@
