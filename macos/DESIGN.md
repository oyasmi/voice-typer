# VoiceTyper macOS 架构总账

> **定位**：本文是 `macos/`（Apple Silicon，macOS 14+，Swift 6）的现行架构权威总账（当前源码版本 **3.7.3**）。具体跨平台功能规格见 [dev-docs/specs/](../dev-docs/specs/README.md)，真机验收清单见 [dev-docs/verification/](../dev-docs/verification/README.md)，构建与配置字段见 [DEVELOPMENT.md](DEVELOPMENT.md)，早期批次逐轮实施明细可从 git 历史查阅。

---

## 1. 当前架构、目录与并发模型

VoiceTyper macOS 为**单进程、前后端一体、默认完全离线**的菜单栏应用（`LSUIElement=1`），无独立服务端、不经网络传输音频。

### 1.1 目录与模块归属（`macos/Sources/VoiceTyper/`）

| 目录 | 核心模块与职责 |
| --- | --- |
| `App/` | `AppDelegate`、`AppCoordinator`（`+Config`）、`ConfigUpdatePolicy`（纯函数配置差异，`applyConfigInPlace` 免重启热键）、`MainMenuBuilder` |
| `Core/` | `VoiceTyperController`（单次会话 = `Utterance`，统一收尾与 `SessionIntent` 分流）、`AppConfig` / `AssistConfig` / `VocabularyConfig`、`ConfigStore`（`0700`/`0600` 原子写回与 `rewrite: → assist:` 四态迁移）、`KeychainStore`（`.llmCorrection` 主槽 `llm_api_key` 与 `.llmAssist` 独立槽 `assist_llm_api_key` 懒迁移）、`DictationHistory`（内存 10 条，正交 `source × delivery`）、`DictationMetrics`（零 `String` 反射红线） |
| `ASR/` | `ORTNative`（官方 ONNX Runtime **1.24.2** C API 封装 + `ORTRunOptions` 在飞推理中止）、`SenseVoiceEngine`（Apple Silicon P 核线程调优 + `disableMemPattern` + `disable_prepacking`）、`FbankFrontend`（Accelerate `vDSP_mmul` AMX/NEON 批处理）、`LFRCMVN`、`CTCDecoder`、`Hotword/`（`HotwordCompiler`、`ContextGraph`、双缓冲零分配 `CTCPrefixBeamSearch`）、`AcousticHintExtractor`（`<asr_hints>`）、`RecognitionBuffer`（9s 兜底滚窗 + 句间零推理固化）、`LocalASRSession`（`AdaptiveVoiceDetector` 50ms 抗噪 VAD + 200ms 停口补刷 + 400ms 固化）、`ASRService`、`ModelLocator`、`ModelDownloader`（4 段并发 + 异常永久回落单连接 + 1MB 流式 SHA-256） |
| `Text/` | `TextPostprocessor`（识别金标准契约）、`VocabularyReplacer`（离线确定性替换）、`OutputFormatter`（`R8-F2` 中英文自动加空格，不作用于改写与回复） |
| `LLM/` | `OpenAIChatClient`（共享 HTTP/SSE、`thinking` 探测缓存、忽略 `reasoning_content`）、`LLMCorrector`（日常校对，支持可选流式与零隐私 `<scene>`）、`LLMAssistant`（改写/回复/生成、`<mode>` 解析、流式前缀触发、保守兜底、`ResultDisposition.decide`、`restoreSelectionEnvelope`）、`AppSceneCategory`、`CorrectionTraceLogger`（默认关闭的本机独立 JSONL，`/tmp/voice_typer/` `0700`/`0600` + `O_NOFOLLOW`） |
| `Services/` | `AUHALCaptureEngine` + `SPSCAudioRingBuffer`（CoreAudio `kAudioUnitSubType_HALOutput` 无锁单生产者/单消费者主采集，仅开 Bus 1 避让蓝牙 A2DP）与 `AVAudioEngine` 兼容回退、`AudioCaptureService`、`AudioInputDevice`（CoreAudio 拓扑缓存）、`HotkeyService` + `HotkeyEventFilter` + `MultiHotkeyEventFilter`（单 `CGEventTap` 驱动 `.dictation`/`.assist` 双槽与 `ResultCardKeyFilter`）、`SelectionCaptureService`（L1 AX / Chromium-Electron 惰性激活 / `AXWebArea` TextMarker / `AXMenuBar` 探针 + L2 安全 `⌘C` + 三档 `EditabilityConfidence`）、`TextInsertionService`（AX 直写 / `AXWebArea` 跳过直走粘贴 / `replaceSelection` 一步撤销 / 关卡后 30s 剪贴板恢复 / 密码管理器敏感类型保护）、`FocusInspector`、`FocusGeometry`、`MicLevelTester`、`UpdateChecker` |
| `UI/` | `StatusBarController`、`RecordingHUDController`（含 `ResultCardController` 不抢焦点阅读卡片）、`HUDChromeViews`、`HUDIndicatorViews`（120Hz ProMotion `CADisplayLink` 9 柱滚动波浪）、`HUDAnchorResolver`、`HUDSurfaceHosting`（macOS 14–15 `NSVisualEffectView` / macOS 26+ `#if compiler(>=6.2)` `NSGlassEffectView`）、`SetupWindowController`（可缩放 720×520–960×960，5 页含「改写与回复」「词汇」）、`Settings/`、`Onboarding/`（四步引导 +「一键三用」欢迎卡） |
| `Support/` | `Localization/`（中英双语 `Strings+en.swift`，`LocalizationTests` 全键校验）、`SecureInput`（密码框与安全输入检测）、`CodeSigningInfo`、`LaunchAtLogin`、`DownloadStats`、`SystemKeyboardSettings` |

