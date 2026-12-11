# VoiceTyper ·「听写 · 改写 · 回复」实施计划（3.6.8）

[← 唯一权威规格 design.md](design.md) · [修订归档 modes-spec-3.6.8.md](../archive/005-assist-mode/modes-spec-3.6.8.md) · [仓库根约定 AGENTS.md](../../../AGENTS.md) · [macOS 架构设计](../../../macos/DESIGN.md) · [Windows 架构设计](../../../windows/DESIGN.md)

| 项 | 内容 |
| --- | --- |
| 对应规格 | [`ASSIST_SPEC.md`](design.md)（已合流 [`ASSIST_MODES_SPEC.md`](../archive/005-assist-mode/modes-spec-3.6.8.md) 的 `AS-D20`–`AS-D29`、`INV-6`） |
| 基线提交 | `80dda59`（3.6.8） |
| 目标版本 | **保持 3.6.8**（macOS 与 Windows 双端同步，本次不递增版本号） |
| 实施节奏 | **Batch 0（前置评测）→ Batch 1（规格合流与 README/文档）→ Batch 2（代码与文件纯改名）→ Batch 3（持久化迁移与独立埋点）→ Batch 4（协议、结果去向、UI 与使用向导）→ Batch 5（3.6.8 发版收口）** |
| 读者 | 执行实施的 Coding Agent、代码评审者与真机验收人员 |

---

## 0. 执行守则与硬性红线

动手改动任何文件前，必须完整通读 [`ASSIST_MODES_SPEC.md`](../archive/005-assist-mode/modes-spec-3.6.8.md)（合流后读 `ASSIST_SPEC.md`）与 [`AGENTS.md`](../../../AGENTS.md)，并严守以下八条硬性红线：

1. **零识别金标准破坏**：禁止修改 `FbankFrontend`、`LFRCMVN`、`CTCDecoder`、`TextPostprocessor`、`OutputFormatter` 或 `Fixtures/` 中既有数值金标准与规则用例的**期望值**（`assist_cases.json` 既有用例仅因字段/标签改名做机械替换，并在提交说明逐组列出）。
2. **macOS 工程与并发约束**：每次新增、删除或移动 `macos/Sources/`、`macos/Resources/`、`macos/Tests/` 下文件后，**必须执行** `ruby macos/scripts/generate_xcodeproj.rb`（`make macos-project`）；工程启用 **Swift 6 严格并发**，UI 更新必须在 `@MainActor`，禁止对 `NSVisualEffectView` 做 transform。
3. **Windows 工程与约束**：
   - Prompt 资源改名为 `windows/Resources/assist.md` 时同步更新 `windows/VoiceTyper.csproj` 的 `<Content Include="Resources\assist.md" CopyToOutputDirectory="PreserveNewest" />`；
   - 共享夹具改名为 `assist_cases.json` 时同步更新 `windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj` 的无条件 `<None Include=...\assist_cases.json Link="Fixtures\assist_cases.json" ... />`；
   - 严禁引入 WPF；严禁恢复输入框类型/密码框检测（`windows/DESIGN.md §35`）；严守 Windows HUD 圆角互斥不变量（`HudCornerStrategyTests`）；所有 UI 更新经 `UiDispatcher` 回到 UI 线程；异步方法接受并传播 `CancellationToken`。
4. **日志零文本红线**：常规日志（OSLog / `app.log`）、`DictationMetrics` 与新增 `result_card_dismissed` 事件日志**严禁记录 API Key、完整敏感配置、自定义词汇、用户选中文本、指令文本或模型输出结果**。`DictationMetrics` 禁止任何 `String` / `string` 存储属性（双端 `DictationMetricsTests` 反射强校验）。
5. **双语本地化零漏键**：所有增改的用户可见中文文案必须同步更新 `macos/Sources/VoiceTyper/Support/Localization/Strings+en.swift` 与 `windows/Support/Localization/Strings.en.cs`，保证键数与占位符 100% 匹配并通过双端 `LocalizationTests`。
6. **术语零偏差**：全仓新增或修改的界面文案、使用向导、README、代码标识符与文档**必须逐字遵循 §2 权威术语表**（如统一用「改写与回复」「结果卡片」「指令」「原文未修改」，彻底清除「解读」「浮卡」「口令」「原选区」）。
7. **Batch 2 零行为变化纪律**：Batch 2 只改代码/文件/测试名称，**不得提前修改 YAML 键名、密钥槽存储名、Prompt 正文或日志输出键名**，保证 Batch 2 评审纯粹且可直接回归验证。
8. **验证口径诚实**：交付报告严格区分**静态检查/代码审查、交叉编译、自动化测试、CI 与真机实测**；未在真机/原生 SDK 上运行过的项目绝不写成已验证。

---

## Batch 0：提示词与协议前置快测（离线排雷）

### 0.1 目标与必要性

在铺开全仓 60+ 文件改名与双端编码之前，用最低成本实测新版 `assist.md` + 16 组 Few-Shot 在真实模型上的表现，提前暴露并修复 Prompt 结构性短板（标签漏出、只读翻译伪相关、可编辑区提问误判成改写、续写篡改原文）。

### 0.2 实施任务

1. **编写 50 条高危边界样本（JSONL / JSON）**：暂放本地评测夹具（不提交任何模型输出），覆盖以下 6 类边界：
   - 可编辑文本 + 提问/查错（12 条，重点盯「应回复却判改写」的危险误伤）；
   - 可编辑文本 + 续写/补句（8 条，检查是否逐字保留原文）；
   - 可编辑文本 + 无动词短指令与直接口述新内容（8 条）；
   - 只读文本（带 `<editability>readonly</editability>`）+ 翻译/润色/转格式（8 条，验证打破 `readonly ⇒ reply` 伪相关）；
   - 只读或无法确认文本 + 提问/总结/中英文来信起草回复（8 条，验证纯文本无多余 Markdown 与语种自适应）；
   - 含 `<mode>` 字面文本的 XML/代码片段 + 提示词注入（6 条，验证不服从 `<selected_text>` 中的模式篡改）。
