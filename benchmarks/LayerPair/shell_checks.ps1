# Semantic checks for the two Git Bash entry points used by LayerPair's shell runner.
# Baseline stays Git's bin/bash.exe launcher; PAIR_BASH_ENTRY=usr explicitly selects the faster usr/bin/bash.exe.
# Every case starts a fresh LayerPair process. Temporary files/directories are removed before exit.
param(
    [string]$Dll,
    [string]$BuildDir = 'artifacts/layerpair-shell-checks/build',
    [string]$TempRoot = '',
    [string]$GitRoot = ''
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $Dll) {
    if (-not [System.IO.Path]::IsPathRooted($BuildDir)) { $BuildDir = Join-Path $repoRoot $BuildDir }
    Push-Location $repoRoot
    try {
        & dotnet build 'benchmarks/LayerPair' -c Release -warnaserror '-p:NuGetAudit=false' '--artifacts-path' $BuildDir '--verbosity' 'quiet'
        if ($LASTEXITCODE -ne 0) { throw 'LayerPair build failed' }
    } finally { Pop-Location }
    $Dll = Join-Path $BuildDir 'bin/LayerPair/release/LayerPair.dll'
}
$Dll = (Resolve-Path -LiteralPath $Dll).Path
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
if (-not $TempRoot) { $TempRoot = if (Test-Path -LiteralPath 'R:\') { 'R:\' } else { [System.IO.Path]::GetTempPath() } }
if (-not (Test-Path -LiteralPath $TempRoot)) { throw "TempRoot does not exist: $TempRoot" }
$gitRootPath = if ($GitRoot) { [System.IO.Path]::GetFullPath($GitRoot).TrimEnd('\', '/') } else { 'C:\Program Files\Git' }
$binBash = [System.IO.Path]::GetFullPath((Join-Path $gitRootPath 'bin/bash.exe'))
$usrBash = [System.IO.Path]::GetFullPath((Join-Path $gitRootPath 'usr/bin/bash.exe'))
foreach ($entryPath in $binBash, $usrBash) {
    if (-not (Test-Path -LiteralPath $entryPath)) { throw "Missing Git Bash entry: $entryPath" }
}

# CJK test strings are built from code points so this script remains ASCII-safe in any host encoding.
$cnWord = -join ([char[]](0x4E2D, 0x6587))
$cnContent = -join ([char[]](0x5185, 0x5BB9))
$cnWrap = -join ([char[]](0x6362, 0x884C))
$cnDirName = $cnWord + ' ' + (-join ([char[]](0x76EE, 0x5F55)))
$cnFile = (-join ([char[]](0x6587))) + ' ' + (-join ([char[]](0x4EF6))) + '.txt'
$cnText = $cnContent + ' ' + $cnWrap

$tempDir = Join-Path $TempRoot ('ff-layerpair-shell-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
$cwd = Join-Path $tempDir $cnDirName
New-Item -ItemType Directory -Path $cwd -Force | Out-Null

$script:passCount = 0
$script:failures = [System.Collections.Generic.List[string]]::new()

function Check([string]$label, [bool]$condition, [string]$detail = '') {
    if ($condition) {
        $script:passCount++
        Write-Host "PASS $label"
    } else {
        if ($detail) { $script:failures.Add("$label ($detail)") } else { $script:failures.Add($label) }
        Write-Host "FAIL $label $detail"
    }
}

function Invoke-Pair {
    param([string[]]$Arguments, [hashtable]$Environment = @{})
    $psi = [System.Diagnostics.ProcessStartInfo]::new($dotnet)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.WorkingDirectory = $repoRoot
    foreach ($item in @($Dll) + $Arguments) { $psi.ArgumentList.Add([string]$item) }
    foreach ($key in 'PAIR_BASH', 'PAIR_BASH_ENTRY', 'PAIR_GIT_ROOT', 'PAIR_CASES', 'PAIR_TIMINGS', 'PAIR_COMPLETED',
        'PAIR_FR1_PROBE', 'PAIR_READ_CACHE', 'BASH_ENV', 'ENV', 'CDPATH') {
        [void]$psi.Environment.Remove($key)
    }
    if ($GitRoot) { $psi.Environment['PAIR_GIT_ROOT'] = $gitRootPath }
    foreach ($key in $Environment.Keys) { $psi.Environment[$key] = [string]$Environment[$key] }
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = [System.Diagnostics.Process]::Start($psi)
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    if (-not $proc.WaitForExit(30000)) {
        try { $proc.Kill($true) } catch { }
        throw 'LayerPair child process did not exit within 30 seconds'
    }
    $proc.WaitForExit()
    [pscustomobject]@{
        ExitCode = $proc.ExitCode
        Stdout = $outTask.GetAwaiter().GetResult()
        Stderr = $errTask.GetAwaiter().GetResult()
        ElapsedMs = $watch.Elapsed.TotalMilliseconds
    }
}

function Invoke-ShellRun {
    param(
        [Parameter(Mandatory)][string]$Command,
        [double]$Budget = 5,
        [string]$Directory = $cwd,
        [hashtable]$Select = @{ PAIR_BASH_ENTRY = 'bin' },
        [hashtable]$Environment = @{}
    )
    $envMap = @{}
    foreach ($key in $Environment.Keys) { $envMap[$key] = $Environment[$key] }
    foreach ($key in $Select.Keys) { $envMap[$key] = $Select[$key] }
    $budgetText = $Budget.ToString([System.Globalization.CultureInfo]::InvariantCulture)
    $result = Invoke-Pair -Arguments @('shell-run', $Directory, $budgetText, $Command) -Environment $envMap
    if ($result.ExitCode -ne 0) {
        throw "shell-run failed (exit $($result.ExitCode)): $($result.Stderr)"
    }
    $json = $result.Stdout | ConvertFrom-Json
    [pscustomobject]@{ Json = $json; ElapsedMs = $result.ElapsedMs }
}

function Convert-ToMsysPath([string]$path) {
    $full = [System.IO.Path]::GetFullPath($path)
    $drive = $full.Substring(0, 1).ToLowerInvariant()
    "/$drive" + $full.Substring(2).Replace('\', '/')
}

function Get-MarkerCount([string]$marker) {
    @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($marker) }).Count
}

function Wait-MarkerGone([string]$marker, [int]$timeoutMs = 3000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    do {
        if ((Get-MarkerCount $marker) -eq 0) { return $true }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    (Get-MarkerCount $marker) -eq 0
}

function Get-EnvLines([string]$text) {
    @($text -split "`n" | Where-Object { $_ -ne '' -and $_ -notmatch '^PAIR_(BASH|BASH_ENTRY|GIT_ROOT)=' })
}

$exitCode = 0
try {
    Write-Host "LayerPair.dll: $Dll"
    Write-Host "Temp directory: $tempDir"

    # 1. Explicit entry selection keeps bin/bash.exe as the default baseline and normalizes usr/bin/bash.exe.
    $defaultRun = Invoke-ShellRun -Command 'printf "%s" "$MSYSTEM"' -Select @{}
    Check 'default resolves bin/bash.exe baseline' ($defaultRun.Json.ok -and $defaultRun.Json.bash -eq $binBash) "bash=$($defaultRun.Json.bash)"
    $baselineMsystem = [string]$defaultRun.Json.stdout
    Check 'MSYSTEM is set on baseline entry' (-not [string]::IsNullOrEmpty($baselineMsystem)) "value=$baselineMsystem"

    $binRun = Invoke-ShellRun -Command 'printf "%s" "$MSYSTEM"' -Select @{ PAIR_BASH_ENTRY = 'bin' }
    Check 'PAIR_BASH_ENTRY=bin selects baseline' ($binRun.Json.ok -and $binRun.Json.bash -eq $binBash -and $binRun.Json.stdout -eq $baselineMsystem) "bash=$($binRun.Json.bash)"

    $usrRun = Invoke-ShellRun -Command 'printf "%s" "$MSYSTEM"' -Select @{ PAIR_BASH_ENTRY = 'usr' }
    Check 'PAIR_BASH_ENTRY=usr selects fast entry' ($usrRun.Json.ok -and $usrRun.Json.bash -eq $usrBash) "bash=$($usrRun.Json.bash)"
    Check 'fast entry reports the same MSYSTEM' ($usrRun.Json.stdout -eq $baselineMsystem) "bin=$baselineMsystem usr=$($usrRun.Json.stdout)"

    $legacyRun = Invoke-ShellRun -Command 'printf "%s" "$MSYSTEM"' -Select @{ PAIR_BASH = $usrBash }
    Check 'PAIR_BASH=usr path selects normalized fast entry' ($legacyRun.Json.ok -and $legacyRun.Json.bash -eq $usrBash -and $legacyRun.Json.stdout -eq $baselineMsystem) "bash=$($legacyRun.Json.bash)"

    # 2. Full inherited environment (PATH incl. HOME/bin, MSYSTEM, EXEPATH, PLINK_PROTOCOL, custom variables).
    $customValue = $cnText + ' with spaces'
    $envScript = '/usr/bin/env | LC_ALL=C sort'
    $envBin = Invoke-ShellRun -Command $envScript -Select @{ PAIR_BASH_ENTRY = 'bin' } -Environment @{ PAIR_CHECK_ENV = $customValue }
    $envUsr = Invoke-ShellRun -Command $envScript -Select @{ PAIR_BASH_ENTRY = 'usr' } -Environment @{ PAIR_CHECK_ENV = $customValue }
    $binEnvLines = Get-EnvLines $envBin.Json.stdout
    $usrEnvLines = Get-EnvLines $envUsr.Json.stdout
    $envDiff = @(Compare-Object $binEnvLines $usrEnvLines)
    Check 'full environment matches bin vs usr' ($envBin.Json.ok -and $envUsr.Json.ok -and $envDiff.Count -eq 0) "diff=$($envDiff.Count)"
    $binPathLine = @($binEnvLines | Where-Object { $_ -like 'PATH=*' })
    $usrPathLine = @($usrEnvLines | Where-Object { $_ -like 'PATH=*' })
    Check 'PATH includes Git bin prefixes on both entries' ($binPathLine.Count -eq 1 -and $binPathLine[0] -match '(^|:)/usr/bin(:|$)' -and $usrPathLine.Count -eq 1 -and $binPathLine[0] -eq $usrPathLine[0]) 'PATH lines differ'
    Check 'custom environment variable inherited' (($binEnvLines -contains "PAIR_CHECK_ENV=$customValue") -and ($usrEnvLines -contains "PAIR_CHECK_ENV=$customValue")) 'missing PAIR_CHECK_ENV'

    $resolveCommand = 'command -v python.exe; command -v bash; command -v sh; command -v dd; command -v git'
    $resolveBin = Invoke-ShellRun -Command $resolveCommand -Select @{ PAIR_BASH_ENTRY = 'bin' }
    $resolveUsr = Invoke-ShellRun -Command $resolveCommand -Select @{ PAIR_BASH_ENTRY = 'usr' }
    $resolveLines = @($resolveBin.Json.stdout -split "`n" | Where-Object { $_ -ne '' })
    Check 'command resolution matches both entries' ($resolveBin.Json.ok -and $resolveUsr.Json.ok -and $resolveBin.Json.stdout -eq $resolveUsr.Json.stdout -and $resolveLines.Count -eq 5) "lines=$($resolveLines.Count) diff=$($resolveBin.Json.stdout -ne $resolveUsr.Json.stdout)"

    # 3. BASH_ENV is still stripped by the shell launcher.
    $poisonScript = Join-Path $tempDir 'poison.sh'
    $poisonFile = Join-Path $cwd 'poisoned.txt'
    [System.IO.File]::WriteAllText($poisonScript, "printf poisoned > poisoned.txt`n")
    $poisonPosix = Convert-ToMsysPath $poisonScript
    foreach ($entry in 'bin', 'usr') {
        if (Test-Path -LiteralPath $poisonFile) { Remove-Item -LiteralPath $poisonFile -Force }
        $run = Invoke-ShellRun -Command ':' -Select @{ PAIR_BASH_ENTRY = $entry } -Environment @{ BASH_ENV = $poisonPosix }
        Check "BASH_ENV not sourced ($entry)" ($run.Json.ok -and -not (Test-Path -LiteralPath $poisonFile)) 'poison file created'
    }

    # 4. Empty command, explicit stdout/stderr, LF newlines and no trailing newline.
    $outputCommand = "printf 'out-1\nout-2\n'; printf 'err-1\nerr-2\n' >&2"
    $outputBin = Invoke-ShellRun -Command ':' -Select @{ PAIR_BASH_ENTRY = 'bin' }
    $outputUsr = Invoke-ShellRun -Command ':' -Select @{ PAIR_BASH_ENTRY = 'usr' }
    Check 'empty command ok (bin/usr)' ($outputBin.Json.ok -and $outputUsr.Json.ok -and $outputBin.Json.stdout -ceq '' -and $outputBin.Json.stderr -ceq '' -and $outputUsr.Json.stdout -ceq '' -and $outputUsr.Json.stderr -ceq '' -and $outputBin.Json.shell_ms -gt 0 -and $outputUsr.Json.shell_ms -gt 0) 'empty control failed'

    $outBin = Invoke-ShellRun -Command $outputCommand -Select @{ PAIR_BASH_ENTRY = 'bin' }
    $outUsr = Invoke-ShellRun -Command $outputCommand -Select @{ PAIR_BASH_ENTRY = 'usr' }
    $expectedOut = "out-1`nout-2`n"
    $expectedErr = "err-1`nerr-2`n"
    Check 'stdout/stderr and LF newlines match' ($outBin.Json.ok -and $outUsr.Json.ok -and $outBin.Json.stdout -ceq $expectedOut -and $outBin.Json.stderr -ceq $expectedErr -and $outUsr.Json.stdout -ceq $expectedOut -and $outUsr.Json.stderr -ceq $expectedErr -and $outBin.Json.stdout -notmatch "`r" -and $outBin.Json.stderr -notmatch "`r") "bin_out=[$($outBin.Json.stdout)]"

    $tailBin = Invoke-ShellRun -Command "printf 'no-trailing-newline'" -Select @{ PAIR_BASH_ENTRY = 'bin' }
    $tailUsr = Invoke-ShellRun -Command "printf 'no-trailing-newline'" -Select @{ PAIR_BASH_ENTRY = 'usr' }
    Check 'output without trailing newline preserved' ($tailBin.Json.ok -and $tailUsr.Json.ok -and $tailBin.Json.stdout -ceq 'no-trailing-newline' -and $tailUsr.Json.stdout -ceq 'no-trailing-newline') "bin=[$($tailBin.Json.stdout)]"

    # 5. Python mapping, CJK + space working directory and file bytes.
    $pyCommand = 'python3 -c "import sys; print(43 + 0, sys.version_info[0])"'
    $pyBin = Invoke-ShellRun -Command $pyCommand -Select @{ PAIR_BASH_ENTRY = 'bin' }
    $pyUsr = Invoke-ShellRun -Command $pyCommand -Select @{ PAIR_BASH_ENTRY = 'usr' }
    Check 'python3 maps to installed Python' ($pyBin.Json.ok -and $pyUsr.Json.ok -and $pyBin.Json.stdout -match '^43 3\s*$' -and $pyBin.Json.stdout -eq $pyUsr.Json.stdout) "stdout=$($pyBin.Json.stdout)"

    $chineseCommand = "pwd; pwd -W; printf '$cnText\n' > '$cnFile'; python3 -c `"from pathlib import Path; text=Path('$cnFile').read_text(encoding='utf-8').strip(); print(text, len(text))`""
    $chineseOutputs = @{}
    foreach ($entry in 'bin', 'usr') {
        $target = Join-Path $cwd $cnFile
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
        $run = Invoke-ShellRun -Command $chineseCommand -Select @{ PAIR_BASH_ENTRY = $entry }
        $chineseOutputs[$entry] = $run.Json.stdout
        $exists = Test-Path -LiteralPath $target
        $bytes = if ($exists) { [System.IO.File]::ReadAllBytes($target) } else { [byte[]]@() }
        $expectedBytes = [System.Text.Encoding]::UTF8.GetBytes($cnText + "`n")
        $sameBytes = $bytes.Length -eq $expectedBytes.Length -and -not (Compare-Object $bytes $expectedBytes)
        Check "CJK+space cwd and file bytes ($entry)" ($run.Json.ok -and $run.Json.stdout.Contains($cnDirName) -and $run.Json.stdout.Contains("$cnText 5") -and $sameBytes) "stdout=$($run.Json.stdout)"
    }
    Check 'CJK+space output matches bin vs usr' ($chineseOutputs['bin'] -eq $chineseOutputs['usr']) 'stdout differs'

    # 6. Non-zero exit code reaches the caller as an error with stderr.
    foreach ($entry in 'bin', 'usr') {
        $run = Invoke-ShellRun -Command "printf 'err-line\n' >&2; exit 7" -Select @{ PAIR_BASH_ENTRY = $entry }
        Check "non-zero exit reported ($entry)" (-not $run.Json.ok -and $run.Json.error -eq 'exit' -and $run.Json.message -ceq "Bash exited 7: err-line`n") "message=[$($run.Json.message)]"
    }

    # 7. Timeout and process-tree cleanup. A job object also catches background pipe holders and detached children.
    foreach ($entry in 'bin', 'usr') {
        $timeout = Invoke-ShellRun -Command 'sleep 30' -Budget 0.5 -Select @{ PAIR_BASH_ENTRY = $entry }
        Check "timeout reported ($entry)" (-not $timeout.Json.ok -and $timeout.Json.error -eq 'timeout' -and $timeout.Json.message -ceq 'Bash workload exceeded its budget') "error=$($timeout.Json.error)"
        Check "timeout is bounded ($entry)" ($timeout.ElapsedMs -ge 400 -and $timeout.ElapsedMs -lt 6000) "elapsed=$([math]::Round($timeout.ElapsedMs))ms"

        $marker = 'ff_shell_' + [guid]::NewGuid().ToString('N')
        $childCommand = "python3 -c `"import time; time.sleep(30)`" $marker"
        $child = Invoke-ShellRun -Command $childCommand -Budget 0.6 -Select @{ PAIR_BASH_ENTRY = $entry }
        $childGone = Wait-MarkerGone $marker
        $childLeft = if ($childGone) { 0 } else { Get-MarkerCount $marker }
        Check "timeout child cleanup ($entry)" (-not $child.Json.ok -and $child.Json.error -eq 'timeout' -and $childGone) "error=$($child.Json.error) leftover=$childLeft"

        $marker = 'ff_shell_' + [guid]::NewGuid().ToString('N')
        $pipeCommand = "(python3 -c `"import time; time.sleep(30)`" $marker &) ; echo parent-done"
        $pipe = Invoke-ShellRun -Command $pipeCommand -Budget 0.8 -Select @{ PAIR_BASH_ENTRY = $entry }
        $pipeGone = Wait-MarkerGone $marker
        $pipeLeft = if ($pipeGone) { 0 } else { Get-MarkerCount $marker }
        Check "background pipe holder timeout+cleanup ($entry)" (-not $pipe.Json.ok -and $pipe.Json.error -eq 'timeout' -and $pipeGone -and $pipe.ElapsedMs -lt 6000) "error=$($pipe.Json.error) elapsed=$([math]::Round($pipe.ElapsedMs))ms leftover=$pipeLeft"

        $marker = 'ff_shell_' + [guid]::NewGuid().ToString('N')
        $detachedCommand = "(python3 -c `"import time; time.sleep(30)`" $marker >/dev/null 2>&1 &) ; echo parent-done"
        $detached = Invoke-ShellRun -Command $detachedCommand -Budget 3 -Select @{ PAIR_BASH_ENTRY = $entry }
        $detachedGone = Wait-MarkerGone $marker
        $detachedLeft = if ($detachedGone) { 0 } else { Get-MarkerCount $marker }
        Check "detached background child cleanup ($entry)" ($detached.Json.ok -and $detached.Json.stdout -ceq "parent-done`n" -and $detachedGone) "ok=$($detached.Json.ok) leftover=$detachedLeft"
    }

    # 8. Existing shell control action is unchanged for the baseline and works with the opt-in fast entry.
    $shellBase = Invoke-Pair -Arguments @('shell', $cwd) -Environment @{}
    $shellBaseJson = $shellBase.Stdout | ConvertFrom-Json
    Check 'shell control baseline output keeps shell_ms' ($shellBase.ExitCode -eq 0 -and $null -ne $shellBaseJson.shell_ms -and $shellBaseJson.shell_ms -gt 0 -and @($shellBaseJson.PSObject.Properties.Name).Count -eq 1) "stdout=$($shellBase.Stdout.Trim())"
    $shellFast = Invoke-Pair -Arguments @('shell', $cwd) -Environment @{ PAIR_BASH_ENTRY = 'usr' }
    $shellFastJson = $shellFast.Stdout | ConvertFrom-Json
    Check 'shell control fast entry output keeps shell_ms' ($shellFast.ExitCode -eq 0 -and $null -ne $shellFastJson.shell_ms -and $shellFastJson.shell_ms -gt 0 -and @($shellFastJson.PSObject.Properties.Name).Count -eq 1) "stdout=$($shellFast.Stdout.Trim())"

    # 9. Selection errors fail before running a command.
    $badEntry = Invoke-Pair -Arguments @('shell-run', $cwd, '5', ':') -Environment @{ PAIR_BASH_ENTRY = 'bogus' }
    Check 'invalid PAIR_BASH_ENTRY rejected' ($badEntry.ExitCode -ne 0 -and $badEntry.Stderr -match 'PAIR_BASH_ENTRY must be bin or usr') "exit=$($badEntry.ExitCode)"
    $conflict = Invoke-Pair -Arguments @('shell-run', $cwd, '5', ':') -Environment @{ PAIR_BASH_ENTRY = 'usr'; PAIR_BASH = $binBash }
    Check 'PAIR_BASH + PAIR_BASH_ENTRY conflict rejected' ($conflict.ExitCode -ne 0 -and $conflict.Stderr -match 'not both') "exit=$($conflict.ExitCode)"
    $missing = Invoke-Pair -Arguments @('shell-run', $cwd, '5', ':') -Environment @{ PAIR_BASH_ENTRY = 'usr'; PAIR_GIT_ROOT = (Join-Path $tempDir 'no-git') }
    Check 'missing Git Bash path rejected' ($missing.ExitCode -ne 0 -and $missing.Stderr -match 'Could not find file|FileNotFound') "exit=$($missing.ExitCode)"

    Write-Host ''
    Write-Host "Checks passed: $script:passCount, failed: $($script:failures.Count)"
    if ($script:failures.Count -gt 0) {
        Write-Host ('Failed: ' + ($script:failures -join '; '))
        $exitCode = 1
    }
} finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $tempDir) {
        Write-Host "WARN: temporary directory still exists: $tempDir"
    }
}
exit $exitCode
