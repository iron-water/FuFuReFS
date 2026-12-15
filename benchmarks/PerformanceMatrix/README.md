# 性能参考矩阵

[2026-12-16 完整 CSV 目录](results/2026-12-16/) · [按场景查询](results/2026-12-16/cases.csv) · [分段统计](results/2026-12-16/stats.csv) · [双端三轮中位数](results/2026-12-16/layer/medians.csv) · [额外双端工作区](results/2026-12-16/extended.csv) · [额外双端导入](results/2026-12-16/imports.csv)

以下是该机器上的参考值，不是硬件下限或发布保证。Windows 11 10.0.26300，Core Ultra 7 255HX，20 逻辑核，约 32 GiB 内存，.NET SDK 11.0.101、Runtime 11.0.1、Release。主卷 ReFS 3.14 Dev Drive，4 KiB 簇，USN 512 MiB。临时目录 NTFS 单列。未清系统文件缓存，未关闭系统防护；冷建指全新实体输出，重开指新 Store 实例。未隔离其他桌面负载，不要从小样本估计稳定长尾。总 CPU 为进程累计时间，峰值为整个进程 PeakWorkingSet64，并非实际磁盘占用或某个阶段的内存。体积除明确说明外均为逻辑字节。

## 哪一项值得优化

| 问题 | 查看 | 本机结果与限制 |
|---|---|---|
| 冷建与首次检查点 | `cases.csv` 85/87/89、`samples.csv`、`phases.csv` | 1/10/30 万文件，各 1 KiB。重开后首建 1.40/12.19/34.92 秒；30 万文件第二次仍为 34.84 秒。每次都独立改一个字节并恢复 mtime，6 次检查点均只哈希一个文件。首建、同步删除和身份向量仍随规模增长。 |
| 大树清单 | 86/88/90/91，`stats.csv` 的 `load`、`hash`、`read` | 10 万文件时默认上限装不下整树，后续清单加载中位数 716 ms；40 万项预算约 11.7 ms。30 万文件高预算首读 2.98 秒、后续 32.9 ms。命中仍需读盘校验清单链。 |
| 多租户 | 34–57、`deliveries.csv` | 8 个并发工作区各 1000 文件，每个 1/8 个复制线程时，组交付中位数 802/822 ms；每个 8、共享上限 4/8 时为 925/810 ms。单工作区 1/8 线程为 288/110 ms。共享上限用于约束资源，不默认提速。 |
| 大小边界 | 0–33、`ntfs/` | 4095 B 物理复制，4096 B 可整簇克隆，4097 B 每文件物理复制 1 B 尾部。NTFS 控制组没有克隆字节。文件数按大小变化，横向比较要在相同 `files,size,shape` 内。 |
| 修改比例、长历史 | 66–72 | 1000 文件，0/1/10/100/500/1000 处变动，检查点中位数约 5/8/15/31/77/149 ms；另有 40 次连续发布跨越默认压缩点。`r=-1` 给出完整备份计划、截断 GC 和重开分叉验证。 |
| 大文件 | 73–84、`layer/read-ahead.csv` | 单文件中部 1 B 修改仍需全源哈希和暂存回读。100 MiB 读前 ABBA，E3/E4 重写获益，E1/E2/E5 不宜默认预读。所有预读时间包含在 Open 中。 |
| 复用与延迟 | `cycles.csv`、`rename.csv`、`delivery10k.csv`、`deferred.csv` | 万文件五次交付，每轮改十个文件并发布，工作中位数冷建 6406 ms、注册复用 1579 ms、固定路径 1438 ms。延迟批次 256 首文件可读约 79 ms，但完整执行屏障约 1151 ms。两者不是同一个指标。 |
| 卷内压力 | `pressure.csv`、`pressure-after.csv` | 2 万文件工作区承受十轮同卷冷建和销毁，扫描 1,006,113 条记录，哈希一个文件。另测在检查点后施压。独立 `--quota` 检查保留一万个副本，触发 1826 次引用上限回退，严格模式报 347 并清理。 |
| 跨进程小文件 | `cross-*.csv`、`local.csv` | 两树各 4000 个 1 KiB 文件，第二次导入为独立进程。1000 种内容时 off/disk 工作中位数 2433/1833 ms，数据文件 8000/1000；8000 种内容时 2280/2465 ms。提示文件另计，唯一内容优先关闭。 |

## 双端与执行器

