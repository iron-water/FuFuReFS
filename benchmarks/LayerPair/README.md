# 对照 LayerFS 的原生导入与工作区基准

[本机结论与限制](../../docs/FuFuReFS-LayerFS-上游基准对照.md) · [27 个用例](results/2026-12-14/paired.csv) · [导入](results/2026-12-14/init.csv) · [W2 逐周期](results/2026-12-14/cycles.csv) · [校验](results/2026-12-14/checks.csv) · [被测代码摘要](results/2026-12-14/sources.csv)

## 口径

本机运行使用 `layerfs` 主仓 `e581188f7756ead42b17369b010eaa0e7478a91a` 的 `layerfs-project` Rust 例程 `benchmark_init`。三个输入分别使用全新数据库。FuFuReFS 对每组启动一个新的 .NET 8 进程，`Open` 和 `Initialize` 分段计时。`native.py` 为本轮生成与验证步骤的便携复现入口。它用 `quick_check` 检查密封库，再在独立副本上运行主仓的 `verify_namespace`。该工具检查全部路径和历史根，按 `stride64-size-log2-endpoints-v1` 抽样校验文件长度、内容和元数据。`init.csv` 中的 `layer_sampled_files` 是实际抽样文件数。树内每个文件的内容为 `SHAKE256(ASCII("fufu-layer-pair-v1:" + i))` 的前 1,024 或 8,192 字节。路径为 `tree/d{目录序号:04d}/f{文件序号:06d}.dat`，每目录 100 个，mtime 固定到 Unix 时间 1700000000。摘要按相对路径顺序，逐文件累加路径 UTF-8、换行和内容 SHA-256 的 32 字节，再取 SHA-256。

工作区用例来自 `Ephemeral-AI-Lab/layerfs-benchmark` 的 `adfa4f4027644c7d336fa33dd5e5486ccd0560dd`。`fixtures.py` 引用其 `shared/src/generators.py` 和 6 个 `cases.py`。生成 8 棵树，共 41,005 个文件、387,233,753 字节。两端使用相同输入内容和相对路径。传输归档统一 mtime 为 0，Linux 端使用生成时的时间。校验包括每条相对路径、目录类型与文件全部字节，不比较平台元数据。用例树的 SHA-256 输入按相对路径字典序组成，目录为 `D 路径\n`，文件为 `F 路径\n` 紧跟原始 32 字节内容摘要。所有相对路径统一 `/` 分隔。工作区两端都验证主分支指针，另将修改分支的内容与独立预期摘要核对。FR1 使用相同文件的逐字节校验。

`layer_host.py` 校验上游 runner 摘要，在专属临时目录的副本里调整 `run_workspace_one_shot` 和 `run_repeat_cycles`。它省去沙箱建立和机器迁移，改用 `workspace mount --host`，调用者为 `bench`，加 `--json` 适配本机版本。保留原四阶段计时，`run_store_call` 保持原样。导出验证和等待主机 daemon 空闲都在计时外。每项独占新建的 Store。上游默认使用 Docker，本地变体只适用于宿主对照。

`Program.cs` 直接调用当前工作树的 `FuFuReFS.Store`。双方用相同 Bash 指令，Windows 用 Git Bash，并将 `python3` 映射到本机 `python.exe`。工作区采用完整 `Fork`，提交包括 `Checkpoint`、`Publish`，关闭包括删除物化目录。W2 的 20 次更新保持工作区打开。CSV 中的 `*_total_ms` 是同一行打开、执行、提交、关闭四项之和，FR1 仅计读取。建库和分支初始化列在 `*_prep_ms`。`fufu_over_layer` 为两者总耗时相除。`fufu_hashed` 是扫描时哈希的文件数，不含暂存再校验。`fufu_incremental` 统计增量检查点次数。

## 在相同检出上复现一轮

使用具备 WSL2、可用的主机 FUSE 和已有 ReFS 数据卷的 Windows 主机。仅在独立目录运行。先准备匹配版本的可信源码、Rust 离线依赖、Python 3.10 或以上版本、OpenSSL、Git Bash 和 .NET 8。命令在 FuFuReFS 仓库根的 PowerShell 7 中执行。以下示例在缺少本地副本时下载 `Ephemeral-AI-Lab/layerfs-benchmark` 的 `adfa4f402` 源码归档。也可将 `$archive` 指向事先下载的同一份压缩包。代码会执行所选套件提供的命令，输入计划摘要在两个客户端中均有校验。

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

持有原始回执时，运行 `python.exe -B benchmarks/LayerPair/summarize.py $raw "$raw/recheck"` 即可复算。该命令只读取计时和校验记录，无需挂载或重建输入。仓库中的 CSV 可直接查阅，原始回执仅保存在采样机器上。`sources.csv` 是本轮另行记录的工作树指纹，未计入汇总脚本的四张表。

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