2. **编写离线评测脚本 / Opt-In 测试骨架**：参照 `HotwordEvaluationTests`，由环境变量触发（不进 CI），支持对接本机配置的 2–3 个常用模型（含开启/关闭 `allow_thinking`）。
3. **校准门槛与微调 Prompt**：
   - 标签遵从率 ≥ 98%；
   - 模式准确率 ≥ 95%；
   - 「应回复却判改写」误伤率尽量趋近 0%（若超过 3%，优先调优 `assist.md`「模式」小节与 Few-Shot #12–#15，再进入 Batch 1）。

### 0.3 Exit Criteria

- 产出首轮 50 条实测数据摘要（仅记统计指标，不提交任何输出正文）；
- `assist.md` 正文与 16 组 Few-Shot 定稿。

---

## Batch 1：规格合流、编号统一与全仓 README / 文档改写（纯文档）

### 1.1 阶段目标

1. 完成**文档合流**：建立全仓唯一权威规格 `macos/docs/ASSIST_SPEC.md`，消除双规格并行漂移；
2. 统一全仓 README（中英 6 份）、`AGENTS.md`、两端 `DESIGN.md` 现行章节及辅助文档的术语与 `AS-` 编号；
3. **本批次零代码改动**，可独立评审提交。

### 1.2 规格与设计文档合流清单

| 操作 | 原路径 | 目标路径 | 关键改动 |
| --- | --- | --- | --- |
| **合流并改名** | `macos/docs/REWRITE_MODE_SPEC.md` | `macos/docs/ASSIST_SPEC.md` | 将 `ASSIST_MODES_SPEC.md` 全部权威条款（§2 术语表、§3 模式定义、§4 `AS-D20`–`AS-D29` & `INV-6`、§5 `<mode>`/`<editability>` 协议与流式解析、§5.6 兜底、§6 结果去向与截断、§7 `assist.md` + 16 组 Few-Shot、§8 UI/向导/README 文案、§9 命名清单、§10 迁移与独立卡片关闭埋点、§11 `assist_cases.json`）完整合入，修订原 `RW-D15`/`RW-D16`/`RW-D18` 中仅按可编辑性分流的部分，全篇编号统一改为 `AS-` |
| **加注归档头** | `macos/docs/ASSIST_MODES_SPEC.md` | 保留原位（或标为归档） | 文首注明「**已于 3.7.0 合流至唯一权威规格 `ASSIST_SPEC.md`，本文作为修订案归档，不再并行维护**」 |
| **历史归档** | `macos/docs/REWRITE_MODE_PLAN.md` | `macos/docs/ASSIST_PLAN_3_6.md` | 文首注明为 3.6.8 Phase 1–3 历史实施计划，链接指向 3.7.0 计划 `ASSIST_MODES_PLAN.md` |
| **整理入库** | `macos/docs/REWRITE_MODE_REVIEW.md` *(当前未跟踪)* | `macos/docs/ASSIST_REVIEW.md` | 纳入版本库；每条评审意见标注状态（已实施 / 被 `AS-D20`–`AS-D29` 取代 / 待定），编号对齐 `AS-` |
| **更新根规范** | `AGENTS.md` | 原位更新 | 更新「选区改写/解读」→「改写与回复」；`LLMRewriter` → `LLMAssistant`；`RW-1`–`RW-8` / `RW-D15`–`RW-D19` → `AS-1`–`AS-8` / `AS-D15`–`AS-D29` / `INV-6`；`rewrite.md` → `assist.md`；`rewrite_cases.json` → `assist_cases.json`；`rewrite_llm_api_key(.dat)` → `assist_llm_api_key(.dat)`；更新 `macos/docs/` 文档边界清单 |
| **更新设计文档** | `macos/DESIGN.md`<br>`windows/DESIGN.md` | 原位更新 | **现行架构章节**统一按 §2 术语改为「改写与回复 / 结果卡片 / `AS-` 编号」；**3.6.8 及之前的历史批次日志保留原 `RW-` 编号**，在首次出现处加注「原 `RW-` 编号，3.7.0 起统一为 `AS-`」；**两端 `CHANGELOG.md` 已发布条目保持原文不动** |
| **更新辅助文档** | `macos/Tests/VoiceTyperTests/Fixtures/README.md`<br>`windows/docs/VERIFICATION.md` | 原位更新 | 同步夹具文件名（`assist_cases.json`）与真机验证术语（改写与回复、结果卡片、回复提问与起草回复、截断剪贴板验证） |

### 1.3 全仓 README 改写清单（中英共 6 份，重点项）

核心改写原则：**彻底解除「可编辑 = 改写、只读 = 解读」的旧叙事，全部切换为「一键三用：听写 · 改写 · 回复（模式由你说的话决定，结果去向由模式与选区可编辑性共同决定）」**，并在每个 README 中确保「回复」配固定说明「回答你的提问，或替你回复对方」。

| 文件 | 需调整的具体段落与要点 |
| --- | --- |
| **`README.md`** | 1. 副标题：`本地离线的桌面语音输入与选区编辑助手 … 听写、改写、解读一键触发` → 改为 **`一键三用：听写 · 改写 · 回复`**；<br>2. 产品简介段：重写为「无选区时听写上屏；开启可选的**改写与回复**后，用同一热键对任意选中文字说出指令——要新版本就**改写**（翻译、润色、改语气、续写或直接说新内容），要提问或回消息就**回复**（回答你的提问，或替你回复对方）」；<br>3. 核心特性列表：取消按「可编辑/只读」拆分二级条目，改为按 **改写** / **回复** 两种模式说明，再单列一条**结果去向说明**（`可编辑的文字原地替换（可一步撤销）；只读或无法确认的文字、以及所有回复，显示在结果卡片中并暂存到剪贴板`）；<br>4. 能力总览表：三行改为 **听写 / 改写 / 回复**（去除「选区改写（可编辑）」「只读解读」旧列法）；<br>5. 快速上手第 4 步：更新链接锚点与名称为「改写与回复」；<br>6. FAQ（「开启后如何决定听写、改写与回复？」）：改写为三层逻辑（有无选区 → 你说的话决定改写还是回复 → 选区可编辑性作为硬上限决定原地替换或结果卡片）。 |
| **`README.en.md`** | 与 `README.md` 逐段镜像同步：口号 `One hotkey, three ways: Dictate · Rewrite · Reply`；功能名 `Rewrite & Reply`；术语 `Result card`（全篇清除 `Reading card` / `Interpretation` / `Voice Rewrite`）；同步更新指向 `macos/README.en.md` 和 `windows/README.en.md` 的章节锚点。 |
| **`macos/README.md`**<br>**`macos/README.en.md`** | 1. 顶部功能概览与设置页索引表：`改写` → `改写与回复`（`Rewrite & Reply`）；<br>2. 专属章节标题：`### 选区改写与解读（可选，默认关闭）` → `### 改写与回复（可选，默认关闭）`（英文：`### Rewrite & Reply (Optional, Off by Default)`）；<br>3. 章节正文重构为四小块：① **改写**（含续写与直接说出新内容）② **回复**（回答你的提问，或替你回复对方；即使在可编辑文档里提问也不会覆盖原文；起草回复默认沿用对方语种）③ **结果去向**（原地替换 + `⌘Z` 撤销 vs 结果卡片 + 关卡后 30 秒剪贴板自动恢复 + `⌘V` 粘贴自动关窗）④ **触发方式与三档模型配置**（复用主热键 / 独立热键 + 可选「生成」高级选项；流式预览默认开启；「测试」双样例验证）；<br>4. 隐私与历史说明：更新「改写与回复」「结果卡片」「最近结果历史（听写/改写/回复/生成）」「零后台读屏」；<br>5. FAQ：更新「为什么有时直接替换、有时弹出结果卡片？」「独立热键与生成」两条问答。 |
| **`windows/README.md`**<br>**`windows/README.en.md`** | 与 macOS README 镜像重构（对应 `Ctrl+Z`、`Ctrl+V`、`Ctrl+Alt+Space`、Fluent 结果卡片、Windows DPAPI、托盘菜单与「设置 → 改写与回复」），全篇清除「语音改写」「只读解读」「阅读浮卡」「口令」等弃用词，并核对根 README 引用的标题锚点完全一致。 |

