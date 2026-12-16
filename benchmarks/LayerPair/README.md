# 对照 LayerFS 的原生导入与工作区基准

历史基线　[27 个用例](results/2026-12-14/paired.csv) · [导入](results/2026-12-14/init.csv) · [W2 逐周期](results/2026-12-14/cycles.csv) · [校验](results/2026-12-14/checks.csv) · [被测代码摘要](results/2026-12-14/sources.csv)

[冷分叉和大文件回读](results/2026-12-15-next/README.md) · [轮换、并行校验和新一轮对照](results/2026-12-15-parity/README.md)

## 2026-12-16 Windows 重测

[完整结果及局限](results/2026-12-16-import/README.md) · [复用相同对端的逐项变化](results/2026-12-16-import/parity.csv) · [首次导入对照](results/2026-12-16-import/init-control.csv)

沿用第八轮 LayerFS 数据，重新测量 Windows 全部项目。8/27 较快，完整工作区比 1.461；导入 2/3 较快，比值 0.933。交错组中千文件结果波动明显，万文件导入改善但仍落后。该组不能代替双端同时期采样。

## 2026-12-15 第八轮

[默认结果与失败项](results/2026-12-15-parity08/README.md) · [逐项变化](results/2026-12-15-parity08/parity.csv) · [同一驱动交错](results/2026-12-15-parity08/control.csv) · [显式预读](results/2026-12-15-parity08/read-ahead.csv)

默认组 10/27 较快，完整工作区几何平均比 1.303，去掉执行为 1.021，三组导入均较慢。相同旧驱动只换库的 15 行交错组，整轮 B/A 为 1.021，不能据跨平台成绩断言库普遍加速。用下方 `parity.py` 复算时将输入目录依次改为 `2026-12-15-parity` 和 `2026-12-15-parity08`。

## 2026-12-15 逐项对照

[默认结果](results/2026-12-15-parity/paired.csv) · [前后两轮](results/2026-12-15-parity/parity.csv) · [分阶段](results/2026-12-15-parity/parity-phases.csv) · [W2](results/2026-12-15-parity/parity-w2.csv) · [未完成的首轮](results/2026-12-15-parity/first-attempt.csv)

26 个完整工作区的 FuFuReFS / LayerFS 耗时比几何平均为 **1.412**，去掉命令执行为 **1.064**，3 组独立导入为 **1.187**。含免挂载直读在内，27 项中 FuFuReFS 有 8 项耗时更短。Windows 首轮 E3 命令超时，另从头重跑全部工作区，不从首轮抽取成绩。实测条件、固定驱动交错样本、两项自身退步及未追平项见[本轮报告](results/2026-12-15-parity/README.md)。

复算两轮差距只用 Python 3.10+ 标准库。按顺序传入上轮、本轮和没有这些报表的输出目录：

```powershell
$results = 'benchmarks/LayerPair/results'
python -B benchmarks/LayerPair/parity.py "$results/2026-12-15-next/delivery" "$results/2026-12-15-parity" "artifacts/parity-$([guid]::NewGuid())"
```

脚本按用例名和大小连接两轮的 `paired.csv`、`checks.csv`、`cycles.csv`、`init.csv`，要求同一输入、结果摘要和完整计时。它核对已有表的自洽性，不取代从原始回执运行 `summarize.py`。`gap_ms` 是本轮 FuFuReFS 减 LayerFS；`fufu_delta_ms` 是本轮 FuFuReFS 减上轮 FuFuReFS。`behind`、`behind_both`、`regressed` 分别指本轮较慢、两轮都较慢、本轮比自身上轮慢。即使四舍五入后比值为 1，也按原始时间判断；标记不表示统计显著。

## 2026-12-15 第二轮

[完整结果](results/2026-12-15/paired.csv) · [汇总](results/2026-12-15/summary.csv) · [导入](results/2026-12-15/init.csv) · [校验](results/2026-12-15/checks.csv) · [逐次提交](results/2026-12-15/commits.csv) · [构建及回执摘要](results/2026-12-15/fingerprints.csv)

单轮、默认完整分叉和同步关闭，不开预热池或 Store 分段诊断。FuFuReFS 在 27 行中有 8 行耗时更短，其中 T5 千文件差距小于 1%。26 个完整工作区的耗时比几何平均为 1.829，三组导入为 1.939。W2 的第 2–20 次提交中位数为 21.46 对 20.17 ms。T5 万文件整轮为 4,770 对 8,096 ms，其中执行命令分别占 2,808 和 6,239 ms。跨系统耗时包含进程与文件系统差异。

