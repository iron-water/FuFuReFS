# 小文件 Pack 独立实验

在仓库根目录执行，最后一个参数须为新的输出目录。仅使用本地 .NET 11 SDK 和 R 盘 ReFS，临时树在 finally 中删除。

```powershell
dotnet build benchmarks/SmallFilePack -c Release --artifacts-path artifacts/pack05/build -p:NuGetAudit=false
dotnet artifacts/pack05/build/bin/SmallFilePack/release/SmallFilePack.dll artifacts/pack05/round2
```

单进程、单线程，先用边界数据预热三个布局，不清系统缓存。固定种子 505，128 个平铺文件，按编号从 32 到 921 字节，输入摘要按编号拼接内容取 SHA-256。JSON 索引按编号保存偏移、长度和 SHA-256。loose 每文件单独刷盘，tight 顺序追加，aligned 逐文件补零至卷簇边界，两个 Pack 都在包末刷盘。三者均另刷索引。完整物化逐文件校验源、创建并刷盘，计时后与内存预期逐字节比较。

T5 模拟从空目录建树、导入和删除，FR1 读取编号 42，分别重开索引和复用索引，均含内容验证。没有运行外部命令、生产 Store、冷进程或 LayerFS 对照。回收保留偶数编号和前 64 个编号的并集，散文件删除失效对象并重写索引，Pack 重写存活内容和索引。gc_written 仅统计应用写入字节，含填充，不含文件系统元数据。备份在原库删除后独立物化。未覆盖崩溃恢复或并发修改。

边界样本独立于计时输入，覆盖空文件、簇长减一、加一及双簇，验证整簇克隆、尾部复制、禁用克隆全量复制、非法切片及内容篡改。clone_error 记录最后的非零系统错误，未注入设备故障。

本次有效记录为 artifacts/pack05/round1/raw.csv 和同目录索引，环境见 round1.log。基线 HEAD f27ea7288365990f4451fca8b80b67b5eb8c1780。sample 目录是早期探测，空间字段取到了逻辑长度，排除。round1 的 allocated 字段为逐文件 FILE_STANDARD_INFO.AllocationSize 求和，含库索引，不计目录元数据。散文件回收后报告 51072 字节，非 4096 的整数倍，物理占用仍需交叉验证。单轮仅用于定位开销。

## 2026-12-15 万文件单轮

[原始表](results/2026-12-15/raw.csv)和[分配量分组](results/2026-12-15/allocation.csv)与 artifacts/pack05/formal1 下的 CSV 逐字节相同。上文 128 文件结果只适用于小样本模式。使用同一 Release 构建，HEAD f27ea7288365990f4451fca8b80b67b5eb8c1780，.NET 8.0.34，Python 3.15.3，R 盘 ReFS 3.14，4096 字节簇。单进程依次测 tight、loose、aligned，各一次，先预热边界样本，不清系统缓存。复现时从仓库根目录指定新输出目录及本机 LayerPair 计划。

```powershell
dotnet artifacts/pack05/build/bin/SmallFilePack/release/SmallFilePack.dll artifacts/pack05/formal2 artifacts/pair05/exchange/plan.json
```

- tiny10k 复用 `benchmarks/LayerPair/native.py` 的 SHAKE-256 规则、路径和固定时间，10000 × 1024 字节。生成一次，共用输入。按 LayerPair 的路径及内容摘要验证原树和完整物化树。`read42_*` 读固定编号 42，进程已热，未执行正式 FR1。
- T5 从空目录开始，`formal.py` 核对固定计划命令摘要后执行原 Python 载荷。100 个目录、10000 个文件、20430754 字节。`t5_exec_ms` 包括 Python 包装进程、计划解析和子进程，无 Bash。提交扫描固定路径并按编号保存，关闭删除工作树，重开后按固定路径和内容重算目录树摘要。两组均对照 LayerPair 固定摘要。未执行生产 Store 或同期 LayerFS。单轮受布局顺序、刷盘和缓存影响。
- 回收只测 tiny10k，一份引用保留前 5000 个编号，另一份保留偶数编号，合计 7500 个。重开校验所有存活内容和文件数。`gc_written` 是应用写入量。`gc_allocation_delta` 为回收前后逐文件 `FILE_STANDARD_INFO.AllocationSize` 合计之差，含索引。分组表中每个 1024 字节散文件均报告 1024 字节，不能乘以簇大小估算。该口径不含目录及卷级元数据，也无法确定共享块、延迟释放或设备实际写入，不能据此归因物理释放量。万文件轮次未重复小样本的备份及边界测试。
