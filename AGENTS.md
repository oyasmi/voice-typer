# VoiceTyper - Agent Instructions

## 项目定位

VoiceTyper 的主体是**前后端一体的本地桌面应用**：识别引擎直接运行在应用进程内，不依赖独立
服务端，也不经过网络传输音频。

- `macos/`：macOS 主力实现，Swift 6 + AppKit/SwiftUI + ONNX Runtime（C API），仅支持 Apple Silicon（macOS 14+）。
- `windows/`：Windows 主力实现，.NET 10 + WinForms + ONNX Runtime（框架依赖 `.NET 10 Desktop Runtime`），支持 x64/arm64（Windows 10 1809+ / 11）。
- `client-server/`：旧客户端—服务端架构，保留用于 Linux、Intel Mac、远程部署与共享服务端场景。修改该目录时还必须遵守 `client-server/AGENTS.md`。
- `design/`：应用图标源稿与归档（正式采用 Candidate 02「语落成章」V2）。

Linux 一体化版本尚未实现。不要把 `client-server/client_linux/` 描述成新的本地一体化实现。

## 核心架构约定

### 录音、状态机与实时预览

- 客户端录音统一为 **16kHz、float32、单声道 PCM**。
- 主流程为 `Idle → Recording → Recognizing → Inserting`（Windows 在后台打开麦克风时有前置 `Preparing` 展示态）；短于 300ms 的录音直接丢弃。
- 双端本地 ASR 会话保持相同语义：录音中返回可回溯修正的完整预览，松开热键后由 `finalize()` 对完整音频做终稿识别；均已落地 50ms 子窗语音检测、停口 200ms 补刷、句间 400ms 零推理固化、前导静音裁剪、9s 兜底滚窗，以及松键/取消时中止在飞预览推理。

### 模型、ONNX Runtime 与文本管线

- 默认且唯一内置模型是 **SenseVoice-Small**（ONNX int8），自带标点与 ITN；不要额外叠加标点模型。`dev-docs/research/fun-asr-nano-evaluation.md` 已记录暂缓引入 Fun-ASR-Nano 的决定，不要擅自新增可选模型或下载入口。
- 双端统一钉死 **ONNX Runtime 1.24.2**（同源微软官方 NuGet：macOS 由 `macos/scripts/fetch_onnxruntime.sh` 拉取并校验 SHA-256 到 `macos/Vendor/onnxruntime/`；Windows 引用 `Microsoft.ML.OnnxRuntime`），以消除不同 ORT 版本导致的 argmax 翻转差异。升级 ORT 须双端同步并附金标准复测。
- 模型文件、`macos/Vendor/onnxruntime/` 与构建产物不得提交；模型由首次启动下载器获取并校验固定 SHA-256。
- 端到端识别与后处理分层：
  `FbankFrontend → LFR/CMVN → ORT → CTC 解码（无词汇贪心 / 有词汇热词偏置前缀束搜索）→ TextPostprocessor → VocabularyReplacer → [可选 LLM 校对] → OutputFormatter（中英文自动加空格）`。
  不要为了中英文空格或词汇替换修改 `TextPostprocessor`，以免破坏识别金标准契约。

### 插入、隐私与智能校对

