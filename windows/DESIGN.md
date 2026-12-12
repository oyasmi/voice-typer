# VoiceTyper Windows 一体化应用 · 设计方案

> **2026-09-30 更新**：用户已确认 Windows 版本初步可用；本次在 Windows 本机完成真实下载器的
> 四文件完整下载与固定 SHA256 校验（约 37 秒）。设置窗口改为五项侧栏导航、跨页草稿与统一保存，
> 详情见本文 §16。下方「仍未在真实 Windows 设备上运行」属于历史状态，不再作为当前事实。
> 性能、arm64 真机、实际系统 DPI 跨屏切换与长期稳定性仍需验证。

> **2026-09-06 审查补充**：[第一轮审查](../dev-docs/reviews/windows-review-history.md)记录了当前实现的
> 构建、音频、输入注入和生命周期缺陷，并给出严重程度、修复难度、任务依赖与验收标准。
> 修复工作以该清单核对当前代码；下文历史性的“已对齐”“代码审查通过”不代表这些缺陷已经修复。
>
> **2026-09-06 修复进度**：R0–R4 全部工单已完成代码与静态验证（见
> [dev-docs/reviews/windows-review-history.md](../dev-docs/reviews/windows-review-history.md) §2.1），**尚未在带 .NET SDK 的环境编译、未在 Windows 真机
> 验证**。合入后第一步是 `dotnet build` / `dotnet test` 跑绿并处理清单外的编译错误。

> **2026-09-29 状态更新（3.5.0）**：Windows 已对齐 macOS 3.5.0 的行为基线，并**首次在带 .NET SDK 的环境里被
> 编译、跑测试、发布**（macOS 主机上的交叉编译；280 项测试通过，含端到端识别；x64 / arm64 发布成功）。
> 详见 [CHANGELOG.md](CHANGELOG.md) 与本文 §15。**仍未在真实 Windows 设备上运行过**——凡涉及热键钩子、麦克风、
> 剪贴板、浮窗观感、DPI、性能的结论都只是「代码审查通过」，真机验证清单见
> [dev-docs/verification/windows.md](../dev-docs/verification/windows.md)。下文与此状态矛盾的旧表述（"从未编译""待跑 dotnet build"等）
> 以本段为准；历轮审查与修复的过程文档已归并为 [dev-docs/reviews/windows-review-history.md](../dev-docs/reviews/windows-review-history.md)
>（遗留项与待验证清单见 [dev-docs/verification/windows.md](../dev-docs/verification/windows.md)）。

> 目标产物：`windows/` 下一个**前后端一体**的 Windows 桌面应用，安装即用，不需要单独跑 Python 服务端。
> 它以 `client-server/client_windows_native/` 为蓝本，把 `macos/` 已经验证过的 SenseVoice 推理链路从 Swift 直译为 C#。
>
> 本文只覆盖 Windows。`macos/`、`client-server/client_linux/`、`client-server/server/` 保持现状不动。
>
> **本文档的证据分级**：标注「✅ 实测」的结论是在本次调研中真实验证过的（NuGet 包内容、
> ModelScope 端点、托管 API 表面、金标准夹具）；标注「⚠️ 估算」的是从 macOS/M4 实测数据外推的，
> **必须在 P0 阶段用真实 Windows 硬件复测**——本次调研环境是 macOS，无 .NET SDK、无 Windows 机器，
> 无法编译也无法跑分。凡是与性能、内存、产物体积相关的数字，都属于后者。
>
> **当前状态（2026-09，v3.2.1）**：本文 P1–P8 描述的工程已全部编码完成并合入仓库
> （测试文件以 §8 更新后的清单为准），与 macOS 之间逐条盘点的 35 项差异也已完成代码层面的拉齐。
> 但截至本文更新时：① 尚未在真实 Windows 设备上完成编译、安装与运行验证（见根 README「Windows」一节），
> `dotnet build` / `dotnet test` 也尚无在任何环境跑通的记录；② §4.5 的全部性能/内存数字仍是外推估算；
> ③ 需真机验证的具体清单见 §13.2。下文保留撰写时的调研口吻与 ✅/⚠️ 标注，作为决策依据的
> 历史记录；当前事实以上述状态为准。

---

## 0. 当前架构与线程归属（2026-10-19，以本节为准）

§1–§12 是最初方案，§13 起是各批次的改动记录，二者都保留原貌；架构与线程模型已多次演进，**现状以本节为准**，
历史章节与本节冲突处以本节为准。

### 0.1 模块与所有权

```
TrayApplicationContext
  └── AppCoordinator（UI 线程；装配、显示状态、配置事务、托盘 / HUD / 设置 / 引导接线）
        ├── ReadinessPolicy           纯函数：模型 / 下载 / 暂停 / 听写事实 → 显示状态、热键门禁、引擎动作
        ├── ModelDownloadOrchestrator 下载、进度测速、退避自动重试、失败说明（下载本身在 ModelDownloader）
        ├── AsrService                引擎生命周期：定位 → 加载 → 会话租约 → 空闲卸载；AsrPump 串行执行
        ├── TextInsertionService      应用级唯一，控制器只借用（重建控制器不丢剪贴板恢复状态）
        └── VoiceTyperController      一次听写 = 一个 Utterance，唯一收尾入口 Finish()
              ├── HotkeyService       低级钩子 + HotkeyStateMachine（专用钩子线程）
              ├── AudioCaptureService WASAPI 控制线程 + 投递线程；每次采集一个 CaptureContext
              ├── LlmCorrector        可选，失败只回落原文
              └── LocalAsrSession     预览 / 终稿 / 纠错；回调全部在 UI 线程
```

- **显示状态**（`AppCoordinator._currentState`）只在 UI 线程写：就绪类变化一律经 `ReadinessPolicy.Decide`
  算出（有单测），听写类变化来自控制器的 `StateChanged`。`AsrService` 的状态变化经 `UiDispatcher.PostAsync`
  投递后再重评估，不在 `AsrService` 方法中途同步重入。
- **破坏性操作的门禁**以 `VoiceTyperController.HasActiveDictation` 为事实源（不看会被错误提示覆盖的显示状态）：
  重载模型、保存需重建控制器的设置、录制热键在听写中被拒绝；托盘「暂停听写」推迟到这一段收尾后执行。
- **引擎**只在 `AsrPump` 上访问；`IAsrEngine.Abort` 是唯一可跨线程调用的成员，中止标志保持到 `ResetAbort`，
  所以每个推理任务（预览、终稿、自校准）开跑前先复位。

### 0.2 线程

| 线程 | 所有者 | 在上面跑什么 | 约束 |
| --- | --- | --- | --- |
| UI（STA，WinForms 消息泵） | `Program` | 协调器、控制器、会话公共方法与全部回调、托盘 / HUD / 设置 / 引导、剪贴板写入与 `SendInput` | 业务状态只在这里读写；其他线程经 `UiDispatcher.Post` / `PostAsync` 回来 |
| `VoiceTyper.HotkeyHook`（自带消息循环） | `HotkeyService` | `WH_KEYBOARD_LL` / `WH_MOUSE_LL` 回调、按键状态机、健康检查（30s）、卡键看门狗（250ms） | 回调只做判定，动作 `PostAsync` 回 UI；`Start` / `Stop` 从 UI 同步 `Invoke`（5s 超时） |
| `VoiceTyper.AudioControl`（MTA） | `AudioCaptureService` | 端点解析与缓存、`WasapiCapture` 创建 / `StartRecording` / `StopRecording` / 释放 | 所有 WASAPI 对象调用串行于此；`BeginStart` 的完成回调在此触发 |
| NAudio 采集线程 | `WasapiCapture` | `DataAvailable` → 下混与重采样 → 分帧 → 电平 | 只在锁内写分帧器并入队投递，不执行业务代码（电平回调由调用方自行回 UI） |
| `VoiceTyper.AudioDelivery` | `AudioCaptureService` | 按锁定义的顺序触发 `OnChunk` / `OnTailChunk` | 控制器在回调里 `Post` 回 UI |
| `VoiceTyper.AsrPump`（AboveNormal） | `AsrService` | 模型加载 / 卸载、预览、终稿、预览窗口自校准 | 串行；`SenseVoiceEngine` 与特征前端只在此访问 |
| ORT intra-op 线程 | ONNX Runtime | 单次推理内的并行 | 数量 = `asr.threads`，0 时取 min(4, 核数) |
| `VoiceTyper.ClipboardPrefetch`（STA，每次听写一条） | `TextInsertionService` | 识别阶段备份用户剪贴板 | 结果经 `Task` 交给 UI，插入前按剪贴板序列号核对 |
| 系统事件线程 | `SystemEvents` | 锁屏 / 睡眠 / 会话切换通知 | 一律 `PostAsync` 回 UI |
| 线程池 | — | LLM 请求与预连接、模型下载、麦克风探测（同步打开最长等 8s）、终稿看门狗、引擎等待轮询 | 结果一律投递回 UI |

---

## 1. 目标与非目标

### 1.1 目标

| # | 目标 | 验收标准 |
| --- | --- | --- |
| G1 | 单进程、零外部依赖 | 全新 Windows 上装完 → 打开 → **App 内引导下载一次模型** → 按热键即可听写。全程不接触命令行、不装 Python，此后完全离线 |
| G2 | 识别质量与现有链路一致 | 同一段音频，C# 特征提取（fbank/LFR/CMVN）与 `client-server/server/` 输出逐点误差 < 1e-3（复用 `macos/` 已入库的金标准夹具）；完整识别文本编辑距离 ≤ 2 |
| G3 | 延迟不劣化 | 松手到上屏 ≤ 现有本地 server 方案（去掉了 WS 往返 + Python 解释器开销） |
| G4 | 配置面收敛 | 用户可见配置项从 12 项降到 6 项左右，且没有一项与"服务端在哪"有关 |
| G5 | LLM 纠错开箱可配 | 设置面板里填 base_url / api_key / model 即可启用 |
| G6 | 架构覆盖不留缺口 | 同时出 **x64 与 arm64**（Snapdragon X 笔记本）——ORT 两个 RID 的原生库都齐备，没有 macOS 侧"放弃 Intel"那种取舍 |

### 1.2 非目标（本轮明确不做）

- 不支持 paraformer / ct-punc / 流式 paraformer——**只留 SenseVoice-Small**。
- 不做 API Key 鉴权（进程内直调，没有攻击面）。
- 不做 GPU / DirectML / NPU 加速（理由见 §4.2），不做远程服务端连接。
- 不改动 `client-server/server/`、`macos/`、`client-server/client_linux/` 的行为（仅同步文档表述）。
- 不做自动更新、不做代码签名/MSIX（沿用现有免签分发方式，SmartScreen 提示作为已知问题记录）。
- 不做 UI Automation 直插文本（沿用剪贴板 + SendInput，理由见 §4.6）。

### 1.3 命名与版本

| 项目 | 产品名 | 配置目录 | 版本 |
| --- | --- | --- | --- |
| `client-server/client_windows_native/`（现有，降级为次要） | `VoiceTyper` → **`VoiceTyperClient`** | `%APPDATA%\voice_typer\`（**不变**） | 3.0.0（**不变**） |
| `windows/`（新，主分发版本） | **`VoiceTyper`** | **`%APPDATA%\VoiceTyper\`** | **3.2.1**（3.0.0 首发；3.1.0 完成向 macOS 3.1.9 的行为对齐；3.2.1 补齐 macOS 4c33be2 本地听写恢复加固，见 §13、§14 与 D3） |

> 与 macOS 同构：老客户端改名让位，新一体化 App 接管 `VoiceTyper` 这个名字。
> Windows 上没有 Bundle ID / TCC 那套以标识符为键的权限体系，改名的代价比 macOS 更低——
> 只是可执行文件名、托盘提示、开始菜单项和配置目录变了，用户不需要重新授权任何东西。

---

## 2. 现状盘点

### 2.1 客户端侧（`client-server/client_windows_native/`，3,426 行 C#）

| 模块 | 行数 | 处理 |
| --- | ---: | --- |
| `Services/HotkeyService.cs` | 254 | **原样复制**，零改动（`WH_KEYBOARD_LL` 低级钩子） |
| `Services/AudioCaptureService.cs` | 250 | **原样复制**，零改动（WASAPI → 16k/mono/f32，600ms 分帧） |
| `Services/TextInsertionService.cs` | 120 | **原样复制**，零改动（剪贴板 + SendInput Ctrl+V） |
| `Support/{NativeMethods,UiDispatcher,AppLog}.cs` | 268 | 原样复制 |
| `Support/Constants.cs` | 40 | 改配置目录名、拆出模型目录 |
| `UI/RecordingHud.cs` | 236 | 原样复制，仅改文案 |
| `UI/TrayController.cs` | 236 | 删「重新连接服务」，加「开机自启」「关于」 |
| `App/{Program,TrayApplicationContext}.cs` | 107 | 近乎原样 |
| `Core/AppState.cs` | 35 | **新增** `ModelMissing` / `DownloadingModel` / `ModelLoading` 三态 |
| `Core/VoiceTyperController.cs` | 397 | **保留状态机，替换网络层**（详见 §5.3），删非流式路径 → 约 250 行 |
| `App/AppCoordinator.cs` | 238 | 删服务端探活/重连，改为模型就绪编排 |
| `Services/{StreamingASRClient,ASRClient}.cs` | 422 | **删除**，由本地 `LocalAsrSession` 顶替 |
| `Core/AppConfig.cs` + `ConfigStore.cs` | 273 | 重写 schema（`asr`/`llm`/`hotkey`/`ui`，无 `server` 段） |
| `UI/SetupForm.cs` | 550 | 「连接」Tab → 「识别」Tab；新增「通用」Tab |

**结论**：约 **1,500 行近乎原样搬运**、**1,100 行改造**、**420 行删除**。
与 macOS 的 "~85% 零改动" 是同一个量级，同一个策略。

### 2.2 推理侧（从 `macos/Sources/VoiceTyper/` 直译）

**这次不用再从 Python 移植了**——`macos/` 已经把 `client-server/server/recognizer.py` 的链路翻成 Swift 并用
金标准测试验证过。Windows 侧只需 **Swift → C# 的机械直译**，参考实现和期望输出都是现成的：

| macOS 源文件 | 行数 | C# 目标 | 直译难度 |
| --- | ---: | --- | --- |
| `ASR/FbankFrontend.swift` | 196 | `Asr/FbankFrontend.cs` | **中**——vDSP 换自写 FFT（§4.3） |
| `ASR/LFRCMVN.swift` | 87 | `Asr/LfrCmvn.cs` | 低 |
| `ASR/SenseVoiceEngine.swift` | 132 | `Asr/SenseVoiceEngine.cs` | 低——ORT 两侧 API 一一对应 |
| `ASR/CTCDecoder.swift` | 42 | `Asr/CtcDecoder.cs` | 低——`vDSP_maxvi` → `TensorPrimitives.IndexOfMax` |
| `ASR/TextPostprocessor.swift` | 49 | `Asr/TextPostprocessor.cs` | 低——`NSRegularExpression` → `Regex` |
| `ASR/RecognitionBuffer.swift` | 120 | `Asr/RecognitionBuffer.cs` | 低 |
| `ASR/LocalASRSession.swift` | 203 | `Asr/LocalAsrSession.cs` | **中**——`@MainActor` → `UiDispatcher` |
| `ASR/ASRService.swift` | 146 | `Asr/AsrService.cs` | **中**——串行队列模型（§4.4） |
| `ASR/ModelLocator.swift` | 130 | `Asr/ModelLocator.cs` | 低 |
| `ASR/ModelDownloader.swift` | 230 | `Asr/ModelDownloader.cs` | **中**——改用 `HttpClient` + Range（比 macOS 版更简单） |
| `LLM/LLMCorrector.swift` | 145 | `Llm/LlmCorrector.cs` | 低 |
| `Core/KeychainStore.swift` | 58 | `Core/SecretStore.cs` | 低——Keychain → DPAPI |

移植总量估算：**~1,300 行 C#**。

---

## 3. 总体架构

> 补注（2026-10-19）：下图是最初方案。热键钩子、音频控制与投递等线程已从 UI 线程拆出，现状见 §0。

```
┌──────────────────────── VoiceTyper.exe（单进程，.NET 10 / WinForms）────────────────────┐
│                                                                                        │
│  ┌─── UI 线程（STA，WinForms 消息泵）──────────────────────────────┐                    │
│  │  AppCoordinator                                                 │                    │
│  │    ├ TrayController / RecordingHud / SetupForm                  │                    │
│  │    ├ MicPermissionProbe                                         │                    │
│  │    └ VoiceTyperController ← 状态机 Idle→Recording→Recognizing→Inserting              │
│  │          ├ HotkeyService       (WH_KEYBOARD_LL)                 │                    │
│  │          ├ AudioCaptureService (WASAPI, 16k/f32/mono)           │                    │
│  │          ├ TextInsertionService(剪贴板 + SendInput)              │                    │
│  │          └ LocalAsrSession ─────┐  ← 接口与旧 StreamingASRClient 一致                 │
│  └──────────────────────────────────┼─────────────────────────────┘                    │
│                                     │ OnPartial / OnFinal / OnWarning / OnError         │
│                                     │      （全部经 UiDispatcher.Post 回 UI 线程）        │
│  ┌─── asrPump（专用后台线程 + BlockingCollection，串行）────────────┐                    │
│  │  AsrService                                                     │                    │
│  │    └ SenseVoiceEngine                                           │                    │
│  │         ├ FbankFrontend    (自写 radix-2 FFT + TensorPrimitives) │                    │
│  │         ├ LfrCmvn                                               │                    │
│  │         ├ InferenceSession (Microsoft.ML.OnnxRuntime, CPU EP)   │                    │
│  │         └ CtcDecoder + TextPostprocessor                        │                    │
│  └─────────────────────────────────────────────────────────────────┘                    │
│                                     │ 最终文本                                          │
│  ┌─── 线程池 Task ────────────────────┴────────────────────────────┐                    │
│  │  LlmCorrector (HttpClient → OpenAI 兼容 /chat/completions)      │                    │
│  └─────────────────────────────────────────────────────────────────┘                    │
│                                                                                        │
│  %LOCALAPPDATA%\VoiceTyper\models\sensevoice-small\                                     │
│      {model_quant.onnx, am.mvn, config.yaml, tokens.json}                               │
└────────────────────────────────────────────────────────────────────────────────────────┘
```

**核心设计原则与 macOS 完全一致：不发明新的状态机。**
`VoiceTyperController` 保持原样，只是它手里的 `StreamingASRClient`（WebSocket）换成了
`LocalAsrSession`（本地引擎），两者**回调签名完全一致**。

---

## 4. 关键技术选型

### 4.1 运行时与 UI 栈 —— .NET 10 + WinForms

**.NET 版本：`net10.0-windows`（不是 net8.0）**

✅ 实测/查证：.NET 8 与 .NET 9 的支持均于 **2026-11-10 终止**（距今约 3 个月）；
.NET 10 是 LTS，支持到 2028-11。新建工程直接落在 net8.0 等于开局就欠债。
ORT 托管程序集提供 `lib/net8.0/` 与 `lib/netstandard2.0/` 资产（✅ 实测，见 §4.2），
在 `net10.0-windows` 下走 `net8.0` 资产，兼容无碍；NAudio 2.2.1 / YamlDotNet 16.x 同理。

> `client-server/client_windows_native/` 是否也升 .NET 10：本轮**不动**。它已进入维护期，
> 升级要重新回归全部 UI，收益不抵风险。在其 README 里记一笔 EOL 时间即可。

**UI 栈：继续 WinForms**

| 方案 | 结论 | 理由 |
| --- | --- | --- |
| **WinForms**（选中） | ✅ | `RecordingHud` / `TrayController` / `SetupForm` 共 1,022 行经过实战的代码可直接复用；`WS_EX_NOACTIVATE` + `ShowWithoutActivation` 的"不抢焦点悬浮窗"已经调通——这是这个 App 最难缠的一个 UI 需求 |
| WPF | ❌ | 悬浮 HUD 能做得更漂亮（真透明/亚克力/Per-Monitor DPI），但要重写全部 UI 约 1,000 行，功能零增量，还要重新踩一遍"不抢焦点"的坑 |
| WinUI 3 / Windows App SDK | ❌ | 额外的 SDK 运行时依赖；托盘图标与全局悬浮窗支持一直是弱项；打包模型（MSIX）与"下载 240MB 模型到用户目录"的诉求相互别扭 |
| C++/WinRT | ❌ | ORT 的 C++ API 更直接，但要重写全部 UI 与业务逻辑，且失去 `macos/` Swift 参考实现的一一对应关系（直译价值归零） |

WinForms 的两个已知短板，在本轮一并处理掉：
- **Per-Monitor DPI**：现有 `PositionToTopCenter()` 只看 `Screen.PrimaryScreen`。改为跟随
  **当前前台窗口所在屏幕**（`MonitorFromWindow(GetForegroundWindow(), ...)`），并在
  `app.manifest` 里声明 `PerMonitorV2`。听写目标窗口在哪块屏，HUD 就在哪块屏——这比现状更对。
- **HUD 圆角**：现有 `Region` 裁剪是硬边锯齿。改用 `DwmSetWindowAttribute` 的
  `DWMWA_WINDOW_CORNER_PREFERENCE`（Win11）+ Region 回退（Win10），成本 ~20 行。

### 4.2 ONNX Runtime 集成 —— `Microsoft.ML.OnnxRuntime` 1.24.2（CPU EP）

✅ **实测确认**（本次直接下载 nupkg 解包核对）：

| 事实 | 数值 |
| --- | --- |
| 包 `Microsoft.ML.OnnxRuntime` 1.24.2 含 `runtimes/win-x64/native/onnxruntime.dll` | 14,148,680 B |
| 含 `runtimes/win-arm64/native/onnxruntime.dll` | 14,161,952 B |
| 另含 `onnxruntime_providers_shared.dll` | ~22 KB |
| 托管程序集来自依赖包 `Microsoft.ML.OnnxRuntime.Managed` 1.24.2 | `lib/net8.0/…dll` 234,568 B |
| 托管 API 表面（strings 核验） | `AddSessionConfigEntry` / `GetSessionConfigEntry` / `HasSessionConfigEntry`、`IntraOpNumThreads` / `InterOpNumThreads`、`GraphOptimizationLevel`、`LogSeverityLevel`、`OrtValue.CreateTensorValueFromMemory`、`GetTensorDataAsSpan` 全部存在 |
| `session.disable_prepacking` 配置键 | 在 ORT 的 `onnxruntime_session_options_config_keys.h` 中定义，.NET 侧通过 `AddSessionConfigEntry("session.disable_prepacking","1")` 设置 |

**版本选 1.24.2 而不是最新的 1.29.0**：与 `macos/` 钉的 ORT 版本**完全一致**。
G2 要求两个平台的识别结果都对齐 Python 参考；ORT 版本一致能消掉一整类
"不同版本的算子实现/图优化导致 argmax 翻转"的变量。升级 ORT 应作为一次独立的、
带金标准复测的变更，而不是新项目开局就引入的差异。

**关键会话选项（与 macOS 逐条对齐）：**

```csharp
var so = new SessionOptions();
so.IntraOpNumThreads = threads > 0 ? threads : Math.Min(4, Environment.ProcessorCount);
so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
so.AddSessionConfigEntry("session.disable_prepacking", "1"); // macOS 实测省 290MB，零性能代价
so.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING;
```

**Windows 特有的一项追加实验**（P0 阶段测，不预设结论）：
`so.AddSessionConfigEntry("session.intra_op.allow_spinning", "0")`。
预览是"每 600ms 跑一次、跑完就闲着"的突发负载，ORT 线程池默认会自旋等待下一批活，
在笔记本上表现为持续的 CPU 占用与风扇噪音。关掉自旋通常牺牲个位数百分比延迟、
换掉大部分空转开销。macOS 没测过这项，Windows 上值得测。

**被否决的加速路径：**

| 方案 | 否决理由 |
| --- | --- |
| **DirectML EP** | 我们分发的是 `model_quant.onnx`——**动态 int8**（`DynamicQuantizeLinear` / `MatMulInteger` 系）。DML 对这类动态量化算子支持很差，实际结果多半是逐节点回落到 CPU（还多一份显存拷贝开销），或者被迫改用 fp32 模型（~940MB，首启下载体验直接崩掉）。且 `Microsoft.ML.OnnxRuntime.DirectML` 与 `Microsoft.ML.OnnxRuntime` 互斥，是构建期二选一 |
| **Windows ML**（Windows App SDK 1.8.1+，`Microsoft.Windows.AI.MachineLearning`） | 这是"最 Windows 原生"的路子，也是未来 NPU（Snapdragon 的 QNN、酷睿 Ultra 的 OpenVINO）的正道。但它要求 **Windows 11 24H2（build 26100）及以上**，把 Win10 用户整片切掉；而且走 Windows ML 就**不能再用 `Microsoft.ML.OnnxRuntime` API**，与 §2.2 的 Swift→C# 直译策略正面冲突。**记为 P2**：等 Win11 24H2 覆盖率上来、且有真实 NPU 收益数据后再评估 |
| CUDA EP | 只服务 N 卡用户，包体 +1GB 级，与"轻量常驻工具"定位不符 |

**模型 I/O 契约**（沿用 macOS 已实测的结论，两侧共用同一份模型文件）：

```
IN   speech          float32  [1, feats_length, 560]
IN   speech_lengths  int32    [1]
IN   language        int32    [1]      auto=0 zh=3 en=4 yue=7 ja=11 ko=12
IN   textnorm        int32    [1]      withitn=14  woitn=15
OUT  ctc_logits      float32  [1, logits_length, 25055]
OUT  encoder_out_lens int32   [1]
```

C# 侧用 `OrtValue.CreateTensorValueFromMemory`（钉住托管数组，零拷贝）+
`session.Run(runOptions, inputs, outputNames)`，与 Swift 侧 `ORTValue(tensorData:...)` 一一对应。
**注意与 macOS 同样的生命周期约束**：`OrtValue` 不持有数据所有权，输入数组必须活到 `Run` 返回；
C# 里用 `using` 作用域覆盖即可，比 Swift 侧手动保持 `NSMutableData` 强引用更不容易出错。

### 4.3 特征前端 —— 没有 Accelerate，自写 FFT

这是 Windows 侧**唯一有真实工作量**的一块：macOS 用了 `vDSP_fft_zrip`，.NET 没有内置 FFT。

**选型：自写 512 点 radix-2 复数 FFT（虚部置零），不引第三方数学库。**

理由：
- 帧长 400 → `round_to_power_of_two` → **512 点，固定不变**。预计算一次旋转因子表即可。
- 单帧约 512×9 ≈ 4.6k 次复数蝶形运算。15 秒音频 = 1,500 帧，⚠️ 估算 **5–15 ms**——
  相对 ORT 推理的几百毫秒可以忽略。**先要正确，再谈优化。**
- 直接算复数 FFT（虚部填 0）比 macOS 侧的实数 FFT 打包省心得多：
  vDSP 的 `zrip` 输出是标准 DFT 的 2 倍、且把 Nyquist 分量塞在 `imagp[0]`，
  macOS 代码里那段 `scale = 0.5` + `realp[0]`/`imagp[0]` 特判在 C# 版**根本不需要存在**。
  这一处 C# 版比 Swift 版更简单、更不容易错。
- MathNet.Numerics：为一个固定 512 点的变换引一个通用数值库，不划算。

**逐点规格**（照抄 macOS DESIGN §4.2，参数来自 knf 1.22.3 的生效配置）：

```
frame_opts: samp_freq=16000  frame_length=400  frame_shift=160
            dither=0  preemph_coeff=0.97  remove_dc_offset=true
            window=hamming  round_to_power_of_two=true(→512)  snip_edges=true
mel_opts:   num_bins=80  low_freq=20  high_freq=8000  is_librosa=0（经典 Kaldi HTK mel，不做 slaney 归一化）
```

流程：`x *= 32768` → 分帧 → 去直流 → 预加重（**倒序原地**）→ hamming → 补零到 512 →
FFT → 功率谱 `|X[k]|²`（k=0…256）→ 80 个三角 mel 滤波 → `log(max(e, FLT_MIN))`。

**⚠️ 三个 Swift→C# 的具体陷阱，必须写进代码注释：**

1. **`FLT_MIN` 不是 `float.Epsilon`。** Swift 的 `Float.leastNormalMagnitude` = 1.17549435e-38
   （最小**正规格化**数）；C# 的 `float.Epsilon` = 1.401298e-45（最小**次正规**数），
   两者差 7 个数量级。必须写成 `const float FloatMin = 1.17549435E-38f;`。
   写错不会崩，只会让静音帧的 log 能量偏低几十——这正是最难在测试里发现的那种 bug。
   （金标准测试的静音段能抓到，所以夹具里那 0.62s 合成信号是有价值的。）
2. **预加重必须倒序。** `for (i = n-1; i > 0; i--) x[i] -= 0.97f*x[i-1];` 然后单独
   `x[0] -= 0.97f*x[0]`。顺序颠倒会用到已修改的"未来"值。
3. **mel 滤波器构造用 `double`，只有最终权重降到 `float`**，与 Swift 侧一致。

**可选的 SIMD 提速**（.NET 原生、非第三方）：`System.Numerics.Tensors.TensorPrimitives`
在 .NET 9+ 已内置，`TensorPrimitives.Dot` 可以吃掉 mel 三角滤波的点积，
`TensorPrimitives.IndexOfMax` 正好顶替 CTC 解码里的 `vDSP_maxvi`（25,055 维 × N 帧的 argmax）。
这两处是唯一值得 SIMD 的热点，其余保持标量以维持可读性与数值可预期性。

**验证方式 —— 这是本方案信心的来源：**
`macos/Tests/VoiceTyperTests/Fixtures/` 下的 `fbank_input.f32` / `fbank_reference.f32` /
`lfrcmvn_reference.f32` / `fbank_parity_shapes.json` **已经入库**（✅ 实测，`git ls-files` 确认）。
Windows 测试工程直接以链接文件引用同一份夹具，用同样的 1e-3 阈值比对。
**在 Windows 上跑 fbank 一致性测试不需要 Python 环境、不需要下载模型**（LFR/CMVN 那条需要
`am.mvn`，缺失时跳过）。同一份 Python 金标准同时约束 Swift 与 C# 两个实现——
这比 macOS 当初的处境好得多，macOS 是先造夹具再追平，Windows 是拿着现成答案对。

**退路**：若 C# fbank 在合理努力内追不平（可能性很低），退路不是 vendoring C++ knf
（.NET 侧要 P/Invoke + 双架构构建，代价远高于 macOS），而是**逐帧二分定位**——
夹具粒度到帧、到维度，可以精确定位是分帧、预加重、窗、FFT 还是 mel 出的偏差。

### 4.4 线程模型 —— 专用串行线程替代 `DispatchQueue`

> 补注（2026-10-19）：本节只描述最初的两个执行域，完整的线程表见 §0.2。

macOS 靠 `@MainActor` + 一条串行 `DispatchQueue` 划出两个执行域。C# 侧的对应物：

| macOS | Windows |
| --- | --- |
| `@MainActor` | WinForms UI 线程 + 现成的 `UiDispatcher.Post`（`Control.BeginInvoke`） |
| `asrQueue`（串行 `DispatchQueue`，`.userInitiated`） | **专用后台 `Thread` + `BlockingCollection<Action>`**（`AsrPump`） |
| `Task { @MainActor in ... }` 回调 | `UiDispatcher.Post(() => ...)` |

为什么是专用线程而不是 `ConcurrentExclusiveSchedulerPair.ExclusiveScheduler`：
后者能保证串行，但每次调度可能落在不同的线程池线程上。ORT session 本身不要求线程亲和性，
但（a）我们要设 `Thread.Priority`/线程名以便在任务管理器和日志里定位，
（b）推理是几百毫秒级的阻塞工作，占着线程池线程会干扰 `HttpClient`、定时器等其它任务，
（c）与服务端"单 worker executor"、macOS"单串行队列"的心智模型一一对应。
一个 `AsrPump` 类约 50 行。

**并发不变量**（与 macOS 逐条相同）：
`SenseVoiceEngine` / `FbankFrontend` 有可变缓冲，**只允许在 AsrPump 线程上访问**；
`RecognitionBuffer.Append` 允许任意线程（内部 `lock`），`Preview`/`Finalize` 只在 AsrPump 上；
`LocalAsrSession` 的所有公共方法与回调都在 UI 线程。

### 4.5 性能与内存 —— ⚠️ 全部待实测，且这是本方案最大的不确定性

macOS/M4 的实测基线（`model_quant.onnx` int8，intra_op=4）：

| 指标 | M4 实测 |
| --- | --- |
| 模型加载 | 0.85 ~ 0.98 s |
| 15s 音频识别（= 预览窗口满载） | 166 ms |
| 30s 音频识别（finalize） | 262 ~ 397 ms |
| 常驻内存（`disable_prepacking=1`） | ~510 MB |

**⚠️ Windows 外推与风险**：典型 x64 笔记本 CPU 在 int8 GEMM 上大致是 M4 的 1/2 ~ 1/4
（有 AVX512-VNNI 的新 Intel/AMD 会好些，老 U 系列会更差）。即 **15s 预览可能落在 300–700ms**。
客户端每 600ms 送一帧音频，如果单次预览要 700ms，预览就吃满了。

**这个风险其实已经被设计本身兜住了**：`LocalAsrSession` 从服务端继承的
`previewInFlight` 跳过机制——有预览在跑就跳过本次调度，跳过的音频在下次预览一并处理。
所以最坏情况不是卡死或堆积，而是**预览刷新变慢**（从 0.6s 一次退化到机器能撑住的频率），
finalize 完全不受影响。这是优雅降级，不是故障。

在此之上加一层 **Windows 特有的自适应**（macOS 没有，因为不需要）：

- 新增配置 `asr.preview_window`（秒，默认 15）——服务端本来就有这个参数，只是 macOS 没暴露。
- **首次加载模型后做一次校准**：用 5 秒静音张量跑一次推理，测出本机 RTF，
  据此把 `preview_window` 自动选到 {15, 10, 6} 之一并落盘 + 记日志。
  代价约 40 行，**不改动识别算法本身，只是调一个服务端早就存在的参数**。
- 用户可在设置里覆盖（进阶项）。

**内存**：⚠️ 估算与 macOS 同量级（~500MB）。Windows 的差别在于**用户更容易看见**——
任务管理器就在那儿。除了沿用「空闲 N 分钟卸载」（默认值曾按更激进的 5 分钟设计，3.1.0 起与
macOS 统一为 **10 分钟**，见 D13——此前的分歧没有实测支撑的理由），再加一个 Windows 原生动作：
卸载 engine 后调用 `SetProcessWorkingSetSize(hProcess, -1, -1)` 把工作集真正还给系统，
否则任务管理器里的数字要等系统内存压力才会降下来。~10 行 P/Invoke。

### 4.6 文本插入 —— 维持剪贴板 + SendInput

macOS 优先走 Accessibility 直写（`AXValue`/`AXSelectedTextRange`），不污染剪贴板。
Windows 有没有对等物？调研结论：**没有可靠的对等物**。

- **UI Automation `ValuePattern.SetValue`**：会**整体替换**控件内容，不能在光标处插入，
  也不能替换选区——对听写场景是错的语义。
- **`TextPattern`**：文档明确说明它**只读**，不提供插入/修改文本的能力。
- **`EM_REPLACESEL` 窗口消息**：只对标准 Win32 Edit 控件有效。Chrome/Electron/VS Code/
  现代 UWP 应用全都不是标准 Edit 控件，覆盖率太低，不值得为它引入一条第二路径。

因此 `TextInsertionService` **原样保留**（备份剪贴板 → 写入 → SendInput Ctrl+V → 500ms 后
若剪贴板未被他人改写则恢复）。这段代码在现有客户端已经稳定运行，零改动搬过来。

一个必须写进 README 的已知限制：**UIPI**——非提权进程无法向提权窗口发送 `SendInput`。
在以管理员身份运行的记事本/终端里听写会静默失败。缓解：检测到目标窗口提权时给出明确提示
（`GetWindowThreadProcessId` + 打开进程失败即判定），而不是让用户以为是识别坏了。

---

## 5. 模块设计

### 5.1 目录结构

```
windows/
├── README.md                          # 面向用户：安装、隐私设置、配置
├── DESIGN.md                          # 本文
├── build.bat                          # 构建 → dist/（x64 + arm64，portable + installer）
├── VoiceTyper.sln
├── VoiceTyper.csproj                  # net10.0-windows
├── app.manifest                       # PerMonitorV2 DPI 感知
├── Assets/icon.ico
├── Resources/correction.md            # 校对提示词（与 macOS 同一份）
├── installer/VoiceTyper.iss           # Inno Setup 脚本
├── scripts/fetch_model.ps1            # 开发/测试用：命令行下载同一份模型
├── App/            Program, TrayApplicationContext, AppCoordinator
├── Core/           AppConfig, AppState, ConfigStore, ConfigMigrator,
│                   SecretStore, VoiceTyperController, MicPermissionProbe
├── Asr/            AsrService, AsrPump, SenseVoiceEngine, FbankFrontend, Rfft,
│                   LfrCmvn, CtcDecoder, TextPostprocessor, ModelLocator,
│                   ModelDownloader, RecognitionBuffer, LocalAsrSession
├── Llm/            LlmCorrector
├── Services/       HotkeyService, AudioCaptureService, TextInsertionService
├── UI/             TrayController, RecordingHud,
│                   SetupForm + SetupForm.Layout（侧栏布局与状态逻辑拆分，见 §16）
├── Support/        Constants, AppLog, NativeMethods, UiDispatcher, StartupRegistration
└── Tests/VoiceTyper.Tests/            # xUnit（9 个文件，实际清单见 §8）
        FftTests, FbankParityTests, TextPostprocessorTests, RecognitionBufferTests,
        ConfigStoreTests, AppConfigValidationTests, LlmCorrectorTests,
        LlmEndpointTests, AudioChunkerTests
