# Test for the static GitHub Release PowerShell bootstrap install/install.ps1 (spec #386).
#
# PowerShell 7 harness, run by CI's script-tests-windows job (a Windows runner). Run it locally with:
#
#   pwsh -File scripts/tests/github-install.test.ps1
#
# Runs install.ps1 in a child PowerShell process per case with stubbed Invoke-WebRequest, Get-FileHash, admin check and
# artifact invocation. The assertions cover: selecting win-x64 from the official manifest, forwarding --join (from
# IDNET_JOIN) and --dry-run, refusing non-elevated runs, missing entries, malformed/unfetchable manifests (including
# the byte[] body Windows PowerShell 5.1 gets for an application/octet-stream manifest, spec #571), non-https
# URLs and SHA-256 mismatches before execution, and the `irm | iex` contract of spec #462: a refusal keeps the host
# alive with $LASTEXITCODE set, and a successful run leaves the session clean (no leftover functions, default
# $ErrorActionPreference). Prints PASS/FAIL per check; exits non-zero on failure. Requires PowerShell 7+ (pwsh).

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$installPs1 = Join-Path (Join-Path $repoRoot 'install') 'install.ps1'
$work = Join-Path ([System.IO.Path]::GetTempPath()) ('idnet-github-install-ps-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

$pwsh = [System.Environment]::ProcessPath
if (-not $pwsh) {
    $pwsh = (Get-Process -Id $PID).Path
}

$script:Fails = 0
$script:Case = 0
$script:Output = ''
$script:Rc = 0
$script:WebLog = ''
$script:InvokeLog = ''

function Write-Pass([string]$Name) { Write-Host "PASS  $Name" }
function Write-Fail([string]$Name) { Write-Host "FAIL  $Name"; $script:Fails += 1 }
function Check([string]$Name, [bool]$Condition) {
    if ($Condition) { Write-Pass $Name } else { Write-Fail $Name }
}
function Has-Text([string]$Text, [string]$Needle) {
    return $Text.IndexOf($Needle, [System.StringComparison]::Ordinal) -ge 0
}
function Read-Log([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    return [System.IO.File]::ReadAllText($Path)
}

$version = '2026.12.01.120000'
$goodHash = ('a' * 64)
$zeroHash = ('0' * 64)
$releasesUrl = 'https://github.com/idchrono/id-network/releases/latest'
$winUrl = "https://github.com/idchrono/id-network/releases/download/$version/idnet-client-win.exe"

function New-Manifest([string]$Path, [string]$ArtifactsJson) {
    $doc = '{"latest":"' + $version + '","versions":[{"version":"' + $version + '","artifacts":[' + $ArtifactsJson + ']}]}'
    [System.IO.File]::WriteAllText($Path, $doc)
}

$linuxArtifact = '{"platform":"linux-x64","file":"idnet-client-linux-x64","sha256":"' + ('b' * 64) + '","size":123,"url":"https://github.com/idchrono/id-network/releases/download/' + $version + '/idnet-client-linux-x64"}'
$winArtifact = '{"platform":"win-x64","file":"idnet-client-win.exe","sha256":"' + $goodHash + '","size":123,"url":"' + $winUrl + '"}'
$httpWinArtifact = '{"platform":"win-x64","file":"idnet-client-win.exe","sha256":"' + $goodHash + '","size":123,"url":"http://insecure.example/idnet-client-win.exe"}'

$mainManifest = Join-Path $work 'manifest.json'
New-Manifest $mainManifest ($linuxArtifact + ',' + $winArtifact)

$noWinManifest = Join-Path $work 'no-win.json'
New-Manifest $noWinManifest $linuxArtifact

$httpManifest = Join-Path $work 'http.json'
New-Manifest $httpManifest $httpWinArtifact

$badManifest = Join-Path $work 'bad.json'
[System.IO.File]::WriteAllText($badManifest, '{"latest":"' + $version + '","versions":[{"version":')

# The harness stubs the two .NET-dependent functions (admin check and artifact invocation) in an in-memory copy of
# install.ps1; the cmdlets are shadowed by the functions in cmdlet-stubs.ps1, dot-sourced by the child runner (file
# runs) and by the -Command child (iex runs).
$adminPattern = '(?ms)^function Test-IdnetAdministrator[^\r\n]*\{.*?^\}'
$installerPattern = '(?ms)^function Invoke-IdnetInstaller[^\r\n]*\{.*?^\}'
$adminStub = @'
function Test-IdnetAdministrator {
    return ($env:FAKE_ADMIN -eq '1')
}
'@
$installerStub = @'
function Invoke-IdnetInstaller([string]$Path, [string[]]$Arguments) {
    if ($env:FAKE_INVOKE_LOG) {
        [System.IO.File]::WriteAllText($env:FAKE_INVOKE_LOG, ($Arguments -join ' '))
    }
    return 0
}
'@
$source = [System.IO.File]::ReadAllText($installPs1)
if ([regex]::Matches($source, $adminPattern).Count -ne 1) { throw 'could not locate Test-IdnetAdministrator in install/install.ps1' }
if ([regex]::Matches($source, $installerPattern).Count -ne 1) { throw 'could not locate Invoke-IdnetInstaller in install/install.ps1' }
$modified = [regex]::Replace($source, $adminPattern, $adminStub.Replace('$', '$$'))
$modified = [regex]::Replace($modified, $installerPattern, $installerStub.Replace('$', '$$'))
$modifiedScript = Join-Path $work 'install-under-test.ps1'
[System.IO.File]::WriteAllText($modifiedScript, $modified)

$stubsPath = Join-Path $work 'cmdlet-stubs.ps1'
$cmdletStubs = @'
function Invoke-WebRequest {
    param([string]$Uri, [string]$OutFile, [switch]$UseBasicParsing)
    if (-not $OutFile) {
        if ($env:FAKE_MANIFEST_MODE -eq 'fail') { throw 'simulated manifest fetch failure' }
        if ($env:FAKE_MANIFEST_MODE -eq 'bytes') {
            # Windows PowerShell 5.1 reality (spec #571): GitHub serves the manifest as application/octet-stream,
            # so Invoke-WebRequest's .Content is a byte[] of the JSON, not a string.
            return [pscustomobject]@{ Content = [System.IO.File]::ReadAllBytes($env:FAKE_MANIFEST) }
        }
        return [pscustomobject]@{ Content = [System.IO.File]::ReadAllText($env:FAKE_MANIFEST) }
    }
    if ($env:FAKE_WEB_LOG) { [System.IO.File]::AppendAllText($env:FAKE_WEB_LOG, $Uri + "`n") }
    if ($env:FAKE_DOWNLOAD_MODE -eq 'fail') { throw 'simulated artifact download failure' }
    [System.IO.File]::WriteAllText($OutFile, 'artifact bytes')
}
function Get-FileHash {
    param([string]$Algorithm, [string]$Path)
    if ($env:FAKE_HASH_MODE -eq 'fail') { throw 'simulated hash failure' }
    return [pscustomobject]@{ Algorithm = $Algorithm; Hash = $env:FAKE_HASH; Path = $Path }
}
'@
[System.IO.File]::WriteAllText($stubsPath, $cmdletStubs)

$runnerPath = Join-Path $work 'runner.ps1'
$runner = @'
param([switch]$DryRun)
. $env:FAKE_STUBS
$global:LASTEXITCODE = 0
try {
    if ($DryRun) { & $env:FAKE_SCRIPT -DryRun } else { & $env:FAKE_SCRIPT }
} catch {
    [Console]::Error.WriteLine($_.ToString())
    exit 1
}
if ($LASTEXITCODE) { exit $LASTEXITCODE }
exit 0
'@
[System.IO.File]::WriteAllText($runnerPath, $runner)

function New-Case {
    $script:Case += 1
    $caseDir = Join-Path $work ("case-$($script:Case)")
    New-Item -ItemType Directory -Path $caseDir | Out-Null
    $script:WebLog = Join-Path $caseDir 'web.log'
    $script:InvokeLog = Join-Path $caseDir 'invoke.log'
    [System.IO.File]::WriteAllText($script:WebLog, '')
    [System.IO.File]::WriteAllText($script:InvokeLog, '')
    $env:FAKE_SCRIPT = $modifiedScript
    $env:FAKE_STUBS = $stubsPath
    $env:FAKE_ADMIN = '1'
    $env:FAKE_MANIFEST = $mainManifest
    $env:FAKE_MANIFEST_MODE = 'ok'
    $env:FAKE_DOWNLOAD_MODE = 'ok'
    $env:FAKE_HASH = $goodHash
    $env:FAKE_HASH_MODE = 'ok'
    $env:FAKE_WEB_LOG = $script:WebLog
    $env:FAKE_INVOKE_LOG = $script:InvokeLog
    $env:IDNET_JOIN = ''
}

function Invoke-Case {
    param([switch]$DryRun)
    $childArgs = @('-NoProfile', '-NonInteractive', '-File', $runnerPath)
    if ($DryRun) { $childArgs += '-DryRun' }
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $script:Output = (& $pwsh @childArgs 2>&1 | Out-String)
        $script:Rc = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousPreference
    }
}

# Runs a command text in a child pwsh via -Command (not -File): inside a file $MyInvocation.MyCommand.Path is the
# runner's path, so an install.ps1 file run would exit and never reach the assertions that follow the script.
function Invoke-CommandText([string]$CommandText) {
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $script:Output = (& $pwsh -NoProfile -NonInteractive -Command $CommandText 2>&1 | Out-String)
        $script:Rc = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousPreference
    }
}

