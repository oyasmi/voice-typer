# 历史规格归档

`dev-docs/specs/archive/` 保存已被新规格合流吸收或完全取代的历史修订稿与早期阶段实施计划。原目录编号与主体内容保持可追溯，仅供回查背景与演进脉络。

> 归档文档可能包含已更名的配置键、已弃用的界面术语或早期行为假设。当前行为以现行代码、测试与 [现行 Spec 索引](../README.md) 为准，用户用法见 [macOS 用户文档](../../../macos/docs/README.md) 与 [Windows 用户文档](../../../windows/docs/README.md)。

## 归档索引

| 对应 Spec | 归档文件 | 归档原因与仍可参考内容 |
| --- | --- | --- |
| `005-assist-mode` | [modes-spec-3.6.8.md](./005-assist-mode/modes-spec-3.6.8.md) | 原 `macos/docs/ASSIST_MODES_SPEC.md`。全部权威条款（`AS-D20`–`AS-D29`、`INV-6`）已合流至 [005-assist-mode/design.md](../005-assist-mode/design.md)；保留设计推演过程及 §12.2 双端真机手工验收清单（已索引至 [真机验证中心](../../verification/README.md)） |
| `005-assist-mode` | [plan-phase1-3.md](./005-assist-mode/plan-phase1-3.md) | 原 `macos/docs/ASSIST_PLAN_3_6.md`。3.6.8 早期 Phase 1–3（原改写模式）实施计划归档；保留 Phase 4 双端 15 类应用跨生态真机验收矩阵 |

## 维护规则

- 过时或被合流的 spec 移入 `dev-docs/specs/archive/NNN-slug/`，不直接删除；编号永不复用。
- 移动后同步更新本索引及现行文档中的引用链接。
- 不把归档文档改写成当前手册，也不把归档里的历史计划当作待办继续实施。