### 1.2 并发与线程模型（Swift 6 严格并发）

| 执行域 | 所有者 | 职责与不变量 |
| --- | --- | --- |
| `@MainActor`（主线程） | AppKit / SwiftUI / `AppCoordinator` / `VoiceTyperController` | 全部 UI、状态机、会话生命周期、配置事务（`enqueueConfigSave` 串行提交）、剪贴板与 AX 访问；严禁在主线程同步等待 `asrQueue` 或执行模型文件校验 |
| `asrQueue`（串行 `.userInitiated`） | `ASRService` | 模型加载/卸载、词汇编译、`SenseVoiceEngine` 推理与 `RecognitionBuffer` 读写；活跃听写期间持有 `ProcessInfo.beginActivity([.userInitiated, .latencyCritical])` 防能效核降频 |
| `engineLock`（`NSLock`） | `ASRService` | 仅保护引擎引用本身的跨线程读写，使主线程 `LocalASRSession` 可安全调用跨线程可重入的 `engine.abort()` 中止在飞预览推理 |
| CoreAudio 实时回调 + `.userInteractive` 消费队列 | `AUHALCaptureEngine` | 回调仅做无锁写入 128B 缓存行对齐的 `SPSCAudioRingBuffer`（零锁、零堆分配、零 ARC），由 `DispatchSourceUserDataAdd` 唤醒消费队列重采样与 `vDSP_rmsqv` 计算 |
| 热键 Worker 线程（独立 RunLoop） | `HotkeyService` | `WorkerSession` 独占 `CGEventTap` 与过滤状态，仅做 O(1) 判定后异步派发回 `@MainActor`，永不反向同步阻塞 |
| `Task.detached` / Actor | `ModelDownloader` / `OpenAIChatClient` / `CorrectionTraceLogger` | 模型分段拼装与流式 SHA-256、LLM HTTP/SSE 与诊断日志异步落盘 |

### 1.3 存储路径与权限模型

- **应用配置**：`~/Library/Application Support/VoiceTyper/config.yaml`（目录 `0700`、文件 `0600`，内部存储，无手动编辑入口）。
- **语音模型**：首次启动按固定 SHA-256 下载至 `~/Library/Application Support/VoiceTyper/models/`，不打入 `.app` 包。
- **权限与 Entitlements**：`macos/Resources/VoiceTyper.entitlements` 仅声明 `com.apple.security.device.audio-input = true`（满足 Hardened Runtime + Developer ID 下麦克风访问），不启用 App Sandbox、不加 JIT/unsigned-memory 例外；运行依赖麦克风、辅助功能、输入监控三项 TCC 授权。

---

## 2. 识别与后处理契约

跨平台共享同一数值与规则契约（任何变更必须同步评估 `windows/`，并遵守**规格先行**）：

