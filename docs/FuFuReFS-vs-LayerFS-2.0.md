# FuFuReFS 与 LayerFS 2.0 的实现、实测与开发取舍

2026-12-12 · FuFuReFS `7a90e3c` · LayerFS `v2.0.0-1-ge581188f7` · 对照用户提供的《FuFuReFS 開發計劃.md》

## 结论

**LayerFS 在大量分支与增量保存的架构上更超前。FuFuReFS 的优势是交付 Windows 工具可以直接使用的独立目录。** 两者都复用数据，差别在于目录何时出现、谁记录变化。LayerFS 能复用整棵逻辑树，访问时才解析需要的部分。FuFuReFS 先创建全部目录项，之后应用直接访问 ReFS，无需常驻服务。

本机 10,000 个 1 KiB 文件的实验给出三个不同的选择。

- **已有基线，每次只读前 100 个文件**。LayerFS 分支、挂载并读完共 137 ms，FuFuReFS 整树克隆再读共 1,108 ms。如果预先知道只需要一个子目录，FuFuReFS 单独克隆这 100 个文件只花 33 ms，代价是其余路径尚不可见。
- **每次都读完整棵可写工作树**。FuFuReFS 创建并首读共 1,698 ms，LayerFS 挂载路线共 5,319 ms。若允许脱离挂载、只要普通 Linux 目录，LayerFS 从已有 Store 导出至 ext4 并读完仅 604 ms。这条路径上的后续写入不会自动进入原分支。
- **Windows 工作区可以复用**。改动目标中的一个文件之后，`SyncDirectory` 恢复镜像约 30 ms，远低于重建全树。同步仍会枚举两棵树，且存在时间戳相同造成的漏检。调用方要允许丢弃目标的独立修改。

建议保留通用库的边界。先补观测和同步正确性，再做可选择的物化、文件 ID 索引与变更追踪。跨树内容寻址由实际重复率决定。没有必要为了接近挂载时间引入常驻虚拟文件系统、分支历史或沙箱。

## 1. 两条实现路径

| 对照项 | FuFuReFS | LayerFS 2.0 的本机路径 |
| --- | --- | --- |
| 基线 | 现有目录，调用方保证克隆时内容稳定 | 导入到 ext4 上的 SQLite Store，扫描元数据、构造内容、建树，再建立初始 Layer 和主分支 |
| 建立可写副本 | 枚举每一项，建文件和目录，复制链接，符合同卷条件时克隆整簇 | `branch fork` 记录基线与头引用，`workspace mount --host` 接入 FUSE 并提供可写层。直接 Store 文件调用还可省去挂载 |
| 文件读取 | 普通 Windows 路径，库退出后仍可用 | Linux 内核缓存未命中时经 FUSE、VFS、daemon 访问 Overlay 与 Store。`project export` 可以另写出普通目录 |
| 写入与隔离 | 修改共享簇时由 ReFS 分配新簇。外部链接仍可访问树外内容 | 挂载写入被可写层记录。`--host` 以当前用户执行，沙箱是独立选项 |
| 保存或刷新 | `SyncDirectory` 用源覆盖目标，跳过相同长度和 mtime 的文件，删除多余项 | `workspace commit` 把工作区修改保存到分支，可处理分支前移。`unmount` 解除挂载，历史仍保留 |
| 共享范围 | 通过显式克隆建立的物理簇引用，可共享同一基线衍生出的副本 | 同一 Store 内不同项目、分支、版本可复用规范对象，另有分块、差量和压缩 |
| 链接与名称 | 重建 symlink 和 junction，重映射树内绝对链接，Windows 同步按忽略大小写比较。没有硬链接拓扑保证 | Linux 导入按设备与 inode 识别硬链接，符号链接目标按字节保留，目录名组件要求 UTF-8 且区分大小写 |
| 出错后的状态 | 克隆失败尽力清理自己建的目录。同步原地修改，失败后可能已更新一部分 | 构建候选对象和发布根分开，封存时有并发检查。进程中断与断电持久性是不同保证 |

### FuFuReFS 的成本落在何处