两端使用相同固定计划。LayerFS 先在 WSL 完成全部工作区用例。Windows 工作区进程首次启动遇到空的 `PAIR_BASH`，在计时前退出，未产生任何数据。修正空值回退后完整运行 27 项，沿用已校验的独立导入回执。两次 Release 构建分别记录指纹。工作区中的 45 次检查点全部命中增量。额外的[租用与回收专项](../WorkspaceReuse/README.md)独立报告。

## 口径

本机运行使用 `layerfs` 主仓 `e581188f7756ead42b17369b010eaa0e7478a91a` 的 `layerfs-project` Rust 例程 `benchmark_init`。三个输入分别使用全新数据库。FuFuReFS 对每组启动一个新的 .NET 进程，`Open` 和 `Initialize` 分段计时。归档数据使用 .NET 8，当前项目以 .NET 11 为目标。`native.py` 为本轮生成与验证步骤的便携复现入口。它用 `quick_check` 检查密封库，再在独立副本上运行主仓的 `verify_namespace`。该工具检查全部路径和历史根，按 `stride64-size-log2-endpoints-v1` 抽样校验文件长度、内容和元数据。`init.csv` 中的 `layer_sampled_files` 是实际抽样文件数。树内每个文件的内容为 `SHAKE256(ASCII("fufu-layer-pair-v1:" + i))` 的前 1,024 或 8,192 字节。路径为 `tree/d{目录序号:04d}/f{文件序号:06d}.dat`，每目录 100 个，mtime 固定到 Unix 时间 1700000000。摘要按相对路径顺序，逐文件累加路径 UTF-8、换行和内容 SHA-256 的 32 字节，再取 SHA-256。

工作区用例来自 `Ephemeral-AI-Lab/layerfs-benchmark` 的 `adfa4f4027644c7d336fa33dd5e5486ccd0560dd`。`fixtures.py` 引用其 `shared/src/generators.py` 和 6 个 `cases.py`。生成 8 棵树，共 41,005 个文件、387,233,753 字节。两端使用相同输入内容和相对路径。传输归档统一 mtime 为 0，Linux 端使用生成时的时间。校验包括每条相对路径、目录类型与文件全部字节，不比较平台元数据。用例树的 SHA-256 输入按相对路径字典序组成，目录为 `D 路径\n`，文件为 `F 路径\n` 紧跟原始 32 字节内容摘要。所有相对路径统一 `/` 分隔。工作区两端都验证主分支指针，另将修改分支的内容与独立预期摘要核对。FR1 使用相同文件的逐字节校验。

`layer_host.py` 校验上游 runner 摘要，在专属临时目录的副本里调整 `run_workspace_one_shot` 和 `run_repeat_cycles`。它省去沙箱建立和机器迁移，改用 `workspace mount --host`，调用者为 `bench`，加 `--json` 适配本机版本。保留原四阶段计时，`run_store_call` 保持原样。导出验证和等待主机 daemon 空闲都在计时外。每项独占新建的 Store。上游默认使用 Docker，本地变体只适用于宿主对照。

`Program.cs` 直接调用当前工作树的 `FuFuReFS.Store`。双方用相同 Bash 指令，Windows 用 Git Bash，并将 `python3` 映射到本机 `python.exe`。工作区采用完整 `Fork`，提交包括 `Checkpoint`、`Publish`，关闭包括删除物化目录。W2 的 20 次更新保持工作区打开。CSV 中的 `*_total_ms` 是同一行打开、执行、提交、关闭四项之和，FR1 仅计读取。建库和分支初始化列在 `*_prep_ms`。`fufu_over_layer` 为两者总耗时相除。`fufu_hashed` 是扫描时哈希的文件数，不含暂存再校验。`fufu_incremental` 统计增量检查点次数。

第八轮驱动在 Windows 已有控制台时复用控制台，否则仍以无窗口方式运行。每次命令保留独立进程、Job、stdout/stderr 管道与超时清理。T1–T3 不接受非空错误输出，T3 还要求最后的 `find | wc` 条目数为 1,011 或 10,101。W2 在打开工作区后开始 15 秒共享周期预算，每次启动只给剩余时间，提交后再检查截止时间；这不是对同步存储 API 的强制中断，也不同于上游从挂载前开始的截止时间。打开和销毁均仍计入整组结果。