- **音频规格**：16kHz、float32、单声道 PCM；短于 300ms 录音直接丢弃；单段硬上限 120s（`LocalASRSession.maxSessionSamples`）。
- **特征前端**：Kaldi HTK 80-dim log-mel fbank（`frame_length=25ms/400`、`frame_shift=10ms/160`、`preemph=0.97`、去直流、Hamming 窗、512 点 FFT 功率谱、`20–8000Hz`、无 dither）→ **LFR**（`m=7, n=6`，左补 3 帧、尾帧补齐，输出 `[T_lfr, 560]`）→ **CMVN**（解析 `am.mvn` 做 `(x + mean) * var`）；样本数 < 400 直接返回空串。
- **推理引擎**：唯一内置模型 **SenseVoice-Small**（ONNX int8，自带标点与 ITN，文件固定 SHA-256 校验，见 `dev-docs/research/fun-asr-nano-evaluation.md` 暂缓 Fun-ASR-Nano 决定）；钉死微软官方同源 **ONNX Runtime 1.24.2**（由 `macos/scripts/fetch_onnxruntime.sh` 拉取并校验 SHA-256 至 `macos/Vendor/onnxruntime/`，不入库）。开启 `session.disable_prepacking=1`（M4 实测常驻内存 ~800MB → ~510MB 零性能代价）、`disableMemPattern()`、`setInterOpNumThreads(1)`、`session.force_spinning_stop=1`、按 P 核数选 4–6 线程与长音频 arena 收缩。
- **文本后处理分层**：
  ```text
  FbankFrontend → LFR/CMVN → ORT(1.24.2)
    → CTC 解码（无词表贪心 / 有词表 CTCPrefixBeamSearch 热词偏置）
    → TextPostprocessor（识别金标准契约，绝不掺杂中英文空格或词汇替换）
    → VocabularyReplacer（离线幂等替换）
    → [可选 LLM 校对（附 <glossary> / <asr_hints> / <scene>）]
    → OutputFormatter（R8-F2 中英文自动加空格）
  ```
  *注：「改写与回复」及无选区「生成」跳过日常 `LLMCorrector`、`<asr_hints>`、个人词库 `<glossary>` 外发与 `OutputFormatter`。*
- **共享测试夹具（`macos/Tests/VoiceTyperTests/Fixtures/`）**：数值金标准 `fbank_*`、`lfrcmvn_reference.f32`、`speech_zh_en_mixed.wav`；共享规则用例 `text_format_cases.json`、`vocabulary_cases.json`、`ctc_hotword_cases.json`、`asr_hints_cases.json`、`assist_cases.json`（Windows 测试工程以 `Link` 直接复用）。

---

## 3. 已知不修限制

以下行为经实测与架构评估明确不修，记录在此防止重复提案（原 `§11.1` 有效项完整保留）：

1. **不做同 App 内的 AX 焦点元素身份校验**：`TextInsertionService` 仅按录音开始时的前台应用 `pid` 判断跨 App 焦点切换，不用 `CFEqual(AXUIElement)` 校验同应用内是否切换输入框。原因：跨查询 AX 元素身份稳定性依赖宿主 App 实现，误判会导致正常听写被拒插而退化为仅复制剪贴板，代价高于收益。（改写与回复路径在写回前单独做基于可读 Range/选中文本内容的复核，不可读时保守放行。）
2. **录音开始后存在 ~150–170ms CoreAudio HAL 设备启动延迟**：按下热键到硬件音频流吐出首帧存在固有 HAL 启动间隙（独立脚本 M4 实测 150–171ms；已落地 `AUHALCaptureEngine` 与拓扑缓存压掉软件侧延迟）。**明确否决常驻 Pre-roll（麦克风常开）**：与本项目"音频不常驻监听、仅录音期开麦"的隐私定位直接冲突；产品层通过 HUD 入场动效与引导文案「看到浮窗再开口」缓解。
3. **剪贴板兜底路径的固有边界**：网页内容区（`AXWebArea`）、浏览器/Electron/JetBrains/微信与改写原地替换均走剪贴板 + `⌘V` 粘贴；极慢目标应用若在 1s 恢复窗口后才读剪贴板可能读到恢复后的旧内容（结果保留在内存「最近结果」供找回）；原剪贴板带 `ConcealedType`/`TransientType`（如 1Password）时跳过备份与写回以保护密码管理器自动清空契约。
4. **已解除的历史限制（供回溯）**：
   - ~~finalize 超时无法中止在飞推理~~ → 3.6.6 切换至官方 ORT C API 1.24.2 后已封装 `RunOptionsSetTerminate`，松键与取消可即时中止在飞推理；120s 上限与按时长缩放看门狗继续兜底。
   - ~~`.recognizing` 阶段无法主动取消~~ → 已支持 `Esc` 立即取消并丢弃迟到回调（`HotkeyService.acceptsCancelWhenInactive`）。

