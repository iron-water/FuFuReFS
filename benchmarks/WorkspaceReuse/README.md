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


## 逻辑变更 `--logical`

独立入口，只在给定支持块克隆的 ReFS 父目录下创建 `ff-logical-<guid>` 随机目录，结束时整棵删除。每个样本在共享不可变种子上创建新分支，每轮交付都完整发布并计入计时。除 `shared` 之外，每个样本新开 Store 实例。共享种子的导入耗时只打印到 stderr，不计入任何行。

```powershell
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --logical R:\ --arms cold,fixed,live,logical --rounds 4 --out artifacts/logical.csv
dotnet run --project benchmarks/WorkspaceReuse -c Release -- --logical R:\ --arms logical,shared --dirty 100,10,1 --rounds 4 --out artifacts/siblings.csv
```

`--arms` 默认 `cold,fixed,logical`，`live` 和 `shared` 需要显式列出。`--out` 省略时只打印到 stdout，写出时路径必须尚不存在，父目录会自动创建。其余参数默认值如下。

- `--files 10000`、`--bytes 1024`、`--cycles 3`、`--rounds 3`、`--warmup 0`、`--dirty 1,10,100`。
- `files` 至少 1，`bytes` 至少 16，`cycles` 和 `rounds` 至少 1，`warmup` 至少 0，`dirty` 非空且互不重复并在 1 到 `files` 之间，`arms` 非空且互不重复并只能取 `cold`、`fixed`、`live`、`logical`、`shared`。未知参数或非法组合直接报错。

每条路线每轮修改前 `d` 个文件，即 `d{i / 100}` 目录下的 `f{i}`，每文件 `bytes` 字节。首 16 字节是文件序号与标签各 8 位的大写十六进制 ASCII，其余填充 `x`，标签从 1 递增到 `cycles`。

- `cold` 每轮经 `GetExecutionRoot` 冷分叉出物理工作目录，改写后 `PublishExecution` 发布并立即同步销毁，下一轮重新冷分叉。
- `live` 首次冷分叉后保留同一个物理工作目录，后续轮次继续在该目录改写并检查点发布，全部轮次结束后才销毁。
- `fixed` 先注册容量 1 的复用池，首次取得物理目录后，后续轮次用 `ReforkExecution` 在同一路径取得当前分支头的工作区，再改写并发布，收尾关闭池并销毁残留目录。
- `logical` 不物化物理目录，每轮经 `BeginChanges` 创建变更批次，`Write` 写入后 `Commit` 直接提交逻辑变更。
- `shared` 执行与 `logical` 相同的操作。所有 `shared` 样本共用一个专属 Store 实例，第一次开库和加载索引计入首个 `shared` 样本。预热轮也会填充缓存。保留首行和全组累计时间，才能看到取得可重用基线的代价。每次仍会核验磁盘清单，独立校验始终使用新实例。

输出行顺序为外层轮次、中层 `--dirty` 给定顺序、内层 `--arms` 列出的位置 j。实际执行路线按 `arms[(j + t + k) % arms.Length]` 轮换，其中 t 从 0 开始逐轮递增并包含预热轮，k 是当前 dirty 下标。`order` 列写 j + 1，`arm` 列写实际路线。`round` 列写代码轮次值加 1，预热轮因此会显示 0 或负值，`warmup` 列用 True/False 标明该行是否为预热轮。预热轮同样完整发布、核验并写出，默认不跑。

计时边界与列含义如下。`wall_ms` 是整行墙钟，从打开 Store 前一直到独立核验完成，覆盖 `total_ms`、`verify_ms` 以及核验前的工作目录不存在检查，不含共享种子导入和最终删除随机根目录。

