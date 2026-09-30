# Register idnet-client-win as the handler for the idnet:// URL scheme (plan join-links; the Windows analogue of
# scripts/url-scheme.sh). After this, a server's "Open in idnet app" button (idnet://join?url=<config url>) opens the
# desktop client: a fresh instance imports + connects like --config <url>; if an instance is already running the URL is
# handed to it over its named pipe and the fresh process exits.
#
# It writes HKCU:\Software\Classes\idnet (per-user — no admin needed). Re-running updates in place; use -Remove to unregister.

param(
    [switch]$Remove,   # remove the scheme handler (unregister idnet:// for this user)
    [string]$Bin       # built idnet-client-win.exe; default: PATH first, then ./artifacts/idnet-client-win.exe
)

$ErrorActionPreference = "Stop"
$keyPath  = "HKCU:\Software\Classes\idnet"
$binName  = "idnet-client-win.exe"

function Usage {
    @"
Options:
  -Remove   remove the scheme handler (unregister idnet:// for this user)
  -Bin PATH built idnet-client-win.exe (default: first match in PATH, then ./artifacts/idnet-client-win.exe)
"@
}

if ($Remove) {
    Write-Host "== removing the idnet:// scheme handler =="
    if (Test-Path $keyPath) { Remove-Item -Recurse -Force $keyPath } else { Write-Host "(not registered — nothing to do)" }
    Write-Host "removed."
    exit 0
}

# Resolve the binary: PATH first, then the repo's artifacts (a local checkout install).
if (-not $Bin) {
    $cmd = Get-Command $binName -ErrorAction SilentlyContinue
    if ($cmd) { $Bin = $cmd.Source }
}
if (-not $Bin) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $candidate = Join-Path $repoRoot "artifacts/$binName"
    if (Test-Path $candidate) { $Bin = $candidate }
}
if (-not $Bin -or -not (Test-Path $Bin)) {
    Write-Error "'$binName' not found in PATH or ./artifacts — build it first (scripts/build.ps1), install it, or pass -Bin."
    exit 1
}

Write-Host "== registering the idnet:// URL scheme (exe: $Bin) =="
New-Item -Path $keyPath -Force | Out-Null
Set-ItemProperty -Path $keyPath -Name "(Default)" -Value "(URL Protocol)"
Set-ItemProperty -Path $keyPath -Name "URL Protocol" -Value ""   # the empty marker value browsers look for
$cmdKey = Join-Path $keyPath "command"
New-Item -Path $cmdKey -Force | Out-Null
# %1 is where Windows substitutes the full idnet:// URL — exactly what --config accepts as a bare argument.
Set-ItemProperty -Path $cmdKey -Name "(Default)" -Value "`"$Bin`" `"%1`""

Write-Host "done."
@"

  check  : (Get-ItemProperty HKCU:\Software\Classes\idnet\command).'(Default)'   (should print the exe path followed by "%1")
  try    : open a server join link in a browser -> "Open in idnet app"
  remove : powershell scripts\url-scheme-windows.ps1 -Remove
"@
