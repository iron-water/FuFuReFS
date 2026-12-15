#requires -Version 7.0
<#
.SYNOPSIS
  短窗口按进程诊断：用一个唯一命名的 WPR 实例只框住一次 LayerPair 运行，输出按 PID/树/操作聚合的 FileIO 证据。

.DESCRIPTION
  给「先降低冷分叉成本」用的可丢弃诊断工具，不进入产品快路径，不安装任何依赖：
    * 只使用本机已有的 WPR（内置 wpr.exe）启动一个唯一实例名 FuFuForkTrace_<hex>，
      对应会话为 WPR_initiated_FuFuForkTrace_<hex>_WPR System Collector / Event Collector。
    * 只停止自己启动的实例。开始前检查 wpr -status 与 logman query -ets：
      若已有任何 WPR 录制、NT Kernel Logger 或本脚本的残留实例，直接报错退出，不接管、不停止他人会话。
    * 录制窗口仅覆盖被跟踪的 dotnet 子进程（启动前 wpr -start，退出后立刻 wpr -stop）。
      ETW 内核 FileIO 关键字本身是系统范围的，因此窗口内其他进程的事件仍会出现；
      聚合与摘要按被跟踪进程树（root + child）归属，其余进程单列 other。
    * 用 xperf -a dumper 导出事件后由内置 C#（Add-Type，无第三方依赖）流式聚合：
      每进程/树/操作的 Create、Query、Set、Read、Write、Close 等次数，读写字节，
      FileIoOpEnd 的等待（按 Type 汇总）与错误数，以及句柄（FileObject）关联统计。
    * 只写 artifacts/next06/trace 下的输出目录；临时 ReFS 目录建在 R: 并默认清理。
    * 可选调用 benchmarks/LayerPair/summarize.py --diagnostics 生成 Store 分段表（本地有 python 时）。
    * 不更改 Defender/卷日志/系统缓存/防护/刷盘/摘要/时间戳语义，不提交任何文件。

  限制与注意：
    * 本机实测（Windows 10 26H2 build 26300.9711）：WPR 的 FileIo/DiskIO 事件只覆盖 NTFS（C:/D:），
      在 R:（ReFS）卷上的 100 文件写入/读取测试产出 0 条 FileIo/DiskIO 事件（自定义配置与
      WPR 内置 FileIO.light 均如此，Microsoft-Windows-ReFS 清单也仅含卷级事件）。
      因此 source/target/db 树（都在 ReFS 上）的每文件 Create/Query/Set/Read/Write/Close 次数
      在默认 profile 下不会出现；请改用 PAIR_TIMINGS=1 的 Store 分段计数（本脚本已自动生成
      store-report，含 phases/commits）或手工用 Procmon 抽取 100–1,000 个文件
      （需其驱动与 EULA，本脚本不自动启动）。WPR 仍提供按进程 CPU 采样（-Profile cpu/wpa）、
      调用栈（-Profile wpa）、进程树与 NTFS 上的 FileIo 事件。
    * ETW 的 FileIoOpEnd ElapsedTime 与 DiskRead/DiskWrite ElapsedTime/DiskSvcTime 是每个操作的等待，
      并发操作会重叠，不得相加当作墙钟。
    * dump 的 TimeStamp/ElapsedTime 以微秒校准（本机 P-Start→P-End 312,822 单位 ≈ 313 ms）。
    * ETL 与 dump CSV 可能包含本机用户名、命令行与路径，只留在本机 artifacts/，不要提交或外传。
    * 诊断期间不要同时跑正式计时；测量前关闭本工具，重新跑正式组。
    * 本机实测（1.2 秒窗口）：-Profile cpu（默认）ETL 约 29 MB、wpr -stop 约 1.9 秒、dump 约 4.3 秒；
      -Profile wpa（额外采样栈）ETL 约 32 MB、stop 约 2.3 秒，但 dump CSV 会包含约 21 万 Stack 行（约 87 MB）；
      -Profile fileio 仅 FileIo/DiskIO/ProcessThread（约 1.4 秒窗口 28 MB、stop 约 1.7 秒）。
      不要使用 WPR 内置 FileIO/CPU 配置：本机实测 0.6 秒窗口 100 MB、stop 84 秒（另一轮 2.8 秒窗口 2.5 GB、162 秒）。

.PARAMETER Action
  workspace（默认，需要 fixtures + plan.json）| init（需要 inputs 下的组目录）| shell（空命令对照）。

.PARAMETER Dll
  LayerPair.dll 路径。省略时从 Release 和 artifacts 中选择目标框架与当前项目相同、支持 shell 命令的最新构建。

.PARAMETER ReFSRoot
  LayerPair 的 ReFS 父目录。省略时新建 R:\ff-trace-<时间>-<随机> 并在结束时清理。

.PARAMETER ReFSVolume
  自动新建临时目录所用的 ReFS 卷，默认 R:。

.PARAMETER Fixtures
  workspace 的 fixtures 根（含各用例树）。默认 <ReFSRoot>\fixtures。

.PARAMETER FixturesTar
  workspace 可选：把 fixtures.tar 解包到 <ReFSRoot>\fixtures（仅当该目录不存在或为空；由本脚本创建的目录会清理）。
  本机现成包：artifacts/pair05/exchange/fixtures.tar。

.PARAMETER Plan
  workspace 的 plan.json。省略时在本轮 ReFS 根与 artifacts 下按已审阅摘要
  78993b6f...f69 搜索。

.PARAMETER Inputs
  init 的输入根（含 tiny1k / block1k / tiny10k）。默认 <ReFSRoot>\input。

.PARAMETER Cases
  workspace: PAIR_CASES 子集，默认 T4；init: 组名，默认 tiny1k；shell: 不支持。

.PARAMETER Profile
  cpu（默认）：FileIO + FileIOInit + DiskIO + ProcessThread + SampledProfile（无栈，按进程 CPU 采样）。
  fileio：只采集 FileIO + FileIOInit + DiskIO + ProcessThread（最小）。
  wpa：同 cpu，另外对 SampledProfile 启用栈回溯，供 WPA 看调用栈/火焰图（dump CSV 会多出 Stack 行）。

.PARAMETER NoStoreTimings
  不设置 PAIR_TIMINGS=1（默认设置，让 fufu.jsonl/ff-*.json 带 Store 分段）。

.PARAMETER NoDump
  只保留 ETL 与元数据，跳过 xperf dumper 与聚合。

.PARAMETER DropDump
  聚合完成后删除 events.csv（保留 ETL）。

.PARAMETER KeepRefsTemp
  保留本脚本新建的 ReFS 临时目录/解包目录（默认清理）。

.PARAMETER TimeoutSeconds
  子进程超时，默认 300；超时只终止本次启动的进程树。

.PARAMETER OutDir
  输出目录，必须位于 artifacts/next06/trace 下；默认 run-<UTC时间>-<随机>。

.EXAMPLE
  pwsh -NoProfile -File benchmarks/LayerPair/trace-fork.ps1 -Action shell