- `branch_ms` 为 `CreateLogicalWorkspace` 在共享种子上建分支。
- `prepare_ms` 为打开或取得 Store 加 `fixed` 的 `EnableWorkspaceReuse` 注册。
- `first_open_ms` 为第一轮取得工作目录或 `BeginChanges`，`next_open_ms` 为第 2 到第 `cycles` 轮同类耗时之和。`fixed` 的后续轮包含 `ReforkExecution`。
- `first_edit_publish_ms` 为第一轮写入文件并提交或发布，`next_edit_publish_ms` 为其余轮次同类耗时之和。写文件在 `cold`、`live`、`fixed` 走 `File.WriteAllBytes`，在 `logical` 和 `shared` 走 `batch.Write`。提交在这两条路线走 `Commit`，其余走 `PublishExecution`。
- `cleanup_ms` 包含 `cold` 每轮同步销毁，以及收尾的池关闭、剩余执行目录丢弃和会话释放。
- `total_ms` 为打开 Store 到收尾清理完成的墙钟，约等于上述分段之和，不含工作目录残留检查和独立核验。
- `verify_ms` 为独立核验耗时，包含重新打开 Store、从分支头分叉校验目录、全量清单扫描、逐文件比对、同 `dirty` 跨行摘要一致性检查及销毁校验目录。
- `mods` 为 `dirty × cycles`，`publishes` 为 `cycles`。`verify_files` 写 `files`，`verified` 仅在核验通过后写 `True`。`refork_hits` 取自 `fixed` 注册池的 `Reforked` 快照，其他路线为 0。

每轮发布后要求 `Published` 为真、`WorkspaceUpdateError` 为空、`Head` 较上轮变化且等于会话 `Head`，否则立即终止。每行收尾先确认 `work` 执行目录已不存在，再重新打开 Store 从分支头分叉出独立校验目录并做全扫。清单根哈希必须等于 `store.Manifest(head).RootHash`，文件数为 `files`，链接数为 0，目录数为 `ceil(files / 100)`，逻辑字节为 `files × bytes`。随后按 i 从 0 到 `files - 1` 的顺序逐文件核对存在、长度、相对路径和内容 SHA256，前 `dirty` 个文件期望标签为 `cycles`，其余期望标签为 0。每个文件内容 SHA256 的大写十六进制 ASCII 按该顺序串联后再取 SHA256，得到 `content_sha256`。同 `dirty` 的首行摘要会留存，后续任意轮次或路线的摘要不同立即失败。任何发布或核验失败都会终止整次运行，只有通过核验的行才会写出。

### 可选独立 Linux LayerFS SDK 对照

[`layer_apply.py`](layer_apply.py) 与 [`layer_apply.rs`](layer_apply.rs) 提供独立于 FuFuReFS 实现的可选 Linux 对照，固定对端提交为 `e581188f7756ead42b17369b010eaa0e7478a91a`。脚本在 `--parent` 下建立 `ff-sdk-` 临时目录和私有 `LAYERFS_ROOT`，由父进程调用同一份 Release 的 `layerfs` CLI 建立全新 home 并导入共享种子，随后启动常驻 Rust SDK 驱动进程，用 `branch.fork` 与 `file.apply` 完成全部计时轮次。计时完成后父进程通过 `project export` 导出分支并在计时外逐文件核验。脚本固定 1024 字节文件，没有 `--bytes` 参数。文件内容格式与 `--bytes 1024` 的逻辑变更一致，`content_sha256` 算法也一致，可在 `files`、`dirty`、`cycles` 相同时与逻辑变更结果对比。

在 Linux 或 WSL 中准备匹配对端提交的 LayerFS 源码、Rust 工具链、Python 3 和本地 Linux 文件系统。脚本会直接调用 `rustc --edition=2021 -O` 编译驱动，并链接 `release/deps` 中的 `layerfs_api` 与 `layerfs_protocol` rlib，因此必须使用全新空的 Cargo target 目录完成 Release 构建，使这两种 rlib 各恰好存在一份。以下命令在 LayerFS 源码根和 FuFuReFS 仓库根依次执行。`--out` 必填且路径必须尚不存在，其父目录需要已存在。

