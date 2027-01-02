# VoiceTyper · 开箱即用 AI 引导、配置减负、低延迟加固与零文本可观测性规格（macOS + Windows）

[← Spec 索引](../README.md) · [macOS 架构总账](../../../macos/DESIGN.md) · [Windows 架构总账](../../../windows/DESIGN.md) · [002 词汇规格](../002-vocabulary/design.md) · [005 改写与回复规格](../005-assist-mode/design.md) · [008 可靠性规格](../008-assist-reliability/design.md)

| 项 | 内容 |
| --- | --- |
| 状态 | **双端已实施**（macOS 原生 539/540 单测含真实模型金标准全过 + 0 编译告警，双端 `checks.yml` 门禁全过；待 Windows CI 与双端真机交互验收） |
| 适用平台 | **macOS**（Swift 6）与 **Windows**（.NET 10）双端同步 |
| 补充 / 修订 | 修订 `005`（`assist.enabled` 新装默认开启与引导内 AI 快速配置、回环免 Key）、`002`（`ContextGraph` 嵌套热词相对锚点深度 `anchorDepth`）、`008`（保留疑问句问号信号与代拟称谓泛化、跨宿主选区/剪贴板与推理模型兼容加固） |
| 编号 | `UX9-1`–`UX9-8`，已定决策 `UX9-D1`–`UX9-D8` |

---

## 1. 背景与已定决策

针对 `v3.7.2` 双端深度源码审计发现的配置死锁、首启“一键三用”心智断层、双端 ORT/音频细节失步、剪贴板/热键/选区跨宿主边界及可观测性盲区，经产品与架构评审确立以下权威决策：

| # | 议题 | 现行权威结论 |
| --- | --- | --- |
| `UX9-D1` | **`Esc` 全局统一语义** | **严守直觉一致性：`Esc` 在任何活跃阶段（选区探测、录音、本地识别、日常 LLM 校对等待、改写/回复等待、Windows 待插入 `_pendingInsert` 等待）一律代表「整段作废、一字不上屏」**（已产生的识别文本仅按既有规则留存内存历史供反悔找回）；等待日常校对期间继续由「再按一次原热键」承担「跳过校对、立即上屏识别原文」。 |
| `UX9-D2` | **AI 服务商配置收敛（方案 A）** | 保持双端既有设置导航结构不变（macOS 5 页 / Windows 7 页），**解耦 AI 服务商连接字段（预设、Base URL、API Key、模型）与日常自动校对开关（`llm.enabled`）的显隐绑定**；未开启日常自动校对时仍可直接编辑并保存主服务商供「改写与回复」复用；修复 macOS 跨页未保存草稿隔离并将校对高级参数收进折叠区；统一术语并移除 Windows「打开配置目录」按钮，补齐 Windows 设置关窗未保存三选一确认。 |
| `UX9-D3` | **`assist.enabled` 默认开启与 5 步引导闭环** | **新装默认 `assist.enabled = true`**（修订 `005` 原默认关闭策略）；首启引导升级为 5 步（`欢迎 → 系统权限/麦克风 → 语音模型 → AI 增强 → 试一试`），允许用户在模型后台下载期间一键选择预设或本机 Ollama 配好 AI 服务商，走完引导即进入「听写 · 改写 · 回复（及可选日常校对）」完整开启状态；若用户跳过 AI 配置（`llmConfigured == false`），共享热键仅执行零延迟只读 L1 选区探测（有选区提示未配置而不误覆盖原文，无选区零等待直通离线听写，绝不触发 L2 剪贴板复制）。 |
| `UX9-D4` | **本机回环免 API Key 贯通** | 双端 `AssistLLMResolver` 接入 `LLMEndpoint.allowsEmptyAPIKey(for:)`（放行 `localhost` / `127.0.0.1` / `::1` 空密钥），且 `OpenAIChatClient` 在空密钥时省略 `Authorization` 请求头。 |
| `UX9-D5` | **多显示器 `nearCursor` 防跨屏漂移** | 双端 `nearCursor` 取不到精确文本插入点回退鼠标坐标时，必须校验鼠标是否位于前台焦点窗口所在显示器内；若鼠标停在非焦点副屏，回退至前台焦点窗口所在屏幕底部居中，严禁跨屏弹往副屏。 |
| `UX9-D6` | **推理模型兼容与意图守卫泛化** | `OpenAIChatClient` 识别 OpenAI `o1/o3/o4/gpt-5` 推理模型族自动适配 `max_completion_tokens` 与温度/思考字段约束，统一双端 `LLMCorrector` 带属性 `<think>` 剥离正则并放宽思考模型输出预算；`ResultDisposition.isExplicitReply` 在剥离句末标点前保留明确问号 `?`/`？` 强疑问信号，并泛化“回复 + 短称谓”句式。 |
| `UX9-D7` | **热词与低延迟双端对齐** | 补齐 Windows `SenseVoiceEngine` 3 项 ORT 配置与自校准抢占恢复、停止尾音排空、`SWD` 蓝牙分类及前端扁平零 LOH 优化；双端 `ContextGraph` 采用 `anchorDepth` 修复嵌套长热词归零，`CTCPrefixBeamSearch` 合并单遍 256-block SIMD 最大值扫描；非蓝牙输入在松键已停口且补刷完成时智能跳过 150ms 补录等待。 |
| `UX9-D8` | **零文本可观测性 2.0** | 严守 `DictationMetrics` 零 `String` 存储属性反射红线，新增量化电平/底噪分桶（`AudioLevelBucket`）、零隐私宿主场景 `scene` 与 Windows `UipiElevated` 区分；升级 `briefLine()`、可读归因摘要与含完整 `summaryLine()` 的 `DiagnosticsReport`。 |