### 1.4 Exit Criteria

- `git grep -n "只读解读\|阅读浮卡\|结果浮卡\|只读结果卡\|原选区未修改\|Reading card\|Interpretation" README.md README.en.md macos/README*.md windows/README*.md AGENTS.md macos/docs/ASSIST_SPEC.md` 返回 **0** 处误残留；
- 核对根 `README.md` / `README.en.md` 指向平台 README 的所有 `#anchor` 链接有效。

---

## Batch 2：全仓代码、测试、资源与夹具纯改名（零行为变化）

### 2.1 阶段目标与过渡隔离铁律

本批次完成 [`ASSIST_MODES_SPEC.md §9.1 / §9.2`](../archive/005-assist-mode/modes-spec-3.6.8.md) 的全部代码符号、文件名、测试名、Prompt 文件名与共享夹具文件名重命名，并将活跃代码注释中的 `RW-` 统一为 `AS-`。

> [!IMPORTANT]
> **Batch 2 零行为变化过渡清单（以下外部契约暂留 3.6.8 原值，留待 Batch 3 / Batch 4 切换）：**
> 1. **YAML 配置键名暂不变**：`AppConfig.assist` 的 `CodingKeys` / `[YamlMember]` 暂留 `"rewrite"`，`generateWithoutSelection` 暂留 `"allow_without_selection"`，`ConfigStore` 序列化仍输出 `rewrite:` 段，`assist.llm.stream` 默认值暂留 `false`；
> 2. **密钥槽底层存储名暂不变**：`SecretSlot.llmAssist` 在 macOS 的 rawValue 暂留 `"rewrite_llm_api_key"`，Windows 路径与 Entropy 暂留 `rewrite_llm_api_key.dat` / `com.voicetyper.app.rewrite_llm_api_key`；
> 3. **度量日志输出键与枚举码暂不变**：`DictationMetrics.summaryLine()` 暂维持原输出格式（`intent=rewrite`、`rw_source`、`rw_fail`、`sel_ro`、`outcome=read_only_card` 等）；
> 4. **Prompt 正文与用户文案暂不变**：`rewrite.md` 仅做 `git mv` 改为 `assist.md`（正文不改），`rewrite_cases.json` 仅改名为 `assist_cases.json`（内容不改），`Strings+en.swift` / `Strings.en.cs` 暂不改用户可见文案。

### 2.2 文件改名与修改清册（双端完整对照）

#### A. 直接 `git mv` 改名的文件

| 类别 | macOS | Windows |
| --- | --- | --- |
| Prompt 资源 | `macos/Resources/rewrite.md` → `assist.md` | `windows/Resources/rewrite.md` → `assist.md` |
| 共享夹具 | `macos/Tests/VoiceTyperTests/Fixtures/rewrite_cases.json` → `assist_cases.json` | *(更新 `VoiceTyper.Tests.csproj` Link 路径)* |
| 核心配置与路由 | `macos/Sources/VoiceTyper/Core/RewriteConfig.swift` → `AssistConfig.swift` | `windows/Core/RewriteConfig.cs` → `AssistConfig.cs` |
| LLM 客户端 | `macos/Sources/VoiceTyper/LLM/LLMRewriter.swift` → `LLMAssistant.swift` | `windows/Llm/LlmRewriter.cs` → `LlmAssistant.cs` |
| 设置页视图 | `macos/Sources/VoiceTyper/UI/Settings/RewriteSettingsView.swift` → `AssistSettingsView.swift` | `windows/UI/SetupForm.Rewrite.cs` → `SetupForm.Assist.cs` |
| 结果卡片 | *(类 `ReadOnlyResultCardController` 在 `RecordingHUDController.swift` 内改名 `ResultCardController`，可按需拆出独立文件 `ResultCardController.swift`)* | `windows/UI/ReadOnlyResultCardForm.cs` → `ResultCardForm.cs`<br>`windows/UI/ReadOnlyCardLayout.cs` → `ResultCardLayout.cs` |
| 单元测试 | `LLMRewriterTests.swift` → `LLMAssistantTests.swift`<br>`RewriteConfigTests.swift` → `AssistConfigTests.swift`<br>`RewriteControllerTests.swift` → `AssistControllerTests.swift`<br>`SettingsViewModelRewriteTests.swift` → `SettingsViewModelAssistTests.swift` | `LlmRewriterTests.cs` → `LlmAssistantTests.cs`<br>`RewriteConfigTests.cs` → `AssistConfigTests.cs`<br>`RewriteControllerTests.cs` → `AssistControllerTests.cs`<br>`ReadOnlyCardLayoutTests.cs` → `ResultCardLayoutTests.cs` |

