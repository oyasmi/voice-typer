# VoiceTyper ·「选中文本 + 语音指令改写」历史实施计划归档（3.6.8 Phase 1–3）

> [!NOTE]
> 本文为 3.6.8 早期 Phase 1–3 实施计划的历史归档（原 `REWRITE_MODE_PLAN.md`）。最新权威规格请看 [`ASSIST_SPEC.md`](../../005-assist-mode/design.md)，「听写 · 改写 · 回复」实施计划请看 [`ASSIST_MODES_PLAN.md`](../../005-assist-mode/plan.md)。

[← 权威规格 ASSIST_SPEC.md](../../005-assist-mode/design.md) · [最新实施计划 ASSIST_MODES_PLAN.md](../../005-assist-mode/plan.md) · [仓库根约定 AGENTS.md](../../../../AGENTS.md) · [macOS 架构设计](../../../../macos/DESIGN.md) · [Windows 架构设计](../../../../windows/DESIGN.md)

| 项 | 内容 |
| --- | --- |
| 对应规格 | [`REWRITE_MODE_SPEC.md`](../../005-assist-mode/design.md)（`RW-1` – `RW-8`、`RW-D1` – `RW-D14`、`INV-1` – `INV-5`） |
| 基线提交 | `929a57d`（`3.6.7` + P2 基础架构演进） |
| 实施节奏 | **Phase 1 → Phase 2 → Phase 3** 按双端同步（macOS + Windows）分阶段交付，每阶段独立可编译、可单测、可提交；**Phase 4** 为双端真机验收矩阵 |
| 读者 | 执行实施的 Coding Agent 与代码评审者 |

---

## 0. 实施 Agent 必读守则（执行契约）

动手写任何一行代码前，必须完整通读 [`REWRITE_MODE_SPEC.md`](../../005-assist-mode/design.md) 与 [`AGENTS.md`](../../../../AGENTS.md)，并严守以下七条硬性红线：

1. **零识别金标准破坏**：禁止修改 `FbankFrontend`、`LFRCMVN`、`CTCDecoder`、`TextPostprocessor`、`OutputFormatter` 及 `macos/Tests/VoiceTyperTests/Fixtures/` 中既有用例期望值。
2. **macOS 工程文件同步**：每次新增、删除或移动 `macos/Sources/`、`macos/Resources/`、`macos/Tests/` 下文件后，**必须执行** `ruby macos/scripts/generate_xcodeproj.rb` 重新生成 `macos/VoiceTyper.xcodeproj/project.pbxproj`；工程启用 **Swift 6 严格并发**，UI 操作必须在 `@MainActor`，禁止对 `NSVisualEffectView` 施加 transform。
3. **Windows 工程与约束同步**：
   - 新增 `windows/Resources/rewrite.md`、`windows/Resources/generate.md` 必须加入 `windows/VoiceTyper.csproj` 的 `<Content Include=... CopyToOutputDirectory="PreserveNewest" />`。
   - 新增共享夹具 `rewrite_cases.json` 必须以无条件 `<None Include="..\..\..\macos\Tests\VoiceTyperTests\Fixtures\rewrite_cases.json" Link="Fixtures\rewrite_cases.json" CopyToOutputDirectory="PreserveNewest" />` 链接进 `windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj`（必需夹具，缺失即失败）。
   - **严禁**引入 `<UseWPF>true</UseWPF>`；**严禁**恢复输入框类型/密码框检测（见 `windows/DESIGN.md §35`）；严守 `RecordingHud` 中 `_useDwmRoundCorners` 反射字段与 `HudCornerStrategyTests` 圆角互斥不变量；所有 WinForms UI 更新经 `UiDispatcher` 回到 UI 线程；异步方法透传 `CancellationToken`。
4. **日志与度量零文本红线**：常规日志（OSLog / `app.log`）与 `DictationMetrics` 严禁记录 API Key、用户选中文本、口述指令或改写输出。`DictationMetrics` 禁止新增任何 `String` / `string` 存储属性（双端 `DictationMetricsTests` 均通过反射强制校验）。
5. **双语本地化零漏键**：所有新增用户可见中文文案必须同步补齐 `macos/Sources/VoiceTyper/Support/Localization/Strings+en.swift` 与 `windows/Support/Localization/Strings.en.cs`，键数与占位符 100% 匹配并通过 `LocalizationTests`。
6. **默认行为零回归**：`rewrite.enabled` 默认 `false`；关闭状态下主热键听写与日常校对行为、内存、延迟必须 100% 与基线 `929a57d` 一致。
7. **验证口径诚实**：严禁把交叉编译或静态检查写成真机已验证。若实施环境为 macOS 且无本机 `.NET 10` SDK，Windows 侧需完成严格静态自检（双语键与占位符一致、大括号与引用完整、`csproj` 链接准确），并在交付报告中明确标示「Windows 编译与 `dotnet test` 待 CI / 带 SDK 环境验证」。

---

## Phase 1：共享 LLM 传输内核、双配置 Schema、双密钥槽与 `LLMRewriter`

### 1.1 阶段目标与边界

