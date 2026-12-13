# 大树、增量同步与工作区基准

[实测结论与功能对标](../../docs/FuFuReFS-scale-vs-LayerFS.md) · [原始 CSV](results/) · [统计脚本](Summarize.ps1)

在项目根运行下列命令。压测在指定父目录下创建独立的 `ff-scale-<GUID>`，不要把仓库、数据盘根或已挂载工作区作为输出树。Windows 父目录必须位于已配置好的 ReFS 卷。Linux 父目录用 WSL 内部的 ext4。整个基准会生成并移除数千万个文件，建议按需要挑选场景，依次执行。脚本不修改卷和 USN 配置。

## 直接查看已归档结果

```powershell
$summary = & ./benchmarks/Scale/Summarize.ps1
$summary | Where-Object { $_.Stage -eq 'tracked100' -and $_.Run -like '*burst' } | Format-Table
$summary | Where-Object { $_.Stage -eq 'clone' -and $_.Run -like '*endurance' } | Format-Table
$summary | Where-Object { $_.Stage -in 'startAll','exportAll' } | Format-Table
```

统计脚本将同轮阶段相加后取中位数。P95、P99 使用最近秩，至少分别需要 20 和 100 个样本。`MinMs` 和 `MaxMs` 保留极端值。`ready` 表示完整克隆或 fork 加 mount。`start100` 再计首 100 个文件读取。`startAll` 是第一轮的就绪加完整首次读取。`exportAll` 是导出加普通目录全读。没有扣除 CLI 启动成本。不能跨轮相加或把不同语义的阶段当作同一操作。

`results` 中 v1 为上轮的未提交库，v2 为第一轮改进，v3 为新增可选命名 USN 的版本，v4 为最终版。这些标签是实验编号。`v1-layer` 由第一版共用客户端驱动 LayerFS 2.0。`lf-block` 和 `lf-features` 是相同 LayerFS 的追加场景。`ab-candidate` 和 `ab-relative` 是交错执行的绝对路径与临时相对句柄实验，后者源码未纳入正式库。`baseline.csv` 为 14 个基线源文件的 SHA-256 校验值。

## Windows

```powershell
# 创建本次输出目录，不覆盖归档结果
dotnet build benchmarks/Scale -c Release -warnaserror
$client = (Resolve-Path 'benchmarks/Scale/bin/Release/net8.0/Scale.dll').Path
$out = New-Item -ItemType Directory -Path ('artifacts/run-' + [guid]::NewGuid().ToString('N'))
$runtime = '10.0.16'
# 调用格式为 模式、父目录、文件数列表、轮次、每文件字节数、每目录文件数、并行度
dotnet --fx-version $runtime $client refs      R:\ 10000,100000,300000 3 1024 100 8 > "$out/trees.csv"
dotnet --fx-version $runtime $client refs      R:\ 10000  3 1024 10000 8 > "$out/wide.csv"
dotnet --fx-version $runtime $client refs      R:\ 100000 3 8192 100 8 > "$out/block.csv"
dotnet --fx-version $runtime $client burst     R:\ 300000 100 1024 100 8 > "$out/burst.csv"
dotnet --fx-version $runtime $client clone     R:\ 10000,100000,300000 20 1024 100 8 > "$out/endurance.csv"
dotnet --fx-version $runtime $client namespace R:\ 10000 3 1024 10000 8 > "$out/namespace.csv"
dotnet --fx-version $runtime $client sweep     R:\ 10000 2 1024 100 8 > "$out/sweep1024.csv"
dotnet --fx-version $runtime $client sweep     R:\ 10000 2 8192 100 8 > "$out/sweep8192.csv"
dotnet --fx-version $runtime $client fanout    R:\ 10000 2 1024 100 8 > "$out/fanout.csv"
dotnet --fx-version $runtime $client store     R:\ 10000 3 8192 100 8 > "$out/store.csv"
dotnet --fx-version $runtime $client store     R:\ 100000 3 1024 100 8 > "$out/store100k.csv"
dotnet --fx-version $runtime $client dedup     R:\ 10000 1 8192 100 8 > "$out/dedup.csv"
& ./benchmarks/Scale/Summarize.ps1 -Directory $out
```