.EXAMPLE
  pwsh -NoProfile -File benchmarks/LayerPair/trace-fork.ps1 -Action workspace -Cases T4 `
      -FixturesTar artifacts/pair05/exchange/fixtures.tar
#>
[CmdletBinding()]
param(
    [ValidateSet('workspace', 'init', 'shell')]
    [string]$Action = 'workspace',
    [string]$Dll,
    [string]$ReFSRoot,
    [string]$ReFSVolume = 'R:',
    [string]$Fixtures,
    [string]$FixturesTar,
    [string]$Plan,
    [string]$Inputs,
    [string]$Cases,
    [ValidateSet('fileio', 'cpu', 'wpa')]
    [string]$Profile = 'cpu',
    [switch]$NoStoreTimings,
    [switch]$NoDump,
    [switch]$DropDump,
    [switch]$KeepRefsTemp,
    [int]$TimeoutSeconds = 300,
    [string]$OutDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:PlanDigest = '78993b6fbd60b3d7e81a2f9e0767edfdbda573c4498335cf80acee34067e2f69'
$script:RunStamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
$script:RepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$script:TraceRoot = [IO.Path]::GetFullPath((Join-Path $script:RepoRoot 'artifacts\next06\trace'))
$script:OwnedDirs = [System.Collections.Generic.List[string]]::new()
$script:WprStarted = $false
$script:WprStartAttempted = $false
$script:Meta = [ordered]@{}

function Write-Step([string]$Message) {
    Write-Host ("[trace-fork {0}] {1}" -f (Get-Date).ToUniversalTime().ToString('HH:mm:ss.fff'), $Message)
}

function Get-FileSha256([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Get-EtwSessions {
    $lastError = $null
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $output = & logman.exe query -ets 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0) {
            $names = [System.Collections.Generic.List[string]]::new()
            foreach ($line in ($output -split "`r?`n")) {
                if ($line -match '^\s*$' -or $line -match '^Data Collector Set' -or $line -match '^\s*-+\s*$' -or $line -match '^The command completed') { continue }
                if ($line -match '^(.+?)\s+Trace\s+(\S+)\s*$') { $names.Add($Matches[1].Trim()) }
            }
            return $names.ToArray()
        }
        $lastError = "logman query -ets 失败（exit=$LASTEXITCODE）：$($output.Trim())"
        Start-Sleep -Milliseconds (250 * $attempt)
    }
    throw $lastError
}

function Assert-RefsVolume([string]$DriveSpec) {
    $letter = $DriveSpec.TrimEnd('\', ':')
    if ($letter.Length -ne 1) { throw "无法解析卷 '$DriveSpec'，请使用 X: 形式。" }
    $vol = Get-Volume -DriveLetter $letter -ErrorAction Stop
    if ($vol.FileSystemType -ne 'ReFS') { throw "卷 ${letter}: 不是 ReFS（$($vol.FileSystemType)）；LayerPair 需要 ReFS。" }
    return $vol
}

function Assert-RefsPath([string]$Path) {
    $root = [IO.Path]::GetPathRoot($Path)
    if (-not $root -or $root.Length -lt 3) { throw "$Path 不在本地卷上。" }
    Assert-RefsVolume ($root.TrimEnd('\')) | Out-Null
}

function Find-LayerPairDll {
    $candidates = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
    $project = Join-Path $PSScriptRoot 'LayerPair.csproj'
    $tfm = ([xml][IO.File]::ReadAllText($project)).Project.PropertyGroup.TargetFramework
    $direct = Join-Path $PSScriptRoot "bin\Release\$tfm\LayerPair.dll"
    if (Test-Path -LiteralPath $direct -PathType Leaf) { $candidates.Add((Get-Item -LiteralPath $direct)) }
    $artifacts = Join-Path $script:RepoRoot 'artifacts'
    if (Test-Path -LiteralPath $artifacts -PathType Container) {
        foreach ($f in (Get-ChildItem -LiteralPath $artifacts -Recurse -Depth 7 -File -Filter 'LayerPair.dll' -ErrorAction SilentlyContinue)) {
            if ($f.FullName -match '\\obj\\') { continue }
            $candidates.Add($f)
        }
    }
    $usable = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
    foreach ($f in $candidates) {
        try {
            $config = [IO.Path]::ChangeExtension($f.FullName, 'runtimeconfig.json')
            $options = ([IO.File]::ReadAllText($config) | ConvertFrom-Json -ErrorAction Stop).runtimeOptions
            if ($options.tfm -ne $tfm) { continue }
            $text = [Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes($f.FullName))
            if ($text.Contains('shell <cwd>')) { $usable.Add($f) }
        } catch { }
    }
    if ($usable.Count -eq 0) {
        throw '未找到支持 shell 命令的 LayerPair.dll；请先构建（例如 dotnet build benchmarks/LayerPair -c Release -p:NuGetAudit=false --artifacts-path artifacts/next06/<name>）或用 -Dll 指定。'
    }
    $sorted = @($usable | Sort-Object LastWriteTimeUtc -Descending)
    return $sorted[0].FullName
}

function Find-PlanPath([string]$RefsRootPath) {
    $candidates = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
    foreach ($p in @((Join-Path $RefsRootPath 'exchange\plan.json'), (Join-Path $RefsRootPath 'plan.json'))) {
        if (Test-Path -LiteralPath $p -PathType Leaf) { $candidates.Add((Get-Item -LiteralPath $p)) }
    }
    $artifacts = Join-Path $script:RepoRoot 'artifacts'
    if (Test-Path -LiteralPath $artifacts -PathType Container) {
        foreach ($f in (Get-ChildItem -LiteralPath $artifacts -Recurse -Depth 5 -File -Filter 'plan.json' -ErrorAction SilentlyContinue)) {
            $candidates.Add($f)
        }
    }
    foreach ($f in @($candidates | Sort-Object LastWriteTimeUtc -Descending)) {
        if ((Get-FileSha256 $f.FullName) -eq $script:PlanDigest) { return $f.FullName }
    }
    throw "找不到 SHA-256 为 $($script:PlanDigest) 的 plan.json；请用 -Plan 指定已准备的计划文件。"
}

function Get-ToolVersion([string]$Path) {
    if (-not $Path -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    try { return (Get-Item -LiteralPath $Path).VersionInfo.FileVersion } catch { return $null }
}

# ---------------------------------------------------------------------------------------------
# 0. 基本环境（只读）
# ---------------------------------------------------------------------------------------------
$meta = $script:Meta
$meta.script = 'benchmarks/LayerPair/trace-fork.ps1'
$meta.started_utc = (Get-Date).ToUniversalTime().ToString('o')

$wprExe = Join-Path $env:SystemRoot 'system32\wpr.exe'
if (-not (Test-Path -LiteralPath $wprExe -PathType Leaf)) { throw "找不到 $wprExe；本机没有 WPR，改用 PAIR_TIMINGS=1 分段计时、进程时间与 dotnet-counters。" }

$xperfExe = $null
$xperfCmd = Get-Command xperf.exe -ErrorAction SilentlyContinue
if ($xperfCmd) { $xperfExe = $xperfCmd.Source }
if (-not $xperfExe) {
    $wptDefault = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Windows Performance Toolkit\xperf.exe'
    if (Test-Path -LiteralPath $wptDefault -PathType Leaf) { $xperfExe = $wptDefault }
}
$wpaExe = $null
$wpaCmd = Get-Command wpa.exe -ErrorAction SilentlyContinue
if ($wpaCmd) { $wpaExe = $wpaCmd.Source }
if (-not $wpaExe) {
    $wpaDefault = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Windows Performance Toolkit\wpa.exe'
    if (Test-Path -LiteralPath $wpaDefault -PathType Leaf) { $wpaExe = $wpaDefault }
}

$dotnetCmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
if (-not $dotnetCmd) { throw '找不到 dotnet.exe。' }
$dotnetExe = $dotnetCmd.Source

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'trace-fork.ps1 需要管理员权限才能启动 WPR 内核 ETW 采集（本脚本不会更改任何防护或系统设置）。'
}

$meta.host = [ordered]@{
    os = [Environment]::OSVersion.VersionString
    ps = $PSVersionTable.PSVersion.ToString()
    user = "$env:USERDOMAIN\$env:USERNAME"
    computer = $env:COMPUTERNAME
    cpu_count = [Environment]::ProcessorCount
    admin = $true
}
$meta.tools = [ordered]@{
    wpr = $wprExe
    wpr_version = (Get-ToolVersion $wprExe)
    wpa = $wpaExe
    wpa_version = (Get-ToolVersion $wpaExe)
    xperf = $xperfExe
    xperf_version = (Get-ToolVersion $xperfExe)
    dotnet = $dotnetExe
    dotnet_version = ((& $dotnetExe --version 2>&1 | Select-Object -First 1) | Out-String).Trim()
    perfview = if (Get-Command perfview.exe -ErrorAction SilentlyContinue) { 'on PATH' } else { 'missing（未安装；不尝试安装）' }
    dotnet_trace = if (Get-Command dotnet-trace.exe -ErrorAction SilentlyContinue) { 'on PATH' } else { 'missing（未安装；不尝试安装）' }
    dotnet_counters = if (Get-Command dotnet-counters.exe -ErrorAction SilentlyContinue) { (Get-Command dotnet-counters.exe).Source } else { 'missing' }
    procmon = if (Get-Command procmon64.exe -ErrorAction SilentlyContinue) { (Get-Command procmon64.exe).Source } elseif (Get-Command procmon.exe -ErrorAction SilentlyContinue) { (Get-Command procmon.exe).Source } else { 'missing' }
    python = if (Get-Command python.exe -ErrorAction SilentlyContinue) { (Get-Command python.exe).Source } else { 'missing' }
    git_bash = if (Test-Path -LiteralPath 'C:\Program Files\Git\bin\bash.exe') { 'C:\Program Files\Git\bin\bash.exe' } else { 'missing' }
}
try {
    $head = & git.exe -C $script:RepoRoot rev-parse HEAD 2>$null
    if ($LASTEXITCODE -eq 0) { $meta.git_head = ($head | Select-Object -First 1).Trim() }
} catch { }

# ---------------------------------------------------------------------------------------------
# 1. 输出目录（只允许 artifacts/next06/trace 下）
# ---------------------------------------------------------------------------------------------
if ($OutDir) {
    $outFull = [IO.Path]::GetFullPath($OutDir)
    $tracePrefix = $script:TraceRoot.TrimEnd('\') + '\'
    if (-not $outFull.StartsWith($tracePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "输出目录必须位于 $($script:TraceRoot) 下；拒绝写到 '$outFull'。"
    }
} else {
    $outFull = Join-Path $script:TraceRoot ("run-$($script:RunStamp)-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
}
if (Test-Path -LiteralPath $outFull) {
    if (@(Get-ChildItem -LiteralPath $outFull -Force | Select-Object -First 1).Count -gt 0) { throw "输出目录 '$outFull' 已存在且非空；每次诊断使用独立目录。" }
} else {
    New-Item -ItemType Directory -Path $outFull -Force | Out-Null
}
$meta.out_dir = $outFull
Write-Step "输出目录: $outFull"

# ---------------------------------------------------------------------------------------------
# 2. ETW/WPR 会话检查：不接管、不停止他人会话
# ---------------------------------------------------------------------------------------------
$sessionsBefore = @(Get-EtwSessions)
$meta.etw_sessions_before = $sessionsBefore

$leftovers = @($sessionsBefore | Where-Object { $_ -match '^WPR_initiated_FuFuForkTrace_' })
if ($leftovers.Count -gt 0) {
    $leftInstance = ($leftovers[0] -replace '^WPR_initiated_(.+?)_WPR (System|Event) Collector.*$', '$1')
    throw "检测到本脚本残留的 WPR 实例 '$leftInstance'（$($leftovers -join '; ')）。不会自动接管；请先自行运行：wpr -cancel -instancename $leftInstance"
}
$foreignWpr = @($sessionsBefore | Where-Object { $_ -like 'WPR_initiated_*' })
if ($foreignWpr.Count -gt 0) {
    throw "检测到其他 WPR 录制会话（本脚本不接管、不停止）：$($foreignWpr -join '; ')。请等待其结束或由发起方自行处理。"
}
if ($sessionsBefore -contains 'NT Kernel Logger') {
    throw '检测到 NT Kernel Logger 正在运行（其他内核 ETW 录制）。本脚本不接管、不停止；请先用 xperf -stop 或发起方结束后重试。'
}
$statusText = (& $wprExe -status 2>&1 | Out-String).Trim()
$meta.wpr_status_before = $statusText
if ($statusText -match 'recording is in progress') {
    throw 'wpr -status 报告正在录制（可能是默认实例或他人实例）。本脚本不接管、不停止；请由发起方结束后重试。'
}

# ---------------------------------------------------------------------------------------------
# 3. 参数解析与运行前准备（都在录制窗口之外完成）
# ---------------------------------------------------------------------------------------------
if (-not $Cases) {
    $Cases = switch ($Action) { 'workspace' { 'T4' } 'init' { 'tiny1k' } default { '' } }
}
switch ($Action) {
    'workspace' {
        if ($Cases -notmatch '^[A-Za-z0-9]+(,[A-Za-z0-9]+)*$') { throw "workspace 的 -Cases 必须是逗号分隔的用例名：'$Cases'" }
    }
    'init' {
        if ($Cases -notin @('tiny1k', 'block1k', 'tiny10k')) { throw "init 的 -Cases 必须是 tiny1k | block1k | tiny10k：'$Cases'" }
    }
    'shell' {
        if ($Cases) { throw '-Action shell 不接受 -Cases。' }
    }
}
if ($env:PAIR_COMPLETED) {
    throw 'PAIR_COMPLETED 已设置；诊断运行不与中断恢复前缀混用，请先清除该变量。'
}

if (-not $Dll) { $Dll = Find-LayerPairDll }
$dllPath = [IO.Path]::GetFullPath($Dll)
if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) { throw "LayerPair.dll 不存在：$dllPath" }
$dllSha = Get-FileSha256 $dllPath
$meta.dll = [ordered]@{ path = $dllPath; sha256 = $dllSha }

$script:OwnedRefsRoot = $null
if ($ReFSRoot) {
    if (-not (Test-Path -LiteralPath $ReFSRoot -PathType Container)) { throw "ReFS 父目录不存在：$ReFSRoot" }
    $refsRoot = (Resolve-Path -LiteralPath $ReFSRoot).Path
    Assert-RefsPath $refsRoot
} else {
    Assert-RefsVolume $ReFSVolume | Out-Null
    $letter = $ReFSVolume.TrimEnd('\', ':')
    $tempName = "ff-trace-$($script:RunStamp)-" + [guid]::NewGuid().ToString('N').Substring(0, 6)
    $refsRoot = Join-Path ($letter + ':\') $tempName
    New-Item -ItemType Directory -Path $refsRoot | Out-Null
    $script:OwnedRefsRoot = $refsRoot
    $script:OwnedDirs.Add($refsRoot)
    Write-Step "新建临时 ReFS 目录: $refsRoot"
}
$meta.refs = [ordered]@{
    root = $refsRoot
    owned_root = $script:OwnedRefsRoot
    filesystem = (Get-Volume -DriveLetter ([IO.Path]::GetPathRoot($refsRoot).TrimEnd('\', ':'))).FileSystemType
}

$fixturesDir = $null
$planPath = $null
$inputsDir = $null
$tarExe = Join-Path $env:SystemRoot 'system32\tar.exe'

if ($FixturesTar) {
    if ($Action -ne 'workspace') { throw '-FixturesTar 只用于 -Action workspace。' }
    $tarPath = [IO.Path]::GetFullPath($FixturesTar)
    if (-not (Test-Path -LiteralPath $tarPath -PathType Leaf)) { throw "fixtures 归档不存在：$tarPath" }
    if ($Fixtures) {
        $fixtureTarget = [IO.Path]::GetFullPath($Fixtures)
        if (Test-Path -LiteralPath $fixtureTarget) {
            if (@(Get-ChildItem -LiteralPath $fixtureTarget -Force | Select-Object -First 1).Count -gt 0) { throw "$fixtureTarget 已存在且非空；拒绝覆盖。" }
        } else {
            New-Item -ItemType Directory -Path $fixtureTarget -Force | Out-Null
            $script:OwnedDirs.Add($fixtureTarget)
        }
    } else {
        $fixtureTarget = Join-Path $refsRoot 'fixtures'
        if (Test-Path -LiteralPath $fixtureTarget) { throw "$fixtureTarget 已存在；不能与 -FixturesTar 同时使用。" }
        New-Item -ItemType Directory -Path $fixtureTarget -Force | Out-Null
        $script:OwnedDirs.Add($fixtureTarget)
    }
    Assert-RefsPath $fixtureTarget
    if (-not (Test-Path -LiteralPath $tarExe -PathType Leaf)) { throw "找不到 $tarExe，无法解包 fixtures。" }
    Write-Step "解包 fixtures: $tarPath -> $fixtureTarget"
    $tarSw = [Diagnostics.Stopwatch]::StartNew()
    $tarOut = & $tarExe -xf $tarPath -C $fixtureTarget 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "tar.exe 解包失败（exit=$LASTEXITCODE）：$tarOut" }
    $fixtureCount = 0
    try { $fixtureCount = [IO.Directory]::GetFiles($fixtureTarget, '*', [IO.SearchOption]::AllDirectories).Length } catch { $fixtureCount = -1 }
    $meta.fixtures_tar = [ordered]@{
        path = $tarPath; sha256 = (Get-FileSha256 $tarPath); extract_ms = [math]::Round($tarSw.Elapsed.TotalMilliseconds, 1)
        extract_exit = 0; extracted_files = $fixtureCount; target = $fixtureTarget
    }
    Write-Step ("fixtures 解包完成: {0} 个文件, {1} ms" -f $fixtureCount, $meta.fixtures_tar.extract_ms)
}

switch ($Action) {
    'workspace' {
        if ($Fixtures) {
            $fixturesDir = [IO.Path]::GetFullPath($Fixtures)
            if (-not (Test-Path -LiteralPath $fixturesDir -PathType Container)) { throw "fixtures 目录不存在：$fixturesDir" }
        } elseif (Test-Path -LiteralPath (Join-Path $refsRoot 'fixtures') -PathType Container) {
            $fixturesDir = Join-Path $refsRoot 'fixtures'
        } else {
            throw "缺少 fixtures 目录：请用 -Fixtures 指定已准备好的 ReFS fixtures 树，或用 -FixturesTar 在本次临时目录解包。"
        }
        Assert-RefsPath $fixturesDir
        if ($Plan) {
            $planPath = [IO.Path]::GetFullPath($Plan)
            if (-not (Test-Path -LiteralPath $planPath -PathType Leaf)) { throw "plan.json 不存在：$planPath" }
        } else {
            $planPath = Find-PlanPath $refsRoot
        }
        $planSha = Get-FileSha256 $planPath
        if ($planSha -ne $script:PlanDigest) { throw "plan.json 摘要不匹配：$planSha（期望 $($script:PlanDigest)）" }
        $meta.fixtures = $fixturesDir
        $meta.plan = [ordered]@{ path = $planPath; sha256 = $planSha }
    }
    'init' {
        if ($Inputs) {
            $inputsDir = [IO.Path]::GetFullPath($Inputs)
            if (-not (Test-Path -LiteralPath $inputsDir -PathType Container)) { throw "inputs 目录不存在：$inputsDir" }
        } elseif (Test-Path -LiteralPath (Join-Path $refsRoot 'input') -PathType Container) {
            $inputsDir = Join-Path $refsRoot 'input'
        } else {
            throw "缺少 inputs 目录：请用 -Inputs 指定包含 $Cases 组目录的 ReFS 目录（可由 inputs.tar 解包）。"
        }
        Assert-RefsPath $inputsDir
        if (-not (Test-Path -LiteralPath (Join-Path $inputsDir $Cases) -PathType Container)) {
            $groups = @(Get-ChildItem -LiteralPath $inputsDir -Directory -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name) -join ','
            throw "$inputsDir 下缺少组目录 '$Cases'（现有：$groups）。"
        }
        $meta.inputs = $inputsDir
    }
    default { }
}
$sourceRoot = if ($Action -eq 'workspace') { $fixturesDir } elseif ($Action -eq 'init') { $inputsDir } else { '' }

# ---------------------------------------------------------------------------------------------
# 4. WPR 配置（唯一实例名 + 自定义小配置：fileio / cpu / wpa）
# ---------------------------------------------------------------------------------------------
$instance = 'FuFuForkTrace_' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$meta.wpr_instance = $instance
$wprpPath = Join-Path $outFull 'fufu-fork.wprp'
$keywords = [System.Collections.Generic.List[string]]::new()
foreach ($k in @('ProcessThread', 'FileIO', 'FileIOInit', 'DiskIO')) { $keywords.Add($k) }
if ($Profile -in @('cpu', 'wpa')) { $keywords.Add('SampledProfile') }
$keywordXml = ($keywords | ForEach-Object { '        <Keyword Value="' + $_ + '" />' }) -join "`r`n"
$stacksXml = ''
if ($Profile -eq 'wpa') {
    $stacksXml = "`r`n      <Stacks>`r`n        <Stack Value=`"SampledProfile`" />`r`n      </Stacks>"
}
$wprpXml = @"
<?xml version="1.0" encoding="utf-8"?>
<WindowsPerformanceRecorder Version="1.0">
  <Profiles>
    <SystemCollector Id="FF_System_Collector" Name="FF System Collector">
      <BufferSize Value="512" />
      <Buffers Value="64" />
    </SystemCollector>
    <SystemProvider Id="FF_System_Provider">
      <Keywords>