- 文本插入：macOS 优先辅助功能写入（网页内容区 `AXWebArea` 跳过 AX 直走粘贴兜底），不可用时退回剪贴板 + 模拟粘贴；Windows 使用剪贴板 + `SendInput` 模拟粘贴。必须尽可能恢复用户原剪贴板，明确处理权限/提权失败，并保留结果到内存历史供找回。
- 密码框保护：macOS 自动跳过安全输入/密码框；Windows 已明确回滚输入框类型检测（`windows/DESIGN.md` §35），不要重提。
- LLM 校对与改写与回复均默认关闭，绝不发送音频：
  - 日常校对只发送识别文本（以及可选的自定义词汇表、低置信度局部声学备选 `<asr_hints>` 与零隐私粗粒度 `<scene>`）；API Key 存入 Keychain / DPAPI 主槽（`llm_api_key` / `llm_api_key.dat`），不得写入 YAML 或日志。
  - 改写与回复（`AS-1`–`AS-8`、`AS-D1`–`AS-D29`、`INV-1`–`INV-6`）仅在按下热键瞬间按需读取选区（绝不后台读屏），经 `OpenAIChatClient` / `OpenAiChatClient` + `LLMAssistant` / `LlmAssistant` 执行，跳过日常校对 LLM、`<asr_hints>`、个人词汇表外发与 `OutputFormatter`；模型首行标注 `<mode>rewrite</mode>` 或 `<mode>reply</mode>`（缺失时本地保守兜底），并由 `ResultDisposition.decide` 结合三档 `EditabilityConfidence`（`editable` / `readOnly` / `uncertain`）决定结果去向（`INV-6` 硬上限）——仅可编辑的改写经 `restoreSelectionEnvelope` 原地替换并支持一步撤销，其余场景及所有回复均走结果卡片 + 关卡后 30s 剪贴板自动恢复（`⌘V` / `Ctrl+V` 粘贴同步自动关卡）；独立模型配置使用独立密钥槽（`assist_llm_api_key` / `assist_llm_api_key.dat`，向前迁移旧槽）。
- 修改提示词时须同步评估对应文件：
  - 日常校对：`macos/Resources/correction.md`、`windows/Resources/correction.md` 与 `client-server/server/voice_typer_server/prompts/correction.md`；
  - 改写与回复及无选区生成：`macos/Resources/assist.md` 与 `windows/Resources/assist.md`、`macos/Resources/generate.md` 与 `windows/Resources/generate.md`（双端逐字节一致）。
- **日志零文本红线**：常规日志（OSLog / `app.log`）、`DictationMetrics` 与 `result_card_dismissed` 严禁记录 API Key、完整敏感配置、自定义词汇、用户选中文本、识别文本或改写/回复结果；用户显式开启的本机校对诊断记录（`llm.trace_log`，默认关闭）仅独立落盘到临时目录或自定义路径，绝不记录改写/回复文本，绝不混入常规日志或上传。

### 跨平台同步与共享夹具

Windows 的识别、热词、声学备选与文本格式化管线是 macOS Swift 实现的 C# 对应版本。凡修改以下模块或契约，**必须同步评估两个平台**：

- fbank、LFR/CMVN、CTC 解码与热词前缀束搜索、`<asr_hints>` 提取、文本后处理、词汇替换、中英文空格格式化、模型输入输出契约，以及改写与回复管线（路由真值表、三档配置解析、三档 `EditabilityConfidence`、`<mode>` 与 `<editability>` XML 协议、流式前缀解析、本地兜底、`ResultDisposition.decide`、安全熔断、`restoreSelectionEnvelope`）。
- 两端共用 `macos/Tests/VoiceTyperTests/Fixtures/`（Windows 测试工程以 `Link` 直接引用）：
  - 数值金标准：`fbank_*`、`lfrcmvn_reference.f32`、`speech_zh_en_mixed.wav`
  - 共享规则用例：`text_format_cases.json`、`vocabulary_cases.json`、`ctc_hotword_cases.json`、`asr_hints_cases.json`、`assist_cases.json`
- 规则变更先更新对应规格文档；既有用例的期望值不得擅自删改，新增用例须在两平台同时通过。

## 常用命令与发布

### 根 Makefile（统一入口）

仓库根目录 `Makefile` 只做转发，实际逻辑仍在各平台脚本里（新增或修改平台构建命令时同步更新）：

```bash
make                  # 按本机系统构建；无法识别（含 Linux）时按 macos 处理
make test             # 运行本机平台测试
make clean            # 清理双端构建产物
make help             # 列出全部目标

make macos            # = macos/build_xcode.sh（自动拉取 ORT）
make macos-project    # = ruby macos/scripts/generate_xcodeproj.rb（增删移 Swift 文件后必跑）
make macos-test       # 拉取 ORT 后运行 macOS 单元测试
make macos-model      # 预置语音模型（供金标准测试或跳过首启下载）

make windows          # Windows 上运行 build.bat；其他系统交叉发布到 windows/dist-cross/
                      # 可传 WINDOWS_RID=win-x64 或 win-arm64 只发布单个架构
make windows-check    # 仅编译检查（非 Windows 上自动开启 EnableWindowsTargeting）
make windows-test     # 运行 Windows 单元测试（仅限 Windows；非 Windows 变通法见 windows/DEVELOPMENT.md）
```