## 仅复算已有数据

只需 Python 3.10+ 标准库，无需重建输入或启动 LayerFS。在仓库根运行以下命令。

```powershell
python -B benchmarks/LayerPair/summarize.py --from-csv benchmarks/LayerPair/results/2026-12-14 artifacts/layerpair-recalc
```

脚本从 `paired.csv`、`cycles.csv`、`init.csv` 复算，核对 27 行、W2 的 20 轮及三个导入组，拒绝拆分缺失、时长不符和非有限值。此模式只核对已有数字。验证原始调用和树摘要仍需下文的完整回执模式。

| 生成文件 | 内容 |
|---|---|
| [lifecycle.csv](results/2026-12-14/derived/lifecycle.csv) | 逐行给出双方 `open + commit + close`、`prep + total` 和各自耗时比。FR1 的四阶段及生命周期留空，保留读取和准备成本 |
| [summary.csv](results/2026-12-14/derived/summary.csv) | 26 个完整工作区的总耗时比、生命周期耗时比各取等权几何平均，导入三组另算。单列 FR1、W2 首提交和后 19 次中位数 |

比值用原始毫秒值计算，分子均为 FuFuReFS，分母均为 LayerFS。W2 只打开和关闭一次。执行加提交的中位数先在每轮内求和。历史单轮 `lifecycle` 为 6,374.74 / 440.669464 ms，跨系统结果包含平台差异。

## 采集 FuFuReFS 分段数据

每次 `workspace` 调用都保留原 `commit_ms`，在 `Checkpoint` 返回时取一次时间戳，分别计算 `checkpoint_ms` 和 `publish_ms`。首提交与后续提交分开标记。要进一步采集 Store 内部数据，在需要诊断的 `init` 或 `workspace` 进程中设置 `PAIR_TIMINGS=1`。默认关闭，采集本身有开销。

以下示例使用已构建的 `$dll`、ReFS 上的专属目录 `$r`、已准备的 `$r/fixtures` 及原始 `$raw/exchange/plan.json`。按用例名筛选仍验证整份计划的 SHA-256。筛选不与 `PAIR_COMPLETED` 同用。每次诊断使用独立输出目录。

```powershell
$diag = (New-Item -ItemType Directory -Path "artifacts/layerpair-diag-$([guid]::NewGuid())").FullName
$oldCases, $oldTimings = $env:PAIR_CASES, $env:PAIR_TIMINGS
try {
    $env:PAIR_CASES = 'W2,FR1'
    $env:PAIR_TIMINGS = '1'
    dotnet $dll workspace $r "$r/fixtures" "$raw/exchange/plan.json" > "$diag/fufu.jsonl"
    if ($LASTEXITCODE) { throw 'Workspace verification failed' }
    dotnet $dll shell $r > "$diag/shell.json"
    if ($LASTEXITCODE) { throw 'Shell control failed' }
    python -B benchmarks/LayerPair/summarize.py --diagnostics $diag "$diag/results"
} finally {
    $env:PAIR_CASES, $env:PAIR_TIMINGS = $oldCases, $oldTimings
}
```

`--diagnostics` 读取目录中的 `fufu.jsonl` 和 `ff-*.json` 导入回执，可单独提供任一种。它输出单侧明细，不计算双端排名。`shell` 使用同一个 Git Bash 启动函数执行空操作 `:`，结果独立保存，不从 `exec` 中扣除。

| 明细 | 含义 |
|---|---|
| `commits.csv` | 每次提交一行。`stage` 为 `first` 或 `subsequent`，同时记录增量状态、USN 记录数和回退原因。旧回执缺失的拆分值留空 |
| `phases.csv` | 按用例、操作和轮次列出 `Scan`、`Save`、`Apply`、`LoadIndex`、`PublishManifest`、`ValidateReadIndex`、`BindFork`。无内部采集时仅含表头 |
| `fr1.csv` | 仅启用 FR1 专项诊断时生成。逐次列出进程、调用序号、耗时、完整加载和缓存验证次数、文件 SHA-256 |