- [固定套件](../LayerPair/README.md)：LayerFS `e581188f7756ead42b17369b010eaa0e7478a91a`，固定上游 benchmark `adfa4f4027644c7d336fa33dd5e5486ccd0560dd`。WSL2 Ubuntu 26.04，Linux 6.18.58.1，Rust Release，本地 ext4，宿主 FUSE，无 Docker。Windows 为直接完整分叉、默认选项、同步删除。Git Bash 5.3.20、Python 3.15.3；Linux Python 3.14.4。不是同一操作系统、同一挂载机制的纯库竞速。
- 3 轮先后顺序 Linux→Windows、Windows→Linux、Linux→Windows。`layer/paired.csv` 含 81 项，`layer/init.csv` 含 9 组，`layer/commits.csv` 含 135 次检查点，全部增量。26 项完整工作区先取每一项三轮 **FuFuReFS / LayerFS 配对比值** 的中位数，再跨项取几何平均，不是两列中位数之比。完整 1.480，去执行 1.123，计入双方自身准备 0.788。完整工作区三轮同向领先 FuFuReFS 5、LayerFS 18、波动跨 1 有 3。直接读取 FR1 单列，三轮比例中位数 0.375。准备成本不等于独立导入，外部命令执行不等于存储成本。
- 另测 26 项同脚本工作区（先 Windows）及 14 组独立导入，各一轮，不并入前三轮。工作区完整耗时 FuFuReFS 领先 5 项，仅看提交领先 19 项。万文件全树哈希 2.31 对 6.19 秒，改一文件 1.53 对 0.20 秒。输入、命令和验证见 [extended.py](../LayerPair/extended.py)。命令计划 SHA-256：原 `78993b6fbd60b3d7e81a2f9e0767edfdbda573c4498335cf80acee34067e2f69`，扩展 `1eabddb882e2cddf8945455ec49c121b16df7218cdbe6bbb4ad202759b15c27f`。
- [shell-start.csv](results/2026-12-16/shell-start.csv) 中每种命令和执行器各 24 次，新进程空命令 Bash/pwsh 7.7.0 中位数 63/417 ms，调用同一 Python 为 124/614 ms。`shell-cases.csv`、`shell-cycles.csv` 是附加等效操作及同一工作区内进程复用，参照第 1 轮 Git Bash。W2 每轮新开进程累计 1503/9468 ms，单进程 20 次确认各 4 组中位数 99/500 ms（启动、退出均计入，提交另计）。同一工作区才可采用这种生命周期，不能代表任意不可信命令的隔离成本。

## 重放

在独占测试目录中运行；压力组可能持续数十分钟并产生大量卷日志。预留足够空间和内存。不会设置卷日志参数。不要同时运行其他计时任务。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$b = (New-Item -ItemType Directory ('artifacts/matrix-' + [guid]::NewGuid().ToString('N'))).FullName
dotnet build benchmarks/PerformanceMatrix -c Release -warnaserror --artifacts-path $b -p:NuGetAudit=false
$dll = "$b/bin/PerformanceMatrix/release/PerformanceMatrix.dll"
python.exe -B benchmarks/PerformanceMatrix/run.py $dll R:\ "$b/windows.jsonl" clone trees fleet index history large
python.exe -B benchmarks/PerformanceMatrix/run.py $dll R:\ "$b/scale.jsonl" scale
python.exe -B benchmarks/PerformanceMatrix/report.py "$b/results" "$b/windows.jsonl" "$b/scale.jsonl"
# 单组：parent scenario files bytes shape workers lanes dirty rounds cache mode [copyLimit]
dotnet $dll R:\ fleet 1000 1024 wide 8 4 10 3 65536 Auto 8
```

- [run.py](run.py) 固定尺寸、种子 7301 和顺序；每个配置独立进程，轮次共用输入。卷控制组只运行 `clone history`，另用 NTFS 父目录与全新输出。`cases.csv` 记录整个进程、输入 SHA-256、初始化、验证标志、清理与资源。`samples.csv` 按 ID 给出原始轮次。`phases.csv` 中 `r=-1,section=setup` 表示导入；嵌套阶段、各线程累计时间与外层墙钟不可相加。`deliveries.csv` 从同一组开始时刻记录各工作区的完成时间。`stats.csv` 保留首次、全体及后续中位数，仅 n≥20 给最近秩 P95。零长度文件首次变化写入 1 B，后续克隆计入这一字节。
- `fleet` 各轮新建目录，组内并发，完整检查后同步删除。`history`、`large` 在同一工作区持续提交，最后检查完整树、执行备份计划、GC 截断和重开物化核验。`index` 先取 `Manifest`，再取 `RootHash`，最后 `OpenRead`；读成本与顺序有关。`clone` 按轮修改源并改变时间戳以符合元数据同步约定；Store 组则恢复原时间戳。
- [复用、压力、跨进程](../WorkspaceReuse/README.md) 与 [双端、PowerShell 7](../LayerPair/README.md) 使用各自的计时边界。三轮 `summarize.py` 输出可用 `python.exe -B benchmarks/PerformanceMatrix/paired.py <新目录> <第一轮results> <第二轮results> <第三轮results>` 复算。`--ahead <目录>` 可读取 `ahead-顺序-预算.jsonl`，以 `PAIR_CASES=E1,E2,E3,E4,E5`、`PAIR_TIMINGS=1`、`PAIR_READ_AHEAD_BYTES=0,134217728,134217728,0` 分四次运行，每次只用一个预算。
- `candidates.csv` 保留筛选阶段每次原始数值，不能与固定版组成同一分布。`ab-*` 是优化前 base 和 root 缓存候选的 ABBA；`hashpair-*` 为 verify 串行尾批和 multi 并行尾批；`delete-1/4` 原实现对 `2/3` 窄层按文件调度；`large-*` 对照 root/limit (1 MiB)、b256 和 b4 读取缓冲，保留原值；`probe-*` 比较单工作区线程数和共享上限。进程 CPU、分配、峰值在同一文件各行重复，不能按轮累加。部分候选未保留，只有最后一版有完整源码。`sources.csv` 为源码按 LF 归一的摘要，`binaries.csv` 为矩阵生产 DLL 与驱动，`runners.csv` 为其余运行器指纹。原始 JSONL、临时构建和大输入不入库。