- **目标**：在不改变现有热键、选区、录音与 UI 行为的前提下，搭建改写模式的完整数据与智能核心——包括配置模型、校验与三档解析、触发路由纯函数、双密钥槽、共享 OpenAI 传输内核、`LLMRewriter` 与双端共享规则夹具 `rewrite_cases.json`。
- **可独立交付边界**：本阶段完成后，存量 `LLMCorrectorTests` / `LlmCorrectorTests` 100% 无回归通过，全部改写配置/路由/Prompt/流式/安全熔断逻辑均被单元测试锁死。

### 1.2 文件变更清单（macOS + Windows 双端对照）

| 类别 | macOS 文件路径 | Windows 文件路径 | 职责说明 |
| --- | --- | --- | --- |
| **新增 Prompt** | `macos/Resources/rewrite.md` | `windows/Resources/rewrite.md` | 落盘 `REWRITE_MODE_SPEC.md §6.2` 完整正文（两端逐字节一致） |
| **新增 Prompt** | `macos/Resources/generate.md` | `windows/Resources/generate.md` | 落盘 `REWRITE_MODE_SPEC.md §6.4` 完整正文（两端逐字节一致） |
| **新增共享夹具** | `macos/Tests/VoiceTyperTests/Fixtures/rewrite_cases.json` | *(由 `VoiceTyper.Tests.csproj` Link 引用)* | 落盘 `REWRITE_MODE_SPEC.md §10.2` 5 组跨平台共享用例 |
| **新增核心** | `macos/Sources/VoiceTyper/Core/RewriteConfig.swift` | `windows/Core/RewriteConfig.cs` | `RewriteTriggerMode`、`RewriteLLMSource`、`RewriteLLMConfig`、`RewriteConfig`、`ResolvedLLMConfig`、`RewriteLLMResolver`、`RewriteTriggerRouter`（含 §3.2 完整 16 行路由纯函数） |
| **新增传输层** | `macos/Sources/VoiceTyper/LLM/OpenAIChatClient.swift` | `windows/Llm/OpenAiChatClient.cs` | 从 `LLMCorrector` 抽出：HTTP POST、`thinking` 发送/省略/400-422 重试 + `LLMCapabilityStore`、SSE 解析 + JSON 回退、忽略 `reasoning_content`、`TokenUsage`、脱敏错误分类 |
| **新增改写器** | `macos/Sources/VoiceTyper/LLM/LLMRewriter.swift` | `windows/Llm/LlmRewriter.cs` | 加载 `rewrite.md` / `generate.md`、8+3 组固定 Few-Shot、XML 组装与防逃逸、动态 `max_tokens`/`timeout`、`allow_thinking` 预算、`<think>` / 包装标签剥离、截断/泄漏/死循环熔断、`testRewrite(...)` 沙盒方法 |
| **修改配置** | `macos/Sources/VoiceTyper/Core/AppConfig.swift` | `windows/Core/AppConfig.cs` | 挂载 `rewrite: RewriteConfig`（`decodeLossy` / `Clone` / `Validated`），`ConfigLimits` 新增改写边界常数，主/改写热键冲突兜底校验 |
| **修改密钥槽** | `macos/Sources/VoiceTyper/Core/KeychainStore.swift` | `windows/Core/SecretStore.cs` + `windows/Support/Constants.cs` | 抽象 `SecretSlot`（`.llmCorrection` / `.llmRewrite`），独立账号 `rewrite_llm_api_key` / 独立文件 `rewrite_llm_api_key.dat` 与独立 Entropy |
| **重构校对器** | `macos/Sources/VoiceTyper/LLM/LLMCorrector.swift` | `windows/Llm/LlmCorrector.cs` | 底层请求委托给 `OpenAIChatClient` / `OpenAiChatClient`；公共 API、日志、错误码与流式行为 100% 保持原样 |
| **修改热更新策略** | `macos/Sources/VoiceTyper/App/ConfigUpdatePolicy.swift` | *(在 Phase 3 接入保存判定，本阶段先在 `RewriteConfig` 预留 `Equatable`/相等判断)* | `ConfigChangeScope` 新增 `.rewrite` 与 `rewriteAPIKeyChanged` 参数；区分 `.hotkey` 与 `.rewrite` 热更新范围 |
| **修改工程文件** | `macos/VoiceTyper.xcodeproj/project.pbxproj` *(脚本生成)* | `windows/VoiceTyper.csproj` + `windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj` | 登记新增源码、Prompt 资源与 `rewrite_cases.json` 链接 |
| **新增测试** | `macos/Tests/VoiceTyperTests/RewriteConfigTests.swift`<br>`macos/Tests/VoiceTyperTests/LLMRewriterTests.swift` | `windows/Tests/VoiceTyper.Tests/RewriteConfigTests.cs`<br>`windows/Tests/VoiceTyper.Tests/LlmRewriterTests.cs` | 读取 `rewrite_cases.json` 覆盖全规则；模拟 HTTP/SSE 覆盖流式、`<think>` 过滤、`allow_thinking`、熔断与故障隔离 |
| **更新测试** | `macos/Tests/VoiceTyperTests/AppConfigTests.swift` | `windows/Tests/VoiceTyper.Tests/AppConfigValidationTests.cs`<br>`windows/Tests/VoiceTyper.Tests/ConfigParityTests.cs` | 验证旧 YAML 缺 `rewrite:` 向前兼容、边界夹逼、双热键冲突兜底、`Clone()` 深拷贝完整性 |

