# 第 9 步大文件对照

从仓库根目录用 PowerShell 7 运行。按 [LayerPair](../LayerPair/README.md) 准备固定计划和上游源码。脚本构建当前工作区的 .NET 11 项目，需要 Python、OpenSSL、Git Bash 和 R 盘 ReFS。卷信息和 USN 仅查询。每次使用独立临时树，退出时清理。下方历史样本的真实 Store 数据使用当时留存的第 4 步 Release 构建。

```powershell
pwsh -NoProfile -File benchmarks/LargeFileBlocks/run.ps1 -Plan "$raw/exchange/plan.json" -Generator "$suite/shared/src/generators.py"
```

`pair.jsonl` 是真实 Store 提交，包含分阶段计时。`blocks.csv` 是独立原型，按 1 和 100 MiB 各跑 E1–E5，两个模式共用同一次工作区克隆和编辑，交替先后顺序。`block_bytes=0` 整文件保存，65536 按 SHA-256 匹配原文件固定块。两者都扫描整个编辑后文件并保留整文件 SHA-256，固定块额外对相同字节计算块摘要。原文件索引单列 `seed_index_ms`。新增区间克隆到独立增量文件，重建按内存中的连续区间分别从原文件和增量文件克隆，随后核对内容和计划树摘要。`new_bytes` 为增量文件逻辑长度，`reused_bytes` 为引用原文件的长度，均不含索引和元数据，无法代表 ReFS 物理占用。`round_ms` 合计工作区、命令、捕获和重建，排除索引准备和验算。原型没有 Store 发布、持久化索引或卸载阶段，不能与 LayerPair 整轮时间直接比较。

## 本机一轮

原始记录位于 `artifacts/blocks05/`。`dde8de22636d43e0bc3984aff9d81db4/pair.jsonl` 的 10 行全部通过。独立程序初次解析小数预算失败，修正后仅补跑独立部分，`50660a1709034c3c83ab007f27c5edff/blocks.csv` 的 20 行树摘要与该轮逐行一致。各目录同时保留哈希和只读卷查询。R 盘 ReFS 3.14，4 KiB 簇，支持块克隆，实测可用。查询前后日志 ID 一致，起始 Next USN 仍在末次有效窗口内。最高记录版本 V3，无法取得 V4 修改范围或粒度，保留整文件路径。

100 MiB E1、E2、E5 提交分别为 558.77、387.48、392.47 ms。Scan 和 Save 各哈希一遍，累计哈希计时分别为 534.31、364.72、370.89 ms，Save 复制为 10.54、10.83、10.50 ms。差值集中在哈希阶段，单轮无法确定底层原因或解释历史 904.69 ms 的全部波动。

100 MiB E1、E2、E5 固定块分别新增 64、4、60 KiB 逻辑数据。E3、E4 因 4 KiB 插删错位都只复用前 50 MiB。可后续单独评估内容分块的对齐代价，本轮未引入 FastCDC。固定块在五项中四项整轮更慢，未证实稳定提速或物理节省。

[固定块与整文件的 20 行原始结果](results/2026-12-15/blocks.csv)保留两种规模的独立捕获和重建成本。