`Scan.hashed_bytes` 是扫描时实际哈希的文件内容。`Save.hashed_bytes` 是新写入暂存文件的复核量。`Apply` 单列替换前验证。`cloned_bytes`、`copied_bytes` 取自每次成功复制的回执，`reference_limit_fallbacks` 记录引用上限回退。`journal_records` 来自卷日志，包含工作区外记录。初次建库或目标身份不匹配导致的全扫也有原因记录。

`PAIR_WORKERS` 留空沿用库默认值。设为正整数可指定每次复制的并行上限，同时提高线程池最小工作线程数，开启 USN 路径名，并将索引和日志扫描上限调至 `int.MaxValue`。`max` 专供本套受控输入，将复制上限设为 `int.MaxValue`、线程池下限提高至 256（受运行时上限约束），还开启整文件去重，将复制缓冲上限设为 `Array.MaxLength`、所有者条数设为 `int.MaxValue`、共享读取和预读预算设为 `long.MaxValue`。这些预算按需求使用。回执的 `pool_threads` 是采样时整个线程池的线程数，实际同一时刻执行复制的数量可能更少。比较 `max` 与数字档时应同时考虑去重和导入流水线的区别。

设置 `PAIR_WORKERS` 后可指定 `PAIR_WARM=1`，每个完整工作区预先构建一个实体目录。`prime_ms` 已计入 `prep_ms`，`adopted` 记录是否命中，`release_ms` 计前台归还，`unmount_ms` 同时含回收池销毁。FR1 始终直接读取。报表 `profiles.csv` 单列这些值，汇总时同时看原整轮和加上准备的耗时。每个配置使用独立输出目录，恢复时沿用同一参数。单独复制驱动时还需复制 `benchmarks/StoreStress.cs`。

`PAIR_READ_AHEAD_BYTES` 是单次直接 `Fork` 共享的同步预读字节上限，非负十进制整数，未设置或 `0` 表示关闭。只对已克隆至少 8 MiB 且整个文件能放入剩余预算的目标生效。文件间的选择顺序未指定。费用包含在打开中；配合 `PAIR_TIMINGS=1` 查看 `Apply.read_ahead_bytes`，该数不计入哈希或复制。续跑要求 `read_ahead_budget` 一致，历史缺失值按 0 处理。对照默认配置前清除该变量。

`wall_ms` 是阶段调用的墙钟时间之和。`ReserveCopies`、`Preflight`、`CopyFiles` 嵌套在 `Apply` 内；单个大文件增量提交、带日志的首次批量导入时 `Save` 可能与 `Scan` 重叠（导入中的各批次和发布前日志复核分别计为 `Save` 调用），批量复制时 `Save` 也可能与 `PublishManifest` 的清单编码和刷盘重叠。不得把这些阶段直接加总。`parallel_worker_ms` 累加并行工作线程经过的时间，包含 I/O 等待，可能高于墙钟。`hash_ms` 与 `copy_ms` 已经包含在对应工作中，不重复相加。`PublishManifest` 计新一代清单写入与目录改名，分支头切换计在 `publish_ms`。重开验证和报表序列化均在外层计时结束后执行。

### 测量分叉与首次提交

在上例中设置 `$env:PAIR_CASES = 'T4,N1,W2'` 和 `$env:PAIR_TIMINGS = '1'`。用相同输入分别运行两个构建，每个构建保留独立的 `fufu.jsonl`。T4 有千文件和万文件两行，N1 改名整个目录，W2 在同一工作区连续提交 20 次。分别比较 `mount_ms`、`mount_ms + cycles[0].commit_ms`、四阶段总和以及加上 `prep_ms` 的总和。W2 另算后 19 轮提交的中位数。

`BindFork` 统计创建日志核对、目标树枚举和绑定内容编码。`Apply` 包含取得目标文件 ID 的时间，绑定刷盘和工作区构造计入 `mount_ms`。从 `commits.csv` 检查首次扫描与哈希复用数，从 `phases.csv` 分别看 `Scan`、`Save` 的哈希字节。回执里的 `binding_bytes` 和 `first_manifest_bytes` 是分叉后工作区绑定与首次提交后压缩清单的文件长度，在对应计时区间结束后采集。两项都只用于启用统计的工作区行。

### 只测 FR1 的索引复用

