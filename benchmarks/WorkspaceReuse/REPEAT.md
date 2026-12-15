# 多租户复用摊销（`--repeat`）

同一池连续租还同一目录 1、2、5、20 个任务，容量 1、2，固定头与每个任务发布新头分开测，
回收方式可选冷分叉、池自动补池、显式归还。用于回答[后续调优规划](../../../docs/design/performance-next.md)
C 节第一条：复用的收益能不能在多次租还上摊销，而不是只测一次命中。

本文件只描述新增的 `--repeat` 入口；原有的单轮探针见 [README](README.md)，两者输出目录和列名都不同。

## 正式命令

在仓库根目录运行，父目录必须是支持块克隆与 USN 的 ReFS 目录。程序只在父目录下新建一个
`reuse-<guid>` 唯一子目录，结束时整棵删除。

```powershell
# 首选：独立构建目录，不污染项目 bin/obj 之外的状态
dotnet build benchmarks/WorkspaceReuse/WorkspaceReuse.csproj -c Release -o artifacts/next06/repeat-build
& artifacts/next06/repeat-build/WorkspaceReuse.exe --repeat R:\ --out benchmarks/WorkspaceReuse/results/2026-12-15/repeat.csv

# 等价的 dotnet run 形式（不带任何过滤参数时跑完整 48 行矩阵）
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --repeat R:\ --out benchmarks/WorkspaceReuse/results/2026-12-15/repeat.csv

# 追加一轮：冷分叉与自动补池改用延迟回收，真实计时并核对最终排空
& artifacts/next06/repeat-build/WorkspaceReuse.exe --repeat R:\ --strategy cold,auto --recycle deferred `
    --out benchmarks/WorkspaceReuse/results/2026-12-15/repeat-deferred.csv