```

**关于与 `client-server/client_windows_native/` 的代码重复**：约 1,500 行会被复制一份。
与 macOS 的判断相同，这是**有意的**——两个工程的配置模型、状态机、UI 结构都会分叉，
抽公共类库会过早冻结接口，还要反向改造已进入维护期的老客户端。

### 5.2 ASR 子系统

#### `ModelLocator`
按优先级定位模型目录，第一个通过校验的立即返回：
1. `asr.model_dir`（用户显式指定）
2. `%LOCALAPPDATA%\VoiceTyper\models\sensevoice-small\`（App 下载落点）
3. `%USERPROFILE%\.cache\modelscope\hub\models\iic\SenseVoiceSmall-onnx\`
   （跑过 Python 服务端的机器**零下载**；同时探测旧版布局 `hub\iic\SenseVoiceSmall-onnx\`）
4. 都没有 → `AppState.ModelMissing`，触发首启下载引导

校验：`model_quant.onnx` 或 `model.onnx` + `am.mvn` + (`tokens.json` | `tokens.txt`) 必须存在；
`config.yaml` 用 YamlDotNet 解析取 `frontend_conf`，缺失时回落硬编码默认值。

> **为什么模型放 `%LOCALAPPDATA%` 而配置放 `%APPDATA%`**：`%APPDATA%`（Roaming）在域环境下
> 会随用户配置文件漫游，往里塞 240MB 模型会让登录变成灾难。配置（几 KB）漫游是**对的**——
> 换台机器热键设置跟着走；模型（240MB）漫游是**错的**。这是 Windows 特有的正确做法，
> macOS 的 `Application Support` 单目录方案不能照抄。

#### `SenseVoiceEngine`
```csharp
sealed class SenseVoiceEngine : ISenseVoiceRecognizing, IDisposable {
    public SenseVoiceEngine(ModelBundle bundle, AsrLanguage lang, int threads); // 加载 = 构造
    public void SetLanguage(AsrLanguage lang);
    public string Recognize(ReadOnlySpan<float> samples);
}
```
会话选项见 §4.2。输出：读 `encoder_out_lens[0]` → 有效帧数 → 切片 `ctc_logits`。
`GetTensorDataAsSpan<float>()` 直接取输出，不做多余拷贝。

抽出 `ISenseVoiceRecognizing` 接口（与 Swift 侧 `SenseVoiceRecognizing` protocol 同理），
让 `RecognitionBufferTests` 能用假引擎测滑窗逻辑，不必加载真模型。

#### `RecognitionBuffer`（服务端 `SenseVoiceSession` 的二次移植）
**原样搬运，不做"改进"**：15 秒预览滑窗、窗口左侧文本固化进 `_committedText`、
滚动时在目标切点 ±100ms 内按 10ms 粒度找能量最低点下刀、`Finalize()` 对完整音频整段重跑。
唯一的 Windows 增量是 `previewWindowSamples` 从常量变成构造参数（§4.5 的自适应）。

#### `AsrService`
```csharp
sealed class AsrService {                      // 所有公共方法在 UI 线程调用
    public AsrState State { get; }             // Unloaded/Loading/Ready/ModelMissing/Failed
    public Action<AsrState>? OnStateChange;
    public Task PreloadAsync();
    public Task ReloadAsync();
    public LocalAsrSession MakeSession(LlmCorrector? corrector);
    public void SessionEnded();                // 重新安排空闲卸载计时
}
```
持有 `AsrPump`。**空闲卸载**：`asr.idle_unload_minutes`（默认 0=永不，与 macOS 一致），
用 `System.Windows.Forms.Timer`（UI 线程，与状态机同域）。卸载时 `engine.Dispose()` +
`SetProcessWorkingSetSize(-1,-1)`。`MakeSession()` 发现未加载时**异步重新加载并与录音并行**。

#### `LocalAsrSession`（接缝层，接口与旧 `StreamingASRClient` 逐字一致）
```csharp
sealed class LocalAsrSession {
    public Action<string>? OnPartial, OnFinal, OnWarning, OnError;
    public void SendAudio(byte[] data);
    public void FinalizeStream(TimeSpan timeout);
    public void Close();
}
```
职责映射（对照服务端 `StreamRecognizeHandler`，与 macOS 的 `LocalASRSession` 一一对应）：
`previewInFlight` 跳过、partial 只在文本变化时下发、`isFinalizing` 后不再补发 partial、
预览异常 → `OnWarning` 且会话继续、300 秒会话上限一次性告警、finalize 看门狗（默认 30s）。

保留 macOS 那处相对服务端的增强：finalize 拿到 ASR 原文后、调 LLM 之前先 `OnPartial(原文)`，
HUD 立刻显示识别结果并切到「纠错中…」。

> **注意一处 C# 特有的坑**：Swift 侧靠 `[weak self]` + `@MainActor` 天然避免了
> 回调在会话已关闭后触发。C# 没有 weak capture 语法糖，`LocalAsrSession` 必须在每个
> `UiDispatcher.Post` 的闭包里**重新检查 `_closed`**（macOS 代码里那些 `guard !self.closed`
> 一个都不能省），并且 `VoiceTyperController` 里"对象引用比较判断是否当前会话"的那套逻辑
> （`ReferenceEquals(_streamingClient, client)`）必须原样保留——它对本地会话同样必要。

#### `ModelDownloader`
✅ **本次重新实测确认端点契约仍然有效**：

| 事实 | 验证结果 |
| --- | --- |
| `GET .../repo?Revision=master&FilePath=config.yaml` | 200, 1,855 B, sha256 `f71e239b…` ✅ 与钉的常量一致 |
| 同上 `am.mvn` | 200, 11,203 B, sha256 `29b3c740…` ✅ |
| 同上 `tokens.json` | 200, 352,064 B, sha256 `a2594fc1…` ✅ |
| `model_quant.onnx` + `Range: bytes=1000-1999` | 302 → OSS → **206 Partial Content**，`content-range: bytes 1000-1999/241216270` ✅ **断点续传可用**，总长与钉的常量一致 |
| OSS 响应头 `x-linked-etag` | `21dc965f…` == 钉的 sha256 ✅（可用于早期校验，但不作为信任源） |
| **`HEAD` 请求** | ⚠️ **返回 404**——ModelScope 这个 API 不支持 HEAD。**下载器绝不能用 HEAD 探测大小**，必须从 GET 响应的 `Content-Length` 读 |

C# 实现比 macOS 版**更简单**：macOS 用 `URLSessionDownloadTask` 的 `resumeData` blob 做续传，
C# 直接用 `HttpClient` + `HttpCompletionOption.ResponseHeadersRead` 流式写入 `<name>.part`，
续传时看 `.part` 的现有长度、发 `Range: bytes=<len>-`。**`.part` 文件本身就是续传状态**，
不需要额外的 `.resume` 副文件，App 退出后重开天然可续。

其余要点与 macOS 一致：4 个文件串行、**先下三个小文件再下 onnx**（网络问题在花掉 240MB 前暴露）、
每个文件下完立即流式 sha256 校验、不匹配则删除重下一次、校验通过后 `File.Move(part, dest, overwrite:true)`。
失败文案给出手动放置路径与 `scripts/fetch_model.ps1`。

### 5.3 与 `VoiceTyperController` 的接缝

改动清单（**只有 4 处**，与 macOS 完全同构）：

1. `BeginBatchRecording` / `PerformBatchRecognitionAsync` **整段删除**（不再有非流式路径），
   `_config.Server.Streaming` 分支随之消失，`BeginRecording` 直接走单一路径。
2. `StreamingASRClient` → `LocalAsrSession`：`ConnectAndStartCaptureAsync`（异步连接 + 连接成功
   才启动录音）整段删除，改为**直接启动录音**——本地引擎没有"连接"这个概念。
   这顺带消掉了现有代码里最绕的一段（连接期间用户连按两次热键导致会话被覆盖的处理）。
   其余 `OnPartial` / `OnFinal` / `OnError` 闭包**一字不改**。
3. `HealthCheckAsync()` 删除，改为观察 `AsrService.State`。
4. `MinimumRecordingDuration = 300ms` **保留**。它现在纯粹是"防误触"，不再是"省流量"。

`AppCoordinator` 改动：
- 删除 `RefreshServerStatusAsync` / `_serverReady` / `ASRClient.HealthCheckAsync` 相关全部逻辑
- `ReevaluateReadinessAsync()` 中 `_serverReady` → `_engineReady = (asrService.State == Ready)`
- 启动时**并行**发起模型预加载与麦克风可用性探测

### 5.4 LLM 纠错（`LlmCorrector`）

`macos/Sources/VoiceTyper/LLM/LLMCorrector.swift` 的直译，逻辑不变：
system prompt 从 `Resources/correction.md` 读（**与 macOS 同一份文件，不改一个字**）、
8 组固定 few-shot（与 macOS 逐字一致）、`<asr_text>` 标签包裹、`maxTokens = max(configured, len*2+128)`、
`finish_reason == "length"` → 放弃修正返回原文、防御性剥离回显标签、
任何失败 → 记日志 + `OnWarning` + **使用 ASR 原文**。

用 `HttpClient`（单例，`Timeout` 按配置）+ `System.Text.Json`。
设置页保留「测试纠错」按钮。

> 小注：`text.count`（Swift，按字符）→ `text.Length`（C#，按 UTF-16 码元）。
> 对 BMP 内的中英文两者相同；emoji / 生僻字（代理对）时 C# 数值偏大，只会让 max_tokens 更宽松，无害。

### 5.5 配置与密钥

| 项 | 路径 |
| --- | --- |
| 配置 | `%APPDATA%\VoiceTyper\config.yaml` |
| 日志 | `%LOCALAPPDATA%\VoiceTyper\logs\` |
| 模型 | `%LOCALAPPDATA%\VoiceTyper\models\sensevoice-small\` |
| LLM API Key | `%APPDATA%\VoiceTyper\llm_api_key.dat`（DPAPI 加密） |

**首次启动一次性迁移**（`ConfigMigrator`）：若新路径无配置而 `%APPDATA%\voice_typer\config.yaml`
存在，则继承其中的 `hotkey` 与 `ui.opacity`，`server` 段丢弃。老用户换过来热键不用重设。

**新 schema**（与 macOS 同构，仅 `preview_window` 为 Windows 独有字段；各默认值自 3.1.0 起与 macOS 一致）：

```yaml
asr:
  language: "auto"          # auto / zh / en / yue / ja / ko
  threads: 0                # 0 = 自动（min(4, 核数)）
  model_dir: ""             # 留空 = 按 ModelLocator 优先级自动定位
  preview_window: 0         # 秒；0 = 首次加载后按实测 RTF 自动校准（§4.5）
  idle_unload_minutes: 10   # 0 = 常驻不卸载（与 macOS 一致）
llm:
  enabled: false
  base_url: ""
  model: "gpt-4o-mini"
  temperature: 0
  max_tokens: 800
  timeout: 5
  # api_key 不在此文件，见下
hotkey:
  modifiers: ["ctrl"]
  key: "f2"
ui:
  opacity: 0.85
  interface_language: "zh"   # zh / en；界面语言（默认中文），重启后全面生效
```

**API Key 存 DPAPI**，不落 YAML：
`ProtectedData.Protect(bytes, optionalEntropy: null, DataProtectionScope.CurrentUser)`，
Base64 后写入 `llm_api_key.dat`。约 40 行，依赖 `System.Security.Cryptography.ProtectedData` 包。

> 备选是 **Windows 凭据管理器**（`CredWrite`/`CredRead` P/Invoke）——它是 Keychain 更"对等"的
> 类比，好处是密钥会出现在系统的凭据管理器 UI 里、用户可自行查看删除。代价是约 120 行互操作
> 且底层同样是 DPAPI 保护，安全性无实质差别。**选 DPAPI**：代码量 1/3，行为可预测。
> 若将来要做"多设备同步"或"用户自助清除"，再切凭据管理器。

### 5.6 状态机与 UI 变更

**`AppState`**：新增 `ModelMissing` / `DownloadingModel` / `ModelLoading` 三态。
`AppStateInfo` 是 `readonly record struct`，加一个 `double Progress` 字段承载下载进度。

```
Booting ──┬─→ SetupRequired（麦克风不可用）─────────────────┐
          ├─→ ModelMissing ──→ DownloadingModel(0…1) ──────┤
          └─→ ModelLoading ────────────────────────────────┴─→ Idle → Recording
                    └─(失败)→ Error（设置页可「重新加载模型」/「重新下载」）  → Recognizing
                                                                            → Inserting → Idle
```

麦克风与模型是**两条互不依赖的准备线**，可并行推进。只有两条线都就绪才进 `Idle`。

**托盘菜单**（删掉「重新连接服务」）：

```
┌ 就绪 · CTRL+F2 · 引擎已就绪         ← 三行只读 header
├──────────────────────
│ 设置...
├──────────────────────
│ ✅ 开机自启                          ← 新增
│ 关于 VoiceTyper                      ← 新增
├──────────────────────
│ 退出
```

第三行从「服务：已连接 127.0.0.1:6008」改为「引擎：已就绪 / 模型加载中… / 下载模型 42%」。
下载中时托盘图标叠加进度环（`TrayController` 已有 `Graphics` 绘图代码可复用）。

**设置窗口（初版历史设计）**：Tab 从 2 个（连接/热键）变为 **4 个**；当前五项导航见 §16。

| Tab | 内容 |
| --- | --- |
| 识别 | ① **模型卡片**：未就绪时「需要下载语音模型 · 240 MB」+「开始下载」+ 进度条（已下/总量、速度）+「取消」；就绪时「SenseVoice-Small · int8 · 已就绪」+ 路径 +「重新加载」<br>② 识别语言 下拉<br>③ 智能纠错：开关 + Base URL + API Key + 模型 + 温度 + 超时 +「测试纠错」 |
| 热键 | **原样保留** |
| 权限 | 麦克风可用性检测 +「打开 Windows 隐私设置」（`ms-settings:privacy-microphone`）+ UIPI 提权限制说明 |
| 通用 | 开机自启、HUD 不透明度、空闲 N 分钟后卸载模型、预览窗口（进阶） |

2026-09-30 已拆为 `SetupForm.cs`（状态、热键录制、协调器接口）与
`SetupForm.Layout.cs`（五项导航、布局组件、跨页草稿与统一保存）。上表保留初版结构的历史记录；
当前页面分组见 [Windows README 的设置说明](README.md#设置)。

**麦克风权限探测**（`MicPermissionProbe`）：Windows 对非打包桌面应用的麦克风管控在
设置 → 隐私和安全性 → 麦克风 → "让桌面应用访问你的麦克风"。程序侧只能通过
**实际尝试打开设备**来判断（现有 `AudioCaptureService` 已经在捕获 `COMException 0x80070005`
并区分 `IsAccessDenied`）。做一次极短的静默打开-关闭探测即可，无需新的 API。首次启动（引导未完成）时在启动阶段探测；
引导完成后不再每次开机探测（会让任务栏的麦克风使用指示闪一下），改为打开设置页 / 引导页时按需探测。

**开机自启**（`StartupRegistration`）：写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`
的 `VoiceTyper` 值。约 30 行。不用计划任务（需提权）、不用启动文件夹（用户容易误删且无法程序化查询状态）。

---

## 6. 配置项取舍对照

| 现有配置项 | 去向 |
| --- | --- |
| `server.scheme` / `host` / `port` / `timeout` | **删除** |
| `server.api_key` | **删除** |
| `server.streaming` | **删除**（本地只有一条路径，天然流式） |
| `server.llm_recorrect` | → `llm.enabled` |
| 服务端 `--model` / `--offline-model` / `--punc-model` | **删除**（只留 SenseVoice-Small） |
| 服务端 `--device` / `--chunk-size` / `--onnx-threads` | `device` 删除；`threads` 降级为 YAML 进阶项 |
| 服务端 `--sensevoice-language` | → `asr.language`，**提升到设置面板** |
| 服务端 `--llm-*` 六个启动参数 | → `llm.*`，**全部提升到设置面板** |
| `hotkey.*` / `ui.opacity` | 保留 |
| `ui.width` / `ui.height` | **删除**（HUD 尺寸自适应内容） |
| —— | **新增** `asr.model_dir`、`asr.idle_unload_minutes`、`asr.preview_window` |

用户可见配置项：**12 → 6**，其中"必须配置才能用"的项：**0**。

---

## 7. 构建与分发

`windows/build.bat` 基于现有脚本改造，产物矩阵变化较大：

| 产物 | 形态 | 体积证据 | 说明 |
| --- | --- | ---: | --- |
| `VoiceTyper-<ver>-win-x64-setup.exe` | Inno Setup 安装包（**主推**） | 尚未实测安装器压缩体积 | 装到 `%LOCALAPPDATA%\Programs\VoiceTyper`；安装前检查目标架构的 .NET 10 Desktop Runtime |
| `VoiceTyper-<ver>-win-x64-portable.zip` | 依赖框架的目录式发布 | 见 [体积实测](../dev-docs/research/windows-packaging.md) | 解压后使用系统安装的 .NET 10 Desktop Runtime |
| `VoiceTyper-<ver>-win-arm64-setup.exe` | 同上，arm64 | 尚未实测安装器压缩体积 | Snapdragon X 笔记本；需要 arm64 桌面运行时 |
| `VoiceTyper-<ver>-win-arm64-portable.zip` | 同上，arm64 | 见 [体积实测](../dev-docs/research/windows-packaging.md) | arm64 发布成功不代表 arm64 真机运行通过 |

**关键决策：放弃 `PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract`。**

现有 `client-server/client_windows_native/build.bat` 用的就是这套。加进 14MB 的 `onnxruntime.dll` 之后它变成负担：
自解压模式会在每个新版本首次启动时把原生库解压到 `%TEMP%\.net\...`，
对一个**开机自启的常驻工具**来说，这既拖慢启动，又是杀毒软件误报的高发路径。
改为**目录式部署 + 安装包**：Inno Setup 生成的安装器同样是"双击就装完"的体验，
但文件老实躺在磁盘上，启动零解压、AV 友好、增量更新也更容易做。

其余构建要点：
- `dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=false`
- **不携带共享运行时**：2026-09-30 用户明确选择使用系统已有的 .NET 10 Desktop Runtime；
  安装器按目标架构检查官方安装记录，便携版保留 .NET 启动器自带的缺失框架提示。
  升级时根据 `installer/legacy-self-contained-files.iss` 中的已知历史文件名清理旧运行时；
  不使用通配符删除用户额外文件。安装器编译与升级行为的验证状态见体积检查记录。
- **开 ReadyToRun**（2026-10-09 起，`PublishReadyToRun=true`，仅 publish 时生效）：开机自启的常驻工具，
  登录后第一次按热键要把 WinForms / 托盘 / 钩子 / ONNX 封装路径全部 JIT 一遍。预编译换掉这部分开销，
  代价是托管程序集变大——macOS 主机交叉发布实测：win-x64 目录 15.6 → 18.1 MiB、ZIP 5.75 → 6.83 MiB，
  win-arm64 15.6 → 18.8 MiB、ZIP 5.62 → 6.65 MiB（同一代码、仅切换该开关）。
  **启动收益尚未在真机实测**；若实测没有可感知的差别，应改回 `false` 取回这约 1 MiB 的下载体积。
  该设置不会改动 ONNX Runtime 的原生推理实现。构建机首次 publish 需要能下载 Crossgen2 工具包（NuGet）。
- **不开 `PublishTrimmed`**：WinForms 依赖内建 COM 封送，当前 SDK 不支持裁剪该应用类型；
  不绕过 SDK 限制手动删除框架 DLL（[微软说明](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities)）。
- NAudio 仅引用 `NAudio.Wasapi` 与传递依赖 `NAudio.Core`；DPAPI 使用共享框架提供的程序集，
  不再显式引用编译器提示冗余的 ProtectedData NuGet 包。
- 发布不含 PDB / 原生 `.lib`；调试符号保留在构建目录。`scripts/verify_publish.ps1` 由构建与 CI
  共用，防止把共享运行时、模型、无用音频模块或测试文件再次打进包。
- `Version` 从 csproj 单点读取，安装包版本号与之同步
- **构建脚本的可移植性约束**（2026-10-08 真机踩坑后固化）：
  - `.bat` 必须以 **CRLF** 检出。本仓库常见 `core.autocrlf=input`，会把 LF 行尾的批处理
    检出成 cmd.exe 无法可靠解析的形态（吃行首字符、把注释当命令执行）。根目录
    `.gitattributes` 强制 `*.bat`/`*.cmd` 为 `eol=crlf`，新增批处理脚本自动受保护。
  - `build.bat` 内容保持**纯 ASCII**。`chcp 65001` 下 cmd.exe 在执行外部命令后回读文件时，
    会因多字节 UTF-8 字符算错偏移、从字符中间重新进入脚本（实测注释被切成两半当命令执行）。
    中文解释写到 README/DESIGN，不进 `.bat`。
  - 脚本内调用 `powershell -File` 一律带 `-ExecutionPolicy Bypass`：多数 Windows 默认
    Restricted 策略会拒绝加载 .ps1，导致打包误报失败。`fetch_model.ps1` 带 UTF-8 BOM，
    保证 Windows PowerShell 5.1 正确按 UTF-8 读取中文提示。
- **代码签名**：本轮不做。SmartScreen 会对未签名安装包显示"Windows 已保护你的电脑"，
  README 需给出"更多信息 → 仍要运行"的截图说明。与 macOS 不做公证是同一个取舍位。