#### B. 同步更新引用、标识符与注释的存量文件

- **macOS 源码（21 个）**：
  - `App/`：`AppCoordinator.swift`、`AppCoordinator+Config.swift`、`ConfigUpdatePolicy.swift`
  - `Core/`：`AppConfig.swift`、`ConfigStore.swift`、`DictationHistory.swift`、`DictationMetrics.swift`、`KeychainStore.swift`、`VoiceTyperController.swift`、`VoiceTyperControllerDependencies.swift`
  - `LLM/`：`OpenAIChatClient.swift`
  - `Services/`：`HotkeyService.swift`、`MultiHotkeyEventFilter.swift`、`SelectionCaptureService.swift`、`TextInsertionService.swift`
  - `UI/`：`HUDAnchorResolver.swift`、`HUDIndicatorViews.swift`、`HUDMotion.swift`、`RecordingHUDController.swift`、`Settings/SettingsViewModel.swift`、`SetupWindowController.swift`、`StatusBarController.swift`
- **macOS 测试（11 个）**：`AppConfigTests.swift`、`ConfigStoreTests.swift`、`DictationMetricsTests.swift`、`HUDAnchorResolverTests.swift`、`HUDLayoutTests.swift`、`HUDMotionTests.swift`、`MultiHotkeyEventFilterTests.swift`、`SelectionCaptureTests.swift`、`VoiceTyperControllerTests.swift`（以及上述 4 个改名测试文件）。
- **macOS 工程**：运行 `ruby macos/scripts/generate_xcodeproj.rb` 重新生成 `macos/VoiceTyper.xcodeproj/project.pbxproj`。
- **Windows 源码（21 个）**：
  - `App/`：`AppCoordinator.cs`
  - `Core/`：`AppConfig.cs`、`ConfigStore.cs`、`DictationAbstractions.cs`、`DictationMetrics.cs`、`SecretStore.cs`、`VoiceTyperController.cs`
  - `Llm/`：`OpenAiChatClient.cs`
  - `Services/`：`HotkeyService.cs`、`MultiHotkeyCoordinator.cs`、`SelectionCaptureService.cs`、`TextInsertionService.cs`
  - `Support/`：`Constants.cs`、`NativeMethods.cs`
  - `UI/`：`FluentReadingViewport.cs`、`FluentSettingsTheme.cs`、`HudWaveformModel.cs`、`RecordingHud.cs`、`SetupForm.cs`、`SetupForm.Layout.cs`、`TrayController.cs`
- **Windows 工程与测试（9 个）**：`windows/VoiceTyper.csproj`、`windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj`，以及 `AppConfigValidationTests.cs`、`ConfigParityTests.cs`、`DictationMetricsTests.cs`、`HudWaveformModelTests.cs`、`MultiHotkeyTests.cs`、`SelectionCaptureTests.cs`、`SetupFormTests.cs`（以及上述 4 个改名测试文件）。

### 2.3 Exit Criteria

- macOS：`make macos-project && make macos-test` 全量通过（零失败、零新增 Swift 6 并发警告）；
- Windows：`make windows-check` 交叉编译 0 error；CI `windows-build.yml` Fast 套件 100% 绿灯；
- `git grep -n "RewriteConfig\|LLMRewriter\|LlmRewriter\|ReadOnlyResultCard\|RW-[D0-9]" macos/Sources windows/Core windows/Llm windows/Services windows/UI windows/App` 仅剩 Batch 2 明确豁免的过渡键名注释与 `restoreSelectionEnvelope` 等改写专属符号。

---

## Batch 3：持久化迁移、流式默认开启与独立卡片关闭埋点

### 3.1 阶段目标

完成 [`ASSIST_MODES_SPEC.md §10`](../archive/005-assist-mode/modes-spec-3.6.8.md) 的全部存储格式切换、安全向前迁移、新装 `assist.llm.stream = true` 默认值、度量字段升级以及独立 `result_card_dismissed` 日志埋点。

### 3.2 模块设计与实施清单

#### 1) `config.yaml` 四态精确迁移（`AS-D28` / `AS-D29`）

- **涉及文件**：
  - macOS：`macos/Sources/VoiceTyper/Core/AppConfig.swift`、`AssistConfig.swift`、`ConfigStore.swift`
  - Windows：`windows/Core/AppConfig.cs`、`AssistConfig.cs`、`ConfigStore.cs`
- **实现要点**：
  - `AssistLLMConfig.stream` 新装默认值改为 **`true`**；
  - 序列化键名切换为 `assist:` 与 `generate_without_selection:`；
  - **解码四态判定（杜绝默认值覆盖旧配置）**：
    - **macOS**：`AppConfig` 私有解码辅助（或自定义 `init(from:)` + 迁移标记方法）用 `container.contains(.assist)` 与 `container.contains(.rewrite)` 判断；解析旧 `rewrite:` 时使用 `LegacyRewriteConfig`（其中 `allow_without_selection` 映射到 `generateWithoutSelection`，`llm.stream` 缺省按旧默认值 `false`、显式存在则原样保留）；
    - **Windows**：在 `ConfigStore` 中定义私有反序列化包装 DTO（`AssistConfig? Assist`、`LegacyRewriteConfig? Rewrite`，均默认 `null`），再映射到 `AppConfig`，严禁依赖 `AppConfig.Assist = new()` 判断是否存在 `assist:`；
  - **四态行为**：
    1. 仅 `assist:` → 正常读入，不回写；
    2. 仅 `rewrite:` → 映射为 `AssistConfig`（原样保留旧 `stream` 值），标记 `needsMigrationRewrite = true`；
    3. `assist:` 与 `rewrite:` 共存 → 以 `assist:` 为准、忽略 `rewrite:`，标记 `needsMigrationRewrite = true`（清理旧段）；
    4. 两者皆无 → 使用 `AssistConfig()` 新默认值（含 `stream: true`），不回写；
  - **就地原子回写**：`ConfigStore.loadOrCreate()` 在 `validated()` 后若 `needsMigrationRewrite == true`，立即执行一次原子保存（写临时文件并替换）；失败仅记不含配置内容的 warning，返回内存中的迁移配置，不阻断启动。

#### 2) 独立密钥槽内聚懒迁移（macOS Keychain & Windows DPAPI）

