# FuFuReFS 分代交付清单

2026 年 12 月 14 日更新。当前开发版的格式迁移、目录增量、预热、流式合并、后台分叉和实测边界见[后续提案验收](FuFuReFS-后续提案验收.md)。[使用指南](FuFuReFS-分代工作区.md)已更新至 Store v2。核心可单独引用，Store 依赖同版核心。

以下保留 2026 年 12 月 13 日首版 `e31ecff` 的交付记录与当时的测试范围，编号对应[开发前核对表](FuFuReFS-发展规划核对.md)。

## 首版非探索项

| 编号 | 工作区中的实现 | 验证范围或限制 |
|---|---|---|
| E1–E5 | [Planning](../benchmarks/Planning/README.md) 提供 USN、克隆、编译缓存、引用上限和备份展开工具 | 工程已编译，未执行新实验。无独立标准用户、真实大仓库、多级引用上限和备份软件的数据 |
| 1.1–1.4 | [代模型](../src/FuFuReFS.Store/Model.cs)、[只读文件和压缩清单](../src/FuFuReFS.Store/Revisions.cs)、[克隆清单收集](../src/FuFuReFS/ManifestSink.cs)，`ExportJsonLines` 可导出展开结果 | 已验证关闭后重开、历史代分叉、文件和链接。Windows 还原只应用只读、隐藏、系统和归档属性。ACL、备用数据流和硬链接拓扑不在范围内 |
| 1.5–1.7 | [分支指针](../src/FuFuReFS.Store/Publication.cs)、元数据、内容和文件身份三种同步比较，[自托管 CI](../.github/workflows/refs.yml) | 并发分支、过期期望值和同名替换通过。已本机验证根检查脚本。远端 CI 未触发，未做反复强杀 |
| 2.1–2.4 | [增量捕获](../src/FuFuReFS.Store/Capture.cs)与 `InspectChanges` 共用扫描逻辑。保留卷游标、文件身份索引、失效原因和溢出标记，定期写完整清单 | 已验证 ReFS 日志路径及 WSL 扫描回退。读取卷级日志、核对变动目录、冷启动重载及定期合并有额外成本。尚无大规模检查点延迟结论 |
| 2.5–2.6 | [工作区](../src/FuFuReFS.Store/Workspace.cs)支持三档策略、差异、保护性还原和销毁 | 普通差异隐藏 `SnapshotOnly`，完整比较显式传入 `includeSnapshotOnly: true`。本地写入者需要暂停 |
| 3.1–3.4 | 分支锁及期望代检查、[按路径三方规划和有序规则](../src/FuFuReFS.Store/Merge.cs)、外部内容合并回调、[跨轮次冲突监视](../src/FuFuReFS.Store/ConflictWatch.cs) | 已验证两侧分别修改、拒绝过期头、保留冲突、跨轮同路径预警。预警状态有上限，需用三方比较最终裁定 |
| 4.1–4.3 | [共享依赖](../src/FuFuReFS.Store/SharedDependencies.cs)、[预热池](../src/FuFuReFS.Store/WarmPool.cs)、按树探测卷和线程复用缓冲区 | 已实测 junction 与预热目录接管、销毁。共享只读源仍需可信，工具链兼容性与单文件成本没有本版实测 |
| 5.1–5.2 | 构建产物与源码同代保存，`RefreshFrom` 在更新前保存现场并保留本地冲突 | 已验证策略、文件还原和冲突保护。还原缓存字节不能保证编译器命中缓存 |
| 5.3–5.5 | [可达性回收和备份清单](../src/FuFuReFS.Store/Retention.cs)、[按代轮换](../src/FuFuReFS.Store/Rotation.cs) | 已验证固定代、租约、去重清单及低阈值轮换。回收按整代执行，仍有文件被引用的旧代可能保留额外字节。无上传或同步服务 |
| 6.1–6.3 | [统一后端](../src/FuFuReFS.Store/Backend.cs)、消费端 Git worktree 适配器和[使用技能](skills/fufurefs-workspace/SKILL.md) | 三种后端已验证保存、发布、过期拒绝、还原、撤销和销毁。Git 依赖仅在 FuFuCode |

4.4 VHDX 与 6.4 Chrix 按要求跳过。故障注入和耐久工具见 [StoreChecks](../benchmarks/StoreChecks/README.md)，只验证了构建。保留原有独立 `ContentStore` 的兼容接口。历史 LayerFS 对比见[原始测量报告](FuFuReFS-开发现状.md)，原基线重建补丁经 14 份源码 SHA-256 校验。

## 首版本机验证

Release 解决方案与两个实验工程均以警告视为错误编译。下表为各次运行的 PASS 行数，含不同环境对相同逻辑的复测。Windows 使用 .NET 8，WSL 用已安装的 .NET 10.0.15 运行 net8.0 测试程序集。

| 测试入口 | Windows 临时目录 | R 盘 ReFS | WSL2 Ubuntu |
|---|---:|---:|---:|
| FuFuReFS.Tests | 57 | 94 | 57 |
| FuFuReFS.Store.Tests | 112 | 119 | 110 |

FuFuCode 默认和开发版分别通过 Daemon 构建及 `05`、`08`、`output`、`concurrency` 共 182 个既有断言。开发版 `FuFuCode.Store.Tests` 另有 25 个通过项。完整 UI 和长期会话切换未做端到端验收。测试期间未改动卷配置。

## FuFuCode 首版接入

FuFuCode 的常规构建使用 `vendor/FuFuReFS.lock.json` 固定的源码。接入分支通过 `scripts/sync-fufurefs.ps1` 同步核心和 Store 两个程序集。原有 `7a90e3c` 依赖仅包含核心。要直接调试相邻的源码仓库，可在 FuFuCode 根目录运行以下命令。

```powershell
$checkout = (Resolve-Path ../FuFuReFS).Path
dotnet build src/FuFuCode.Daemon -c Release "-p:FuFuReFSCheckout=$checkout"
```

`FUFUCODE_CHECKPOINT_BACKEND` 或 `.fumo/workspace.json` 的 `history` 可选 `shadow-git`、`dual` 和 `refs`。`checkpointBackend` 也是可用键。默认影子 Git。`dual` 用 Git 执行还原和差异，额外保存分代副本并比较内容，Git 忽略规则、换行转换与构建产物策略可能造成差异。已有会话保持原 ID 格式。`refs` 使用数据根下的 `workspace-history-refs`，仅同一 ReFS 卷可共享簇。默认排除 `.git` 及声明的共享路径，`bin`、`obj`、`target`、`node_modules` 进入只快照策略，未解析 `.gitignore`。选择前请核对可能被保存的本地文件和项目体量上限。

分代会话可按历史代分叉到新受管目录，无 Git 元数据。分叉到已有项目与生成 Git 补丁仍用原 Git 路径。Git 后端写入来源仓库的受管工作树登记和 `refs/fumo` 引用，不移动用户分支。会话历史默认固定检查点，释放视图不会自动删除这些内容。删除保留数据前须确认没有会话或子会话还会使用它们。
