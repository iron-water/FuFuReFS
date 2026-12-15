# 冷分叉和大文件回读实验

[最终配对](delivery/paired.csv) · [汇总](delivery/summary.csv) · [三个导入](delivery/init.csv) · [独立快速入口](delivery/optional-usr.csv) · [逐次提交](delivery/commits.csv) · [校验](delivery/checks.csv) · [指纹](delivery/fingerprints.csv)

2026-12-15，基于 06ca976 的工作树，Windows 10.0.26300、.NET 8.0.34、20 逻辑处理器、ReFS Dev Drive 4 KiB 簇。WSL2 Ubuntu-26.04，LayerFS e581188f，固定上游计划。保留系统防护、原始 Bash 入口、同步销毁、完整目录和校验，不使用预热。每个版本单轮，不清共享缓存。未将可选执行器当作正式成绩。

`delivery/` 是最终构建，两次哈希均按原始内容逐字节处理。Windows 大文件的源扫描、较大克隆的暂存校验使用 1 MiB 工作缓冲。26 个工作区耗时比为 1.7855，生命周期比为 1.4439。27 项直接计胜 7 项。45 次检查点均为增量。W2 首提交 297.41 ms，只哈希一个文件，独立复测分别为 105.51 和 24.52 ms，前一次清单发布占 86.96 ms，不能据此确定原异常原因。保留所有样本。LayerFS 的 block1k 引导时间达 2,035.64 ms，故三组导入比 0.516 不代表稳定领先。上游最后清理时一个专属 Store 仍在使用，等待后只重试这一个删除，严格核对了 27 个创建和删除。计时和校验不受重试影响。

本目录顶层 CSV 对应中间候选（只放大克隆目标回读缓冲），`controls.csv` 中的 `formal` 也是中间候选。`clean-old`、`reverse-old` 是原始 06ca976，`clean-fast`、`reverse-fast` 使用相同旧驱动和新库，`clean-usr` 切换执行入口。`relative` 的分母固定为顶层的 LayerFS 总时间。控制组先旧后新、再新后旧，不替代新一轮配对。两对 26 行新旧库整轮几何平均为 0.961，打开为 0.778。一次 E1 100 MiB 候选提交达到 1,696 ms。单轮波动明显。更早一轮与诊断活动重叠，保留于本机，不纳入统计。

## 复现

按 [LayerPair 说明](../../README.md) 运行。`PAIR_BASH_ENTRY=bin` 为传统入口，`usr` 为可选 Git for Windows 快速入口，不能与 `PAIR_BASH` 同时使用。非默认安装请设 `PAIR_GIT_ROOT`。先运行 `shell_checks.ps1 -Dll <LayerPair.dll>` 核实本机命令和环境。超时覆盖输出管道排空，Windows Job 附加失败时进程清理退回原机制。诊断脚本 `trace-fork.ps1` 仅在独立窗口使用，不与计时并行。本机 ETW FileIO 未提供可归因的 ReFS 路径事件，不能从零条记录推断零次 I/O。`ReserveCopies`、`Preflight` 和 `CopyFiles` 是 `Apply` 的子阶段，不相加。