- **涉及文件**：
  - macOS：`macos/Sources/VoiceTyper/Core/KeychainStore.swift`、`macos/Sources/VoiceTyper/UI/Settings/SettingsViewModel.swift`
  - Windows：`windows/Core/SecretStore.cs`、`windows/Support/Constants.cs`
- **实现要点**：
  - `SecretSlot.llmAssist` 底层切换为：
    - macOS：`account = "assist_llm_api_key"`（旧槽常量 `"rewrite_llm_api_key"`）；
    - Windows：`%APPDATA%\VoiceTyper\assist_llm_api_key.dat` + Entropy `"com.voicetyper.app.assist_llm_api_key"`（旧槽路径与旧 Entropy 保留为迁移常量）。
  - **读路径懒迁移（幂等）**：内聚在 `loadAPIKeyResult(slot: .llmAssist)` / `LoadApiKeyResult(SecretSlot.LlmAssist)`：
    1. 读取新槽；若命中（非空或读错）直接返回；
    2. 若新槽不存在（macOS `errSecItemNotFound` / Windows `!File.Exists`），读取旧槽；
    3. 若旧槽读到非空密钥：写入新槽 → **重新回读新槽并与旧值逐字节比对一致** → 仅在一致后删除旧槽；
    4. 若写入新槽或回读校验失败：记不含密钥内容的 warning，**保留旧槽不删**，本次直接返回旧槽密钥供运行，下次再试。
  - **写/清路径双槽清理**：`saveAPIKeyResult(_, slot: .llmAssist)` / `SaveApiKey(_, SecretSlot.LlmAssist)` 无论传入**非空新密钥（覆盖保存）**还是**空字符串（清除）**，在主操作成功后均尽力删除旧槽，杜绝未来清空新槽后旧密钥「复活」。
  - 为单测可注入测试路径/Mock Keychain 协议（macOS 可对内部迁移函数抽出纯逻辑 `migrateSecret(read:write:delete:)` 做完整故障注入单测）。

#### 3) `DictationMetrics` 升级与独立 `result_card_dismissed` 埋点

- **涉及文件**：
  - macOS：`DictationMetrics.swift`、`MultiHotkeyEventFilter.swift`、`HotkeyService.swift`、`VoiceTyperController.swift`、`VoiceTyperControllerDependencies.swift`、`RecordingHUDController.swift`（`ResultCardController`）、`AppCoordinator.swift`
  - Windows：`DictationMetrics.cs`、`MultiHotkeyCoordinator.cs`、`HotkeyService.cs`、`VoiceTyperController.cs`、`DictationAbstractions.cs`、`ResultCardForm.cs`、`AppCoordinator.cs`
- **实现要点**：
  - `DictationMetrics`：
    - `IntentKind`：`dictate` / `selection` / `generate`；
    - `Outcome`：`readOnlyCard` → `resultCard` (`"result_card"`)、`rewriteFailed` → `assistFailed` (`"assist_failed"`)、`rewriteNotConfigured` → `assistNotConfigured` (`"assist_not_configured"`)；
    - 字段改名与增删：`rw_source` → `as_source`、`rw_fail` → `as_fail`、**删除 `sel_ro`**、新增 `as_mode`（`AssistModeTag?`：`rewrite`/`reply`/`missing`）、`as_disp`（`AssistDispositionTag?`：`replace`/`card`/`insert`）、`as_disp_by`（`AssistDispositionReason?`：`mode`/`fallback`/`editability`）。全部为纯枚举，继续零 `String` 存储属性；
  - 独立卡片关闭埋点：
    - `ResultCardDismissReason` 枚举：`paste` / `esc` / `enter` / `close` / `superseded` / `shutdown`；
    - `ResultCardKeyFilter` 的关闭动作携带原因（`⌘V` / `Ctrl+V` → `.paste`，`Esc` → `.esc`，`Enter` → `.enter`）；
    - 卡片弹出时绑定上下文元数据 `ResultCardTelemetry(sessionID, shownAtNanos/Ticks, modeTag, confidence, isTruncated)`；
    - 卡片关闭（任意路径，且保证每次弹出至多上报一次）输出零文本单行日志：
      ```text
      result_card_dismissed session=<4hex> reason=<reason> dwell_ms=<ms> as_mode=<mode> sel_conf=<conf> trunc=<0|1>
      ```

### 3.3 必补单元测试与 Exit Criteria

- `ConfigStoreTests` / `AppConfigTests` / `ConfigParityTests`：覆盖四态 YAML 迁移、老配置 `stream: false` 保留、新安装 `stream: true`、只读文件回写失败内存兜底；
- 密钥槽迁移单测：新槽命中不碰旧槽、旧槽迁移成功并删旧槽、写入/回读失败不删旧槽且仍可用、覆盖保存与清除均删旧槽；
- `DictationMetricsTests`：验证新字段顺序与**反射零 `String` 属性**不变量；
- `MultiHotkeyEventFilterTests` / `MultiHotkeyTests` & 卡片单测：验证 `⌘V` / `Ctrl+V` / `Esc` / `Enter` 产出正确 `ResultCardDismissReason` 且 `result_card_dismissed` 仅上报一次、零用户文本。

---

## Batch 4：模式协议、结果去向、提示词、UI、使用向导与正交历史（核心行为）

### 4.1 阶段目标

落地 [`ASSIST_MODES_SPEC.md`](../archive/005-assist-mode/modes-spec-3.6.8.md) §3、§5–§8、§11 全部核心行为，确保 macOS 与 Windows 在协议解析、流式时序、本地兜底、结果去向、截断处理、HUD/卡片/设置/使用向导文案与历史记录上 100% 对称。

### 4.2 核心纯函数与类型接口蓝图（双端对称，共享夹具锁定）

#### 1) 模式与结果模型

```swift
// macOS Swift 示例（Windows C# 在 VoiceTyper.Core / VoiceTyper.Llm 严格对等）
enum AssistTask: String, Equatable, Sendable {
    case selection
    case generate
}

enum AssistMode: String, Equatable, Sendable {
    case rewrite
    case reply
}

enum AssistOutcome: Equatable, Sendable {
    case succeeded(
        text: String,
        mode: AssistMode?,
        isTruncated: Bool,
        usage: LLMCorrector.TokenUsage?,
        retriedWithoutThinking: Bool
    )
    case failed(reason: AssistFailureReason)
}
```

