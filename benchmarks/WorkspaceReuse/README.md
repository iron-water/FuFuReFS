# 工作区移除与复用

在仓库根目录运行，传入支持块克隆和 USN 的 ReFS 父目录。程序仅清理自己创建的随机子目录。

```powershell
dotnet run --project benchmarks/WorkspaceReuse -c Release -- R:\
```

每个场景用 10,000 个 1 KiB 文件。T4 一次改十个文件，W2 连续二十次改一个文件，每次做检查点。这里直接调用库，省去 Bash、分支发布和初始建库。不要把数值混入 LayerPair。四种模式分别为冷分叉同步销毁、冷分叉延迟销毁、预热命中、空池冷回退。后两种显式归还，无法复用时补池。预热和补池计入累计时间，独立全扫、下一租户验证及最终销毁池排除在外。

`release_ms` 计到旧路径可用，`drain_ms` 计等待后台回收。`free_*` 是整个卷的可用字节快照，受共享簇和其他进程影响。每个模式只运行一次，`max_cycle_ms` 是此次最慢修改与检查点耗时。`total_ms` 是各计时段之和，包含首次预热。结果保留在 [单轮 CSV](results/2026-12-15/round.csv)。


## 连续交付 `--cycles`

独立入口，不改变单轮或 `--repeat` 的历史口径。指定一个尚不存在的 CSV 路径。每组从同一不可变基线创建新分支，使用新的 Store 实例和空池，逐轮轮换策略顺序，不做预热。共享基线的导入时间另报到 stderr。

```powershell
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --cycles R:\ --routes cold,explicit,reuse,fixed --modes discard,publish,namespace --files 10000 --bytes 1024 --dirty 10 --count 5 --rounds 4 --out artifacts/cycles.csv
```

- `cold` 直接创建、同步删除；`explicit` 手动归还，不预热、不补池；`auto` 是原有后台补池，运行可能与核验重叠；`reuse` 注册分支，使用 `Fork` / `Destroy`；`fixed` 注册后使用 `Refork`，仅适合同一路径可连续存在的调用方。容量均为 1。
- 每目录 100 个文件。`discard` 改写并检查点、不发布；`publish` 还会发布；`namespace` 删除原文件并新增同等数量的临时文件；`clean` 不编辑；`rename` 单独运行，把承载所有文件的目录改名并改一个后代。`--count 5` 表示首次交付加四次后续交付，前四次执行相应修改，最后一次只检查和清理。每次都全量读取现场并比较当前代树摘要；验证失败立即终止。
- `wall_ms` 含首建、交付、操作、独立全树校验及最终清理，`work_ms` 仅扣除 `verify_ms`。不含共享输入和建分支。`next_avg_ms` 对 `fixed` 同时包含上次回收和本次交付，其他策略的回收另列在 `release_ms`。`fixed` 最后一次关池再同步删除，算入 `release_ms`，没有免除清理。`park_ms` / `unpark_ms`、`binding_ms` 等为嵌套诊断，不能再累加。`release_scan_hash_bytes` 是回收扫描的哈希量，`repair_verify_bytes` 另计回读修复文件的字节数。
- `hits` 不含首次冷建；`repaired` 等计数来自注册池，没有这些计数的路线不代表没有物理操作。未清系统缓存，不是 LayerFS 同期对比。


## 同卷压力与共享小文件

下列探针不修改卷设置、日志容量或系统缓存，只操作指定 ReFS 父目录下新建的随机目录。

```powershell
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --pressure R:\ 20000 10
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --pressure R:\ 20000 5 after
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --sharing R:\ 10000 1000 4 4
```

- `--pressure <父目录> <文件数> <兄弟轮数> [after]`：持有一个工作区，改一个文件、恢复 mtime，用同卷的独立精确代冷建和同步销毁制造压力。默认在检查点前施压；`after` 在检查点后、交接前施压，分开保存两类 CSV。`delta_bytes` 是压力窗口的 USN 差值，`records` 仅是检查点扫描的卷记录数，不是交接读量。分别独立验证检查点和 `Refork` 后的完整现场。计时为分段，不含建库、验证、最终清理。
- `--sharing <父目录> <每树文件数 N> <内容种类 U> <冷交付次数> <轮数>`：输入为两棵各 N 个 1 KiB 文件的实体树，文件名不同。U≤N 时两树各有 U 种内容；N<U≤2N 时每棵树内部不重复，U=2N 表示跨树也没有重复。每组轮换执行顺序、独立开库、导入两次、交替分叉两代、同步销毁并清除 Store。`off` 不共享；`owners` 只去重；`read` 还允许最多 N KiB 的共享读取；`tight` 限 128 个索引项、32 KiB 读取。不开工作区复用或后台清理。
- `wall_ms` 含独立现场全树摘要与 Store 数据文件计数，不含共同输入的生成和初始摘要；`work_ms` 扣除 `verify_ms`。`store_files` 和 `payload_bytes` 是 Store 中实际存放的数据文件数和逻辑长度之和，不含目录、清单或已物化工作区，不代表卷物理占用。`staged_bytes` 核对真实写入，`read_hash_bytes` 是分叉共享读取中的校验量；`allocated_bytes` 是托管累计分配（包含独立验证），不是峰值。各探针均不代表 LayerFS 对照成绩。

### 进程边界与延迟物化

```powershell
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --sharing R:\ 4000 1000 2 4 cross
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --deferred R:\ 10000 4
```

- `cross` 把第二次导入放进新的 `dotnet` 进程，`import_b_ms` 包含进程启动、开库、退出、父进程读取分支头。`off` 不共享，`local` 每进程各自去重，`disk` 额外启用持久化提示，`tight` 仅 128 个提示、32 KiB 读预算。`hint_bytes` 是第二次导入后的提示文件长度；父、子托管分配分别统计。`child_load_ms`、`child_save_ms` 已在第二次导入内，不要再相加。`--import-side` 是内部子进程入口。
- `--deferred` 轮换完整分叉 (`batch=0`) 和 64、256、1024 文件批次。`hot_ms`、`requested_ms`、`ready_ms` 都从新开 Store 开始累计，分别止于读到首文件、按需取得末文件和完整执行屏障。只有最后一个时间适合外部进程。随后独立核验、修改首文件、检查点、再核验并同步删除；`wall_ms` 包括这些操作，不含一次性共享输入、导入及最终共享 Store 删除。