### 1.3 关键接口设计蓝图

#### 1) `OpenAIChatClient`（Swift 侧示例，C# 侧 `OpenAiChatClient` 严格对等）

```swift
struct OpenAIChatRequest: Sendable {
    let chatCompletionsURL: URL
    let apiKey: String
    let model: String
    let messages: [[String: String]]
    let temperature: Double
    let maxTokens: Int
    let timeout: TimeInterval
    let stream: Bool
    /// false = 尝试发 thinking:disabled（支持 400/422 回落缓存）；true = 直接省略 thinking 字段
    let allowThinking: Bool
}

struct OpenAIChatResponse: Sendable {
    let content: String
    let finishReason: String?
    let usage: LLMCorrector.TokenUsage?
    let retriedWithoutThinking: Bool
    let thinkingParameter: LLMCorrector.ThinkingParameterUsage
}

actor OpenAIChatClient {
    func complete(
        _ request: OpenAIChatRequest,
        onStreamDelta: (@Sendable (String) -> Void)? = nil
    ) async throws -> OpenAIChatResponse
}
```

> **实现要点**：
> - 流式 SSE 解析中，**仅拼接 `delta.content`**，主动忽略 `delta.reasoning_content` / `delta.thinking`（防止推理过程污染正文或泄漏到预览）。
> - `LLMCorrector` 与 `LLMRewriter` 各自负责把累积正文做领域脱敏预览（`LLMCorrector` 过滤 `<asr_text>`；`LLMRewriter` 过滤 `<think>...</think>` 与未闭合 `<...` 碎片）。
> - 错误类型复用既有脱敏分类（绝不把 HTTP Response Body 拼进错误消息或日志）。

#### 2) `RewriteTriggerRouter`（纯函数，双端共享夹具验证）

```swift
enum SelectionProbeOutcome: Equatable, Sendable {
    case none
    case unavailable
    case whitespaceOnly
    case valid(charCount: Int)
    case oversized(charCount: Int)
    case secureField
    case blockedSensitiveClipboard
    case blockedTerminal
}

enum RewriteRouteDecision: Equatable, Sendable {
    case dictate
    case rewrite
    case generate
    case reject(RejectReason)

    enum RejectReason: String, Equatable, Sendable {
        case secureField = "secure_field"
        case noSelection = "no_selection"
        case selectionTooLong = "selection_too_long"
        case rewriteNotConfigured = "rewrite_not_configured"
        case sensitiveClipboard = "sensitive_clipboard"
        case terminalBlocked = "terminal_blocked"
    }
}

enum RewriteTriggerRouter {
    static func route(
        rewriteEnabled: Bool,
        trigger: RewriteTriggerMode,
        slot: HotkeySlot,
        isSecureField: Bool,
        probe: SelectionProbeOutcome,
        allowWithoutSelection: Bool,
        llmConfigured: Bool
    ) -> RewriteRouteDecision
}
```

> **严格对照** `REWRITE_MODE_SPEC.md §3.2` 的 16 行真值表实现，并用 `rewrite_cases.json` 逐行锁定！

### 1.4 Phase 1 验证命令与 Exit Criteria

- **macOS**：
  ```bash
  ruby macos/scripts/generate_xcodeproj.rb
  xcodebuild -project macos/VoiceTyper.xcodeproj -scheme VoiceTyper -destination 'platform=macOS' test
  ```
- **Windows**（具备 `.NET 10` SDK 时执行；无 SDK 时执行静态校验并如实记录）：
  ```bash
  dotnet build windows/VoiceTyper.csproj -p:EnableWindowsTargeting=true
  dotnet test windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj --filter "Category!=Model&Category!=OptIn"
  ```
- **Exit Criteria**：
  - [ ] `LLMCorrectorTests` / `LlmCorrectorTests` 零改动全过（证明传输层抽取零行为漂移）。
  - [ ] `rewrite_cases.json` 全部 5 组共享用例在双端测试代码中对齐实现并通过（macOS 实跑通过；Windows 有 SDK 实跑或待 CI）。
  - [ ] 覆盖测试：`<think>思考</think>结果` 剥离正确；未闭合 `<think>半截` 判 `truncated`；`Vec<T>` 保留、`</selected_text>` 转义；`finish_reason=="length"` 判 `truncated`；复读死循环被拦截但原选区合法重复不误杀；`llm.enabled == false` 时三档解析均可独立生效。
  - [ ] 建议独立提交：`feat(rewrite): Phase 1 - shared OpenAI chat client, rewrite config/secrets, and LLMRewriter`。

---

## Phase 2：双槽位全局热键与选区安全读写引擎

### 2.1 阶段目标与边界

