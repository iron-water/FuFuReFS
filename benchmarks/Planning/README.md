# Planning 测量说明（Stage 0）

`benchmarks/Planning` 是 Stage 0 的一次性实验工具：每个实验只回答一个「ReFS 到底怎么做」的问题，输出 CSV 供人工比较，不做回归基准，也不设性能门限。

## 入口

```
Planning <experiment> [options]
```

- 无参数：打印用法到 stderr，返回 **2**。
- `help` / `-h` / `--help`：返回 **0**。
- 失败：stderr 打印 `FAILED: <message>`，返回 **1**；参数类异常只打一行，其他异常附堆栈。
- 选项一律 `--name value` 或 `--name=value`；未知选项由 `EnsureOnly` 拒绝，不会静默忽略。
- 强制 `CultureInfo.InvariantCulture`，CSV 小数点固定为 `.`，便于跨机器比对。

## 实验

| 实验 | 测量内容 |
| --- | --- |
| `e1-usn` | 20 个文件/目录操作的 USN reason 位与 `recordOrder`，附带可选 `--wait` 唤醒实验、独立 journal 读计时 |
| `e2-clone` | 真实仓库的克隆成本，并与 worktree、robocopy 对比 |
| `e3-buildcache` | 路径变化前 / 后的构建缓存行为 |
| `e4-refs` | 首次触及引用上限时的回退、二级克隆与轮换 |
| `e5-footprint` | 十份工作区副本在两个卷上的实际占用 |

各实验的选项由各自的 `EnsureOnly` 声明：共有 `--parent` 与 `--keep`；`e1-usn` 另有 `--read-target`、`--file-bytes`、`--wait`；`e2-clone` 另有 `--repo`、`--matrix`、`--git`、`--robocopy` 等；`e3-buildcache` 需要 `--source`、`--command`，可选 `--exclude`、`--hit-pattern`；`e4-refs` 可选 `--copies`、`--rotate-after`、`--continue-after-fallback`；`e5-footprint` 需要 `--source`、`--target`。未知选项会被拒绝。

- `e1-usn`：`--read-target N` 先在实验目录生成 N 个空文件，再计时一次独立 journal 读（默认 100000，`0` 跳过该段）；`--wait` 追加 4 行同步句柄唤醒实验（unprivileged / named × 写入 / 取消），取消路径期望 Win32 995。`recordOrder` 按 journal 顺序列出匹配记录的 reason，用于识别 rename、copy 等一次操作产生的多条记录。
- `e3-buildcache`：`--exclude` 只过滤首次 template 复制，后续克隆必须包含 `bin/obj/target` 等构建产物，才能反映真实缓存行为。
- 示例只用小样本，例如冒烟：`Planning e1-usn --parent <空目录> --read-target 0 --wait`。

## 目录与清理

- 每个实验在 `--parent` 下创建唯一目录 `ff-plan-<experiment>-<12 位 GUID>`，路径打印到 stderr（`Planning root: ...`）。
- 只在**完整跑完**时删除该目录；`--keep`、抛异常或清理失败都会保留并提示路径，便于事后取证。
- `e2-clone` 单次复制失败不中断：错误写入该行 `error` 列并在 stderr 提示，最终以 1 退出且保留计划根。
- 父目录本身永不删除。
- 使用说明声明：不修改 USN journal 或卷设置。

## 输出契约

- **stdout 只有 CSV**：一行表头 + 数据行；`double`/`float` 固定 3 位小数，`bool` 输出 `true`/`false`，含 `,` `"` 或换行的字段加引号转义。推荐 `> out.csv` 重定向。
- **stderr 是诊断**：实验根路径、保留/清理信息、外部命令日志路径等。
- **逐行看 `error` 列**：`e1-usn` 的每个操作、`e2-clone`/`e4-refs`/`e5-footprint` 的每次复制都带 `error`（`e3-buildcache` 的异常写在末列 `log`）；单行失败只记录并继续，不能只看退出码。

## 测量口径

- 耗时：`Stopwatch.GetElapsedTime` 墙钟毫秒；分配量：`GC.GetTotalAllocatedBytes(true)` 前后差值。二者都包含 GC、JIT、I/O 子系统与文件系统缓存的影响，属于「端到端」数字，不是 CPU 时间。
- 树统计（`Trees.Count`）：不进入 reparse point，遇到即按「文件」计数且不计字节；返回文件数 / 目录数 / 字节数。
- 抽样（`Trees.Sample`）：按序数排序后等间距取 `count` 个相对路径；`count<=0` 返回空集。
- 一致性比对：内容用长度 + SHA-256，元数据用长度 + `LastWriteTimeUtc`，各自返回**不匹配个数**；读失败也计为不匹配。
- 外部命令（`Commands.Run`）：Windows 经 `ComSpec`（默认 `cmd.exe`）以 `/d /s /c "<command>"` 执行、POSIX 经 `/bin/sh -c` 执行；超时则杀整个进程树并把退出码记为 `-1`；命令、工作目录、退出码、耗时与合并输出写入日志文件。

## 安全与使用边界

- 实验在新建的 `ff-plan-*` 目录内克隆真实仓库，并调用 Git、robocopy 或指定的构建命令。请选择专用目录和可信的构建输入。
- `Security.IsElevated()` 用 `advapi32!OpenProcessToken`（`TOKEN_QUERY`）+ `TokenElevation` 判断**当前进程令牌**是否提权；这是普通权限接口，非管理员也能调用，非 Windows 或调用失败恒为 `false`。它只反映本次进程权限，不能反推用户账户是否属于管理员组；入口也不会自动降权。`e1-usn` 在提权运行时会在 stderr 打 WARNING，说明「普通权限读取」这条要求未被覆盖；比较数字时须保持权限一致。
- `e4-refs` 会逼近引用上限并触发回退，属于故意触发边界条件，可能在该目录留下大量硬链接/稀疏文件，注意清理。
- 部分实验（`e3-buildcache`、`e5-footprint`）依赖具体卷布局与已有构建产物，跨机器数字不具可比性。

## 限制

- `e1-usn --parent <空目录> --read-target 0 --wait` 已在提权和非提权进程运行。普通接口和命名卷接口的结果分别见[后续提案验收](../../docs/FuFuReFS-后续提案验收.md)。
- 单次采样、无重复测量与置信区间，不适合引用为「性能结论」；仅用于同一台机器上的相对比较与方向判断。
- 结果对卷类型（ReFS 版本、块克隆/完整性流开关）、杀毒软件、后台负载、文件系统缓存非常敏感。