---

## 4. 关键架构决策记录

| 编号 | 议题 | 现行结论与理由 |
| --- | --- | --- |
| D1 | 推理集成 | **纯 Swift + 官方 ONNX Runtime C API 1.24.2**（`ORTNative.swift` + `fetch_onnxruntime.sh`），放弃旧 ObjC SPM 封装，获取 `DisableMemPattern` 与 `RunOptionsSetTerminate` 且与 Windows 同源消除 argmax 漂移。 |
| D2 | 架构与系统覆盖 | **仅 Apple Silicon（arm64，macOS 14+）**，不兼容 Intel Mac。 |
| D3 | 模型与分发 | **唯一内置 SenseVoice-Small int8，不打入 App 包**，首启从 ModelScope 分段下载并校验固定 SHA-256（任何分段异常永久回落单连接）；暂缓 Fun-ASR-Nano。 |
| D4 | 配置目录与定位 | **`~/Library/Application Support/VoiceTyper/`**（与旧 `VoiceTyperClient` `~/.config/voice_typer/` 隔离）；`config.yaml` 定位为内部存储，不提供「打开配置目录」菜单，不做文件热重载。 |
| D5 | 预加载与空闲卸载 | **`preload_on_launch = true`** 且 **`idleUnloadMinutes = 0`（从不卸载）**，换取按热键零等待（~510MB 常驻可按需在设置调回定时卸载）。 |
| D6 | 热键模式与修饰键 | 显式二选一 **`hold`（默认）/ `toggle`**，否决短按/长按自动判别（避免误触升级为持续录音）；有辅助功能权限时用 `.defaultTap` 吞组合键主键与取消 `Esc`，`flagsChanged` 永不吞；单独修饰键 hold 模式按下即采、作为组合快捷键时静默丢弃。 |
| D7 | 音频采集与蓝牙保护 | 主路径 **CoreAudio `AUHALCaptureEngine`（仅开 Bus 1）+ 无锁 `SPSCAudioRingBuffer`**，异常无缝回退 `AVAudioEngine`；输入设备默认 `auto`（仅输出与输入同为蓝牙时改用内置麦，保 A2DP 音乐音质）。 |
| D8 | 插入与密码框保护 | 优先 AX 写入，**`AXWebArea` 及浏览器/Electron/JetBrains/微信直走粘贴**，`kAXValue` 限用于 `AXTextField`/`AXComboBox` 保护富文本与 Undo 栈；密码框与安全输入自动拒止听写且绝不发云端 LLM。 |
| D9 | HUD 渲染与「不显示」语义 | **严禁对 `NSVisualEffectView` 做 `layer.transform`**；HUD 保持完全鼠标穿透（`ignoresMouseEvents = true`）；「不显示」仅隐藏过程态，保留错误、无语音与主动复制提示。 |
| D10 | 版本更新 | 仅菜单手动「检查更新…」，**不引入 Sparkle、不做后台联网轮询**。 |
| D11 | 改写与回复边界 | 新装默认开启（`assist.enabled = true`，未配置 AI 时共享热键仅做零延迟只读 L1 保护选区，跳过 L2 剪贴板），遵循 `INV-1`–`INV-6`（零静默读屏、零指令污染、选区可编辑性硬上限、原地替换走 `replaceSelection` 一步撤销、回复与只读/无法确认走不抢焦点 `ResultCardController` + 顶部重复制按钮 + 关卡后 30s 剪贴板恢复）。 |
| D12 | 版本号口径 | 双端同步发布，当前源码版本号 **3.7.3**（CI `release.yml` 强制校验 `MARKETING_VERSION` 与 Windows `<Version>` 一致）。 |

---

## 5. 构建、签名与测试门禁

- **前置依赖与工程生成**：
  - 首次或清理后执行 `./scripts/fetch_onnxruntime.sh`（`build_xcode.sh` / `make macos-test` 自动调用）拉取并校验 ORT 1.24.2 至 `macos/Vendor/onnxruntime/`；
  - 凡增删移动 Swift 或资源文件，**必须**执行 `ruby macos/scripts/generate_xcodeproj.rb`（`make macos-project`）重生成 `VoiceTyper.xcodeproj/project.pbxproj`。
