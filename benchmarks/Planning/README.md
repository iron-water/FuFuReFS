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
| `e1-usn` | 20 种操作的 USN reason 位，随后独立读一次 journal 交叉验证 |
| `e2-clone` | 真实仓库的克隆成本，并与 worktree、robocopy 对比 |
| `e3-buildcache` | 路径变化前 / 后的构建缓存行为 |
| `e4-refs` | 首次触及引用上限时的回退、二级克隆与轮换 |
| `e5-footprint` | 十份工作区副本在两个卷上的实际占用 |

各实验专属选项：`e2-clone` 额外接受 `--matrix`、`--git`、`--robocopy`；`e4-refs` 额外接受 `--continue-after-fallback`；全部实验都接受 `--parent` 与 `--keep`。

## 目录与清理

- 每个实验在 `--parent` 下创建唯一目录 `ff-plan-<experiment>-<12 位 GUID>`，路径打印到 stderr（`Planning root: ...`）。
- 只在**成功完成**时删除该目录；`--keep`、抛异常或清理失败都会保留并提示路径，便于事后取证。
- 父目录本身永不删除。
- 使用说明声明：不修改 USN journal 或卷设置。

## 输出契约

- **stdout 只有 CSV**：一行表头 + 数据行；`double`/`float` 固定 3 位小数，`bool` 输出 `true`/`false`，含 `,` `"` 或换行的字段加引号转义。推荐 `> out.csv` 重定向。
- **stderr 是诊断**：实验根路径、保留/清理信息、外部命令日志路径等。

## 测量口径

- 耗时：`Stopwatch.GetElapsedTime` 墙钟毫秒；分配量：`GC.GetTotalAllocatedBytes(true)` 前后差值。二者都包含 GC、JIT、I/O 子系统与文件系统缓存的影响，属于「端到端」数字，不是 CPU 时间。
- 树统计（`Trees.Count`）：不进入 reparse point，遇到即按「文件」计数且不计字节；返回文件数 / 目录数 / 字节数。
- 抽样（`Trees.Sample`）：按序数排序后等间距取 `count` 个相对路径；`count<=0` 返回空集。
- 一致性比对：内容用长度 + SHA-256，元数据用长度 + `LastWriteTimeUtc`，各自返回**不匹配个数**；读失败也计为不匹配。
- 外部命令（`Commands.Run`）：Windows 经 `cmd.exe /d /c`、POSIX 经 `/bin/sh -c` 执行；超时则杀整个进程树并把退出码记为 `-1`；命令、工作目录、退出码、耗时与合并输出写入日志文件。

## 安全与使用边界

- 只操作自己创建的 `ff-plan-*` 目录；但实验会**克隆真实仓库、调用 git/robocopy 等外部命令**，请在一趟性的卷或空闲目录上运行，不要指向生产数据。
- `Security.IsElevated()` 通过 `advapi32!OpenProcessToken` + `TokenElevation` 检测是否管理员（非 Windows 恒为 `false`）。入口不会自动降权：以管理员运行可能改变 ACL、缓存与去重行为，从而影响数字，比较时须保持权限一致。
- `e4-refs` 会逼近引用上限并触发回退，属于故意触发边界条件，可能在该目录留下大量硬链接/稀疏文件，注意清理。
- 部分实验（`e3-buildcache`、`e5-footprint`）依赖具体卷布局与已有构建产物，跨机器数字不具可比性。

## 限制

- 本说明由 `Program.cs` 的入口、选项与工具类推导，**未实际执行任何实验**；各项数值、清理行为与外部命令表现均**未验证**。
- 单次采样、无重复测量与置信区间，不适合引用为「性能结论」；仅用于同一台机器上的相对比较与方向判断。
- 结果对卷类型（ReFS 版本、块克隆/完整性流开关）、杀毒软件、后台负载、文件系统缓存非常敏感。