$exitCode = 0
try {
    # 1. elevated success: selects win-x64 (not the earlier linux-x64 entry), forwards IDNET_JOIN and --dry-run
    New-Case
    $env:IDNET_JOIN = 'https://vpn.example.com/join/abc'
    Invoke-Case -DryRun
    $invoked = (Read-Log $script:InvokeLog).Trim()
    $fetched = Read-Log $script:WebLog
    Check 'install.ps1: elevated run selects win-x64 and hand over to install-service with --join and --dry-run' (
        $script:Rc -eq 0 -and $invoked -eq 'install-service --join https://vpn.example.com/join/abc --dry-run')
    Check 'install.ps1: reports version and platform from GitHub Releases' (Has-Text $script:Output "installing idnet v$version for win-x64 from GitHub Releases")
    Check 'install.ps1: downloaded the win-x64 artifact URL' ((Has-Text $fetched $winUrl) -and -not (Has-Text $fetched 'idnet-client-linux-x64'))

    # 2. elevated success without join/dry-run
    New-Case
    Invoke-Case
    Check 'install.ps1: no env join and no DryRun executes just install-service' (
        $script:Rc -eq 0 -and (Read-Log $script:InvokeLog).Trim() -eq 'install-service')

    # 3. non-elevated aborts before fetching anything
    New-Case
    $env:FAKE_ADMIN = '0'
    Invoke-Case
    Check 'install.ps1: a non-elevated run aborts before fetch or execution, naming elevation and releases URL' (
        $script:Rc -ne 0 -and (Read-Log $script:WebLog).Trim() -eq '' -and (Read-Log $script:InvokeLog).Trim() -eq '' -and
        (Has-Text $script:Output 'elevated PowerShell') -and (Has-Text $script:Output $releasesUrl))

    # 4. missing win-x64 entry aborts before execution
    New-Case
    $env:FAKE_MANIFEST = $noWinManifest
    Invoke-Case
    Check 'install.ps1: a missing win-x64 entry aborts before artifact execution' (
        $script:Rc -ne 0 -and (Read-Log $script:WebLog).Trim() -eq '' -and (Read-Log $script:InvokeLog).Trim() -eq '' -and
        (Has-Text $script:Output 'win-x64') -and (Has-Text $script:Output $releasesUrl))

    # 5. checksum mismatch aborts before execution
    New-Case
    $env:FAKE_HASH = $zeroHash
    Invoke-Case
    Check 'install.ps1: a SHA-256 mismatch aborts before executing anything' (
        $script:Rc -ne 0 -and (Has-Text (Read-Log $script:WebLog) $winUrl) -and (Read-Log $script:InvokeLog).Trim() -eq '' -and
        (Has-Text $script:Output 'checksum mismatch') -and (Has-Text $script:Output $releasesUrl))

    # 5b. hash computation failure aborts with cause and releases URL, naming the releases URL
    New-Case
    $env:FAKE_HASH_MODE = 'fail'
    Invoke-Case
    Check 'install.ps1: a Get-FileHash failure aborts with cause and releases URL before executing anything' (
        $script:Rc -ne 0 -and (Read-Log $script:WebLog).Trim() -ne '' -and (Read-Log $script:InvokeLog).Trim() -eq '' -and
        (Has-Text $script:Output 'could not compute the SHA-256') -and (Has-Text $script:Output $releasesUrl))

    # 6. unfetchable manifest aborts with cause and releases URL
    New-Case
    $env:FAKE_MANIFEST_MODE = 'fail'
    Invoke-Case
    Check 'install.ps1: an unfetchable manifest aborts with cause and releases URL' (
        $script:Rc -ne 0 -and (Read-Log $script:InvokeLog).Trim() -eq '' -and
        (Has-Text $script:Output 'could not fetch') -and (Has-Text $script:Output $releasesUrl))

    # 7. malformed manifest aborts before execution
    New-Case
    $env:FAKE_MANIFEST = $badManifest
    Invoke-Case
    Check 'install.ps1: a malformed manifest aborts before artifact execution' (
        $script:Rc -ne 0 -and (Read-Log $script:WebLog).Trim() -eq '' -and (Read-Log $script:InvokeLog).Trim() -eq '' -and
        (Has-Text $script:Output 'malformed') -and (Has-Text $script:Output $releasesUrl))

    # 7b. a byte[] manifest body - what Windows PowerShell 5.1 receives when GitHub serves the manifest as
    #     application/octet-stream (spec #571): the script must decode it (not cast it to a decimal byte string),
    #     parse it and proceed to the artifact invocation instead of throwing 'malformed release manifest'.
    New-Case
    $env:FAKE_MANIFEST_MODE = 'bytes'
    Invoke-Case -DryRun
    Check 'install.ps1: a byte[] manifest (PS 5.1 octet-stream) parses and proceeds to install-service --dry-run' (
        $script:Rc -eq 0 -and (Read-Log $script:InvokeLog).Trim() -eq 'install-service --dry-run' -and
        (Has-Text $script:Output "installing idnet v$version for win-x64 from GitHub Releases") -and
        -not (Has-Text $script:Output 'malformed'))

    # 8. non-https artifact URL is refused before download
    New-Case
    $env:FAKE_MANIFEST = $httpManifest
    Invoke-Case
    Check 'install.ps1: a non-https artifact URL is refused before downloading it' (
        $script:Rc -ne 0 -and (Read-Log $script:WebLog).Trim() -eq '' -and (Read-Log $script:InvokeLog).Trim() -eq '' -and
        (Has-Text $script:Output 'non-https') -and (Has-Text $script:Output $releasesUrl))

    # 9. iex refusal keeps the host (spec #462): the stubbed script piped through Invoke-Expression in a child
    #    process reports the elevation error, the sentinel still runs and $LASTEXITCODE is 1.
    New-Case
    $env:FAKE_ADMIN = '0'
    $iexRefusal = @"
. '$stubsPath'
Get-Content -Raw -LiteralPath '$modifiedScript' | Invoke-Expression
'STILL-RUNNING'
'EXITCODE=' + `$global:LASTEXITCODE
"@
    Invoke-CommandText $iexRefusal
    Check 'install.ps1: an iex refusal keeps the host alive, reports the elevation error and leaves $LASTEXITCODE 1' (
        (Has-Text $script:Output 'elevated PowerShell') -and (Has-Text $script:Output 'STILL-RUNNING') -and
        (Has-Text $script:Output 'EXITCODE=1') -and (Has-Text $script:Output $releasesUrl))

    # 10. iex leaves the session clean (spec #462): after a successful stubbed run $ErrorActionPreference is still
    #     the default Continue, none of the script's functions are left behind and the exit code is the installer's.
    New-Case
    $iexClean = @"
. '$stubsPath'
Get-Content -Raw -LiteralPath '$modifiedScript' | Invoke-Expression
'STILL-RUNNING'
'ERRORPREF=' + `$ErrorActionPreference
'LEFTOVERS=' + @(Get-Command Fail, Install-Idnet, Test-IdnetAdministrator, Invoke-IdnetInstaller -ErrorAction SilentlyContinue).Count
'EXITCODE=' + `$global:LASTEXITCODE
"@
    Invoke-CommandText $iexClean
    Check 'install.ps1: a successful iex run leaves the session clean and the exit code set' (
        (Has-Text $script:Output 'STILL-RUNNING') -and (Has-Text $script:Output 'ERRORPREF=Continue') -and
        (Has-Text $script:Output 'LEFTOVERS=0') -and (Has-Text $script:Output 'EXITCODE=0') -and
        (Read-Log $script:InvokeLog).Trim() -eq 'install-service')

    if ($script:Fails -eq 0) {
        Write-Host ''
        Write-Host "all GitHub PowerShell install checks passed ($($script:Case) cases)"
        $exitCode = 0
    }
    else {
        Write-Host ''
        Write-Host "$($script:Fails) check(s) failed"
        $exitCode = 1
    }
}
finally {
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue -LiteralPath $work
}
exit $exitCode