- **目标**：构建改写模式所需的全部底层系统集成能力——双槽位单钩子热键监听、L1/L2 分级选区安全捕获服务、以及支持单步撤销的 `replaceSelection` 写回接缝。所有系统能力均抽象在可注入协议/接口之后，保证 Phase 3 控制器逻辑可完全脱离真实系统硬件单测。
- **可独立交付边界**：本阶段不切换 UI 或默认热键体验；单槽主热键行为与既有测试 100% 兼容。

### 2.2 文件变更清单（macOS + Windows 双端对照）

| 类别 | macOS 文件路径 | Windows 文件路径 | 职责说明 |
| --- | --- | --- | --- |
| **新增双槽热键** | `macos/Sources/VoiceTyper/Services/MultiHotkeyEventFilter.swift` | *(集成在 `HotkeyService.cs` + 纯逻辑 `MultiHotkeyCoordinator.cs`)* | 管理 `.dictation` / `.rewrite` 双槽位互斥、Esc 取消广播、`VTPA`/`VTCP` 双魔数放行 |
| **新增选区捕获** | `macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift` | `windows/Services/SelectionCaptureService.cs` | macOS：AX L1（80ms 超时 + `kAXSelectedTextRange`）+ L2 安全 `⌘C`（敏感剪贴板/密码管理器拦截 + `VTCP` + ≤120ms 轮询 + 立即恢复）<br>Windows：原生 COM `UIAutomationCore.dll` L1（MTA 80ms 超时）+ L2 安全 `Ctrl+C`（终端/密码管理器黑名单 + 剪贴板排除标记检查 + 修饰键安全抬起 + `VTCP` + ≤120ms 轮询 + 立即恢复） |
| **修改热键服务** | `macos/Sources/VoiceTyper/Services/HotkeyEventFilter.swift`<br>`macos/Sources/VoiceTyper/Services/HotkeyService.swift` | `windows/Services/HotkeyService.cs`<br>`windows/Services/HotkeyStateMachine.cs` | 接入双槽位过滤与 `start(primary:secondary:)`；放行 `VTCP` (`0x5654_4350`) 合成事件；单槽旧方法保留兼容 |
| **修改写回服务** | `macos/Sources/VoiceTyper/Services/TextInsertionService.swift` | `windows/Services/TextInsertionService.cs`<br>`windows/Support/NativeMethods.cs` | macOS：抽取可复用剪贴板快照/恢复 helper 供 `SelectionCaptureService` 共享；新增 `replaceSelection(text:expectedFrontmostPID:)` 跳过 AX 直走安全粘贴保证单步 `⌘Z` 撤销<br>Windows：共享剪贴板快照/恢复与 `FlushPendingRestore`；新增 `ReplaceSelection(text, expected)`；补齐所需 Win32 P/Invoke（如 `GetClipboardSequenceNumber`、`IsClipboardFormatAvailable`） |
| **修改依赖接口** | `macos/Sources/VoiceTyper/Core/VoiceTyperControllerDependencies.swift` | `windows/Core/DictationAbstractions.cs` | 新增 `SelectionCapturing` / `ISelectionCapturing`（含 `capture(allowClipboardFallback:maxChars:)`、`isSelectionStillPresent(...)`）；扩展 `HotkeyListening` / `IHotkeyListening` 双槽回调与 `TextInserting` / `ITextInserting` 的 `replaceSelection` |
| **新增测试** | `macos/Tests/VoiceTyperTests/MultiHotkeyEventFilterTests.swift`<br>`macos/Tests/VoiceTyperTests/SelectionCaptureTests.swift` | `windows/Tests/VoiceTyper.Tests/MultiHotkeyTests.cs`<br>`windows/Tests/VoiceTyper.Tests/SelectionCaptureTests.cs` | 双槽互斥、单修饰键组合手势取消、双魔数放行、L1 超限不截断、敏感剪贴板拦截、密码管理器/终端黑名单、L2 轮询与恢复顺序 |

### 2.3 实施关键避坑指南

1. **macOS `SelectionCaptureService` 异步安全**：
   - `shared_hotkey` 调用 `capture(allowClipboardFallback: false, ...)` 走纯同步 L1（≤80ms AX 超时），无需异步等待即可立即开始录音，确保主热键按下到开麦延迟几乎无感知。
   - `dedicated_hotkey` 调用 `capture(allowClipboardFallback: true, ...)` 时：若 L1 命中直接同步返回；仅 L1 落空进入 L2 时才执行异步 10ms 轮询（上限 120ms），且**在轮询完成前如果用户已松开热键或按下 Esc，须正确终止不启动孤儿录音**（在 Phase 3 控制器中用会话代号 `generation` 保护）。
