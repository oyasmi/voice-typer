# 功能设计规格（Specs）

这里按时间顺序保存 VoiceTyper（macOS + Windows）跨平台演进的功能规格、实施计划与评审追踪。终端用户指南见 [macOS 用户文档](../../macos/docs/README.md) 与 [Windows 用户文档](../../windows/docs/README.md)；已被取代的历史修订稿见 [历史规格归档](archive/README.md)。

## 规格索引

| 编号 | 规格 | 版本 / 日期 | 平台范围 | 状态与说明 |
| --- | --- | --- | --- | --- |
| `001` | [R8 用户体验打磨](./001-ux-r8/design.md) | 3.5.2 · 2026-10-17 | 双端（源起 macOS，`R8-F2` 共享夹具） | 核心批次已实施（`R8-A`–`R8-F`）；`R8-F1` 自定义词汇已被 `002` 取代；`R8-F2` 约束 `text_format_cases.json` |
| `002` | [自定义词汇与 CTC 热词偏置](./002-vocabulary/design.md) | 3.6.0 · 2026-10-22 | macOS + Windows | 已实施（`VOC-1`–`VOC-11`）；约束 `vocabulary_cases.json` 与 `ctc_hotword_cases.json`；四档识别偏向参数待真实录音校准 |
| `003` | [局部声学低置信度备选（`<asr_hints>`）与校对诊断记录](./003-asr-hints/design.md) | 3.6.3 · 2026-11-28 | macOS + Windows | 已实施（`HINT-0`–`HINT-8`）并附 [校对效果诊断记录规格](./003-asr-hints/trace-log.md)（`TRACE-1`–`TRACE-6`）；约束 `asr_hints_cases.json`；真实口述离线评测与调参待完成 |
| `004` | [桌面 HUD 视觉与动效重设计](./004-hud-redesign/design.md) | 3.6.5 · 2026-11-30 | macOS + Windows | 已合并为单份跨平台规格（macOS `HUD-1`–`HUD-10` / Windows Fluent `WHUD-1`–`WHUD-8`）；双端代码与自动化测试落地，待真机肉眼观感核验 |
| `005` | [「听写 · 改写 · 回复」权威规格（Assist Mode）](./005-assist-mode/design.md) | 3.6.8 · 2026-12-10 | macOS + Windows | 全仓唯一权威规格（`AS-1`–`AS-8`、`AS-D1`–`AS-D29`、`INV-1`–`INV-6`），附 [实施计划](./005-assist-mode/plan.md) 与 [评审追踪](./005-assist-mode/review.md)；约束 `assist_cases.json`；已实施，双端真机验收待执行（历史修订与早期计划见 [归档](archive/README.md)） |

> 下一个新建规格编号从 **`006`** 开始，按时间顺序递增，编号永不复用。

## 如何判断当前行为

遇到描述冲突时，按以下顺序判断：

1. 当前源码与自动化测试（含共享夹具 `macos/Tests/VoiceTyperTests/Fixtures/`）
2. 现行权威 Spec（本目录）与用户文档（`macos/docs/`、`windows/docs/`、`README.md`）
3. 平台架构总账（`macos/DESIGN.md`、`windows/DESIGN.md`）
4. 历史归档（`archive/`）与评审记录（`../reviews/`）

## 维护规则

- **何时开新 Spec**：凡涉及双端同步功能、新增用户可见交互、修改配置 schema / Prompt 协议 / 共享夹具，或重大架构取舍，先在 `dev-docs/specs/NNN-kebab-slug/` 新建目录；局部单点修复无需开 spec。
- **跨平台合一**：不再按 macOS / Windows 分别新建独立 spec；双端共同契约写在同一份 `design.md` 中，平台特有差异用小节对照说明。
- **目录约定**：`design.md`（必需：背景、已定决策、不变量红线、详细规格、证据口径 `S/C/E/V`）、`plan.md`（按需）、`review.md`（按需）、`acceptance.md`（按需）或专项附加文件（如 `trace-log.md`）。
- **收口回写**：实施完成后更新本表状态，在 `macos/DESIGN.md` / `windows/DESIGN.md` 中只回写简明实施结论与验证证据（不再抄入长篇设计全文），并同步更新用户文档与 `CHANGELOG.md`。
- **归档不删**：已被新设计完全取代的 spec 或早期阶段计划移入 `archive/NNN-slug/` 并更新 `archive/README.md`，保留历史且不复用编号，不把归档内容当作现行待办继续实施。
- **受众隔离**：不从 spec 直接充当用户指南；面向用户的新功能路径必须落入 `macos/docs/`、`windows/docs/` 与 `README.md`。