---

## 2. 不变量红线

1. **既有安全与隐私红线继续生效**：常规日志与 `DictationMetrics` 零用户文本/零词条/零密钥；严守无麦克风常驻预录（零 2D Pre-roll）；严守 `INV-6` 可编辑性硬上限（回复与只读/不确定选区永不原地覆盖原文）；严守 `TextPostprocessor` 金标准契约、Windows HUD 圆角互斥与 `WrapLabel` 布局红线。
2. **剪贴板预算硬上限**：快照单格式或累计超出 16MB 预算时直接跳过该富格式物化（不设“首项为空豁免”），Windows 跳过项若实现 `IDisposable` 立即释放。
3. **共享夹具单调扩展**：既有 `assist_cases.json` 与 `ctc_hotword_cases.json` 期望值一字不改，新增规则通过追加新用例双端同测锁定。

---

## 3. 详细跨平台规格

### 3.1 配置默认值、回环免 Key 与未配置共享热键短路（`UX9-1`）

- `AssistConfig.enabled` 新装与缺省反序列化默认值改为 `true`（显式写入 `enabled: false` 的已有配置照常保持 `false`）。
- `AssistLLMResolver.resolve` / `Resolve`：当 `trimmedKey.isEmpty` 时，仅在 `!LLMEndpoint.allowsEmptyAPIKey(for: trimmedBaseURL)` 时返回 `.missingAPIKey`。
- `VoiceTyperController` 共享热键探测门禁：当 `slot == .dictation` 且 `llmAssistant == nil`（或 `_assistant is null`）时，仅允许零副作用快速 L1 只读探测，**禁止触发 L2 剪贴板复制兜底与慢无障碍激活重试**。

### 3.2 5 步首启引导与方案 A 设置体验（`UX9-2`）

- **5 步引导**：`welcome (0) → permissions / microphone (1) → model (2) → aiSetup (3) → trial (4)`：
  - 第 4 步「AI 增强」提供服务商预设（OpenAI / DeepSeek / 通义千问 / 硅基流动 / Ollama 本机）、Base URL、API Key、模型名、`启用「改写与回复」`（默认开）与 `同时开启日常「智能校对」`（默认勾，保存有效配置时开启；若用户点「暂时跳过」未配有效服务商，则保持 `llm.enabled = false`、`assist.enabled = true` 进入「试一试」）。
  - macOS 第 2 步权限页在输入监控尚未生效时提供「已开启仍未生效？重启并继续引导」入口（写入 `OnboardingRecord.markReopenAfterRelaunch()`）。
- **方案 A 设置页**：
  - 双端主服务商连接卡片常驻可编辑（不因 `llm.enabled == false` 隐藏）；macOS 跨页 `resolveDraftAssistLLM` / `hasSharedCorrectionProvider` / `sharedCorrectionSummary` 实时联动当前窗口主服务商草稿；macOS 校对高级参数收进折叠组。
  - Windows `SetupForm` 关窗在 `_dirty == true` 时弹出「保存并关闭 / 放弃更改 / 取消」确认（放弃时回滚草稿清零 `_dirty` 解锁托盘菜单）；输入脏检查 150ms 防抖；移除「打开配置目录」按钮；结果卡片增加可点击「复制」动作，历史窗口增加「添加为词汇…」入口并允许不选错词直接补新词。

### 3.3 选区/剪贴板/热键/推理模型加固（`UX9-3`）

