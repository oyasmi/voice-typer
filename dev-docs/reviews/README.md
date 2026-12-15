# 代码评审与复盘

这里集中保存跨批次代码评审沉淀的未完成遗留项、已否决方案与验证口径。具体功能设计见 [Specs](../specs/README.md)，真机验收步骤见 [Verification](../verification/README.md)。

## 评审索引

| 文档 | 适用范围 | 适合回查的问题 |
| --- | --- | --- |
| [3.7.0 常驻稳定性与响应性能审查](./desktop-stability-performance.md) | macOS 与 Windows | 麦克风释放与断流恢复、预览漏句、耗时口径、空闲消耗、内存分配、职责拆分与长跑验收 |
| [3.7.0 共享热键与选区任务审查](./assist-3.7.0.md) | macOS 与 Windows | 剪贴板与异常响应复现、选区和写回证据、口语误标压力测试、宿主验收与优化排序 |
| [桌面体验审查与迭代路线图](./desktop-experience-roadmap.md) | 双端，Windows 优先 | 共享热键意图判断、结果保护、录音反馈、预览性能、故障复验与分批验收 |
| [Windows 版评审遗留项、已否决方案与验证口径](./windows-review-history.md) | `windows/` | 修改 Windows 代码前必读：反查 `WR`/`VW`/`WT`/`W5`/`REVIEW_UX` 编号、核对仍开放的遗留项（如 `S-2`/`S-3`、真机测量项）、避开已否决方案（输入框检测回滚、`UpdateLayeredWindow`、`WrapLabel` 回写 `MaximumSize`、IL 裁剪等） |

> - 修改 `macos/` 代码前，请核对 [macos/DESIGN.md §3（已知不修限制）](../../macos/DESIGN.md#3-已知不修限制) 与 [§4（关键架构决策记录）](../../macos/DESIGN.md#4-关键架构决策记录)。
> - 「改写与回复」双端尚未立项的 5 条后续评估项已收拢至 [005-assist-mode/design.md §10](../specs/005-assist-mode/design.md#10-后续评估未立项观察项)。
