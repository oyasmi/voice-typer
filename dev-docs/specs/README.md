# 功能设计规格（Specs）

这里按时间顺序保存 VoiceTyper（macOS + Windows）跨平台演进的权威功能规格。终端用户指南见 [macOS 用户文档](../../macos/docs/README.md) 与 [Windows 用户文档](../../windows/docs/README.md)；双端真机验收清单见 [真机验证目录](../verification/README.md)。

## 规格索引

| 编号 | 规格 | 版本 / 日期 | 平台范围 | 状态与说明 |
| --- | --- | --- | --- | --- |
| `001` | [R8 用户体验规格（`R8-F2` 中英文自动加空格）](./001-ux-r8/design.md) | 3.5.2 · 2026-10-17 | macOS + Windows | 核心批次已实施；`R8-F1` 已被 `002` 取代；现行保留 `R8-F2` 权威规则与已定决策，约束 `text_format_cases.json` |
| `002` | [自定义词汇与 CTC 热词偏置](./002-vocabulary/design.md) | 3.6.0 · 2026-10-22 | macOS + Windows | 双端已实施（`VOC-1`–`VOC-11`）；约束 `vocabulary_cases.json` 与 `ctc_hotword_cases.json`；四档识别偏向参数待真实录音校准 |
| `003` | [局部声学低置信度备选（`<asr_hints>`）与校对诊断记录](./003-asr-hints/design.md) | 3.6.3 · 2026-11-28 | macOS + Windows | 双端已实施（`HINT-0`–`HINT-8`，现行 `τ = 1.15`）并附 [校对效果诊断记录规格](./003-asr-hints/trace-log.md)（`TRACE-1`–`TRACE-6`）；约束 `asr_hints_cases.json`；待真实录音离线评测与调参 |
| `004` | [桌面 HUD 视觉与动效重设计](./004-hud-redesign/design.md) | 3.6.5 · 2026-11-30 | macOS + Windows | 跨平台合一规格（macOS `HUD-1`–`HUD-9` / Windows Fluent `WHUD-1`–`WHUD-8`）；双端代码与自动化测试落地，待真机肉眼观感核验 |
| `005` | [「听写 · 改写 · 回复」权威规格（Assist Mode）](./005-assist-mode/design.md) | 3.6.8 · 2026-12-10 | macOS + Windows | 改写与回复基础规格，最终提交条件由 006 补充（`AS-1`–`AS-8`、`AS-D1`–`AS-D30`、`INV-1`–`INV-6`）；约束 `assist_cases.json`（136 条）；双端已实施，真机验收见 [verification/assist-mode.md](../verification/assist-mode.md) |
| `006` | [共享热键的中断、写回与结果保护](./006-safe-assist/design.md) | 未发布 | macOS + Windows | 双端已实施，补充 004 和 005。Windows 定向逻辑测试已通过，待原生验收 |
| `007` | [共享热键的意图评估与响应体验](./007-intent-and-responsiveness/design.md) | 未发布 | macOS + Windows | 新增 120 条合成任务、双端意图保护和耗时指标，优化 Windows 录音与显示。[实验结果和待验项](./007-intent-and-responsiveness/acceptance.md) |
| `008` | [选区任务可靠性与口语质量](./008-assist-reliability/design.md) | 3.7.2 · 2026-12-27 | macOS + Windows | 复制与提交保护、选区与口语判定、等待取消、卡片提示，以及占位符拆分/编辑动词/分隔线豁免/围栏代码/`<output>` 保护/`\u3000` 缩进/首部 `<think` 流式收敛已实施并更新 `assist_cases.json`，真实模型及原生宿主待验 |
| `009` | [开箱即用 AI 引导、配置减负、低延迟加固与零文本可观测性](./009-ux-speed-observability/design.md) | 3.7.3 · 2027-01-02 | macOS + Windows | `assist.enabled` 默认开启与 5 步引导 AI 配置、方案 A 服务商解耦、回环免 Key、`Esc` 统一作废、多屏光标防漂移、ORT/音频/嵌套热词/零 LOH 提速、推理模型兼容、零文本可观测性 2.0 与 CI 供应链加固 |

> 下一个新建规格编号从 **`010`** 开始，按时间顺序递增，编号永不复用。

## 如何判断当前行为

遇到描述冲突时，按以下顺序判断：

1. 当前源码与自动化测试（含共享夹具 `macos/Tests/VoiceTyperTests/Fixtures/`）
2. 现行权威 Spec（本目录）与用户文档（`macos/docs/`、`windows/docs/`、`README.md`）
3. 平台架构总账（`macos/DESIGN.md`、`windows/DESIGN.md`）
4. 评审记录（`../reviews/`）与历史 git 提交

## 维护规则

- **何时开新 Spec**：凡涉及双端同步功能、新增用户可见交互、修改配置 schema / Prompt 协议 / 共享夹具，或重大架构取舍，先在 `dev-docs/specs/NNN-kebab-slug/` 新建目录；局部单点修复无需开 spec。
- **跨平台合一**：双端共同契约写在同一份 `design.md` 中，平台特有差异用小节对照说明。
- **收口回写与清理**：实施完成后更新本表状态，将精炼结论回写 `macos/DESIGN.md` / `windows/DESIGN.md` 并同步用户文档与 `CHANGELOG.md`；已完工的过程性计划/评审草稿在抽离有效验收清单与未定评估项后直接清理（历史由 git 保留），保持规格目录干净自包含。
- **受众隔离**：不从 spec 直接充当用户指南；面向用户的新功能路径必须落入 `macos/docs/`、`windows/docs/` 与 `README.md`。
