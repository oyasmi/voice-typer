# VoiceTyper Windows 开发说明

[← Windows 使用说明](README.md) · [架构设计](DESIGN.md) · [变更记录](CHANGELOG.md) ·
[评审历史](../dev-docs/reviews/windows-review-history.md) · [真机验证清单](../dev-docs/verification/windows.md) · [分发体积](../dev-docs/research/windows-packaging.md)

面向要自行编译、调试或参与开发的人。改代码前请先核对 [`dev-docs/reviews/windows-review-history.md`](../dev-docs/reviews/windows-review-history.md)
里的遗留项与已否决方案，避免重复提案。

## 架构概览

模块所有权与完整线程表见 [DESIGN.md](DESIGN.md#1-当前架构目录与线程模型)。

```
AppCoordinator（装配与显示状态；就绪判定 ReadinessPolicy、下载编排 ModelDownloadOrchestrator）
VoiceTyperController（状态机，Idle→Recording→Recognizing→Inserting；支持 Dictate / Selection / Generate 三意图）
  ├── HotkeyService（单 HookThread + MultiHotkeyCoordinator 双槽位） / AudioCaptureService
  ├── SelectionCaptureService（原生 COM CUIAutomation8 L1 + 条件/专属安全 L2 Ctrl+C，三档可编辑性置信度）
  ├── TextInsertionService（SendInput 粘贴 / ReplaceSelection 一步撤销 / 30s 剪贴板暂存恢复）
  ├── ResultCardForm（Fluent 2 深色结果卡片 + FluentReadingViewport：回复、只读/无法确认选区及截断降级）
  ├── Llm/：OpenAiChatClient（共享 HTTP/SSE）← LlmCorrector（日常纠错）/ LlmAssistant（改写与回复/生成）
  │     （上述系统依赖均经 IHotkeyListening / IAudioCapturing / ISelectionCapturing / ITextInserting 注入单测）
  └── LocalAsrSession
         └── AsrService（AsrPump 专用串行线程）
                └── SenseVoiceEngine
                       ├── FbankFrontend（SIMD 向量化 512 点 radix-2 FFT，Kaldi 兼容 fbank）
                       ├── LfrCmvn
                       ├── InferenceSession（Microsoft.ML.OnnxRuntime 1.24.2，CPU EP）
                       ├── CtcDecoder（无词汇时，贪心）
                       ├── Hotword/：HotwordCompiler + ContextGraph + CtcPrefixBeamSearch（有词汇时，热词偏置束搜索）
                       └── TextPostprocessor
VocabularyReplacer（词汇替换层，LocalAsrSession 与 OutputFormatter 各调用一次）
```

识别管线从 [`macos/`](../macos/) 的 Swift 实现直译而来。两个平台共用
`macos/Tests/VoiceTyperTests/Fixtures/` 下的金标准夹具；修改 fbank、LFR/CMVN、CTC 解码或文本后处理时
必须同步评估两个平台。所有终止路径（完成 / 出错 / Esc / 短录音 / 组合手势作废 / 停止）只走一个幂等的
`Finish()`。

## 构建

前置条件：[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)；打安装包另需
[Inno Setup](https://jrsoftware.org/isdl.php)（`ISCC.exe` 在 PATH 中）。

```bat
cd windows
dotnet run          :: 开发调试
build.bat           :: 构建全部发布产物到 dist\
```

也可在仓库根目录用 `make windows`（Windows 上直接 `make` 即可）：它以非交互方式调用 `build.bat`，需要 GNU
make 与 Git Bash/MSYS2。`make windows-check`、`make windows-test`、`make clean-windows` 分别对应编译检查、
测试与清理。在 macOS/Linux 上 `make windows` 改为交叉发布到 `dist-cross/`，见下文「在 macOS / Linux 上开发」。

```
VoiceTyper-<版本>-win-x64-setup.exe       安装包（per-user，不弹 UAC）
VoiceTyper-<版本>-win-x64-portable.zip     便携版
VoiceTyper-<版本>-win-arm64-setup.exe
VoiceTyper-<版本>-win-arm64-portable.zip
```

- 未安装 Inno Setup 时只产出便携版。
- 依赖系统框架的目录式发布（`--self-contained false`），启用 ReadyToRun、不做 IL 裁剪；
  `scripts/verify_publish.ps1` 检查必需文件，并拒绝含 .NET 运行时、模型或测试程序集的产物。体积记录见
  [`dev-docs/research/windows-packaging.md`](../dev-docs/research/windows-packaging.md)。
- 模型不随包分发。离线预置：`powershell -ExecutionPolicy Bypass -File scripts\fetch_model.ps1`。
- 改版本号：`VoiceTyper.csproj` 的 `<Version>` / `<AssemblyVersion>` / `<FileVersion>`、`app.manifest`，
  并同步 `build.bat` 与 `installer/VoiceTyper.iss` 的版本回退值。
- 自动发布：推送与两端版本号一致的 `v*` 标签（如 `v3.6.5`），或在 GitHub Actions 手动触发
  [`.github/workflows/release.yml`](../.github/workflows/release.yml)。Windows runner 先跑 Fast 套件
  （`--filter "Category!=Model&Category!=OptIn"`），再执行 `scripts/fetch_model.ps1`，并以
  `VOICETYPER_REQUIRE_MODEL=1` 跑 `--filter "Category=Model"`。通过后调用 `build.bat nopause` 打出
  `x64` / `arm64` 安装包与便携版，连同 macOS 产物一起发布到 GitHub Release。
- 日常门禁：[`.github/workflows/windows-build.yml`](../.github/workflows/windows-build.yml) 在 push `master`
  与 pull_request（仅 `windows/**`、共享夹具与该工作流本身）上跑同一套 Fast 测试，并保留设置页预览产物。
  不在打标签时重复跑；真实模型只在发版工作流里强制。

### 签名（可选）

不设置环境变量时产物不签名。先把证书导入本机证书存储，再：

```bat
set VOICETYPER_SIGN_THUMBPRINT=<证书 SHA1 指纹>
set VOICETYPER_TIMESTAMP_URL=http://timestamp.digicert.com
build.bat
```

`build.bat` 会用 `signtool.exe` 依次签 `dist\<rid>\VoiceTyper.exe` 与安装包。

### 在 macOS / Linux 上开发

.NET SDK 可交叉编译 Windows 目标，能验证「能否编译、产物结构是否正确」和大部分纯逻辑：

```bash
make windows-check                    # 在仓库根目录：交叉编译
make windows                          # 交叉发布 x64 + arm64 到 windows/dist-cross/（只验证结构，不能运行）
make windows WINDOWS_RID=win-arm64    # 只交叉发布一个架构

cd windows

# 在非 Windows 主机跑测试：不带 RID 构建，再删掉运行时配置里的 WindowsDesktop 框架依赖
dotnet build Tests/VoiceTyper.Tests/VoiceTyper.Tests.csproj -c Debug \
  -p:SelfContained=false -p:EnableWindowsTargeting=true -p:RuntimeIdentifier=
#   编辑 Tests/VoiceTyper.Tests/bin/Debug/net10.0-windows/VoiceTyper.Tests.runtimeconfig.json，
#   删除 frameworks 里的 Microsoft.WindowsDesktop.App
dotnet test Tests/VoiceTyper.Tests/bin/Debug/net10.0-windows/VoiceTyper.Tests.dll
```

需要 WinForms STA 线程的少数用例在非 Windows 主机上必然失败，属已知基线。低级键盘钩子、`SendInput`、
剪贴板、WASAPI 采集、窗体绘制与 DPI **只能在真机验证**，不得根据交叉环境的结果下结论，清单见
[`dev-docs/verification/windows.md`](../dev-docs/verification/windows.md)。

## 测试

正常结束的补录为控制器构造参数 `releaseTailCapture=150ms`；测试默认传零以保持确定性，补录专项测试显式开启。
`release_to_done` 包含补录与粘贴等待。输入框类型检测的回滚与真机验收见 [DESIGN.md](DESIGN.md#3-已知限制与红线不变量)。

```bat
cd windows
dotnet test
```

- 绝大多数用例是纯逻辑测试，不需要模型、麦克风或网络。夹具已入库，缺失直接失败。
- 模型层打了 `Category=Model`：`EndToEndRecognitionTests`、`StreamingRecognitionTests`、
  `FbankParityTests.LfrCmvn_MatchesPythonReference`、`HotwordDecodingTests.IrrelevantVocabularyKeepsOutputIdentical`。
  无模型时跳过；`VOICETYPER_REQUIRE_MODEL=1` 时记为失败。Fast 过滤：
  `dotnet test --filter "Category!=Model&Category!=OptIn"`。模型过滤：`--filter "Category=Model"`。
  `ModelDownloaderTests.RealNetwork_AllPinnedFilesDownloadAndVerify` 是 `Category=OptIn`，只在
  `VOICETYPER_VERIFY_DOWNLOAD=1` 时联网，不进入 Fast 或发版模型任务。
- `StreamingRecognitionTests` 把共享 wav 按 200ms 送进真实 `LocalAsrSession`，并经假热键 / 假采集 / 假插入走到控制器。
  终稿对照同一引擎的整段贪心加词汇替换，不打开麦克风、不注册热键、不碰剪贴板。
- `SetupFormTests.WrapLabels_ShowFullText_OnEveryPageAndWindowWidth`：中英文 × 宽窄两种窗宽 × 展开全部折叠区，
  逐个断言设置页的 `WrapLabel` 放得下自己的文字（3.6.8 曾因 `SetBoundsCore` 回写 `MaximumSize` 导致标签宽度冻结截断，不变量见 [DESIGN.md](DESIGN.md#3-已知限制与红线不变量)）。测试宿主按
  96 DPI 运行，高 DPI 下的观感仍须按 [`dev-docs/verification/windows.md`](../dev-docs/verification/windows.md) 真机核对。
- `LocalAsrSessionParityTests` 补上与 macOS 会话测试对齐、且不需要模型的语义：静音仍终稿、看门狗起算点、
  引擎不可用立即失败、关闭后丢弃迟到回调、词汇替换与解码统计、引擎已就绪时的上限裁剪、校对 500 回落原文。
- 中英文空格规则读与 macOS 共享的 `text_format_cases.json`（从 `macos/` 链接）；自定义词汇的替换层与束搜索读共享的
  `vocabulary_cases.json`、`ctc_hotword_cases.json`（`VocabularyTests`、`HotwordDecodingTests`）；局部声学备选读
  `asr_hints_cases.json`（`AcousticHintExtractorTests`）；改写与回复路由、三档解析、Prompt 组装、输出熔断、信封还原、`<mode>` 解析、结果去向与模式兜底读
  `assist_cases.json`（`AssistConfigTests`、`LlmAssistantTests`）。规则变更须先改对应规格文档
  （`dev-docs/specs/002-vocabulary/design.md`、`dev-docs/specs/003-asr-hints/design.md`、`dev-docs/specs/005-assist-mode/design.md`）。
- 涉及热键、麦克风、剪贴板、浮窗的改动，单测之外还要给出手工验证步骤，并区分
  「代码审查通过」与「真机验证通过」。
- Windows CI 会额外输出设置窗口中英文预览与 TRX 结果，下载该次运行的 `voicetyper-windows-ui-check`
  附件查看；真实系统缩放、跨屏和工作区变化仍按 [`dev-docs/verification/windows.md`](../dev-docs/verification/windows.md) 验收。

## 配置文件

```
%APPDATA%\VoiceTyper\config.yaml
```

```yaml
asr:
  language: "auto"           # auto / zh / en / yue / ja / ko
  threads: 0                 # 0 = 自动（min(4, 核数)）
  model_dir: ""              # 留空 = 自动定位（下载目录 / ModelScope 缓存）；没有图形界面入口
  preview_window: 0          # 秒；0 = 首次加载后按本机性能自动校准
  idle_unload_minutes: 0     # 0 = 常驻不卸载
  preload_on_launch: true    # false = 首次按热键才加载（与录音并行）
llm:
  enabled: false
  base_url: ""
  model: "gpt-4o-mini"
  temperature: 0
  max_tokens: 800
  timeout: 5
  stream: false              # true = 开启 SSE 流式校对进度预览（默认关闭）
  trace_log: false           # true = 本机独立记录日常纠错诊断日志（默认关闭；绝不记录改写与回复文本）
  trace_log_path: ""         # 留空 = %TEMP%\VoiceTyper\correction_trace.jsonl
assist:                      # 选中文本改写与回复（dev-docs/specs/005-assist-mode/design.md & 009），与 macOS 同一 schema；旧 rewrite: 启动时自动向前迁移
  enabled: true              # 新装默认开启（未配置 AI 模型时共享热键仅做快速只读 L1 保护选区，零 L2 开销）
  trigger: "shared_hotkey"   # shared_hotkey（L1 UIA + 受控安全 L2）/ dedicated_hotkey（L1 + 安全 L2 Ctrl+C）
  generate_without_selection: false  # 仅 dedicated_hotkey 生效：无选区时按指令直接生成内容（原 allow_without_selection）
  max_selection_chars: 8000  # 500–20000；超限拒止，绝不退回普通听写覆盖文档
  hotkey:
    modifiers: ["ctrl", "alt"]
    key: "space"
    mode: "hold"
  llm_source: "reuse_correction"  # reuse_correction / same_provider_model / custom
  llm:
    base_url: ""             # 独立 API Key 存在独立 DPAPI 密钥槽（assist_llm_api_key.dat；旧 rewrite_llm_api_key.dat 自动懒迁移）
    model: ""
    temperature: 0.3
    max_tokens: 2048
    timeout: 20
    stream: true             # 默认开启（老配置迁移保留原值）
    allow_thinking: false
hotkey:
  modifiers: []
  key: "right_ctrl"          # 默认单独的右 Ctrl；次选组合键 modifiers: ["ctrl"] + key: "tab"；right_alt 仅保留兼容
  mode: "hold"               # hold = 按住说话；toggle = 按一次开始、再按一次结束
audio:
  input_device: "auto"       # auto / system / 音频端点 ID
  keep_warm: true            # 听写正常结束后 15 秒内保持麦克风待命（绝不缓存音频），减少连续说话开头漏字；锁屏/取消/超时立即释放
ui:
  opacity: 0.85
  hud_position: "bottom_center"  # bottom_center / bottom_right / near_cursor / hidden
  interface_language: "zh"   # zh / en，重启后生效
  ready_sound: false         # 麦克风真正开始收音时播放一声轻提示音（默认关闭）
vocabulary:                  # 自定义词汇，与 macOS 同一 schema（dev-docs/specs/002-vocabulary/design.md）
  bias: "standard"           # off / light / standard / strong；未知值回落 standard
  entries:
    - term: "Claude"         # 正确写法；≤ 50 字符
      aliases: ["克劳德"]     # 听起来像，≤ 10 个；可省略
    - 张三丰                  # 简写：只有 term
```

`vocabulary` 段由设置窗口「词汇」页编辑（与其他页同一次「保存并应用」）；也可以手写，但运行期不监听文件，手改后要
重启应用。读取时逐条规整（去空白、去重、合并同名 term、超过 200 条截断），日志只记条数不记词条文本。

越界或非法的值会在加载 / 保存时夹逼回合法范围并记 warning 日志。整个文件无法解析时回落默认值，原文件另存为同目录的
`config.yaml.broken`（覆盖上一份）并弹托盘通知；在设置页保存之前原文件不会被改写。API Key 不在配置文件里，用 DPAPI
（当前用户范围）加密后存 `%APPDATA%\VoiceTyper\llm_api_key.dat`（改写与回复独立密钥槽为 `assist_llm_api_key.dat`，旧槽 `rewrite_llm_api_key.dat` 自动懒迁移）。其他本地数据：模型在
`%LOCALAPPDATA%\VoiceTyper\models\`（刻意不放漫游目录），日志在 `%LOCALAPPDATA%\VoiceTyper\logs\`。

## 日志与耗时摘要

日志文件 `%LOCALAPPDATA%\VoiceTyper\logs\app.log`，按 2MB 滚动、保留 3 份备份。带异常的 ERROR 行包含完整异常链与
调用栈；写入失败（例如文件被短暂锁住）时暂停写入，1 分钟后自动重试。

```powershell
Get-Content "$env:LOCALAPPDATA\VoiceTyper\logs\app.log" -Wait -Tail 50
```

每次听写输出一行 `[metrics]` 摘要，只含数字与枚举（不含识别文本、设备名或窗口标题），例如（实为一行）：

```
dictation session=3fa1 outcome=inserted mode=hold hotkey=combo input=builtin capture_start=420 ...
release_to_finalize=8 asr=310 llm=- llm_result=off insert=24 release_to_done=352 previews=5 preview_avg=240 cold=0
```

`input=builtin*` 的星号表示由「自动」策略从系统默认输入切换而来。行末的 `decode_mode` / `vocab_hits` / `decode_ms`
是终稿解码方式、实际采用的热词路径命中次数与 CTC 解码耗时（一位小数）。束搜索成功后回退贪心时仍记 `beam`，命中次数为 0。
末尾的 `asr_hints` 为实际发给 LLM 校对的局部声学备选条数（未启用校对或改写与回复模式下为 `-`）；紧随其后追加改写与回复零文本扩展字段：
`intent`（`dictate`/`selection`/`generate`）、`sel_src`、`sel_chars`、`sel_ms`、`as_source`（`reuse`/`model`/`custom`）、
`as_fail`、`sel_conf`（`edit`/`ro`/`unk`）、`as_mode`（`rewrite`/`reply`/`missing`/`-`）、`as_disp`（`replace`/`card`/`insert`/`-`）与
`as_disp_by`（`mode`/`fallback`/`editability`/`-`），新增结局枚举含 `no_selection`、`selection_too_long`、`assist_not_configured`、
`assist_failed` 与 `result_card`。结果卡片关闭时另输出独立零文本事件：
`result_card_dismissed session=<4hex> reason=paste|esc|enter|close|superseded|shutdown dwell_ms=<N> as_mode=rewrite|reply|missing sel_conf=edit|ro|unk trunc=0|1`。
词汇编译另有一行 `[asr] 词汇已编译：entries=… sequences=… biased=…`；选区探测另有一行严格零文本的 `[selection]` 诊断日志（`conf` 为三档可编辑性、`basis` 为裁决依据；L2 行另带 `caret`，表示发送 `Ctrl+C` 之前前台线程的系统光标状态：`visible` / `hidden` / `none` / `other` / `-`，微信等自绘应用据此区分输入框与聊天消息）。开麦阶段由 `key_lag`（按键到钩子延迟）、`dispatch`（钩子投递到 UI 线程）、`start_queue` / `dev_resolve` / `activate` / `init`（采集排队、端点解析、激活与初始化）及 `hud_shown` / `hud_ready`（按下热键到浮窗显示「录音中」可开口，诊断页简记为 `ready`）分段拆解；松键收尾由 `release_to_finalize`、`engine_wait`（冷加载等待引擎）、`final_wait`（终稿推理排队等待，诊断页简记为 `wait`）、`asr` / `llm` / `insert` 与 `release_to_done`（松键到上屏总耗时，诊断页简记为 `done`）拆解，`preview_avg` 与 `tail_speech` 分别记录预览平均耗时与松键前 100ms 是否仍在说话。设置窗口「诊断与帮助」页可查看最近 20 次听写的精简版。

需要评估 `<asr_hints>` 与校对提示词在真实听写上的效果时，可在「设置 → 智能纠错」勾选「记录校对日志（用于效果评估）」
（`llm.trace_log`，默认关闭；`llm.trace_log_path` 留空时默认写入 `%TEMP%\VoiceTyper\correction_trace.jsonl`，
单文件 5 MB 滚动保留 2 份备份，与 `app.log` 及 `DictationMetrics` 完全隔离）。可使用仓库中的
`macos/scripts/eval_asr_hints.py --mode trace-summary --from-trace <path>` 统计或 `--mode replay` 离线重放。

### 键盘钩子自愈

`WH_KEYBOARD_LL` 回调超时可能被系统静默摘除。钩子回调只做判定与异步投递；另有独立的健康定时器在句柄
丢失或长时间零回调时按指数退避重装，锁屏 / 睡眠恢复后也会主动重装，持续失败时在托盘与设置页显示
「热键监听已失效」。真实摘钩场景尚未在真机上验证。

## 共享热键与响应耗时复测

在仓库根目录使用 Python 3.10+ 运行 `python3 macos/scripts/eval_desktop.py export` 可导出 120 条合成任务。`score` 评估匿名结果，`timings` 读取本地指标文件。详见[复测步骤与数据格式](../dev-docs/specs/007-intent-and-responsiveness/acceptance.md)。

在原摘要尾部按需增加毫秒字段。`first_preview` 从触发到录音期首段非空 ASR 预览回调，`as_mode_ms` 和 `as_text_ms` 从助手请求开始到流式模式、正文首次到达控制器。缺失表示没有对应事件。`sel_unavailable=1` 表示未确认选区后按听写处理。以上均不含用户文本，也不表示实际屏幕已画出或目标程序已经粘贴。

`mic_path` 区分热保持复用 `warm`、已预激活 `prepared` 和重新打开 `open`。`sel_check` 区分可复核一致 `match`、目标或选区发生变化 `changed`、不可复核 `unknown`。未知和确认一致分别统计。`sel_check_ms` 记录同一会话中实际执行的写前选区复核累计耗时（毫秒），含 UIA 排队与等待。未执行时省略，统计时不补零，不与插入耗时相加。