在上例的 `try` 中把 `PAIR_CASES` 设为 `FR1`，设置 `$env:PAIR_FR1_PROBE = '1'`。另设 `$env:PAIR_READ_CACHE = '0'` 或 `'1'` 做关闭与默认上限的对照。每轮使用全新进程和输出目录，测试结束还原这两个环境变量。专项诊断自动开启内部统计。建议交换两组运行顺序，分别看 `prep_ms`、`call_ms` 和两者之和。

- `original` 第 1 次为原用例。在同一实例上建库并创建 `lane` 后，计时覆盖 `Head`、`OpenRead`、读完 `d000/f001.py` 和关闭流。`CreateBranch` 的索引准备计入 `prep_ms`。
- `original` 第 2–6 次复用该实例。`reopened` 由子进程打开同一个库，分别测量新进程首读和第 2 次读。每次读取都核实文件摘要。子进程启动和 `SnapshotStore.Open` 在新进程首读计时外，系统文件缓存未清空。
- `LoadIndex` 统计完整构建，`ValidateReadIndex` 统计候选路径表的清单链复核。若清单合法变更，可能先复核再重建。专项诊断中库一直静止。配对汇总只取原用例，额外七次调用只用于诊断。

## 在相同检出上复现一轮

使用具备 WSL2、可用的主机 FUSE 和已有 ReFS 数据卷的 Windows 主机。仅在独立目录运行。先准备匹配版本的可信源码、Rust 离线依赖、Python 3.10 或以上版本、OpenSSL、Git Bash 和 .NET 11 SDK。命令在 FuFuReFS 仓库根的 PowerShell 7 中执行。以下示例在缺少本地副本时下载 `Ephemeral-AI-Lab/layerfs-benchmark` 的 `adfa4f402` 源码归档。也可将 `$archive` 指向事先下载的同一份压缩包。代码会执行所选套件提供的命令，输入计划摘要在两个客户端中均有校验。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$dist = 'Ubuntu-26.04'
$archive = Join-Path (Get-Location).Path 'artifacts/layer-pair-0f4a2a5384/upstream.tar.gz'
if (!(Test-Path -LiteralPath $archive)) {
    New-Item -ItemType Directory -Force (Split-Path -Parent $archive) | Out-Null
    curl.exe --fail --location --output $archive 'https://codeload.github.com/Ephemeral-AI-Lab/layerfs-benchmark/tar.gz/adfa4f402'
}
if ((Get-FileHash $archive).Hash -ne '9498D9D9504D5CAB34E48523DAC56FA95AA19138BD0049C16CC736849764729E') { throw 'Check benchmark source archive' }
$src = (wsl.exe -d $dist -- bash -lc 'realpath ~/layerfs').Trim()
$linux = (wsl.exe -d $dist -- bash -lc 'mktemp -d ~/ff-pair-XXXXXXXX').Trim()
$suite = "$linux/layerfs-benchmark-adfa4f402"
wsl.exe -d $dist --cd (Split-Path -Parent $archive) -- tar -xzf (Split-Path -Leaf $archive) -C $linux
$id = [guid]::NewGuid().ToString('N')
$raw = (New-Item -ItemType Directory "artifacts/layer-pair-$id").FullName
$r = (New-Item -ItemType Directory "R:\ff-layer-pair-$id").FullName
$share = (wsl.exe -d $dist --cd $raw -- pwd).Trim()
$code = (wsl.exe -d $dist --cd (Resolve-Path benchmarks/LayerPair).Path -- pwd).Trim()
if ((wsl.exe -d $dist -- git -C $src rev-parse HEAD) -ne 'e581188f7756ead42b17369b010eaa0e7478a91a') { throw 'Check the LayerFS checkout' }
wsl.exe -d $dist --cd $src -- bash -lc "cargo build --locked --offline --release -j 10 --target-dir '$linux/build' -p layerfs-project --example benchmark_init --example verify_namespace"
wsl.exe -d $dist --cd $src -- bash -lc "cargo build --locked --offline --release -j 10 --target-dir '$linux/build' --bin layerfs --bin layerfs-daemon"
wsl.exe -d $dist -- install -D -m 755 "$linux/build/release/layerfs-daemon" "$linux/build/bundle/linux-x86_64/layerfs-daemon"
dotnet build benchmarks/LayerPair -c Release -warnaserror -p:NuGetAudit=false --artifacts-path "$raw/dotnet"
$dll = "$raw/dotnet/bin/LayerPair/release/LayerPair.dll"
wsl.exe -d $dist -- python3 -B "$code/native.py" "$linux/build/release/examples/benchmark_init" "$linux/native" "$share/native"
New-Item -ItemType Directory "$r/input" | Out-Null
tar.exe -xf "$raw/native/inputs.tar" -C "$r/input"
foreach ($g in 'tiny1k','block1k','tiny10k') { dotnet $dll init $r "$r/input" $g > "$raw/ff-$g.json" }
wsl.exe -d $dist -- python3 -B "$code/fixtures.py" $suite "$linux/fixtures" "$share/exchange"
New-Item -ItemType Directory "$r/fixtures" | Out-Null
tar.exe -xf "$raw/exchange/fixtures.tar" -C "$r/fixtures"
wsl.exe -d $dist -- python3 -B "$code/layer_host.py" --suite $suite --cli "$linux/build/release/layerfs" --fixtures "$linux/fixtures" --plan "$share/exchange/plan.json" --out "$linux/hostrun"
foreach ($f in 'layer.jsonl','calls.jsonl','cleanup.txt') { wsl.exe -d $dist -- cp "$linux/hostrun/$f" "$share/$f" }
dotnet $dll workspace $r "$r/fixtures" "$raw/exchange/plan.json" > "$raw/fufu.jsonl"
python.exe -B benchmarks/LayerPair/summarize.py $raw "$raw/results"
```

持有原始回执时，运行 `python.exe -B benchmarks/LayerPair/summarize.py $raw "$raw/recheck"` 即可复算。该命令只读取计时和校验记录，无需挂载或重建输入。仓库中的 CSV 可直接查阅，原始回执仅保存在采样机器上。完整回执模式保留 `init.csv`、`paired.csv`、`cycles.csv`、`checks.csv`，并在同一输出目录另写派生和诊断表。`sources.csv` 是本轮另行记录的工作树指纹。

新运行的 `$raw` 包含原始回执和输入包。本机这轮已保留原始 JSON、日志、上游源码压缩包与输入摘要，清除了可由脚本重建的两个大输入包。`$r`、`$linux` 是本轮专属临时目录。仅在客户端已退出、`cleanup.txt` 为 `COMPLETE`、`findmnt` 确认没有子挂载、结果保存后清除这两个专属目录。失败时先核对该轮私有 `LAYERFS_ROOT` 和 `calls.jsonl` 中的具体资源，保留失败行。`PAIR_COMPLETED` 只在意外中断后用于指定已验证且顺序一致的完整 JSONL 前缀，正常运行时保持未设置。

## 本轮指纹和验证

| 文件 | SHA-256 |
|---|---|
| `benchmark_init` | `a55a5e93adefceb9dec355fb1386d3f5612e22b4f41a9ee77c111ed3fb79b8d8` |
| `verify_namespace` | `ac660a34c229e7c04bc716e66cd525c502881edb7ba57449fee1f32fda3424e8` |
| `layerfs` | `f9c5f2ee1845b065466275851437835634d2b88850c1c5a4945b3e57937dc4f7` |
| `layerfs-daemon` | `0882cc6b5c6eb60b823b2b97b788d776172e25ba41d7214ed6ae5d7ff43ace6b` |
| 上游 `shared/src/runner.py` | `f432d897f0764260a70b639745c1e0ac3e8c8c6878a0fcae76500fed0fcc4c1c` |
| 工作区 `plan.json` | `78993b6fbd60b3d7e81a2f9e0767edfdbda573c4498335cf80acee34067e2f69` |
| `fixtures.tar` | `032dfe01065bd00447cd1d0acc2885c7b7d91c6e75fa7790f5b44cf6364ff2d9` |

上游有效回执包含 27 次独立建库，26 次挂载及卸载，45 次命令与提交，26 次导出，以及 1 次免挂载读取。回收阶段有 16 次 `InUse`，上游清理函数等主机 daemon 退出后，全部 27 个库成功移除。计时阶段未重试。Windows 第一个用例结束后，第二个用例的准备被宿主中断，保留第一份已验证结果，以新进程从未测行继续。`summarize.py` 同时支持 `fufu.jsonl` 和本次的 `first.jsonl` 加 `next.jsonl`。

## 附加实验（不改变原始 27 项）

沿用上面的固定版本、临时目录、导入和工作区初始化步骤。以下示例在清理之前执行，`$raw` 是当前轮次目录，`$base` 为它的父目录。确保 `PAIR_CASES`、`PAIR_COMPLETED`、`PAIR_TIMINGS`、`PAIR_FR1_PROBE`、`PAIR_READ_AHEAD_BYTES`、`PAIR_READ_CACHE` 均未设置。每组另用全新输出位置，正式测量不要并行运行。

```powershell
$base = Split-Path -Parent $raw
$env:PAIR_BASH = 'C:\Program Files\Git\bin\bash.exe'
$env:PAIR_PWSH = (Get-Command pwsh.exe).Source
dotnet $dll shell-cost $r 24 > "$base/startups-final.jsonl"
dotnet $dll workspace-pwsh $r "$r/fixtures" "$raw/exchange/plan.json" > "$base/pwsh.jsonl"
foreach ($i in 2..5) {
    $order = if ($i % 2) { 'pwsh','bash' } else { 'bash','pwsh' }
    foreach ($shell in $order) { dotnet $dll "loop-$shell" $r "$r/fixtures" "$raw/exchange/plan.json" > "$base/loop-$shell-$i.jsonl" }
}
wsl.exe -d $dist -- python3 -B "$code/native.py" "$linux/build/release/examples/benchmark_init" "$linux/extra" "$share/extra" --extended
New-Item -ItemType Directory "$r/extra" | Out-Null
tar.exe -xf "$raw/extra/inputs.tar" -C "$r/extra"
foreach ($g in 'empty-files','bytes64','tail4095','block4096','tail4097','block64k','mib1','mib32','mib100','flat','deep','duplicate1','duplicate1000','wide50k') {
    $env:PAIR_INPUT_SHA256 = (Get-Content "$raw/extra/verify_$g.json" -Raw | ConvertFrom-Json).input_sha256
    dotnet $dll init-extra $r "$r/extra" $g > "$raw/extra/ff-$g.json"
}
Remove-Item Env:PAIR_INPUT_SHA256
$extra = (New-Item -ItemType Directory "$base/extended").FullName
$exchange = (wsl.exe -d $dist --cd $extra -- pwd).Trim()
wsl.exe -d $dist -- python3 -B "$code/extended.py" create "$linux/fixtures" "$exchange/plan.json"
dotnet $dll workspace-extra $r "$r/fixtures" "$extra/plan.json" > "$extra/fufu.jsonl"
wsl.exe -d $dist -- python3 -B "$code/layer_host.py" --extended --suite $suite --cli "$linux/build/release/layerfs" --fixtures "$linux/fixtures" --plan "$exchange/plan.json" --out "$linux/extrahost"
wsl.exe -d $dist --cd "$linux/extrahost" -- cp calls.jsonl layer.jsonl cleanup.txt $exchange
python.exe -B benchmarks/LayerPair/extended.py compare $extra "$base/extended.csv"
# compare.py expects the first ordinary paired run under $base/pair
python.exe -B benchmarks/PerformanceMatrix/compare.py $base "$base/diagnostics"
```

`workspace-pwsh` 只转换 20 项有可核验写入结果的用例，使用 `pwsh.exe -NoLogo -NoProfile -NonInteractive`。保留每条命令独立进程、工作区、逐轮检查点与发布，验收同一内容摘要。PowerShell 的 .NET 文件操作和 Git Bash 的 Unix 工具并非同一实现，不能把差额一概归因于 shell 启动。`loop-*` 仅用于固定 W2，第一次计入启动、最后一次计入退出，中间必须收到写入完成确认才做检查点。不会跨工作区维持进程。`shell-cost` 每轮轮换两者，测空命令和相同 `python.exe -I -S -c 'print(7301)'`，不从正式工作量扣除。

`extended.py` 以独立普通目录生成预期结果，两个驱动另行固定命令计划 SHA-256。新增 26 项统一使用 `python3 -I -S`，文件读取类命令写出结果摘要或统计量，计入提交。上游命名、宿主挂载、准备、导出与清理口径沿用原驱动。`native.py --extended` 的 14 组导入不混入原三组，Linux 校验器核对命名空间并抽样内容，Windows 重开后读取全部内容。详见[实测与重放说明](../PerformanceMatrix/README.md)。