$keywordXml
      </Keywords>$stacksXml
    </SystemProvider>
    <Profile Id="FuFuForkTrace.Verbose.File" Name="FuFuForkTrace" Description="FuFuReFS short-window fork diagnosis" LoggingMode="File" DetailLevel="Verbose">
      <Collectors>
        <SystemCollectorId Value="FF_System_Collector">
          <SystemProviderId Value="FF_System_Provider" />
        </SystemCollectorId>
      </Collectors>
      <TraceMergeProperties>
        <TraceMergeProperty Id="FF_Merge" Name="FF_Merge">
          <DeletePreMergedTraceFiles Value="true" />
          <FileCompression Value="false" />
          <InjectOnly Value="false" />
          <CustomEvents>
            <CustomEvent Value="ImageId" />
            <CustomEvent Value="BuildInfo" />
            <CustomEvent Value="VolumeMapping" />
            <CustomEvent Value="EventMetadata" />
          </CustomEvents>
        </TraceMergeProperty>
      </TraceMergeProperties>
    </Profile>
  </Profiles>
</WindowsPerformanceRecorder>
"@
Set-Content -LiteralPath $wprpPath -Value $wprpXml -Encoding utf8
$profilesText = (& $wprExe -profiles $wprpPath 2>&1 | Out-String)
if ($LASTEXITCODE -ne 0 -or $profilesText -notmatch 'FuFuForkTrace') { throw "自定义 WPR 配置校验失败（exit=$LASTEXITCODE）：$profilesText" }
$meta.wpr_keywords = $keywords.ToArray()
$meta.wpr_stacks = ($Profile -eq 'wpa')

# ---------------------------------------------------------------------------------------------
# 5. 环境变量与命令行（保存/恢复）
# ---------------------------------------------------------------------------------------------
$oldPairCases = $env:PAIR_CASES
$oldPairTimings = $env:PAIR_TIMINGS
$meta.env_preexisting = [ordered]@{
    PAIR_CASES = $oldPairCases; PAIR_TIMINGS = $oldPairTimings
    PAIR_FR1_PROBE = $env:PAIR_FR1_PROBE; PAIR_READ_CACHE = $env:PAIR_READ_CACHE; PAIR_BASH = $env:PAIR_BASH
}

$dotnetArgs = switch ($Action) {
    'workspace' { @($dllPath, 'workspace', $refsRoot, $fixturesDir, $planPath) }
    'init' { @($dllPath, 'init', $refsRoot, $inputsDir, $Cases) }
    default { @($dllPath, 'shell', $refsRoot) }
}
$stdoutName = switch ($Action) { 'workspace' { 'fufu.jsonl' } 'init' { "ff-$Cases.json" } default { 'shell.json' } }
$meta.child_command = @('dotnet') + $dotnetArgs
$meta.cases = $Cases
$meta.action = $Action
$meta.profile = $Profile
$meta.store_timings = -not $NoStoreTimings

$tempFolder = Join-Path $outFull 'wpr-temp'
New-Item -ItemType Directory -Path $tempFolder -Force | Out-Null
$etlPath = Join-Path $outFull 'fufu-fork.etl'

$childExit = $null
$timedOut = $false
$rootPid = 0
$aggregated = $false
$summaryText = $null
$failure = $null