项目目标为 .NET 8。本机 Windows 和 WSL 基准分别显式使用 .NET 10.0.16 和 10.0.15。其他机器可省略 `--fx-version` 使用已安装的目标运行时。若命令失败，应先检查错误输出并排除未完成的 CSV。每次使用新的路径，不清空系统缓存。只有 `namespace` 中显式启用文件名的那组尝试打开只读卷句柄。可用 `dotnet run -c Release --project benchmarks/WorkspaceComparison -- --check-refs R:\` 观察测试文件自身的两种 USN 记录。

`refs` 至少需要一万文件。参数轮次控制克隆和全树元数据扫描次数。最后一次克隆保留给同步，首次索引包括逐字节确认整份镜像。先测 5 次空同步、5 次单文件、3 次百文件，再测一次万文件，写入只修改每个目标的首字节，均匀分散在树内。最后按已知内容逐字节核对整树。`burst` 固定同一组 100 条路径，每轮写后同步并检查改动，结束再全读。`clone` 每轮核对报告、前 100 个文件和最后文件的时间戳。`sweep` 以 `workersN` 阶段名表示实际并行度，`workers` 列为全局起始参数。`fanout` 并行创建 8 个完整目录，计时后读取每份的前 100 个文件。`dedup` 只运行一轮，先保留两个内容有 90% 重叠的清单，再将一份内容物化到一万个名字，核对引用、GC、完整哈希和输出字节。

`allocated` 为当前 .NET 进程在阶段内的累计托管分配量，单位字节，不能解释为驻留内存或外部守护进程分配。`compared` 是逐字节核对量。`creationMs` 等是工作线程时间之和，可能超过墙钟时间。首轮包含程序启动后的首次调用成本，不含数据生成。

## 恢复调优前基线

```powershell
pwsh -NoProfile -File benchmarks/Scale/BuildBaseline.ps1
```

`7a90e3c` 之后已有未提交的第一版功能。仅使用该提交无法复现这次基线。此辅助脚本把当前库复制到新的 `artifacts/scale-<GUID>`，在副本上用 Git 应用 [反向补丁](restore-baseline.patch)，逐文件验证基线哈希，再输出独立的 `client/Scale.dll`。将它作为 `$client` 运行相同的 `refs`、`burst`、`clone`、`sweep`、`store`、`fanout`。原库不含树视图或带文件名的 USN 选项，基线客户端会跳过这些步骤。补丁只适配本次交付的源码，后续改版请保留该版本再复现。Git 仅用于这项开发辅助工作。

## WSL Ubuntu

在 WSL 中使用已有的 LayerFS 源码和 Rust 离线缓存。命令假设当前 Windows 仓库位于 `C:\Projects\FuFuReFS`，先在 Windows 编译最终版 `Scale.dll`。直接使用 `~` 下的新构建目录，避免 `/tmp` 的 tmpfs 在实例回收时丢失。使用本机已安装的 CLI 时，可将 `cli` 替换为其绝对路径并跳过构建，务必记录构建类型。

```bash
set -e
cd ~/layerfs
git rev-parse HEAD
build=$(mktemp -d "$HOME/ff-release-XXXXXXXX")
cargo build --release --locked --offline -j 10 --target-dir "$build" --bin layerfs --bin layerfs-daemon
mkdir -p "$build/bundle/linux-x86_64"
cp "$build/release/layerfs-daemon" "$build/bundle/linux-x86_64/layerfs-daemon"
cli="$build/release/layerfs"
export PATH="$build/release:$PATH"
client=/mnt/c/Projects/FuFuReFS/benchmarks/Scale/bin/Release/net8.0/Scale.dll
out=$(mktemp -d "$HOME/ff-results-XXXXXXXX")
"$cli" --version
dotnet --fx-version 10.0.15 "$client" layer "$HOME" 10000,100000,300000 3 1024 100 8 "$cli" > "$out/layer.csv"
dotnet --fx-version 10.0.15 "$client" layer "$HOME" 100000 3 8192 100 8 "$cli" > "$out/block.csv"
dotnet --fx-version 10.0.15 "$client" layer-check "$HOME" 10000 5 1024 100 8 "$cli" > "$out/features.csv"
```

`layer` 使用独立 `LAYERFS_ROOT`，创建 SQLite Store，按规模初始化一次项目，按轮次分叉并挂载新分支。挂载树内读写，查询改动，分别提交一次单文件和百文件变更，卸载后从未修改的 main 导出子树和完整目录。首轮全读及普通目录导出只做一次。`layer-check` 另用一个文本文件测试非挂载访问、分支隔离、比较、部分统计和项目审计，并验证八个并发挂载各自独立写入。正常退出等待私有 daemon 空闲，移除自己的 Store 和临时根。异常退出保留目录，请先检查该次运行 stderr 所列路径的挂载和进程状态，避免递归清理仍挂载的路径。