`scripts/fetch_model.ps1`：开发与测试辅助，用同一组 URL 和 sha256 把模型拉到
`%LOCALAPPDATA%\VoiceTyper\models\`，供跑金标准测试或跳过首启引导用。
HTTP 下载失败后清理 `.part`，按 2 / 4 / 6 秒退避重试。每个文件最多下载四次，
通过固定 SHA-256 校验后写入正式路径。下载重试耗尽或校验失败时，脚本返回失败。

---

## 8. 测试策略

新增 `windows/Tests/VoiceTyper.Tests/`（xUnit）。现有 Windows 客户端**没有任何测试**，这次补上。

当前实际落地的测试如下（9 个文件）。除标注外都不需要真实模型、不需要 Python、不需要网络，
可直接跑在 CI（如 GitHub Actions 的 `windows-latest`）上——前提是先有一台能装 .NET SDK 的
机器把工程编译起来（见顶部状态框）：

| 测试 | 内容 | 通过标准 | 需要模型？ |
| --- | --- | --- | --- |
| **FftTests** | 自写 FFT vs 朴素 DFT（512 点，随机输入） | `max‖Δ‖∞ < 1e-4` | 否 |
| **FbankParityTests** | 链接引用 `macos/Tests/VoiceTyperTests/Fixtures/fbank_input.f32` → 比对 `fbank_reference.f32` 与 `lfrcmvn_reference.f32`；另含全零输入的对数下限回归 | 帧数**完全相同**；`max‖Δ‖∞ < 1e-3` | 仅 LFR+CMVN 部分需 `am.mvn`，缺失自动跳过 |
| **TextPostprocessorTests** | `<\|...\|>` 剥离、中英间距、纯标点丢弃、`▁` 还原 | 覆盖每条规则；用例与 macOS 测试同源 | 否 |
| **RecognitionBufferTests** | 假引擎驱动滑窗：窗口滚动、切点能量最小、`Finalize` 走完整音频 | 预览单调增长不回退为空；finalize 输入长度 == 总样本数 | 否 |
| **ConfigStoreTests** | YAML 读写往返、缺字段回落默认、`voice_typer` 目录迁移 | 往返幂等；迁移只带走 hotkey/opacity | 否 |
| **AppConfigValidationTests** | 配置字段越界夹逼、非有限浮点重置、裸键热键回落默认值 | 直译 macOS `AppConfigTests` 用例 | 否 |
| **LlmCorrectorTests** | `HttpMessageHandler` 打桩：正常 / `finish_reason=length` / 5xx / 超时；tags-only 不丢文本；异常不含响应正文；`TestAsync` 抛真实错误 | 失败路径均返回**原文**且不泄露响应体 | 否 |
| **LlmEndpointTests** | scheme/host 白名单、明文 HTTP 限回环私网、后缀去重 | 直译 macOS `LLMEndpointTests` 用例 | 否 |
| **AudioChunkerTests** | 定长分帧、跨调用累积余量、`Drain()` 尾音、空输入 | 直译 macOS `AudioChunkerTests` 用例 | 否 |

以下两个测试在初版方案中规划，**尚未实现**——补齐之前，不能视为 G2 在 Windows 侧已有
端到端验收：

- `ModelDownloaderTests`：进度节流上界、HTTP 非 2xx、Range 续传（206）、sha256 不匹配。
- `EndToEndRecognitionTests`：G2 的正式验收载体（完整链路跑 `speech_zh_en_mixed.wav`，
  与 `.reference.txt` 编辑距离 ≤ 2）。当前 Windows 识别正确性由特征级金标准测试间接保障，
  文本级端到端验收仍由 macOS 侧承载。

> **已采纳的仓库改动**（初版方案中的建议）：`.gitignore` 已加否定规则
> `!macos/Tests/VoiceTyperTests/Fixtures/*.wav`，`speech_zh_en_mixed.wav`（974 KB）已入库，
> 两个平台的 E2E 测试夹具齐备。

实施顺序沿用了 macOS 的经验：先让 `FbankParityTests` 追平已有夹具，再写后续模块，
每一步都有明确的数值反馈，不靠"看起来对"。

---

## 9. 老客户端改名（`client-server/client_windows_native/`）

| 文件 | 改动 |
| --- | --- |
| `VoiceTyper.csproj` | `AssemblyName` / `Product` → `VoiceTyperClient`；`Description` 加"分体部署"；**版本 3.0.0 不变** |
| `VoiceTyper.sln` | 项目名同步 |
| `Support/Constants.cs` | `AppName` → `"VoiceTyperClient"`；**`ConfigDirectoryName` 保持 `voice_typer` 不动**（老用户配置零迁移） |
| `build.bat` | 产物名 → `VoiceTyperClient-<ver>-win-x64*.exe` |
| `UI/TrayController.cs` | 托盘提示文案 |
| `README.md` | 文案替换，补一条 .NET 8 于 2026-11-10 EOL 的提示 |

Windows 没有 Bundle ID / TCC，改名**不需要用户重新授权任何东西**，代价低于 macOS 侧。

---

## 10. 实施阶段

| 阶段 | 内容 | 产出与验收 |
| --- | --- | --- |
| **P0 探针** | 在**真实 Windows 机器**上建最小工程：`Microsoft.ML.OnnxRuntime` 1.24.2 + 加载 `model_quant.onnx` + 跑一次固定输入。测：加载耗时、1s/5s/15s/30s 推理耗时、常驻内存（开/关 `disable_prepacking`、开/关 `allow_spinning`）、自包含产物体积 | **§4.5 的全部 ⚠️ 数字换成实测值**；据此定 `preview_window` 默认档位与 `idle_unload_minutes` 默认值。**这是唯一有真实不确定性的阶段，必须先做** |
| **P1 骨架** | 建 `windows/` 工程（net10.0-windows、x64+arm64）；搬运 §2.1 的 1,500 行；ASR 层先用假实现（返回固定文本） | 能编译、能起托盘、按热键能把固定文本上屏 |
| **P2 引擎** | `Rfft` + `FbankFrontend` + `LfrCmvn` + `SenseVoiceEngine` + `CtcDecoder` + `TextPostprocessor`；链接 macOS 夹具 | **FftTests / FbankParityTests（含 LFR+CMVN 部分）全绿**（G2 的特征级验收达成，最关键的一步） |
| **P3 会话** | `AsrPump` + `RecognitionBuffer` + `LocalAsrSession` + `AsrService`；接进 `VoiceTyperController` | 真实录音 → 实时预览 → 松手上屏，端到端跑通 |
| **P4 配置与 UI** | 新 `AppConfig` schema、`ConfigStore`、`ConfigMigrator`、DPAPI；设置窗 4 Tab；托盘精简；三个新状态；开机自启；DPI/圆角改进 | 全新用户路径：打开 → 可用；老用户热键自动继承 |
| **P5 模型获取** | `ModelDownloader`（串行、Range 续传、sha256、原子落盘）+ 模型卡片 UI + `ModelMissing`/`DownloadingModel` 状态 + 预览窗口自校准 | 删掉本机所有模型副本后重走一遍：下载 → 校验 → 加载 → 可听写；中途断网可续 |
| **P6 纠错** | `LlmCorrector` + 设置页 +「测试纠错」 | 开关纠错前后差异符合预期；断网/错 key 不丢文本 |
| **P7 打包** | `build.bat`（x64 + arm64 × portable + installer）、Inno Setup 脚本、图标、许可证声明、`fetch_model.ps1` | 在**干净的另一台 Windows** 上装安装包走通 G1（含首启下载） |
| **P8 收尾** | 老客户端改名；根 `README.md` / `CLAUDE.md` 与 `client-server/PROTOCOL.md` 同步；`windows/README.md` | 文档与实现一致，`client-server/PROTOCOL.md` 标注适用范围不含 `windows/` 与 `macos/` |

---

## 11. 风险与对策

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| **⚠️ Windows CPU 上预览跟不上 600ms 节奏** | 预览刷新变慢、CPU/风扇吵 | 已被 `previewInFlight` 跳过机制兜住（优雅降级，非故障）；再加 `preview_window` 自校准（§4.5）与 `allow_spinning=0`。**P0 必须先测出真实数字** |
| **fbank 数值对不齐** | 识别质量下降且难察觉 | 夹具已现成（✅ 已入库），1e-3 逐点比对；三个已知陷阱（`FLT_MIN`、预加重倒序、double 构造滤波器）已写进 §4.3；退路是逐帧二分定位 |
| **常驻内存 ~500MB** | 任务管理器里显眼，用户投诉 | `disable_prepacking`（macOS 实测省 290MB 零代价）+ 空闲卸载（可配置，默认从不，D13）+ 卸载后 `SetProcessWorkingSetSize` 归还工作集 |
| **首启下载失败**（断网、ModelScope 抽风、磁盘满） | 新用户第一印象直接卡死 | Range 续传（✅ 本次实测 206 可用）+ sha256 校验（✅ 三个小文件本次实测全对）+ 小文件先行；失败文案给手动放置路径与 `fetch_model.ps1`；`ModelLocator` 复用 `~/.cache/modelscope/` |
| **未签名安装包被 SmartScreen 拦** | 新用户装不上 | README 图文说明"更多信息 → 仍要运行"；长期解法是买 EV 证书（与 macOS 公证同一个决策位，本轮都不做） |
| **UIPI：无法向提权窗口插入文本** | 在管理员终端里听写静默失败 | 检测目标窗口提权并给明确提示，而不是让用户以为识别坏了；README 记为已知限制 |
| **AV 误报**（全局键盘钩子 + 剪贴板 + SendInput + 下载大文件） | 用户被吓退 | 目录式部署代替自解压单文件（减少一大类启发式命中）；README 说明各权限用途；必要时向主流 AV 提交白名单 |
| **ORT NuGet 版本漂移** | 构建不可复现 | csproj 钉死 `1.24.2`；`packages.lock.json` 尚未启用（仓库中没有该文件，csproj 也未设置 `RestorePackagesWithLockFile`），待在 Windows 环境生成 |
| **arm64 变体缺乏验证** | Snapdragon 机器上出问题无人知 | ORT 官方提供 win-arm64 原生库（✅ 实测存在）；若手上无 arm64 设备，README 标注"arm64 构建未经实机验证"，不假装它测过 |
| **无法在本机验证任何 Windows 行为** | 方案里的估算可能全错 | 已在文档顶部与各处显式标注 ✅/⚠️；P0 探针阶段就是为消除这一整类不确定性而存在的 |
| 两个 App 同时安装 | 热键互抢、双份内存 | 配置目录已隔离（`VoiceTyper` vs `voice_typer`）；安装包检测到旧版时提示卸载 |

---

## 12. 决策记录

| # | 决策 | 结论 | 说明 |
| --- | --- | --- | --- |
| D1 | UI 栈 | ✅ **WinForms**（不是 WPF / WinUI 3） | 复用 1,022 行经过实战的 UI；"不抢焦点悬浮窗"已调通，不值得为观感重来一遍 |
| D2 | .NET 版本 | ✅ **net10.0-windows** | .NET 8/9 于 2026-11-10 EOL；ORT 托管包提供 net8.0 资产，兼容无碍 |
| D3 | 新 App 版本号 | ✅ 首发 3.0.0（与 `macos/` 对齐），现为 **3.2.1** | 老客户端改名为 `VoiceTyperClient` 后，其 3.0.0 归属另一条产品线，不冲突。3.1.0 承载 §13 的 35 项行为对齐（W-32）；3.2.1 承载 §14 对 macOS 4c33be2 的补齐。版本号与 macOS 保持拉齐 |
| D4 | ORT 版本 | ✅ **钉 1.24.2**，与 `macos/` 一致 | 消掉"不同 ORT 版本导致 argmax 翻转"这一整类变量；升级另开一次带金标准复测的变更 |
| D5 | 执行提供者 | ✅ **仅 CPU EP** | DirectML 对动态 int8 支持差；Windows ML 要 Win11 24H2 且与直译策略冲突（记为 P2） |
| D6 | FFT 实现 | ✅ **自写 512 点 radix-2**，不引数学库 | 固定尺寸、算法确定、有金标准兜底；比 macOS 的 vDSP 打包方案更简单 |
| D7 | 目录布局 | ✅ **配置 `%APPDATA%\VoiceTyper\`，模型 `%LOCALAPPDATA%\VoiceTyper\models\`** | 配置（KB 级）该漫游，模型（240MB）绝不能漫游。这是 Windows 特有的正确做法，不能照抄 macOS 单目录方案 |
| D8 | 密钥存储 | ✅ **DPAPI 文件** | 40 行 vs 凭据管理器的 120 行互操作，底层同样是 DPAPI，安全性无差别 |
| D9 | 分发形态 | ✅ **依赖系统 .NET 10 Desktop Runtime 的目录式 + Inno Setup**，放弃单文件自解压 | 不重复分发共享运行时；启动时不解压原生库；体积实测见 [dev-docs/research/windows-packaging.md](../dev-docs/research/windows-packaging.md) |
| D10 | 架构覆盖 | ✅ **x64 + arm64** | ORT 两个 RID 原生库齐备，没有 macOS 侧"放弃 Intel"那种被迫取舍 |
| D11 | 文本插入 | ✅ **维持剪贴板 + SendInput** | Windows 没有 macOS AX 直写的可靠对等物（UIA `TextPattern` 只读、`ValuePattern` 整体替换语义错误） |
| D12 | Windows 版本下限 | 待定，暂按 **Win10 1809+** | 若接受只支持 Win11 24H2+，Windows ML/NPU 路线才成立。取决于目标用户构成，P0 前定即可 |
| D13 | 空闲卸载默认值 | ~~待定，暂按 5 分钟~~ → ~~10 分钟~~（3.1.0 起，见 §13）→ **0（从不）**（跟进 macOS 默认调整，见 REVIEW_2026-09-14.md VW-06） | 与 macOS 默认值一致；此前的分歧没有实测支撑的理由，直接统一 |

---

## 13. 与 macOS 3.1.9 的行为对齐（3.1.0）

089c2a6 一次性落地本文档描述的 P0 方案后，Windows 侧再未随 macOS 的 R2/R3/R4 三轮架构评审与
三轮首启/UI 体验优化同步演进，直到本次对齐逐条盘点并拉齐了 35 项差异。本节记录
对齐后仍然存在的**有意分歧**，以及**代码审查通过、尚未在真机上验证**的部分，避免未来又出现
"一边改了十几个提交、另一边完全不知情"的漂移。

### 13.1 有意保留的分歧

| 项 | macOS | Windows | 理由 |
| --- | --- | --- | --- |
| 默认热键 | `fn` | 单独的右 Ctrl（2026-10-17 起，此前 `Ctrl+F2`，见 §27） | fn 由键盘固件处理，不产生扫描码，Windows 拿不到 |
| 文本插入路径 | Accessibility（`kAXSelectedTextAttribute`/`kAXValue`）+ 剪贴板兜底 | 只有剪贴板 + SendInput | UI Automation 的 `TextPattern`/`ValuePattern` 在 Electron/Chromium/Qt 类应用上覆盖率远低于 macOS AX，`ValuePattern.SetValue` 还会整字段重建（丢 undo、丢富文本）；剪贴板 + SendInput 已是 Windows 上最可靠的通路 |
| 权限模型 | TCC 强制门（辅助功能/输入监控），未授权直接阻断热键监听 | 无对应机制；`WH_KEYBOARD_LL`/`SendInput` 不需要授权，只受 UIPI 提权边界限制 | Windows 无 TCC 概念；已由 `TextInsertionService.IsForegroundWindowElevated` 覆盖等价场景 |
| 状态栏视觉 | SF Symbol 动效 | 自绘状态色点 | 无直接对应物，色点已表达同等信息量 |
| 空闲卸载后 | 无对应概念 | `SetProcessWorkingSetSize` 归还工作集 | Windows 独有能力，macOS 没有等价 API |
| `preview_window` | 固定 15s，无自校准 | 首次加载后按实测 RTF 自动校准 15/10/6s | Windows 独有的更优设计（见下） |
| 断点续传 | `.resume` 副文件 | `.part` 文件自身长度即续传状态 | Windows 方案更简单，且不会踩到 macOS 侧记录过的"CFNetwork 对畸形 resume data 直接 abort 进程"那个坑 |
| 剪贴板隐私标记 | `org.nspasteboard.ConcealedType`/`TransientType`（社区约定） | `ExcludeClipboardContentFromMonitorProcessing`/`CanIncludeInClipboardHistory`/`CanUploadToCloudClipboard`（系统级） | Windows 的三个格式是系统本身承认的等价物，覆盖比社区约定更彻底（Win+V 历史 + 云剪贴板） |
| LLM 功能叫法 | 「智能校对」 | 「智能纠错」 | 有意的措辞分歧：旧分体式客户端两侧均用「纠错」，macOS 一体化版改用「校对」，Windows 维持「纠错」；各自平台内 UI、文档、日志保持一致即可，不构成行为差异 |

后两项（`preview_window` 自校准、`.part` 续传）是 Windows 优于 macOS 的设计，建议后续单独立项反向
移植回 macOS，不与本次对齐混在一起。

### 13.2 已代码审查、尚未真机验证

以下改动逻辑上正确（对照 macOS 实现逐行核对），但本轮对齐完全在没有 .NET SDK、没有 Windows
机器的环境下完成，**没有编译、没有运行过**。合入后第一件事必须是在真机上把 `dotnet build` /
`dotnet test` 跑绿，其中这几项需要额外的手工验证（见 `windows/README.md`「日志与排障」）：

- **全局键盘钩子存活性自愈**（`HotkeyService.CheckHookHealth`）：Windows 侧的新增设计，非直译。
  30 秒周期比对系统级"最近一次用户输入时间"与钩子自身最近一次被调用的时间，判定摘钩后重装。
  逻辑对齐 macOS tap 的 `tapDisabledByTimeout` 处理，但触发系统摘钩的真实场景（长任务阻塞 UI
  线程 5 秒+）需要真机验证。
- **CTC logits 零拷贝解码**（`SenseVoiceEngine.Recognize`）：优先走 `DenseTensor<float>.Buffer.Span`
  直接引用 ORT 输出的底层内存，避免 `ToArray()` 全量拷贝；仅在 ORT 返回非 `DenseTensor` 实现时
  才退化为拷贝。`Microsoft.ML.OnnxRuntime` 1.24.2 在 Windows 上是否总是返回 `DenseTensor<float>`
  需真机确认。
- **权限页轮询间隔放宽到 4 秒**（`SetupForm.RefreshPermissionPolling`）：`MicPermissionProbe` 靠真开
  一次 WASAPI 采集探测麦克风可用性，轮询过密会让系统托盘的"麦克风使用中"指示灯反复闪烁；
  4 秒是估算值，需真机确认观感是否可接受。
- **常驻内存/推理耗时的具体数字**：本节所有改动都不改变 §4.5 标注为"待实测"的结论——仍然需要
  P0 阶段的真机测量。
- **`INPUT` 原生布局**（`NativeMethods.InputUnion` 补 `MOUSEINPUT`/`HARDWAREINPUT`，R1-2）：结构体
  测试断言 `Marshal.SizeOf<INPUT>() == 40`，但"记事本真的收到粘贴文本"必须真机验证，两者分别记录。
- **前台窗口提权判定**（`TextInsertionService.CheckForegroundWindowElevation`，R3-2）：改为读
  `TokenElevation` 与本进程比较，无法判定时返回 `Unknown`；UIPI 拦截提示的实际触发需真机验证。
- **下载连接/无进度超时 30s**（`ModelDownloader`，R3-4）：取值理由见代码注释，真实网络下的观感待确认。
- **单实例 `Local\` 前缀**（`Program.cs`，R4-1）：多用户 / RDP / 快速用户切换下的互不误阻需真机验证。
- **卸载清理自启项**（`installer/VoiceTyper.iss` `[Registry]` 段，R4-2）：`uninsdeletevalue` 对运行期
  创建的注册表值的清理效果需在真机卸载时确认。

### 13.3 剪贴板 + Ctrl+V 方案的固有限制（非缺陷，不再挂待修）

- **`SendInput` 成功 ≠ 目标已粘贴**：`SendInput` 只表示事件已入队；目标控件是否接收、是否支持
  Ctrl+V 无法从注入侧确认。控制器只据此区分"已发送粘贴 / 结果已复制 / 复制失败"三态，不声称
  通用成功（R3-2）。
- **固定 1s 剪贴板恢复窗口**：对读取剪贴板特别慢的应用可能偏短。可靠的替代方案（UI Automation
  逐控件写入、完整输入法）超出当前架构边界。macOS 侧同样如此。
- 这两条与 macOS 的剪贴板兜底路径同源，作为已知限制记录，不作为待修缺陷。

---

## 14. 与 macOS 3.2.1 的对齐（3.2.x）

§13 把 Windows 拉齐到 macOS **3.1.9** 的行为基线。此后 macOS 到 3.2.1 之间只有一个提交带
真实行为变更：`4c33be2 fix(macos): harden local dictation recovery paths`（3.2.0→3.2.1 之间的
提交、以及 HUD 视觉层级、校对提示词等，均已随各自提交同步或不涉及 Windows）。本节把该提交的
4 处加固逐行直译到 Windows：

| # | 文件 | 加固点 | 直译要点 |
| --- | --- | --- | --- |
| 1 | `Asr/LocalAsrSession.cs` | 单段上限裁剪统一到 `AcceptWithinCap` | ① 引擎长时间未就绪时 `_pendingAudio` 也严格受 120s 上限约束，不再无限积累；② 跨界 chunk（`currentCount + chunk > 上限`）只追加剩余容量内的前缀，不让计数跨过上限；③ `TriggerCapOnce` 统一 warning + `OnSessionCapped`，恰好填满不触发（保留"下一入口才触发"的既有语义） |
| 2 | `Llm/LlmCorrector.cs` | `CorrectAsync` 返回 `CorrectionOutcome` | 区分「纠错成功（文本可能与原文相同）」与「回落原文」（网络/超时/鉴权/解析失败，或 `finish_reason==length`/空 content/剥标签后为空的语义回落）。`TestAsync` 契约不变（返回 `.Text`，失败仍抛 `LlmException`） |
| 3 | `Asr/LocalAsrSession.cs` | 纠错回落时发非致命提示 | `CorrectAndFinishAsync` 在 `outcome.DidFallBack` 时 `OnWarning?.Invoke("智能纠错未成功，已使用识别原文")`，再以原文 `OnFinal`。措辞沿用 Windows 的「纠错」（§13.1 有意分歧） |
| 4 | `Services/TextInsertionService.cs` | 连续粘贴兜底继承 pending 快照 | 新增 `PendingRestore`（原始快照 + 写入的临时文本 + 写入后的剪贴板序列号）。临时恢复窗口内再次兜底、且剪贴板仍是上一段听写写入的临时文本（序列号 + 文本双重比对，纯函数 `ShouldInheritPendingSnapshot`）时，**继承**上一次的「用户原始快照」，避免连续两次兜底把用户最初的剪贴板永久覆盖 |

附带：`Core/VoiceTyperController.cs` 的 `ResumeHotkeyListening` 在 `_hotkeyService.Start` 抛异常时
复位 `_isRunning = false` 再抛出，对齐 macOS `resumeHotkeyListening` 的"恢复失败不留下
自认为在跑、实际热键已死的状态"。Windows 当前经由 `AppCoordinator.ReloadAndReevaluateAsync`
的整体 `Stop/Dispose/重建` 路径，未直接调用该方法（macOS 用 Suspend/Resume，Windows 用重建），
此处修改为直译保真、防止未来接线时踩坑。

macOS 4c33be2 里的 `build_xcode.sh`（`ditto` 替代 `zip -r` 保 framework 符号链接）纯属 macOS
打包问题，Windows 走 Inno Setup 目录式部署、无 framework bundle，不涉及。

### 14.1 测试

- `Tests/VoiceTyper.Tests/LlmCorrectorTests.cs`：断言改为 `CorrectionOutcome`；新增「模型返回与原文一致的文本仍报 `Corrected` 而非 `FellBack`」。
- `Tests/VoiceTyper.Tests/LocalAsrSessionCapTests.cs`（新）：`_pendingAudio` 上限裁剪与一次性触发（引擎返回 `null` 的同步路径，无需真实模型）。
- `Tests/VoiceTyper.Tests/TextInsertionServiceTests.cs`（新）：`ShouldInheritPendingSnapshot` 的继承/不继承判定。
- 未在真机上跑过 `dotnet test`（见 §13.2 的既有说明）。


---

## 15. 与 macOS 3.5.0 的对齐（3.5.0）

§13 / §14 把 Windows 拉到 macOS 3.2.1。此后 macOS 经历了 R5（首启引导、热键触发方式与就绪反馈、
HUD 反馈与性能优化）、3.3.x 的默认值与加载期修复、3.4.0 的双语界面（已同步）以及 R7（耗时度量、LLM 提速、
输入设备、修饰键热键、动效）。本节记录 Windows 侧的落地方式与**有意的差异**；逐项变更清单见 [CHANGELOG.md](CHANGELOG.md)。

### 15.1 控制器：一次听写 = 一个 `Utterance`

`VoiceTyperController` 重写为与 macOS 同构的结构：

- 同一时刻至多一个 `Utterance`（会话 + 前台窗口 + 起点时间 + 阶段 + 耗时度量），所有终止路径
  （识别完成 / 出错 / Esc 取消 / 短录音丢弃 / 组合手势作废 / `Stop()`）只走 `Finish()`，
  靠「先取走 `_active` 再处理」保证幂等。§13/§14 里为「旧会话在后台完成」写的
  `ReferenceEquals` 分支和「复制到剪贴板」兜底因此被取代：不再允许听写重叠，新的一次按键在上一段未结束时被拒绝并提示。
- 外部依赖经 `Core/DictationAbstractions.cs` 的接口注入（`IHotkeyListening` / `IAudioCapturing` /
  `ITextInserting` / `IDictationSession(Factory)`），时钟与静音探测调度可注入，状态机可脱离真实钩子与麦克风单测。
- **门禁**：`BlockedReason` 非空时热键照常监听，按下只提示不开始录音。门禁只拦「新开一段听写」——已有听写进行时
  松键 / 切换模式的第二次按键必须放行（空闲卸载后首次按热键会触发模型加载，协调器随后置上门禁，这是真实会发生的时序）。
- **触发方式**：`hotkey.mode = hold | toggle`。单独修饰键的 toggle 以「干净单击的松开」为切换点。
- **Esc 窗口**：`IHotkeyListening.AcceptsCancelWhenInactive`。默认 Esc 只在按住热键期间受理（否则会吞掉用户正常使用的
  Esc）；有听写进行时（识别阶段、切换模式的录音阶段）打开，收尾时关闭。窗口内的 Esc 被消费。

### 15.2 热键：单独修饰键支持右 Ctrl 与右 Alt

macOS 支持右 ⌘ / 右 ⌥ / 左 ⌥ / 右 ⌃。Windows 上低级钩子**不能吞掉修饰键事件**（吞掉会破坏其他应用看到的 down/up 配对），
所以只有「单击的系统副作用可以被绕开」的修饰键才能用。左 Alt 单击会激活菜单栏（随后的 `Ctrl+V` 粘贴落空）且是近一半
快捷键的前缀、Win 单击弹开始菜单、Shift 单击在中文输入法里切换中英文、左 Ctrl 是几乎所有快捷键的前缀——均不支持；
**右 Ctrl** 单击没有任何系统行为；**右 Alt** 的菜单栏激活副作用用「哑键掩码」绕开（见下）。

`HotkeyStateMachine.ForModifierOnly` 实现「干净单击」：目标键按下且此刻没有别的修饰键 → `Press`；按住期间出现任何非修饰键、
另一个修饰键或鼠标按下（`WH_MOUSE_LL`，仅此类热键才安装，覆盖 Ctrl+点击 / Ctrl+滚轮）→ `GestureCancel`，每次手势最多一次；
干净抬起 → `Release`。Esc 是用户明确的取消意图，走 `Cancel` 而不是静默的 `GestureCancel`。右 Alt 走同一状态机、事件同样
全部放行（`RightAlt_CleanTap_NeverConsumes_LikeRightCtrl`）。

**右 Alt 的菜单栏掩码**（2026-10-08 设计，依据同日本机 Win10 19045 探针实验）：Windows 在**松开**孤立 Alt 时才激活前台
窗口的菜单栏，且「按住期间出现过其他键」即按组合快捷键处理、不激活。因此 `HotkeyService` 在右 Alt 干净手势开始的
`Press` 时同步 `SendInput` 一对哑键（VK 0xFF down + up，不映射任何字符、不影响修饰键状态，AutoHotkey 的修饰键单击
热键即此手法）。掩码失败只记日志，退化为松开时菜单栏被激活（即没有右 Alt 热键之前的老行为），听写本身不受影响。

为什么不用另外两个候选方案（都有实测反证）：
- **吞掉 keyup**：低级钩子吞掉的事件不会更新 `GetAsyncKeyState` 的异步键状态表——实验里放行 down、吞掉 up 后
  `VK_MENU` 的异步状态**永久卡在按下**；`TextInsertionService.AreNonPasteModifiersHeld` 会一直误判 Alt 按住，所有
  `Ctrl+V` 插入降级为「已复制到剪贴板」，前台应用的按键状态同步也被污染。
- **不处理菜单栏**：孤立右 Alt down→up 实测（记事本 + `GetGUIThreadInfo` 的 `GUI_INMENUMODE`）确实进入菜单模式；
  掩码组（Alt down + 哑键对 + Alt up）实测不进入。

AltGr 兼容性：欧洲键盘布局按下 AltGr 时系统会先注入一个假的左 Ctrl（或右 Alt 按下时已有其他修饰键），「此刻没有别的
修饰键才触发」的判定会直接不接管，组合字符不受任何影响；少数无假 Ctrl 的布局上会短暂进入录音再被 `GestureCancel`
静默丢弃（HUD 闪烁已有抑制）。右 Alt+Tab、右 Alt+F4 等组合按住期间即作废手势，照常传递给系统。

⚠️ 待真机验证（本节掩码行为目前仅有注入式按键 + 记事本的自动化实验证据）：物理右 Alt 键在记事本 / Word / 浏览器里
单击触发听写且松开后菜单栏不激活；AltGr 布局键盘打字不受影响；右 Alt+Tab 切窗口正常；哑键对个别以原始输入扫描全部
按键的程序（游戏、远程桌面客户端）无可感知干扰。

### 15.3 输入设备

macOS 的问题是蓝牙耳机进入通话模式；Windows 的对应问题在于原实现取的是 `Role.Communications` 端点，蓝牙耳机连接时它几乎总是
「免提通话」端点。改为 `Role.Console`，并加策略 `audio.input_device`（`auto` / `system` / 端点 ID）：`auto` 仅在默认输入与默认播放
**都**是蓝牙、且存在「内置麦克风」（非蓝牙、非 USB、`PKEY_AudioEndpoint_FormFactor` 为麦克风）时改用它。

⚠️ 端点分类依据 `PKEY_Device_EnumeratorName`（BTHENUM / USB / HDAUDIO …），读不到时退回名称关键字（`Hands-Free` / 蓝牙 / 免提 / USB）。
**这套分类没有在真机上核对过**；纯函数部分（`AudioInputSelector`、`AudioDeviceCatalog.ClassifyTransport`）有单测，
每次录音的耗时日志会记录分类结果供真机核对。

### 15.4 模型下载

`ModelDownloader` 两条路径：单连接（不变，处理了 `416`）与四段并行（≥ 32MB，即 230MB 的权重）。分段用
`Range: bytes=0-0` 探测总长（该端点 `HEAD` 返回 404），各段写独立 `.segN` 文件（续传只看文件长度，不需要任何副文件），
最后按序拼成 `.part`；**任何异常都永久停用分段并落回单连接**——分段只是优化，不能让它把首次安装唯一的必经之路带崩。
最终以固定 sha256 为准。协调器负责失败后 5s / 20s / 60s 的自动退避重试。

`HttpMessageHandler`、文件清单、落点与地址可注入，`ModelDownloaderTests` 用内存里的 Range 服务覆盖了成功 / 忽略 Range / 续传 /
校验失败 / 取消，不联网。⚠️ 真实 ModelScope → OSS 的多段并行是否被接受仍需真机（真实网络）确认；不被接受时的回落路径已有测试。

### 15.5 HUD

`RecordingHud` 重写：电平波形（−50…0 dBFS 映射）、状态行含输入设备名（超 14 字截断）、两行尾部预览（`HudTextLayout.FitTail`，
纯逻辑、测量函数注入）、「纠错中…」、识别为空 / 未就绪 / 错误的一次性提示、三种落点、按 `DeviceDpi` 缩放全部像素尺寸、
系统关闭动画时不做呼吸与脉冲。宽度按档位（420 / 560 / 700 / 860px @96DPI，上限为屏幕宽度的一半）增长，避免一边识别一边窗口抖动。（§28 起按词换行、最多三行；§29 起宽度为 400 → 600 两档、只增不减，超出三行按整行滚动。）

有意的差异：不做「收声」呼气与结果图标弹入动效；「校对中」用文字亮度呼吸代替图层遮罩流光；WinForms 分层窗口只能整体调透明度，
所以文字与背景一起变淡（下限 40%）。

### 15.6 已修复的既有缺陷

- 原工程无法编译（`MemoryMarshal.Cast(byte[])` 在 C# 14 下的重载变化；xunit v3 才有的 `Assert.SkipWhen`）。
- `interface_language` 没有被序列化：保存任意设置后，界面语言在重启时回到中文。
- 热键保存路径用全新的 `HotkeyConfig` 覆盖整个热键配置，会丢掉触发方式。
- 录音使用 `Role.Communications`（见 §15.3）。

### 15.7 测试

主机为 macOS 时的做法：`dotnet build -r win-x64 -p:EnableWindowsTargeting=true` 交叉编译；把测试产物运行时配置里的
`Microsoft.WindowsDesktop.App` 框架依赖去掉即可在 macOS 上运行不触碰 WinForms 的用例（本地已有 SenseVoice 模型缓存时端到端识别用例
也会真跑，使用 osx-arm64 的 ONNX Runtime）。**触碰 WinForms / Win32 的部分（钩子、剪贴板、SendInput、窗体绘制）无法在这样的环境里运行，
它们的正确性只能靠真机验证。**

## 16. 2026-09-30 下载故障与设置窗口重做

### 16.1 故障证据与处理

本机旧日志记录：ModelScope 权重先返回 HTTP 403，两个备用源随后 SSL 握手失败。
原实现只保留最后一个来源的外层 Message，无法还原当时的证书/代理/握手原因，不能将旧故障
直接归因为 TLS 版本。本次在正常 Windows 网络环境探测到 ModelScope API 会以
`200 + Content-Range` 返回指定范围；同机官方 resolve 路径仍返回 403。
两个 Hugging Face 入口可能重定向至同一 CDN 主机，不是完全独立的故障域。

下载器现兼容 200/206，但必须验证 bytes 单位、起止偏移、总长和可用的 Content-Length。
不匹配时回退，固定 SHA256 保持不变。403/不可恢复 4xx、TLS/代理认证故障立即切源；
超时、断流、429/5xx 允许有限重试。所有来源均为不可恢复故障时停止自动重试，可手动重试。
断流保留 `.part`，校验失败/无效范围/越界时才丢弃。分段与跨源数据最终由固定哈希裁决。

`DownloadFailure` 汇总全部来源，记录脱敏异常链、HRESULT、Win32 错误码与响应主机。
证书回调记录 SslPolicyErrors 和证书链状态枚举，仍拒绝验证失败；系统 TLS 与默认代理策略不变。
签名 URL、URL 内凭据及查询参数不进入日志。诊断窗口可选中文字复制，不自动覆盖剪贴板。
本次未修改 macOS 或 fbank、LFR/CMVN、CTC、模型契约，ASR 金标准夹具继续共用。

### 16.2 设置与保存语义

五页分组见 [Windows README](README.md#设置)。`SetupForm.cs` 保留状态、录制热键和协调器接口，
`SetupForm.Layout.cs` 提供侧栏、公共布局、折叠参数、跨页草稿与统一操作区。
状态刷新与重复打开不能覆盖草稿；关闭保留草稿并恢复已保存透明度，重新打开继续预览；撤销恢复。
模型就绪不会自动隐藏含未保存修改的窗口。

统一保存先校验热键与启用的纠错地址/模型，在写密钥前拒绝活跃听写期间的破坏性修改。
热键和输入设备变更也参与控制器重建判断；保存期间禁止继续编辑。配置保存成功后更新开机自启，
自启失败明确提示部分成功并恢复实际注册表状态，不在拒绝保存时偷偷改变自启。
密钥与 YAML 分开写入，若密钥已更新但 YAML 写入失败，明确提示部分成功并保留草稿重试。

### 16.3 已完成验证

- Windows x64 本机构建、Release 发布成功。原有 NU1510 包裁剪提示和 HudTextLayoutTests 的
  xUnit2000 提示仍存在，本次无新增编译警告。
- 全套 290 项：通过 289 项，唯一跳过为默认关闭的真实联网验收，包含真实语音金标准推理。
- 单独启用联网验收：四文件完整下载、全部固定 SHA256、刚下载模型的 ONNX 会话加载通过。
  首次下载/校验约 37 秒；后续含加载约 30 秒，为本机当次观测，不是性能基准。
- STA 用例验证跨页草稿、后台载入不覆盖、保存失败保留、保存包含热键/设备/密钥与撤销恢复预览。
  真实 WinForms 渲染覆盖中英文五页及窄窗口权限/长错误状态，断言保存按钮未裁切。
- 可运行产物在 `windows/bin/preview-win-x64/`，预览在 `windows/obj/settings-preview/`，均不提交。
  未重装现有应用、未替换用户模型。arm64、实际 DPI 跨屏、热键/权限/剪贴板和长期运行仍需手工验收。

联网验收仅在显式设置 `VOICETYPER_VERIFY_DOWNLOAD=1` 后运行
`dotnet test windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj --filter FullyQualifiedName~RealNetwork_AllPinnedFilesDownloadAndVerify`。
模型写临时测试目录，结束清理，不触碰用户模型。窗口预览显式设置 `VOICETYPER_SETTINGS_PREVIEW`
为输出目录，并用 `--filter FullyQualifiedName~RenderSettingsPreviews`；使用虚构数据，不读取 SecretStore。
平时 `dotnet test` 不联网、不写用户配置或密钥。

### 16.4 手工验收

1. 退出旧版后运行新 x64 产物。跨页编辑、关闭/重开，检查草稿保留；撤销恢复字段与浮窗透明度。
   保存并重启确认持久化，分别修改热键/麦克风，确认真实听写采用新值。
2. 在独立测试账户验证首次下载、下载中取消、断网/恢复、最终加载；不删除用户原模型。
   取消不触发自动重试，断流可续传。使用不可用代理检查分类与详情，恢复代理后手动重试。
3. 禁用/恢复系统麦克风权限，检查横幅、诊断与重新检测。录制热键时不触发听写，离页恢复监听；
   听写中修改热键/设备并保存应被拒绝，录音不中断。
4. 在记事本听写，确认文字插入与原剪贴板恢复；另测目标应用管理员权限造成的输入限制提示。
5. 检查中文/英文、长设备名称、最小窗口、100%/125%/150%/200% 系统缩放与跨 DPI 显示器移动：
   换行、滚动、Tab 焦点和保存按钮均可用，此项尚未宣称真机通过。
6. 核对开机自启注册表与重新登录、界面语言重启；测试纠错地址/错误密钥/超时，确认失败保留
   原识别文本且日志无密钥。

## 17. 2026-10-02 审查分诊修复批次

工单与原始审查的编号对照见 [dev-docs/reviews/windows-review-history.md](../dev-docs/reviews/windows-review-history.md) §2.3。

### 17.1 当前不变量与所有权

- **加载占位**：`AsrService._inFlightLoad` 是 `TaskCompletionSource`，在工作开始前发布，清理按身份匹配。
  合并重载完成后调用方的 Task 才完成。
- **会话租约**：`MakeSession` 递增 `_activeSessions`，`LocalAsrSession.Close()`（幂等）恰好释放一次。
  租约大于 0 时不安排空闲计时；已入队的卸载闭包在 `AsrPump` 上执行前再检查一次。
  引擎仍只在 `AsrPump` 上 Dispose。
- **预览窗口**：有效值在每次 `MakeSession` 时现算（显式配置 > 校准结果 > 15 秒）；校准结果按
  `(模型文件, 线程数)` 缓存，写回发生在 UI 线程续体。
- **门禁事实源**：破坏性操作用 `VoiceTyperController.HasActiveDictation`，不用会被错误提示覆盖的显示状态。
- **剪贴板**：应用级唯一 `TextInsertionService`（协调器持有，控制器借用）；恢复闭包只处理仍属于自己的 pending。
- **采集**：`AudioCaptureService.CaptureContext` 拥有单次采集的 capture/device/缓冲/重采样器与事件订阅，
  回调只操作自己捕获的上下文；`_current` 之外的旧上下文由各自的 `RecordingStopped` 释放。
- **配置范围**：`ConfigLimits` 是设置页控件与 `AppConfig.Validated()` 共用的唯一来源。

### 17.2 工单状态

| 工单 | 代码 | 自动化测试 | 备注 |
| --- | --- | --- | --- |
| T1-0 / T1-1 / T1-2 / T2-2 | 完成 | 已编写（`AsrServiceLifecycleTests`） | 经 `IAsrEngine` 与注入的 locate/build/schedule 接缝 |
| T1-3 | 完成 | 控制器部分已编写 | 协调器门禁无测试 harness，靠代码审查 |
| T1-4 | 完成 | 未新增 | 构造顺序调整，没有原生资源计数手段 |
| T1-5 | 完成 | 已编写（`AsrPumpTests`） | 采集服务的同类修改靠代码审查 |
| T1-6 | 完成 | 判定函数已编写 | 真实剪贴板路径靠手工验证 |
| T1-7 | 完成 | 已编写（`AppLogRotationTests`） | |
| T2-1 / T2-7 | 完成 | 已编写 | |
| T2-3 | 完成 | 控制器事件已编写 | HUD 绘制资源与副标题靠手工验证 |
| T2-4 | 完成 | 无 | 协调器无 harness，靠代码审查 |
| T2-5 | 完成 | 已编写 | |
| T2-6 | 完成 | 无 | `WasapiCapture` 无法替身，靠手工验证 |
| T3-1 第一步 | 测试已写 | 未运行 | 见 17.4 |
| T3-2 | **未做** | — | 需要用户在真机采集数据，agent 不得自行判定 |

### 17.3 验证状态

| 项 | 状态 |
| --- | --- |
| 代码完成 | 是（T3-2 除外，按分诊要求先采数据） |
| `dotnet build` / `dotnet test` | **未验证**：本批次在没有 .NET SDK 的 Linux 环境完成，一次都没有编译或运行 |
| Windows x64 真机 | **未验证** |
| Windows arm64 真机 | **未验证** |

合并前必须先在带 .NET 10 SDK 的环境运行 `dotnet test`，并修正可能的编译或用例问题。

### 17.4 T3-1 重采样测量

`ResamplerStreamingTests` 用生产同一条链（`AudioCaptureService.BuildResamplingChain` /
`DrainResampled`）对 48k/44.1k、单/双声道、10ms 固定与 7–13ms 随机分块做流式与一次性输出的对比，
指标写入测试输出（样本数偏差、SNR、最大相邻跳变）。常规运行只断言样本数偏差 < 1%；设置
`VOICETYPER_RESAMPLER_STRICT=1` 才断言 SNR ≥ 40dB。**测量结果尚未产生**。判定规则：达标则不改实现并在此记录
结论；不达标才改为 `WdlResampler` 输入驱动。

### 17.5 手工验证清单（Windows 真机）

1. 删除模型目录后启动 → 自动下载 → 下载完成后不重启即可听写；断网使下载失败 → 恢复后手动重试 → 就绪。
2. 空闲卸载设为 1 分钟，等待卸载 → 按热键说约 90 秒 → 正常出字。
3. 录音中连点两次「重新加载模型」、保存设备设置、尝试录制热键：当前听写都应正常上屏，并看到拒绝原因。
4. 先复制文本 X → 三次间隔小于 1 秒的短听写 → 最终剪贴板为 X；复制 X → 听写 → 1 秒内保存热键设置 → 再听写 → 最终为 X。
5. Esc 取消后立即重按热键，连续 20 次均正常录音；录音中拔掉 USB 麦克风 → 本次结束并提示 → 插回后正常。
6. 配置不可达的 LLM 地址后听写：成功提示带「已使用识别原文（纠错未成功）」。

## 18. 2026-10-09 按热键到可开口的延迟

### 18.1 证据（Windows 10 真机日志，3.5.1）

用户反馈每次按热键都要等 2–3 秒浮窗才出现、才能说话，不只是第一次。日志里 `capture_start`（控制器开始处理
热键 → 麦克风打开）按距上一次录音的间隔明显分成两档：

| 距上次录音 | `capture_start` | 样本 |
| --- | --- | --- |
| ≤ 约 9 秒 | 412–541 ms | 00:31:41 → 463，00:31:44 → 447，00:25:27（间隔 9.3 秒）→ 518 |
| ≥ 约 15 秒 | 917–1178 ms | 23:41:04（间隔 15.5 秒）→ 1006，00:12:36 → 1178 |

`first_buffer − capture_start` 稳定在 13–17 ms：采集一开始就有数据，耗时全在打开之前。单独修饰键热键另有
150 ms 浮窗防闪烁延迟。日志能解释的是 0.6–1.35 秒；与用户感知的 2–3 秒之间的差距当时没有数据（钩子到控制器的
排队、浮窗真正画出来的时刻都没记录），因此本批次先补计时。

### 18.2 原因与改动

1. **打开麦克风在 UI 线程上同步执行**（`VoiceTyperController.BeginDictationSession` → `AudioCaptureService.Start`）：
   每次按键都新建枚举器、「自动」策略下枚举全部采集端点并读属性、再读默认播放端点，然后激活 IAudioClient、
   `StartRecording`（NAudio 在调用线程上做 `IAudioClient.Initialize`，已反编译 NAudio.Wasapi 2.2.1 核实）。
   浮窗要等这一切做完、`StateChanged(Recording)` 之后才出现。
2. **两档差距约 0.5–0.6 秒**，分界在间隔 9.3–15 秒之间。推断是声卡或驱动空闲约 10 秒后进入低功耗、
   再次打开时要唤醒。**未验证**；本批次不处理这一项（见 18.6）。
3. **UI 线程同时承载全局键盘 / 鼠标低级钩子**：阻塞期间整机键鼠事件都要等钩子返回，按住热键时的自动重复
   还会撞上 `LowLevelHooksTimeout`。日志里的「键盘钩子长时间无回调」是否与此有关**未验证**。

改动：

- **采集服务控制线程**：`AudioCaptureService` 新增专用 MTA 线程，解析设备、构造 `WasapiCapture`、
  `StartRecording`、`StopRecording`、释放全部在它上面串行执行。`IAudioCapturing.Start` 改为
  `BeginStart(policy, completed)`；完成前 `StopWithoutResult` 即撤销（代号 `_pendingStart` 在锁内清零，
  控制线程在打开设备后、置 `_running` 前、`StartRecording` 后三处检查）。`_lock` 不再在任何 WASAPI 调用期间持有。
  `MicPermissionProbe` 走同步包装 `Start`。
- **`RecordingStopped` 线程变化**：采集器在没有 `SynchronizationContext` 的控制线程上构造后，NAudio 在采集线程上
  直接触发 `RecordingStopped`（此前经 UI 线程同步上下文投递）。设备意外断开时的收尾依赖 `_current` 仍指向本
  上下文，因此改为「收尾 → 释放」在同一个 UI 投递里依次执行；释放本身排回控制线程。
- **控制器 Starting 阶段**：`Phase { Starting, Recording, Recognizing }`。按下即 `StateChanged(Recording)`；
  启动完成进入 Recording 并开始静音探测；采集已开始且收到第一段电平后触发 `MicrophoneReady`（两者从不同线程
  投递到 UI 线程，先后不定，任一顺序都只触发一次）。Starting 期间松键 / 切换模式再按 / Esc / 组合手势 / Stop
  都会撤销启动；松键时按住不足 0.3 秒照旧静默丢弃，超过则 `Outcome.NotReady` → `ReleasedBeforeReady`。
  迟到的启动结果按 `ReferenceEquals(_active, utterance) && Phase == Starting` 作废。
- **HUD**：新增 `Phase.Preparing`（「麦克风启动中…」、灰色静止圆点、平直暗波形、不计时）；`ShowRecording` 从
  Preparing 原地切换时保留锚点。协调器在 Recording 时显示 Preparing，在 `MicrophoneReady` 时切到「录音中」；
  单独修饰键的 150 ms 防闪烁计时从按下算起，到点时按是否已就绪选择显示哪一种。引导页的「录音中」也改为以
  `MicrophoneReady` 为准。
- **输入端点缓存**：`OpenInputDevice` 按策略缓存解析结果（端点 ID + 设备描述），命中时只剩 `GetDevice(id)`；
  `IMMNotificationClient` 的增删、启停用、默认设备变化递增拓扑版本，并合并成一次后台重新预解析
  （属性变化不处理：驱动会频繁上报，且不影响选哪个端点）。通知注册失败则不缓存；缓存端点打开失败或启动失败时
  作废。控制器 `Start` 时调用 `PrepareInput` 预解析。

### 18.3 新增耗时字段

均为毫秒，`-` 表示本次没有该值。除 `key_lag`、`dispatch` 与 `AudioStartTimings` 的几段外，「距按下」均以
控制器开始处理热键（`PressedAt`）为起点，与旧数据的 `capture_start`、`first_buffer` 可比。

| 字段 | 含义 |
| --- | --- |
| `key_lag` | 系统给按键事件打的时间戳（`KBDLLHOOKSTRUCT.time`）到钩子回调；UI 线程被阻塞时变大 |
| `dispatch` | 钩子回调到控制器处理热键（投递到 UI 消息队列的排队时间） |
| `start_queue` | 发起启动到控制线程开始处理（控制线程正在后台预解析时才不为 0） |
| `dev_resolve` | 选定并打开输入端点 |
| `dev_cached` | 1 = 端点命中缓存 |
| `activate` | 构造 `WasapiCapture`：激活 IAudioClient、读混音格式 |
| `init` | `StartRecording`：`IAudioClient.Initialize` 与采集线程启动 |
| `capture_start` | 距按下：麦克风启动完成（控制器在 UI 线程上收到结果） |
| `first_buffer` | 距按下：第一段音频到达（在音频线程上取时） |
| `hud_shown` | 距按下：浮窗第一次画到屏幕上（`OnPaint` 执行完） |
| `hud_ready` | 距按下：浮窗第一次画出「录音中」，即用户被告知可以开口 |

「录音启动」日志行同时给出 `queue/resolve(cached)/activate/init`，覆盖不进耗时摘要的麦克风探测。
用户感知的等待 ≈ `key_lag + dispatch + hud_ready`。

### 18.4 验证状态

| 项 | 状态 |
| --- | --- |
| macOS 主机交叉编译（win-x64） | 通过，0 警告 |
| `dotnet test`（macOS 主机） | 343 通过、1 跳过；5 项 `SetupFormTests` 因需要 WinForms STA 线程在 macOS 上无法运行，改动前同样失败 |
| NAudio 线程行为 | 反编译 NAudio.Wasapi 2.2.1 核实：构造时捕获 `SynchronizationContext.Current`；`StartRecording` 在调用线程上 `Initialize`；`StopRecording` 只置标记 |
| 非公开类实现 `IMMNotificationClient` 的 COM 回调 | **未验证**；失败时日志有「注册音频端点变化通知失败」，缓存自动停用 |
| Windows 真机 | **未验证** |

### 18.5 真机采集步骤

1. 安装本版本，确认设置里输入设备为「自动」。打开日志：
   `Get-Content "$env:LOCALAPPDATA\VoiceTyper\logs\app.log" -Wait -Tail 50`。
2. 启动后确认没有「注册音频端点变化通知失败」。
3. 两档各做 5 次以上：连续听写（间隔 < 5 秒）与间隔 > 20 秒的听写。每次说一句话即可。
4. 观感：按下后浮窗是否立刻出现「麦克风启动中…」，变红「录音中」后再开口，开头的字是否完整。
5. 按下后立刻松开（< 0.3 秒）：应无提示；按住约 0.5 秒、在变红之前松开：应提示「麦克风还没准备好」
   （若麦克风打开很快、来不及在变红前松开，这一项可跳过）。
6. 录音中拔插 USB / 蓝牙麦克风：本次结束并提示「输入设备已变化」，已录内容正常上屏；随后一次听写
   `dev_cached=0`，再下一次 `dev_cached=1`。
7. 按住右 Ctrl 时移动鼠标、在别的窗口打字：不应再出现卡顿。
8. 把 `[metrics]` 与「录音启动」两类日志行发回，用于判断 18.6 的下一步。

### 18.6 留待数据决定

- 若 `init` 仍占大头（预期如此，尤其是空闲后的那一档），下一步是 **预初始化 IAudioClient**：空闲时完成
  `Initialize` 但不 `Start`，按键时只 `Start`。需要先在真机确认已初始化未启动的流**不会**点亮任务栏麦克风图标、
  不会出现在「隐私 → 麦克风 → 正在使用」里，否则与「不做常驻监听」的定位冲突（macOS 同理否决过 pre-roll，
  见 `macos/DESIGN.md` §4.3）；还要确认它能否阻止空闲约 10 秒后的低功耗。
- 若 `dev_resolve` 在命中缓存后仍明显，检查 `GetDevice` 或 `device.State` 本身的耗时。
- 若 `key_lag` / `dispatch` 偏大，说明 UI 线程还有别的阻塞来源，需要再排查。

## 19. 2026-10-09 交互与性能修正后的遗留项

本批次的改动见 [CHANGELOG.md](CHANGELOG.md)。以下是同一轮代码审查中**没有做**的项目，及原因，供后续接手：

| 项 | 为什么没做 |
| --- | --- |
| 含 Alt / Win 的组合热键，主键被吞后系统看到孤立的 Alt / Win 松开，可能弹出菜单栏 / 开始菜单 | 推断出的问题，需要真机确认；修法是复用 §15.2 右 Alt 的哑键掩码，对 Alt / Win 修饰键都注入 |
| ORT 内存池（长听写 `ctc_logits` 约 200MB）用完不还给系统；Windows 11 对后台进程的 EcoQoS 降频 | 都要真机对比常驻内存与推理耗时（`preview_max`、`asr`）后再决定 |
| 剪贴板快照在 UI 线程上逐格式读取，延迟渲染的来源（Excel / Word）可能很慢 | 已在 §22.2 改为识别阶段后台备份；真机效果待验证 |
| 改任何设置都重建整个控制器（采集服务、热键钩子、HTTP 客户端） | 收益小（设置极少改）、改动面大；若要做，让采集 / 热键服务跟随应用生命周期 |
| 热键自检把鼠标输入也算作「有输入」，只用鼠标时每约 2.5 分钟误重装一次钩子 | 修法是用 Raw Input 区分键盘，需真机验证 |
| 浮窗字体按固定磅值、尺寸按显示器 DPI，混合 DPI 多屏下文字大小可能不一致；设置页配色 / 浮窗逐像素半透明（a9cb02f，已回退） | 需要多显示器真机；半透明渲染建议拆小再做 |
| 界面语言保存后无需重启即生效 | 托盘菜单、设置窗口文案都在构造时取，要重建；风险与收益不成比例 |
| 切换模式下目标窗口改在停止录音时记录 | 行为变化，需和 macOS 一起评估 |


## 20. 2026-10-09 Win11 真机「麦克风设备打开失败」排查

### 20.1 现象与根因

Win11 真机上安装后，设置页横幅报「麦克风设备打开失败：可能被其他应用独占，或驱动异常」，按热键只出现
HUD 外框、麦克风从未打开；其他应用录音正常。代码审查定位到两层问题：

1. **多声道端点被采集链路直接拒绝**（最可能的根因，待真机日志确认）：NAudio `WasapiCapture` 构造时用
   `IAudioClient.GetMixFormat` 的返回格式初始化共享模式流。Win11 麦克风阵列（Intel Smart Sound 等）的
   混音格式可能是 **4 声道**；`BuildResamplingChain` 此前对 >2 声道抛
   「暂不支持 N 声道的输入设备」。该异常的 Kind 是 `DeviceFailure`，被设置页映射成笼统的
   「可能被其他应用独占，或驱动异常」。其他应用正常，是因为它们显式请求单 / 立体声格式，由音频引擎
   自动转换——恰好构成「别的应用都好、就本应用坏」的表象。
2. **诊断信息在两层被丢弃**：`MicPermissionProbe` 把 `AudioStartException` 只按 Kind 归类，真实消息与
   HRESULT 既不落日志也不上界面；「被独占 / 驱动异常」是按分类的猜测文案，不是测得的事实。

（用户侧的两个表象均为预期行为：HUD 先进「录音中」再异步开麦克风，失败才收尾，所以会出现一个空外框；
Win32 桌面应用不出现在「隐私 → 麦克风」的应用列表里，也 没有"添加"按钮——该列表只列打包应用，桌面应用
只受全局「让桌面应用访问你的麦克风」开关约束。按 §MicProbeResult.Silent 的既定结论，隐私开关关闭的
表现为静音而非打开失败，可据此排除。）

### 20.2 修复

- `BuildResamplingChain`：新增 `MultichannelToMonoSampleProvider`（按帧取各声道平均，内部缓冲只增不减），
  3 声道及以上走它下混，不再拒绝设备。单测：`ResamplerStreamingTests`（3/4 声道纳入流式对比 +
  按帧平均的确定性用例）。**真实 4 声道设备的录音验证仍待真机**。
- `MicPermissionProbe`：返回 `MicProbeOutcome`（分类 + 失败详情），失败以 Error 级落完整异常
  （`permission` 类目）；`AudioCaptureService` 的通用失败包装拼入 `0x{HResult:X8}`。
- 设置页横幅与首启引导页：`DeviceFailure` 时把真实原因（HRESULT / 消息）拼在猜测文案后，便于对照
  `%LOCALAPPDATA%\VoiceTyper\logs\app.log` 反馈。

### 20.3 手工验证步骤（真机，Win11 多声道阵列优先）

1. 设备管理器确认默认输入为 4 声道麦克风阵列（或在「声音设置 → 输入 → 格式」里能看到多声道格式），
   安装新包后打开设置页：横幅不应再出现「设备打开失败」；引导页麦克风检测应为「可用」。
2. 按热键说一句话：HUD 变红、出现波形，松开后正常插入文本；`app.log` 的「录音启动」行 format 应为
   `48kHz(或 44.1kHz) float 4ch` 一类，且链路按帧平均下混。
3. 若真机仍失败：横幅现在会带括号内的真实原因，同时 `%LOCALAPPDATA%\VoiceTyper\logs\app.log` 有
   `permission: 麦克风探测失败（DeviceFailure）: …（…，0x…）` 完整一行——把它发回来即可定位
   （如 `0x88890008` 为设备被独占、`0x88890004` 为端点失效、`0x80070005` 为访问被拒）。

## 21. 2026-10-09 Win11 真机 HUD 空白透明（只剩顶部细线）

### 21.1 现象

§20 的麦克风问题修复后，同一台 Win11 真机上：按热键 HUD 只显示一个空白透明的框，窗口上侧有一条
细黑线，其余纯透明（背景、圆点、波形、文字全都不见了）；识别与文本上屏正常。Win10 机器上一切正常。

### 21.2 根因（高置信推断，待真机复验）

HUD 的整窗半透明由 WinForms `Form.Opacity`（默认 0.85）实现，即 `WS_EX_LAYERED` +
`SetLayeredWindowAttributes(LWA_ALPHA)`。`RecordingHud` 此前在句柄创建时无条件调用
`DwmSetWindowAttribute(DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND)`——这是 HUD 渲染路径里
**唯一**的 Win11 / Win10 分叉：Win11 22000+ 上该调用成功并启用 DWM 圆角；Win10 上返回错误
HRESULT、静默回退 `SetWindowRgn` 圆角 Region。与「Win10 正常、Win11 客户区不合成」的表象吻合。

对 `SetLayeredWindowAttributes` 分层窗口设置角偏好，DWM 会按「自管理形状的应用窗口」处理该窗口
（合成路径改变，并补 1px 顶部 DWM 边框——即用户看到的细黑线）；分层窗口的客户区内容则不再被合成。
公开案例（Stack Overflow 79014559「Rounding the corners of a tooltip window with
DWM_WINDOW_CORNER_PREFERENCE …」、Microsoft Q&A 1283812）报告了同类现象，社区通行做法正是
对分层窗口显式 `DWMWCP_DONOTROUND` 或改由位图自带圆角。

### 21.3 修复（代码审查 + Win10 本机单测通过；Win11 真机待验证）

`RecordingHud.RefreshCornerStrategy()` 取代只在句柄创建时执行一次的 `TryEnableDwmRoundCorners`：

- **分层窗口（`Opacity < 1`，读实际 `GWL_EXSTYLE` 判定）**：不再设置 `DWMWCP_ROUND`，改为显式
  `DWMWCP_DONOTROUND` + `DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE`（消除 1px 顶线），圆角回到
  与 Win10 完全一致的 Region 裁剪 + 自绘 1px 边框路径。两个 DWM 调用失败无害（Win10 上必然失败）。
- **不透明窗口（`Opacity = 1`，非分层）**：仍优先 DWM 圆角（平滑无锯齿），失败回退 Region。
- 透明度可在设置中实时调整，分层状态随之切换，因此 `ApplyConfig` / `ApplyOpacity` 也会重跑策略，
  并保证「DWM 圆角与 Region 互斥」的不变式（双向切换都会清理另一侧）。

单测 `HudCornerStrategyTests`（STA）：分层窗口必须走 Region；不透明窗口两者互斥；
透明度来回切换时策略正确换边。本机 Win10 全量 384 项：382 过 / 2 跳过 / 0 失败。

### 21.4 手工验证步骤（真机 Win11）

1. 安装新包，按热键：HUD 应立刻显示深灰半透明圆角框 + 圆点 / 波形 / 状态文字，识别中预览文本展开，
   不再出现「空白透明 + 顶部细线」。与 Win10 机器的观感应一致（差别仅剩圆角边缘为 Region 硬边）。
2. 设置 → 外观把浮窗不透明度调到 100%：HUD 变为完全不透明，圆角边缘应更平滑（DWM 圆角路径）；
   再调回 85%：恢复半透明且内容仍正常显示（验证切换路径）。
3. 若真机仍空白透明：说明该机的 DWM 对 `SetLayeredWindowAttributes` 分层窗口本身有更深的问题
   （与本修复的角偏好路径无关），下一步改用 `UpdateLayeredWindow` 逐像素 alpha 方案
   （a9cb02f 有可参考的实现，当时因改动面大被整体回退，见 §19 遗留项表）。

## 22. 2026-10-09 体验与性能优化批次

来源是一轮对 `windows/` 的代码审查，从中选定 10 项实施（变更清单见 [CHANGELOG.md](CHANGELOG.md)）。
本节记录有设计取舍的几项，以及验证状态。

### 22.1 范围

| 项 | 落点 |
| --- | --- |
| 剪贴板后台备份 | `TextInsertionService.PrepareForInsert` / `DiscardPreparedBackup`，控制器在进入识别时调用 |
| ReadyToRun | `VoiceTyper.csproj` 的 `PublishReadyToRun=true` |
| 纠错连接预热 | `LlmCorrector.WarmUp`，控制器在开始听写时调用 |
| 浮窗字体 | `RecordingHud` 改用 `UiFonts`（共享实例，不 Dispose） |
| 复制上一次识别结果 | 控制器 `FinalTextReady` 事件 → 协调器内存字段 → 托盘菜单 |
| 录制热键冲突提醒 | `HotkeyRecording.ConflictNote` |
| 浮窗跟随插入点 | `CaretLocator` + `RecordingHud.ResolveFollowPoint` |
| 麦克风探测按所选设备 | `MicPermissionProbe.Probe(AudioInputPolicy)` |
| 小修 | 日志目录挪到 `%LOCALAPPDATA%`；manifest 版本号；「麦克风启动中」不跑动画计时器 |

### 22.2 剪贴板后台备份

**问题**：`Insert` 在 UI 线程上调用 `SnapshotClipboard`，逐格式 `GetData`。来源应用做延迟渲染时每个格式都要它现场渲染；
UI 线程同时承载全局键盘 / 鼠标低级钩子，这段时间里钩子回调也被卡住（§18.1 的 `key_lag`）。

**做法**：控制器在 `OnTailChunk` 进入 Recognizing 时调用 `PrepareForInsert()`，起一条一次性后台 STA 线程执行同一个
`SnapshotClipboard`，并记下读取前后的剪贴板序列号（前后不等则整份作废）。`Insert` 取用时：

1. 仍有待恢复的临时文本（`_pendingRestore`）→ 走原有的“继承上一份原始快照”逻辑，不使用提前备份；
2. 否则取走后台结果；当前序列号与快照序列号相等才使用，不等（用户在识别 / 纠错期间复制了新内容）则丢弃并同步重新备份；
3. 后台任务仍在读：最多等 1.5 秒，超时放弃并同步备份。这个上限同时防住一种理论上的死锁——后台线程要回到 UI 线程取数据
   （剪贴板暂时由本进程持有）而 UI 线程在这里干等。

不插入文本的收尾（取消、出错、识别为空、焦点已变化、`CopyToClipboard`）都会丢弃提前备份，不让可能很大的剪贴板内容
一直占着内存。

**有意没做**：“单个超大格式直接跳过”。跳过意味着恢复时丢掉用户剪贴板里的那一格式，是静默的数据丢失；而数据在
`GetData` 时已经取进内存，跳过也省不下读取时间。后台备份之后这段读取已不在 UI 线程上，没有必要冒这个险。

**未验证的假设**：延迟渲染来源（Excel / Word）读取期间，`GetClipboardSequenceNumber` 不会因渲染而变化。若会变，
提前备份会被判作废、退回同步备份——功能不受影响，只是拿不到收益；此时日志里会出现“后台备份作废”的 Debug 行。

### 22.3 浮窗跟随文字插入点

`GetGUIThreadInfo(前台线程)` 取 `rcCaret` / `hwndCaret`，`ClientToScreen` 转屏幕坐标，落在插入点下方 8px（鼠标指针
仍是 24px）；下方放不下时翻到插入点上方。屏幕以参照点所在的屏为准。取不到（无 `hwndCaret`、矩形为空、坐标不在任何屏幕内、
异常）一律回落到鼠标位置，行为与之前一致。

覆盖面有限：只有使用系统插入符的应用才有数据（记事本、各类 Win32 / RichEdit 输入框）。Chrome、Electron（含 VS Code）、
UWP 自绘输入框不上报。对 DPI 不感知的目标进程，坐标可能被系统虚拟化而偏移；没有处理。

### 22.4 ReadyToRun 数据

macOS 主机交叉发布，同一份代码仅切换 `PublishReadyToRun`：

| | 目录 | ZIP |
| --- | ---: | ---: |
| win-x64 JIT → R2R | 15,992 → 18,572 KB | 5.75 → 6.83 MiB |
| win-arm64 JIT → R2R | 15,984 → 19,280 KB | 5.62 → 6.65 MiB |

文件数不变（13）。**启动收益没有测过**；若真机上冷启动到“可按热键”的耗时没有可感知的差别，应改回 `false`。

### 22.5 验证状态

| 项 | 状态 |
| --- | --- |
| macOS 主机交叉编译（win-x64，`--no-incremental`） | 通过，0 警告 |
| macOS 主机交叉发布 win-x64 / win-arm64（含 R2R） | 通过 |
| `dotnet test`（macOS 主机） | 407 项：398 过 / 1 跳过 / 8 失败；8 项为需要 STA 线程的 `SetupFormTests` ×5、`HudCornerStrategyTests` ×3，改动前后一致 |
| 新增单测 | 序列号判定、控制器的备份 / 丢弃调用点与 `FinalTextReady`、热键冲突表、`GUITHREADINFO` 布局、纠错预热（只发一次 / 无密钥 / 失败吞掉） |
| Windows 真机 | **全部未验证** |

### 22.6 真机验证步骤

1. **剪贴板**：在 Excel 里复制一大块单元格 → 听写一句 → 粘贴后原来的单元格内容应原样恢复；`app.log` 里 `insert` 与
   `key_lag` 应不再随选区大小增长。再做一次“识别期间复制了别的内容”：该内容必须保留，不得被旧备份覆盖。
2. **跟随光标**：设置里把浮窗位置改为“跟随光标”，在记事本里听写 → 浮窗应出现在输入位置下方；贴近屏幕底边时翻到上方；
   在 Chrome / VS Code 里应回落到鼠标位置。
3. **托盘「复制上一次识别结果」**：听写后在管理员窗口里（插入会失败）从菜单复制 → 能手动粘贴；没有结果时为灰色；
   听写进行中点击应提示稍后再试。
4. **热键冲突提醒**：录制 Ctrl+C / Alt+F4 / Ctrl+Space → 出现橙色提醒，仍可保存；录制 Ctrl+F2 无提醒。
5. **麦克风探测**：把输入设备手选为另一支麦克风，诊断页应测的是它（可临时禁用另一支验证）；保存设备后自动重测。
6. **纠错预热**：启用智能纠错，抓包 / 看服务端日志确认按下热键后出现一次无 `Authorization` 头的 `HEAD /`，连续听写 30 秒内不重复。
7. **ReadyToRun**：同一台机器分别安装有 / 无 R2R 的包，重启后计时“登录到第一次按热键出现浮窗”，比较冷启动。
8. 浮窗中文字体应与设置窗口一致；“麦克风启动中”阶段 CPU 应接近 0。

## 23. 2026-10-09 跟嘴 · 跟手 · 稳健：体验优化方案

来源是一轮对识别管线、控制器、HUD、设置与引导窗口的代码分析。目标按重要性排序：**识别跟嘴**（边说边出字）、
**上屏跟手**（松键到出字短）、**热键与剪贴板不被卡死**、其次是浮窗与设置页的体验。
下文所有延迟数字都是按代码与 §18 的真机日志**推算**的，不是实测；每一项的验证状态见 §23.6。

### 23.1 延迟链路（推算）

| 环节 | 现状 | 主要构成 | 目标 |
| --- | --- | --- | --- |
| 按下 → 可开口（`hud_ready`） | 0.4–1.2 s（§18 真机日志） | 打开麦克风（`init`），空闲约 10 秒后声卡唤醒 | 本批不动（见 23.5 的 A7） |
| 说话 → 预览出字 | 约 0.6–2 s | 600 ms 一块才触发一次预览；预览在跑时到的块被跳过且完成后不补跑；一次满窗预览最长约 0.75 s | P50 ≤ 500 ms |
| 松键 → 上屏 | 短句约 0.3–1 s | 终稿排在正在跑的预览后面 + 整段终稿 + 剪贴板与粘贴 | 终稿不再等预览 |
| 热键稳健性 | 插入时 UI 线程最多阻塞 1.5 s | 同在 UI 线程的低级键盘钩子回调超时会被系统静默摘除 | UI 线程上不再有长阻塞 |

### 23.2 方案与批次

**第一批（低风险、收益明确）**

| 编号 | 内容 |
| --- | --- |
| B1 | 剪贴板备份不再阻塞 UI 线程：插入时备份未就绪返回 `BackupPending`，控制器按 25 ms 轮询重试（复用修饰键等待的 `PendingInsert`），超时不碰剪贴板、提示从托盘找回结果 |
| B3 | 按住模式「卡键」看门狗：录音期间每 250 ms 比对热键的物理状态，UAC / Ctrl+Alt+Del / Win+L 等切到安全桌面后收不到松键事件时，按松键处理（此前只能录满 120 s 上限） |
| A1 | 预览改为事件驱动：采集块 600 ms → 200 ms；没有预览在跑、自上次预览累计 ≥ 300 ms 新音频且含语音、且占空比间隔已过时开始；占空比上限约 2/3 |
| A3 | 松键时中止正在跑的预览（ORT `RunOptions.Terminate`），终稿立即开跑；已排队未开始的预览直接作废 |
| A4 | 进程级退出 EcoQoS（`ProcessPowerThrottling`，执行速度节流）；失败只记日志 |
| 指标 | 耗时摘要新增 `final_wait`、`preview_avg`、`preview_abort`、`tail_speech`、`qos` |
| C3 | 浮窗提示：纠错中显示「再按 X 跳过」；录音接近 120 s 上限时显示倒计时 |

**第二批**

| 编号 | 内容 |
| --- | --- |
| B2 | 低级键盘 / 鼠标钩子移到专用线程（自带消息循环），状态机、健康检查、卡键看门狗都在该线程；UI 线程上的任何卡顿都不再影响热键 |
| A2 | 预览窗口按耗时预算校准：`窗口 = 0.3 s ÷ RTF`，限制在 6–15 s；校准跑两次取第二次（首次含内存池预热） |
| C1 | 预览文字区分「刚变化」与「已稳定」：与上一次预览的公共前缀之后的部分，约 300 ms 内以较暗的亮度显示 |
| C2 | 浮窗淡入 / 淡出（约 100 ms，仅在分层窗口且系统开启动画时） |
| C4 | 浮窗不拦截鼠标（`WS_EX_TRANSPARENT`，分层窗口下点击穿透） |
| D2 | 设置页改浮窗位置 / 不透明度时，弹一个约 2 秒的示例浮窗 |
| D3 | 诊断页显示最近 20 次听写的耗时，并提供「复制诊断信息」（不含任何识别文本） |

**第三批（本轮不做）**：A5 停顿处提前定稿分段（需与 macOS 一起评估，改识别管线）、A6 松键后补录、A7 连续听写保持麦克风、
C5 逐像素 alpha、D1 麦克风测试、E1–E3 引导页改版、B4 锁屏 / 睡眠恢复。

### 23.3 设计要点

**A1 预览触发规则**（`LocalAsrSession.SchedulePreview`）。触发点是每次 `SendAudio`（现在每 200 ms 一次）。
条件全部满足才开始：无预览在跑 → 非终稿阶段 → 自上次预览以来出现过语音 → 自上次预览开始累计 ≥ 4800 样本（300 ms）→ 已过 `_previewNotBefore`。
`_previewNotBefore = 预览结束 + 本次耗时 / 2`，所以推理线程的占空比 ≤ 2/3，慢机器上也不会 100% 占满一个核。
不引入定时器：录音期间下一个采集块最迟 200 ms 后到达，会再检查一次，所以预览完成时不必立即补查（那一刻占空比间隔必然还没过）。
采集块变小只增加 UI 线程上每秒 5 次的投递，每次是 3200 个样本的拷贝与 RMS。

**A3 中止预览**。`IAsrEngine.Abort()`（默认空实现，测试替身不必实现）置位引擎持有的 `RunOptions.Terminate`；`ResetAbort()` 在每个预览闭包开始时清除。
`FinalizeStream` 在有预览在飞时先置 `_finalizeRequested`（volatile）再 `Abort()`，已排队未开始的预览闭包看到标志直接返回。
终稿闭包前不需要再清除：下一个预览（下一个会话）开始时才清。被中止的预览抛出的异常因 `_isFinalizing` 已被忽略。
`RecognitionBuffer` 的固化状态（`_committedText` / `_committedN`）只在 `Recognize` 成功后才推进，中止不会留下半截状态；终稿本就整段重跑。

**A4 EcoQoS**。托盘应用没有前台窗口，Windows 11 会把后台进程放到能效核 / 降频。调用
`SetProcessInformation(ProcessPowerThrottling, {Version=1, ControlMask=EXECUTION_SPEED, StateMask=0})` 显式退出。
最初方案是「听写开始时关、空闲时恢复」，改为**启动时一次**：空闲时进程没有工作可调度，节流与否没有功耗差别，而开关会引入时序问题。
MMCSS（`AvSetMmThreadCharacteristics`）不做：采集线程由 NAudio 创建，拿不到线程句柄就无法 KISS 地设置，且没有丢帧证据。

**B1 剪贴板备份**。`TextInsertionService.Insert` 先取备份、后改剪贴板；备份来源依次是「继承上一次未恢复的原始快照」「后台预取完成且序列号未变」；
其余情况（预取未完成 / 失败 / 序列号变了）启动一次新的后台预取并返回 `BackupPending`。控制器每 25 ms 重试，最多 5 s（200 次）；
超过上限时**不碰剪贴板**，提示「剪贴板读取超时，未自动粘贴；可从托盘菜单复制上一次识别结果」。
同步 `SnapshotClipboard()` 因此不再出现在 `Insert` 路径上。听写被打断（新一轮开始 / 控制器停止）时，等待中的插入退化为「只复制」。

**B2 / B3 钩子线程与看门狗**。`HotkeyService` 持有一条专用线程：`PeekMessage` 建队列后循环 `GetMessage`；
`WM_APP` 表示执行队列里的动作（`Start` / `Stop` / 重装钩子同步等待其完成并回传异常），`WM_TIMER` 用线程定时器驱动
健康检查（30 s）与卡键看门狗（250 ms，仅在状态机处于接管态时开着）。钩子回调不再碰 UI 线程对象，只用 `UiDispatcher.PostAsync` 投递；
`LastTrigger` 改为在投递到 UI 线程的闭包里赋值，保持「回调执行时读到的就是触发它的那次按键」且无跨线程撕裂。
看门狗的判据：单独修饰键 → 目标键物理未按下；组合键 → 期望的修饰键中有物理未按下的。**不能检查主键**：主键事件被钩子消费，
不会更新 `GetAsyncKeyState`（§15.2 的实测）。连续两次（500 ms）判定才动作，调用状态机的 `ResetIfReleased` 并按松键分发。

**C1–C4**。C1 在 `ShowPreview` 里记下与上一次预览的公共前缀长度与时间；绘制时把显示行中最后 `变化长度` 个字符用暗色画（按行拆成两段，
用同一份 `StringFormat` 测量前段宽度）。C2 的淡入淡出只在窗口已分层（`Opacity < 1`）时进行，不透明度 100% 时直接显示 / 隐藏，
避免为了动画在非分层与分层之间切换而重走 §21 的 DWM 圆角路径。C4 在 `CreateParams` 里加 `WS_EX_TRANSPARENT`，只有分层窗口才真正点击穿透
（非分层窗口的 `HTTRANSPARENT` 无法穿透到其他进程）；因此「错误提示可点击打开设置页」不做。

### 23.4 有意没做 / 与最初方案不同

| 项 | 原因 |
| --- | --- |
| C3 切换模式下「再按 X 结束」 | 状态行已被输入设备名占满，加提示会截断设备名；要做需先重排顶栏 |
| C2 高度平滑过渡 | 每帧重建 Region，在没有真机的情况下收益不抵风险 |
| C4 错误提示点击打开设置页 | 与点击穿透互斥（见上） |
| A4 MMCSS | 见 23.3 |

### 23.5 新增耗时字段

| 字段 | 含义 |
| --- | --- |
| `final_wait` | 请求终稿到终稿真正开始推理的时间（等正在跑的预览 / 其他排队任务） |
| `preview_avg` | 预览从发起到文字送达 UI 线程的平均耗时（含排队）；`preview_max` 仍是纯推理最大值 |
| `preview_abort` | 1 = 松键时中止了一次在跑的预览 |
| `tail_speech` | 1 = 松键前最后 100 ms 仍有语音能量（说明可能需要补录，A6 的判据数据） |
| `qos` | 1 = 本进程已成功退出 EcoQoS 节流 |

### 23.6 验证状态与真机步骤

**实施状态**：第一批、第二批全部完成（第三批未做）。与 §23.2 的差异：A1 的「预览完成时立即补查」去掉了（那一刻占空比间隔必然未过，下一个 200 ms 采集块会再检查，见 23.3）；
D2 的恢复判据是「预览值等于已保存的不透明度」（`AppCoordinator.PreviewHudOpacity`），没有新增恢复回调，以免改动 `SetupFormTests` 依赖的 `OnPreviewHudOpacity` 契约。

| 项 | 状态 |
| --- | --- |
| macOS 主机交叉编译（win-x64 / win-arm64，`--no-incremental`） | 通过，0 警告 |
| `dotnet test`（macOS 主机） | 438 项：429 过 / 1 跳过 / 8 失败；8 项仍是需要 STA 线程的 `SetupFormTests` ×5、`HudCornerStrategyTests` ×3，改动前后失败列表一致 |
| 新增单测 | 卡键看门狗 7 项、预览调度 / 中止 / 终稿清标志 3 项、预览窗口预算 8 项、耗时新字段、最近听写与诊断信息、剪贴板备份重试 3 项、MSG / 节流结构体布局 |
| 真实模型 | `RunOptions.Terminate`：置位后推理抛异常、清除后同一引擎结果与中止前一致（`AbortTerminatesRun_AndResetAbortRestoresNormalRecognition`，macOS 主机的 ORT 上跑过） |
| 未被测试覆盖 | 钩子线程（`HookThread`、线程定时器、卡键看门狗的 `GetAsyncKeyState` 判据）、`SetProcessInformation`、`TextInsertionService.TryGetBackup`、HUD 的淡入淡出 / 点击穿透 / 变化着色 / 倒计时、设置页示例浮窗与诊断卡片的外观 |
| Windows 真机 | **全部未验证** |

**真机验证步骤**（Win10 与 Win11 各做一遍）：

1. **跟嘴**：说一句 15 秒以上的话，观察浮窗出字节奏；`app.log` 里 `[metrics]` 的 `preview_avg` 与 `previews` 对比改动前（`previews` 应明显更多、`preview_avg` 更小）。
   慢机器上注意任务管理器里本进程 CPU 不应长时间贴近一个核。
2. **跟手**：说话中途松键，看 `final_wait`（应接近 0）与 `preview_abort=1`；`release_to_done` 对比改动前。
3. **EcoQoS**（Win11）：任务管理器「详细信息」里本进程不应显示「效率模式」；`qos=1`。
4. **钩子线程**：按住热键同时在别的窗口快速打字、拖动窗口、打开设置页，热键不应卡顿或丢失；
   用 `Get-Content ... -Wait` 看日志不应出现「键盘钩子长时间无回调」。
5. **卡键**：按住热键开始录音（Hold 模式）→ 触发 UAC 弹窗（或 Win+L 锁屏再解锁）→ 约 0.5 秒内应自动结束本次录音并上屏，
   日志有「热键在物理上已松开但没有收到松键事件」。再正常按一次热键应立即可用（不会被吞掉第一次）。
6. **剪贴板**：在 Excel 里复制一大块单元格 → 听写 → 粘贴后原内容应原样恢复；识别期间复制别的内容必须保留；
   听写完成的瞬间整机键盘不应卡顿。`backup_wait` 在正常情况下应为 0。
7. **浮窗**：纠错中状态行有「再按 X 跳过」；录到 105 秒后状态行变橙色倒计时；预览文字尾部刚变化的部分更暗、约 0.3 秒后变亮；
   不透明度 < 100% 时出现 / 消失有约 0.1 秒淡入淡出，100% 时直接显示；浮窗盖在输入行上时点击能穿透到下面的输入框（不透明度 < 100%）。
8. **设置页**：改浮窗位置 / 不透明度时弹出约 2 秒示例；撤销或关闭窗口后恢复已保存的设置；「诊断与帮助」里最近听写每次听写后刷新，
   「复制诊断信息」粘贴到记事本里没有识别文本、设备名或路径。

## 24. 2026-10-09 第三批：锁屏恢复 · 下载进度 · 麦克风测试

§23 第三批里挑出的三项（B4、E3、D1+E2），其余留待数据或条件（见 24.4）。

### 24.1 B4 锁屏 / 睡眠 / 会话切换

**问题**：没有订阅会话与电源事件。睡眠唤醒或解锁后钩子可能已被系统摘掉，要等健康检查（30 s 一次、需连续两次可疑）最长约 2 分钟才自愈；
输入端点缓存可能指向已失效的设备（唤醒后端点通知不一定补发）；锁屏时进行中的录音会一直挂着。

**做法**（`AppCoordinator` 订阅 `SystemEvents.SessionSwitch` / `PowerModeChanged`，回调在系统线程，一律 `UiDispatcher.PostAsync` 回 UI 线程）：

| 事件 | 动作 |
| --- | --- |
| 锁屏、控制台 / 远程断开、睡眠 | `VoiceTyperController.HandleSystemInterruption`：录音阶段（含麦克风仍在打开）静默丢弃（`GestureDiscarded`，不弹「已取消」）；识别阶段不动，插入时的焦点检查兜底；同时停掉麦克风测试 |
| 解锁、控制台 / 远程重连、唤醒 | `HandleSystemResumed`：`IHotkeyListening.Reinstall()`（钩子线程上重装，状态机复位，失败走原有的不可用上报与退避重试）+ `IAudioCapturing.InvalidateInput()`（作废端点缓存并后台重新预解析） |

`Reinstall` 在监听已停止（例如录制热键期间暂停）时无效果，不会偷偷把钩子装回去。重装逻辑与自愈共用 `ReinstallOnHookThread`。
唤醒后设备可能还没枚举完，预解析失败只记日志，端点通知随后会再触发一次。

### 24.2 E3 模型下载进度

`DownloadSpeedTracker` 取最近 8 秒内进度的变化量除以经过的时间（数据不足 1 秒或没有进展时返回 null，此时不显示速度，免得显示 0 或乱跳的数）；
`DownloadStatusText` 生成「已下载 X / Y MB · N% · 速度，约剩 …」。设置页（`_modelProgressText`）、引导页「语音模型」一步共用同一段文字；
欢迎页在下载进行时多一行「语音模型正在后台下载：N%」（下载在首次启动时就已自动开始）。
**局限**：下载停滞时进度回调不再到来，速度会停在最后一次的值，直到下载重新有进展或失败。

### 24.3 D1 + E2 测试麦克风

**问题**：探测只有「可用 / 静音」两种结论。选错麦克风、被静音时，用户没法当场看出是哪支设备、有没有声音。

**做法**：
- `MicLevelTest`（`Services/`）：用独立的 `AudioCaptureService` 实例按所选设备策略打开采集，只转发实时电平；不设 `OnChunk`，音频不缓存、不送识别、不落盘。
  每次 `Start` 递增代号，迟到的电平 / 启动结果 / 设备变化回调按代号作废，设备变化只通知一次。协调器持有它（懒创建），退出时释放。
- `MicTestPanel` + `LevelMeter`（`UI/`）：按钮 + 电平条 + 状态行，设置页与引导页共用。电平条用浮窗波形同一条分贝标尺
  （`HudTextLayout.LevelToBarHeight`），上升立即、回落平滑，没有自己的定时器；接近满格转橙色（可能削波）。
  测试最长 20 秒；3 秒内没出声就提示检查静音与设备；换设备、离开页面、隐藏窗口、离开引导的麦克风一步都会停。
- 设置页：放在「听写 → 语音输入 → 麦克风」下方，测的是下拉框里当前选中的设备（含尚未保存的草稿）。
- 引导页「麦克风」一步：新增设备下拉框（与设置页共用 `MicChoice.Build`，选项一致）。换设备立即保存，走 `SaveRecognitionAsync`
  （与设置页同一事务：换设备会重建控制器并重新探测麦克风）；保存失败只提示，不阻断引导。下拉框进入该步骤时填充一次，
  之后的刷新不重置用户的选择；点「重新检测」会重新列设备。说明文字在该步骤最多占 84 px（宁可截尾也不压住下面的控件）。
- 协调器在听写开始（`StateChanged(Recording)`）与锁屏 / 睡眠时停掉测试；听写进行中点「测试」被拒绝并提示。

**取舍**：只在点击后才打开麦克风（任务栏的麦克风使用指示会亮，测试期间如此）；不做常驻电平。

### 24.4 本批没做，及重新考虑的条件

| 项 | 为什么没做 / 什么条件下再做 |
| --- | --- |
| A5 停顿处提前定稿分段 | 改识别管线，要与 macOS 一起评估；先看真机日志里长句（> 12 s）的 `release_to_done`，若只有 1 秒内就不值得动 |
| A6 松键后补录 | 先看真机 `tail_speech=1` 的比例；比例高再做（几十行），代价是松键到上屏多约 150 ms |
| A7 连续听写保持麦克风 | 需要产品决定接受「指示灯多亮约 20 秒」，并先在真机确认 `init` 确是大头、分两档（§18.1）；更轻的替代是 §18.6 的「预先初始化 IAudioClient 不启动」 |
| C5 逐像素 alpha | 没有真机反馈说当前观感有问题；a9cb02f 曾因改动面大被回退。除非真机上看到圆角锯齿或渲染问题 |
| E1 引导加「选择热键」 | 引导页是手写 `SetBounds` 布局，加一步要连同布局重构；设置页已有右 Ctrl / 右 Alt 与录制入口。更轻的替代是在欢迎页加一行「按键要配合 Fn 时可在设置里改热键」 |
| E3 的布局重构 | 引导页与设置页共用控件的重构不做，只做了进度文字 |

### 24.5 验证状态

| 项 | 状态 |
| --- | --- |
| macOS 主机交叉编译（win-x64 / win-arm64） | 通过，0 警告 |
| `dotnet test`（macOS 主机） | 461 项：452 过 / 1 跳过 / 8 失败；8 项仍是 `SetupFormTests` ×5、`HudCornerStrategyTests` ×3（需要 STA 线程），改动前后失败列表一致 |
| 新增单测 | 控制器：打断 / 唤醒 5 项；下载速度与剩余时间 9 项；`MicLevelTest` 会话逻辑 6 项（电平转发、停止后作废、启动失败、设备变化只通知一次、重启作废旧一代、释放） |
| 测试时发现并修掉的问题 | 设备变化回调在测试已结束后会重复通知（`MicLevelTest`） |
| 未被测试覆盖 | `SystemEvents` 订阅与真实事件、钩子重装的真实效果、`MicTestPanel` / `LevelMeter` 的外观与交互、引导页新布局（是否与说明文字重叠、高 DPI / 英文下是否截断）、引导页换设备后的保存与重新探测 |
| Windows 真机 | **全部未验证** |

**真机验证步骤**：

1. **锁屏**：Hold 模式按住热键录音，按 Win+L 锁屏再解锁：录音应被丢弃（无「已取消」提示）；解锁后立即按热键应可用，日志有「主动重新安装键盘钩子」。
2. **睡眠**：合盖 / 睡眠唤醒后立即按热键应可用（不必等约 2 分钟）；下一次听写 `dev_cached` 应为 0 或 1 均可，但不应出现设备打开失败。
3. **下载进度**：删除模型目录后重新启动，引导页与设置页应显示已下载量、速度与剩余时间；欢迎页应出现「正在后台下载」一行；断网时速度不再更新、随后进入失败重试。
4. **设置页测试麦克风**：点「测试麦克风」，说话时电平条跳动、状态变绿；静音 3 秒后出现提示；20 秒自动停止；任务栏麦克风指示在停止后熄灭；
   测试中换设备下拉框、切换到别的页面、隐藏窗口、开始听写都应结束测试。
5. **引导页**：进入「麦克风」一步，说明文字、按钮、设备下拉框与测试区不应互相重叠（中英文、100% / 150% DPI 各看一遍）；
   换设备后应保存（重启后仍是该设备）并重新探测；点「重新检测」应重新列设备；离开该步骤测试应停止。

## 25. 2026-10-11 用户体验评审修复批次

来源是对 `windows/` 的全量代码评审（发现清单与编号对照见
[dev-docs/reviews/windows-review-history.md](../dev-docs/reviews/windows-review-history.md) §2.5），按其第一批 + 第二批实施 15 项；
第三批（W-03 会话上限在 Starting 阶段不收尾、W-05 恢复延迟、U-05 设备枚举后台化、F-07 识别中
Esc 的兜底）留待后续。变更清单见 [CHANGELOG.md](CHANGELOG.md)，本节记录有设计取舍的部分。

### 25.1 W-01 终稿看门狗：按时长缩放 + 超时兜底

**问题**：finalize 对整段音频重跑，耗时 ≈ 音频时长 × RTF；看门狗却是固定 30 秒
（`VoiceTyperController` 在 `OnTailChunk` 里传入）。RTF ≈ 0.28 的机器上 120 秒长听写要跑 33.6 秒，
在识别中途被判「识别超时」，**整段内容丢失且无找回通道**——而 120 秒上限与浮窗倒计时
鼓励的正是说满两分钟。

**做法**：

- 超时改为 `FinalizeWatchdogTimeout(音频秒数) = clamp(时长 × 5, 30s, 300s)`：5× 覆盖 RTF 到 0.2
  （含 fbank 前处理余量）；下限保证真卡死仍被发现，上限避免极端挂死让 HUD 永远停在「识别中」。
- **看门狗的起点从 `FinalizeStream` 挪到 `RunFinalize`**（推理真正开始的那一刻）：等引擎加载有
  自己的轮询上限，两个预算互不挤占——这也顺带修了「引擎等待 20 秒放弃」与「推理 30 秒超时」
  在慢加载场景下的次序问题；等待上限同步放宽到 60 秒（冷盘首次加载不再误报）。
- **超时兜底**：`AsrSessionTimings.FinalizeTimedOut` 置位后，控制器在报错前把 `_previewText`
  （会话内已固化的预览文本）经 `CopyToClipboard` 兜底复制，错误文案改为
  「识别超时，已把已识别的部分复制到剪贴板」。普通识别失败（引擎异常等）**不**碰剪贴板——
  预览可能残缺，静默覆盖用户剪贴板比丢失更糟；只有「说了很久、推理确实没跑完」这一种情况值得兜底。

### 25.2 P-01 校准让位

**问题**：预览窗口自校准在引擎就绪的那一刻发起，在 `AsrPump`（严格串行、无优先级）上跑两遍
5 秒静音推理（约 1–3 秒）。冷恢复场景里用户正是在按键等加载——第一批预览与终稿会排在校准后面。

**做法**：校准任务在 pump 上**开跑的那一刻**检查活跃会话数（`_activeSessions`）：有会话就返回
NaN 哨兵并记入 `_pendingCalibration`，`SessionEnded` 后补跑；补跑前核对引擎引用仍是当前引擎，
被重载 / 卸载换掉的就作废（新引擎加载完成时会自己发起新的校准）。选择「任务开跑时检查」而不是
「发起时检查」：会话租约的递增与校准任务的入队跨线程，只有执行点的检查才能覆盖两种入队顺序。
校准失败的兜底改为「已有校准就保留」——推迟期间引擎被空闲卸载是失败的主要来源，
一次性的 ObjectDisposedException 不该把好结果冲掉。副作用：冷恢复后的第一次听写期间预览窗口
用默认 15 秒，下一次听写起用校准值。

### 25.3 其余各项的落点

| 项 | 落点 |
| --- | --- |
| F-01 下载气泡 | `TrayController.ShowBalloonTip`（可带点击动作，点击后清空）；完成时 Info，重试放弃时 Error + 点击打开语音模型页 |
| F-02 录音中引擎等待 | 会话攒满 1 秒待回灌音频才提示（`EngineWaitNoticePendingSamples`），`FinalizeStream` 复位标志让松键后的等待重新按 3×100ms 阈值提示；HUD 的 `SetEngineWait` 放宽到 Recording 阶段 |
| F-03 识别等待计时 | 状态行在 Recognizing / Inserting 超过 2 秒后追加「· Ns」，与 120 秒倒计时共用状态行；计时起点在 `SetRecognizing` |
| F-05 插入态 | HUD 新增 `Inserting` 阶段（波形动画同识别、计时冻结、状态「正在输入…」） |
| F-06 纠错预览 | `CorrectAndFinishAsync` 成功分支在 `OnFinal` 前先 `OnPartial(纠错文本)`，与 ASR 原文同通道 |
| F-04 重试提示 | `CurrentBlockedReason` 在 `ModelMissing` 且有下载错误时直接返回带重试进度的 `_modelDownloadError` |
| W-02 引导关闭计数 | `OnboardingRecord.MarkDismissed/ResetDismissals`（`onboarding-dismissed.txt`，与完成标记分开）；完成 / 自动完成时清零，将来流程版本升级重新出现时从零数起 |
| U-01 引导重排 | `RefreshFromModel` 改为「先按 `_shown` 集合布局、最后做可见性 diff」，外层 SuspendLayout；不可见时协调器只更新模型不重排（`Present` 显示前补一次） |
| U-02 刷新节流 | 托盘五处文本赋值全部加变化守卫（`NotifyIcon.Text` 每次赋值都是一次系统调用）；隐藏设置窗跳过 `UpdateStatus`（`PresentSetupForced` 改为先 `Present` 再同步）；下载按钮 Text/Enabled 加守卫 |
| U-03 测试停止原因 | `StopMicTest(reason?)`；听写开始传「已开始听写，测试已停止。」，面板非空原因用暗金色（不再一律告警红） |
| U-04 设备下拉 | `_micDeviceCombo.DropDown` 时重列设备并保留当前草稿选择 |
| P-02 能力缓存 | `FileLlmCapabilityStore` 懒加载一次进内存（保留顺序供淘汰），写透文件 |
| P-03 电平节流 | 去掉 HUD 内层 30ms 节流（音频线程 `ReportLevel` 已节流），波形恢复设计帧率 |

### 25.4 验证状态与手工验证步骤

| 项 | 状态 |
| --- | --- |
| `dotnet build`（Windows 本机，Debug） | 通过，0 错误（1 个警告为未改动测试文件里的既有 xUnit2000） |
| `dotnet test`（Windows 本机） | 475 项：473 过 / 2 跳过 / 0 失败；**首次包含 8 个需要 STA 线程的 `SetupFormTests` / `HudCornerStrategyTests`（此前在 macOS 主机上无法运行）**；连续两轮全绿 |
| 新增单测 | 看门狗缩放 5 例（理论）、超时兜底复制 3 例、录音中引擎等待 2 例、纠错结果预览 1 例、校准让位 / 换引擎作废 2 例、引导关闭计数 1 例 |
| 未被测试覆盖 | 托盘气泡（含点击）、引导页重排的防闪观感、`SetInserting` / 等待计数的观感、设备下拉展开刷新、麦克风测试的停止原因文案 |
| Windows 真机手工验证 | **未做**，步骤如下 |

1. **看门狗**：正常机器录 60–120 秒再松键应正常上屏，`app.log` 无「finalize 超时」；
   若可限制进程 CPU 亲和性模拟慢机（RTF>0.25），录满 120 秒也应上屏或至少「已把已识别的部分复制到剪贴板」。
2. **下载气泡**：删除模型目录重启 → 切到别的窗口等下载完成，应收到「语音模型已就绪」气泡；
   断网令三次自动重试耗尽，应收到失败气泡，点击气泡打开设置页的语音模型页。
3. **录音中引擎等待**：设置里关掉「启动时预加载」→ 重启 → 立即按热键连续说话：浮窗状态行应在
   约 1 秒后显示「录音中 · 模型加载中…」，模型就绪后恢复并开始出预览字。
4. **识别等待计时 / 插入态**：说一句 30 秒以上的话，松键后 2 秒起状态行出现「识别中 · Ns」递进；
   说完按住 Alt 不放约 0.5 秒，应看到「正在输入…」。
5. **纠错预览**：启用智能纠错后说一句带明显口误的话，等纠错完成瞬间浮窗应先闪过纠错后的文本再「已输入」。
6. **引导**：首次启动出现引导后连续 × 关闭三次，重启不应再自动出现；托盘菜单「使用引导…」仍能打开，
   走完后 `onboarding-dismissed.txt` 被清除。
7. **引导页防闪**：停留在引导「语音模型」步骤看完整段下载：进度条与文字平滑更新，无控件闪烁跳动。
8. **重试提示**：断网触发下载失败后（自动重试等待期内）按热键：浮窗提示应为
   「…将在 N 秒后自动重试（第 x/3 次）」而非「语音模型还没有下载」。
9. **测试停止原因**：点「测试麦克风」后立即按听写热键：测试应停止且状态行显示
   「已开始听写，测试已停止。」（不再是空白）。
10. **设备下拉**：插拔 USB 麦克风后展开设置页「麦克风」下拉：新设备应出现在列表里且当前选择不变。

---

## 26. 2026-10-17 R8-F2：中英文之间统一加空格（与 macOS 同步）

规格与决策见 [`dev-docs/specs/001-ux-r8/design.md`](../dev-docs/specs/001-ux-r8/design.md) R8-F2 / R8-D-1，macOS 侧实施记录见
[`../macos/DESIGN.md`](../macos/DESIGN.md) §11.5。本节只记 Windows 侧的落地与验证状态。

### 26.1 改了什么

`TextPostprocessor`（识别契约，与服务端对齐）会**删除**中英交界处的空格，而 `correction.md` 第 7 条要求智能纠错时**加**空格——
结果是开不开纠错，输出风格不一样。现在在 `TextPostprocessor` 之后新增一层确定性格式化 `Core/OutputFormatter.cs`
（`macos/.../Text/OutputFormatter.swift` 的直译），规则只增不删、幂等：

- 汉字（U+3400–4DBF、4E00–9FFF、F900–FAFF）与 ASCII 英文词元之间补一个半角空格；全角标点前后永不加；
- 词元里至少有一个字母才算英文单词（`3`、`50%` 不算）；汉字后接词元看首字符 `[A-Za-z0-9]`，词元后接汉字看尾字符 `[A-Za-z0-9+#)\]]`；
- 含假名或谚文的整段原样返回。

接入点全部在 `VoiceTyperController`，`LocalAsrSession` 仍输出识别原文：

| 位置 | 行为 |
| --- | --- |
| `OnPartial` | `_previewText` 保存原文（供终稿超时兜底），浮窗回调 `PreviewUpdate` 收到格式化文本 |
| `HandleFinalText` | `Trim` 之后、插入之前格式化；插入、重试（`PendingInsert`）、剪贴板兜底、`RecognizedText`、`FinalTextReady`（托盘「复制上一次识别结果」）一律用格式化文本 |
| 终稿超时兜底 | 复制到剪贴板的预览同样先格式化 |
| LLM 纠错 | **不改输入**：纠错收到的仍是识别原文（few-shot 就是按「中英紧挨着」的原貌写的） |

### 26.2 共享夹具

`Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj` 把 `macos/Tests/VoiceTyperTests/Fixtures/text_format_cases.json` Link 进输出目录
（与 fbank 金标准夹具同一方式，但**必需**：缺失时 `OutputFormatterTests` 直接失败，而不是跳过）。25 条用例两个平台读同一份，
既有用例的期望值不得删改，规则变更须先改规格再两边一起改。C# 按 UTF-16 码元扫描、Swift 按 Unicode 标量扫描：汉字 / 假名 / 谚文 /
ASCII 都在 BMP 内，二者等价，代理项对（如 U+20000）两边都当作「其他字符」（有专门用例）。

### 26.3 验证状态

- 自动化：`OutputFormatterTests`（夹具逐条 + 幂等 + 代理项）与 `VoiceTyperControllerTests` 四条（上屏文本、预览回调、超时兜底、
  焦点变化复制兜底均为格式化后的文本）。在 macOS 主机上交叉编译并运行全套：**483 项，474 过 / 1 跳过 / 8 失败**，
  8 个失败仍是固定基线（`HudCornerStrategyTests` ×3、`SetupFormTests` ×5，WinForms/COM 在非 Windows 主机上不可用，
  与本改动无关；在真实 Windows 上这 8 项此前已通过，见 §25）。
- 真机：**未在真实 Windows 上验证**。纯字符串逻辑不依赖平台 API，风险集中在「实际应用里的观感」：
  1. 记事本 / Word / 浏览器 / 微信里各听写一句「我用Python写代码」，上屏应为「我用 Python 写代码」；
  2. 开关智能纠错各一次，中英文空格风格应一致；
  3. 听写中浮窗预览里的中英文之间同样有空格；
  4. 构造终稿超时（可临时调小看门狗），剪贴板里兜底的预览带空格。


## 27. 2026-10-17 默认热键改为单独的右 Ctrl

### 27.1 改了什么

`HotkeyConfig` 的默认值从 `modifiers: ["ctrl"]` + `key: "f2"` 改为 `modifiers: []` + `key: "right_ctrl"`；配置校验
回落（不支持的主键、组合键缺有效修饰键）随之回落到右 Ctrl。右 Ctrl 单独热键的语义沿用 §15 / §15.2：单独按住才开始，
期间出现其他键、修饰键或鼠标按下即作废并静默丢弃，浮窗延迟 150ms 出现。

理由：`Ctrl+F2` 需要两只手或别扭的指法，且不少笔记本的 F 键默认是媒体键，需要再加 Fn；右 Ctrl 单手即可按住，
与 macOS 默认 `Fn` 的「按住一个键说话」体验一致。

兼容性：首次启动时 `ConfigStore` 就把默认配置写入 `config.yaml`，因此**已有配置文件的用户沿用原热键**，只有新安装
（或删除配置后）才是右 Ctrl。旧客户端迁移（`ConfigMigrator`）继续继承旧配置里的热键，缺失主键时仍按旧客户端默认 `f2`。

已知代价：不少新笔记本把右 Ctrl 换成了 Copilot 键。2026-10-19 补注：替代推荐现已改为 Ctrl + Tab，
右 Alt 的物理按键实测仍有菜单失焦问题，不再推荐，见 §32。

### 27.2 验证状态

- 自动化：新增 `AppConfigValidationTests.DefaultHotkey_IsRightCtrl_AndSurvivesValidation`，回落用例改为断言右 Ctrl；
  `VoiceTyperControllerTests` 的基线配置显式使用 `Ctrl+F2`，保持原有组合键用例的意图，单独修饰键语义继续由
  `UseModifierOnly` 覆盖。macOS 主机交叉编译并运行全套：**370 项，362 过 / 1 跳过 / 7 失败**（固定基线：
  `HudCornerStrategyTests` ×2、`SetupFormTests` ×5）。`SetupFormTests` 会以默认配置载入设置页，需在 Windows 上确认仍通过。
- 真机：**未验证**。手工步骤：
  1. 删除（或改名）`%APPDATA%\VoiceTyper\config.yaml` 后启动，引导页与设置页显示热键为「右 Ctrl」；
  2. 单独按住右 Ctrl 说话、松开上屏；右 Ctrl + C 等快捷键照常可用且不留下浮窗残影；
  3. 保留旧配置文件启动，热键仍是 `Ctrl+F2`。

## 28. 2026-10-18 浮窗预览：按词换行、三行、收窄（与 macOS 同步）

### 28.1 起因

macOS 修复了「预览下方空出一到两行」（macOS DESIGN §11.5「浮窗预览排版修复」）。对照检查 Windows：**没有同类问题**——
`HudTextLayout.FitTail` 自己折行、`OnPaint` 逐行绘制，窗口高度按行数推导（`48 + 2 + 行数 × 行高 + 14`），预览本来就左对齐。
但有两处与 macOS 修复后的版本不一致：

1. **逐字符折行把英文单词从中间切开**：中英混排时 `review` 可能被拆成 `rev` / `iew`；在空格处换行时下一行以空格开头。
   macOS 的标签是按词换行的。
2. **宽度上限 860、只有两行**：一行约 59 个汉字，视线要来回扫很远。

### 28.2 改了什么

- `HudTextLayout.Wrap` 改为按词换行：连续的非中日韩字符（英文单词、数字、网址）不从中间断，只在空格之后或中日韩字符
  （U+2E80 起，含全角标点）两侧断；`，。、；：？！）」』》】〉…,.;:!?)]}%` 不出现在行首；不拆代理对；一个词比整行还宽时
  才退回逐字符断。空格挂在上一行末尾，**行拼起来仍是原文**——`OnPaint` 的尾部淡显按字符数从末尾倒数，依赖这一点。
- `PreviewMaxLines` 2 → 3；`WidthSteps` `{420, 560, 700, 860}` → `{420, 560, 680}`（§29 起改为 400 → 600 两档）（@96DPI，仍受屏幕宽度一半约束）。
  浮窗面积与原先 860 宽、两行时相当，一行约 45 个汉字。
- 未改：按单字符宽度累加测量与 3% 余量（§15.5）、行高 `GetHeight × 1.15`、宽度档位机制本身。

### 28.3 验证状态

- 自动化：`HudTextLayoutTests` 新增英文单词不拆开且行拼回原文、句读不在行首、超长词退回逐字符断三项；原有截断用例不变。
  macOS 主机交叉编译并运行全套：**373 项，365 过 / 1 跳过 / 7 失败**（固定基线：`HudCornerStrategyTests` ×2、
  `SetupFormTests` ×5，与改动前失败列表逐项一致）。
- 真机：**未验证**（代码审查通过）。手工步骤：
  1. 中英混排连续口述 20 秒以上（如「我们下周和 backend 一起 review 一下 API 的设计」重复几遍），观察一行 → 两行 →
     三行 → 首部省略号截断：英文单词不被拆开、行首没有空格与逗号、最新的字在最后一行末尾；
  2. 浮窗最宽不超过 680（100% 缩放下），125% / 150% 缩放下按比例放大；
  3. 尾部淡显（刚变化的字较暗约 300ms）在换行处没有错位；
  4. 微软雅黑下三行的行距是否偏松（行高为字体行高 × 1.15）。

## 29. 2026-10-18 浮窗宽度两档、只增不减，超出三行整行滚动（与 macOS 同步）

### 29.1 改了什么

与 macOS DESIGN §11.5「浮窗宽度策略与整行滚动」同一套参数（@96DPI）：

- **宽度两档**：起步 400，状态行实测更宽时放宽，至多 460（`HudTextLayout.ChooseWidth`，状态行宽度由
  `RecordingHud.StatusRowWidth` 按 `OnPaint` 的排布实测，计时位按「120s」预留）；预览一行放不下时一次跳到 600，之后换行。
  原 `WidthSteps` 删除。窄屏仍受工作区宽度一半约束。
- **只增不减**：`_widthFloor` 记录本次显示到过的宽度，预览变短、清空、紧接着的一次性提示都不回缩；`ShowPreparing`、
  非原地切换的 `ShowRecording` 与 `HideNow` 归零。这就是 WT-16 当时移出的「宽度单调」。已经是最宽档时不再量整段预览。
- **状态行变长时重新定宽**：`SetCorrecting` / `SetInserting` / `SetEngineWait` 改为可见时 `Relayout`。
- **高度延迟收矮**：`_lineSlots` 是窗口按几行留位；录音 / 识别 / 输入阶段行数减少要持续 600ms 才跟进，期间回升作废；
  变多或清空立即跟进。
- **整行滚动**：`FitTail` → `LastLines`，全文从头按词换行、只返回最后三行，不再二分找后缀、不再加前导省略号；
  删掉 400 字符的前端截断（它本身会让断行逐字漂移），单段录音上限 120 秒，全文排版是几百个字符的量级，行宽改为按字符
  宽度增量累加。行拼起来仍是原文后缀，尾部淡显不受影响。

### 29.2 验证状态

- 自动化：`HudTextLayoutTests` 改写溢出用例为「只保留最后几行整行」，新增「逐字增长时显示起点只落在行首」与 `ChooseWidth`
  六组数据（起步、放宽、紧凑上限、一行放得下、一次跳到最宽、只增不减）。macOS 主机交叉编译并运行全套：**380 项，372 过 /
  1 跳过 / 7 失败**（固定基线，与改动前失败列表逐项一致）。延迟收矮与只增不减的窗口行为依赖 WinForms，Mac 上无法自动化。
- 真机：**未验证**（代码审查通过）。手工步骤：
  1. 按住热键不说话：浮窗约 400 宽（100% 缩放）；说一句短话仍是 400，说长句一次变到 600，之后只换行、不再变宽；
  2. 连续说满三行后继续说：第四行出现的同时第一行整行消失，其余行的断行不变；
  3. 识别修正让预览变短时，宽度不回缩，高度约 0.6 秒后才收矮；
  4. 纠错开启时状态行「纠错中… 再按 X 跳过」完整显示；
  5. 125% / 150% 缩放与跨 DPI 显示器下尺寸按比例变化。

## 30. 2026-10-18 设置窗口缩放与布局优化（3.5.2）

### 30.1 问题与布局规格

应用已有 PerMonitorV2 与 96 DPI 基准自动缩放。原设置页 1080×800，在 1080p、150% 缩放下超过工作区；
首次加载只收紧外框，字段仍统一按 52% / 48% 分栏，长设备名与地址显示空间不足，数值框又过宽。
WT-18/WT-19 原先要求先明确设计，本批依据用户确认的布局方案实施，保留跨页草稿与统一保存语义。

- 默认客户区 1000×660；最小外框 720×480（均为 96 DPI 基准）。工作区不足时允许进一步降低最小尺寸。
- 侧栏保持 178 逻辑像素，极矮工作区可独立纵向滚动；内容区与保存区分离。
- 麦克风、纠错地址、密钥、模型名：标题、说明、整行编辑器依次排列。
- 数值编辑器宽 120、热键主键宽 160、普通下拉宽 240 逻辑像素；字段可用宽度小于 560 时上下排列，
  否则说明在左、编辑器在右，中间留 20 逻辑像素。说明字号统一为 9pt。
- 保存状态独占一行，下一行右对齐保存/撤销；按钮空间不足时允许换行。普通页面只需纵向滚动。

### 30.2 实现与边界

`SettingsField` 依据当前可用宽度测量标签和编辑器高度，返回受宽度约束的首选尺寸；原控件只改变 Bounds，
不移除、不重新创建，保留值、焦点与事件订阅。原生输入框的高度继续由其字体与首选尺寸决定。
动态布局的间距从 96 DPI 基准换算，窗体和控件的整体缩放仍交给 WinForms，避免二次缩放。

`FitToWorkingArea` 在首次加载、重新打开、结束窗口调整和 DPI/显示配置变化后执行。DPI 与工作区通知延迟到
UI 消息队列处理，等待框架完成建议矩形与子控件缩放；最大化时保留系统布局。每次由基准重算最小外框，
并限制到工作区的 94%；保留用户位置，只将越界部分移回工作区，支持副屏负坐标，不强制重新居中。

设置页麦克风测试区启用 `FitToWidth`，状态文字按宿主宽度换行，电平条按剩余空间收缩，必要时移到下一行。
引导页保持显式 `ApplyScale` 的布局方式。本批不改麦克风采集、热键、识别、剪贴板或保存事务。

Windows CI 的首次 PNG 复查还发现：嵌套单列 TableLayoutPanel 按自然窄宽度算首选高度，实际拉宽后仍把
多余高度留给最后一行（例如听写卡片实际宽 693，却按 220 宽算出 404 高）。`SettingsStack` 因此统一按
分配宽度累计可见子项的首选高度，排列继续使用 WinForms；保存区允许自动收矮。回归检查同时约束字段和
纵向容器的末尾留白，避免只检查裁切而漏掉空间浪费。

3.5.2 同时收录 3.5.1 后累积的用户变化（§15.2、§18–§29）。既有证据：§18–§26 曾在 Windows x64
构建/测试通过；§27–§29 为交叉编译与纯逻辑验证。版本号同步项目、manifest、构建脚本和安装器回退值。

### 30.3 验证与手工步骤

自动化覆盖负坐标工作区、125% / 150% / 200% 尺寸收紧；新增 STA 布局用例覆盖宽窄反复切换、字段不重建、
值保留、中英文五页、高级设置展开、长底部状态、页面无横向滚动与保存/撤销按钮可见。交叉环境不能运行 STA
布局测试，也不能证明真实系统 DPI 跨屏行为。

- macOS 主机：Release 编译通过（0 警告 / 0 错误），win-x64 / win-arm64 交叉编译通过；排除 WinForms STA
  用例的测试共 379 项，378 通过、1 项真实联网测试按设计跳过。
- Windows x64 CI：[代码提交 de6fb94 的运行记录](https://github.com/oyasmi/voice-typer/actions/runs/39108451322)
  完整 388 项中 383 通过、5 项因真实模型/联网条件跳过；Release 构建、win-x64 / win-arm64 发布及产物结构检查通过。
  这不代表 arm64 原生运行验证。TRX、PNG 与布局尺寸 JSON 保存为 `voicetyper-windows-ui-check` 构建附件。
- 已逐张复查中英文五页和窄窗口错误状态共 12 张 CI 预览：无文字重叠，卡片与保存区多余留白已消除，纵向滚动和
  底部操作正常。同一 CI 显示环境下，英文听写卡片由 404 高收紧至 261，保存区由 144 高收紧至 96（物理像素）。
  CI 结果与具体提交绑定，默认 DPI 的控件渲染不能替代下面的真机 DPI 验收。

Windows 真机手工验收（尚未执行）：

1. 在 1366×768、1920×1080 与 4K 屏分别检查 100% / 125% / 150% / 200% 缩放，中英文各看五页；
   标题、说明、输入框不重叠，侧栏和页面可滚动，保存/撤销始终可达。
2. 连续缩窄、放宽窗口，展开手动热键与高级设置；字段按可用宽度切换排列，已填值与当前编辑焦点保留。
3. 选长设备名，输入较长服务地址和模型名，查看下载错误与保存失败提示；正常页面不出现横向滚动条。
4. 在不同 DPI 的两个显示器之间反复拖动；修改系统缩放、分辨率和任务栏位置；断开副屏后重新打开设置。
   外框留在工作区内，回到大屏后最小尺寸恢复，不出现重复放大。最大化、还原、贴靠各检查一次。
5. 点击测试麦克风，检查电平、长静音提示与停止原因；调整窗口宽度，测试区不撑出页面。引导页测试麦克风、
   离页自动停止仍正常；用 Tab 逐个访问字段、保存和撤销，核对草稿、撤销、保存与关闭重开行为。

## 31. 2026-10-19 第五轮评审修复（W5-01…W5-09）

评审与编号对照见 [dev-docs/reviews/windows-review-history.md](../dev-docs/reviews/windows-review-history.md) §1、§2.6。三批：A 小修、B 文档、C 协调器拆分。
用户拍板：听写中暂停改为「等这段结束再暂停」；WT-05「中止终稿推理」本轮不重新评估。

### 31.1 改了什么

| ID | 改动 | 落点 |
| --- | --- | --- |
| W5-01 | 听写进行中点托盘「暂停听写」不再 `Stop()` 丢弃当前听写：登记后浮窗提示「将在这段听写结束后暂停」，在 `MetricsReported`（每段听写恰好一次、收尾最后一步）之后投递执行；这时又开始了新的一段就等下一次收尾。暂停后不收起浮窗，刚才那段的结果提示照常显示完 | `AppCoordinator.TogglePause` / `ApplyRequestedPause` |
| W5-02 | 就绪重评估改为同步方法，不再是吞异常的 `async Task` 后丢弃；`AsrService` 状态变化与启动时的首次重评估经 `PostAsync` 投递，消除同步重入（外层用过期判定覆盖内层结果）与异常被算到引擎头上的问题；异常由 `UiDispatcher` 记录 | `ReevaluateReadiness`、`OnAsrStateChanged` |
| W5-03 | 麦克风探测的同步打开最多等 8s，超时撤销本次启动并按设备故障上报，探测不再可能永久「在飞」 | `AudioCaptureService.Start` |
| W5-04 | 配置文件无法解析时先另存为 `config.yaml.broken`（覆盖上一份）再回落默认值，并弹托盘气泡告知；原文件保持不动，直到用户在设置页保存 | `ConfigStore.LoadOrCreate` / `BackupBrokenConfig` |
| W5-05 | `AppLog.Error(…, ex)` 记录完整异常链与调用栈；写入或打开失败后 1 分钟再试，不再整个进程停写 | `AppLog` |
| W5-06 | 预览窗口自校准开跑前先 `ResetAbort`，上一段会话留下的中止标志不会让校准失败、永久落到默认窗口 | `AsrService.CalibratePreviewWindowIfNeededAsync` |
| W5-07 | 听写错误的 2.5s 回落只回落它自己那条错误态（期间换成模型加载失败 / 下载失败就不动）；侧载模型 `config.yaml` 的数字按 InvariantCulture 解析 | `ScheduleDictationErrorRecovery`、`ModelLocator` |
| W5-08 | 就绪判定抽成纯函数 `ReadinessPolicy`（`Decide` + `BlockedReason`，对应 macOS `computeTargetState`）；下载编排抽成 `ModelDownloadOrchestrator`（下载器经 `IModelDownloading` 注入）。门禁与「是否打断听写」改以 `HasActiveDictation` 为准，不再看显示状态 | `App/ReadinessPolicy.cs`、`App/ModelDownloadOrchestrator.cs` |
| W5-09 | 新增 §0 现状架构与线程表；修正 6 处仍写「钩子在 UI 线程」的代码注释；REVIEW_HISTORY / VERIFICATION 中独立钩子线程改记为已实施 | 文档 |

`AppCoordinator` 由 1386 行降到 1254 行；新增的两个类合计 287 行（含注释），判定与下载编排的分支都有单测。
`UiTimer.Once` 合并了 `AsrService` 与下载重试各自的一次性 WinForms 计时器。

行为差异（有意）：空闲卸载后首次按热键触发的模型加载，原先会在录音已开始后给控制器挂上门禁文案，听写结束到
加载完成之间（例如第一段被 Esc 取消）再按热键只得到「正在加载」提示；现在以 `HasActiveDictation` 判断，不挂门禁，
这段时间的新听写照常录音、引擎就绪后回灌音频（与录音中途加载走同一条路径）。

### 31.2 没做的

- `Shutdown` 收尾（退出程序、模型被移除）时把预览文本复制到剪贴板兜底：不在本批拍板范围内，留作 L3。
- DESIGN §13–§30 归档到单独文件：代码注释、CHANGELOG 与评审文档大量按「DESIGN §NN」引用，挪动会让这些引用失效；
  改为新增 §0 作为现状入口、历史章节加补注。
- 剪贴板全格式备份的开销：需真机测量后再定，见 [windows.md](../dev-docs/verification/windows.md) §4。
- macOS 对等：`macos/…/AppCoordinator.swift` 的 `togglePause()` 同样直接 `stop()`，听写中暂停会丢掉当前这一段；
  本轮只改 Windows，是否同步由 macOS 侧决定。其余改动不涉及 fbank / LFR / CMVN / CTC 与模型 I/O 契约，不影响共享夹具。

### 31.3 验证状态

| 项 | 状态 |
| --- | --- |
| 代码 + 自动化 | Linux 主机：Release 交叉编译 0 警告 / 0 错误；测试工程编译通过。按 DEVELOPMENT.md 去掉 WindowsDesktop 依赖后完整运行 407 项：393 通过，5 项因模型 / 联网条件跳过，9 项为需要 STA 线程的已知基线（`SetupFormTests`、`HudCornerStrategyTests`，非 Windows 必然失败）。新增 19 项（就绪判定 8、下载编排 7、配置备份 / 日志调用栈 / 校准复位 / 区域设置各 1）；对校准复位与区域设置做过变异检查，去掉修复后对应用例失败。连续 7 次完整运行结果一致。顺带修复一个既有的测试竞态：`LocalizationTests` 会临时把进程级界面语言切到英文，与断言中文文案的控制器测试并行时偶发失败，现已放进关闭并行的集合（与 `SetupFormTests` 同理）。Windows CI 尚未运行 |
| Windows x64 真机 | 未验证 |
| Windows arm64 真机 | 未验证 |

`AppCoordinator` 本身仍无单测（依赖 WinForms 窗体与托盘）；W5-01 / W5-02 / W5-04 的接线部分只有代码审查。

### 31.4 手工验证步骤（真机）

1. **听写中暂停**：切换模式录音中点托盘「暂停听写」，浮窗闪「将在这段听写结束后暂停」；继续说完、再按热键结束，
   文字正常上屏、成功提示照常显示，随后托盘变为「已暂停」，热键不再响应；「恢复听写」后恢复。开启纠错，在
   「纠错中」时点暂停再做一次；空闲时点暂停应立即生效。
2. **配置写坏**：退出应用，把 `%APPDATA%\VoiceTyper\config.yaml` 改成非法 YAML（如 `asr: [`）后启动：托盘气泡提示，
   目录里出现 `config.yaml.broken` 且内容与改坏的文件一致；在设置页保存后 `config.yaml` 恢复为合法内容。
3. **下载重试与就绪**：删除模型后断网启动，确认 5 / 20 / 60 秒三次自动重试后弹出失败气泡；重试等待中手动点
   「重试下载」，下一次失败的等待回到 5 秒；取消下载后不再自动重试；联网后下载完成气泡与「就绪」状态正常。
4. **日志**：触发任一失败（如断网下载），`app.log` 的 ERROR 行带调用栈。
5. **空闲卸载后连续听写**：`idle_unload_minutes: 1`，等卸载后按热键开始录音、随即按 Esc 取消，在模型加载完成前
   再按热键说一句：照常录音，加载完成后出字，托盘状态最终回到「就绪」。


## 32. 2026-10-19 快捷热键与最近识别历史

### 32.1 行为与实现

用户在 Windows 物理右 Alt 上实测到按键激活菜单栏、导致输入框失焦。§15.2 的掩码实验不足以保证真实
使用体验，因此设置页的两个快捷预设改为首选「使用右 Ctrl」、次选「使用 Ctrl + Tab」。默认值仍为右 Ctrl，
右 Alt 从推荐按钮与主键提示中移除；保留底层识别与旧配置兼容，不强制迁移用户已保存的热键。预设只改变
主键 / 修饰键，保留按住 / 切换模式，并沿用保存、撤销事务。说明明确 Ctrl + Tab 会替代应用的切换标签页功能。

新增独立的 `Core/RecognitionHistory.cs`，与只记录耗时的 `DictationHistory` 分开：

- 由协调器在 `FinalTextReady` 收到非空的最终格式化文本时追加，包含纠错后的结果；插入失败仍能找回。
  预览、短录音、空结果、定稿前取消不记入，插入重试不会重复追加；相同内容的不同听写各保留一条。
- 容量 20，按追加顺序淘汰最旧一条，系统时钟变化不影响先后；只存内存，不写配置、文件、日志或诊断报告。
- 托盘「复制上一次识别结果」从同一历史源取最新文本，原入口保留。
- 托盘「近期识别历史...」打开非模态单实例窗口，新到旧展示时间和摘要，选择后可阅读完整的多行文字。
  窗口打开期间实时刷新；查看旧记录时保留选择，被淘汰时回到最新。关闭后重新打开仍可查看本进程保留的记录。
- 「复制所选条目」保留完整正文；「全部复制（旧到新）」拼接当前全部记录，以 Windows 换行 `\r\n` 分隔，
  不附带时间、编号或预览省略号，不额外添加末尾换行。未满 20 条时复制实际条数，空历史禁用复制。
- 两个入口共用协调器的 `HasActiveDictation` 门禁和 `TextInsertionService.CopyToClipboard`：听写中提示等待，
  防止争抢插入剪贴板；主动复制成功会取消待恢复任务，避免被前一次听写的剪贴板恢复覆盖。失败明确提示可重试。
  历史窗口在自身状态行显示复制结果，不改变正在录音的 HUD。

不涉及 ASR、特征前端、模型契约或 macOS 行为变更。

### 32.2 自动化与验证证据

- Linux 主机通过 .NET 10 SDK 交叉编译主工程和测试工程（Debug，0 警告 / 0 错误）。
- 按 DEVELOPMENT.md 去掉测试产物运行配置中的 WindowsDesktop 依赖后，排除 STA 界面用例运行
  407 项：402 通过、5 项因真实模型 / 联网条件跳过、0 失败。中英文文案覆盖与陈旧条目检查通过。
- 本批新增 12 项用例：历史容量 / 双向顺序 / 空值 / 重复 / 全文多行 / 快照 / 时钟变化（5 项）；
  左右 Ctrl + Tab 与两种松键顺序（4 项）；设置预设与撤销、历史窗口选择 / 实时刷新 / 复制、复制拒绝及重试（3 项）。
  其中 9 项纯逻辑已通过，3 项 STA 只编译通过，需 Windows 执行。
- Windows CI、x64 / arm64 真机、物理按键焦点与系统剪贴板均未在本批验证。

### 32.3 手工验证步骤（Windows，尚未执行）

1. 设置页中英文各检查一次：快捷按钮依次为右 Ctrl、Ctrl + Tab，不出现右 Alt 推荐；从旧 `right_alt` 配置切换
   两个预设，保存后重开正确；撤销恢复原值，按住 / 切换模式不被更改。窄窗与 150% / 200% DPI 下说明、按钮可达。
2. 记事本、浏览器输入框、Word 中分别用右 Ctrl 和 Ctrl + Tab 听写；左右 Ctrl 均可，分别先松 Ctrl / 先松 Tab，
   不重复开录音、不切换标签页、不进入菜单栏，文字写入原输入框。单独 Tab 与未配置的 Ctrl + Shift + Tab 仍正常。
3. 未识别时打开历史窗口：空状态明确，复制不可用。连续完成 25 段可区分的听写，历史只保留第 6–25 段，
   第 25 段在顶部；取消、空结果和短于 300ms 的误触不挤占容量。自动粘贴失败的最终结果仍可找回。
4. 选旧记录，继续完成新听写，选择保留；旧记录被淘汰后回到最新。长文、中英混排、换行和 emoji 可查看全文。
   分别单条复制、全部复制到编辑器，前者正文完整，后者严格第 6→25 段，每段间换行，无时间与编号。
5. 听写进行中点复制，窗口提示等待，原录音状态不被覆盖；听写结束后可重试。用其他程序占用剪贴板，失败时
   不显示已复制，解除占用后可成功。刚上屏后立刻从历史主动复制，等待超过原剪贴板恢复窗口，复制文本仍保留。
6. 多次打开入口只出现一个历史窗口，最小化后可恢复；关闭重开历史仍在，退出重启后为空；
   「复制上一次识别结果」仍复制最新一段，日志与「复制诊断信息」不含识别正文。

## 33. 2026-10-22 自定义词汇（VOC，与 macOS 同步，阶段 4 移植）

规格见 [`dev-docs/specs/002-vocabulary/design.md`](../dev-docs/specs/002-vocabulary/design.md)，macOS 侧实施记录见
[`macos/DESIGN.md`](../macos/DESIGN.md) §11.7（含与规格初稿的 7 处差异及依据，两平台一致）。本节只记 Windows 落点与验证状态。

### 33.1 落点

| 编号 | C# | 对应 Swift |
| --- | --- | --- |
| VOC-1 | `Core/VocabularyConfig.cs`（`VocabularyConfig` / `VocabularyEntry` / `VocabularyBias`、`VocabularyEntryYamlConverter`）；`AppConfig.Vocabulary`（`Clone` 一并复制，设置窗口以 Clone 的草稿保存）；`ConfigStore` 写回 `vocabulary` 段 | `AppConfig.swift`、`ConfigStore.swift` |
| VOC-3–5 | `Asr/Hotword/HotwordCompiler.cs`、`ContextGraph.cs`、`CtcPrefixBeamSearch.cs` | `ASR/Hotword/*.swift` |
| VOC-2 | `IAsrEngine.SetVocabulary` / `LastDecodeStats`（默认接口实现，测试替身无需改动）；`SenseVoiceEngine.Decode` 分支；`AsrService.UpdateVocabulary` / `VocabularyReport`，加载完成时重放 | `SenseVoiceEngine.swift`、`ASRService.swift` |
| VOC-7 | `Core/VocabularyReplacer.cs`；`LocalAsrSession.CompleteWithAsrText`（LLM 之前）与 `OutputFormatter.FormatForOutput(text, vocabulary)` 各一次；`IDictationSessionFactory.MakeSession` 增加替换层参数 | `VocabularyReplacer.swift`、`OutputFormatter.swift` |
| VOC-8 | `LlmCorrector.CorrectWithReportAsync(text, glossary, ct)`、`UserMessage`；`Resources/correction.md` 与另两份同步 | `LLMCorrector.swift` |
| VOC-10 | `AsrSessionTimings.DecodeMode / HotwordHits / DecodeTicks`，摘要行末尾追加 `decode_mode vocab_hits decode_ms` | `DictationMetrics.swift` |
| VOC-9 | `UI/SetupForm.Vocabulary.cs`（「词汇」页）、`UI/VocabularyRows.cs`（不依赖 WinForms 的行 ↔ 配置、状态列、从最近结果合并）、`UI/VocabularyFromHistoryForm.cs`；`AsrService.OnVocabularyReport` 推送编译报告（2026-10-23，§33.4） | `VocabularySettingsView.swift`、`SettingsViewModel.swift` |

实现要点（与 Swift 的对应关系）：

- 字符串一律按 Unicode 标量（`Rune`）处理，与 Swift 的 `unicodeScalars` 一致；空白判定用 `Rune.IsWhiteSpace`（与 Swift
  `properties.isWhitespace` 同为 Unicode White_Space 集合）。
- 行最大值用 `Vector<float>`（相当于 macOS 的 `vDSP_maxv`），没有新增包依赖；argmax 沿用 `CtcDecoder` 的严格大于比较。
- `LogAddExp` 用 `Math.Log(1 + Math.Exp(-d))`：.NET 没有精确的 log1p，这里 `d ≥ 0`，误差远小于任何有意义的分差。
  同一平台结果可复现；跨平台 exp/log 的末位差异只可能影响分数完全相等的情形，共享夹具的分差都远大于它。
- 词汇变化按其余配置段的规则走重建控制器（`SaveRecognition` 的 `sectionsChanged` 加入词汇比较）；由设置窗口「词汇」页
  修改（§33.4），手写 `config.yaml` 仍需重启。

### 33.2 自动化与验证证据

- Linux 主机 .NET 10 SDK 交叉编译主工程与测试工程（0 警告 / 0 错误）。按 [DEVELOPMENT.md](DEVELOPMENT.md#在-macos--linux-上开发)
  去掉 WindowsDesktop 依赖后运行完整测试工程：**425 通过、6 跳过（真实模型 / 联网条件）、12 失败**，12 项全部是
  `COM Interop is not supported on this platform` 的 WinForms 界面用例（已知基线）。
- 新增 `HotwordDecodingTests`（共享夹具 11 例、尖锐分布下与贪心一致的性质测试、可复现、NaN 回退、性能宽松上限、
  编译与上下文图规则）与 `VocabularyTests`（共享夹具 27 例、随机拼接幂等、配置规整与 YAML 容错、写回往返与 Clone、
  LLM 词表、度量字段），共 24 项，Linux 上全部通过（真实模型一项因 Windows 模型路径不存在而跳过）。
- 另在 Linux 上用临时 net10.0 工程链接同一批源文件，指定本机模型目录，跑通了真实 ONNX Runtime 推理：50 条无关词汇在
  三档下与贪心逐字相同，`Audio` 命中 1 次，与 Swift / Python 一致（该工程不入库）。
- 性能（Intel i5-8260U / Linux，Release，合成 2000 帧 × 25055、200 条词汇，9 次取最小）：贪心 43ms、束搜索 49ms、
  编译 17–24ms；真实 15.8s 音频解码 8–11ms。**不代表 Windows 真机**。
- Windows CI、x64 / arm64 真机均未验证。

### 33.3 待办与手工验证（Windows，尚未执行）

1. 不配词汇听写若干句：结果与升级前一致，摘要行 `decode_mode=greedy`。
2. 在「设置 → 词汇」加入几条会被认错的词（同音人名、英文合成词、按中文读的英文名各一个），保存后听写：命中时
   `decode_mode=beam vocab_hits≥1`，结果为表中写法；日志里「词汇已编译」一行只有条数。
3. 50 条无关词汇、`bias: strong`，听写 20 句日常话：不应出现被改动的字。
4. 在别的页改任意一项并保存：`config.yaml` 里的 `vocabulary` 段保持不变；手写的词汇在「词汇」页里原样显示。
5. 「词汇」页的手工步骤见 §33.4。

### 33.4 设置页「词汇」（VOC-9，2026-10-23，3.6.0）

补齐 §33 阶段 4 唯一的缺口，功能与 macOS「词汇」页相同：识别偏向四档、词汇表（写法 / 听起来像 / 状态）、添加与删除、
「从最近结果添加…」、「试一试替换」。与 macOS 的差异只在保存语义，沿用本窗口既有的约定：

- **草稿 + 统一保存**：macOS 在离开输入框时即时落盘；Windows 的表格改动与其他页一样先进草稿，点「保存并应用」走
  `SaveRecognition` 的同一事务（听写中保存被拒绝并提示，草稿保留），「撤销更改」恢复表格。因此不需要 macOS 那样在听写中
  禁用整页。
- **脏检查覆盖编辑中的单元格**：`DataGridView` 只在离开单元格时提交值，而「保存并应用」在未脏时是禁用的——用户敲完字
  直接去点保存会点不动。编辑框每次 `TextChanged` 都刷新脏检查，草稿读取时用编辑框里的文字代替未提交的单元格值；保存前
  先 `EndEdit()`。
- **规整一致**：草稿经 `VocabularyConfig.Validated(logWarnings: false)` 规整后再比较，与落盘结果一致——空白新行、只差空白的
  写法不算改动。脏检查每次按键都跑，规整的 warning 日志只在加载 / 保存时写（macOS 同步加了 `validated(logging:)`：此前
  「试一试」每次渲染都会因空白新行写一条「词汇表已规整」）。
- **状态列**：报告由 `AsrService.OnVocabularyReport` 推到设置窗（模型加载完成、保存后重新编译）。状态按**已保存**的强度
  判定；有报告但查不到的行是尚未保存的草稿，显示「—」并提示「保存后检查」（区别于模型未加载的「模型加载后检查」，macOS
  同步）。
- **从最近结果添加**：读托盘「近期识别历史」同一份内存列表（最近 20 条），在全文里拖选或 Shift+方向键选中被认错的片段，
  预填为正确写法；同名词条（不区分大小写）并入其「听起来像」，只差大小写的片段不作为 alias。加入后仍是草稿，提示点
  「保存并应用」。
- 「添加词汇」按钮代替 `DataGridView` 末尾的「新行」（`AllowUserToAddRows`），避免半提交行的语义；整行选中后按 Delete
  或点「删除选中的词汇」删除。

**自动化证据**：macOS 主机交叉编译主工程（win-x64 Release，0 警告）与测试工程；新增 `VocabularySettingsTests`（5 项：
行 ↔ 配置与三种分隔符、规整与载入不算改动、状态列四态、从最近结果合并、条数上限）在 macOS 上通过；
`SetupFormTests.VocabularyPage_EditsEnterDraft_SaveIncludesThem_AndDiscardRestores`（编辑中即进草稿、统一保存、撤销、状态列刷新）
需要 STA，与既有 12 项同属 `COM Interop is not supported` 基线，**只能在 Windows 上运行，尚未运行**。全量：449 项，435 通过、
1 跳过、13 失败（均为 STA 基线）。`LocalizationTests` 通过（新增文案均有英文）。

**手工验证（Windows 真机，尚未执行）**：

1. 中英文界面各打开一次「词汇」页：表格、按钮行与「试一试」不被裁切；窄窗下页面纵向滚动、底部保存按钮可见。
2. 点「添加词汇」→ 直接输入 `张三丰`，不离开单元格就点「保存并应用」：保存成功，`config.yaml` 写入该词条。
3. 填「听起来像」时用 `,` `，` `、` 三种分隔符各一次，保存后重新打开设置窗：统一显示为全角逗号分隔。
4. 模型已加载时：多字词显示 ✓，单字显示 ⚠ 并有悬停说明；新加一行未保存时显示「—」（悬停「保存后检查」），保存后
   一两秒内变为 ✓ / ⚠；把强度改为「关」并保存后整列为「—」。
5. 「从最近结果添加…」：没有历史时说明为空；听写一段后，拖选认错的片段，「正确写法」预填片段，改正后添加；表里出现
   新行或并入同名词条的「听起来像」，提示保存。
6. 听写进行中点「保存并应用」：提示正在听写、草稿保留；结束后再次保存成功。
7. 选中整行按 Delete 删除、「撤销更改」恢复；在单元格里编辑时按 Delete 只删字符。
8. 「试一试替换」输入 `用克劳德写一个voice typer的插件`（表中有 `Claude`/克劳德、`VoiceTyper`）：显示
   `→ 用 Claude 写一个 VoiceTyper 的插件`，且使用的是尚未保存的表格内容。

### 33.5 热词积极程度收敛（2026-10-24，纳入 3.6.1）

与 macOS 同步收敛三档识别偏置：轻 `(b=0.75, G=2)`、标准 `(1.25, 3)`、强 `(1.75, 4)`，
替代发布初值 `(1.0, 4)` / `(1.5, 5)` / `(2.5, 7)`。降低累计奖励并收紧候选门限，减少弱候选被推成热词；
标准档保持近分纠错与嵌套热词扩展，强档保留更高召回空间。算法、配置字段和默认档位保持原有语义。
取舍依据与完整手工对照步骤见 `macos/DESIGN.md` §11.7「热词积极程度收敛」。

**代码与自动化（Linux 主机）**：Windows 主工程与测试工程交叉编译 0 警告 / 0 错误；
热词、词汇、词汇设置纯逻辑、文本后处理与输出格式相关测试 34 通过、1 跳过（默认模型路径未命中）。
两平台共享夹具 11 → 23 例，原有期望值不变；新增弱短词、弱长词、共享前缀弱尾字、blank 误插及近分召回对照全部通过。
Swift 侧临时 Linux 测试工程 26 项通过（vDSP 由循环替代，不代表 macOS 原生验证）。

另用临时 `net10.0/linux-x64` 工程链接当前 C# 识别管线并显式指定模型，真实 ORT 1.24.2 推理测试 1 项通过：
既有 TTS 语音配 50 条无关词汇，四档输出均与同引擎无词汇结果逐字相同；`Audio` 在轻 / 标准 / 强下均命中 1 次且输出不变。

**Windows x64 / arm64 真机：均未验证**。上述证据不代表真实录音的误触发率或召回率已经校准；
请用实际 bad case 与热词正例对照旧版 / 新版，先关闭智能纠错，再比较四档输出与预览 / 终稿。
若识别偏向为“关”时仍出现相同误替换，应检查 alias 的确定性替换，再区分可选 LLM 词表的影响。

### 33.6 热词采用条件收紧（2026-11-18，纳入 3.6.1）

与 macOS 同步将标准档门限降到 2.0。获胜路径无完整热词命中，或所有普通 token 都未超过同帧的 blank 并达到最高分时，
采用贪心结果。回退复用逐帧非 blank 峰值，明确由 blank 领先的帧无需另求 argmax。预览和终稿共用该规则。
Windows 主工程与测试工程交叉编译 0 警告 / 0 错误。Linux 上链接生产识别代码的 18 项测试通过，含全部 27 个共享用例和
真实 ONNX Runtime 推理回归。Windows 真机仍待验证，手工步骤见 macOS [DESIGN.md §11.7](../macos/DESIGN.md)。

Linux .NET 10 Release 合成负载（2000 帧 × 25055、约 75% blank 帧、200 条无关词汇，预热后交错运行旧版与新版，各 31 次）：
标准档解码中位数 112.56 → 68.74ms，较紧门限减少候选扩展。强档 106.97 → 113.41ms，体现了回退取贪心结果的开销。
这些数据来自合成 logits，供同机相对比较；真机耗时按 macOS 设计文档中的步骤复测。

## 34. 2026-11-07 Windows 体验补齐

对照 macOS R8 / R9 的当前实现补齐用户路径，保留 Windows 的托盘、WinForms、剪贴板 + SendInput 插入方式。
识别前端、模型契约、热词参数与共享夹具均未改变；不移植 AX 写入 / 回读或 Swift 写时复制优化。
本批改动纳入 3.6.1。
输入框类型检测及其异步门禁的当前行为与验收以 [§35](#35-windows-输入框类型检测回滚) 为准。

### 34.1 行为与平台取舍

- **校对跳过**：普通组合热键保持按下即跳过；单独修饰键的 hold / toggle 都只在干净松开时跳过，
  右 Ctrl + C 等组合手势不再误触发。保持钩子线程与原有手势状态机，不重写热键服务。
- **密码框**：`IFocusInspector` 在开始录音前与每次插入尝试前查询。`WindowsFocusInspector` 使用 Windows
  UI Automation 的 `IsPassword`，只读取密码属性、进程身份，不读取控件名称或文本，不做 UIA 写入。
  按[微软的线程建议](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-threading)在 MTA 后台线程调用，
  UI 通过异步回调继续；每次最多等待 200ms，全进程最多一个未返回查询，防止 provider 卡住后反复新增线程。
  超时不代表原生查询已被终止。录音前确认是密码框则拒绝；单独修饰键的拒绝提示等干净松开才显示。
  未知类型允许录音，上屏前若仍无法检查或是密码框，则保留历史、说明原因，不自动粘贴或覆盖剪贴板。
  Windows 无需模拟 macOS 的「安全输入」全局状态提示。查询结果受目标应用 provider 支持程度影响；
  检查与 SendInput 之间仍有无法原子化的焦点变化窗口，不能承诺密码框绝对隔离。
- **异步身份与门禁**：开始前检查计入 `HasActiveDictation`，松键 / Esc / 组合手势 / 系统中断 / 停止可取消；
  插入检查期间拒绝新录音。回到 UI 后核对检查源及待插入对象身份，迟到结果不启动新会话、不插入旧结果。
  插入重试仍有次数上限，并增加经过时间预算，避免后台检查等待把剪贴板 5s / 修饰键 0.4s 的预算成倍拉长。
- **最近历史**：仍保留 20 条与正序批量复制，额外保存取消或识别失败时非空的全量预览，分别标记「已取消」/「部分结果」。
  这些预览经过既有输出格式化，仅留内存，不自动插入；超时原有的复制兜底保持。空、误触、组合手势作废不留条目。
  历史窗口新增清空按钮，并同步托盘「上一次」的可用状态；复制内容不包含状态标签。
- **补录与预览**：正常松键 / toggle 结束补录 150ms，立即显示识别中。Esc、短录音、设备变化、会话上限、
  卡键看门狗与系统中断不增加补录。看门狗通过单独 `OnForcedRelease` 回调走立即停止，避免把系统恢复当作普通松键。
  补录定时器绑定单次听写，取消后旧回调不能停止下一段；尾音到达只宣布一次识别中。
  `StopPreviews()` 在松键和尾音送入前调用，取消正在运行的预览、跳过尚未运行的预览，同时继续接受尾音与补录音频。
  `tail_speech` 冻结为松键时最后已交付音频块的尾部，补录不回写这个判据；`release_to_done` 预期增加约 150ms。
- **托盘快捷设置**：语言与智能纠错直接切换；麦克风提供「自动选择 / 跟随系统默认」，指定设备从设置页选择。
  不在菜单展开时枚举 WASAPI 设备，避免设备驱动拖住菜单；有听写或设置草稿时禁用快捷保存，保存仍走原有事务、失败有气泡说明。
- **下载**：沿用 C# 的 HTTP 流直接写 `.segN` 文件，不额外仿照 Swift 下载器引入 8MB 块临时文件。
  每段网络故障本地重试两次（1s / 2s 退避），重新读取文件长度并从已落盘字节继续。重试耗尽后仍保留各段，供换源或下一轮续传。
  只有 Range 不兼容 / 范围不符或最终校验失败才回落单连接；用户取消直接传播，TLS / 权限问题不做无意义的本地重试。
  最终固定 SHA256 校验保持不变。

### 34.2 自动化与验证状态

- Linux / .NET 10 主机上交叉编译主工程、测试工程（Debug，0 警告 / 0 错误）；移除测试输出中 WindowsDesktop 运行时依赖后执行全量 471 项：
  **452 通过、6 跳过、13 失败**。6 项因真实模型 / 联网条件跳过；13 项全部为 `COM Interop is not supported on this platform`，
  属于既有 `SetupFormTests`、`HudCornerStrategyTests`、`RecognitionHistoryFormTests` 的 STA 基线；新增回归全部通过。
- 主工程 Release `win-x64` / `win-arm64` 交叉构建均通过，0 警告 / 0 错误；这不是目标架构运行或安装器验收证据。
- 新增回归覆盖修饰键校对手势、密码框与未知类型、检查中的释放及迟到回调、补录取消后重录、卡键立即收尾、
  短录音、停止后的旧插入检查、取消 / 失败的历史、清空、排队预览作废及尾音保留、截断的分段响应按字节续传。
  UIA 测试注入挂起查询，验证异步超时、全局单个在飞与取消传播；不代表执行了 Windows UIA。
- Windows x64 / arm64 真机、真实 provider、物理按键与麦克风、系统剪贴板、真实断网均**未验证**。
  WinForms STA 测试在 Linux 上的失败属于已知基线，不能记作通过。完整手工步骤见下节与 `dev-docs/verification/windows.md`。

### 34.3 Windows 手工验收（尚未执行）

1. **热键**：把智能纠错指向响应较慢的服务；默认右 Ctrl hold 与 toggle 各试一次。纠错中用右 Ctrl+C 不跳过，
   单独点击右 Ctrl 才跳过。普通组合热键仍可跳过；检查 IME、AltGr、不吞普通 Ctrl+C / Ctrl+V。
2. **输入框**：在曾报错的控件、记事本、Word、终端、Chrome / Edge 网页、Electron 应用中复测，预期见 §35.2。
3. **异步取消**：麦克风启动期间松键、按 Esc、锁屏或退出，确认取消生效，随后可以重新听写。
   剪贴板备份或修饰键等待期间退出，确认已识别的结果走剪贴板兜底，且没有迟到粘贴。
4. **尾音**：说末字刚出口即松键，确认最后一个字保留，代价约 +150ms；补录期 Esc 立即取消，下一段不被旧 timer 停掉。
   toggle 补录期间再次按热键不重复开始。短按 <300ms 仍丢弃；锁屏、拔麦、卡键、120 秒上限没有额外延迟。
5. **历史与剪贴板**：说到有预览后 Esc，记录标「已取消」；识别失败 / 超时有预览时标「部分结果」。正常完成只记一次。
   单条 / 全部复制只包含正文；清空后列表与托盘复制入口禁用。放入图片、Excel 大选区后听写、取消、复制历史，
   确认恢复原剪贴板及主动复制不被延迟恢复覆盖。退出重开没有历史。
6. **托盘**：中英文界面各切换语言、自动 / 系统麦克风和智能纠错，下一段立即生效，保存后重新展开勾选正确。
   指定设备仍从设置中选；听写中与有未保存草稿时快捷切换禁用，草稿不丢。纠错配置不完整时开启要明确报错。
7. **下载**：删除模型后下载，中途断网 10s 再恢复，断流后各段续传、不退回从零单连接；取消后无自动复活，
   重启继续已有分段。用不支持 Range 的来源仍能单连接完成；最终校验失败不能安装。记录真实耗时和网络情况，勿用估算替代实测。

## 35. Windows 输入框类型检测回滚

### 35.1 原因与恢复行为

`dfc084f` 添加的 UI Automation 查询在录音前允许未知类型，在每次上屏前则只放行明确查询到的普通控件。
用户实测中，普通输入框也会提示无法确认类型。属性缺失、查询超时或查询仍在进行均可返回未知，导致终稿只能从历史找回。

3.6.1 移除两处控件类型检查、异步门禁和 WPF 框架引用。终稿先记入历史，再调用 `TextInsertionService.Insert`，
每次重试都核对录音开始时的前台窗口句柄及进程 ID。切换窗口时改为复制到剪贴板。剪贴板备份、修饰键重试的时间预算、
剪贴板恢复和权限失败兜底沿用现有逻辑。同一窗口内按当前焦点尝试粘贴，密码框的粘贴行为由目标应用决定。

macOS 主机的 Release 测试工程编译通过。依照开发文档运行非 WinForms 用例，448 项通过，1 项真实联网下载测试跳过。
覆盖首次插入前和等待剪贴板备份期间切换窗口的两条回归。3.6.1 的 `win-x64`、`win-arm64` 便携包均交叉发布成功，
已检查可执行文件与 ONNX Runtime 的架构、运行时依赖和 ZIP 完整性。

### 35.2 回滚真机验收（待验证）

1. 在曾报错的普通输入框及记事本、浏览器和 Electron 应用里各听写一段。使用右 Ctrl 按住与切换模式分别试验，
   确认录音正常启动、终稿自动粘贴、历史只记录一次，且界面没有“无法确认输入框类型”的提示。
2. 录音中在同一窗口切换到另一个普通输入框再松键，确认结果粘贴到当前输入框。用测试密码框和无敏感内容的短句，
   确认按热键可以录音，粘贴结果符合目标控件的行为。
3. 录音中切换到另一个窗口再松键，确认结果复制到剪贴板并提示目标窗口已变化，两个窗口均无自动粘贴。
   在管理员窗口中听写，确认模拟输入失败时有明确提示并可手动粘贴。
4. 剪贴板中分别放入文本、图片或文件列表后成功听写，确认原内容恢复。在恢复等待期间再次手动复制，确认新内容得以保留。

---

## 36. 局部声学低置信度备选（`<asr_hints>`）与校对效果诊断记录（纳入 3.6.3）

按 `dev-docs/specs/003-asr-hints/design.md`（HINT-1 – HINT-8）与 `dev-docs/specs/003-asr-hints/trace-log.md`（TRACE-1 – TRACE-6）完成 Windows C# 同步实施：

- **声学备选提取**：新增 `Asr/AcousticHintExtractor.cs`（贪心峰值核心帧 + 热词路径 Viterbi 强制对齐 + `ContextGraph.ProtectedMask` + `Vector<float>` 分块扫描 + 词/段分组与上下文锚点消歧）；`SenseVoiceEngine` 抽取共享 `RunInference<T>` 供 `Recognize` / `RecognizeWithHints` 复用；`LocalAsrSession` 仅在启用 LLM 校对的终稿路径采集并经 `VocabularyReplacer.ReconcileHints` 过滤后透传给 `LlmCorrector`；`DictationMetrics.SummaryLine()` 末尾追加 `asr_hints=`。
- **Prompt 与防御**：三份 `correction.md` 同步新增 `<asr_hints>` 规则；`LlmCorrector` 扩展 `UserMessage`、追加第 9 组正反合一 few-shot、`ParseOutcome` 剥离回显并拦截残缺标签、容错解析 `usage`（`TokenUsage`）。
- **独立诊断记录**：新增 `Llm/CorrectionTraceLogger.cs`、`llm.trace_log`（默认 `false`）与 `llm.trace_log_path`（留空默认 `%TEMP%\VoiceTyper\correction_trace.jsonl`），在 `SetupForm` 补齐开关、路径输入、隐私提示与打开/清空操作，托盘菜单开启期间显示「智能纠错（记录中）」。
- **验证状态**：本轮在 Linux 环境通过 `dotnet build -p:EnableWindowsTargeting=true`（0 warning / 0 error），新增 `AcousticHintExtractorTests.cs`（链接共享夹具 `asr_hints_cases.json`）与 `CorrectionTraceLoggerTests.cs`；**尚未在真实 Windows 硬件上运行 `dotnet test` 与真机手工验收**，也尚未完成 Step 0 真实录音 Go / No-Go 评测，真机验证按两份规格的验收清单执行。

---

## 37. 桌面 HUD Fluent 视觉与动效重设计（`WHUD-1` – `WHUD-8`，纳入 3.6.5）

按 [`dev-docs/specs/004-hud-redesign/design.md`](../dev-docs/specs/004-hud-redesign/design.md) 完成 Windows 桌面浮窗视觉形态、声波动画与定位动效重设计。遵循 Windows 11 Fluent Design 2 视觉习惯本土化，不机械复刻 macOS 药丸形态，同时守住所有平台红线（配置 `config.yaml` schema 零新增字段、保持完全点击穿透、严守 `HudCornerStrategyTests` 分层/DWM 双圆角互斥不变量、不复活已否决的 C5 逐像素 alpha）：

- **Fluent 紧凑三态与按需设备名（`WHUD-1` / `WHUD-4`）**：紧凑态收窄为 `196…280×40px`（@96DPI）、Region 圆角收紧至 `10px` 与 Win11 原生 `DWMWCP_ROUND`（`8px`）和谐一致；常规默认麦克风不再常驻占宽，仅在蓝牙自动切换内置麦前 `1.8s`（`VoiceTyperController.RecordingInputDevice` 透传 `SwitchedByAuto`）与录音期 `FlashWarning` 时附带设备名；展开态 `380 / 540px`（`NearCursor` 限缩至 `420px`）；「已输入」「已取消」等单行确认重置 `_widthFloor` 收束回 `128…340px` 紧凑确认条；纠错跳过与 Toggle 结束提示升级为带微立体底边的 Fluent 键帽徽章。
- **单一核心指示器与 9 柱中心对称滚动波浪（`WHUD-2`）**：移除左侧冗余脉冲圆点；抽出无 WinForms/GDI+ 依赖的纯模型 `UI/HudWaveformModel.cs`（60fps 阻尼平滑），贯通 `Preparing`（冷灰唤醒波）→ `Recording`（珊瑚红 5 槽中心对称涟漪）→ `Recognizing`（琥珀流波）→ `Correcting`（Fluent 蓝紫流波）→ `Inserting`（冰青收敛波）；`!MotionEnabled` 时退化为静态对称弧线并降频至 `250ms`。
- **Fluent 表面层次、平滑形变与预览细节（`WHUD-3` / `WHUD-5` / `WHUD-6` / `WHUD-7`）**：Fluent Smoke 纵向微渐变表面（`#2A2B30 → #1C1D21`）+ 左侧径向状态微光 + Control Elevation 双层描边（DWM 圆角路径补顶沿光泽线）+ `SystemInformation.HighContrast` 高对比度回退；`BottomInset` 由 `80px` 调至 `20px`（Win11 Flyout 距任务栏标准间距）；`NearCursor` 按三行预留高度锁定 `Below / Above` 展开方向防长高翻转；窗口尺寸/位置变化增加 `150ms` `easeOutCubic` 平滑插值；超三行滚动时对第 1 行施加顶部纵向渐隐，尾字改为 `280ms` 连续淡入，录音末字后叠加脉冲光标，纠错状态字改为单道横向高光流扫。
- **验证状态（如实分层）**：
  - **代码审查与静态校验（通过）**：本轮在无 .NET SDK 的 macOS 主机完成编码、更新 `HudTextLayoutTests.cs` 并新增 `HudWaveformModelTests.cs`；静态脚本核验中英双语键 406/406 零漏翻零冗余、占位符全一致、语法括号平衡、GDI+ 资源全部 `using` / `Dispose`、`_useDwmRoundCorners` 反射字段保持不变。
  - **编译 / 自动化测试 / Windows x64 & arm64 真机（未验证）**：尚未在带 .NET 10 SDK 的环境执行 `dotnet build` / `dotnet test`，也尚未在 Windows 10/11 真机按 `dev-docs/specs/004-hud-redesign/design.md` §4.2（`WHUD-8`） 清单核验视觉观感与多 DPI 表现。

---

## 38. 实时预览跟嘴度与算力平衡优化（对齐 macOS §11.12，纳入 3.6.6）

与 `macos/DESIGN.md` §11.12 对称实施，解决多句口述后半段迟滞以及「停下说话后尾字不出、松键才闪现」的问题。不触及 fbank / LFR-CMVN / CTC / 后处理 / 模型 I/O 契约，终稿仍由 `Finalize()` 对完整音频整段复识别；不违反 `dev-docs/reviews/windows-review-history.md` §4 的已否决项（如 `Close()` 仅在 `_previewInFlight` 时中止预览，不中止已开始的终稿推理）。

### 38.1 改动要点

- **停口收尾补刷 + 句间零推理固化 + 前导静音裁剪（`Asr/LocalAsrSession.cs`、`Asr/RecognitionBuffer.cs`）**：
  - `LocalAsrSession.ContainsSpeech` 改为按 **50ms 子窗**（`SpeechSubwindowSamples = 800`）检测，任一子窗超过静音阈值即视为有语音，避免 200ms 块平均把句尾轻声稀释漏检；冷启动 `_pendingAudio` 阶段同步记录语音活动。
  - 引入 `_needsSilenceFlush` 与 `_contiguousSilenceStartSample`：停下说话累计 **200ms 尾随静音**（`SilenceFlushSamples = 3200`）即绕过 300ms 新样本下限**强制补跑且仅补跑 1 次**收尾预览；之后持续沉默则 0 推理。
  - 连续静音达到 **400ms**（`PauseCommitSilenceSamples = 6400`）且未固化段 ≥ **2s**（`PauseCommitMinimumSamples = 32000`）时，调用 `RecognitionBuffer.CommitCachedPreview(expectedEndSample)` 直接复用刚完成的收尾预览结果**零推理固化**进 `_committedText` 并推进 `_committedN`。
  - 句前及句间长段纯静音通过 `PreviewWithMetadata(trimSilenceStart, trimSilenceEnd)` 安全跳过（仅当 `trimSilenceStart <= _committedN` 才生效，保留 200ms 声学前导静音）。
  - 占空比冷却期满时通过带 `CancellationToken` 的一次性延迟任务 `SchedulePreviewRetryIfNeeded`（附 2ms 余量）自动补调度，不再因错过 200ms 采集块网格而白等一整块；构造函数补齐可选的 `post` / `getTimestamp` 注入点（默认仍为 `UiDispatcher.Post` / `Stopwatch.GetTimestamp`）便于脱离 WinForms 单测。
- **收紧兜底预览窗口并保留短尾段（`Asr/RecognitionBuffer.cs`、`Asr/AsrService.cs`）**：
  - `AsrService.PreviewWindowMaxSeconds` 与 `RecognitionBuffer.DefaultPreviewWindowSamples` 由 `15s` 收窄至 **`9s`**（慢机 RTF 自校准仍落在 **6–9s**，用户显式配置 `asr.preview_window` 仍优先生效）。
  - 兜底硬滚切改为保留不超过 `min(3s, 窗口/3)` 的短尾段，并将切缝搜索半径由 `±100ms` 放宽至 `±500ms`（按步进幅度钳制以兼容极小测试窗口），滚切后立刻回到轻窗口。

### 38.2 验证状态（分栏记录）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| 代码与自动化 | **已通过（Linux .NET 10）** | `dotnet build windows/Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj -p:EnableWindowsTargeting=true` **0 Warning / 0 Error**；另用临时 `net10.0` Linux 工程链接真实 `Asr/` / `Core/` / `Llm/` 源码运行 `RecognitionBufferTests`（7 项）、`LocalAsrSessionBehaviorTests`（13 项）、`LocalAsrSessionCapTests`（2 项）、`PerformanceBatchTests`（11 项）、`AsrServiceLifecycleTests`（13 项），**46/46 全部通过**（连跑两次无波动） |
| Windows x64 真机 | **未验证** | 需在真机按 §38.3 核对体感与指标日志 |
| Windows arm64 真机 | **未验证** | 同上 |

### 38.3 手工验收步骤（待 Windows 真机执行）

1. 在 Windows 上运行 `cd windows && dotnet test`，确认全量测试（含 WinForms 用例）全部通过。
2. **多句自然停顿**：按住热键连续说 4–5 句（句间自然停顿 ~0.5s），确认第 3–5 句 HUD 跟嘴度与第 1 句一致，每句停口后约 0.25–0.4s 尾字与标点自动出齐；继续沉默 3–5 秒确认任务管理器 CPU 回落至静息。
3. **长停顿后再说**：说完第 1 句思考停顿 4–5 秒再说第 2 句，确认第 2 句即时出字且不丢第 1 句，松键后终稿完整。
4. **连续不停顿 15 秒+**：连说 15 秒以上，检查 HUD 刷新流畅度及日志中 `preview_max`、`preview_avg`、`preview_window_s` 与 `final_wait` 的实测表现。

---

## 39. 测试分层、会话补齐与发版模型门禁（2026-12-02）

与 macOS §13 同一口径，不改既有夹具期望值，也不把 `TextPostprocessor` 的编辑距离契约改成逐字相等。

- **Fast**：`Category!=Model&Category!=OptIn`。夹具缺失失败；无模型的识别用例跳过。`windows-build.yml` 在 push `master` 与 pull_request（路径含 `windows/**`、共享夹具、该工作流）上跑这层，设置页预览仍在其中。不监听标签。
- **Model**：`Category=Model`，包括 `EndToEndRecognitionTests`、`StreamingRecognitionTests`、LFR/CMVN 与无关热词那一条。`VOICETYPER_REQUIRE_MODEL=1` 时缺模型失败。`release.yml` 先跑 Fast，再 `scripts/fetch_model.ps1`，再跑这层。
- **OptIn**：`ModelDownloaderTests.RealNetwork_AllPinnedFilesDownloadAndVerify` 仍要 `VOICETYPER_VERIFY_DOWNLOAD=1`，不进 Fast，也不进发版模型任务。
- **会话补齐**：`LocalAsrSessionParityTests` 锁住静音仍终稿、看门狗不把等引擎的时间算进去、引擎确定不可用时立即失败、`Close` 丢掉迟到回调、终稿词汇替换与解码统计、引擎已就绪时跨上限只裁剪并触发一次、LLM 500 回落原文并给出既有警告文案。
- **进程内管线**：`StreamingRecognitionTests` 用真实引擎按 200ms 分块走 `LocalAsrSession`，再经假热键 / 假采集 / 假插入进入控制器。尾音为空，注入时钟推进到超过 300ms 才松键。不打开麦克风、不注册热键、不碰剪贴板。

验证：Linux 上 `EnableWindowsTargeting` 交叉编译测试工程，0 warning / 0 error。去掉运行时配置中的 WindowsDesktop 后，`LocalAsrSessionParityTests` 8/8 通过；同一次运行里 fbank 与热词等不依赖 WinForms 的用例通过。无模型时模型层 7 条跳过；`VOICETYPER_REQUIRE_MODEL=1` 时缺模型的流式用例失败而不是跳过。macOS XCTest、Windows 真机与发版 runner 都还没跑过这套改动。

---

## 40. 跨平台同步：P0/P1 抗噪 VAD、LLM 鲁棒性与解码去重加固（2026-12-08，纳入 3.6.7）

按 `AGENTS.md` 双端同步原则，将 macOS R12（P0/P1 深度审查优化）中所有涉及共享识别/校对管线与核心算法契约的改进同步移植至 Windows（严守 `dev-docs/reviews/windows-review-history.md` §4，未在无 Windows 真机数据支撑下改动 ORT 线程数/工作集参数）：

### 40.1 同步改动清单

1. **纯算法自适应抗噪 VAD 与预览健壮性（`Asr/LocalAsrSession.cs`、`Asr/RecognitionBuffer.cs`）**：
   - 新增 `AdaptiveVoiceDetector`（50ms 子窗、稳态低幅底噪自适应追踪 `max(base, noiseFloor * 2.2)` 上限 `0.045`、波峰因数 `≥ 6.5` 孤立脉冲噪声过滤），解决空调/风扇稳态底噪和孤立机械键盘敲击架空静音门控与句间固化的问题；保留静态 `ContainsSpeech` 兼容入口。
   - 修复 `_pendingLeadingSilenceTrim` 合并逻辑，防止冷启动或冷却期间较早的前导静音裁剪区间被后段覆盖；被中止的在飞预览不再污染 `Timings.PreviewRuns`。
   - `RecognitionBuffer.JoinSegmentTexts` 补齐跨滚切/句间固化拼接英文词元或英文句末标点边界的半角空格（修复 `helloworld` 粘连），中文段落保持紧邻拼接。
2. **LLM 校对防失效加固（`Llm/LlmCorrector.cs`）**：
   - 新增 `EffectiveTimeout(text, configuredTimeout)`：长口述按字数动态放宽超时至多 `25s`（若用户设置更高则尊重用户配置）。
   - 放宽 `400/422` 拒绝 `thinking` 字段的关键字检测（覆盖 `additional properties` / `unrecognized` / `unknown field` / `extra_forbidden` / `extra inputs are not permitted`）。
   - 正文解析先剥离 `<think>...</think>`，残留未闭合 `<think`/`</think>` 直接回落原文；新增输出长度比熔断（`text.Length >= 8` 时约束在 `[0.35x, 2x + 24]` 内）防止对话回答或严重吞字。
   - `UserMessage` 对 `<glossary>` 词条清理 `<` / `>` / 换行，消除 XML 标签边界注入。
3. **热词零命中去重扫描与 `<asr_hints>` 增强（`Asr/Hotword/CtcPrefixBeamSearch.cs`、`Asr/SenseVoiceEngine.cs`、`Asr/AcousticHintExtractor.cs`）**：
   - `CtcPrefixBeamSearch.DecodeDetailed` 在零命中回落时带出已计算的 `NonBlankMaxima`，`SenseVoiceEngine.DecodeWithHints` 复用之传给 `CtcDecoder.GreedyAlignedTokens`，消除第二次全词表 25055 argmax 扫描。
   - `AcousticHintExtractor.ForcedAlign` 改用 `byte[]` 相对步长回溯表（省 4× 内存）并加入 CTC 带宽裁剪；`TokenMetadata` 支持 ASCII 内部连接符（`-`/`'`/`.`/`_`）归并；单汉字锚点优先选择未占用的高置信度相邻汉字（双低置信度时回落既有顺序，保持共享夹具 `asr_hints_cases.json` 兼容）。

### 40.2 验证状态（诚实口径）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| 代码与静态核对 | **已完成** | 已逐行核对 C# 语法、`nullable` 注解、类型匹配及与既有 xUnit 用例的兼容性，并在 `LlmCorrectorTests`、`LlmThinkingTests`、`RecognitionBufferTests`、`LocalAsrSessionBehaviorTests` 补充了对应单元测试 |
| Windows `.NET 10` 编译与 `dotnet test` | **待验证** | 当前执行环境为 macOS（未安装 `dotnet` SDK），尚未运行 `dotnet build` / `dotnet test`；需由 Windows CI（`windows-build.yml`）或 Windows 开发机执行验证 |
| Windows x64 / arm64 真机 | **未验证** | 待真机执行实测 |

---

## 41. 跨平台同步：P2 Fbank SIMD / 零分配束搜索、LLM 流式开关与场景感知（2026-12-08，纳入 3.6.8）

按 `AGENTS.md` 跨平台同步原则，将 macOS P2-4（前端与热词解码性能优化）及 P2-3（LLM 流式校对开关与零隐私 `<scene>` 场景感知）同步移植至 Windows（P2-1 macOS AppKit/Liquid Glass 拆分与 P2-2 CoreAudio AUHAL 属 macOS 平台专属）：

### 41.1 同步改动清单

1. **P2-4 Fbank SIMD 向量化与零分配热词束搜索（`Asr/FbankFrontend.cs`、`Asr/Hotword/CtcPrefixBeamSearch.cs`）**：
   - `FbankFrontend` 利用内置 `System.Numerics.Vector<float>` 实现每帧一次性向量化功率谱计算（`ComputePowerSpectrum`，消除重叠梅尔三角窗的重复 `re*re + im*im` 计算）与 SIMD 梅尔点积（`DotProduct`），不引入额外 NuGet 依赖，保持 `FbankParityTests` 数值精度契约。
   - `CtcPrefixBeamSearch` 改为复用 `_currentBeam` / `_nextBeam` / `_ranked` 预分配缓冲并在跳帧场景原地更新，显著降低长听写解码期间的临时对象分配与 GC 压力。
2. **P2-3 LLM 流式校对开关（默认关闭）与零隐私 `<scene>` 场景感知（`Llm/AppSceneCategory.cs`、`Llm/LlmCorrector.cs`、`Core/AppConfig.cs`、`Core/ConfigStore.cs`、`Core/DictationAbstractions.cs`、`Asr/LocalAsrSession.cs`、`Asr/AsrService.cs`、`Core/VoiceTyperController.cs`、`App/AppCoordinator.cs`、`UI/SetupForm.cs`、`UI/SetupForm.Layout.cs`、`Support/Localization/Strings.en.cs` 及 `Resources/correction.md`）**：
   - `LlmConfig` 新增 `Stream`（YAML 键 `llm.stream`，**默认 `false`**）；`ConfigStore.SerializeYaml` 同步落盘 `stream`（并补齐既有 `trace_log` / `trace_log_path` 的序列化）；设置页「智能纠错」新增「流式显示校对进度」复选框与说明文案并接入脏检查与双语本地化。
   - `LlmCorrector` 在 `Config.Stream == true` 时使用 `HttpCompletionOption.ResponseHeadersRead` + `StreamReader.ReadLineAsync` 解析 SSE，支持 `application/json`（及无 Content-Type JSON）网关透明降级与 400/422 `thinking` 字段自动重试缓存；内置与 macOS 同构的 `SanitizedStreamingPreview` 实时屏蔽 `<think>` 与协议标签前缀；流结束后统一经 `FinalizeContent` 做完整安全熔断。
   - `IDictationSession` / `LocalAsrSession` 新增 80ms 节流的 `OnCorrectionPartial` 回调，刷新 HUD 进度但不覆盖 `_previewText` 完整原文兜底。
   - 新增零隐私 `AppSceneCategory` / `AppSceneCategoryClassifier`：仅依据前台窗口 `ProcessId` 对应的进程可执行文件名映射为 `code` / `chat` / `document` / `general`（绝不读取窗口标题或光标文本），并在 `General` 时不发送标签以保住字节兼容。

### 41.2 验证状态（诚实口径）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| 代码、静态核对与双语完整性 | **已完成** | 已逐行核对 C# 语法、`nullable` 注解、方法重载与接口默认实现向后兼容性；通过脚本验证 `windows/Support/Localization/Strings.en.cs`（408 条键，0 缺失）；已核对 `SetupFormTests` 窄窗无横向滚动与留白断言；在 `LlmCorrectorTests` 与 `ConfigParityTests` 补充了流式 SSE、JSON 降级、`<think>` 实时过滤、`<scene>` 与 `llm.stream` 往返单测 |
| Windows `.NET 10` 编译与 `dotnet test` | **待验证** | 当前执行环境为 macOS（未安装 `dotnet` SDK），尚未运行 `dotnet build` / `dotnet test`；需由 Windows CI（`windows-build.yml`）或 Windows 开发机执行验证 |
| Windows x64 / arm64 真机 | **未验证** | 待真机执行实测（流式开关默认关闭、开启后 HUD 滚动流畅度与兼容网关回退、VS Code/微信/Word 下场景感知效果） |

---

## 42. 选中文本 + 语音指令改写模式（RW-1–RW-8，2026-12-09，纳入 3.6.8）

按 `AGENTS.md` 跨平台同步原则及权威规格 `dev-docs/specs/005-assist-mode/design.md`、`dev-docs/specs/archive/005-assist-mode/plan-phase1-3.md`，分三阶段完成 Windows 对等实现（`rewrite.enabled` 默认 `false`，关闭时零选区探测开销；严守 `windows/DESIGN.md §35` 不引入输入框/密码框检测、不启用 `<UseWPF>true</UseWPF>`、保持 `RecordingHud._useDwmRoundCorners` 双圆角不变量）。

### 42.1 改动清单

1. **Phase 1 — 传输内核、配置与改写器**：
   - 抽出共享 `Llm/OpenAiChatClient.cs`（HTTP/SSE、`thinking` 探测缓存、忽略 `reasoning_content`），`LlmCorrector` 改由其委托传输并保留 `WarmUp` / `BuildPayload` / `SanitizedStreamingPreview` 等既有契约。
   - 新增 `Core/RewriteConfig.cs`（`RewriteConfig`、三档 `RewriteLlmResolver`、`RewriteTriggerRouter` 16 行真值表）、`AppConfig` 边界校验与双热键冲突防护、`ConfigStore.SerializeYaml` 落盘 `rewrite:` 段、`SecretStore` 双 DPAPI 槽位（`LlmCorrection` 与 `LlmRewrite` 独立熵值与原子写回）。
   - 新增 `Llm/LlmRewriter.cs`、`Resources/rewrite.md`、`Resources/generate.md`（与 macOS 逐字节一致），在 `VoiceTyper.csproj` 纳入资源并在 `VoiceTyper.Tests.csproj` 无条件链接共享夹具 `rewrite_cases.json`。
2. **Phase 2 — 单钩子双槽热键与 UIA/剪贴板分级安全读写**：
   - 新增 `Services/MultiHotkeyCoordinator.cs`，`HotkeyService` 保持唯一 `HookThread` + 唯一 `WH_KEYBOARD_LL` 钩子驱动双槽状态机，放行 `LLKHF_INJECTED` 及 `VTPA`/`VTCP` 魔数。
   - 新增 `Services/SelectionCaptureService.cs`：L1 在独立单线程 MTA COM 工作线程上以 80ms 硬超时直调原生 `UIAutomationCore.dll`（零 WPF）；L2 仅 `dedicated_hotkey` 且 L1 落空时执行，严格屏蔽 19 类终端与 8 类密码管理器进程、检查剪贴板排除标记、清场物理修饰键并打 `VTCP` 魔数、≤120ms 轮询并立即恢复原剪贴板（含排除格式）。
   - `TextInsertionService` 新增 `ReplaceSelection` 与 `SnapshotClipboard` / `RestoreClipboardSnapshotUnconditionally` 供 L2 与一步 `Ctrl+Z` 撤销写回复用。
3. **Phase 3 — 控制器闭环、Fluent 紫光 HUD、设置页与托盘**：
   - `VoiceTyperController` 接入 `SessionIntent`、双槽路由、同步 L1 与 `generation`/`CancellationTokenSource` 保护的异步 L2、`BeginRewritePhase`（跳过日常 `LlmCorrector` / `OutputFormatter`）、INV-2 故障安全熔断与 RW-D10 取消语义；`DictationMetrics` 保持零 `string` 字段并追加 6 个改写度量字段与 4 个 `DictationOutcome`。
   - `HudWaveformModel` / `RecordingHud` 新增 `HudTheme.Rewrite` Fluent 紫光色板（`Color.FromArgb(177, 123, 255)` → `Color.FromArgb(143, 117, 255)`，高对比度回落系统高亮色）、`SetRewriting`（键帽仅显示 `[Esc] 取消`）、`ShowRewriteRejection`，未改动 `_useDwmRoundCorners`。
   - `SetupTab` 扩展至 7 页（新增 `SetupTab.Rewrite`「语音改写」），新建 `UI/SetupForm.Rewrite.cs`（三段式卡片 + 专属热键录制与预设 + 三档模型与独立密钥槽 + 测试改写沙盒）；`TrayController` 新增「语音改写」快捷开关；`AppCoordinator` 完成统一事务双密钥保存/回滚与 HUD 联动。

### 42.2 P0-1 & P0-3 增补（同热键只读选区 30s 暂存轻卡 + 直接口述替换 + 起草回复，RW-D15 / RW-D16 / RW-D17）

- **只读选区探测与分流**：`SelectionCaptureService` 扩展原生 COM `IUIAutomationElement.GetCurrentPropertyValue`（Slot 7）与 `IUIAutomationTextRange.GetAttributeValue`（Slot 6），在既有 80ms MTA 工作线程内读取 `UIA_IsReadOnlyAttributeId (40015)`、`UIA_ValueIsReadOnlyPropertyId (30046)` 与 `UIA_ControlTypePropertyId (30003)`，经保守纯函数 `ClassifyReadOnly` 标注 `SelectionContext.IsReadOnly`（COM 哨兵即时 `FinalReleaseComObject` 释放；不确定一律回落可编辑，绝不恢复 `§35` 输入框门禁，零 WPF）。
- **30 秒剪贴板自动暂存与极简 Fluent 浮卡**：`TextInsertionService` 新增 `CopyTemporarilyToClipboard(text, restoreAfter)`（默认 30s，复用既有 `PendingRestore` 原始快照继承、排除历史标记与序列号变更守卫）；新增独立 `UI/ReadOnlyResultCardForm.cs`（`WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`，零触碰 `RecordingHud` 的 `WS_EX_TRANSPARENT` 与 `_useDwmRoundCorners` 不变量；无「复制」按钮，标题显示「解读结果 · 已复制（30s）」）；`MultiHotkeyCoordinator.cs` 新增对等 `ResultCardKeyFilter` 并接入 `HotkeyService`（`Enter` 与 `Esc` 均只关闭卡片、不影响 30s 暂存，外部打字立即解除 `Enter` 拦截并配对消费 `keyUp`）。
- **Prompt / Few-Shot 与控制器闭环**：`Resources/rewrite.md` 与 `LlmRewriter.cs` 与 macOS 逐字节同步（12 组 Few-Shot，含直接口述替换、只读报错解释、中文聊天委婉回复与英文邮件按对方语种回复；`<selection_mode>readonly</selection_mode>` 协议与泄漏熔断）；`VoiceTyperController` 在只读选区成功时不粘贴，自动 30s 暂存剪贴板、走 `ReadOnlyResultReady` 并落 `DictationOutcome.ReadOnlyCard` + `sel_ro=1`；顺手修复前次提交遗留的 `SecretReadStatus.Loaded` → `SecretReadStatus.Ok` 与 `VocabularyTests.DecodeFieldsAppendedAtEnd` 断言。

### 42.4 Windows 选区捕获与只读/可写判定加固（2026-12-10，对齐 macOS `9ec2308` / `b03dfef` / `c09f5c1`）

针对 Windows 真机实测在 Edge 浏览器、微信等应用中几乎无法进入改写/解读模式（全部落回普通听写）的问题，完成四层根治：

1. **L2 STA 线程模型与剪贴板自锁修复（Phase A）**：
   - `VoiceTyperController.BeginAsyncSelectionCapture` 移除误包 `Task.Run`，改为直接在 UI/STA 线程启动 `async` 捕获（`ConfigureAwait(true)`），彻底消除后台 MTA 线程调 WinForms `Clipboard.*` 必抛 `ThreadStateException` 被静默吞掉的根伤；同时同步 L1 优先短路（`dedicated_hotkey` 命中 L1 时零异步开销）。
   - `TextInsertionService` 新增 `_lastSelfExcludedSequence`（`MarkSelfExcludedClipboardSequence` / `IsSelfExcludedClipboardSequence`），`SelectionCaptureService.CheckCurrentClipboardIsSensitive` 豁免本进程自身写回/暂存序列号，根除 `RestoreClipboardSnapshotUnconditionally(..., applyExclusionFormats: true)` 导致的二次 L2 自锁。
   - L2 轮询在序列号变化但 `TryReadClipboardText()` 返回 `null`（命中 `EmptyClipboard`→`SetClipboardData` 空窗或短暂剪贴板锁竞争）时在预算内继续等待；`BuildSafeCopyKeySteps` 精确区分左右修饰键与 `KEYEVENTF_EXTENDEDKEY`，清场 Alt 前先注入 `VK_NOOP_MASK` 防止激活菜单栏。
   - 新增严格遵守日志零文本红线的 `selection` 诊断日志（仅记录 `phase / proc / ct / aria / sig / path / out / chars / ro / ms`）。
2. **L1 UIA 多路径探测与惰性激活（Phase B）**：
   - `UiaMtaWorker` 优先实例化 `CUIAutomation8` 并经 `IUIAutomation2`（vtable 58–63，零 WPF）将 `ConnectionTimeout` / `TransactionTimeout` 设为 150ms，控制器 `Start()` 启用改写时主动 `Warmup()` 消灭首次 80ms 冷超时。
   - 探测链路升级为四级：① 焦点元素 `TextPattern` → ② `TextChildPattern.TextContainer` → ③ `ControlViewWalker` 祖先上溯（最多 16 跳、遇 `Window` 停止）→ ④ 浏览器前台窗口 `ElementFromHandle` + `ControlType.Document` 子树查找；对 Chromium/Electron 进程按 PID 记账执行一次 2×40ms 惰性激活短重试。
3. **`shared_hotkey` 条件安全 L2（Phase C）**：
   - `VoiceTyperController` 在 `shared_hotkey` 同步 L1 未命中后调用 `ShouldFallbackToClipboardInSharedMode`：仅在 UIA 未确证空选区（`ConfirmedEmptyByUia == false`）、非终端、非密码管理器、非提权窗口（UIPI）、非整行复制型 IDE（VS Code / Cursor / JetBrains / Sublime / Notepad++ / Obsidian 等），且命中自绘应用白名单（`weixin` / `wechat` / `wxwork` / `qq` / `dingtalk` / `feishu` / `lark` / `telegram` / `wps` / PDF 等）或浏览器进程时，走 ≤80ms 安全 L2（复用 300ms L1 快照不重复跨进程 IPC）。
4. **只读/可写判定加固（Phase D）**：
   - 改用 `IUIAutomationElement.GetCurrentPropertyValueEx(UIA_ValueIsReadOnlyPropertyId, ignoreDefaultValue: 1)` 读取显式属性，根除无 `ValuePattern` 控件默认返回 `true` 造成的大面积误判只读。
   - `ResolveReadOnly` 融合 `range.GetAttributeValue(UIA_IsReadOnlyAttributeId)`、`range.GetEnclosingElement()` 受界祖先链（停在 `Document`/`Window`，不越界爬入浏览器外壳）、焦点控件 `ControlType` / `UIA_AriaRolePropertyId (30101)` 与经典 Win32 `Edit`/`RichEdit` 的 `ES_READONLY`（仅 `GetWindowLong`，严守 `§35` 不查 `ES_PASSWORD`、不阻断普通听写）。

### 42.5 只读解读结果浮卡阅读排版与 Fluent 覆盖式滚动条重设计（2026-12-10，与 macOS 同步）

针对实机反馈结果浮卡字体偏小发灰、228 DIP 矮高限制频出滚动条，以及 Windows 原生 `TextBox` 暴露宽白带箭头 Win32 滚动条的问题，双端同步升级结果卡为「高清晰深色阅读模式」（零触碰 `RecordingHud` 与 `HudCornerStrategyTests` 不变量、零 WPF、零未公开 `uxtheme` 依赖）：

1. **纯逻辑排版与滚动条数学模型（`UI/ReadOnlyCardLayout.cs`）**：
   - `ReadOnlyCardLayout`：三档自适应宽度（`460 / 560 / 640 DIP`，`NearCursor` 放宽至 `560 DIP`）+ 按目标屏幕工作区高度动态计算正文上限（`52%` 屏高、夹逼 `280–560 DIP` 且受极端矮屏安全区约束）+ `NearCursor` 高卡片智能上下翻转（复用 `HudTextLayout.ChooseCaretPlacement`，防止屏幕下半区弹出时被顶回压住原文）。
   - `FluentScrollBarMath`：独立可单测的滑块比例、最小滑块高、拖拽像素→滚动偏移与轨道点击映射纯函数。
2. **无白条 Fluent 阅读视口（`UI/FluentReadingViewport.cs` + `Support/NativeMethods.cs`）**：
   - 弃用固定紧行距且带亮色滚动条的 `TextBox`，升级为圆角深炭阅读容器（`#16171C` + 1px 柔边）内嵌 `ReadingRichTextBox`（`11pt` 柔纯白 `RGB(244,246,250)`、`PARAFORMAT2` `1.45×` 行高 + `6pt` 段距、`DetectUrls = false`），保留完整原生划选、拖选自动下滚、触控板像素滚轮、`Ctrl+C` 与 UIA 无障碍能力。
   - 利用裁剪视口偏移（`GetSystemMetricsForDpi(SM_CXVSCROLL, dpi) + S(6)`）与 `EM_SETRECT` 将 Win32 原生宽白滚动条 100% 推至可视区之外，彻底杜绝混合 DPI 露边；通过 `ContentsResized` + `GetScrollInfo(SB_VERT)` + 末字符坐标兜底实现像素级精确测高。
   - 右侧独立槽位绘制 `FluentOverlayScrollBar`：未溢出彻底隐藏；溢出时零轨道零箭头、静止态 `3px` 淡灰白胶囊、悬停/滚动平滑微扩至 `6px` 并 1.0s 后自动收细；拦截 `WM_MOUSEACTIVATE` 返回 `MA_NOACTIVATE`（拖拽不抢前台焦点），支持滑块拖动、轨道点击与滚轮转发，完整适配高对比度模式与系统动画开关。
3. **浮卡整体 Fluent 2 视觉对齐（`UI/ReadOnlyResultCardForm.cs`）**：
   - 与 `RecordingHud` 拉齐 Fluent Smoke 纵深渐变面 + 左上克制紫光径向柔光 + 修复 Win10 Region / Win11 DWM 双路径圆角描边（保持 `Opacity = 1.0` 非分层窗口直享 Win11 原生 DWM 圆角与投影）；
   - 顶部采用紫光圆徽 + 柔白标题 + 不抢焦点的圆角悬停关闭按钮，底部改用 Fluent 微立体键帽（`[Enter / Esc] 关闭` / `[Esc] 关闭`，同步清理 `Strings.en.cs` 两处冗余拼接键），并补齐 `OnDpiChanged` 多屏重排。

### 42.6 验证状态（2026-12-10 诚实口径）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| Windows `.NET 10` 交叉编译（Release / Debug / Tests，Linux 主机） | **已通过** | `dotnet build -p:EnableWindowsTargeting=true`（Release、Debug 主工程与 `VoiceTyper.Tests`）全部 **0 警告 / 0 错误** |
| Windows 非 WinForms 自动化测试（Linux 主机） | **已通过** | 含新增 `ReadOnlyCardLayoutTests`（7 项）与 `NativeLayoutTests`（`SCROLLINFO` 28B / `PARAFORMAT2` 188B ABI 校验，2 项）及 `LocalizationTests` 等定向套件 **64/64 通过**；全量 Fast 套件（排除 `Model`/`OptIn`）**579/592 通过**，13 项失败全部为预期 WinForms STA Linux 基线（`SetupFormTests` ×9、`HudCornerStrategyTests` ×2、`RecognitionHistoryFormTests` ×2），**0 项非 STA 失败** |
| Windows 原生 CI（`windows-build.yml`） | **待 CI 运行** | 推送后由 GitHub Actions Windows runner 验证全量 Fast 套件（含 STA 用例） |
| Windows x64 / arm64 真机（100%/150%/200% DPI） | **待真机实测** | 需实机核验 1/5/15/40 行长度梯度、浅/深背景对比度、无原生白滚动条露边、胶囊悬停/拖拽不抢焦点、自由划选 `Ctrl+C`、高对比度回退、NearCursor 下半区翻转与选区捕获矩阵 |

### 42.7 审查加固：三档可编辑性置信度、安全浮卡收口与双端探测收敛（2026-12-10，与 macOS 同步，`RW-D18` / `RW-D19`）

1. **三档可编辑性置信度与 `Document` 规则收窄（`Services/SelectionCaptureService.cs`）**：
   - 将 `ResolveReadOnly` 升级为三档 `EditabilityConfidence`（`Editable` / `ReadOnly` / `Uncertain`），`SelectionContext` 同步暴露 `Editability` 与 `UsesResultCard`（`Editability != Editable`）。
   - `fromDocumentContainer || focusedControlTypeId == UIA_DocumentControlTypeId` 仅对 `IsBrowserProcess(processName)` 生效，消除对 Word / WPS / Win11 记事本等 `Document` 编辑器的只读误判；其余无正向可编辑信号也无只读信号的场景（如微信 4.x 自绘应用走 L2 捕获）落入 `Uncertain`，走安全阅读浮卡（不发 `<selection_mode>readonly</selection_mode>`、允许 `allowPartialOnLength`、标题「改写结果 · 已复制」），彻底避免对只读区盲目空粘贴导致结果丢失。
2. **统一安全浮卡、`Ctrl+V` 自动关卡与关卡后 30 秒恢复**：
   - `MultiHotkeyCoordinator.ResultCardKeyFilter` 与 `HotkeyService` 在浮卡可见时监听纯 `Ctrl+V`（`VK_V` 且仅按下 Ctrl）：**放行粘贴按键（不消费）同时自动关闭浮卡**，与 `[Enter / Esc] 关闭` 零模式混淆。
   - `TextInsertionService.CopyTemporarilyToClipboard` 支持 `deferRestoreUntilDismiss` 并新增 `ScheduleDeferredClipboardRestore`，由 `VoiceTyperController.NotifyResultCardDismissed` 在关闭浮卡时启动 30 秒倒计时，避免读完长结果切窗粘贴时已超时恢复。
3. **写前 UIA 内容复核、选区信封还原与 UIA 细节收敛**：
   - 新增 `ISelectionCapturing.IsSelectionStillPresent`（50ms 预算，仅 `UiAutomation` 来源，UIA 超时/失败保守放行，明确空或文本已变时降级剪贴板并提示）。
   - `LlmRewriter.RestoreSelectionEnvelope`（共享夹具 `rewrite_cases.json` `envelope_restore_cases` 9 条用例锁定）在可编辑直替前还原原选区前导空行/缺失缩进与尾部空白/换行，并在原选区为纯 `\r\n` 风格时归一输出为 `\r\n`。
   - `UiaMtaWorker` 将 `L1UiaTransactionTimeoutMs` 压至 `80ms`（≤ L1 预算 `90ms`）并在出队时跳过已超截止时间的陈旧任务；焦点自身实现 `TextPattern` 返回空选区时，在祖先与浏览器 `Document` 均未命中后确证 `ConfirmedEmpty`；多段 UIA range 拼接经 `AppendRangePart` 插入 `\n`（防双换行）；通过 `GetClassNameW` 通用识别 `Chrome_WidgetWin_1` / `Chrome_WidgetWin_0` 自动触发 Chromium/Electron 惰性激活重试；改写器为空统一返回 `RewriteFailureReason.Auth` 对齐 macOS。
   - HUD 录音态显示选区开头 12 字摘要（纯瞬态 UI，严守零文本红线）；`selection` 日志追加 `conf=`/`basis=`，`DictationMetrics` 末尾追加 `sel_conf=`（零 `string` 枚举）。
4. **验证状态（2026-12-10 诚实口径，Linux `.NET 10` 主机）**：
   - `dotnet build`（Release / Debug 主工程与 `VoiceTyper.Tests`）全部 **0 警告 / 0 错误**；
   - 定向套件（`RewriteConfigTests` / `RewriteControllerTests` / `LlmRewriterTests` / `SelectionCaptureTests` / `MultiHotkeyTests` / `DictationMetricsTests` / `LocalizationTests` / `VocabularyTests` / `ReadOnlyCardLayoutTests`）**107/107 通过**；
   - 全量 Fast 套件（排除 `Model`/`OptIn`）**589/602 通过**，仅 13 项预期 Linux WinForms STA 基线失败（`SetupFormTests` ×9、`HudCornerStrategyTests` ×2、`RecognitionHistoryFormTests` ×2），**0 项非 STA 失败**；
   - **Windows 原生 CI（`windows-build.yml`）与 Windows x64/arm64 真机矩阵验收待执行**。

---

## 43. 设置窗口 Win11 Fluent 2 重构、高 DPI（150%–250%）适配、深色模式与服务商预设（2026-12-10，纳入 3.6.8）

针对 Windows 设置窗口在 150% / 200% / 250% 主流高分缩放屏下窗口偏大易撞 94% 上限、输入框与按钮高度断层、词汇表行高切字、缺少 Fluent 2 视觉秩序及对比 macOS 缺少服务商预设等问题，坚持**继续使用 .NET 10 + WinForms、零新增 NuGet 依赖、保留既有 7 项侧栏与跨页草稿/统一保存事务语义**的原则，一次性落地 Phase 1 + Phase 2 + 服务商预设与深色模式升级：

### 43.1 核心改动

1. **主题体系与深色模式（`Program.cs`、`Support/NativeMethods.cs`、`UI/FluentSettingsTheme.cs`）**：
   - `Program.Main` 启用 `Application.SetColorMode(SystemColorMode.System)`，使标准 WinForms 控件自动跟随 Windows 浅/深色主题；`FluentSettingsTheme` 与 `Application.IsDarkModeEnabled` 同源，提供浅色、深色（与 `RecordingHud` / `ReadOnlyResultCardForm` 视觉同源）及 `SystemInformation.HighContrast` 三套完整语义色板；
   - `NativeMethods` 增补 `DWMWA_USE_IMMERSIVE_DARK_MODE (20)`、`DWMWA_CAPTION_COLOR (35)`、`DWMWA_TEXT_COLOR (36)`，窗口句柄创建及 `WM_SETTINGCHANGE`/`WM_THEMECHANGED` 时自动融合 Win11 标题栏颜色（Win10 安全忽略）。
2. **高 DPI（150% / 200% / 250%）尺寸体系与硬伤根治（`UI/SetupForm.cs`、`UI/SettingsField.cs`、`UI/MicTestPanel.cs`、`UI/SetupForm.Vocabulary.cs`、`UI/VocabularyFromHistoryForm.cs`）**：
   - 默认客户区收敛为 `860 × 600 DIP`（最小 `680 × 460 DIP`），首次打开在 150%/200%/250% 笔记本工作区若发生压缩则经 `WindowFit.Center` 重新居中；`FluentScrollPanel` 在超宽屏下对称留白将内容列居中限宽至 `720 DIP`。
   - 基准字号升至 `9.5pt`（字段主标题 `9.5pt Bold`、辅助说明 `8.75pt`、页面标题 `16.5pt Bold`），输入框/下拉框自然高度（~27 DIP）、按钮（`30 DIP`）与侧栏导航项（`36 DIP`）高度拉齐。
   - `SettingsField` 并排编辑器垂直居中，堆叠断点由 `560 DIP` 下调至 `460 DIP`；`WrapLabel` 接管折行测高与 `SetBoundsCore`，移除旧 `StyleLabel` 往父容器挂双重闭包的布局抖动；全局开启双缓冲，并为 `FluentComboBox` / `FluentNumericUpDown` 拦截未聚焦时的 `WM_MOUSEWHEEL` 转发至外层滚动页防止误改配置。
   - 修复 `DataGridView` 在高 DPI 下的行高/表头高度（`LogicalToDeviceUnits(34)`）与状态列最小宽（`LogicalToDeviceUnits(64)`），并在 `OnDpiChanged` 同步刷新；修复 `ShowDownloadDetails()` 漏设 `AutoScaleMode.Dpi` 问题；修复 `MicTestPanel` 电平条靠硬编码 `Margin.Top = 12` 对齐导致的垂直错位；同步美化 `VocabularyFromHistoryForm` 主题与边界适配。
3. **Win11 Fluent 2 轻量自绘控件集与逐页升级（`UI/FluentSettingsControls.cs`、`UI/SettingsStack.cs`、`UI/SetupForm.Layout.cs`、`UI/SetupForm.Rewrite.cs`、`Llm/LlmProviderPreset.cs`）**：
   - 新增 `FluentNavButton`（左侧 3×16 DIP 选中蓝条 + 15×15 抗锯齿 `GraphicsPath` 纯矢量线框图标 + 核心 5 项 / 系统 2 项分组线）、`FluentButton`（5 DIP 圆角 + 键盘专用焦点环）、`FluentDisclosureButton`（矢量旋转箭头）、`FluentToggleSwitch`（继承 `CheckBox` 的 40×20 DIP 圆角药丸开关）、`FluentSlider`（精确十进制滑块 + 右侧百分比/数值读数，用于浮窗不透明度与 LLM 温度）、`FluentProgressBar`、`FluentHotkeyBadge`、`SecretInputRow`（API Key 显示/隐藏按钮）与 `SettingsFooterBar`（单行紧凑响应式底部保存栏 + 状态圆点 + 1px 顶部分割线）；
   - `SettingsStack` 增补 `IsCard` / `DrawRowDividers` 支持，绘制 8 DIP 圆角描边卡片与行间 1px 极细分割线（保持既有零多余留白不变量）；
   - 新增 `Llm/LlmProviderPreset.cs`（对齐 macOS 五家预设：OpenAI / DeepSeek / 通义千问 DashScope / 硅基流动 / Ollama 本机），接入「智能纠错」与「语音改写（独立配置）」页一键填充；「词汇」页新增 0 条词汇空状态引导与扁平现代网格样式；「外观与通用」页浮窗设为不显示时自动禁灰不透明度滑块。

### 43.2 验证状态（2026-12-10 诚实口径）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| Windows `.NET 10` 交叉编译（Release / Debug / Tests，Linux 主机） | **已通过** | `make windows-check`（Release `win-x64`）与 `VoiceTyper.Tests` 编译全部 **0 警告 / 0 错误**；`win-x64` / `win-arm64` 交叉发布结构校验通过 |
| Windows 非 WinForms 自动化测试（Linux 主机） | **已通过** | 排除 WinForms STA 基线与模型/联网用例共 **585/585 通过**，覆盖 `LocalizationTests`（零漏翻、零冗余键、占位符全一致）及新增 `UiFitAndInputTests`（150%/200%/250% 主流高分屏默认窗尺寸、`LlmProviderPreset` 5 预设、`FluentSettingsTheme` 浅/深/高对比度三色板） |
| Windows 原生 CI（`windows-build.yml`） | **待 CI 运行** | 推送后由 GitHub Actions Windows runner 执行全量 Fast 套件（含 `SetupFormTests` STA 布局与词汇表行高断言，并产出浅色 + 深色中英文预览 PNG） |
| Windows x64 / arm64 真机（100% / 150% / 200% / 250% DPI） | **待真机实测** | 需实机核验 100%/150%/200%/250% 与跨屏拖拽表现、词汇表无切字、系统浅/深色自动切换与标题栏融色、高对比度回退、滚轮经过下拉框不误改、服务商预设填充与热键录制交互 |

> **补注（2026-12-11）**：本节的 Windows 真机核验尚未系统执行；首次在 200% 缩放真机打开设置窗口即发现 `WrapLabel` 宽度被冻结、标题与说明文字截断，已修复并补回归断言，见 §45。

### 43.3 使用引导「一键三用」与 Fluent 2 主题同步（2026-12-10，与 macOS 对齐）

- **改动**：`UI/OnboardingForm.cs` 欢迎页新增与 macOS 对齐的「同一个热键，三种用法」圆角 Fluent 卡片（`OnboardingModesCard`：抗锯齿矢量图标 + 胶囊徽章 + 原生 `Label` 折行测高），同时将整个四步引导窗接入 `FluentSettingsTheme` 浅/深/高对比度三色板、`ApplyTitleBar`、`FluentButton`、`FluentProgressBar`、顶部 4 枚步骤进度点、可滚动内容区与 `WindowFit` 高 DPI 适配（默认逻辑客户区 `660×540`，保留全部既有步骤逻辑与后台下载进度提示；未提升 `OnboardingRecord.CurrentFlowVersion`）。同步更新 `Strings.en.cs` 并在 `UiFitAndInputTests` 新增 `OnboardingWindowDefaultSize_FitsMainstreamHighDpiScreens`。
- **验证口径（Linux `.NET 10` 主机）**：`make windows-check`（Release `win-x64`）与测试工程构建均为 **0 警告 / 0 错误**；`LocalizationTests`、`OnboardingModelTests`、`UiFitAndInputTests` **35/35 全部通过**。**Windows 原生 CI 与 Windows 真机（100%/150%/200% DPI、浅/深/高对比度、中英文四步观感）待实测验收**。

---

## 44. 3.6.8「听写 · 改写 · 回复」模式分流、结果去向与全仓术语统一（2026-12-10，与 macOS 同步）

权威规格已合流至 [`dev-docs/specs/005-assist-mode/design.md`](../dev-docs/specs/005-assist-mode/design.md)（`AS-1`–`AS-8`、`AS-D1`–`AS-D29`、`INV-1`–`INV-6`）。版本号保持 **3.6.8**。

### 44.1 关键实现（与 macOS 对等）

1. **命名与文件收口**：`RewriteConfig.cs` / `LlmRewriter.cs` / `SetupForm.Rewrite.cs` / `ReadOnlyResultCardForm.cs` / `ReadOnlyCardLayout.cs` / `Resources/rewrite.md` 统一收口为 `AssistConfig.cs` / `LlmAssistant.cs` / `SetupForm.Assist.cs` / `ResultCardForm.cs` / `ResultCardLayout.cs` / `Resources/assist.md`，同步更新 `.csproj` 链接至 `assist_cases.json`。
2. **四态 `config.yaml` 迁移与 DPAPI 独立密钥槽懒迁移**：`ConfigStore.LoadOrCreate` 精确处理四态（新装默认 `assist.llm.stream = true`，旧 `rewrite:` 保留原 `stream` 与 `allow_without_selection → generate_without_selection` 并原子回写）；`SecretStore.LoadApiKeyResult(SecretSlot.LlmAssist)` 内聚实现 `rewrite_llm_api_key.dat`（旧 Entropy）→ `assist_llm_api_key.dat`（新 Entropy `com.voicetyper.app.assist_llm_api_key`）的写入回读确认后删旧槽逻辑，保存或清除时同步清旧槽。
3. **`<mode>` 协议、流式前缀触发与 `ResultDisposition.Decide`**：双端逐字节同步 `assist.md` 与 16 组 Few-Shot；新增 `AssistModeParser`、`AssistStreamParser`、`AssistModeFallback.Infer` 与 `ResultDisposition.Decide`；移除 `SelectionContext.UsesResultCard`。选区截断（`finish_reason == "length"`）降级结果卡片并照常暂存剪贴板 30 秒（末尾附 `\n\n（输出过长，内容不完整）`）；生成截断严守 `INV-2` 失败。
4. **Fluent HUD、结果卡片、设置页、引导页与正交历史**：
   - `RecordingHud`：`Preparing` 态改 `麦克风启动中…` / `麦克风启动中… · 只读`（清除「改写/解读」模式名），录音态 `已选「…」N 字`（只读追加 `· 只读`），等待期 `处理中…` 收到 `AssistModeResolved` 后实时切 `改写中…` / `回复中…`，原地替换成功带右侧键帽 `[Ctrl+Z] 撤销`（严守 `_useDwmRoundCorners` 与 Region 圆角互斥不变量）。
   - `ResultCardForm`：接收 `ResultCardPresentation`，按 `DispositionPlan` 展示 4 种标题与 1–2 组键帽（`[Ctrl+V] 粘贴 · [Esc] 关闭` / `[Ctrl+V] 替换原文 · [Esc] 关闭` / `[Enter / Esc] 关闭`）；外部打字仅降级 `EnterOrEscClose`。
   - `SetupForm.Assist.cs` / `TrayController.cs` / `OnboardingForm.cs`：全面更新为「改写与回复」与「一键三用：听写 · 改写 · 回复」（`OnboardingModeIcon.Reply` 气泡矢量图标 + `OnboardingModeTone.Reply`）；设置页「测试」通过 `Task.WhenAll` 并行发送改写 + 回复双样例；`RecognitionHistory` 拆分为正交 `ResultSource` × `ResultKind` 并同步更新 `RecognitionHistoryForm`。
   - `DictationMetrics` 升级 `intent=selection`、`as_source`、`as_fail`、`as_mode`、`as_disp`、`as_disp_by` 并移除 `sel_ro`；卡片关闭时独立输出一行零文本 `result_card_dismissed` 事件。

### 44.2 验证状态（2026-12-10 诚实口径）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| Windows `.NET 10` Release 编译（`make windows-check`，Linux 主机） | **已通过** | `VoiceTyper.csproj` Release `win-x64` 构建 **0 警告 / 0 错误** |
| Windows 纯逻辑 xUnit 测试（Linux 主机，去 `Microsoft.WindowsDesktop.App`） | **已通过（228/228）** | 覆盖 `AssistConfigTests`（`assist_cases.json` 全部 9 组 136 条共享用例）、`LlmAssistantTests`、`AssistControllerTests`（全部 21 条路径）、`LocalizationTests`（零漏翻、零冗余键、占位符全一致）、`DictationMetricsTests`（反射零 string 约束 + `result_card_dismissed`）、`ConfigStoreTests`（四态迁移）、`ConfigParityTests`、`SecretStoreTests`（`MigrateSecretCore`）、`MultiHotkeyTests`、`ResultCardLayoutTests`、`RecognitionHistoryTests`、`VoiceTyperControllerTests`、`SelectionCaptureTests`、`OnboardingModelTests` |
| Windows 原生 CI（`windows-build.yml`） | **待 CI 运行** | 推送后由 Windows runner 执行全量 Fast 套件（含 WinForms STA `SetupFormTests`、`RecognitionHistoryFormTests`、`HudCornerStrategyTests` 及设置页浅/深色中英文预览） |
| Windows x64 / arm64 真机验收 | **待真机实测** | 按 [`dev-docs/specs/archive/005-assist-mode/modes-spec-3.6.8.md §12.2`](../dev-docs/specs/archive/005-assist-mode/modes-spec-3.6.8.md#122-手工验证真机双端) 12 项清单核验原地替换 + `[Ctrl+Z] 撤销`、可编辑提问出卡片、只读翻译双键帽不拦回车、微信粘贴关窗与 `result_card_dismissed reason=paste`、默认流式状态切换、DPAPI 旧密钥槽懒迁移及高 DPI 观感 |

---

## 46. 设置窗口数字框输入防抢跑重置与打开延迟优化（2026-12-11，纳入 3.6.9）

### 46.1 数字框输入中途被重置修复

- **根因**：`SetupForm.WireDraftEvents` 对控件树递归挂接脏检查事件时，命中 `NumericUpDown` 后未停止递归，误对其内部子控件 `UpDownEdit : TextBox` 挂接了 `TextChanged => RefreshDirtyState()`。用户刚键入首字符（例如准备输入 `4096` 先敲下 `"4"`）或清空文本时，`RefreshDirtyState()` 调用 `BuildDraft()` 读取 `NumericUpDown.Value`，触发 WinForms `ValidateEditText()` 立即把 `"4"` 夹逼到 `Minimum`（如 `128`）并覆写回文本框。
- **修复**：
  - `UI/FluentSettingsControls.cs` 新增纯逻辑 `NumericEditHelper.ParseUncommitted` 与 `FluentNumericUpDown.UncommittedValue` / `EditedTextChanged`：`UserEdit == true` 期间只基于当前 `Text` 解析草稿预览值（不调用 `base.Value` / `ValidateEditText()`，绝不改写文本框）；
  - `UI/SetupForm.Layout.cs` 与 `UI/SetupForm.Assist.cs`：`WireDraftEvents` 对 `FluentNumericUpDown` / `NumericUpDown` 使用 `continue;` 阻断递归，`RefreshDirtyState()` 调用 `BuildDraft(commitEdits: false)`，在保持「未失焦即可点保存并应用」体验的同时彻底消除编辑中途重置；`HandleSaveAll()` 与测试按钮仍走 `BuildDraft(commitEdits: true)` 正常提交并夹逼上下限。

### 46.2 设置窗口打开延迟优化（含 U-05 落地）

- **根因**：
  1. 每次打开设置窗口，`PresentSetupForced()` 在 `Present()` 之前同步调用 `LoadEditableContent()` → `RefreshMicChoices()` → `AudioDeviceCatalog.ListCaptureDevices()`，在 STA UI 线程上跨套间 COM 枚举 WASAPI 端点并对每个设备扫描 4 次 `PropertyStore`（而下拉框仅需 `Id` 与 `Name`）；同时托盘右键 `_menu.Opening` 每次同步读取 2 个 DPAPI 密钥槽；
  2. 首次打开构造 `SetupForm` 时仅对顶层 `Form` 调用了 `SuspendLayout()`，未暂停多层嵌套 `SettingsStack : TableLayoutPanel`，180+ 次 `Add()` 引发 O(N²) 向上冒泡布局，叠加 `WrapLabel` / `SettingsField` 无缓存重复调用 GDI `TextRenderer.MeasureText`；
  3. `LoadEditableContent()` 未暂停布局且连续触发多次 `SyncVisibility()`、`Present()` 在首次 `Show()`（`OnLoad` 已完成 DPI 度量与工作区适配）后立刻重复调用 `ApplyDpiDependentMetrics()` + `FitToWorkingArea()`，`Show()` 后再由 `SyncSetupWindow()` 触发额外重排。
- **修复**：
  - `Services/AudioDeviceCatalog.cs` 新增轻量 `ListCaptureDeviceNames()`（仅读 `ID` 与 `FriendlyName`，跳过属性库扫描）；`UI/SetupForm.cs` 改为打开时用缓存/静态项即时填充并后台 `Task.Run` 异步刷新设备列表（带版本号防乱序与等价短路，落地 `U-05`），下拉展开同样走后台刷新；`App/AppCoordinator.cs` 缓存 `_assistConfiguredCache` 消除右键托盘菜单重复 DPAPI 解密；
  - `UI/SetupForm.Layout.cs` / `UI/SetupForm.cs` / `UI/SetupForm.Assist.cs`：构造期对全部涉及容器做配对暂停，载入与主题切换使用 `SuspendLayoutTree` / `ResumeLayoutTree`，载入期间合并显隐同步为单次执行；`ApplyDpiDependentMetrics()` 按 `DeviceDpi` 去重、`FitToWorkingArea()` 对无变化边界短路、`Present()` 跳过刚由 `OnLoad` 完成的重复适配；`PresentSetupForced()` 改为 `Show()` 前 `SyncSetupWindow(forceSetupForm: true)` 并输出零文本分段耗时日志（`ctor` / `load` / `show` / `total` ms）；
  - `UI/FluentSettingsControls.cs`（`WrapLabel`）与 `UI/SettingsField.cs` 增加按 `(Text, Font, Width, DeviceDpi)` 键控的文本测量缓存（严守 DESIGN §45 不回写 `MaximumSize` 约束）。

### 46.3 验证状态（2026-12-11 诚实口径）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| Windows `.NET 10` Release / Debug 交叉编译（Linux 主机） | **已通过** | `make windows-check` 与 `VoiceTyper.Tests.csproj` 均 **0 警告 / 0 错误** |
| Windows 非 WinForms 自动化测试（Linux 主机） | **已通过（609/609）** | 含新增 `NumericEditHelper_ParsesUncommittedInputWithoutMutatingControl`（8 组用例）与 `MicChoice_Build_PreservesOfflineSelectionAndAvoidsDuplicatePlaceholder` 及 `LocalizationTests` |
| Windows 原生 CI（`windows-build.yml`） | **待 CI 运行** | 推送后由 Windows runner 执行含新增 STA 回归用例 `SetupFormTests.NumericFields_AllowTypingMultiDigitValue_WithoutPrematureClamping` 在内的全量 Fast 套件 |
| Windows x64 / arm64 真机验收 | **待真机实测** | 需实机核验：① 在「改写与回复 → 最大输出 Token」清空输入 `4096` 不被重置且可直接点「保存并应用」；② 首次与二次打开设置窗口响应流畅，核对日志 `打开设置窗口 first=... ctor=...ms load=...ms show=...ms total=...ms`；③ 麦克风下拉框异步回填正常、插拔设备后能刷新且不误触发未保存提示 |

---

## 47. 设置窗口单帧原子切换与低延迟开麦 / 15 秒热保持优化（2026-12-12，纳入 3.6.9）

针对真机反馈的两项与 macOS 体验差距最显著的痛点：① 设置窗口首次/二次打开偏慢、切页有明显延迟且肉眼可见组件逐个展开定位；② 按下热键 HUD 很快弹出但容易漏掉开头一两个字的音节，在严守**零常驻预录（不做 2D Pre-roll）**与**拒止不开麦（INV-5）**的前提下落地系统性治理：

### 47.1 设置窗口视觉与加载治理（`NativeMethods.cs`、`SetupForm.cs`、`SetupForm.Layout.cs`、`SetupForm.Assist.cs`、`FluentSettingsControls.cs`、`SettingsStack.cs`、`SettingsField.cs`、`MicTestPanel.cs`、`AppCoordinator.cs`）

1. **`WM_SETREDRAW` 原子刷帧 + 滚动条宽度二次收敛**：
   - 新增可重入 `WithRedrawFrozen(Control, Action)`（`WM_SETREDRAW = 0` → 布局切换 → `WM_SETREDRAW = 1` + `RedrawWindow(RDW_ERASE | RDW_FRAME | RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW)`），覆盖 `ShowSettingsPage`（先隐旧页再显新页、点击当前页短路）、`OnLoad` 首显、`AddDisclosure` 折叠展开以及 `SyncCorrectionVisibility` / `SyncAssistVisibility`；
   - 在重绘冻结期内若 `AutoScroll` 垂直滚动条首次出现/消失导致 `ClientSize.Width` 变化，立即补跑一次 `PerformLayout()` 完成收敛，彻底消除切页与首显时的"组件逐步展开、先宽后窄二次折行"视觉跳动。
2. **消除伪透明 `Label` 重绘风暴与双倍布局回流**：
   - `ApplyThemeRecursive` / `SettingsField.ApplyTheme` / `SettingsFooterBar.ApplyTheme` / `MicTestPanel.ApplyTheme` 全部改用与父容器一致的显式纯色 `BackColor` 替代 `Color.Transparent`，消除每绘制一个标签就重跑一次 `SettingsStack.OnPaintBackground`（圆角路径 + 分割线排序）的放大效应，并复用分割线排序 scratch 列表；
   - 修复 `FluentScrollPanel.OnLayout` 在修改 `Padding` 时未暂停布局导致的同步双倍 `base.OnLayout` 重入；为 `FluentButton` / `FluentDisclosureButton` 补齐 `(Text, Font, Kind, Dpi)` 测字缓存；`SettingsFooterBar.RequestRelayout` 跳过未建句柄且不可见时的无效父容器重排。
3. **消除构造期无效布局与二次打开冗余 I/O**：
   - 构造期 `EndBuildLayoutSuspension()` 改为 `performLayout: false`，避免 96 DPI 空数据白排一遍；
   - `LoadEditableContent` 末尾不再调用 2 次 `JsonSerializer.Serialize`（推迟 `_loadedConfigJson` 序列化到用户首次修改控件触发 `RefreshDirtyState` 时）；
   - `AppCoordinator` 缓存两路 DPAPI 密钥槽与 `_configGeneration`：配置与密钥未变化时二次打开设置窗口跳过 `LoadEditableContent`（零 DPAPI、零 `DataGridView` 重建、零 JSON 序列化），仅执行轻量 `RefreshLightweightOnReopen()` 同步开机自启勾选与节流后台设备刷新，日志新增 `reload=0/1` 标记。

### 47.2 低延迟开麦、并行预激活与 15 秒连续听写热保持（`AudioCaptureService.cs`、`VoiceTyperController.cs`、`ReadyCuePlayer.cs`、`RecordingHud.cs`、`AppConfig.cs`、`ConfigStore.cs`、`AppCoordinator.cs`）

1. **措施 2B（薄封装 `AudioClient` + 20ms 低延迟共享缓冲 + 零指示灯预激活）**：
   - `AudioCaptureService` 直接封装 `NAudio.CoreAudioApi.AudioClient` + `AudioCaptureClient`（零新增依赖），共享事件模式优先申请 `20ms`（至少 2 倍 `DefaultDevicePeriod`）缓冲（失败依次回退 `0` 引擎默认与 `100ms` 兼容兜底），并由 `ThreadPriority.AboveNormal` 线程配合 `ArrayPool<byte>` 零分配拉包；
   - `PrepareInput` 与 `PrewarmForStart` 在后台 MTA 控制线程提前完成 `MMDevice` 打开与 `AudioClient` 激活 + 读取 `MixFormat`（绝不调用 `Initialize`/`Start`，零麦克风指示灯），日志补充 `warm=0/1`、`prewarm=0/1`。
2. **措施 2A（选区探测与音频预热并行）**：
   - `IAudioCapturing` 新增默认空实现的 `PrewarmForStart(AudioInputPolicy)`；启用改写与回复时，`VoiceTyperController.BeginRecording` 在执行 L1 UIA / L2 异步剪贴板选区探测的同时并发触发 `PrewarmForStart`，既把设备激活与选区探测耗时完全重叠，又保持拒止路径严格不开麦（`StartCount == 0`，严守 `INV-5`）。
3. **措施 2C（15 秒连续听写热保持，严格不做 2D 常驻预录）**：
   - 新增配置 `audio.keep_warm`（默认 `true`，设置页「听写 → 语音输入 → 连续听写快速响应」可随时关闭）：仅在**正常完成一次听写**（`Stop()`）后保持采集流 15 秒待命；待命期间采集线程直接 `GetBuffer` + `ReleaseBuffer` 丢弃硬件包，**零拷贝、不缓存任何音频样本**；15 秒内再次听写直接重置重采样链并复用活跃流（`init = 0ms`，避开 Windows 声卡 ~10 秒 D3 休眠唤醒）；
   - 取消 / 误触 / 单独修饰键组合手势作废（`StopWithoutResult()`）、15 秒到期、锁屏/睡眠（`HandleSystemInterruption`）、暂停听写、开始麦克风电平测试、设备拓扑变化或退出时均**立即彻底释放**。
4. **措施 2E（开麦轻提示音 + HUD 等待态反差强化）**：
   - 新增配置 `ui.ready_sound`（默认 `false`，设置页「听写 → 语音输入 → 麦克风就绪提示音」）与 `Services/ReadyCuePlayer.cs`（内存生成 ~48ms 汉宁窗柔和双音 WAV，经 `winmm.dll!PlaySoundW(SND_MEMORY | SND_ASYNC | SND_NODEFAULT)` 异步播放，零文件 I/O）；
   - `RecordingHud` 压暗 `Phase.Preparing` 的环境柔光（alpha `10` vs `30`）与状态文字亮度（alpha `142` vs `196`），拉大「麦克风启动中…」到「录音中」的视觉跃迁感（严守 DWM / Region 圆角互斥不变量）。

### 47.3 验证状态（2026-12-12 诚实口径）

| 维度 | 状态 | 说明 |
| --- | --- | --- |
| Windows `.NET 10` Release / Debug 交叉编译（Linux 主机） | **已通过** | `make windows-check`（Release `win-x64`）与 `VoiceTyper.Tests.csproj`（Debug）均为 **0 警告 / 0 错误** |
| Windows 非 WinForms 自动化测试（Linux 主机） | **已通过（619/619）** | 含 `LocalizationTests`（零漏翻/零冗余/占位符一致）、`DictationMetricsTests`（反射零 string）、`ConfigParityTests`（`audio.keep_warm` / `ui.ready_sound` 序列化与老配置默认）、`MicTestAndDownloadStatsTests`（`ReadyCuePlayer.BuildCueWav` 头与包络）、`VoiceTyperControllerTests`（空闲锁屏/测试/停止立即释放热保持流）与 `AssistControllerTests`（`Path22` 选区探测并行预热且拒止不开麦） |
| Windows 原生 CI（`windows-build.yml`） | **待 CI 运行** | 推送后由 Windows runner 执行含新增 STA 用例 `SetupFormTests.AudioQuickWarmAndReadySound_LoadDraftSaveDiscard_AndLabelsAreOpaque` 在内的全量 Fast 套件 |
| Windows x64 / arm64 真机验收 | **待真机实测** | 需真机核验：① 打开设置窗与在 7 个侧栏页间快速切换、展开折叠区无逐控件展开跳动，核对日志 `打开设置窗口 first=... reload=... total=...ms`；② 连续听写（间隔 < 15s）核对 `录音启动: ... warm=1 ... init=0ms` 与开头字完整度，以及停止 15 秒后 / 按右 Ctrl+C 后 / 锁屏后任务栏麦克风图标按预期消失；③ 开启「麦克风就绪提示音」核验开麦瞬间轻提示音与关闭后静音 |