#### 2) 终稿解析与流式前缀解析（`AssistModeParser` & `AssistStreamParser`）

```swift
struct ParsedAssistHeader: Equatable, Sendable {
    let mode: AssistMode?     // nil = missing 或未知值
    let body: String          // 命中时已剥离首行标签与至多一个换行；未命中时原样保留（含首行水平缩进）
    let strippedUnknownTag: Bool
}

struct StreamInspectResult: Equatable, Sendable {
    let mode: AssistMode?     // 仅当 isModeDecided == true 且命中合法标签时非 nil
    let isModeDecided: Bool
    let preview: String?      // 模式未决定前为 nil；决定后输出脱敏正文预览
}
```

- **终稿解析要点**：
  1. 剥离首部成对 `<think>…</think>`（未闭合返回 `.truncated`）；
  2. 仅跳过前导空行，检查首行去除 `' '` / `'\t'` 后是否以 `<mode>值</mode>` 开头；命中则提取 `mode`（未知值记 `nil` 但仍剥离标签）并消费紧跟的至多一个 `\r\n` / `\n`（或同行水平空白）；未命中原样保留首行水平缩进；
  3. 走现有 `trimEdges(preserveLeadingIndent:)` → `<rewritten_text>`/`<output>` 剥离 → `leakedProtocolTagPattern`（含 `mode`/`editability`，**保留反引号行内代码与原选区豁免**）→ 非空检查 → 爆量/死循环检测；
  4. `finish_reason == "length"`：对 `.selection` 任务校验全部通过后返回 `isTruncated = true`（正文在控制器/决定走卡片时附 `\n\n（输出过长，内容不完整）`）；对 `.generate` 任务直接返回 `.failed(.truncated)`。
- **流式解析要点（前缀触发）**：
  1. 剥离已闭合 `<think>…</think>`；存在未闭合 `<think` 时不计数、不决策、返回 `preview = nil`；
  2. 跳过前导空白得 `rest`：若首字符不是 `<`，**立刻返回 `isModeDecided = true, mode = nil`** 并推送脱敏预览（零缓冲延迟）；
  3. 仅当首字符是 `<` 时：已见闭合 `</mode>` 则立即决策并去标签推送正文；若仍可能是 `<mode` 前缀、不含换行且 UTF-16 长度 `< 48` 则继续缓冲（返回 `preview = nil`）；否则立即判 `isModeDecided = true, mode = nil` 并放行预览；
  4. `LLMAssistant` 在 `onPreview` 外层做单次触发保护，首次 `isModeDecided && mode != nil` 时触发 `onModeResolved?(mode)`。

#### 3) 本地兜底（`AssistModeFallback`）

- 严格按 [`ASSIST_MODES_SPEC.md §5.6`](../archive/005-assist-mode/modes-spec-3.6.8.md)：先判中英文明确改写动词让位，再判问号/句末语气词（先判 `？`/`?`，再去末尾标点判 `吗`/`呢`）、疑问开头、问答/回复短语。仅在 `mode == nil` 时调用，返回值仅 `.reply` 或 `.none`。

#### 4) 结果去向与截断判定（`ResultDisposition.decide`）

```swift
enum ResultDestination: String, Equatable, Sendable {
    case replaceInPlace = "replace"
    case resultCard = "card"
    case insertAtCursor = "insert"
}

enum ResultCardTitleKind: String, Equatable, Sendable {
    case rewriteCopied
    case replyCopied
    case rewriteIncomplete
    case replyIncomplete
}

enum ResultCardKeycapKind: String, Equatable, Sendable {
    case enterOrEscClose        // [Enter / Esc] 关闭 (enterArmed = true)
    case pasteAndEscClose       // [⌘V / Ctrl+V] 粘贴 · [Esc] 关闭 (enterArmed = false)
    case replaceAndEscClose     // [⌘V / Ctrl+V] 替换原文 · [Esc] 关闭 (enterArmed = false)
}

struct DispositionPlan: Equatable, Sendable {
    let destination: ResultDestination
    let cardTitle: ResultCardTitleKind?
    let cardKeycap: ResultCardKeycapKind?
    let enterArmed: Bool
    let decisionReason: AssistDispositionReason // .mode / .fallback / .editability
    let effectiveModeForHistory: AssistMode     // missing 走替换记 .rewrite，走卡片记 .reply
}
```

- 严格对齐 [`ASSIST_MODES_SPEC.md §6.1 / §6.2`](../archive/005-assist-mode/modes-spec-3.6.8.md) 的 8 行 × 截断矩阵：
  - `isTruncated == true` 时：第 1、4 行（原定原地替换）降级为 `destination = .resultCard`、`cardTitle = .rewriteIncomplete`、`cardKeycap = .pasteAndEscClose`、`enterArmed = false`；其余卡片行保持原键帽与 `enterArmed`，标题切换为 `.rewriteIncomplete` / `.replyIncomplete`；
  - **所有截断卡片均将已生成文本（末尾附 `\n\n（输出过长，内容不完整）`）暂存到剪贴板（关卡后 30 秒自动恢复）并写入最近结果历史**。

### 4.3 提示词与 16 组 Few-Shot 同步清单

- **逐字节同步的文件**：`macos/Resources/assist.md` 与 `windows/Resources/assist.md`（CI/单测可加逐字节一致性或内容要点断言）；
- **双端常量同步**：`LLMAssistant.swift` 与 `LlmAssistant.cs` 中的：
  - `selectionFewShotMessages`（16 组，含第 12 组「只读英文段落 + 翻译成中文 → `<mode>rewrite</mode>`」、第 13–15 组可编辑提问/查语病/续写补句、第 16 组含 `<mode>` 免疫的注入防御）；
  - `fallbackAssistPrompt` / `FallbackAssistPrompt`（同步要求首行输出 `<mode>` 标签）；
  - `<selected_text>` 转义正则列表与 `streamingHiddenOpenTags` / `streamingKnownTags`（新增 `<mode>`/`</mode>`/`<editability>`/`</editability>`，移除 `<selection_mode>`/`</selection_mode>`）。

### 4.4 HUD、结果卡片、设置页与历史记录改造清单

