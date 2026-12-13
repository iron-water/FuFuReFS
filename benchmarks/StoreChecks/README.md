# StoreChecks 测量说明

`benchmarks/StoreChecks` 是 `FuFuReFS.Store` 的独立验收检查器：既能验证正确性（分叉、发布、崩溃恢复、GC），也能在低默认负载下给出粗略的耗时曲线。它不是单元测试，也不做全量大工作负载。

## 入口

```
StoreChecks <command> <parent> [options]
```

- 无参数或 `help` / `-h` / `--help`：打印用法并返回 **0**。
- 缺少 `<parent>`、未知命令、未知选项：抛参数异常。
- 其他异常：stderr 打印 `store-checks: <ExceptionType>: <message>`，返回 **1**。
- 正常结束由 `Report.Summarize()` 给出退出码，非 0 表示该命令判定失败。
- 隐藏入口 `__publish-child` 仅供 `crash` 命令启动子进程使用，不要手工调用。

## 命令

| 命令 | 内容 |
| --- | --- |
| `smoke` | 初始化 → 分叉 → 检查点 → 发布 → 过期发布 → 恢复 → GC → 重开 |
| `publish` | 并发分支发布，Compare-And-Swap 的互斥性 |
| `crash` | 杀掉正在发布的子进程，再检查 Head 与内容 |
| `checkpoint` | 以 `--steps` × `--delta` 增量为轴的检查点曲线 |
| `create` | 在并行度列表上做 fork/destroy/branch 曲线 |
| `lease` | 工作区租约与并发 GC 竞争 |

## 选项（默认值都很低）

| 选项 | 含义 | 默认 |
| --- | --- | --- |
| `--files N` | 基础文件数 | smoke 8、publish 8、crash 16、checkpoint 100、create 4、lease 8 |
| `--rounds N` | 发布轮次 | 2 |
| `--workers N` | 并发发布者 | 4 |
| `--steps N` | 检查点曲线步数 | 10 |
| `--delta N` | 每步变更文件数 | 10 |
| `--levels 1,2,4` | fork 并行度列表 | 1,2,4 |
| `--per-level N` | 每档 fork 数 | 4 |
| `--cycles N` | 每 worker 的租约轮转次数 | 2 |
| `--trials N` | 崩溃试验次数 | 2 |
| `--delay MS` | 每次试验的杀进程延迟，逐次递增 150 ms | 200 |
| `--keep` | 保留隔离的数据树 | 关 |

## 目录与清理

- 每个命令创建自己的 `<parent>/ff-storechecks-<command>-<guid>` 数据树。
- 正常完成即删除；**失败和 `--keep` 都会保留**，便于检查现场。
- 不会触碰 `<parent>` 之外的内容，但请确保 `<parent>` 本身是空的或专属目录。

## 读数与判据

- 输出是给人看的报告（`Report`），不是 CSV：包含各阶段结果、耗时与通过/失败项，最终由 `Summarize()` 折算为退出码。因此最可靠的自动化信号是**退出码**，文本格式不作稳定契约。
- 曲线类命令（`checkpoint`、`create`）只给出单次运行的点位，没有重复采样与方差统计。

## 安全与边界

- `crash` 会**杀掉自己启动的发布子进程**（`__publish-child`），`lease` 会故意让租约与 GC 并发；两者都依赖进程隔离，请勿在重要数据的卷上运行。
- `--files` / `--steps` / `--workers` 放大后负载增长很快，默认值刻意压低，用于快速冒烟而非压测。
- 计时包含进程启动、文件系统缓存、GC 与杀毒扫描，跨机器、跨轮次不可直接比较；只适合同机同配置下的相对对比。
- 失败保留的 `ff-storechecks-*` 目录需要手动清理，反复失败会累积磁盘占用。

## 限制

- 本说明依据 `Program.cs` 的命令分发、选项与用法文本编写，**未实际运行任何命令**；各命令的实际输出格式、通过判据与清理时机均**未验证**。
- 具体检查逻辑位于 `FuFuReFS.Store.Checks` 下的 `Smoke`、`PublishChecks`、`CrashChecks`、`CheckpointChecks`、`CreateChecks`、`LeaseChecks` 与 `Report`，本文件不重复其内部细节。