### macOS

```bash
cd macos
./scripts/fetch_onnxruntime.sh       # 首次或清理后必须先拉取 ORT 1.24.2（build_xcode.sh / make macos-test 会自动执行）
ruby scripts/generate_xcodeproj.rb   # 新增、删除或移动 Swift 文件后必须执行
./build_xcode.sh
xcodebuild -project VoiceTyper.xcodeproj -scheme VoiceTyper \
  -destination 'platform=macOS' test
```

需要真实模型的测试在模型缺失时自动跳过；`VOICETYPER_REQUIRE_MODEL=1` 时缺模型记为失败。热词离线评估（`HotwordEvaluationTests`）不随该变量强制运行。用法见 `macos/DEVELOPMENT.md`。

### Windows

```bat
cd windows
dotnet restore
dotnet run
dotnet test
build.bat
```

在 macOS / Linux 上可通过 `make windows-check` / `make windows` 做交叉编译与产物结构校验，并参考 `windows/DEVELOPMENT.md` 运行非 WinForms 纯逻辑测试。Windows 已接入 GitHub Actions 自动编译与测试，但**尚未完成系统性的整体真机验收**（尤其是近期 3.6.x 改动、arm64 与多 DPI 场景）。

### CI、版本号与发版

- `.github/workflows/release.yml`：推送 `v*` 标签或手动触发时，强制校验 **macOS `MARKETING_VERSION` 与 Windows `<Version>` 完全一致**，并在原生 Apple Silicon macOS 与 Windows runner 上先跑不含模型的测试，再下载固定 SHA-256 的 SenseVoice 并强制模型用例不得跳过，然后打包、生成 `SHA256SUMS.txt` 并发布 GitHub Release。
- `.github/workflows/windows-build.yml`：Windows Fast 套件（排除 `Category=Model` 与 `Category=OptIn`）在 push `master` 与 pull_request 上按路径运行（`windows/**`、共享夹具、本工作流），也可 `workflow_dispatch`。不监听标签。设置页预览仍在这条 Fast 任务里。
- 升级版本号时必须双端同步修改并重跑工程生成：
  - macOS：`macos/scripts/generate_xcodeproj.rb`（两处 `MARKETING_VERSION`）→ 重新生成 `macos/VoiceTyper.xcodeproj/project.pbxproj`
  - Windows：`windows/VoiceTyper.csproj`（`<Version>` / `<AssemblyVersion>` / `<FileVersion>`）、`windows/app.manifest`、`windows/build.bat`、`windows/installer/VoiceTyper.iss`
  - 同步更新 `macos/CHANGELOG.md`、`windows/CHANGELOG.md` 与两端 `DESIGN.md`。

## 修改要求

- **语言**：代码注释、用户文档与开发文档使用中文；标识符遵循各语言惯例。
- **Swift**：工程启用 **Swift 6 严格并发**；UI 更新必须在主线程（`@MainActor`）；ASR 推理继续通过串行队列（`asrQueue`）执行；禁止对 `NSVisualEffectView` 做 transform。
- **C#**：开启 `nullable`；异步 API 接受并传播 `CancellationToken`；UI 更新必须回到 WinForms UI 线程（`UiDispatcher`）；严守 Windows HUD 圆角互斥不变量（半透明分层窗口走 Region 并禁用 DWM 圆角，不透明走 Win11 DWM 圆角，不引入 `UpdateLayeredWindow`）。
- **Python**：用于 `client-server/` 与离线评估/夹具脚本，使用 4 空格、类型提示、`snake_case` 函数/变量和 `PascalCase` 类。
- **双语本地化**：双端均支持中英双语；增改用户可见文案时同步更新 `macos/Sources/VoiceTyper/Support/Localization/Strings+en.swift` 或 `windows/Support/Localization/Strings.en.cs`，确保键数与占位符一致并通过 `LocalizationTests`。
- **异常与日志**：不静默吞掉异常；沿用平台现有日志设施并严格遵守上述日志零文本红线。
- **测试与验证口径**：
  - 优先补充或更新自动化测试；涉及热键、权限、麦克风、剪贴板、HUD 观感/多 DPI 与真实推理的改动，必须给出手工验证步骤。
  - 交付结论必须严格区分**代码审查/静态检查、交叉编译、自动化测试、CI 与真机实测**，不得把估算或交叉环境结果写成真机已验证。