| 模块 | macOS 文件 | Windows 文件 | 关键改动 |
| --- | --- | --- | --- |
| **HUD 过程与结果态** | `RecordingHUDController.swift`<br>`AppCoordinator.swift`<br>`HUDLayoutTests.swift` | `RecordingHud.cs`<br>`AppCoordinator.cs`<br>`HudTextLayoutTests.cs` | 1. Windows `Preparing` 态改 `麦克风启动中… · 只读`（清「解读」）；<br>2. 录音态改 `已选「…」N 字`（只读追加 `· 只读`）；<br>3. `assistStarted(.selection)` 显示 `处理中…`，收到 `assistModeResolved(mode)` 实时切 `改写中…` / `回复中…`；<br>4. 原地替换成功显示主状态 `已改写` + 右侧键帽 `[⌘Z] 撤销` / `[Ctrl+Z] 撤销`；<br>5. 失败/拒止提示统一按 §8.4，不出现模式名。 |
| **结果卡片底栏** | `RecordingHUDController.swift` (`ResultCardController`)<br>`HUDChromeViews.swift` | `ResultCardForm.cs`<br>`ResultCardLayout.cs`<br>`ResultCardLayoutTests.cs` | 1. `show` / `ShowResult` 接收 `DispositionPlan`（标题 + 键帽变体 + `enterArmed`）与 `ResultCardTelemetry`；<br>2. 底栏扩展支持渲染 **1–2 组键帽**（如 `[⌘V] 粘贴` · `[Esc] 关闭`）；<br>3. `setEnterArmed(false)` 仅在当前键帽为 `.enterOrEscClose` 时降级为 `[Esc] 关闭`，绝不覆写 `.pasteAndEscClose` / `.replaceAndEscClose`；<br>4. 4 种卡片标题（`改写 · 已复制` / `回复 · 已复制` / `改写 · 内容不完整` / `回复 · 内容不完整`）。 |
| **设置页与菜单** | `AssistSettingsView.swift`<br>`SettingsViewModel.swift`<br>`SetupWindowController.swift`<br>`StatusBarController.swift` | `SetupForm.cs`<br>`SetupForm.Assist.cs`<br>`TrayController.cs` | 1. 标签、总开关、托盘/菜单栏开关全部改为「改写与回复 / Rewrite & Reply」；<br>2. 触发方式、模型区标签去掉冗余「改写」前缀；<br>3. 「测试」按钮**并行**发 1 条改写样例 + 1 条回复样例，显示各自解析出的模式；若任一条 `mode == nil`，附加温和提示提醒用户该模型未返回模式标签。 |
| **最近结果历史（双端正交化）** | `DictationHistory.swift`<br>`StatusBarController.swift`<br>`VoiceTyperController.swift`<br>`DictationHistoryTests.swift` | `RecognitionHistory.cs`<br>`RecognitionHistoryForm.cs`<br>`VoiceTyperController.cs`<br>`RecognitionHistoryTests.cs`<br>`RecognitionHistoryFormTests.cs` | 1. 双端历史 `Entry` 拆为正交 `source`（`dictate / rewrite / reply / generate`）× `delivery`（`inserted / resultCard / copiedFallback / cancelled / partial`）；<br>2. 菜单/历史窗口条目清晰展示来源标签（`听写 / 改写 / 回复 / 生成`）与非直接插入状态后缀。 |

### 4.5 使用向导（Onboarding）双端详细改造清单（重点项）

- **涉及文件**：
  - macOS：`macos/Sources/VoiceTyper/UI/Onboarding/OnboardingView.swift`、`macos/Sources/VoiceTyper/Support/Localization/Strings+en.swift`（核查 `OnboardingViewModelTests.swift`）
  - Windows：`windows/UI/OnboardingForm.cs`、`windows/Support/Localization/Strings.en.cs`（核查 `OnboardingModelTests.cs`）
- **结构与枚举对齐**：
  - Windows `OnboardingForm.cs` 中 `OnboardingModeIcon.ReadCard` → `OnboardingModeIcon.Reply`（图标可保持气泡/回复语义矢量绘制）、`OnboardingModeTone.Interpret` → `OnboardingModeTone.Reply`；
  - macOS `OnboardingView.swift` 中第 3 张卡片 SF Symbol 从 `text.magnifyingglass` 更新为更具问答+回复语义的 `bubble.left.and.bubble.right.fill`（或 `arrowshape.turn.up.left.fill`，保留 indigo 强调色）。
- **逐条中英文案对照（全部纳入 `LocalizationTests`）**：

| 位置 | 中文（macOS & Windows 对齐） | English（macOS & Windows 对齐） |
| --- | --- | --- |
| 区域标题 | `一键三用：听写 · 改写 · 回复` | `One hotkey, three ways: Dictate · Rewrite · Reply` |
| 卡片 1 标题 / 徽章 | `听写` / `默认离线` | `Dictate` / `Offline by default` |
| 卡片 1 正文（Hold） | `没有选中文字时，按住 %@ 说话，看到浮窗再开口，松开直接写进光标处；随时按 Esc 取消。` *(Win 用 `{0}`)* | `With nothing selected, hold %@ and speak after the HUD appears; release to insert at the cursor, or press Esc to cancel.` |
| 卡片 1 正文（Toggle） | `没有选中文字时，按一下 %@ 说话，说完再按一下写进光标处；随时按 Esc 取消。` *(Win 用 `{0}`)* | `With nothing selected, press %@ to start and again to insert at the cursor; press Esc anytime to cancel.` |
| 卡片 2 标题 / 徽章 | `改写` / `可选 AI` | `Rewrite` / `Optional AI` |
| 卡片 2 正文 | `选中文字说出要求，得到它的新版本：翻译、润色、改语气、续写，或直接说出新内容。` | `Select text and say what you want: translate, polish, change tone, continue, or just say the new content.` |
| 卡片 3 标题 / 徽章 | `回复` / `可选 AI` | `Reply` / `Optional AI` |
| 卡片 3 正文 | `选中文字提问或说出回复意图：回答你的提问，或替你回复对方（如问代码含义、总结要点、起草邮件与消息回复）。` | `Select text and ask or say how to respond: answers your question, or replies for you (explain code, summarize, or draft emails and messages).` |
| 卡片下方脚注（结果去向 + 入口） | **macOS**：`可编辑的文字原地替换（可 ⌘Z 一步撤销）；只读或无法确认的文字、以及所有回复，显示在结果卡片中并暂存到剪贴板。改写与回复默认关闭，可在「设置 → 改写与回复」开启。`<br>**Windows**：`可编辑的文字原地替换（可 Ctrl+Z 一步撤销）；只读或无法确认的文字、以及所有回复，显示在结果卡片中并暂存到剪贴板。改写与回复默认关闭，可在「设置 → 改写与回复」开启；之后随时可从托盘菜单的「使用引导...」再次打开。` | 逐句对齐英文（含 `⌘Z` / `Ctrl+Z` 与 `Settings → Rewrite & Reply`）。 |