2. **Windows `SelectionCaptureService` 的两个高频实战坑**：
   - **COM 线程模型与超时回收**：`CUIAutomation` 创建在单一长寿命后台 MTA 线程（用 `BlockingCollection` 或单任务排队，避免每次按热键新建线程）；若目标应用卡死超过 80ms，调用线程立即 `TryWait(80)` 超时返回 `Unavailable`，绝不 `Thread.Abort`，并在后台调用真正返回后释放 COM 对象。
   - **组合热键按住态下的 `Ctrl+C` 冲突**：当专属热键为 `Ctrl + Alt + Space`（`mode: hold`）时，L2 触发瞬间用户的左手还按着 `Ctrl` 和 `Alt`！发送 `SendInput` 模拟 `Ctrl+C` 前，必须先发送带 `dwExtraInfo = 0x56544350 (VTCP)` 的 `Alt/Shift/Win KEYUP` 清场，再发 `Ctrl+C`，避免目标窗口收到 `Ctrl+Alt+C` 导致复制失败；因为附带 `VTCP` 魔数，本进程的 `WH_KEYBOARD_LL` 钩子会放行该合成事件，不会破坏 `HotkeyStateMachine` 的按住态！
3. **macOS 密码管理器与安全输入保护**：
   - 复用 `AXFocusInspector.isSecureInputFocused()`，并在 `SelectionCaptureService` 中将 `NSPasteboard` 敏感类型集合与密码管理器 Bundle ID 集合抽为纯静态判定函数，方便 `SelectionCaptureTests` 脱离真实系统直测。
4. **严禁触碰既有 `HotkeyEventFilterTests` / `HotkeyStateMachineTests` 的既有断言**，只做增量扩展。

### 2.4 Phase 2 验证命令与 Exit Criteria

- **macOS**：
  ```bash
  ruby macos/scripts/generate_xcodeproj.rb
  xcodebuild -project macos/VoiceTyper.xcodeproj -scheme VoiceTyper -destination 'platform=macOS' test
  ```
- **Windows**：
  ```bash
  dotnet build windows/VoiceTyper.csproj -p:EnableWindowsTargeting=true
  dotnet test windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj --filter "Category!=Model&Category!=OptIn"
  ```
- **Exit Criteria**：
  - [ ] 双槽互斥测试通过：`.dictation` 活跃时 `.rewrite` 被忽略；`.rewrite` 活跃时 `.dictation` 被忽略；Esc 取消双槽均有效；`VTPA` 与 `VTCP` 合成事件均放行不污染状态机。
  - [ ] 选区安全边界测试通过：macOS `ConcealedType`/`TransientType` 拦截；Windows 全部终端进程（`wt`/`cmd`/`pwsh`/`powershell`/`mintty`/`alacritty` 等）与密码管理器进程拦截；Windows `ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory == 0` 拦截；超限选区返回 `.oversized` 不截断。
  - [ ] 建议独立提交：`feat(rewrite): Phase 2 - dual-slot hotkey listening and safe L1/L2 selection capture & replace`。

---

## Phase 3：控制器状态机闭环、HUD 紫光主题、设置页、双语本地化与文档同步

### 3.1 阶段目标与边界

- **目标**：将 Phase 1（`LLMRewriter` + 双配置）与 Phase 2（双槽热键 + 选区安全读写）完整接入主控制器、应用协调器、桌面 HUD、设置窗口、菜单栏/托盘与度量摘要，补齐双语本地化、全链路自动化测试与全部平台文档回写。
- **可独立交付边界**：本阶段完成后，「选中文本 + 语音指令改写」模式双端功能完整可用，等待 Phase 4 真机实测验收。

### 3.2 文件变更清单（macOS + Windows 双端对照）