- **改动前先查历史约束**：改 Windows 代码前先核对 `dev-docs/reviews/windows-review-history.md` 中的遗留项与已否决方案；改 macOS 代码前核对 `macos/DESIGN.md` §11.1（已知不修限制）与 §12（决策记录），避免重复提案。
- **同步文档**：修改目录结构、命令、配置字段、平台支持范围或发布方式时，同步更新根 `README.md` / `README.en.md`、对应平台 `README.md` / `docs/` / `DEVELOPMENT.md` 与 `DESIGN.md`；修改跨平台用户可见功能时，须同步更新 `macos/docs/` 与 `windows/docs/`。

## 开发文档与 Spec 工作流规则

### 文档权威优先级

遇到描述冲突时，按以下顺序裁决：

1. **当前源码与自动化测试**（含 `macos/Tests/VoiceTyperTests/Fixtures/` 金标准与共享规则用例）
2. **现行权威 Spec（`dev-docs/specs/`）与用户文档（`README.md`、`macos/docs/`、`windows/docs/`）**
3. **平台架构总账（`macos/DESIGN.md`、`windows/DESIGN.md`）**
4. **历史归档（`dev-docs/specs/archive/`）与评审记录（`dev-docs/reviews/`）**

### Spec 编写与生命周期（`dev-docs/specs/`）

- **何时新建 Spec**：凡涉及双端同步功能、新增用户可见交互、修改配置 schema / Prompt 协议 / 共享夹具，或重大架构取舍，开发前在 `dev-docs/specs/NNN-kebab-slug/` 新建目录（三位递增编号，按时间顺序自 `006` 起递增，编号永不复用）。日常单点 bug 修复或微小重构无需开 spec。
- **跨平台合一**：禁止按 macOS / Windows 分别新建两份独立 spec；双端共同的设计原则、数据契约与行为写在同一份 `design.md` 中，仅在存在平台差异处（权限、热键、HUD 渲染、选区探测等）分节说明。
- **标准目录构成**：
  - `design.md`（必需）：背景与目标、已定决策表、不变量红线、详细规格、双端差异、验证口径（标明 `S / C / E / V`）；
  - `plan.md`（按需）：分批实施计划与验收门禁；
  - `review.md`（按需）：设计或代码评审追踪；
  - `acceptance.md`（按需）：验收记录，或关联到 `dev-docs/verification/`；
  - 专项附加设计（按需）：如 `003-asr-hints/trace-log.md`。
- **规格先行与收口回写**：
  - 修改跨平台算法、规则或共享夹具前，先更新对应 `dev-docs/specs/NNN-slug/design.md`，再改双端代码与夹具。
  - 实施完成后，必须同步更新 `dev-docs/specs/README.md` 的状态摘要；在 `macos/DESIGN.md` / `windows/DESIGN.md` 中只回写简明实施结论、验证证据与指针，**不再把长篇设计全文复制进 `DESIGN.md`**；同步更新用户文档（`macos/docs/`、`windows/docs/`、`README.md`）与 `CHANGELOG.md`。
- **历史归档（`dev-docs/specs/archive/`）**：被新设计合流吸收或完全取代的旧 spec 与历史阶段计划，移入 `dev-docs/specs/archive/NNN-slug/` 并更新 `archive/README.md`；不直接删除、不复用编号、不把归档内容当作现行待办继续实施。