- **自底向上签名与打包（`macos/build_xcode.sh`）**：
  - Developer ID（`VOICETYPER_SIGN_IDENTITY`）下严禁 `--deep`，严格自底向上先签内嵌 `Contents/Frameworks/libonnxruntime.1.24.2.dylib`，再带 `VoiceTyper.entitlements` + `--options runtime` 签主 `.app`；可选公证并 `staple` 后再打 DMG（`ditto --noextattr`）与 ZIP（`ditto` 优先、`zip -ry` 回退 + 符号链接完整性自检）。未配置身份时默认 ad-hoc 签名。
- **测试分层与金标准门禁**：
  - **日常套件（无模型）**：`make macos-test`（及 PR CI `.github/workflows/macos-build.yml`），共享规则夹具缺失直接失败，依赖真实 SenseVoice 模型的用例在模型缺失时自动跳过。
  - **发版模型门禁（`.github/workflows/release.yml`）**：先跑完整无模型套件，再运行 `scripts/fetch_model.sh` 拉取固定 SHA-256 模型并设 **`VOICETYPER_REQUIRE_MODEL=1`** 强制执行 `EndToEndRecognitionTests`、`StreamingRecognitionTests`、`FbankParityTests/testLFRCMVNMatchesPythonReference`、`HotwordCompilerTests/testRealTokensSplitHanPerCharacterAndEnglishIntoRealPieces`（同时检查输出不含 `skipped (`）。
  - **金标准容差说明**：`FbankParityTests` 要求 `max‖Δ‖∞ < 1e-3`；`EndToEndRecognitionTests` 验收标准为**编辑距离 ≤ 2**（实测 Python wheel 与原生 ORT 在 50 层编码器浮点求和顺序存在良性跨构建差异，偶发在极模棱两可的单个 token 如大小写上翻转 argmax，并非逻辑缺陷）。
  - **Opt-In 离线评估**：`HotwordEvaluationTests` 仅在设置 `VT_HOTWORD_EVAL_DIR` 时运行，不进日常与发版门禁。

---

## 6. 近期演进与验证状态摘要

**3.7.0 · [意图评估与响应体验](../dev-docs/specs/007-intent-and-responsiveness/design.md)**　新增 120 条共享合成任务，区分意图、落地和错标保护。继续使用 AX 复核与既有音频参数。已做 Swift 语法和本地化键集静态核对，尚未在 Xcode 编译或运行。[实验与限制](../dev-docs/specs/007-intent-and-responsiveness/acceptance.md)。

**3.7.0 · [共享热键与结果保护](../dev-docs/specs/006-safe-assist/design.md)**　中断与再次切换会撤销待决选区读取，浮窗区分未确认选区和保留原文。异常结束或模式不明不自动改写，卡片按实际复制状态提示。已做 Swift 语法解析和本地化键集静态核对，尚待 Xcode 编译、单元测试和 Apple Silicon 真机验收。见[验证步骤](../dev-docs/verification/assist-mode.md)。