```bash
cd /path/to/layerfs
test "$(git rev-parse HEAD)" = e581188f7756ead42b17369b010eaa0e7478a91a || exit 1
target=$(mktemp -d "$HOME/ff-file-XXXXXXXX") || exit 1
cargo build --locked --offline --release --target-dir "$target" --bin layerfs --bin layerfs-daemon
install -D "$target/release/layerfs-daemon" "$target/bundle/linux-$(uname -m)/layerfs-daemon"

cd /path/to/FuFuReFS
mkdir -p artifacts
python3 benchmarks/WorkspaceReuse/layer_apply.py "$target/release" --parent "$target" --out artifacts/layer-sdk.csv
python3 benchmarks/WorkspaceReuse/layer_apply.py "$target/release" --parent "$target" --dirty 100,10,1 --out artifacts/layer-sdk-reverse.csv
python3 benchmarks/WorkspaceReuse/compare_logical.py artifacts/logical.csv artifacts/layer-sdk.csv
python3 benchmarks/WorkspaceReuse/compare_logical.py artifacts/siblings.csv artifacts/layer-sdk-reverse.csv --arms logical,shared
```

上例假设已缓存 Cargo 依赖，且可从 Linux 访问两份 Windows CSV。对照结束后，临时 Cargo 构建目录 `$target` 由调用者管理。[复核脚本](compare_logical.py) 按生成规则重新计算预期摘要，检查轮次、工作量和校验标记。输出时间列为各组样本中位数，另外列出总耗时最小值与最大值。`publish_ms` 先逐行求首批与后续批次之和，再取中位数。平台间独立运行，同名轮次不能视作时间上交错的配对。不要将 SDK 结果并入含命令执行、挂载和卸载的 LayerPair。

`layer_apply.py` 其余参数默认值为 `--parent` 用户主目录、`--rounds 4`、`--cycles 3`、`--files 10000`、`--dirty 1,10,100`，`dirty` 需互不重复且不超过 `files`。脚本清除继承的 `LAYERFS_*` 变量，设置私有 `LAYERFS_ROOT` 和 `LAYERFS_CALLER=bench`，并把 `release` 目录放在 `PATH` 前，CLI 调用均带 `--json`。

- 轮次顺序为外层 `round` 从 1 到 `rounds`，内层按 `--dirty` 给定顺序。每个组合独立分叉 `r{round}-d{dirty}`，驱动每次都从 `main` 的同一初始提交出发并核对分叉头等于种子提交，`main` 保持初始提交不变。
- 驱动每轮用 `file.apply` 写入前 `dirty` 个文件的全部内容，标签从 1 递增到 `cycles`，并断言提交变化、未保持不变且未合并。`branch_ms` 是 `branch.fork`，`first_edit_publish_ms` 是第一轮 `file.apply`，`next_edit_publish_ms` 是其余轮次之和，`total_ms` 从分叉前累计到末轮提交后，包含分叉和全部 `file.apply`。
- 父进程的 `verify_ms` 独立于 `total_ms`，从驱动返回后开始，包含 `project export`、分支头与 `main` 头核对、导出目录逐文件字节校验以及删除导出目录。校验要求导出条目恰为 `files` 个文件加 `ceil(files / 100)` 个目录，没有符号链接，目录名与每个文件字节完全匹配预期，并按与 FuFuReFS 相同的拼接方式计算 `content_sha256`。
- CSV 列为 `round,dirty,files,cycles,branch_ms,first_edit_publish_ms,next_edit_publish_ms,total_ms,verify_ms,content_sha256,head`，每行核验通过后才写出。共享种子的 home 初始化与导入耗时只打印到 stderr。正常结束时脚本删除私有 Store 并核对 `store list` 为空，临时目录随后整体清理，失败时会终止仍存活的驱动进程。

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