### 受众隔离与非 Spec 开发资料落位

- **用户文档红线**：`macos/docs/` 与 `windows/docs/` 严格面向终端用户，按用户任务组织（安装、热键与日常使用、自定义词汇与 AI 校对、改写与回复实战、隐私与排障）；严禁出现内部源码路径、类名、开发编号（`AS-D20`、`VOC-3`、`R8-F2` 等）或指向 `dev-docs/` 的链接。用户侧文案与术语严格以 `dev-docs/specs/005-assist-mode/design.md` §1.2 权威术语表为准。
- **非 Spec 开发资料归口**：
  - 历轮代码评审总索引、遗留项与已否决方案 → `dev-docs/reviews/`；
  - 真机验证清单与性能测量方法 → `dev-docs/verification/`；
  - 技术选型调研与专项分析（如模型选型、分发体积）→ `dev-docs/research/`。

## 文档边界

- 根 `README.md` / `README.en.md`：面向当前一体化产品与仓库入口。
- `macos/README.md`、`windows/README.md`（及 `.en.md`）：平台面向终端用户的门面与速览（安装、核心体验、快速上手与文档导航）。
- `macos/docs/`、`windows/docs/`：平台面向终端用户的专题使用手册（安装与首次上手、日常使用与热键设置、自定义词汇与智能校对/纠错、改写与回复实战、隐私说明与常见问题排障），不写实现细节，不链接 `dev-docs/`。
- `macos/DEVELOPMENT.md`、`windows/DEVELOPMENT.md`：构建、签名、测试、配置文件字段、日志字段与交叉开发说明。
- `macos/CHANGELOG.md`、`windows/CHANGELOG.md`：只记录用户能感知的变化（新增 / 改进 / 修复）；实施细节与验证步骤放 `dev-docs/` 与 `DESIGN.md`。
- `macos/DESIGN.md`、`windows/DESIGN.md`：平台架构基线、已知不修限制、决策记录与各批次简明实施回写的权威总账。
- `dev-docs/`：跨平台统一的开发者文档中心（入口 `dev-docs/README.md`）：
  - `dev-docs/specs/`（按时间编号，索引见 `dev-docs/specs/README.md`）：
    - `001-ux-r8/`（`R8-xx`，3.5.2 核心批次已实施，`R8-F1` 已由 `002-vocabulary` 取代）
    - `002-vocabulary/`（`VOC-xx`，自定义词汇与 CTC 热词偏置，3.6.0 双端实施，四档参数待真实录音校准）
    - `003-asr-hints/`（`HINT-xx` 与附加规格 `trace-log.md` `TRACE-xx`，局部声学备选与校对诊断记录，3.6.3 双端实施，待真实录音离线评测与参数微调）
    - `004-hud-redesign/`（macOS `HUD-xx` + Windows Fluent `WHUD-xx` 合并规格，桌面 HUD 视觉与动效重设计，3.6.5 双端实施，待真机观感核验）
    - `005-assist-mode/`（`AS-1`–`AS-8`、`AS-D1`–`AS-D29`、`INV-1`–`INV-6`）：「听写 · 改写 · 回复」唯一权威规格（含 `design.md`、`plan.md`、`review.md`；新增文案与命名须查 `design.md` §1.2 权威术语表）
    - `archive/`：历史规格与早期计划归档（如 `archive/005-assist-mode/modes-spec-3.6.8.md`、`plan-phase1-3.md`）
  - `dev-docs/reviews/`：历轮评审索引、WR/VW/WT/W5 等编号反查、未完成遗留项与已否决方案（`windows-review-history.md`）
  - `dev-docs/verification/`：真机验证清单与性能测量方法（`windows.md` 及双端验收索引）
  - `dev-docs/research/`：技术选型调研与专项分析（`fun-asr-nano-evaluation.md`、`windows-packaging.md`）
- `client-server/README.md` 与 `client-server/PROTOCOL.md`：只描述旧客户端—服务端架构；协议文件不约束 `macos/` 或 `windows/` 的进程内接口。