```

不要把这两条命令与任何其他计时任务同时运行：`free_*` 和 `peak_bytes` 是整个卷的可用空间，
同卷其他进程会污染，单轮耗时也受同卷 I/O 争用影响。完整 48 行矩阵在本机估计 10–15 分钟，
其中每个任务的独立全扫校验不计入分段计时。

## 参数

| 参数 | 默认 | 含义 |
|---|---|---|
| 位置参数 | 必填 | ReFS 父目录，程序在其下建 `reuse-<guid>` 并在结束时删除 |
| `--tasks` | `1,2,5,20` | 连续租还的任务数，逗号分隔 |
| `--capacity` | `1,2` | 池容量，逗号分隔 |
| `--head` | `fixed,advance` | `fixed` 不发布，`advance` 每个任务检查点后发布一次新头 |
| `--strategy` | `explicit,auto,cold` | 见下表 |
| `--recycle` | `sync` | `deferred` 把冷分叉与自动补池的回收换成 `DestroyDeferred`，末尾再排空 |
| `--out` | 不写 | 追加写出 CSV 文件的路径，父目录自动创建；stdout 始终打印同样的行 |

三种回收方式：

| strategy | 池 | 每个任务干什么 | 说明 |
|---|---|---|---|
| `cold` | `Enabled=false`，`AutoRefill=false` | `RentAsync(preferWarm:false)` 冷分叉，用完 `Destroy` | 基线，`hits` 必须为 0 |
| `auto` | `Enabled=true`，`AutoRefill=true` | 租（命中或冷分叉），用完 `Destroy`，由池自己在后台补池 | 命中率取决于补池是否赶上下一租 |
| `explicit` | `Enabled=true`，`AutoRefill=false` | 先 `WarmAsync(capacity)` 首次准备，用完 `ReturnForReuse()` | 归还被拒绝时计入 `return_rejected` |

`MaxConcurrency=2`、`QueueLimit=16`、`AdvanceRatio` 用库默认值（0.2）。每个任务只做一次编辑：
把 `work/d0/f0` 写成 `edit-<task>`，然后 `Checkpoint()`，`advance` 时再 `Publish(..., expected: head)`。

## 计时口径

所有 `*_ms` 都是 `Stopwatch` 测的真实墙钟毫秒，只有列出的分段被累计；独立全扫、清单读取和
每步校验都在分段之外，因此 `wall_ms ≥ task_total_ms + refill_ms + reclaim_drain_ms + dispose_ms`。

| 列 | 含义 |
|---|---|
| `prepare_ms` | 首次准备：`explicit` 的 `WarmAsync(capacity)`；其他为 0 |
| `rent_ms` | 全部任务在 `RentAsync` 里的等待合计（命中是改名加绑定，未命中含整树克隆） |
| `edit_ms` / `max_cycle_ms` | 全部 / 最慢一次“写文件 + `Checkpoint`（+ `Publish`）” |
| `release_ms` | 全部任务的归还或销毁合计 |
| `task_total_ms` | `prepare + rent + edit + release`，即**首次准备到最后一次回收** |
| `refill_ms` | 最后一次回收后把池补满到当前头的真实耗时：`ReadyCount` 已等于容量时为 ~0，否则真正构建或前滚 |
| `reclaim_drain_ms` | `DrainReclaimsAsync()` 等到所有延迟回收落地的真实耗时（`sync` 时通常为空队列） |
| `dispose_ms` | 池 `Dispose()`：取消并等待在飞补池、删除空闲条目与私有目录 |
| `wall_ms` | 整行从首次准备前到最后一次空间采样，含所有校验全扫 |
| `ready_after_refill` | 末尾补池后、额外下一租户验证前的空闲条目数 |
| `head_bytes` | 当前头清单的逻辑字节合计；容量 N 的池理论上最多占用 N × `head_bytes` |
| `free_before` / `free_min` / `free_after` / `peak_bytes` | 整卷可用空间快照与 `free_before - free_min`，受同卷其他进程影响 |
| `hits` / `hit_rate` | 从池命中（改名加绑定）的次数与占比 |
| `final_hit` | 末尾额外租户是否命中；它在池已补满后运行 |
| `return_rejected` | `ReturnForReuse()` 返回 false 的次数（目录被销毁而不是回池） |
| `queued_reclaims` | `DestroyDeferred()` 真正入队的次数 |
| `cold_rents` | 池统计的冷租次数（未命中路径） |
| `pool_built` / `pool_advanced` / `pool_evicted` | 池真实克隆出的新条目数 / 原地前滚次数 / 丢弃条目数，取自 `Snapshot()`，取在 `Dispose()` 之前 |

## 每一步的验证

任何一条不成立就抛异常终止整行，不会写出半可信数据；写出行的 `verified` 恒为 `True`。

- 首次准备后：`WarmAsync` 必须真的建出 `capacity` 条并让它们就绪。
- 每次租到之后：`Base == Current == Head(branch)`，且用 `ReFS.CaptureManifest(work, hashContents:true)`
  独立全扫得到的根哈希等于该代的 `Manifest().RootHash`。这同时证明池条目没有被上一租户污染。
- 每次检查点后：`Checkpoint().ChangedPaths == 1`，全扫根哈希等于 `Current` 的清单；
  `advance` 还要求 `Head(branch) == Current`（发布成功）。
- 每次回收后：`work` 路径必须已不存在（`Destroy`、`ReturnForReuse`、`DestroyDeferred` 都一样）。
- 末尾补齐：补到 `ReadyCount == capacity`，超时或跳过即失败。
- 排空：`DrainReclaimsAsync()` 返回空错误，`store/reclaims` 下没有残留 `*.json`；
  `--recycle deferred` 时至少真的入队过一次。
- 末尾额外租户：再租一次并全扫核对等于当前头，然后销毁。

## 已知行为与限制

- 归还路径只接受能提供完整身份向量的私有副本。实测 `advance` + `explicit` 时，被池原地前滚过的
  条目（`WarmEntry.Tracking == null`）再次被采纳后没有 `ForkSeed`，`ResetReturned` 拿不到 USN 游标，
  `ReturnForReuse()` 返回 false 并销毁目录，下一租户因此重新冷分叉。CSV 里表现为
  `return_rejected > 0`、`hit_rate < 1`、`cold_rents > 0`；这是被测实现的限制，不是本程序的错误，
  程序不会把它判成失败。
- `auto` + `advance`：租出后调度的后台补池与紧接着的 `Publish` 竞争，构建看到头已移动就作废自己
  刚建的条目，所以任务期间通常没有就绪条目，`hits` 常为 0；末尾的 `refill_ms` 才真正把池补满。
  后台补池可能与末尾补池同时占一个构建槽，`refill_ms` 含这部分争用。
- 校验用 `ReFS.CaptureManifest(hashContents:true)`，是独立全扫，比被测路径慢得多，但不在任何
  分段里；不要把它加进 `task_total_ms`。
- 每行都会真实创建一棵 10,000 × 1 KiB 的源树并初始化仓库；源树、仓库与工作目录都在同一个
  `reuse-<guid>` 下，结束时整棵删除。存储会随 `advance` 累积代，`CompactEvery=32` 时会整代重写，
  这属于 `edit_ms` 的一部分。
- 这是可信调用方的进程内实验，不是隔离边界；不覆盖跨进程、跨卷、链接树、策略变更或取消注入。
