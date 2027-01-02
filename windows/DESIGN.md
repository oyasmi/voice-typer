# VoiceTyper Windows 架构总账

> **定位**：本文是 `windows/`（.NET 10 + WinForms，Windows 10 1809+ / 11，x64 & arm64）的现行架构权威总账（当前版本 **3.7.3**）。跨平台规格见 [dev-docs/specs/](../dev-docs/specs/README.md)，遗留项与已否决方案见 [windows-review-history.md](../dev-docs/reviews/windows-review-history.md)，真机验收清单见 [verification/windows.md](../dev-docs/verification/windows.md) 与 [verification/assist-mode.md](../dev-docs/verification/assist-mode.md)。

---

## 1. 当前架构、目录与线程模型

VoiceTyper Windows 为**单进程、前后端一体、默认完全离线**的托盘桌面应用，不依赖 Python 或独立服务端，不引入 WPF。

### 1.1 模块所有权与目录归属（`windows/`）

```text
TrayApplicationContext
  └── AppCoordinator（UI 线程；装配、显示状态、配置事务、双密钥槽缓存、托盘 / HUD / 设置 / 引导接线）
        ├── ReadinessPolicy           纯函数：模型 / 下载 / 暂停 / 听写事实 → 显示状态、热键门禁、引擎动作
        ├── ModelDownloadOrchestrator 分段并发下载、进度测速、退避自动重试与失败说明（底层 ModelDownloader）
        ├── AsrService                引擎生命周期（定位 → 加载 → 会话租约 → 空闲卸载）；AsrPump 串行执行
        ├── TextInsertionService      应用级唯一（重建控制器不丢剪贴板 PendingRestore 与 30s 延迟恢复状态）
        ├── CorrectionTraceLogger     默认关闭的本机独立 JSONL 诊断记录（%TEMP%\VoiceTyper\）
        └── VoiceTyperController      一次听写 = 一个 Utterance，唯一收尾入口 Finish()
              ├── HotkeyService       单 WH_KEYBOARD_LL 钩子 + MultiHotkeyCoordinator（双槽 + 结果卡片热键）
              ├── AudioCaptureService 薄封装 AudioClient/AudioCaptureClient + 15s 热保持 + ReadyCuePlayer
              ├── SelectionCaptureService L1 原生 COM UIA（UiaMtaWorker）+ L2 安全 Ctrl+C + 三档置信度
              ├── LlmCorrector / LlmAssistant（共用 OpenAiChatClient HTTP/SSE 内核）
              └── LocalAsrSession     预览（AdaptiveVoiceDetector + 停口补刷 + 固化）/ 终稿 / 校对；回调均在 UI 线程
```

| 目录 | 核心模块 |
| --- | --- |
| `App/` | `AppCoordinator`（状态统一由 `ReadinessPolicy.Decide` 与控制器事件在 UI 线程驱动；破坏性操作门禁以 `HasActiveDictation` 为事实源；缓存双 DPAPI 密钥槽与 `_configGeneration` 使二次打开设置窗跳过冗余重载） |
| `Core/` | `VoiceTyperController`、`AppConfig` / `AssistConfig` / `AssistRouting` / `ResultDisposition` / `VocabularyConfig`、`ConfigStore`（含 `rewrite: → assist:` 四态迁移）、`SecretStore`（DPAPI 主槽与独立槽懒迁移）、`VocabularyReplacer`（确定性线性 NFA 匹配）、`OutputFormatter`、`RecognitionHistory`（正交 `ResultSource × ResultKind`）、`DictationMetrics`（零 `string` 反射红线）、`DictationAbstractions` |
| `Asr/` | `SenseVoiceEngine`（ORT 1.24.2 CPU EP 零拷贝 Span）、`FbankFrontend`（`Vector<float>` SIMD 功率谱与梅尔点积 + 512 点 radix-2 FFT）、`LfrCmvn`、`CtcDecoder`、`Hotword/`（`HotwordCompiler`、`ContextGraph`、预分配复用的 `CtcPrefixBeamSearch`）、`AcousticHintExtractor`、`RecognitionBuffer`（9s 兜底滚窗、RTF 自校准 6–9s、支持 `ReadOnlySpan<float>` 写入）、`AdaptiveVoiceDetector`、`LocalAsrSession`、`AsrService`、`AsrPump`、`ModelLocator`、`ModelDownloader` |
| `Llm/` | `OpenAiChatClient`、`LlmCorrector`、`LlmAssistant`、`AppSceneCategory`、`LlmProviderPreset`（5 家服务商预设）、`CorrectionTraceLogger` |
| `Services/` | `AudioCaptureService`（薄封装 `NAudio.CoreAudioApi.AudioClient`/`AudioCaptureClient`，20ms 共享事件缓冲 + `ArrayPool<byte>` 零分配 + 零指示灯预激活 `PrewarmForStart` + 15s 热保持）、`AudioDeviceCatalog`（轻量 `ListCaptureDeviceNames()` 后台异步枚举）、`ReadyCuePlayer`（48ms 内存 WAV `PlaySoundW` 异步提示音）、`HotkeyService` / `HotkeyStateMachine` / `MultiHotkeyCoordinator`、`SelectionCaptureService`（`.Uia.cs` 原生 COM `UIAutomationCore.dll` 工作线程 + `.Interop.cs` 声明 + L2 安全 `Ctrl+C` + 三档置信度，零 WPF）、`TextInsertionService`、`MicPermissionProbe`、`UpdateChecker` |
| `UI/` | `RecordingHud` + `HudWaveformModel` + `HudTextLayout`（Fluent 9 柱滚动波浪与 `Preparing` 反差）、`ResultCardForm` + `ResultCardLayout` + `FluentReadingViewport`（深炭无原生白滚动条 + 覆盖式胶囊滚条）、Fluent 2 `SetupForm`（`.Layout` / `.Assist` / `.Vocabulary`）+ `FluentSettingsTheme`（浅/深/高对比度 + DWM 标题栏融色）+ `FluentSettingsControls`（`WrapLabel`、`FluentNumericUpDown` 未提交编辑解析等）+ `SettingsStack` + `SettingsField` + `MicTestPanel`、`OnboardingForm`（Fluent 2 四步 +「一键三用」卡）、`RecognitionHistoryForm`、`TrayController` |
| `Support/` | `UiDispatcher`、`NativeMethods`（`WM_SETREDRAW`、`DWMWA_*`、`SCROLLINFO`/`PARAFORMAT2` 等）、`Constants`、`AppLog`、`Localization/Strings.en.cs` |