| 类别 | macOS 文件路径 | Windows 文件路径 | 职责说明 |
| --- | --- | --- | --- |
| **控制器闭环** | `macos/Sources/VoiceTyper/Core/VoiceTyperController.swift` | `windows/Core/VoiceTyperController.cs` | 引入 `SessionIntent`（`.dictate` / `.rewrite(SelectionContext)` / `.generate`）；按 `RewriteTriggerRouter` 路由；改写/生成时传 `corrector: nil, traceEnabled: false` 跳过日常校对 LLM（RW-D8）；ASR 终稿后直接调用 `LLMRewriter`（带流式预览）；严守 INV-2（失败绝不写入选区）与 INV-4（焦点/选区复核 + `replaceSelection` + 降级剪贴板+历史）；等待期按热键/Esc = 取消不跳过（RW-D10） |
| **度量扩展** | `macos/Sources/VoiceTyper/Core/DictationMetrics.swift` | `windows/Core/DictationMetrics.cs` | 按 `REWRITE_MODE_SPEC.md §10.1` 追加枚举与数值字段（`intent` / `sel_src` / `sel_chars` / `sel_ms` / `rw_source` / `rw_fail`）及 4 个新 `Outcome`（严守反射零 `String` 约束） |
| **应用协调** | `macos/Sources/VoiceTyper/App/AppCoordinator.swift`<br>`macos/Sources/VoiceTyper/App/AppCoordinator+Config.swift` | `windows/App/AppCoordinator.cs` | 启动与热更新组装 `LLMRewriter`（通过 `RewriteLLMResolver` + 双密钥槽）；双槽热键配置下发；菜单栏/托盘快捷开关同步；设置页「测试改写」沙盒回调；双密钥槽统一保存事务与失败回滚 |
| **桌面 HUD** | `macos/Sources/VoiceTyper/UI/RecordingHUDController.swift`<br>`macos/Sources/VoiceTyper/UI/HUDIndicatorViews.swift`<br>`macos/Sources/VoiceTyper/UI/HUDChromeViews.swift` | `windows/UI/RecordingHud.cs`<br>`windows/UI/HudWaveformModel.cs` | 新增 `HUDTheme` / `HudTheme`（`.dictation` vs `.rewrite` 紫光色板）；状态文案（`改写 · 已选 N 字` / `指令生成` / `识别指令中` / `改写中…` / `已改写` / `改写失败，原选区未修改`）；改写等待期键帽仅示 `[Esc] 取消`；适配 `Reduce Motion` / `!UIEffectsEnabled` / 高对比度 |
| **设置窗口** | `macos/Sources/VoiceTyper/UI/SetupWindowController.swift`<br>`macos/Sources/VoiceTyper/UI/Settings/SettingsViewModel.swift`<br>**新增** `macos/Sources/VoiceTyper/UI/Settings/RewriteSettingsView.swift` | `windows/UI/SetupForm.cs`<br>`windows/UI/SetupForm.Layout.cs`<br>**新增** `windows/UI/SetupForm.Rewrite.cs` | 按 `REWRITE_MODE_SPEC.md §9.3` 实现「改写」/「语音改写」独立 Tab（总开关、触发模式、专属热键录制与冲突检验、条件展示「无选区生成」高级开关、三档模型来源与条件表单、独立密钥槽读写、高级参数、「测试改写」沙盒、最大选区字数）；脏检查覆盖全部新字段与独立密钥槽 |
| **菜单栏 / 托盘** | `macos/Sources/VoiceTyper/UI/StatusBarController.swift` | `windows/UI/TrayController.cs` | 展示/快捷切换「语音改写」（听写中或未保存草稿时禁用；配置不完整开启时引导至改写设置页） |
| **双语本地化** | `macos/Sources/VoiceTyper/Support/Localization/Strings+en.swift` | `windows/Support/Localization/Strings.en.cs` | 同步补全所有新增中文键的英文翻译，确保占位符与 `LocalizationTests` 100% 通过 |
| **新增/更新测试** | **新增** `macos/Tests/VoiceTyperTests/RewriteControllerTests.swift`<br>**新增** `macos/Tests/VoiceTyperTests/SettingsViewModelRewriteTests.swift`<br>更新 `DictationMetricsTests.swift`、`HUDLayoutTests.swift`、`HUDMotionTests.swift`、`VoiceTyperControllerTests.swift` | **新增** `windows/Tests/VoiceTyper.Tests/RewriteControllerTests.cs`<br>更新 `DictationMetricsTests.cs`、`SetupFormTests.cs`、`HudWaveformModelTests.cs`、`VoiceTyperControllerTests.cs` | 全链路状态机与 INV-2 故障矩阵、度量反射零 `String`、HUD 紫光模型与圆角不变量、设置页脏检查/冲突拦截/独立密钥事务 |
| **文档同步** | `macos/DESIGN.md`、`macos/DEVELOPMENT.md`、`macos/CHANGELOG.md`、`macos/README.md`、`macos/README.en.md` | `windows/DESIGN.md`、`windows/DEVELOPMENT.md`、`windows/CHANGELOG.md`、`windows/README.md`、`windows/README.en.md` | 回写实施结论、新配置字段与度量字段、标注真机待验收项；同步根 `README.md`、`README.en.md` 与 `AGENTS.md` 文档索引 |

### 3.3 控制器关键改造点与 INV-2 必测故障矩阵

在 `RewriteControllerTests.swift` 与 `RewriteControllerTests.cs` 中，必须用测试替身（Fake `HotkeyListening` + Fake `AudioCapturing` + Fake `SelectionCapturing` + Fake `TextInserting` + Fake `LLMRewriter`）逐条断言以下 **12 条关键路径**：

| # | 场景 | 关键断言 |
| --- | --- | --- |
| 1 | `rewrite.enabled == false` 按主热键 | **0 次**调用 `SelectionCapturing`，正常进入 `.dictate` |
| 2 | `shared_hotkey` + L1 无选区 | 平稳进入 `.dictate`（不提示“请先选中文本”） |
| 3 | `shared_hotkey` + L1 有效选区 | 进入 `.rewrite(ctx)`，跳过普通 `LLMCorrector`，调用 `LLMRewriter` 后经 `replaceSelection`（不经 `OutputFormatter`）写回并记历史 |
| 4 | `shared_hotkey` + L1 超限选区（>8000 字） | **INV-5**：不开麦、不退回 `.dictate`、不调用插入，HUD 提示超限，`outcome == selection_too_long` |
| 5 | `shared_hotkey` + L1 有效选区 + LLM 未配置 | 不开麦、不退回 `.dictate`，提示先配置改写模型，`outcome == rewrite_not_configured` |
| 6 | `dedicated_hotkey` + 无选区 + `allow_without_selection == false` | **RW-D4**：不开麦、不调用 LLM，提示「请先选中需要改写的文本」，`outcome == no_selection` |
| 7 | `dedicated_hotkey` + 无选区 + `allow_without_selection == true` | 进入 `.generate`，调用 `LLMRewriter.generate(...)` 成功后插入，HUD 提示「已生成」 |
| 8 | **INV-2**：改写中 ASR 口令为空 / 录音 <300ms / 手势取消 | **0 次**调用 `LLMRewriter`、`0 次`调用 `insert`/`replaceSelection`，原选区未动 |
| 9 | **INV-2**：`LLMRewriter` 返回超时 / HTTP 500 / 401 / `truncated` / `tagLeak` / `emptyResponse` / `degenerateLoop` | **0 次**调用 `insert`/`replaceSelection`（绝不写入语音口令原文！），HUD 提示「改写失败，原选区未修改」，`outcome == rewrite_failed` |
| 10 | **INV-2 & RW-D10**：改写等待 LLM 期间按 `Esc` 或再按热键 | 取消在飞请求，**0 次**调用 `insert`/`replaceSelection`（不把口令当作跳过结果上屏），原选区未动 |
| 11 | **INV-4**：改写完成时前台窗口/PID 已切换，或 macOS 选区存活复核返回 `false` | 不调用 `replaceSelection`，改为 `copyToClipboard(rewrittenText)` + 记入历史 + 提示手动粘贴 |
| 12 | `dedicated_hotkey` 异步 L2 捕获期间用户已松键或按 Esc | 通过会话代号 `generation` 作废迟到的 L2 回调，不产生孤儿录音 |

