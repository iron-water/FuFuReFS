# StoreScale

在同一台机器、同一卷上比较两版 Store。`--root` 指向已存在的目录。程序只在其中独占创建的随机子目录内读写，退出时清理该子目录。把 `benchmarks/StoreScale` 复制到 `01a3007` 的独立检出目录，即可在旧版使用同一套负载。

```powershell
dotnet run --project benchmarks/StoreScale -c Release -- --root R:\ --files 10000 --rounds 3
dotnet run --project benchmarks/StoreScale -c Release -- --root R:\ --files 100000 --rounds 3
```

每 100 个文件一个目录，文件内容固定，每个 1,024 字节。这个负载侧重小文件和目录操作。在 4 KiB 簇的 ReFS 上，单个样本不足一簇。不要用它推算大文件块克隆吞吐。

每轮用当前版本的默认配置新建仓库，逻辑分叉后只改一个文件。程序核对差异和全部文件的 SHA-256，检查冷分叉和复用目录的完整清单，等后台回收结束。核验失败时退出码为 1，参数错误为 2。

标准输出为逐轮 CSV 和各列中位数。`total_ms` 包含建库、分支、修改、比较、冷物化、热池准备与租用、前台销毁、后台排空及工作区清理。`wall_ms` 还包含独立核验 `verify_ms` 和断言。样本生成、轮前强制 GC 与轮后删除测试库另计，标准错误输出 `populate_ms` 和卷能力。程序不清系统缓存。

跨版本比较前，检查 `verified`、`diff_paths`、`content_sha256`、`reuse_hit` 和 `queued`。复用未命中时，`reuse_ms` 包括冷分叉。`reclaim_bytes` 统计逻辑字节，不能代表卷上实际释放的空间。