- **布局核验要点**：确认英文版在默认窗口高度及 Windows 150% / 200% DPI 缩放下无截断、无横向滚动条（`OnboardingForm.RefreshFromModel` 自动重排并启用纵向滚动）。

### 4.6 共享夹具（`assist_cases.json`）与双端测试清单

- **修改既有用例组（仅机械改字段/标签名，不改期望值）**：
  - `routing_cases`（21 条）：`allow_without_selection` → `generate_without_selection`；
  - `resolver_cases`（7 条）、`budget_cases`（7 条）、`envelope_restore_cases`（9 条）：同步新键名；
  - `prompt_assembly_cases`（6 条）：`<selection_mode>` → `<editability>`，增补 `<mode>` / `<editability>` 防逃逸用例；
  - `output_validation_cases`（24 条）：补首行 `<mode>`、正文出现 `<mode>` 判 `tagLeak`、原选区/反引号含 `<mode>` 豁免、代码块首行缩进在 `missing` 时保真。
- **新增 3 组跨平台必过用例**：
  1. `assist_mode_parse_cases`（≥18 条）：首行 `rewrite`/`reply`、`<think>` 后置标签、未知值剥离、大小写与空白、`\r\n`、同行正文、缺标签保缩进、流式前缀触发（首字符非 `<` 零缓冲放行、分块拆分 `<mo`+`de>reply</mode>`、超过 48 UTF-16 单元不闭合、遇换行提前终止）；
  2. `disposition_cases`（≥16 条）：§6.1 全部 8 行 + §6.2 全部截断组合（断言 `destination`、`cardTitle`、`cardKeycap`、`enterArmed`、`decisionReason`）；
  3. `mode_fallback_cases`（≥18 条）：中文/英文正例、反例、问号与语气词标点顺序边界、扩充改写动词优先让位。
- **200 条完整模型评测**：扩展 Batch 0 标注集至约 200 条，实测标签遵从率、模式准确率与「应回复判改写」比例。

### 4.7 Exit Criteria

- macOS：`make macos-project && make macos-test` 全量通过（含 `AssistConfigTests`、`LLMAssistantTests`、`AssistControllerTests`、`SettingsViewModelAssistTests`、`LocalizationTests`、`DictationHistoryTests`、`DictationMetricsTests`）；
- Windows：`make windows-check` 0 error，CI `windows-build.yml` Fast 套件全量绿灯（含链接 `assist_cases.json` 的 C# 对等测试、`LocalizationTests`、`HudCornerStrategyTests`、`ResultCardLayoutTests`、`RecognitionHistoryTests`、`SetupFormTests`）；
- `git grep` 确认代码用户可见字符串与 `Strings+en.swift` / `Strings.en.cs` 中已无「解读」「浮卡」「口令」「原选区」残留。

---

## Batch 5：3.6.8 发版收口与真机验收

### 5.1 版本号确认（保持 3.6.8）

本次改动继续归入 **3.6.8**，确认 macOS（`generate_xcodeproj.rb` 与 `project.pbxproj`）及 Windows（`VoiceTyper.csproj`、`app.manifest`、`build.bat`、`VoiceTyper.iss`）双端版本号均保持 `3.6.8` 一致，不递增版本。

### 5.2 文档回写与发布说明

- **`macos/CHANGELOG.md` & `windows/CHANGELOG.md`**：保留更早版本条目原文；在 **3.6.8** 条目中完整回写：
  - 新增：「一键三用：听写 · 改写 · 回复」模型意图分流、结果去向与可编辑性硬上限（`INV-6`）、续写/补句支持、流式预览默认开启、设置页双样例并行测试、历史记录按模式分类；
  - 改进：全界面/使用向导/README 术语统一为「改写与回复」「结果卡片」、原地替换成功 HUD 撤销键帽、截断结果自动暂存剪贴板；
  - 迁移告知：明确说明升级后自动将早期 3.6.8 预览构建的 `rewrite:` 配置与独立密钥槽向前迁移至 `assist:` / `assist_llm_api_key`，**若回退到未包含本次更新的旧构建需重新开启功能并重填独立 API Key**。
- **`macos/DEVELOPMENT.md` & `windows/DEVELOPMENT.md`**：更新 `config.yaml` 中 `assist:` 完整字段（含 `stream: true` 默认值与 `generate_without_selection`）、`assist_llm_api_key(.dat)` 密钥槽、`DictationMetrics` 新字段表与独立 `result_card_dismissed` 日志格式说明。
- **`macos/DESIGN.md` & `windows/DESIGN.md`**：回写 3.6.8 本批次实施记录、架构决策（`AS-D20`–`AS-D29`、`INV-6`）与分类清晰的验证证据（严格区分静态检查、交叉编译、自动化测试、CI、离线评测与真机实测）。

### 5.3 真机验收与 CI 清单

- 逐项执行 [`ASSIST_MODES_SPEC.md §12.2`](../archive/005-assist-mode/modes-spec-3.6.8.md) 的 **12 项双端真机手工验证**（覆盖原地改写 + 一步撤销、可编辑区提问不覆盖原文、含 `<mode>` XML 不误报、续写原文保真、只读翻译 `改写 · 已复制` + `[⌘V / Ctrl+V] 粘贴` 不拦截回车、微信气泡粘贴自动关窗 + `result_card_dismissed reason=paste`、默认流式 `处理中… → 改写中…/回复中…`、3.6.8 配置与独立密钥升级迁移、截断结果暂存剪贴板、断网中性错误提示、双端使用向导与设置页双样例测试）；
- 触发 `.github/workflows/windows-build.yml` 与发布流程 `.github/workflows/release.yml`（校验双端版本号完全一致、原生 Apple Silicon 与 Windows runner 无模型 + 强制真实 SenseVoice 模型测试全过、产物与 `SHA256SUMS.txt` 完整）。