### 3.4 Phase 3 验证命令与 Exit Criteria

- **macOS 全量测试 + 严格模型门禁 + Release 零警告校验**：
  ```bash
  ruby macos/scripts/generate_xcodeproj.rb
  xcodebuild -project macos/VoiceTyper.xcodeproj -scheme VoiceTyper -destination 'platform=macOS' test
  VOICETYPER_REQUIRE_MODEL=1 xcodebuild -project macos/VoiceTyper.xcodeproj -scheme VoiceTyper -destination 'platform=macOS' -only-testing:VoiceTyperTests/EndToEndRecognitionTests test
  xcodebuild -project macos/VoiceTyper.xcodeproj -scheme VoiceTyper -configuration Release -destination 'platform=macOS' build
  ```
- **Windows 自动化验证**（具备 `.NET 10` SDK 时执行；macOS 主机无 SDK 时执行静态脚本校验双语键/占位符/csproj/括号平衡并在报告中如实注明）：
  ```bash
  dotnet build windows/VoiceTyper.csproj -p:EnableWindowsTargeting=true
  dotnet test windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj --filter "Category!=Model&Category!=OptIn"
  ```
- **Exit Criteria**：
  - [ ] macOS 全部单元测试通过（含 `LocalizationTests`、`DictationMetricsTests`、`RewriteControllerTests`、`SettingsViewModelRewriteTests`、`LLMRewriterTests`、`MultiHotkeyEventFilterTests`、`SelectionCaptureTests`），Release 构建 0 Swift warnings。
  - [ ] macOS 真实模型金标准门禁（`VOICETYPER_REQUIRE_MODEL=1`）全量通过，0 skipped。
  - [ ] Windows 代码与测试完整同步（含 `SetupFormTests` 自动遍历新增 `SetupTab.Rewrite`、`_useDwmRoundCorners` 未改动、双语键 100% 匹配）。
  - [ ] 双端文档（`DESIGN.md`、`DEVELOPMENT.md`、`CHANGELOG.md`、`README*`、`AGENTS.md`）已回写，并清晰区分自动化验证与待真机验证项。
  - [ ] 建议独立提交：`feat(rewrite): Phase 3 - controller integration, purple HUD theme, Rewrite settings tab, and docs`。

---

## Phase 4：双端真机验收矩阵与 Prompt 实测调优（人工验收阶段）

> 本阶段所有条目均属 **V（待真机验证）**，不可由单元测试或交叉编译替代。每完成一项需记录实测系统版本、架构、延迟与现象并回写 `macos/DESIGN.md` 与 `windows/DESIGN.md`。

### 4.1 跨应用兼容性矩阵（14 类代表应用）

在 **macOS（Apple Silicon）** 与 **Windows 10/11（x64 + arm64）** 真机分别逐项验收：