### 1.2 线程归属表

| 线程 | 所有者 | 职责与约束 |
| --- | --- | --- |
| UI（STA，WinForms 消息泵） | `Program` | 协调器、控制器、会话回调、托盘/HUD/结果卡片/设置/引导、剪贴板读写与 `SendInput`；业务状态仅在此读写，其他线程经 `UiDispatcher.Post`/`PostAsync` 投递 |
| `VoiceTyper.HotkeyHook`（自带消息循环） | `HotkeyService` | 唯一 `WH_KEYBOARD_LL`/`WH_MOUSE_LL` 钩子、双槽与卡片按键过滤、30s 健康自愈、250ms 卡键看门狗；回调只做 O(1) 判定后 `PostAsync` 回 UI |
| `VoiceTyper.AudioControl`（MTA） | `AudioCaptureService` | 端点解析、零指示灯预激活、`AudioClient` 初始化/启停/热保持超时回收与释放；全部 WASAPI 控制操作串行于此 |
| `VoiceTyper.AudioCapture`（`AboveNormal`） | `AudioCaptureService` | 响应 WASAPI 事件驱动 `AudioCaptureClient.GetBuffer`，`ArrayPool<byte>` 零分配拉包、下混重采样与电平计算；15s 热保持待命期仅丢弃包、绝不缓存音频 |
| `VoiceTyper.AudioDelivery` | `AudioCaptureService` | 按锁序派发 `OnChunk` / `OnTailChunk` 至控制器再投递回 UI |
| `VoiceTyper.UiaSelectionWorker`（MTA） | `SelectionCaptureService` | 单一长寿命 COM 工作线程（`CUIAutomation8` / `IUIAutomation2` 80ms 事务超时），负责 L1 四级选区探测、三档可编辑性判定与写前 50ms 内容复核；队列消费丢弃已过期任务 |
| `VoiceTyper.AsrPump`（`AboveNormal`） | `AsrService` | 串行执行模型加载/卸载、词汇编译、预览/终稿/自校准；`_engineLock` 仅保护引用，跨线程唯一可调成员为 `IAsrEngine.Abort()`（每次新推理前 `ResetAbort()`） |
| `VoiceTyper.ClipboardPrefetch`（STA） | `TextInsertionService` | 识别阶段异步预备份用户原剪贴板，插入前按剪贴板序列号校验 |
| 线程池 / 系统事件线程 | `SystemEvents` / CLR | LLM HTTP/SSE、模型下载、后台设备枚举、锁屏/睡眠/会话切换通知（均 `PostAsync` 回 UI） |

---

## 2. 识别、音频与分发契约

