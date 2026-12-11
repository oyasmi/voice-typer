# 代码评审与复盘

这里按主题集中保存跨批次代码评审结论、未完成遗留项、已否决方案以及代码注释中的历史评审编号反查表。具体功能设计见 [Specs](../specs/README.md)，真机验收步骤见 [Verification](../verification/README.md)。

## 评审索引

| 文档 | 适用范围 | 适合回查的问题 |
| --- | --- | --- |
| [Windows 版评审历史、遗留项与方法论](./windows-review-history.md) | `windows/` | 修改 Windows 代码前必读：反查 `WR`/`VW`/`WT`/`W5`/`REVIEW_UX` 编号、核对待真机决策的 L1/L2 遗留项、避开已否决方案（如 `UpdateLayeredWindow`、WinForms IL 裁剪、密码框检测回滚） |
| [改写与回复双端评审追踪](../specs/005-assist-mode/review.md) | macOS + Windows | `005-assist-mode`（3.6.8）三档可编辑性置信度、意图分流、写前复核与后续待评估项 |

> 修改 `macos/` 代码前，请同步核对 [macos/DESIGN.md §11.1（已知不修限制）](../../macos/DESIGN.md#111-已知限制明确不修记录避免重复发现) 与 §12（决策记录）。