| # | 应用类别 | macOS 代表应用 | Windows 代表应用 | 核验项（`shared_hotkey` L1 / `dedicated_hotkey` L1+L2 / 一步撤销 `⌘Z`/`Ctrl+Z` / 剪贴板无损恢复） |
| --- | --- | --- | --- | --- |
| 1 | 原生纯文本 | 文本编辑 / 备忘录 | 记事本 | 选区识别、改写替换、一步撤销、原剪贴板图片/富文本无损恢复 |
| 2 | 原生富文本/邮件 | Apple Mail / Pages | Microsoft Word / Outlook | 多段落选中改写、格式尽量保持、一步撤销 |
| 3 | Chromium 浏览器 | Google Chrome / Arc | Chrome / Edge | 网页文本框、Google Docs / 飞书网页版、GitHub PR 评论区 |
| 4 | WebKit 浏览器 | Safari | — | `AXWebArea` 选区读取、替换与撤销 |
| 5 | Electron IDE | VS Code / Cursor | VS Code / Cursor | `<scene>code</scene>` 生效、改写代码不包 Markdown 围栏、保持缩进、一步撤销 |
| 6 | 原生 / JVM IDE | Xcode / IntelliJ IDEA | Visual Studio / IntelliJ IDEA | L1 与 L2 覆盖、代码注释/重构无乱码、一步撤销 |
| 7 | 即时通讯 | 微信 / 飞书 / Slack | 微信 / 飞书 / Teams | `<scene>chat</scene>` 口吻委婉改写、短回复自然不加书面句号 |
| 8 | 终端模拟器 | Terminal / iTerm2 | Windows Terminal / PowerShell | **重点安全验证**：Windows `dedicated_hotkey` L2 必须命中终端黑名单、绝不发 `Ctrl+C` 杀掉运行中的进程（如 `ping -t`） |
| 9 | 密码框 / 密码管理器 | macOS 登录/网页密码框、1Password | 1Password / KeePassXC | macOS 触发前即安全拒止；复制过密码的剪贴板触发 L2 必须被敏感标记拦截且不泄露 |
| 10 | 超长文档全选 | `⌘A` 选中 >10,000 字 | `Ctrl+A` 选中 >10,000 字 | `shared_hotkey` 下必须提示超限拒止，**绝不退回普通听写覆盖文档** |
| 11 | 录音中途失焦 / 取消选区 | 录音中点击别的应用或空白处 | 录音中 Alt+Tab 切窗 | 改写完成后不盲目粘贴，改为复制到剪贴板并记入历史、HUD 明确提示 |
| 12 | 故障路径演练（INV-2） | 填错误 API Key 或断网后选中改写 | 同左 | HUD 显示「改写失败，原选区未修改」，原选区毫发无损 |
| 13 | 视觉与无障碍 | 亮/暗壁纸、低不透明度、Reduce Motion、VoiceOver | 100%/150%/200% 多 DPI、混合 DPI、高对比度、关闭系统动画 | 紫光 HUD 清晰无裁切无残影、键帽仅示 `[Esc] 取消`、高对比度可读 |
| 14 | 三档模型与 Prompt 实测 | 快模型 vs 强模型（如 `gpt-4.1` / `qwen-max` / `claude-sonnet` / 推理模型 `allow_thinking`） | 同左 | 实测 §6.3 全部 12 组任务 + Prompt 注入用例 + 「无选区直接生成」用例；记录首字延迟（流式开/关）与端到端耗时 |
| 15 | 扩充跨生态边界应用（RW-D18 / RW-D19） | Safari / Mail（WebKit 原生 TextMarker）、Firefox / Zen、Preview / PDF Expert、JetBrains / Sublime / Zed（验证共享热键不误触发整行复制与弱只读菜单 `Cut && Paste`）、Xcode | Word / Outlook 阅读窗格（`IsReadOnly`）、WPS 文字（验证 `Document` 不误判只读）、Excel 单元格编辑态、Firefox、经典 Win32 Edit（验证 `\r\n` 归一）、微信 4.x 气泡与输入框（验证 `uncertain` 浮卡 + `Ctrl+V` 自动关卡）、Acrobat | 核验三档置信度分流、`⌘V`/`Ctrl+V` 粘贴同步关卡、关卡后再计时 30s 剪贴板恢复、三击选段末尾换行保真、以及 macOS「先选中再取消选中紧接着按热键」测 `AXEnabled` 是否陈旧 |

### 4.2 Prompt 与参数调优回写标准

若 Phase 4 实测发现特定主流模型在以下方面存在稳定性偏差，在修改 `rewrite.md` / `generate.md` 或 Few-Shot 时必须同步更新双端与 `rewrite_cases.json`：
- 代码改写偶发输出 ```` ``` ```` 围栏；
- 极短指令（如“翻译”“润色”）偶发附带寒暄前缀；
- `allow_thinking == true` 下部分推理模型响应超出默认 35s 预算。

---

## 附录：Agent 交接与回滚清单

1. **推荐执行顺序**：严格按 **Phase 1 → Phase 2 → Phase 3** 顺序执行；每完成一个 Phase 先跑通本阶段全部自动化验证并做一次独立提交，再进入下一 Phase，避免大爆炸改动难以排错。
2. **回滚安全性**：
   - Phase 1 只增量新增模块并抽出共享客户端；若发现任何问题可无痛回退单次提交。
   - Phase 2 只扩展双槽接缝与选区服务；在 `rewrite.enabled == false` 时不激活任何新路径。
   - Phase 3 即使合入主干，`rewrite.enabled` 默认仍为 `false`，零风险灰度给开启体验的用户。
3. **发版前检查**：升级版本号时遵循 `AGENTS.md`（同步更新 `macos/scripts/generate_xcodeproj.rb`、`project.pbxproj`、`windows/VoiceTyper.csproj`、`windows/app.manifest`、`windows/build.bat`、`windows/installer/VoiceTyper.iss` 与两端 `CHANGELOG.md` / `DESIGN.md`），并在发版前确保 `.github/workflows/windows-build.yml` 与 `.github/workflows/release.yml` 全绿。