try {
    # -----------------------------------------------------------------------------------------
    # 6. 启动唯一 WPR 实例，然后立刻启动唯一被测进程
    # -----------------------------------------------------------------------------------------
    $startSw = [Diagnostics.Stopwatch]::StartNew()
    $script:WprStartAttempted = $true
    $startOutput = & $wprExe -start "$wprpPath!FuFuForkTrace" -filemode -recordtempto $tempFolder -instancename $instance 2>&1 | Out-String
    $startExit = $LASTEXITCODE
    $startSw.Stop()
    $statusAfterStart = (& $wprExe -status -instancename $instance 2>&1 | Out-String).Trim()
    if ($statusAfterStart -match 'recording is in progress') { $script:WprStarted = $true }
    $meta.wpr_start = [ordered]@{
        exit = $startExit; elapsed_ms = [math]::Round($startSw.Elapsed.TotalMilliseconds, 1)
        status_after_start = $statusAfterStart; output = $startOutput.Trim()
        command = "wpr -start <out>/fufu-fork.wprp!FuFuForkTrace -filemode -recordtempto <out>/wpr-temp -instancename $instance"
    }
    if ($startExit -ne 0 -or -not $script:WprStarted) { throw "wpr -start 失败（exit=$startExit）：$startOutput $statusAfterStart" }
    Write-Step ("WPR 实例已启动: {0} ({1} ms)" -f $instance, $meta.wpr_start.elapsed_ms)

    if ($Action -eq 'workspace') { $env:PAIR_CASES = $Cases } else { Remove-Item Env:PAIR_CASES -ErrorAction SilentlyContinue }
    if ($NoStoreTimings) { Remove-Item Env:PAIR_TIMINGS -ErrorAction SilentlyContinue } else { $env:PAIR_TIMINGS = '1' }

    $psi = [Diagnostics.ProcessStartInfo]::new($dotnetExe)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $script:RepoRoot
    foreach ($a in $dotnetArgs) { $psi.ArgumentList.Add($a) }
    $launchSw = [Diagnostics.Stopwatch]::StartNew()
    $proc = [Diagnostics.Process]::Start($psi)
    $rootPid = $proc.Id
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    $exited = $proc.WaitForExit([int]($TimeoutSeconds * 1000))
    if (-not $exited) {
        $timedOut = $true
        try { $proc.Kill($true) } catch { }
        $proc.WaitForExit()
    }
    $launchSw.Stop()
    $stdoutText = $outTask.GetAwaiter().GetResult()
    $stderrText = $errTask.GetAwaiter().GetResult()
    $childExit = if ($exited) { $proc.ExitCode } else { -1 }
    $proc.Dispose()
    $meta.child = [ordered]@{
        pid = $rootPid; exit_code = $childExit; timed_out = $timedOut
        elapsed_ms = [math]::Round($launchSw.Elapsed.TotalMilliseconds, 1)
        timeout_seconds = $TimeoutSeconds
    }
    [IO.File]::WriteAllText((Join-Path $outFull $stdoutName), $stdoutText, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $outFull 'stderr.log'), $stderrText, [Text.UTF8Encoding]::new($false))
    Write-Step ("被测进程结束: pid={0} exit={1} timeout={2} elapsed={3} ms" -f $rootPid, $childExit, $timedOut, $meta.child.elapsed_ms)

    # -----------------------------------------------------------------------------------------
    # 7. 立刻停止自己启动的 WPR 实例（只针对本次 instance）
    # -----------------------------------------------------------------------------------------
    $stopSw = [Diagnostics.Stopwatch]::StartNew()
    $stopOutput = & $wprExe -stop $etlPath -skipPdbGen -instancename $instance 2>&1 | Out-String
    $stopExit = $LASTEXITCODE
    $stopSw.Stop()
    $statusAfterStop = ''
    for ($poll = 0; $poll -lt 10; $poll++) {
        $statusAfterStop = (& $wprExe -status -instancename $instance 2>&1 | Out-String).Trim()
        if ($statusAfterStop -notmatch 'recording is in progress') { break }
        Start-Sleep -Milliseconds 200
    }
    if ($statusAfterStop -notmatch 'recording is in progress') { $script:WprStarted = $false }
    $meta.wpr_stop = [ordered]@{
        exit = $stopExit; elapsed_ms = [math]::Round($stopSw.Elapsed.TotalMilliseconds, 1)
        status_after_stop = $statusAfterStop; output = $stopOutput.Trim()
        command = "wpr -stop <out>/fufu-fork.etl -skipPdbGen -instancename $instance"
    }
    if ($script:WprStarted) { throw "wpr -stop 后本实例仍在录制：$statusAfterStop" }
    if ($stopExit -ne 0 -or -not (Test-Path -LiteralPath $etlPath -PathType Leaf)) { throw "wpr -stop 失败（exit=$stopExit）或未产出 ETL：$stopOutput" }
    Write-Step ("WPR 已停止: {0} ms, ETL {1:N1} MB" -f $meta.wpr_stop.elapsed_ms, ((Get-Item -LiteralPath $etlPath).Length / 1MB))

    # 校验没有动到他人会话
    $sessionsAfter = @(Get-EtwSessions)
    $meta.etw_sessions_after = $sessionsAfter
    $missingBefore = @($sessionsBefore | Where-Object { $sessionsAfter -notcontains $_ })
    $meta.foreign_sessions_preserved = ($missingBefore.Count -eq 0)
    $meta.our_sessions_leaked = @($sessionsAfter | Where-Object { $_ -like "WPR_initiated_${instance}_*" })
    if (-not $meta.foreign_sessions_preserved) { Write-Warning "录制前存在的会话有消失（本脚本未停止任何他人会话，可能由系统自身启停）：$($missingBefore -join '; ')" }

    # -----------------------------------------------------------------------------------------
    # 8. xperf dumper + 聚合
    # -----------------------------------------------------------------------------------------
    if ($NoDump) {
        $meta.dump = [ordered]@{ skipped = '-NoDump' }
    } elseif (-not $xperfExe) {
        $meta.dump = [ordered]@{ skipped = '找不到 xperf.exe' }
        Write-Warning '找不到 xperf.exe，跳过事件导出与聚合；ETL 已保留，可用 WPA 打开。'
    } else {
        $csvPath = Join-Path $outFull 'events.csv'
        $dumpSw = [Diagnostics.Stopwatch]::StartNew()
        $dumpOut = & $xperfExe -i $etlPath -o $csvPath -a dumper 2>&1 | Out-String
        $dumpExit = $LASTEXITCODE
        $dumpSw.Stop()
        $csvBytes = if (Test-Path -LiteralPath $csvPath) { (Get-Item -LiteralPath $csvPath).Length } else { 0 }
        $meta.dump = [ordered]@{
            tool = $xperfExe; exit = $dumpExit; elapsed_ms = [math]::Round($dumpSw.Elapsed.TotalMilliseconds, 1)
            csv = $csvPath; csv_bytes = $csvBytes; output = $dumpOut.Trim()
        }
        if ($dumpExit -ne 0 -or $csvBytes -eq 0) {
            throw "xperf -a dumper 失败（exit=$dumpExit，csv=$csvBytes 字节）：$dumpOut"
        }
        Write-Step ("xperf dumper 完成: {0:N1} MB, {1} ms" -f ($csvBytes / 1MB), $meta.dump.elapsed_ms)

        $aggregatorSource = @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

public static class FufuForkTraceAggregator
{
    private sealed class ProcInfo
    {
        public int Pid;
        public int Parent;
        public string Name = "";
        public string CommandLine = "";
        public long StartUs = -1;
        public long EndUs = -1;
        public string Scope = "other";
    }

    private sealed class Agg
    {
        public long Count;
        public long Bytes;
        public long ElapsedSum;
        public long ElapsedMax;
        public long Errors;
        public long DiskSvcSum;
    }

    private sealed class HandleState
    {
        public string Tree = "";
        public string Path = "";
        public long Ops;
    }

    private sealed class TreeScope
    {
        public long Creates;
        public long Closes;
        public long Cleanups;
        public long Ops;
        public int MaxOpsPerHandle;
        public HashSet<string> Handles = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> Paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CreatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class EmitRow
    {
        public int Pid;
        public string Process = "";
        public string Scope = "";
        public string Tree = "";
        public string Kind = "";
        public string Op = "";
        public Agg A;
    }

    private static readonly HashSet<string> FileIoNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "FileIoCreate", "FileIoCleanup", "FileIoClose", "FileIoFlush", "FileIoRead", "FileIoWrite",
        "FileIoSetInfo", "FileIoQueryInfo", "FileIoFSCTL", "FileIoDelete", "FileIoRename",
        "FileIoDirEnum", "FileIoDirNotify", "FileIoSetSecurity", "FileIoQuerySecurity",
        "FileIoSetEA", "FileIoQueryEA", "FileIoOpEnd"
    };

    public static string Run(string csvPath, string outDir, string refsRoot, string sourceRoot, int rootPid)
    {
        Directory.CreateDirectory(outDir);
        refsRoot = NormalizeRoot(refsRoot);
        sourceRoot = NormalizeRoot(sourceRoot);
        Dictionary<string, string> volumeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, ProcInfo> procs = new Dictionary<int, ProcInfo>();
        Dictionary<string, Agg> aggs = new Dictionary<string, Agg>(StringComparer.Ordinal);
        Dictionary<string, HandleState> handles = new Dictionary<string, HandleState>(StringComparer.Ordinal);
        Dictionary<string, string> handleTree = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, TreeScope> treeScopes = new Dictionary<string, TreeScope>(StringComparer.Ordinal);
        Dictionary<int, long> cpuSamples = new Dictionary<int, long>();
        Dictionary<string, HashSet<string>> treePaths = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> treeCreatePaths = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        long rows = 0, fileIoRows = 0, firstUs = -1, lastUs = -1;
        List<string> f = new List<string>(24);
        using (StreamReader reader = new StreamReader(csvPath, Encoding.UTF8, false, 1 << 20))
        {
            string raw;
            while ((raw = reader.ReadLine()) != null)
            {
                string line = raw.TrimStart();
                int comma = line.IndexOf(',');
                if (comma <= 0) continue;
                string ev = line.Substring(0, comma).Trim();
                bool interesting = ev == "P-Start" || ev == "P-End" || ev == "VolumeMapping" || ev == "DiskRead" || ev == "DiskWrite" || ev == "SampledProfile" || FileIoNames.Contains(ev);
                if (!interesting) continue;
                ParseFields(line, f);
                if (f.Count < 3) continue;
                long ts;
                if (!long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ts)) continue;
                rows++;
                if (firstUs < 0 || ts < firstUs) firstUs = ts;
                if (ts > lastUs) lastUs = ts;

                if (ev == "VolumeMapping")
                {
                    if (f.Count > 3 && f[2].Length > 0 && f[3].Length > 0) volumeMap[f[2].Trim()] = f[3].Trim();
                    continue;
                }
                if (ev == "SampledProfile")
                {
                    string spname; int sPid;
                    ParseProcField(f[2], out spname, out sPid);
                    if (sPid < 0) continue;
                    ProcInfo spi;
                    if (!procs.TryGetValue(sPid, out spi)) { spi = new ProcInfo(); spi.Pid = sPid; spi.Name = spname; procs[sPid] = spi; }
                    else if (spi.Name.Length == 0) spi.Name = spname;
                    long sc;
                    cpuSamples.TryGetValue(sPid, out sc);
                    cpuSamples[sPid] = sc + 1;
                    continue;
                }
                if (ev == "P-Start" || ev == "P-End")
                {
                    string pname; int pid;
                    ParseProcField(f[2], out pname, out pid);
                    if (pid <= 0) continue;
                    ProcInfo p;
                    if (!procs.TryGetValue(pid, out p)) { p = new ProcInfo(); p.Pid = pid; procs[pid] = p; }
                    if (pname.Length > 0) p.Name = pname;
                    int parent = 0;
                    if (f.Count > 3) int.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out parent);
                    if (ev == "P-Start")
                    {
                        if (p.Parent == 0) p.Parent = parent;
                        if (f.Count > 9) p.CommandLine = Truncate(f[9], 400);
                        if (p.StartUs < 0 || ts < p.StartUs) p.StartUs = ts;
                    }
                    else
                    {
                        p.EndUs = ts;
                    }
                    continue;
                }

                fileIoRows++;
                string procName; int procPid;
                ParseProcField(f[2], out procName, out procPid);
                ProcInfo pi;
                if (!procs.TryGetValue(procPid, out pi)) { pi = new ProcInfo(); pi.Pid = procPid; pi.Name = procName; procs[procPid] = pi; }
                else if (pi.Name.Length == 0) pi.Name = procName;

                if (ev == "DiskRead" || ev == "DiskWrite")
                {
                    if (f.Count < 16) continue;
                    ulong foU = 0; ParseHex(f[14], out foU);
                    string dpath = ConvertPath(CleanPath(f[15]), volumeMap);
                    string dtree = ClassifyTree(dpath, refsRoot, sourceRoot);
                    long iosize = 0; TryParseNum(f[7], out iosize);
                    long delapsed = 0; long.TryParse(f[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out delapsed);
                    long dsvc = 0; long.TryParse(f[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out dsvc);
                    Agg da = GetAgg(aggs, procPid, dtree, "disk", ev);
                    da.Count++; da.Bytes += iosize; da.ElapsedSum += delapsed; if (delapsed > da.ElapsedMax) da.ElapsedMax = delapsed; da.DiskSvcSum += dsvc;
                    continue;
                }

                string foHex = "";
                if (f.Count > 8) foHex = NormalizeHandle(f[8]);

                if (ev == "FileIoOpEnd")
                {
                    if (f.Count < 14) continue;
                    string type = f[12].Trim();
                    if (type.Length == 0) type = "Unknown";
                    string opath = ConvertPath(CleanPath(f[13]), volumeMap);
                    string otree = ClassifyTree(opath, refsRoot, sourceRoot);
                    if (otree == "unknown" && foHex.Length > 0)
                    {
                        string ht;
                        if (handleTree.TryGetValue(procPid.ToString(CultureInfo.InvariantCulture) + "|" + foHex, out ht)) otree = ht;
                    }
                    long oelapsed = 0; long.TryParse(f[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out oelapsed);
                    Agg oa = GetAgg(aggs, procPid, otree, "completion", type);
                    oa.Count++; oa.ElapsedSum += oelapsed; if (oelapsed > oa.ElapsedMax) oa.ElapsedMax = oelapsed;
                    if (!IsZeroStatus(f[10])) oa.Errors++;
                    continue;
                }

                string path = ExtractFileIoPath(ev, f);
                path = ConvertPath(CleanPath(path), volumeMap);
                string tree = ClassifyTree(path, refsRoot, sourceRoot);
                long bytes = 0;
                if (ev == "FileIoRead" || ev == "FileIoWrite")
                {
                    if (f.Count > 10) TryParseNum(f[10], out bytes);
                }
                if (foHex.Length > 0)
                {
                    string htk = procPid.ToString(CultureInfo.InvariantCulture) + "|" + foHex;
                    string prevTree;
                    if (!handleTree.TryGetValue(htk, out prevTree)) handleTree[htk] = tree;
                    else if ((prevTree == "unknown" || prevTree == "outside") && tree != "unknown" && tree != "outside") handleTree[htk] = tree;
                }
                Agg a = GetAgg(aggs, procPid, tree, "op", ev);
                a.Count++;
                if (bytes > 0) a.Bytes += bytes;

                string pk = procPid.ToString(CultureInfo.InvariantCulture) + "|" + tree;
                TreeScope tscope;
                if (!treeScopes.TryGetValue(pk, out tscope)) { tscope = new TreeScope(); treeScopes[pk] = tscope; }
                if (path.Length > 0) tscope.Paths.Add(path);
                if (ev == "FileIoCreate") { tscope.Creates++; if (path.Length > 0) tscope.CreatePaths.Add(path); }
                else if (ev == "FileIoClose") tscope.Closes++;
                else if (ev == "FileIoCleanup") tscope.Cleanups++;
                if (foHex.Length > 0)
                {
                    string hk = pk + "|" + foHex;
                    HandleState hs;
                    if (!handles.TryGetValue(hk, out hs)) { hs = new HandleState(); hs.Tree = tree; hs.Path = path; handles[hk] = hs; }
                    else if (hs.Path.Length == 0 && path.Length > 0) hs.Path = path;
                    hs.Ops++;
                    tscope.Ops++;
                    tscope.Handles.Add(foHex);
                    if (hs.Ops > tscope.MaxOpsPerHandle) tscope.MaxOpsPerHandle = (int)hs.Ops;
                }
                if (IsRefsTree(tree))
                {
                    HashSet<string> set;
                    if (!treePaths.TryGetValue(tree, out set)) { set = new HashSet<string>(StringComparer.OrdinalIgnoreCase); treePaths[tree] = set; }
                    if (path.Length > 0) set.Add(path);
                    if (ev == "FileIoCreate" && path.Length > 0)
                    {
                        HashSet<string> cset;
                        if (!treeCreatePaths.TryGetValue(tree, out cset)) { cset = new HashSet<string>(StringComparer.OrdinalIgnoreCase); treeCreatePaths[tree] = cset; }
                        cset.Add(path);
                    }
                }
            }
        }

        // 进程树与作用域：rootPid 及其后代 = traced，其余 = other
        Dictionary<int, List<int>> children = new Dictionary<int, List<int>>();
        foreach (ProcInfo p in procs.Values)
        {
            if (p.Parent > 0 && p.Parent != p.Pid)
            {
                List<int> list;
                if (!children.TryGetValue(p.Parent, out list)) { list = new List<int>(); children[p.Parent] = list; }
                list.Add(p.Pid);
            }
        }
        HashSet<int> traced = new HashSet<int>();
        Queue<int> queue = new Queue<int>();
        traced.Add(rootPid);
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            List<int> list;
            if (children.TryGetValue(cur, out list))
            {
                for (int i = 0; i < list.Count; i++) { if (traced.Add(list[i])) queue.Enqueue(list[i]); }
            }
        }
        if (!procs.ContainsKey(rootPid))
        {
            ProcInfo rp = new ProcInfo(); rp.Pid = rootPid; rp.Name = "dotnet.exe"; procs[rootPid] = rp;
        }
        foreach (ProcInfo p in procs.Values) { p.Scope = p.Pid == rootPid ? "root" : (traced.Contains(p.Pid) ? "child" : "other"); }

        UTF8Encoding utf8 = new UTF8Encoding(false);
        CultureInfo inv = CultureInfo.InvariantCulture;

        // processes.csv
        List<ProcInfo> procList = new List<ProcInfo>(procs.Values);
        procList.Sort(delegate(ProcInfo a, ProcInfo b)
        {
            int ra = ScopeRank(a.Scope), rb = ScopeRank(b.Scope);
            if (ra != rb) return ra - rb;
            return a.Pid.CompareTo(b.Pid);
        });
        using (StreamWriter w = new StreamWriter(Path.Combine(outDir, "processes.csv"), false, utf8))
        {
            w.WriteLine("pid,process,scope,parent_pid,start_us,end_us,cpu_samples,command_line");
            foreach (ProcInfo p in procList)
            {
                long samples = 0;
                cpuSamples.TryGetValue(p.Pid, out samples);
                w.WriteLine(p.Pid.ToString(inv) + "," + Csv(p.Name) + "," + p.Scope + "," + p.Parent.ToString(inv) + "," +
                    p.StartUs.ToString(inv) + "," + p.EndUs.ToString(inv) + "," + samples.ToString(inv) + "," + Csv(p.CommandLine));
            }
        }

        // cpu-samples.csv（仅在采集到 SampledProfile 时内容非空）
        List<int> samplePids = new List<int>(cpuSamples.Keys);
        samplePids.Sort(delegate(int a, int b)
        {
            int ra = ScopeRank(procs[a].Scope), rb = ScopeRank(procs[b].Scope);
            if (ra != rb) return ra - rb;
            int c = cpuSamples[b].CompareTo(cpuSamples[a]);
            if (c != 0) return c;
            return a.CompareTo(b);
        });
        using (StreamWriter w = new StreamWriter(Path.Combine(outDir, "cpu-samples.csv"), false, utf8))
        {
            w.WriteLine("pid,process,scope,samples");
            foreach (int pid in samplePids)
            {
                w.WriteLine(pid.ToString(inv) + "," + Csv(procs[pid].Name) + "," + procs[pid].Scope + "," + cpuSamples[pid].ToString(inv));
            }
        }

        // fileio-ops.csv
        List<EmitRow> emit = new List<EmitRow>();
        foreach (KeyValuePair<string, Agg> kv in aggs)
        {
            string[] parts = kv.Key.Split('|');
            int pid = int.Parse(parts[0], inv);
            ProcInfo p = procs[pid];
            EmitRow r = new EmitRow();
            r.Pid = pid; r.Process = p.Name; r.Scope = p.Scope; r.Tree = parts[1]; r.Kind = parts[2]; r.Op = parts[3]; r.A = kv.Value;
            emit.Add(r);
        }
        emit.Sort(delegate(EmitRow a, EmitRow b)
        {
            int ra = ScopeRank(a.Scope), rb = ScopeRank(b.Scope);
            if (ra != rb) return ra - rb;
            int c = a.Pid.CompareTo(b.Pid);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Tree, b.Tree);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Kind, b.Kind);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Op, b.Op);
        });
        using (StreamWriter w = new StreamWriter(Path.Combine(outDir, "fileio-ops.csv"), false, utf8))
        {
            w.WriteLine("pid,process,scope,tree,kind,op,count,bytes,elapsed_us_sum,elapsed_us_max,errors,disk_service_us_sum");
            foreach (EmitRow r in emit)
            {
                w.WriteLine(r.Pid.ToString(inv) + "," + Csv(r.Process) + "," + r.Scope + "," + r.Tree + "," + r.Kind + "," + Csv(r.Op) + "," +
                    r.A.Count.ToString(inv) + "," + r.A.Bytes.ToString(inv) + "," + r.A.ElapsedSum.ToString(inv) + "," + r.A.ElapsedMax.ToString(inv) + "," +
                    r.A.Errors.ToString(inv) + "," + r.A.DiskSvcSum.ToString(inv));
            }
        }

        // handles.csv
        List<string> scopeKeys = new List<string>(treeScopes.Keys);
        scopeKeys.Sort(delegate(string x, string y)
        {
            int px = int.Parse(x.Split('|')[0], inv), py = int.Parse(y.Split('|')[0], inv);
            string sx = procs[px].Scope, sy = procs[py].Scope;
            int r1 = ScopeRank(sx), r2 = ScopeRank(sy);
            if (r1 != r2) return r1 - r2;
            int c = px.CompareTo(py);
            if (c != 0) return c;
            return string.CompareOrdinal(x.Split('|')[1], y.Split('|')[1]);
        });
        using (StreamWriter w = new StreamWriter(Path.Combine(outDir, "handles.csv"), false, utf8))
        {
            w.WriteLine("pid,process,scope,tree,creates,closes,cleanups,distinct_handles,distinct_create_paths,distinct_paths,extra_creates,ops,max_ops_per_handle,mean_ops_per_handle");
            foreach (string key in scopeKeys)
            {
                string[] parts = key.Split('|');
                int pid = int.Parse(parts[0], inv);
                TreeScope ts = treeScopes[key];
                ProcInfo p = procs[pid];
                long extra = ts.Creates - ts.CreatePaths.Count; if (extra < 0) extra = 0;
                double mean = ts.Handles.Count > 0 ? ((double)ts.Ops / ts.Handles.Count) : 0;
                w.WriteLine(pid.ToString(inv) + "," + Csv(p.Name) + "," + p.Scope + "," + parts[1] + "," +
                    ts.Creates.ToString(inv) + "," + ts.Closes.ToString(inv) + "," + ts.Cleanups.ToString(inv) + "," +
                    ts.Handles.Count.ToString(inv) + "," + ts.CreatePaths.Count.ToString(inv) + "," + ts.Paths.Count.ToString(inv) + "," +
                    extra.ToString(inv) + "," + ts.Ops.ToString(inv) + "," + ts.MaxOpsPerHandle.ToString(inv) + "," + mean.ToString("0.##", inv));
            }
        }

        // 汇总（traced / other × tree × kind × op）
        Dictionary<string, Dictionary<string, Agg>> tracedTree = new Dictionary<string, Dictionary<string, Agg>>(StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, Agg>> otherTree = new Dictionary<string, Dictionary<string, Agg>>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, Agg> kv in aggs)
        {
            string[] parts = kv.Key.Split('|');
            int pid = int.Parse(parts[0], inv);
            ProcInfo p = procs[pid];
            bool isTraced = p.Scope != "other";
            Dictionary<string, Dictionary<string, Agg>> target = isTraced ? tracedTree : otherTree;
            Dictionary<string, Agg> byTree;
            if (!target.TryGetValue(parts[1], out byTree)) { byTree = new Dictionary<string, Agg>(StringComparer.Ordinal); target[parts[1]] = byTree; }
            string sub = parts[2] + "|" + parts[3];
            Agg existing;
            if (!byTree.TryGetValue(sub, out existing)) { byTree[sub] = Clone(kv.Value); }
            else
            {
                existing.Count += kv.Value.Count; existing.Bytes += kv.Value.Bytes; existing.ElapsedSum += kv.Value.ElapsedSum;
                if (kv.Value.ElapsedMax > existing.ElapsedMax) existing.ElapsedMax = kv.Value.ElapsedMax;
                existing.Errors += kv.Value.Errors; existing.DiskSvcSum += kv.Value.DiskSvcSum;
            }
        }

        string summary = BuildSummary(csvPath, outDir, rootPid, rows, fileIoRows, firstUs, lastUs, procList, tracedTree, otherTree, treePaths, treeCreatePaths, cpuSamples);
        File.WriteAllText(Path.Combine(outDir, "summary.txt"), summary, utf8);
        File.WriteAllText(Path.Combine(outDir, "summary.json"), BuildJson(csvPath, rootPid, rows, fileIoRows, firstUs, lastUs, procList, tracedTree, otherTree, treePaths, treeCreatePaths, cpuSamples), utf8);
        return summary;
    }

    private static string BuildSummary(string csvPath, string outDir, int rootPid, long rows, long fileIoRows, long firstUs, long lastUs,
        List<ProcInfo> procs, Dictionary<string, Dictionary<string, Agg>> tracedTree, Dictionary<string, Dictionary<string, Agg>> otherTree,
        Dictionary<string, HashSet<string>> treePaths, Dictionary<string, HashSet<string>> treeCreatePaths, Dictionary<int, long> cpuSamples)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("FufuReFS trace-fork aggregation");
        sb.AppendLine("events_file: " + csvPath);
        sb.AppendLine("out_dir: " + outDir);
        sb.AppendLine("rows: " + rows.ToString(inv) + " (fileio rows: " + fileIoRows.ToString(inv) + "), timestamps_us: " +
            firstUs.ToString(inv) + ".." + lastUs.ToString(inv) + " span=" + (firstUs >= 0 ? (lastUs - firstUs).ToString(inv) : "0") + " us");
        sb.AppendLine("root_pid: " + rootPid.ToString(inv));
        sb.AppendLine("notes:");
        sb.AppendLine("  - ETW FileIO is system wide; only the window is short. Events are attributed by PID/process tree.");
        sb.AppendLine("  - HOST LIMIT (verified on this machine): WPR FileIo/DiskIO events cover NTFS (C:/D:) but NOT the ReFS volume (R:).");
        sb.AppendLine("    A 100-file write/read on R: produced 0 FileIo/DiskIO events with this custom profile and with WPR built-in FileIO.light.");
        sb.AppendLine("    So source/target/db trees (all on ReFS) will be absent here; use Store timings (PAIR_TIMINGS=1 / store-report) or a");
        sb.AppendLine("    small manual Procmon capture for R: per-file op counts. WPR still gives per-process CPU samples (-Profile cpu/wpa),");
        sb.AppendLine("    SampledProfile stacks (-Profile wpa), the process tree, and FileIo events for NTFS paths.");
        sb.AppendLine("  - elapsed_* are per-operation waits from FileIoOpEnd / DiskRead / DiskWrite. Concurrent operations overlap;");
        sb.AppendLine("    do not add them up as wall clock. Units: microseconds (calibrated: P-Start to P-End 312822 == ~313 ms).");
        sb.AppendLine("  - errors = FileIoOpEnd Status != 0 (includes normal statuses such as STATUS_NO_MORE_FILES on directory enumeration).");
        sb.AppendLine("  - tree: source = fixtures/inputs root; target = row-*/work; db = row-*/db or init-*; refs-other = other paths under ReFS root; outside = rest.");
        sb.AppendLine();
        sb.AppendLine("processes (root + descendants = traced):");
        sb.AppendLine("  pid      scope  parent   start_us   end_us     cpu_samples  name");
        foreach (ProcInfo p in procs)
        {
            if (p.Scope == "other") continue;
            long samples = 0;
            cpuSamples.TryGetValue(p.Pid, out samples);
            sb.AppendLine("  " + p.Pid.ToString(inv).PadRight(8) + " " + p.Scope.PadRight(6) + " " + p.Parent.ToString(inv).PadRight(8) + " " +
                p.StartUs.ToString(inv).PadRight(10) + " " + p.EndUs.ToString(inv).PadRight(10) + " " + samples.ToString(inv).PadRight(12) + " " + p.Name);
        }
        long totalSamples = 0;
        foreach (long v in cpuSamples.Values) totalSamples += v;
        sb.AppendLine();
        if (totalSamples == 0)
        {
            sb.AppendLine("cpu samples: none in trace (use -Profile cpu or -Profile wpa to add SampledProfile).");
        }
        else
        {
            sb.AppendLine("cpu samples (SampledProfile; per-PID sample counts, 1 sample ~= one sampling interval; total " + totalSamples.ToString(inv) + "):");
            long tracedSamples = 0;
            foreach (ProcInfo p in procs)
            {
                if (p.Scope == "other") continue;
                long s = 0; cpuSamples.TryGetValue(p.Pid, out s);
                tracedSamples += s;
            }
            sb.AppendLine("  traced total: " + tracedSamples.ToString(inv) + " samples");
            List<int> otherPids = new List<int>();
            foreach (int pid in cpuSamples.Keys) otherPids.Add(pid);
            otherPids.Sort(delegate(int a, int b) { return cpuSamples[b].CompareTo(cpuSamples[a]); });
            sb.AppendLine("  top pids overall (pid, process, scope, samples):");
            int shown = 0;
            foreach (int pid in otherPids)
            {
                if (shown >= 10) break;
                ProcInfo op = null;
                foreach (ProcInfo p in procs) { if (p.Pid == pid) { op = p; break; } }
                string nm = op != null ? op.Name : "";
                string sc = op != null ? op.Scope : "";
                sb.AppendLine("    " + pid.ToString(inv).PadRight(8) + " " + nm.PadRight(24) + " " + sc.PadRight(6) + " " + cpuSamples[pid].ToString(inv));
                shown++;
            }
        }
        foreach (string group in new string[] { "traced", "other" })
        {
            Dictionary<string, Dictionary<string, Agg>> src = group == "traced" ? tracedTree : otherTree;
            if (src.Count == 0) continue;
            sb.AppendLine();
            sb.AppendLine("== group: " + group + " ==");
            List<string> trees = new List<string>(src.Keys);
            trees.Sort(string.CompareOrdinal);
            foreach (string tree in trees)
            {
                long distinctPaths = 0, distinctCreated = 0;
                HashSet<string> tp, tc;
                if (treePaths.TryGetValue(tree, out tp)) distinctPaths = tp.Count;
                if (treeCreatePaths.TryGetValue(tree, out tc)) distinctCreated = tc.Count;
                sb.AppendLine("tree=" + tree + " distinct_paths=" + distinctPaths.ToString(inv) + " distinct_created_paths=" + distinctCreated.ToString(inv));
                Dictionary<string, Agg> bySub = src[tree];
                List<string> subs = new List<string>(bySub.Keys);
                subs.Sort(string.CompareOrdinal);
                sb.AppendLine("  kind        op                count       per_path   bytes            elapsed_ms_sum  elapsed_ms_max  errors  disk_svc_ms_sum");
                foreach (string sub in subs)
                {
                    string[] sp = sub.Split('|');
                    Agg a = bySub[sub];
                    string per = distinctPaths > 0 ? ((double)a.Count / distinctPaths).ToString("0.###", inv) : "-";
                    sb.AppendLine("  " + sp[0].PadRight(11) + " " + sp[1].PadRight(17) + " " + a.Count.ToString(inv).PadRight(11) + " " + per.PadRight(10) + " " +
                        a.Bytes.ToString(inv).PadRight(16) + " " + (a.ElapsedSum / 1000.0).ToString("0.###", inv).PadRight(15) + " " +
                        (a.ElapsedMax / 1000.0).ToString("0.###", inv).PadRight(15) + " " + a.Errors.ToString(inv).PadRight(7) + " " +
                        (a.DiskSvcSum / 1000.0).ToString("0.###", inv));
                }
            }
        }
        sb.AppendLine();
        sb.AppendLine("other processes: see processes.csv and fileio-ops.csv (scope=other) for per-PID rows.");
        sb.AppendLine("WPA: open fufu-fork.etl with wpa.exe, add the File I/O graph/table, filter by Process Name (PID) or Process Tree.");
        return sb.ToString();
    }

    private static string BuildJson(string csvPath, int rootPid, long rows, long fileIoRows, long firstUs, long lastUs,
        List<ProcInfo> procs, Dictionary<string, Dictionary<string, Agg>> tracedTree, Dictionary<string, Dictionary<string, Agg>> otherTree,
        Dictionary<string, HashSet<string>> treePaths, Dictionary<string, HashSet<string>> treeCreatePaths, Dictionary<int, long> cpuSamples)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        StringBuilder sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append("  \"events_file\": " + JsonStr(csvPath) + ",\n");
        sb.Append("  \"rows\": " + rows.ToString(inv) + ", \"fileio_rows\": " + fileIoRows.ToString(inv) + ",\n");
        sb.Append("  \"first_us\": " + firstUs.ToString(inv) + ", \"last_us\": " + lastUs.ToString(inv) + ", \"root_pid\": " + rootPid.ToString(inv) + ",\n");
        long totalSamples = 0;
        foreach (long v in cpuSamples.Values) totalSamples += v;
        sb.Append("  \"cpu_samples_total\": " + totalSamples.ToString(inv) + ",\n");
        sb.Append("  \"processes\": [");
        bool first = true;
        foreach (ProcInfo p in procs)
        {
            if (p.Scope == "other") continue;
            if (!first) sb.Append(",");
            first = false;
            long samples = 0; cpuSamples.TryGetValue(p.Pid, out samples);
            sb.Append("\n    {\"pid\": " + p.Pid.ToString(inv) + ", \"name\": " + JsonStr(p.Name) + ", \"scope\": " + JsonStr(p.Scope) +
                ", \"parent_pid\": " + p.Parent.ToString(inv) + ", \"start_us\": " + p.StartUs.ToString(inv) + ", \"end_us\": " + p.EndUs.ToString(inv) +
                ", \"cpu_samples\": " + samples.ToString(inv) + "}");
        }
        sb.Append("\n  ],\n");
        sb.Append("  \"groups\": {\n");
        sb.Append("    \"traced\": ");
        AppendJsonGroup(sb, tracedTree, treePaths, treeCreatePaths);
        sb.Append(",\n    \"other\": ");
        AppendJsonGroup(sb, otherTree, treePaths, treeCreatePaths);
        sb.Append("\n  }\n}\n");
        return sb.ToString();
    }

    private static void AppendJsonGroup(StringBuilder sb, Dictionary<string, Dictionary<string, Agg>> group,
        Dictionary<string, HashSet<string>> treePaths, Dictionary<string, HashSet<string>> treeCreatePaths)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        sb.Append("{");
        List<string> trees = new List<string>(group.Keys);
        trees.Sort(string.CompareOrdinal);
        bool firstTree = true;
        foreach (string tree in trees)
        {
            if (!firstTree) sb.Append(",");
            firstTree = false;
            long distinctPaths = 0, distinctCreated = 0;
            HashSet<string> tp, tc;
            if (treePaths.TryGetValue(tree, out tp)) distinctPaths = tp.Count;
            if (treeCreatePaths.TryGetValue(tree, out tc)) distinctCreated = tc.Count;
            sb.Append("\n      " + JsonStr(tree) + ": {\"distinct_paths\": " + distinctPaths.ToString(inv) + ", \"distinct_created_paths\": " + distinctCreated.ToString(inv) + ", \"events\": {");
            Dictionary<string, Agg> bySub = group[tree];
            List<string> subs = new List<string>(bySub.Keys);
            subs.Sort(string.CompareOrdinal);
            bool firstSub = true;
            foreach (string sub in subs)
            {
                if (!firstSub) sb.Append(",");
                firstSub = false;
                Agg a = bySub[sub];
                sb.Append("\n        " + JsonStr(sub) + ": {\"count\": " + a.Count.ToString(inv) + ", \"bytes\": " + a.Bytes.ToString(inv) +
                    ", \"elapsed_us_sum\": " + a.ElapsedSum.ToString(inv) + ", \"elapsed_us_max\": " + a.ElapsedMax.ToString(inv) +
                    ", \"errors\": " + a.Errors.ToString(inv) + ", \"disk_service_us_sum\": " + a.DiskSvcSum.ToString(inv) + "}");
            }
            sb.Append("\n      }}");
        }
        sb.Append("\n    }");
    }

    private static Agg Clone(Agg a)
    {
        Agg c = new Agg();
        c.Count = a.Count; c.Bytes = a.Bytes; c.ElapsedSum = a.ElapsedSum; c.ElapsedMax = a.ElapsedMax; c.Errors = a.Errors; c.DiskSvcSum = a.DiskSvcSum;
        return c;
    }

    private static int ScopeRank(string scope)
    {
        if (scope == "root") return 0;
        if (scope == "child") return 1;
        return 2;
    }

    private static string Csv(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.IndexOf(',') < 0 && s.IndexOf('"') < 0 && s.IndexOf('\n') < 0 && s.IndexOf('\r') < 0) return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    private static string JsonStr(string s)
    {
        if (s == null) return "\"\"";
        StringBuilder sb = new StringBuilder("\"");
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') sb.Append("\\\"");
            else if (c == '\\') sb.Append("\\\\");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < 32) sb.Append("\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        sb.Append("\"");
        return sb.ToString();
    }

    private static string NormalizeRoot(string root)
    {
        if (string.IsNullOrEmpty(root)) return "";
        root = root.Trim();
        while (root.Length > 1 && (root[root.Length - 1] == '\\' || root[root.Length - 1] == '/')) root = root.Substring(0, root.Length - 1);
        return root;
    }

    private static bool UnderRoot(string path, string root, out string rel)
    {
        rel = "";
        if (root.Length == 0 || path.Length < root.Length) return false;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Length == root.Length) { rel = ""; return true; }
        if (path[root.Length] == '\\' || root[root.Length - 1] == '\\')
        {
            rel = path.Substring(root.Length).TrimStart('\\');
            return true;
        }
        return false;
    }

    private static string ClassifyTree(string path, string refsRoot, string sourceRoot)
    {
        if (string.IsNullOrEmpty(path)) return "unknown";
        string rel;
        if (UnderRoot(path, sourceRoot, out rel)) return "source";
        if (UnderRoot(path, refsRoot, out rel))
        {
            if (rel.Length == 0) return "refs-other";
            int slash = rel.IndexOf('\\');
            string first = slash < 0 ? rel : rel.Substring(0, slash);
            if (first.StartsWith("row-", StringComparison.OrdinalIgnoreCase))
            {
                if (slash < 0) return "refs-other";
                string rest = rel.Substring(slash + 1);
                int slash2 = rest.IndexOf('\\');
                string second = slash2 < 0 ? rest : rest.Substring(0, slash2);
                if (second.Equals("work", StringComparison.OrdinalIgnoreCase)) return "target";
                if (second.Equals("db", StringComparison.OrdinalIgnoreCase)) return "db";
                return "refs-other";
            }
            if (first.StartsWith("init-", StringComparison.OrdinalIgnoreCase)) return "db";
            return "refs-other";
        }
        return "outside";
    }

    private static bool IsRefsTree(string tree)
    {
        return tree == "source" || tree == "target" || tree == "db" || tree == "refs-other";
    }

    private static string ConvertPath(string path, Dictionary<string, string> volumeMap)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (path.StartsWith("\\??\\", StringComparison.Ordinal)) path = path.Substring(4);
        else if (path.StartsWith("\\\\?\\", StringComparison.Ordinal)) path = path.Substring(4);
        if (path.StartsWith("\\Device\\", StringComparison.Ordinal) && volumeMap.Count > 0)
        {
            string bestKey = null;
            foreach (string key in volumeMap.Keys)
            {
                if (path.StartsWith(key, StringComparison.OrdinalIgnoreCase) && (bestKey == null || key.Length > bestKey.Length)) bestKey = key;
            }
            if (bestKey != null)
            {
                string rest = path.Substring(bestKey.Length);
                string dos = volumeMap[bestKey];
                if (dos.EndsWith("\\", StringComparison.Ordinal) && rest.StartsWith("\\", StringComparison.Ordinal)) rest = rest.Substring(1);
                return dos + rest;
            }
        }
        return path;
    }

    private static string CleanPath(string s)
    {
        if (s == null) return "";
        s = s.Trim();
        if (s == "\"\"") return "";
        return s;
    }

    private static string ExtractFileIoPath(string ev, List<string> f)
    {
        int idx = -1;
        switch (ev)
        {
            case "FileIoCreate": idx = 12; break;
            case "FileIoRead": idx = 14; break;
            case "FileIoWrite": idx = 14; break;
            case "FileIoClose": idx = 9; break;
            case "FileIoCleanup": idx = 9; break;
            case "FileIoFlush": idx = 9; break;
            case "FileIoDirEnum": idx = 13; break;
            case "FileIoDirNotify": idx = 13; break;
            default: idx = 11; break;
        }
        if (idx >= 0 && idx < f.Count && f[idx].Length > 0)
        {
            string v = f[idx].Trim();
            if (v.Length > 0 && v != "\"\"") return v;
        }
        // 回退：从右往左找类似路径的字段
        for (int i = f.Count - 1; i >= 9; i--)
        {
            string v = f[i].Trim();
            if (v.Length < 3) continue;
            if (v.IndexOf(":\\", StringComparison.Ordinal) >= 0 || v.StartsWith("\\Device\\", StringComparison.OrdinalIgnoreCase) || v.StartsWith("\\\\", StringComparison.Ordinal)) return v;
        }
        return "";
    }

    private static void ParseFields(string line, List<string> buf)
    {
        buf.Clear();
        int i = 0, n = line.Length;
        StringBuilder sb = new StringBuilder();
        while (i < n)
        {
            while (i < n && line[i] == ' ') i++;
            sb.Length = 0;
            if (i < n && line[i] == '"')
            {
                i++;
                while (i < n)
                {
                    char c = line[i++];
                    if (c == '"')
                    {
                        if (i < n && line[i] == '"') { sb.Append('"'); i++; }
                        else break;
                    }
                    else sb.Append(c);
                }
                while (i < n && line[i] != ',') i++;
            }
            else
            {
                while (i < n && line[i] != ',') { sb.Append(line[i]); i++; }
            }
            buf.Add(sb.ToString().Trim());
            if (i < n && line[i] == ',') i++;
        }
    }

    private static void ParseProcField(string field, out string name, out int pid)
    {
        name = field.Trim();
        pid = 0;
        if (name.Length == 0) return;
        int lp = name.LastIndexOf('(');
        int rp = name.LastIndexOf(')');
        if (lp >= 0 && rp > lp)
        {
            int parsed;
            if (int.TryParse(name.Substring(lp + 1, rp - lp - 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                pid = parsed;
                name = name.Substring(0, lp).Trim();
            }
        }
    }

    private static bool ParseHex(string s, out ulong value)
    {
        value = 0;
        if (string.IsNullOrEmpty(s)) return false;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static void TryParseNum(string s, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(s)) return;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            ulong u;
            if (ParseHex(s, out u)) value = (long)u;
            return;
        }
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static string NormalizeHandle(string s)
    {
        ulong u;
        if (ParseHex(s, out u)) return u.ToString("x16", CultureInfo.InvariantCulture);
        return (s ?? "").Trim().ToLowerInvariant();
    }

    private static bool IsZeroStatus(string s)
    {
        if (string.IsNullOrEmpty(s)) return true;
        ulong u;
        if (ParseHex(s, out u)) return u == 0;
        return s.Trim() == "0";
    }

    private static string Truncate(string s, int max)
    {
        if (s == null) return "";
        s = s.Trim();
        if (s.Length <= max) return s;
        return s.Substring(0, max) + "...";
    }

    private static Agg GetAgg(Dictionary<string, Agg> aggs, int pid, string tree, string kind, string op)
    {
        string key = pid.ToString(CultureInfo.InvariantCulture) + "|" + tree + "|" + kind + "|" + op;
        Agg a;
        if (!aggs.TryGetValue(key, out a)) { a = new Agg(); aggs[key] = a; }
        return a;
    }
}
'@
        if (-not ('FufuForkTraceAggregator' -as [type])) {
            Add-Type -TypeDefinition $aggregatorSource -Language CSharp -ErrorAction Stop
        }
        $aggSw = [Diagnostics.Stopwatch]::StartNew()
        $summaryText = [FufuForkTraceAggregator]::Run($csvPath, $outFull, $refsRoot, $sourceRoot, $rootPid)
        $aggSw.Stop()
        $aggregated = $true
        $meta.aggregate = [ordered]@{
            elapsed_ms = [math]::Round($aggSw.Elapsed.TotalMilliseconds, 1)
            summary_txt = Join-Path $outFull 'summary.txt'
            summary_json = Join-Path $outFull 'summary.json'
            processes_csv = Join-Path $outFull 'processes.csv'
            fileio_ops_csv = Join-Path $outFull 'fileio-ops.csv'
            handles_csv = Join-Path $outFull 'handles.csv'
        }
        Write-Step ("聚合完成: {0} ms" -f $meta.aggregate.elapsed_ms)
        if ($DropDump) {
            Remove-Item -LiteralPath $csvPath -Force
            $meta.dump.csv_removed = $true
        }
    }

    # -----------------------------------------------------------------------------------------
    # 9. Store 分段表（可选，本地 python + summarize.py --diagnostics）
    # -----------------------------------------------------------------------------------------
    if ($Action -ne 'shell') {
        $pythonCmd = Get-Command python.exe -ErrorAction SilentlyContinue
        if (-not $pythonCmd) { $pythonCmd = Get-Command python -ErrorAction SilentlyContinue }
        $summarize = Join-Path $script:RepoRoot 'benchmarks\LayerPair\summarize.py'
        $receiptPath = Join-Path $outFull $stdoutName
        $receiptBytes = if (Test-Path -LiteralPath $receiptPath) { (Get-Item -LiteralPath $receiptPath).Length } else { 0 }
        if ($pythonCmd -and (Test-Path -LiteralPath $summarize -PathType Leaf) -and $receiptBytes -gt 0) {
            $reportDir = Join-Path $outFull 'store-report'
            $repSw = [Diagnostics.Stopwatch]::StartNew()
            $repOut = & $pythonCmd.Source -B $summarize --diagnostics $outFull $reportDir 2>&1 | Out-String
            $repExit = $LASTEXITCODE
            $repSw.Stop()
            $meta.store_report = [ordered]@{
                exit = $repExit; elapsed_ms = [math]::Round($repSw.Elapsed.TotalMilliseconds, 1)
                out_dir = $reportDir; output = $repOut.Trim()
            }
            if ($repExit -eq 0) { Write-Step "Store 分段表: $reportDir" }
            else { Write-Warning "summarize.py --diagnostics 失败（exit=$repExit）：$repOut" }
        } elseif ($receiptBytes -le 0) {
            $meta.store_report = [ordered]@{ skipped = "回执为空（$stdoutName），子进程可能失败或被超时终止；未运行 summarize.py" }
        } else {
            $meta.store_report = [ordered]@{ skipped = 'python 或 summarize.py 不存在' }
        }
    }

    if ($timedOut) { $failure = "子进程超时（$TimeoutSeconds 秒）已被终止（仅本次启动的进程树）。" }
    elseif ($childExit -ne 0) { $failure = "被测进程以退出码 $childExit 结束；保留诊断结果供检查。" }
}
catch {
    $failure = "$_"
    $meta.error = "$_"
    $meta.error_position = $_.ScriptStackTrace
    Write-Warning "诊断流程出错：$_"
}
finally {
    # 9a. 只停止本次 instance（若还在）：即使 wpr -start 后立即出错也检查，绝不触碰其他会话
    if ($script:WprStarted -or $script:WprStartAttempted) {
        try {
            $statusNow = (& $wprExe -status -instancename $instance 2>&1 | Out-String).Trim()
            if ($statusNow -match 'recording is in progress') {
                $cancelOut = & $wprExe -cancel -instancename $instance 2>&1 | Out-String
                $meta.wpr_cancel = [ordered]@{ exit = $LASTEXITCODE; output = $cancelOut.Trim(); status_before = $statusNow }
                Write-Step "已取消本次遗留 WPR 实例 $instance（只针对本次实例名）。"
            }
        } catch {
            Write-Warning "清理本次 WPR 实例 $instance 时出错（未触碰其他会话，请手动检查 wpr -status -instancename $instance 与 logman query -ets）：$_"
        }
    }
    # 9b. 恢复环境变量
    if ($null -eq $oldPairCases) { Remove-Item Env:PAIR_CASES -ErrorAction SilentlyContinue } else { $env:PAIR_CASES = $oldPairCases }
    if ($null -eq $oldPairTimings) { Remove-Item Env:PAIR_TIMINGS -ErrorAction SilentlyContinue } else { $env:PAIR_TIMINGS = $oldPairTimings }
    # 9c. 清理仅由本次创建的 ReFS 目录
    $meta.cleanup = [ordered]@{ kept = [bool]$KeepRefsTemp; removed = @(); failed = @() }
    if (-not $KeepRefsTemp) {
        $toRemove = @($script:OwnedDirs | Sort-Object { $_.Length } -Descending)
        foreach ($dir in $toRemove) {
            try {
                if (Test-Path -LiteralPath $dir) {
                    Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction Stop
                }
                $meta.cleanup.removed += $dir
            } catch {
                $meta.cleanup.failed += "$dir : $_"
                Write-Warning "清理临时目录失败：$dir : $_"
            }
        }
    } else {
        $meta.cleanup.kept_dirs = @($script:OwnedDirs)
    }
    if (Test-Path -LiteralPath $tempFolder) {
        try { if (@(Get-ChildItem -LiteralPath $tempFolder -Force | Select-Object -First 1).Count -eq 0) { Remove-Item -LiteralPath $tempFolder -Force } } catch { }
    }
    # 9d. 写明 README 与最终元数据
    $readme = @(
        'FuFuReFS trace-fork 短窗口诊断输出',
        '',
        '文件：',
        '  fufu-fork.etl          WPR 单一实例录制的 ETL（含本机路径/用户名，只留本机 artifacts/）',
        '  events.csv             xperf -a dumper 导出（可能很大；-DropDump 可删；-Profile wpa 会含 Stack 行）',
        '  summary.txt/.json      聚合摘要（traced = root + 子进程，other = 其他进程；含 notes）',
        '  processes.csv          进程表（pid, parent, scope, 起止时间戳, cpu_samples, 命令行）',
        '  cpu-samples.csv        SampledProfile 按 PID 的采样计数（-Profile cpu/wpa 时非空）',
        '  fileio-ops.csv         逐 PID × 树 × kind(op|completion|disk) × 操作：次数、字节、等待、错误',
        '  handles.csv            逐 PID × 树：FileObject 句柄关联（creates/closes/distinct_handles/每句柄操作数）',
        '  fufu.jsonl|ff-*.json   被测进程的标准输出回执（PAIR_TIMINGS=1 时含 Store 分段）',
        '  stderr.log             被测进程的标准错误',
        '  store-report/          summarize.py --diagnostics 输出（commits.csv / phases.csv）',
        '  fufu-fork.wprp         本次使用的自定义 WPR 配置（Profile: fileio/cpu/wpa）',
        '  metadata.json          运行环境、工具版本、会话前后快照、时间与清理记录',
        '',
        '本机已验证的边界（重要）：',
        '  * WPR 的 FileIo/DiskIO 事件在本机只覆盖 NTFS（C:/D:）。R:（ReFS）上 100 文件写入/读取测试产出 0 条',
        '    FileIo/DiskIO 事件（自定义配置与 WPR 内置 FileIO.light 都一样；Microsoft-Windows-ReFS 清单只有卷级事件）。',
        '    所以 source/target/db 树（都在 ReFS）的每文件 Create/Query/Set/Read/Write/Close 次数不会出现在 fileio-ops.csv。',
        '    要拿 ReFS 每文件计数：用 Store 分段（PAIR_TIMINGS=1 的 store-report/phases.csv、commits.csv）',
        '    或手工用 Procmon 只抽 100–1,000 个文件（Procmon 需内核驱动与 EULA，本脚本不自动启动）。',
        '  * WPR 仍能给出：按进程 CPU 采样（-Profile cpu/wpa 的 cpu-samples.csv / processes.csv cpu_samples）、',
        '    采样调用栈（-Profile wpa，用 WPA 的 CPU Usage (Sampled) 看火焰图）、进程树（P-Start/P-End）、',
        '    以及 NTFS 路径上的 FileIo 次数/等待与 C:/D: 的 DiskIO。',
        '',
        '读法：',
        '  1) 先看 summary.txt：traced 进程表（含 cpu_samples）、cpu 采样分布、NTFS 树的 FileIo/Create/Query/Set/Read/Write/Close 与等待。',
        '  2) 等待（elapsed_ms_sum/max）来自 FileIoOpEnd 与 DiskRead/DiskWrite；并发操作会重叠，不能相加当墙钟。',
        '  3) store-report/phases.csv 给出 Store 内部 Scan/Save/Apply/LoadIndex/PublishManifest/ValidateReadIndex/BindFork 的',
        '     calls、wall_ms、parallel_worker_ms、hash_ms、copy_ms、hashed_bytes、cloned_bytes、copied_bytes、fallback 原因。',
        '  4) WPA 打开 fufu-fork.etl：CPU Usage (Sampled) 按进程/栈看（需 -Profile wpa 才有栈）；File I/O 视图按 PID 过滤',
        '     （PID 见 processes.csv；仅覆盖 C:/D: 等 NTFS 路径）。',
        '  5) 句柄关联：handles.csv 的 distinct_handles、distinct_create_paths、extra_creates（重复打开）。',
        '',
        '边界：',
        '  * 本脚本只启动/停止自己的唯一 WPR 实例，不接管、不停止其他 ETW 会话；不更改防护、卷日志、缓存或刷盘。',
        '  * 诊断与正式计时分开：诊断期间不要同时跑正式组，测正式组前关闭本工具。',
        '  * ETL/CSV 含本机用户名、命令与路径，不要提交进仓库或外传。'
    ) -join "`r`n"
    try { Set-Content -LiteralPath (Join-Path $outFull 'README.txt') -Value $readme -Encoding utf8 } catch { }
    $meta.finished_utc = (Get-Date).ToUniversalTime().ToString('o')
    $meta.ok = ($null -eq $failure)
    if ($failure) { $meta.failure = $failure }
    $meta.aggregated = $aggregated
    try {
        $files = [System.Collections.Generic.List[object]]::new()
        $sumBytes = [long]0
        foreach ($f in @(Get-ChildItem -LiteralPath $outFull -File -Recurse -ErrorAction SilentlyContinue | Sort-Object FullName)) {
            $files.Add([ordered]@{ path = $f.FullName.Substring($outFull.Length).TrimStart('\'); bytes = $f.Length })
            $sumBytes += $f.Length
        }
        $meta.outputs = $files.ToArray()
        $meta.out_dir_bytes = $sumBytes
    } catch { }
    try {
        $meta | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $outFull 'metadata.json') -Encoding utf8
    } catch {
        Write-Warning "写 metadata.json 失败：$_"
    }
}

if ($summaryText) { Write-Host ''; Write-Host $summaryText }
Write-Host ''
Write-Host ("[trace-fork] 输出目录: {0}" -f $outFull)
if (Test-Path -LiteralPath (Join-Path $outFull 'fufu-fork.etl')) {
    Write-Host ("[trace-fork] ETL: {0} ({1:N1} MB)" -f (Join-Path $outFull 'fufu-fork.etl'), ((Get-Item -LiteralPath (Join-Path $outFull 'fufu-fork.etl')).Length / 1MB))
}
if ($failure) {
    Write-Warning $failure
    if ($KeepRefsTemp -eq $false -and $script:OwnedRefsRoot -and -not (Test-Path -LiteralPath $script:OwnedRefsRoot)) {
        Write-Host '[trace-fork] 临时 ReFS 目录已按默认清理；若要保留现场请加 -KeepRefsTemp 重跑。'
    }
    exit 1
}
Write-Host '[trace-fork] 完成。'
exit 0