[ReFS.cs](../src/FuFuReFS/ReFS.cs#L91) 的两个队列按目录和文件块调度。目录优先，平坦大目录在条件满足时每 64 个文件切块。枚举时已取得大小、时间、稀疏属性等，不能把遍历成本直接折算成每个文件一次独立的 `stat`。默认并行度上限是 8。

[CopyFileWindows](../src/FuFuReFS/ReFS.cs#L447) 以 `max(簇大小, SmallFileBytes)` 为克隆起点。先设置目标长度，[CloneRanges](../src/FuFuReFS/Native.cs#L160) 每次最多请求 1 GiB 的完整簇，尾部逐字节写入。`Auto` 遇到包括 347 在内的可回退错误会清空已克隆范围后重拷该文件。非 Windows 走 [CopyFilePortable](../src/FuFuReFS/ReFS.cs#L579)，当前没有 Linux reflink。

因此整树创建至少随条目数增长，另有克隆范围数、物理复制字节、时间戳和链接开销。`ClonedBytes` 说明发出了多少成功的范围克隆，不能等同于最终节省的磁盘空间。1 KiB 文件在本机 4 KiB 簇上完全走复制，10,000 个 8 KiB 文件则全部走克隆。

[SyncDirectoryCore](../src/FuFuReFS/ReFS.cs#L328) 为每个目录建立目标项字典，再枚举源项并移除匹配键，最后删除剩余键。零改动时仍需遍历源和目标。普通文件的[快速判等](../src/FuFuReFS/ReFS.cs#L404)以及[链接重映射](../src/FuFuReFS/TreeLinks.cs#L240)是新增量路径必须明确继承或增强的语义。

### LayerFS 为什么能跳过未改动的部分

以下 Rust 路径均相对 WSL 的 `~/layerfs`，固定在 `e581188f7`。

| 证据位置 | 对设计判断的意义 |
| --- | --- |
| `engine/crates/layerfs-project/src/import/run.rs:264–323` 与 `src/store/live.rs:187–200` | 初次导入需读树并构造对象，三段 Save 组织批量工作。多次分叉才能摊薄这笔开销 |
| `engine/crates/layerfs-persistence/src/history/graph/branch.rs:516–594` | 检查所属项目、名称、来源、必要的祖先关系，再插入分支记录。无逐文件复制，也不保证任何情况下都恒定耗时 |
| `engine/crates/layerfs-daemon/src/workspace/fuse/attach.rs:38–202` 与 `engine/crates/layerfs-fuse/src/mount.rs:104–109` | 普通用户的主机挂载经 `fusermount3`。创建视图与遍历视图的成本可以分开 |
| `engine/crates/layerfs-overlay/src/namespace/inode.rs:418–466`、`src/generation/capture.rs:8–84` | 写入时记录 inode、名称绑定和数据。封存时固定当前代与修订号，切到下一代，后续按已封存的代读取修改 |
| `engine/crates/layerfs-store-service/src/workspace/commit/{captured.rs:70–90,run.rs:352–390}` | 封存后仍需构造、保存、发布。合并及部分目录项改写还可能需要额外比较 |
| `core/crates/layerfs-content/src/filesystem/tree/pages/merge.rs:295–330` | 按排序后的变更键判断是否进入子页。没有命中的子树直接引用原 ID，连该子页也可不读 |
| `core/crates/layerfs-content/src/{object/id.rs:13–35,policy.rs:13–21,file/cdc.rs:13–17,file/edit/apply.rs:181–259}` | 对规范化对象加域分隔后计算 BLAKE3。默认从 128 KiB 开始分块，内容定义分块的最小、目标、最大值为 8、16、32 KiB。已有分块文件的局部编辑可复用保留区间 |
| `engine/crates/layerfs-persistence/sql/sqlite/schema/metadata.sql:12–19` 与 `core/crates/layerfs-storage/src/save/publish/register.rs:301–332` | 对象定位以 Store 内的对象 ID 为键。逻辑复用量、新增唯一对象、实际写入和最终磁盘占用需分别统计 |

**最有价值的设计是让未变化的子树无需打开。** 这依赖可追踪的写入、可复用的树身份和明确的发布边界。拍两份路径列表然后全量比较，仍要访问所有记录。接入 USN 也不会自动赋予普通目录事务快照语义。

### 对原七份报告的核对

本地参考报告 00（索引）、01（平台）和 02（主机）确定本机运行边界。03（Docker）和 05（沙箱）说明了可选运行成本。本次基准只走 Linux `--host`，未启动 Docker 工作机或 namespaces 沙箱。

报告 04（挂载及护栏）与报告 06（导入）第 4 节第 9 点对 Store 能否放在 9p 上的描述冲突。以实际打开 Store 时的 `engine/crates/layerfs-store-service/src/store/kernel_guard.rs:36–107` 为准。它检查当前用户拥有的真实目录、组和其他用户无访问位，再限制 Linux 文件系统为 ext4、XFS 或 Btrfs。通过 `/mnt/c` 读取导入源与把 SQLite Store 放在那里是两个条件。不要把某台机器上的 `0777`、跨系统链接呈现或访问拒绝推广到所有 WSL 配置。

## 2. 本机实测

除注明外均为毫秒。每种树先跑第 0 轮，再取第 1 至 5 轮中位数。累计时间按每轮先相加再取中位数。原始数据见 [Windows ReFS](../benchmarks/WorkspaceComparison/results/refs.csv) 和 [WSL2 LayerFS](../benchmarks/WorkspaceComparison/results/layerfs.csv)。

### 从已有基线到读完指定内容

FuFuReFS 从 `CloneDirectory` 开始。LayerFS 从 `branch fork` 加 `workspace mount --host` 开始。两者此时都能通过各自系统的普通文件 API 看到完整目录树。下表的读取列已包含准备时间，不含导入、写入、提交和回收。

| 文件数 × 大小 | 路径 | 可开始使用 | 读完首个 | 读完前 100 个 | 读完全部 | 读完全部的五轮范围 |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 1,000 × 1 KiB | FuFuReFS | 116.9 | 117.1 | 122.9 | 173.4 | 161–186 |
| 同上 | LayerFS | 80.2 | 81.1 | 129.7 | 544.2 | 498–1,098 |
| 10,000 × 1 KiB | FuFuReFS | 1,095.9 | 1,096.2 | 1,107.6 | 1,698.5 | 1,545–1,891 |
| 同上 | LayerFS | 80.3 | 81.6 | 137.0 | 5,318.9 | 4,820–5,571 |
| 10,000 × 8 KiB | FuFuReFS | 1,505.8 | 1,506.4 | 1,552.0 | 6,444.6 | 5,561–6,795 |
| 同上 | LayerFS | 82.3 | 83.5 | 131.4 | 5,363.1 | 4,823–14,460 |
| 16 × 4 MiB | FuFuReFS | 22.5 | 31.7 | — | 135.4 | 104–162 |
| 同上 | LayerFS | 74.1 | 102.6 | — | 474.7 | 449–526 |

**读多少会改变结论。** 在 10,000 × 1 KiB 上，整树准备耗时相差 13.6 倍。读完前 100 个仍相差 8.1 倍，LayerFS 较快。读完所有内容时 FuFuReFS 较快，耗时约为挂载路径的 32%。在 8 KiB 组，LayerFS 的全读中位数较低，但区间交叠且有一轮达到 14.46 秒，不宜据此宣布稳定胜出。

### 首次使用、普通目录与物理拷贝

| 树 | LayerFS 导入一次 | LayerFS 导出到 ext4 | 导出并读完 | FuFuReFS `PhysicalCopy` | 物理复制并读完 | FuFuReFS `Auto` 克隆字节 / 复制字节 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 × 1 KiB | 152.5 | 69.1 | 87.1 | 120.2 | 189.4 | 0 / 1,024,000 |
| 10,000 × 1 KiB | 1,190.6 | 527.5 | 604.3 | 1,085.1 | 1,649.4 | 0 / 10,240,000 |
| 10,000 × 8 KiB | 1,123.4 | 879.9 | 984.9 | 1,431.9 | 2,146.1 | 81,920,000 / 0 |
| 16 × 4 MiB | 591.3 | 257.4 | 275.0 | 249.9 | 342.3 | 67,108,864 / 0 |

- 导入每组只做一次。以 10,000 × 1 KiB 为例，单次导入就用 1.19 秒，超过这一组 FuFuReFS 创建完整目录的中位时间。已有 Store 的重复启动收益不能套用到只用一次的输入目录。
- 导出会写出新的普通文件。导出与 `CloneDirectory` 的交付形式更接近，仍有 Linux ext4 和 Windows ReFS、CLI 和进程内调用的差别。导出不包括后续再导入修改的费用。
- 在 16 个 4 MiB 文件上，ReFS 块克隆准备仅 22.5 ms，物理复制为 249.9 ms。同卷大文件是最能发挥当前设计的样本。
- 在 10,000 × 8 KiB 上，`Auto` 虽然共享全部数据范围，首轮逐个读取仍很慢。物理复制加首读的中位数较低，五轮却跨越 1.57 至 8.01 秒。固定执行顺序、缓存、后台扫描与卷状态均可能影响结果。应交替执行两种模式，测克隆加首次消费与磁盘增量，再决定 `SmallFileBytes`，本次不改默认值。

### 已创建工作树的读写、同步与提交

下表中每格为 **FuFuReFS / LayerFS**，阶段单独计时。首次读取包含逐文件打开、校验全部字节与长度、关闭。第二遍重复同样操作。批量改写在不同位置选取最多 100 个文件，各覆盖开头的一个字节并关闭，无显式 `fsync`。

| 树 | 仅首遍全读 | 仅第二遍全读 | 仅批量改写 | 改 1 个后同步 / 提交 | 批量后同步 / 提交 | 删除 / 卸载 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 × 1 KiB | 55.0 / 471.2 | 51.4 / 166.8 | 6.7 / 32.8 | 15.2 / 28.8 | 24.1 / 43.5 | 28.8 / 40.3 |
| 10,000 × 1 KiB | 602.5 / 5,238.4 | 536.4 / 1,313.9 | 8.5 / 30.7 | 30.5 / 21.6 | 23.5 / 72.4 | 271.7 / 46.0 |
| 10,000 × 8 KiB | 4,827.0 / 5,274.5 | 664.4 / 1,640.8 | 9.7 / 35.8 | 30.7 / 34.7 | 36.0 / 91.7 | 336.5 / 66.4 |
| 16 × 4 MiB | 116.8 / 402.0 | 68.5 / 25.5 | 3.9 / 5.3 | 5.2 / 20.2 | 60.6 / 28.7 | 1.3 / 32.1 |

后面三列要按动作分别解读。FuFuReFS 把目标改动丢弃并恢复源版本，LayerFS 将改动保存到独立分支。删除目录释放名字，卸载工作区仍然保留分支和 Store。不能把这些列作为等价的保存或存储回收效率排名。大文件第二遍读在 LayerFS 上更快，也说明「Windows 原生一定更快」缺少依据。

FuFuReFS 零改动同步按上述四组分别为 15.2、24.4、30.8、6.1 ms。10,000 × 1 KiB 的单文件恢复时间高于 100 文件恢复时间，范围分别为 15.6–31.4 和 20.8–38.0 ms。五轮不足以分离调度与枚举噪声，不能推导出多改文件会更快。

## 3. 如何理解开发计划引用的上游数据

LayerFS 官方 Benchmarks 的 2.0 数据来自 `c85cef5569`，测试仓库 `layerfs-benchmark` 为 `adfa4f402`。运行在 x86_64 WSL2 的内置 Docker 机器上，每行一个样本，未控制缓存。本机测的是 `e581188f7` 的 `--host`，不能把两套数字合并统计。

| 原始基准与案例 | 可以说明什么 | 对开发计划的影响 |
| --- | --- | --- |
| `fs-workspace-lifecycle`，SQLite，B2 | 项目已有 1,000 个分支时，挂载一个工作区 51.1 ms，执行、提交、卸载合计后为 135.3 ms。准备这组项目和分支的 38.5 秒在计时外 | 横轴是分支数。F1 需另测随文件数增长的完整物化、首读及回收。该数值不能用作 `CloneDirectory` 的直接验收线 |
| `fs-workspace-one-shot`，SQLite，T4/T5/T6 | 固定追加 10 个文件，树从 1,000 增到 100,000，提交从 8.8 增到 21.1 ms。新建 10,000 个小文件的完整周期约 4.64 秒。删除 100,000 个文件约 29.56 秒 | 小范围编辑能避开大量工作。大量新建、删除和大目录重排仍然昂贵，无法承诺提交永远等于常量时间 |
| `fs-storage`，SQLite，M09-1p / M09-10p | 同一份约 498.5 MB 的 `node_modules` 导入同一 Store，1 个项目约 164.30 MB，10 个约 165.56 MB。相对于十份原始整文件 4.98 GB，约 30.1 倍，含对象复用和压缩 | 这是特意构造的高重复负载。它没有比较十份独立依赖树或十个 ReFS 克隆。B1 也不应把 30.1 倍作为文件级去重的预期 |

上游出处可从 WSL 仓库 `README.md:161–166` 及 `docs/post/2.0.0/3-benchmarks-en.md` 的 Sources 进入。Windows 部分对照 Microsoft Learn 的 *Block cloning on ReFS*、*USN_RECORD_V3 structure (winioctl.h)* 及本机 SDK `10.0.26100.0` 的 `winioctl.h`。具体系统支持和权限按实机结果判断。

## 4. 开发计划中影响实现的四个发现

### F2 与 B2 需要一起设计

普通权限、Windows 11 build 26300、`R:\` ReFS Dev Drive、已有 32 MiB USN 日志。通过卷根目录句柄请求 `FILE_READ_ATTRIBUTES` 和 `FILE_FLAG_BACKUP_SEMANTICS`。未创建、调整或清空系统日志。用 [RefsChecks.cs](../benchmarks/WorkspaceComparison/RefsChecks.cs) 在实验目录内覆盖一个字节、跨目录移动、删除。

- `FSCTL_QUERY_USN_JOURNAL` 成功。`FSCTL_READ_USN_JOURNAL` 返回 Win32 错误 5。
- `FSCTL_READ_UNPRIVILEGED_USN_JOURNAL` 匹配了 6 条属于测试文件的 V3 记录，文件 ID 为 128 位。旧名事件指向源父目录 ID，新名和删除事件指向目标父目录 ID。**这 6 条记录的 `FileNameLength` 全为 0**。该结论只覆盖本机、这一权限和打开方式，不能假设所有系统都会返回名称或都会隐藏名称。
- 只记游标无法直接恢复路径。保留最小索引即可开始验证收益，暂时无需完整的内容寻址存储。先让调用方提供可信变更集或让 USN 产生候选，再由同一套镜像逻辑应用。

建议把最小实现拆为五步。

1. **建索引。** 记录卷身份、日志 ID、根目录 ID、已确认的 USN 边界和文件 ID 到父目录及名称的映射。允许一个 ID 对应多个名字。源与每个副本独立建索引，克隆默认会生成新文件身份。用分段目录页或父子索引避免移动一个目录就重写整棵路径表。
2. **限定观察窗口。** 初次扫描前取得起点，扫描完成后补读期间记录。后续只消费到本次固定的上界，保留期间新变化供下一轮处理。沿用源稳定、目标独占的约定。观察到无法判定的并发变化时重试或重新核对，不能把游标当成原子快照。
3. **找出需要核对的范围。** 同时考虑源和目标的变更，否则一次只在副本内写入、新建或删除就会漏掉。对已知文件 ID 的内容改写强制刷新或验内容。遇到缺名的新建、删除、跨目录移动，重扫涉及的已知父目录，必要时扩到子树。新移入目录必须发现其原有后代。对重解析点沿用不跟随规则。
4. **成功后发布。** 同步完整成功后再保存新索引与游标。目标独占期间可以核销库自己引起的事件，源期间的新变化仍需保留。取消、崩溃、日志回绕或重建、卷或根身份变化、无法定位、记录版本不支持、权限不足时，重新核对并报告原因。无法保证来源完整时，保留全量路径。
5. **验收可观测的成本。** 统计读到的整卷日志记录数、实际重扫的条目数、重写字节和退回原因。成本近似由这三类工作相加。单个超宽目录、卷上大量无关写入、大子树移入都可能使收益消失。原计划无条件的 `O(改动数)` 应改成在指定负载下避免全树枚举，并和可信的全量结果逐项核对。

### 全量枚举也有正确性边界

实测把目标 `AAA` 改成 `BBB`，恢复源文件的 mtime，再调用 `SyncDirectory`，返回 `Files=0`、`UnchangedFiles=1`，目标仍为 `BBB`。这符合当前快速比较规则。如果 F2 只把候选传给同一条大小与时间戳判等分支，可靠的变化信号仍会被漏掉。建议保留现有快速模式，已确认改写的候选绕过快速跳过，另提供显式的内容校验模式。对外承诺逐字节一致时，日志失效后也必须使用内容校验或重建。`PreserveTimestamps=false` 同样需要单列测试。

### F4 的单位是物理区域的当前引用

微软给出的上限是 **8,175 个文件区域映射同一物理区域**，包含源自身。现有 [配额测试](../tests/FuFuReFS.Tests/Program.cs#L147) 让 10,000 个副本同时存活，实测 1,826 次 347 回退，严格模式正确报错并清理。该样本满足 `10,000 − 1,826 + 1 = 8,175`。开发计划多处的 8,176 应修订。

文件各范围是否共享会随覆盖、删除、其他克隆与并发变化。按源累计的历史调用次数只适合作预警。建议保留 `Auto`，先按热点文件或 blob 统计 347 和额外复制字节。需要轮换时，单个写入者用 `PhysicalCopy` 生成同卷临时副本，校验后重命名发布并切换来源。失败时保留上一份可用源，启动时回收自己的未发布临时文件。验收要看回退次数、额外物理字节和恢复正确性。现版本已经能完成 10,000 次克隆，单看成功次数无法证明改善。

### B4 需要分清防误写与不可变对象

实测给文件标只读后，`ReFS.DeleteDirectory` 仍成功删除了整棵测试树。这与 [Native.cs](../src/FuFuReFS/Native.cs#L187) 主动忽略只读属性的删除路径一致。只读属性不能满足「写、删、改名均失败」。建议先让库拥有的基线遵循只追加、临时写入、校验后发布、只读打开的约定。若需要阻止其他进程修改，还要单独定义访问主体和父目录权限。通用库默认不改调用方 ACL。

## 5. 建议开发顺序

| 顺序 | 建议 | 第一项可验收的结果 |
| --- | --- | --- |
| 1 | **F5 与同步正确性**。保留现有报告构造和解构兼容，增加可选诊断。区分总耗时和各 worker 累计耗时，分开记录枚举量、创建数、克隆范围、尾部字节、347、失败与取消 | 零改动同步也能解释扫描量。并行阶段相加允许超过墙钟时间。已确认发生内容写入的文件能避开 mtime 误判 |
| 2 | **B3 提前，先支持明确子树和路径集合**。对包含目录做剪枝，沿用已有 `LinkMapping`。排除范围内的既有目标默认保留，补克隆前校验基线身份和冲突 | 本机两组 10,000 文件的树只克隆一个 100 文件目录分别花 33.1、63.7 ms。增加测试覆盖跨边界链接、重复补克隆及中途中止，确保不会向树外写入 |
| 3 | **最小 B2 加 F2**。先按文件 ID 和父 ID 定位候选，通用变更集接口与 Windows 采集逻辑分离。更大清单再采用稳定编码、分层哈希和只更新受影响的祖先页 | 仅修改目标、目录跨界移入移出、同名替换、日志失效和宽目录都有测试。可准确报告局部核对为何扩大或回退 |
| 4 | **F1 按完整任务优化**。按簇大小、目录形状、访问比例调整并行度与小文件阈值。优先测少量文件的工作线程启动和等待、建文件与设时间的成本 | 交替执行 `Auto`、`PhysicalCopy`、不同 `SmallFileBytes` 和并行度。记录物化、首读、后续写入和总空间，避免只优化创建阶段 |
| 5 | **F4、B4 和可选 B1**。先做热点轮换与不可变发布约定。B1 先支持同卷、整文件、内置 SHA-256，路径、时间、链接类型和目标写入清单。仅在重复率足够时启用 | 分别测同基线克隆、相同依赖树多次导入、不同项目自然重叠、局部修改的大文件。统计哈希时间、唯一内容、物化副本增量与回收后实际卷占用 |

B1 要特别留意小文件。存成单独的 1 KiB blob 后，在本机 4 KiB 簇上每份可写目录仍要复制那 1 KiB，且要创建各自的文件记录。整文件哈希也无法复用两个独立大文件中仅部分相同的内容。先用真实依赖树测量完整簇可复用比例，再决定是否研究分块。回收以已发布清单和使用中的物化任务为根，保护正在导入的对象，不能只靠易漂移的引用计数。

保留通用库定位意味着分支历史、合并、Docker、FUSE、网络和远程数据库均可留在调用方。若将来需要毫秒级创建很多候选，可以先生成共享清单的逻辑引用，在调用方确定要执行的范围后再物化。只有需要完整原生目录时才承担逐项创建费用。

## 6. 复现与限制

- Windows 11 `10.0.26300`，Core Ultra 7 255HX，20 个逻辑处理器，`R:\` 为 ReFS Dev Drive，4 KiB 簇，FuFuReFS 使用默认 8 个 worker。WSL2 Ubuntu 26.04，Linux `6.18.58.1-microsoft-standard-WSL2`，实验目录在用户主目录的 ext4。两端使用同一份 [Release 客户端](../benchmarks/WorkspaceComparison/Program.cs)，Windows 和 Linux 分别以 .NET 10.0.16 与 10.0.15 运行 `net8.0` 程序。
- 本机已有的 LayerFS 是 Debug。本次另从同一提交离线构建 Release CLI 和 daemon，使用独立 `LAYERFS_ROOT`、SQLite、非 root `--host`，未启用 `--writeback`。基准把空闲 daemon 退出时间设为 15 秒以便回收，未把等待、清理 Store 和 WSL 启动计入阶段。每条 LayerFS 命令的计时包括 Linux 子进程启动，FuFuReFS 直接进程内调用。计时区间不跨 `/mnt/c`。
- 预先生成每文件不同的确定性伪随机字节，每目录最多 100 个文件。读路径预先已知，单线程按顺序读并逐字节验证，未计入调用方遍历路径的成本。批量写按全树均匀取样。每轮使用新目标目录或从主分支分出新分支。`iteration=-1` 仅记录导入，`0` 是预热，`1..5` 才进入汇总。
- 没有强制清除页缓存、关闭防护软件、统一底层盘或控制其他负载。这里的「首读」指新副本或新挂载的第一次读取。未做大规模并发、掉电恢复、真实构建或 `node_modules` 空间对照，本机样本不代替计划中的 10 万、30 万文件和 20 轮正式基准。

在仓库根目录用 PowerShell 构建和检查。`--check-refs` 只查看已有日志中从测试起点开始的第一块 64 KiB，按测试文件 ID 匹配 V3 记录。它用于验证接口，未实现生产游标。

```powershell
dotnet build benchmarks/WorkspaceComparison -c Release -warnaserror
$driver = 'benchmarks/WorkspaceComparison/bin/Release/net8.0/WorkspaceComparison.dll'
dotnet --fx-version 10.0.16 $driver --check-refs R:\
dotnet --fx-version 10.0.16 $driver --refs R:\ > refs.csv
dotnet run --project tests/FuFuReFS.Tests -c Release -- --refs R:\ --quota
```

在 WSL 的 `~/layerfs` 执行下列命令。示例使用现有本地 Cargo 缓存和本次机器的仓库位置。`/tmp` 只放程序，数据目录选 ext4 上的 `$HOME`。另一个环境可按已安装的 .NET 补丁版本调整 `--fx-version`。

```bash
set -eu
cd ~/layerfs
out=$(mktemp -d)
cargo build --release --locked --offline --bin layerfs --bin layerfs-daemon --target-dir "$out"
mkdir -p "$out/bundle/linux-x86_64" "$out/driver"
cp "$out/release/layerfs-daemon" "$out/bundle/linux-x86_64/"
repo=/mnt/c/Projects/FuFuReFS
client="$repo/benchmarks/WorkspaceComparison/bin/Release/net8.0"
cp "$client"/*.dll "$client"/*.json "$out/driver/"
dotnet --fx-version 10.0.15 "$out/driver/WorkspaceComparison.dll" --layerfs "$HOME" "$out/release/layerfs" > "$out/layerfs.csv"
cp "$out/layerfs.csv" "$repo/layerfs.csv"
```

运行 `./benchmarks/WorkspaceComparison/Summarize.ps1` 可重算随附样本。重新测量后在 PowerShell 用 `./benchmarks/WorkspaceComparison/Summarize.ps1 -Results .` 读取根目录下新生成的两个 CSV。`startAll` 表示完整工作树准备加首读，`nativeAll` 对应物理复制或导出加首读。`next99` 在 16 文件组只包含余下 15 个。