- **识别引擎与共享夹具**：与 macOS 严格对齐 **ONNX Runtime 1.24.2**（`Microsoft.ML.OnnxRuntime`，仅 CPU EP）与 **SenseVoice-Small int8**；fbank / LFR / CMVN / CTC 热词前缀束搜索 / `<asr_hints>`（`τ = 1.15`） / `TextPostprocessor` / `VocabularyReplacer` / `OutputFormatter` / `LlmAssistant` 均与 macOS 共用 `macos/Tests/VoiceTyperTests/Fixtures/`（由 `VoiceTyper.Tests.csproj` 以 `Link` 无条件引用），数值金标准误差 `< 1e-3`，端到端编辑距离 `≤ 2`。
- **目录与密钥隔离**：配置存 `%APPDATA%\VoiceTyper\config.yaml`（可漫游），模型存 `%LOCALAPPDATA%\VoiceTyper\models\`（不漫游，固定 SHA-256 校验，`.part` 长度续传）。API Key 使用 DPAPI 独立文件：日常校对主槽 `llm_api_key.dat`，改写与回复独立槽 `assist_llm_api_key.dat`（Entropy `com.voicetyper.app.assist_llm_api_key`，懒迁移自旧 `rewrite_llm_api_key.dat` 并在回读逐字节一致后删旧槽）。
- **分发形态**：`net10.0-windows` 框架依赖发布（`SelfContained=false`，依赖系统 `.NET 10 Desktop Runtime`）+ `PublishReadyToRun=true` + 仅引 `NAudio.Wasapi`，同时产出 `win-x64` 与 `win-arm64` 便携 ZIP 与 Inno Setup 安装器（详见 [dev-docs/research/windows-packaging.md](../dev-docs/research/windows-packaging.md)）。

---

## 3. 已知限制与红线不变量

修改任何 Windows 代码前必须核对以下六条红线与 [windows-review-history.md](../dev-docs/reviews/windows-review-history.md)：

1. **输入框 / 密码框类型检测已回滚（严禁重提）**：3.6.1 已彻底移除 UI Automation 输入框类型门禁与 WPF 引用（原 §35）。实测中大量普通输入框因 UIA 属性缺失或超时返回未知而阻断上屏；现行行为为跨窗口切走时仅复制剪贴板，同窗口内按当前焦点尝试粘贴，密码框粘贴行为由目标应用决定。改写与回复中的 `GetWindowLong(ES_READONLY)` 绝不查 `ES_PASSWORD`，也不阻断普通听写。微信 4.x 的系统光标确认（D8）不是该门禁的回归：它只在正面证据成立时放行原地改写，从不阻断听写或上屏。
2. **HUD 圆角互斥不变量（`HudCornerStrategyTests` 强锁定）**：Win11 上对 `SetLayeredWindowAttributes` 半透明分层窗口启用 `DWMWCP_ROUND` 会导致客户区不合成（只剩顶部细线）。必须严守：
   - **半透明分层窗口（`Opacity < 1`）**：显式 `DWMWCP_DONOTROUND` + `DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE`，走 Region 裁剪 + 自绘双层 Fluent 描边；
   - **不透明窗口（`Opacity = 1`，含非分层 `ResultCardForm`）**：优先 Win11 `DWMWCP_ROUND`（失败回退 Region）；
   - **严禁引入 `UpdateLayeredWindow`**（已否决）且不得破坏 `_useDwmRoundCorners` 互斥切换逻辑。
3. **剪贴板恢复与结果卡片 30 秒延迟恢复不变量**：
   - 文本插入维持剪贴板 + `SendInput(Ctrl+V)`（`SendInput` 成功 ≠ 目标已粘贴；1s 恢复窗对极慢应用属固有限制）；使用系统级排除格式（`ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory` / `CanUploadToCloudClipboard`）避开 Win+V 历史与云剪贴板，并经 `_lastSelfExcludedSequence` 防止 L2 自锁；连续粘贴经 `PendingRestore` 继承用户最初快照。
   - `ResultCardForm`（`WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`）不抢焦点、无「复制」按钮；显示期间监听纯 `Ctrl+V` 放行粘贴并同步自动关窗，**30 秒剪贴板自动恢复从关窗时起算**（受序列号守卫保护）；改写 L2 复制严格屏蔽终端进程（防 `Ctrl+C` 杀进程）与密码管理器。
4. **设置页 `WrapLabel` 折行截断约束（原 §45 核心红线）**：`WrapLabel` 的可用宽度只能取本次 `GetPreferredSize(proposedSize)` / `SetBoundsCore` 参数或宿主显式 `MaximumSize`，**严禁在 `SetBoundsCore` 中回写 `MaximumSize`**（框架赋值 `MaximumSize` 会用旧边界重入 `SetBoundsCore` 将宽度冻结在初始值，在 200% DPI 下截断标题与说明文字）。由 `SetupFormTests` 自动回归断言锁定；数字框编辑采用 `FluentNumericUpDown.UncommittedValue` 防输入中途夹逼重置。
5. **15 秒连续听写热保持与单帧设置页红线（HEAD `c8a1a9d`）**：
   - **零常驻预录（不做 2D Pre-roll）**：`audio.keep_warm`（默认 `true`）仅在正常完成一次听写后保持采集流 15 秒，待命期采集线程仅 `GetBuffer` + `ReleaseBuffer` 丢包、**零拷贝且绝不缓存任何音频样本**；
   - **选区拒止绝不开麦（`INV-5`）**：选区探测期间并发执行的 `PrewarmForStart` 只激活设备读 `MixFormat`，绝不调用 `Initialize`/`Start`（零麦克风指示灯，`StartCount == 0`）；
   - **即时彻底释放**：15 秒超时、取消/误触/手势作废、锁屏/睡眠、暂停听写、开始麦测、设备拓扑变更或退出时均立即释放活跃流；
   - **设置页单帧切换**：分页切换、首显与折叠展开包裹可重入 `WithRedrawFrozen`（`WM_SETREDRAW` + 滚动条宽度二次收敛），且标签使用显式不透明纯色 `BackColor` 避免伪透明重绘风暴。
6. **权限、蓝牙、推理与真机覆盖边界**：管理员提权窗口受 UIPI 拒绝 `SendInput`（检测 `TokenElevation` 后降级复制并明确提示）；蓝牙耳机输入输出同为蓝牙时按 `auto` 策略切内置麦防切 HFP；仅 CPU EP 推理；**Windows x64 尚未完成系统性整体真机验收，arm64 与多 DPI 场景均未真机实测**。

---

## 4. 关键架构决策记录

| 编号 | 议题 | 现行结论与理由 |
| --- | --- | --- |
| D1 | UI 栈与主题 | **WinForms + 轻量自绘 Win11 Fluent 2 控件集**（`SystemColorMode.System` 浅/深/高对比度 + DWM 标题栏融色），不引入 WPF/WinUI 3，不搞 IL 裁剪。 |
| D2 | 运行时与 ORT | **`net10.0-windows` 框架依赖 + ReadyToRun**；钉死 **ORT 1.24.2（CPU EP）** 与 macOS 同源，避免 argmax 差异；自写 512 点 radix-2 FFT + `Vector<float>` SIMD。 |
| D3 | 版本号 | 与 macOS 严格同步，当前版本 **3.7.3**（`VoiceTyper.csproj`、`app.manifest`、`build.bat`、`VoiceTyper.iss` 四处一致）。 |
| D4 | 目录与密钥 | 配置 `%APPDATA%\VoiceTyper\`、模型 `%LOCALAPPDATA%\VoiceTyper\models\`（防 240MB 漫游）；DPAPI 独立文件槽（主槽 + 改写独立槽）。 |
| D5 | 文本插入与热键 | 维持**剪贴板 + `SendInput`**（UIA 跨生态写入不可靠）；默认热键为单独的**右 Ctrl**（Windows 拿不到 Fn 扫描码）；单钩子线程驱动双槽互斥与卡片热键。 |
| D6 | 空闲卸载与预加载 | 与 macOS 统一：**`preload_on_launch = true`**、**`idleUnloadMinutes = 0`（从不）**；卸载后可选 `SetProcessWorkingSetSize` 归还工作集；预览窗口首次按 RTF 自校准 6–9s。 |
| D7 | 低延迟采集与热保持 | 弃用高开销 `WasapiCapture` 包装，改薄封装 **`AudioClient`/`AudioCaptureClient`**（20ms 缓冲 + 零指示灯预激活）+ 可关的 **15s 连续听写热保持**（`audio.keep_warm`）+ 可选内存 WAV **就绪提示音**（`ui.ready_sound`，默认 `false`）。 |
| D8 | 改写与回复边界 | 新装默认开启（`assist.enabled = true`，未配置 AI 时共享热键仅做快速只读 L1 保护选区，跳过 L2 与慢激活），遵循 `INV-1`–`INV-6`；L1 用原生 COM UIA（`Document` 只读启发式仅限浏览器进程），结果卡片用 `ReadingRichTextBox` + 裁剪隐藏原生滚动条 + `FluentOverlayScrollBar` + 顶部重复制按钮。完全不暴露 UIA 的微信 4.x（`weixin`）在 L2 命中后以系统光标确认输入焦点（`AS-D30`）：光标存活可见才判 `editable`，写回前复核光标仍存活；只放行原地替换，不阻断上屏。 |
| D9 | 有意平台分歧 | 与 macOS 保持一致契约，但保留合理平台差异：无 TCC 权限门（改由 UIPI 提权检测）、`.part` 长度续传、系统级剪贴板排除格式、托盘/设置侧栏 7 页（含独立「模型」「历史」入口），界面术语已与 macOS 统一为「智能校对」与「改写与回复」。 |

---

## 5. 构建、发布与测试分层

- **构建与打包**：
  - Windows 本机：`cd windows && dotnet restore && dotnet test && build.bat`（产出 `win-x64` / `win-arm64` 便携包与 Inno Setup 安装器，经 `scripts/verify_publish.ps1` 校验拒绝共享运行时与冗余 DLL）。
  - Linux / macOS 交叉检查：`make windows-check`（自动开启 `-p:EnableWindowsTargeting=true`）与 `make windows`（交叉发布至 `windows/dist-cross/`）；纯逻辑单测变通跑法见 [DEVELOPMENT.md](DEVELOPMENT.md)。
- **三层测试与 CI 门禁**：
  - **Fast（`Category!=Model&Category!=OptIn`）**：由 `.github/workflows/windows-build.yml` 在 push `master` 与 PR 按路径运行（含 WinForms STA `SetupFormTests`、`HudCornerStrategyTests`、`RecognitionHistoryFormTests` 与浅/深色中英文设置页预览）；共享夹具缺失直接失败。
  - **Model（`Category=Model`）**：含 `EndToEndRecognitionTests`、`StreamingRecognitionTests`、LFR/CMVN 与无关热词回归；`.github/workflows/release.yml` 在 Windows 原生 runner 先跑 Fast，再 `scripts/fetch_model.ps1` 并设 `VOICETYPER_REQUIRE_MODEL=1` 强制全部执行不得跳过。
  - **OptIn（`Category=OptIn`）**：真实网络下载测试（`VOICETYPER_VERIFY_DOWNLOAD=1`）与热词离线评估，不进 CI。

---

## 6. 近期演进与验证状态摘要

**3.7.0 · [意图评估与响应体验](../dev-docs/specs/007-intent-and-responsiveness/design.md)**　新增 120 条共享合成任务，区分意图、落地和错标保护。提前登记会话以推迟冷启动校准，开麦取消在锁外释放。复核选区与目标、按序列号复用卡片备份，预览按会话缓存测宽。Windows Release 交叉构建通过，384 项定向纯逻辑测试连续三轮通过，不含原生窗口测试。[实验与限制](../dev-docs/specs/007-intent-and-responsiveness/acceptance.md)。

**3.7.0 · [共享热键与结果保护](../dev-docs/specs/006-safe-assist/design.md)**　选区读取改为异步等待，中断、松键、Esc 与切窗均可阻止迟到启动。单修饰键组合操作不取消助手，延后写回在备份和修饰键就绪后复核选区。合并流式预览刷新，异常结束或模式不明不自动改写，卡片按实际复制状态提示。Linux 上 .NET 10 交叉构建和 308 项定向逻辑测试通过，原生钩子、设备、剪贴板和混合 DPI 尚待验收。见[验证步骤](../dev-docs/verification/assist-mode.md)。

**3.7.0 · 微信输入框原地改写**　微信 4.2.1.52 实测为 Qt 空壳加自绘渲染：UIA 与 MSAA 下只有主窗口和渲染子窗格两个节点，`WM_GETOBJECT` 无响应，输入框与聊天消息无法凭无障碍信号区分，此前一律判 `uncertain` 出结果卡片。改为 L2 命中后读取前台线程的系统光标（`GetGUIThreadInfo`：句柄存活且 `GUI_CARETBLINKING` 置位）作为「文本输入持有键盘焦点」的正面证据，判 `editable` 原地改写；写回前复核光标仍存活。仅 `weixin` 生效。Windows 10 x64 本机 Debug 构建 0 警告 0 错误；新增纯逻辑、控制器路径与真实 Win32 光标生命周期原生测试，Fast 套件 703 通过、0 失败、1 跳过（既有的设置页预览渲染）。真机只读采样确认输入框聚焦时光标存活；**选中文字态的光标状态、聊天消息选中态光标消失、原地替换与一步撤销尚未真机验证**，验收步骤见 [verification/assist-mode.md](../dev-docs/verification/assist-mode.md)。

| 版本 / 批次 | 核心里程碑 | 权威规格 / 追踪 | 代码与自动化 | Windows x64 / arm64 真机 |
| --- | --- | --- | --- | --- |
| **3.5.x**（R8 / W5） | 独立钩子线程、剪贴板后台备份、锁屏恢复、中英文空格、右 Ctrl 默认热键、快捷历史与 `ReadinessPolicy` 拆分 | [001-ux-r8](../dev-docs/specs/001-ux-r8/design.md) · [评审历史](../dev-docs/reviews/windows-review-history.md) | Windows/Linux 测试通过 | 未完成系统性整体验收（见 [verification/windows.md](../dev-docs/verification/windows.md)） |
| **3.6.0–3.6.1**（VOC / 回滚） | 自定义词汇双端移植与词汇页、热词参数收敛、150ms 补录（A6）；**回滚输入框类型检测**并去 WPF | [002-vocabulary](../dev-docs/specs/002-vocabulary/design.md) · 本总账 §3 | 交叉编译与非 STA 测试通过 | 未验证（含热词真实录音校准） |
| **3.6.3–3.6.6**（Hints / HUD / 预览） | `<asr_hints>`（`τ = 1.15`）与 `CorrectionTraceLogger`；Fluent 9 柱 HUD；50ms 子窗、停口补刷、句间固化与 9s 滚窗 | [003-asr-hints](../dev-docs/specs/003-asr-hints/design.md) · [004-hud-redesign](../dev-docs/specs/004-hud-redesign/design.md) | 交叉编译与非 STA 测试通过 | 未验证（含 Win11 双圆角与多 DPI 观感） |
| **3.6.7–3.6.8**（R12 / P2 / Assist / Fluent 2） | 抗噪 VAD、LLM 鲁棒/流式/`<scene>`、Fbank SIMD；「听写 · 改写 · 回复」全套（`assist_cases.json` 136 条）、无白条 `ResultCardForm`；Win11 Fluent 2 深浅色设置窗与 5 预设 | [005-assist-mode](../dev-docs/specs/005-assist-mode/design.md) | Linux 交叉编译 0 错 0 警；纯逻辑测试全过；STA 靠 Windows CI | 未验证（12 项流 + 15 类应用矩阵见 [verification/assist-mode.md](../dev-docs/verification/assist-mode.md)） |
| **3.6.9**（`1fb3fb1` / `0dc339a`） | 修复 200% DPI `WrapLabel` 折行截断（§3 红线 4）、数字框编辑中途防重置、`ListCaptureDeviceNames` 后台设备枚举（U-05）与打开延迟优化 | 本总账 §3 | Linux 交叉编译 0 错 0 警；非 STA 609/609 通过；STA 含新增回归待 CI | 未验证 |
| **3.7.0** | 设置页 `WM_SETREDRAW` 单帧切页与不透明纯色标签；薄封装 `AudioClient` 20ms 低延迟、选区并行预激活、15s 热保持（A7 `audio.keep_warm`）与就绪提示音（`ui.ready_sound`）；006/007/008 意图与选区结果保护、微信输入框原地改写 | 本总账 §1 / §3 · [008](../dev-docs/specs/008-assist-reliability/design.md) | Linux 交叉编译 0 错 0 警；纯逻辑测试通过；STA 与真机待验证 | 待真机实测（切页流畅度、`warm=1 init=0ms`、15s/锁屏/取消后麦标熄灭与提示音、微信原地改写） |
| **3.7.1** | 常驻稳定性与低负载加固（取消即释放热保持、启动/首包/断流超时、线性 NFA 词表替换、零分配送音）与双端三批对齐（Esc 中止终稿、2s 剪贴板恢复与安全防回写、自适应多声道下混、词库搜索导入导出、历史深色与高对比度、非热键原地热更新、无障碍与 CI 门禁） | [常驻稳定性审查](../dev-docs/reviews/desktop-stability-performance.md) · 本总账下方补充 | Linux 交叉编译 0 错 0 警；非 STA 纯逻辑单测全过；STA 靠 Windows CI | 待真机实测（含 WinForms STA、多 DPI、钩子/硬件与 24h/72h 常驻） |
| **3.7.2** | 核心稳定性/安全加固、UIA 无障碍与 CI/打包门禁、连接预热/校准抢占/16 kHz 旁路/下混归一化与 Assist 本地保护细化 | [008](../dev-docs/specs/008-assist-reliability/design.md) · 本总账「核心加固、无障碍、门禁与性能优化补充（2026-12-27）」 | Linux `make windows-check` 0 错、`win-x64`/`win-arm64` 交叉发布通过、非 STA 纯逻辑 763/763 通过 | 待真机实测（WinForms STA、多 DPI、钩子/硬件、热保持与 arm64） |
| **3.7.3** | 五步首启 AI 引导与 `assist.enabled` 默认开启、幽灵草稿根治与服务商解耦、ORT 3 项优化/自校准抢占修复/零 LOH 前端、尾音与蓝牙修复、多屏防漂移、待插入/钩子/终端保护及可观测性 2.0 | [009](../dev-docs/specs/009-ux-speed-observability/design.md) · 本总账「开箱 AI 引导、配置减负、ORT/音频对齐与可观测性补充（2027-01-02）」 | `checks.yml` 全套门禁（160 C# 文件配平、625 `L10n` + 8 `L10n.P` 键、内置 `ChineseSimplified.isl`）通过；Windows 编译与单测由 Release CI 执行 | 待真机实测（WinForms STA、多 DPI、钩子/硬件与 arm64） |

## 选区与结果保护补充

见[可靠性规格](../dev-docs/specs/008-assist-reliability/design.md)。异常 JSON 不再视为正常完成，复制探测中来源或版本冲突停止任务。复制来源对照前台进程与焦点窗口，测试工程交叉构建与定向逻辑测试通过。真实宿主与设备待验。

多段选区限制自动替换。提交保护区分口语、自纠和引文，并对翻译、校对类指令核对常见占位符。规则回归使用共享夹具，模型准确率和原生宿主行为待验。

UIA 激活重试可取消，发起读取前核对前台窗口。单独统计提交复核耗时，保留写前短时同步复核，待宿主数据评估。只读或不确定的改写提示保留原文，卡片仅在成功复制时提示粘贴。

## 常驻稳定性与响应加固补充（2026-12-15）

对照 [常驻稳定性与响应性能审查](../dev-docs/reviews/desktop-stability-performance.md) 完成双端稳定性与性能加固：识别/改写/选区探测中按 Esc 取消立即释放 15s 热保持流（跳过校对与正常完成保持复用）；系统锁屏/睡眠期间暂停权限页自动轮询并经 `CancellationToken` 撤销在飞 `MicPermissionProbe`；新增启动超时（10s）、首包未到（6s）、收音断流（6s，持续全零 PCM 不误判；残缺改写指令不自动替换）、单调时钟 122s 兜底与尾包 4,800 样本门槛；由控制器 `BusyChanged` 驱动推迟暂停，覆盖选区探测取消/拒止；校准 `tail_speech`（松键前 100ms 重采样电平窗口冻结）与终稿三段耗时（`final_queue` / `asr_infer` / `asr_ui`）；结果卡片不可见或无关按键零 `GetAsyncKeyState` 查询、隐藏设置窗跳过最近耗时重绘、限制后台剪贴板预取 STA 线程并发数为 1；`LocalAsrSession.SendAudio` 改用 `MemoryMarshal.Cast<byte, float>` + `RecognitionBuffer.Append(ReadOnlySpan<float>)` 消除每块 `float[]` 临时分配；流式改写/回复跨线程投递合并；`VocabularyReplacer` 同步 macOS 确定性线性 NFA 匹配（关闭 `S-2`）；拆分 `AssistRouting.cs`、`ResultDisposition.cs`、`AdaptiveVoiceDetector.cs` 与 `SelectionCaptureService.Uia.cs` / `.Interop.cs`。

## 双端对齐与体验优化补充（2026-12-15）

完成跨平台功能对齐与加固（批次 1–3）：`LocalAsrSession.Close()` 支持中止在飞终稿推理；剪贴板恢复延迟延长至 2s 并补齐敏感剪贴板防回写、16MB 快照上限、恢复时剪贴板历史排除标记与前置 UIPI 权限检查；`MultichannelToMonoSampleProvider` 升级为与 macOS 同算法的自适应活跃通道下混；`OpenAiChatClient` / `LlmCorrector` / `UpdateChecker` 补齐结构化超时、流大小上限、GitHub URL 白名单与 SemVer 2.0 比较；词库页补齐搜索与 txt/CSV 导入导出、历史窗口适配深色与高对比度、引导页补齐实时电平条与重试入口、托盘补齐后台缓存设备列表与未配置快捷拦截、设置页支持非热键改动 `ApplyConfigInPlace` 原地热更新与 350ms 唤醒防抖、波形底噪自适应扣除、结果卡片无焦点拖拽与高对比度动态响应、ModelLocator 最小体积校验与残余 `.part`/`.seg*` 清理、以及滑块/字段读屏无障碍属性与 CI 并发门禁。Linux x64 .NET 10 Release 交叉编译 0 警告 0 错误，非 STA 纯逻辑单测全部通过；WinForms STA、x64/arm64 真机、钩子/硬件/多 DPI 与 24h/72h 常驻仍待原生验收。

## 核心加固、无障碍、门禁与性能优化补充（2026-12-27）

- **稳定性与安全**：加固钩子回调异常隔离、组合键/取消键配对消费、`ResultCardKeyFilter` 位掩码原子状态、`OpenAiChatClient` 禁重定向与线协议/正文上限解耦、`CorrectionTraceLogger` 拒绝 UNC/设备路径与符号链接重解析点、`SecretStore` 内存清零、`UpdateChecker` 限定官方仓库并拒绝 `UserInfo`、`SelectionCaptureService` 补齐 `warp`/`rio` 与剪贴板中间态判定、`TextInsertionService` 恢复流复位、`AsrService` 空闲卸载世代守卫、`ModelDownloader` 按镜像停用分段并清理碎片。
- **无障碍、打包与 CI 对齐**：`FluentNavButton`/`FluentDisclosureButton`/`FluentSlider`/`FluentProgressBar`、`RecordingHud`、`ResultCardForm` 与 `OnboardingForm` 补齐 UIA 无障碍对象与状态通知（严守零文本播报）；引导页后台异步枚举设备并增加 `AcceptButton` 与 `Dispose` 解绑；`VoiceTyper.iss` 增补 `AppMutex`，`build.bat` 同步签名 `VoiceTyper.dll`，发布验收纳入 `assist.md`/`generate.md`/`THIRD_PARTY_LICENSES.txt`；`release.yml` 补齐构建号与 `ChineseSimplified.isl` 校验及模型测试零跳过门禁；新增 `ConfigUpdatePolicy.cs`、`HotwordCompiler` 跨写法去重、`LlmFallbackKind.Empty`、`L10n.UseLanguageForTest`（`AsyncLocal`）与本机回环免 Key 快捷切换。
- **性能与 Assist 判定**：`OpenAiChatClient.WarmUp` 统一供纠错与改写复用并在开麦时预热；`AsrService` 两遍自校准之间重检会话并支持 `Abort()` 抢占；`BuildResamplingChain` 原生 16 kHz 旁路重采样器；`MultichannelToMonoSampleProvider` 底噪门限升至 `1e-3` 并按块时长归一化 EMA（`tau = 0.0144 / 0.12 / 0.0232`）；同步 [008 规格](../dev-docs/specs/008-assist-reliability/design.md) 细化规则与 `assist_cases.json`。
- **验证口径**：C/E（Linux）：`make windows-check` 0 错误、`make windows`（`win-x64` / `win-arm64`）交叉发布通过、非 STA 纯逻辑测试 **763/763 通过**（排除 `Model`、`OptIn`、WinForms STA 与 Win32 光标生命周期测试）；V（Windows x64/arm64 原生 STA、多 DPI、钩子/硬件与 24h/72h 常驻）待验收。附注既有 NuGet 告警：`YamlDotNet 16.3.0`（`NU1903` / `GHSA-r5w3-c3gf-w53h`）留待独立升级评估。

## 开箱 AI 引导、配置减负、ORT/音频对齐与可观测性补充（2027-01-02）

对照 [009 规格](../dev-docs/specs/009-ux-speed-observability/design.md) 完成双端体验、性能与健壮性迭代：

- **开箱体验、幽灵草稿根治与多屏交互**：`assist.enabled` 新装默认开启并升级五步 Fluent 2 首启引导（新增「AI 增强」配置步）；方案 A 解耦主服务商连接卡片与 `llm.enabled`，统一界面术语为「智能校对」，移除违规「打开配置目录」按钮，为空闲卸载提供快捷预设并升级托盘「关于」弹窗；`SetupForm.OnFormClosing` 在 `_dirty` 时弹出原生 `TaskDialog` 三选一确认（放弃更改即清零 `_dirty` 解除托盘菜单置灰锁死），文本/滑块脏检查增加 150ms 防抖；`AssistLlmResolver` 贯通本机回环免 Key；`NearCursor` 回退鼠标时约束在前台焦点窗口所在显示器防双屏漂移；`ResultCardForm` 增加可点击「复制」按钮并收敛拖拽热区，`RecognitionHistoryForm` 增加「添加为词汇…」直达并支持无 `Heard` 直接加新词。
- **ORT 对齐、音频采集与算法提速**：`SenseVoiceEngine` 补齐 `EnableMemoryPattern = false`、`InterOpNumThreads = 1`、`session.force_spinning_stop = "1"` 与 ≥10s `shrinkRunOptions`；修复 `AsrService` 自校准被会话抢占锁死 9s 缺陷（转入 `_pendingCalibration` 补跑并瘦身为 `0.5s+2.5s`）；`FbankFrontend.ComputeFlat` + `LfrCmvn` 接入 `ArrayPool` 消除每 10ms 小数组风暴与预览 LOH 分配，`CtcDecoder.RowArgmax` 增加 `Vector<float>` 分块预筛；修复 `AudioCaptureService.Stop()` 尾音丢包竞态、Win11 `"SWD"` 总线蓝牙麦误分类与内置麦静音过滤，15s 热保持复用 `MultichannelToMonoSampleProvider` 声道权重与缓冲，常规采集按安全帧数拉取防 WDL 10ms 短读 EOS flush，`ReadyCuePlayer` 异步投递防阻塞 UI；同步双端嵌套热词 `anchorDepth`、单遍 SIMD 束搜索、`<asr_hints>` 邻字重锚定与非蓝牙停口免 150ms 补录。
- **状态机、跨宿主安全、可观测性与供应链**：`_pendingInsert` 等待期支持 `Esc` 立即作废并拦截 `BeginRecording` 重入；剪贴板快照严守 16MB 硬上限并及时 `Dispose` 跳过对象，增设 L2 150ms 迟到写回滚；拦截 IDE 空选区整行复制与内置终端 `Ctrl+C` (`SIGINT`)，补齐 Office 共享 L2 白名单；`Alt`/`Win` 组合热键补 `0xFF` 哑键掩码，钩子健康检查结合鼠标活跃度并保护按住录音期；同步 OpenAI `o1/o3/o4/gpt-5` 协议兼容、问号/称谓意图守卫与 `DictationMetrics` 可观测性 2.0；`ChineseSimplified.isl` 入库消除 `release.yml` 浮动拉取，`YamlDotNet` 升级至 `18.1.2`（消除 `NU1903`），移除测试工程数值夹具软跳过。
- **验证口径**：S（macOS 环境跨平台静态门禁）：`checks.yml` 全套检查通过（160 个 C# 文件括号配平、625 `L10n` + 8 `L10n.P` 键零缺失/占位符对齐、内置 `ChineseSimplified.isl` BOM 与段校验通过、共享夹具在 macOS 对等单测 100% 跑通）；C/E（Windows `.NET 10` 编译、Fast/Model 自动化测试与 `YamlDotNet 18.1.2` 还原）待 Windows CI 执行；V（Windows x64 / arm64 真机、多 DPI 与多宿主）待真机验收。