| 版本 / 批次 | 核心里程碑 | 权威规格 / 依据 | 当前验证口径（区分自动化与真机） |
| --- | --- | --- | --- |
| **3.5.2**（R8） | `OutputFormatter` 中英文空格、内存最近结果、`HotkeyEventFilter` 主动吞键、密码框保护、看门狗与事件驱动预览、松键 150ms 补录 | [001-ux-r8](../dev-docs/specs/001-ux-r8/design.md) | macOS 原生编译与单测通过；已随 3.5.2 发布 |
| **3.6.0–3.6.1**（VOC / R9 / R10） | 自定义词汇（CTC 热词前缀束搜索 + 离线替换 + LLM `<glossary>` + 词汇设置页）、参数保守收敛与下载器/正则加固 | [002-vocabulary](../dev-docs/specs/002-vocabulary/design.md) | 编译、单测与真实模型通过；四档偏置参数待真实录音离线校准 |
| **3.6.3**（R11 / `<asr_hints>`） | 局部声学低置信度备选（`τ = 1.15`）、默认关闭的独立本机 `CorrectionTraceLogger`、`AXWebArea` 跳过 AX | [003-asr-hints](../dev-docs/specs/003-asr-hints/design.md) · [trace-log](../dev-docs/specs/003-asr-hints/trace-log.md) | 双端实现与共享夹具完成；真实录音离线 Go/No-Go 评测与调参待完成 |
| **3.6.5**（HUD） | 紧凑三态药丸、9 柱中心对称滚动波浪、光学双层描边、单事务流体布局与 `nearCursor` 方向锁定 | [004-hud-redesign](../dev-docs/specs/004-hud-redesign/design.md) | macOS 原生编译与 36 项 HUD/定位/本地化单测通过；[真机观感核验](../dev-docs/specs/004-hud-redesign/design.md#41-macos-自动化与真机手工核验)待补齐 |
| **3.6.6**（预览优化） | 50ms 子窗检测、停口 200ms 补刷、句间 400ms 零推理固化、前导静音裁剪、9s 兜底滚窗、ORT C API 在飞推理中止 | 本总账 §1–§2 | 单测落地并随 3.6.6 发布；多句停顿手感按常规真机复核 |
| **3.6.7**（R12） | P0/P1 深度加固：尾音竞态、权限升级重装 tap、`AdaptiveVoiceDetector` 抗噪 VAD、120Hz `CADisplayLink`、无障碍全栈与 PR CI | 本总账 §1–§5 | macOS Apple Silicon 原生 397 项单测 + `VOICETYPER_REQUIRE_MODEL=1` 6/6 全过、0 警告；真机硬件清单按需复核 |
| **3.6.8**（P2 + Assist） | Fbank AMX 批处理、LLM 流式开关与 `<scene>`、`AUHALCaptureEngine` + `SPSCAudioRingBuffer`、热更新免重启 tap、Liquid Glass 抽象层；「听写 · 改写 · 回复」全套落地与术语统一 | [005-assist-mode](../dev-docs/specs/005-assist-mode/design.md) | P2 与早期改写已在 Apple Silicon 跑通 460 项单测 + 模型 6/6；3.6.8 合流收口（`assist_cases.json` 136 条）已完成 Linux 静态核验与 Windows 对等单测，macOS 原生测试依赖 CI/真机，双端真机验收见 [verification/assist-mode.md](../dev-docs/verification/assist-mode.md) |
| **3.6.9** | 双端版本号同步至 `3.6.9`（对齐 Windows 设置窗口修复与低延迟开麦批次） | `release.yml` 版本一致门禁 | 源码无 macOS 逻辑改动，版本号对齐校验就绪 |
| **3.7.0** | 共享热键与结果保护、意图评估与选区可靠性加固（异常响应拦截、多段选区与占位符守卫、可取消慢选区探测） | [006](../dev-docs/specs/006-safe-assist/design.md) · [007](../dev-docs/specs/007-intent-and-responsiveness/design.md) · [008](../dev-docs/specs/008-assist-reliability/design.md) | 已随 `v3.7.0` 发布；原生宿主与真机行为按清单持续验收 |
| **3.7.1** | 常驻稳定性与响应加固（首包/断流保护、麦测自动停表、冷启动静音裁剪修复）与双端三批对齐（多镜像下载、20 条独立历史窗、诊断面板、自适应多声道下混、2s 剪贴板恢复、就绪提示音与 CI 门禁） | [常驻稳定性审查](../dev-docs/reviews/desktop-stability-performance.md) · 本总账下方补充 | Linux 静态语法与双语本地化键集检查通过；macOS 原生编译、单元测试与 Apple Silicon 真机待 CI/真机验证 |
| **3.7.2** | 核心稳定性/安全加固、CI 门禁与双端对齐、连接预热/预热抢占/16 kHz 旁路/下混归一化与 Assist 本地保护细化 | [008](../dev-docs/specs/008-assist-reliability/design.md) · 本总账「核心加固、门禁对齐与性能优化补充（2026-12-27）」 | Linux 静态核验通过（141/141 文件同步与配平、`Strings+en.swift` 611 键零缺失）；macOS 原生编译、测试与真机待验收 |
| **3.7.3** | 五步首启 AI 引导与 `assist.enabled` 默认开启、方案 A 服务商解耦、多屏光标防漂移、结果卡复制与历史加词、嵌套热词 `anchorDepth` 与免补录提速、剪贴板/推理模型兼容及可观测性 2.0 | [009](../dev-docs/specs/009-ux-speed-observability/design.md) · 本总账「开箱 AI 引导、配置减负、低延迟与可观测性补充（2027-01-02）」 | macOS Apple Silicon 原生 `xcodebuild test` 539/540 通过（含真实模型金标准）、0 编译警告，`checks.yml` 全绿；多屏与权限续接真机观感待复核 |

## 选区与结果保护补充

见[可靠性规格](../dev-docs/specs/008-assist-reliability/design.md)。异常 JSON 不再视为正常完成，复制探测中来源或版本冲突停止任务。普通剪贴板恢复只标记自动生成，写回前先准备备份再复核。独立剪贴板与模拟响应定向测试通过。真实宿主与设备待验。

多段选区限制自动替换。提交保护区分口语、自纠和引文，并对翻译、校对类指令核对常见占位符。规则回归使用共享夹具，模型准确率和原生宿主行为待验。

首次激活无障碍树改为可取消的异步重试。慢探测和录音使用不同浮窗状态，单修饰键从按下时计防闪延迟。只读或不确定的改写提示保留原文，卡片仅在成功复制时提示粘贴。

## 常驻稳定性与响应加固补充（2026-12-15）

对照 [常驻稳定性与响应性能审查](../dev-docs/reviews/desktop-stability-performance.md) 完成可验证的稳定性与性能加固：系统锁屏/睡眠与正式开麦前自动停止设置页麦克风测试（不触发窗口创建，并增设 20s 忘关自动停表）；松键补录窗口遇系统中断立即取消补录定时器并停麦，保留松键前已完成音频；新增首包未到（6s）、收音断流（6s，持续零值 PCM 不误判；残缺改写指令不自动替换）、单调时钟 122s 兜底与尾包 4,800 样本门槛；修复冷启动/回暖时跨语音扩张静音裁剪区间导致的预览漏句；将异步选区探测纳入运行态忙闲判断（`isDictating` / `onSessionActivityChanged`），保护配置重载与热键录制；补齐终稿分段打点（`final_queue` / `asr_infer` / `asr_ui`）与流式助手主队列投递合并（`StreamPreviewCoalescer`）。已在 Linux 完成 Swift 括号配平与双语本地化键集静态核验，Xcode 原生编译、单元测试与 Apple Silicon 真机复测待执行。

## 双端对齐与体验优化补充（2026-12-15）

完成跨平台功能对齐与加固（批次 1–3）：剪贴板默认恢复延迟双端统一至 2 秒；AUHAL 与 AVAudioEngine 双路径升级为与 Windows 同算法的自适应多声道下混（`AdaptiveMultichannelDownmixer`）；菜单栏「开机自启」补齐 SF Symbol 图标；`OpenAIChatClient` 补齐结构化墙钟总超时，`HotkeyService` 将 `.scrollWheel` 纳入单修饰键取消事件；`ModelDownloader` 接入 ModelScope / HuggingFace / hf-mirror 多镜像自动回退与 HTTP 200 Content-Range 校验；历史容量扩容至 20 条并新增独立历史窗口；设置页补齐「诊断与最近耗时」、API Key 显示切换、`llmMaxTokens`、麦克风测试 3s 无声提示、HUD 位置预览与可选 `ui.ready_sound` 就绪提示音；`KeychainStore` 引入进程内只读缓存、`AudioCaptureService` 补齐 30ms 峰值保留电平节流、`ASRService` 加载后空闲预热、`SelectionCaptureService` 写前 PID/只读复核与超大选区预检、`FocusGeometry` 网页 TextMarkerRange 光标回退、`ResultCardController` 系统显示/无障碍变化监听，以及 CI 工程文件同步与六处版本号门禁。受限于 Linux 环境无 Swift/Xcode，macOS 侧仅完成了静态语法/括号配平与 100% 双语本地化键集检查，原生 Xcode 编译、单元测试与 Apple Silicon 真机验收仍待执行。

## 核心加固、门禁对齐与性能优化补充（2026-12-27）

- **稳定性与安全**：修复 `AUHALCaptureEngine` 未 resume 唤醒源释放崩溃并新增采样率突跳监听；`AudioCaptureService` 回退路径改为每轮 tap 独占缓冲；`OpenAIChatClient` 禁用重定向、分离 SSE 线协议（8 MB）与正文上限、补齐非流式字节与总超时；`LLMAssistant` / `LLMCorrector` 收紧标签转义（含 `<think>` 与带属性标签）及大小写剥离；`UpdateChecker` 限定官方仓库路径并拒绝 `userinfo`；`SelectionCaptureService`、`TextInsertionService`、`HotkeyService`、`MultiHotkeyEventFilter`、`VoiceTyperController`、`ResultCardController` 与 `SettingsViewModel` 完成并发与边界加固。
- **CI 与双端对齐**：新增 [checks.yml](../.github/workflows/checks.yml) 静态门禁；`generate_xcodeproj.rb` 保留 `Package.resolved`；`fetch_model.sh` 补齐镜像回退与碎片清理；`build_xcode.sh` 校验 `Info.plist` 与提示词；更新 `THIRD_PARTY_LICENSES.txt`；对齐未配置快捷菜单跳设置、本机回环免 Key、`maxTokens`/`timeout` 上限与自定义空闲卸载分钟展示。
- **性能与 Assist 判定**：共享 `OpenAIChatClient.warmUp`（30s 节流无密钥 `HEAD /`）并在录音开始时预热；`ASRService` 支持会话抢占加载后静音预热；`AUHALCaptureEngine` 原生 16 kHz 旁路 `AVAudioConverter`；`SelectionCaptureService` 菜单栏优先探测索引 3 并先查 `AXLengthForTextMarkerRange`；`AdaptiveMultichannelDownmixer` 底噪门限升至 `1e-3` 并按块时长归一化 EMA（`tau = 0.0144 / 0.12 / 0.0232`）；按 [008 规格](../dev-docs/specs/008-assist-reliability/design.md) 细化占位符、编辑动词、分隔线豁免、围栏代码、`<output>` 保护、`\u3000` 缩进与首部 `<think` 流式缓冲。
- **验证口径**：S/E（Linux 静态核验）：`project.pbxproj` 双向同步 141/141、Swift 括号配平与 `Strings+en.swift` 键集/占位符/风格检查通过、`test_eval_desktop.py` 2/2 通过、双端提示词逐字节一致；C/V（macOS 原生 Xcode 编译、单元测试、`VOICETYPER_REQUIRE_MODEL=1` 与 Apple Silicon 真机）待执行。

## 开箱 AI 引导、配置减负、低延迟与可观测性补充（2027-01-02）

对照 [009 规格](../dev-docs/specs/009-ux-speed-observability/design.md) 完成双端体验、性能与健壮性迭代：

- **开箱体验与配置解耦**：`assist.enabled` 新装默认开启并升级五步首启引导（新增「AI 增强」一站式预设配置、欢迎页实时下载进度与输入监控一键重启续接）；方案 A 解耦主服务商连接输入与 `llm.enabled`，修复跨页未保存草稿隔离并折叠高级参数；`AssistLLMResolver` 贯通本机回环免 API Key（空 Key 省略 `Authorization` 头）；拆分 `ResultCardController.swift`（新增可点击「复制」按钮）与 `HistoryWindowController.swift`（新增「添加为词汇…」直达并支持无 `heard` 直接加新词）；`HUDAnchorResolver` 在 `nearCursor` 回退鼠标时锁定焦点窗口所在屏幕防双屏漂移，HUD 等待 >2s 动态读秒，提示音补齐 150ms 防闪门禁。
- **速度、热词与系统健壮性**：`TopologyCache` 放宽至事件失效驱动（60s 兜底 TTL）并预热 `ReadyCuePlayer`；`ContextGraph` 采用 `anchorDepth` 修复嵌套长热词偏置归零，`CTCPrefixBeamSearch` 合并单遍 256-block SIMD 扫描，`VocabularyReplacer.reconcileHints` 支持邻接 alias 重锚定；非蓝牙输入在停口静音补刷完成后智能跳过 150ms 松键补录；剪贴板快照移除首项为空豁免严守 16MB 硬上限并增设 L2 150ms 迟到写看护；独立热键在整行复制 IDE 空选区跳过 L2 复制，兼容 Dvorak 结果卡粘贴键码与组合键 HID 主键释放判定；`OpenAIChatClient` 适配 OpenAI `o1/o3/o4/gpt-5` 协议与思考模型预算，`ResultDisposition.isExplicitReply` 保留句末问号信号并泛化称谓代拟保护。
- **零文本可观测性 2.0 与门禁**：`DictationMetrics` 新增量化 `AudioLevelBucket`（峰值/底噪）与 `scene`，升级 `briefLine()`、`RecentMetricsHistory` 滚动 P50/P95 统计与含完整 `summaryLine()` 的 `DiagnosticsReport`；`checks.yml` 补齐 `LP()`、Windows L10n 与完整工程资源同步门禁。
- **验证口径**：S/C/E（macOS Apple Silicon 原生，macOS 15.8.3 / Xcode 26.3）：`checks.yml` 全套门禁通过（143 Swift 文件同步、637 L10n + 7 LP 键零缺失、`test_eval_desktop.py` 4/4），原生 `xcodebuild test` **540 项测试（含真实 SenseVoice 模型端到端与流式金标准）539 通过、1 项可选热词离线评估按预期跳过、0 失败、0 编译警告**；V（多显示器光标、权限重启续接与多宿主交互观感）待真机手工复核。