- **待插入取消与防重入（Windows）**：`_pendingInsert != null` 期间保持 `_hotkey.AcceptsCancelWhenInactive = true`，按 `Esc` 立即取消待插入、丢弃备份并报 `Cancelled`；`BeginRecording` 检测到 `_pendingInsert != null` 时拒绝新会话重入。
- **IDE 与终端保护**：`dedicated_hotkey` 在 L1 `confirmedEmpty` 且目标为整行复制编辑器（VS Code / Cursor / Windsurf / JetBrains 等）时不发 L2 复制；Windows L2 在 UIA 焦点命中 IDE 内置终端控件特征时按 `BlockedTerminal` 拦截 `Ctrl+C`；补齐 Windows Office 共享 L2 白名单与 macOS Firefox/Zen/Lark 无障碍激活列表。
- **Windows 热键钩子**：`Alt` / `Win` 组合热键吞主键时同步注入 `0xFF` 哑键掩码阻止孤立松键弹菜单；`CheckHookHealth` 结合鼠标钩子活跃度且不在按住录音活跃期盲目重装中断会话。
- **推理模型协议与意图守卫**：
  - `OpenAIChatClient` 对 `o1/o3/o4/gpt-5` 系列使用 `max_completion_tokens` 并省略非 1 `temperature` 与私有 `thinking` 字段；统一双端 `LLMCorrector` 支持带属性 `<think ...>` 剥离并为思考模型放大输出 token 余量；
  - `ResultDisposition.isExplicitReply` 在剥离句末标点前检测明确句末问号 `?`/`？`（无 `editRequest` 改写动词时判 `true`），并将代拟回复宾语泛化至常见短称谓（如 `老王`、`张总`、`客户`、`老板`、`同事` 等）。

### 3.4 音频、ORT、热词算法与低延迟优化（`UX9-4`）

- **Windows ORT 对齐与自校准修复**：`SenseVoiceEngine.cs` 补齐 `EnableMemoryPattern = false`、`InterOpNumThreads = 1`、`session.force_spinning_stop = "1"` 与 ≥10s `shrinkRunOptions`；`AsrService.cs` 在自校准被活跃会话抢占中止时转入 `_pendingCalibration` 空闲补跑，并将校准样本瘦身为 `0.5s 预热 + 2.5s 测速`。
- **采集与重采样**：Windows `AudioCaptureService.Stop()` 排空在途重采样块后再封口尾包；`AudioDeviceCatalog` 优先识别蓝牙名称特征避免 `"SWD"` 总线误归 `BuiltIn` 并检查静音；15s 热保持复用 `MultichannelToMonoSampleProvider`；`DrainResampled` 按安全可读输出帧拉取避免每 10ms 误入 WDL EOS flush；macOS `TopologyCache` 放宽至事件失效为主（60s 兜底 TTL）。
- **热词与解码**：`ContextGraph` 以 `anchorDepth` 计算相对增量 `b * min(max(0, depth - anchorDepth), Dmax)` 修复嵌套热词后半截偏置归零；`CTCPrefixBeamSearch` 合并帧入口与候选收集的单遍 256-block SIMD 扫描；Windows `CtcDecoder.RowArgmax` SIMD 化，`FbankFrontend` + `LfrCmvn` 扁平缓冲消除每轮预览 LOH 分配；`VocabularyReplacer.reconcileHints` 修复邻字 alias 替换连坐丢弃有效声学备选；非蓝牙输入在 `tailSpeech == false` 且 `session.canSkipReleaseTailCapture` 时智能跳过 150ms 补录。

### 3.5 零文本可观测性 2.0 与 CI 门禁（`UX9-5`）

- 双端 `DictationMetrics` 新增 `AudioLevelBucket`（`peak_level` / `noise_floor` 量化四档枚举）、`scene`（`AppSceneCategory`）及 Windows `UipiElevated` 结局；`briefLine()` 补齐 `llm`、`sel_ms`、`intent`/`as_disp`、`insert_verify`；`DiagnosticsReport` 附聚合健康统计与完整 `summaryLine()`（可直接由 `eval_desktop.py timings` 解析）。
- CI 与供应链：`windows/installer/ChineseSimplified.isl` 入库消除 `release.yml` 浮动拉取；升级 `YamlDotNet` 消除 `NU1903`；`checks.yml` 覆盖 `LP()`、Windows `Strings.en.cs` 及完整工程资源路径检查。

---

## 4. 验证口径（`S / C / E / V`）

- **S（静态门禁）**：`checks.yml` 全套脚本（6 处版本号、提示词逐字节一致、Xcode 工程完整路径与资源同步、双端中英本地化键集/复数/占位符/风格检查）100% 通过。
- **C（编译与打包）**：macOS Apple Silicon 原生 `xcodebuild` 0 告警；Windows `dotnet build` / `make windows-check` 0 错误 0 `NU1903` 告警。
- **E（自动化测试）**：macOS 全量 `VoiceTyperTests`（含真实 SenseVoice 模型金标准 `< 1e-3`、端到端编辑距离 `≤ 2` 与新增共享夹具）全绿；Windows 纯逻辑与跨平台共享夹具单测全绿，`test_eval_desktop.py` 全绿。
- **V（真机核验清单）**：双屏 `nearCursor` 焦点屏约束、引导 5 步配完直达听写+改写+回复、Windows 设置关窗未保存提示与 15s 热保持/尾音完整性按 `dev-docs/verification/` 清单实测回写。
