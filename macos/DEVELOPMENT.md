# VoiceTyper macOS 开发说明

[← macOS 使用说明](README.md) · [架构设计](DESIGN.md) · [更新日志](CHANGELOG.md)

面向要自行编译、调试或参与开发的人。架构决策、实测数据与逐项取舍见 [`DESIGN.md`](DESIGN.md)。

## 架构概览

```
VoiceTyperController（状态机，Idle→Recording→Recognizing→Inserting；支持 dictate / selection / generate 三意图）
  ├── HotkeyService（单 CGEventTap + MultiHotkeyEventFilter 双槽位） / AudioCaptureService（AUHAL 优先）
  ├── SelectionCaptureService（L1 AX/TextMarker + 菜单探针 + 条件/专属安全 L2 ⌘C，三档可编辑性置信度）
  ├── TextInsertionService（AX / 粘贴兜底 / replaceSelection 一步撤销 / 30s 剪贴板暂存恢复）
  ├── ResultCardController（结果卡片：回复、只读/无法确认选区及截断降级）
  ├── LLM/：OpenAIChatClient（共享 HTTP/SSE）← LLMCorrector（日常校对）/ LLMAssistant（改写与回复/生成）
  └── LocalASRSession（进程内识别会话）
         └── ASRService（asrQueue 串行队列）
                └── SenseVoiceEngine
                       ├── FbankFrontend（Accelerate/vDSP AMX 批处理，Kaldi 兼容 fbank）
                       ├── LFRCMVN.swift（CMVNStats）
                       ├── ORTNative.swift（ORTSession，ONNX Runtime 1.24.2 C API）
                       ├── CTCDecoder（无词汇时，贪心）
                       ├── Hotword/：HotwordCompiler + ContextGraph + CTCPrefixBeamSearch（有词汇时，热词偏置束搜索）
                       └── TextPostprocessor
VocabularyReplacer（词汇替换层，LocalASRSession 与 OutputFormatter 各调用一次）
```

识别管线（fbank → LFR/CMVN → CTC 解码）对齐 `funasr-onnx` SenseVoice Python 参考链路，由金标准夹具
（`Tests/VoiceTyperTests/Fixtures/`，与 Windows 共用）持续校验数值一致性。

## 构建

依赖：Xcode、Ruby（生成工程用）。SwiftPM 依赖为 [Yams](https://github.com/jpsim/Yams)；ONNX Runtime
（精确锁定 `1.24.2`，与 Windows 端同版本同源）由 `scripts/fetch_onnxruntime.sh` 从微软官方 NuGet 拉取并校验固定
SHA-256，提取纯 arm64 动态库与 C API 头文件到 `Vendor/onnxruntime/`（不入库，由 `ASR/ORTNative.swift` 薄封装调用）。

```bash
cd macos
./scripts/fetch_onnxruntime.sh       # 拉取 ONNX Runtime 1.24.2 原生库与头文件（build_xcode.sh 也会自动执行）
ruby scripts/generate_xcodeproj.rb   # 新增、删除或移动 Swift 文件后必须重跑
open VoiceTyper.xcodeproj

./build_xcode.sh                     # 命令行出包，产物在 dist/
```

也可在仓库根目录用 `make macos`（Mac 上直接 `make` 即可）、`make macos-project`、`make macos-test`、
`make macos-model`、`make clean-macos`，分别对应构建、生成工程、测试、预置模型与清理。

只出 **arm64** 一个变体，产物为 `VoiceTyper-<版本>-macOS-arm64.dmg / .zip`。DMG 是正式分发物；ZIP 是附带产物，
优先用 `ditto` 打包，`ditto` 失败（例如被安全软件以 `Killed: 9` 终止）时自动改用 `zip -ry`，仍失败则只告警、
只产出 DMG。设置 `VOICETYPER_SKIP_ZIP=1` 可完全跳过 ZIP。模型不随包分发，
首次启动由应用下载；需要离线预置（跑金标准测试、跳过首启下载）时：

```bash
./scripts/fetch_model.sh
```

改版本号：`scripts/generate_xcodeproj.rb` 里的 `MARKETING_VERSION` 与 `CURRENT_PROJECT_VERSION`（各两处），改完重新生成工程。

日常门禁：[`.github/workflows/macos-build.yml`](../.github/workflows/macos-build.yml) 在 push `master` 与 pull_request（按 `macos/**` 与本工作流路径触发，也支持 `workflow_dispatch`）上使用原生 Apple Silicon runner（`macos-15`）拉取 ONNX Runtime 并运行 Fast 单元测试（不含模型下载）。

自动发布：推送与两端版本号一致的 `v*` 标签（如 `git tag v3.6.5 && git push origin v3.6.5`），或在 GitHub Actions
手动触发 [`.github/workflows/release.yml`](../.github/workflows/release.yml)。Runner 上先跑日常测试（无模型时相关用例跳过），
再执行 `scripts/fetch_model.sh`，并以 `VOICETYPER_REQUIRE_MODEL=1` 只跑模型层；日志里若仍出现 `skipped (` 则整步失败。
通过后双端打包并创建/更新 GitHub Release（含 `SHA256SUMS.txt`）。

## 签名与公证（可选）

默认构建是 **ad-hoc 本机签名**，代价有两个：

- 系统的权限记录以代码签名为键，ad-hoc 签名每次构建都变，用户**更新后可能要重新授权**三项权限；
- 无法公证，用户首次打开需要在「系统设置 → 隐私与安全性」手动放行。

有付费 Apple Developer 账号时，可启用 Developer ID 签名 + 强化运行时 + 公证：

```bash
security find-identity -v -p codesigning            # 查看可用签名身份

xcrun notarytool store-credentials "voicetyper-notary" \
  --apple-id "you@example.com" --team-id "TEAMID1234" --password "应用专用密码"   # 仅需一次

VOICETYPER_SIGN_IDENTITY="Developer ID Application: Your Name (TEAMID1234)" \
VOICETYPER_NOTARY_PROFILE="voicetyper-notary" \
./build_xcode.sh
```

只设置 `VOICETYPER_SIGN_IDENTITY` 则只签名、不公证。内嵌的 `libonnxruntime.1.24.2.dylib` 与主程序用同一身份
分别签名（不用 `--deep`），这是 Apple 公证指南的建议做法。工程已在 `ENABLE_HARDENED_RUNTIME=YES` 下
验证可正常编译、运行和通过测试，但**Developer ID 签名与公证流程本身尚未实际走通**，需要持有账号的维护者
跑一次后更新本节。

## 测试

```bash
xcodebuild -project VoiceTyper.xcodeproj -scheme VoiceTyper -destination 'platform=macOS' test
```

- 绝大多数用例是纯逻辑测试，不需要模型、麦克风或网络。夹具已入库，缺失直接失败。
- 模型层：`EndToEndRecognitionTests`、`StreamingRecognitionTests`、`FbankParityTests.testLFRCMVNMatchesPythonReference`、
  `HotwordCompilerTests.testRealTokensSplitHanPerCharacterAndEnglishIntoRealPieces`。无模型时 `XCTSkip`；
  `VOICETYPER_REQUIRE_MODEL=1` 时同一情况记为失败。发版任务用下面的 `-only-testing` 列表，并拒绝日志中的 `skipped (`。
  热词离线评估不在这层里，见下文。
- 夹具由 `scripts/dump_reference_fixtures.py` 生成（需要安装了 `funasr-onnx`、`onnxruntime`、`numpy`、`soundfile` 且已有 `iic/SenseVoiceSmall-onnx` 模型缓存的 Python 环境）。
- `StreamingRecognitionTests` 把 `speech_zh_en_mixed.wav` 按 200ms 送进真实 `LocalASRSession`，并再走一次
  假热键 / 假采集 / 假插入的控制器接缝。终稿对照的是同一进程里同一引擎的整段贪心，不对照 Python 参考文本。
- 端到端测试用编辑距离而非逐字相等验收：Python 与 macOS 使用两套独立编译的 ONNX Runtime，
  个别模棱两可的 token 可能因浮点求和顺序翻转（如英文大小写），详见 [`DESIGN.md`](DESIGN.md#5-构建签名与测试门禁)「构建、签名与测试门禁」。
- 中英文空格规则读共享夹具 `Fixtures/text_format_cases.json`，修改规则时两个平台同步。
- 自定义词汇的替换层与束搜索读共享夹具 `Fixtures/vocabulary_cases.json`、`Fixtures/ctc_hotword_cases.json`，
  局部声学备选读 `Fixtures/asr_hints_cases.json`，改写与回复路由、三档解析、Prompt 组装、输出熔断、信封还原、`<mode>` 解析、结果去向与模式兜底读
  `Fixtures/assist_cases.json`（Windows 均以 `Link` 同读）；规则变更先改对应规格文档（`dev-docs/specs/002-vocabulary/design.md`、
  `dev-docs/specs/003-asr-hints/design.md`、`dev-docs/specs/005-assist-mode/design.md`）。
  `EndToEndRecognitionTests.testIrrelevantVocabularyKeepsOutputIdentical` 钉死「50 条无关词汇、最强档时输出与贪心逐字相同」。
- 涉及热键、权限、麦克风、剪贴板、浮窗的改动，单测之外还要给出手工验证步骤（记录在 [`dev-docs/verification/`](../dev-docs/verification/) 与 [`DESIGN.md`](DESIGN.md)）。

### 热词离线评估（调参用，默认跳过）

`HotwordEvaluationTests` 用来校准识别偏向的三档参数。准备一个目录（不入库）：若干 16kHz 单声道
`*.wav` 与同名 `*.txt`（期望文本），外加一份 `vocabulary.yaml`（顶层写 `entries:`，格式见下文「配置文件」的 `vocabulary` 段）：

```bash
VT_HOTWORD_EVAL_DIR=~/vt-eval xcodebuild -project VoiceTyper.xcodeproj -scheme VoiceTyper \
  -destination 'platform=macOS' test -only-testing:VoiceTyperTests/HotwordEvaluationTests
```

对关 / 轻 / 标准 / 强四档输出召回、误触发、字错误率与平均解码耗时（只含数字与文件名）。建议挑 10–20 个真实会
认错的词，每个各录 3 句含它的话，另录 30 句不含任何词条的日常话测误触发；校准目标是标准档误触发为 0、召回尽量高。

## 配置文件

所有选项都有设置界面。`config.yaml` 是应用的内部存储，运行期不监听文件变化，手改会绕过界面校验，
仅供排障时对照：

```
~/Library/Application Support/VoiceTyper/config.yaml
```

```yaml
asr:
  language: "auto"            # auto / zh / en / yue / ja / ko
  threads: 0                  # 0 = 自动（min(4, 核数)）
  model_dir: ""               # 留空 = 自动定位（下载目录 / ModelScope 缓存）
  idle_unload_minutes: 0      # 0 = 常驻不卸载
  preload_on_launch: true     # false = 首次按热键才加载（与录音并行）
llm:
  enabled: false
  base_url: ""
  model: "gpt-4o-mini"
  temperature: 0
  max_tokens: 800
  timeout: 5                  # api_key 存在 Keychain（service com.voicetyper.app, account llm_api_key）
  stream: false               # true = 开启 SSE 流式校对进度预览（默认关闭）
  trace_log: false            # true = 本机独立记录日常校对诊断日志（默认关闭；绝不记录改写与回复文本）
  trace_log_path: ""          # 留空 = /tmp/voice_typer/correction_trace.jsonl
assist:                       # 选中文本改写与回复（dev-docs/specs/005-assist-mode/design.md & 009），Windows 同一 schema；旧 rewrite: 启动时自动向前迁移
  enabled: true               # 新装默认开启（未配置 AI 模型时共享热键仅做快速只读 L1 保护选区，零 L2 开销）
  trigger: "shared_hotkey"    # shared_hotkey（L1 AX + 菜单门控安全 L2）/ dedicated_hotkey（L1 + 安全 L2 ⌘C）
  generate_without_selection: false  # 仅 dedicated_hotkey 生效：无选区时按指令直接生成内容（原 allow_without_selection）
  max_selection_chars: 8000   # 500–20000；超限拒止，绝不退回普通听写覆盖文档
  hotkey:
    modifiers: ["ctrl", "alt"]
    key: "space"
    mode: "hold"
  llm_source: "reuse_correction"  # reuse_correction / same_provider_model / custom
  llm:
    base_url: ""              # 独立 API Key 存在 Keychain 独立槽位（account assist_llm_api_key；旧 rewrite_llm_api_key 自动懒迁移）
    model: ""
    temperature: 0.3
    max_tokens: 2048
    timeout: 20
    stream: true              # 默认开启（老配置迁移保留原值）
    allow_thinking: false
hotkey:
  modifiers: []
  key: "fn"                   # 或 right_command / right_option / left_option / right_control（modifiers 须为空）
  mode: "hold"                # hold = 按住说话；toggle = 按一次开始、再按一次结束
audio:
  input_device: "auto"        # auto / system / 设备 UID
ui:
  opacity: 0.85
  hud_position: "bottom_center"   # bottom_center / bottom_right / near_cursor / hidden
  interface_language: "zh"        # zh / en，重启后生效
vocabulary:                       # 自定义词汇（dev-docs/specs/002-vocabulary/design.md），Windows 同一 schema
  bias: "standard"                # off / light / standard / strong；未知值回落 standard
  entries:
    - term: "Claude"              # 正确写法；≤ 50 字符
      aliases: ["克劳德"]          # 听起来像，≤ 10 个；可省略
    - term: "张三丰"
```

`vocabulary` 段手写时可以简写：`- 张三丰`（只有 term），`aliases: "克劳德"`（单个字符串）。读取时逐条规整：
去首尾空白、内部空白收敛为一个空格，空 term 丢弃，与 term 相同或重复的 alias 丢弃（不区分大小写），同名 term
合并，超过 200 条截断。日志只记条数，不记词条文本。

「引导是否完成」等一次性状态存在 `UserDefaults`，不在配置文件里。

文件读不出来（语法错误、编码损坏）时，应用另存一份 `config.yaml.broken`、以默认设置启动并弹出说明；
原文件保持不动，直到在设置里保存一次。

## 日志与耗时摘要

日志走系统统一日志（`os.Logger`），subsystem 为 `com.voicetyper.app`，category 有 `app`、
`permissions`、`hotkey`、`audio`、`asr`、`llm`、`model`、`metrics`。图形界面可在「控制台」App 里
搜索 `com.voicetyper.app`。

```bash
log stream --predicate 'subsystem == "com.voicetyper.app"' --level debug
log show   --predicate 'subsystem == "com.voicetyper.app"' --last 10m
log stream --predicate 'subsystem == "com.voicetyper.app" AND category == "metrics"'
```

`metrics` 每次听写输出一行，只含数字与枚举，不含识别文本；走 AX 插入时要等回读，这一行比上屏晚约 50ms。常用字段：

| 字段 | 含义 |
| --- | --- |
| `outcome` | inserted / empty / cancelled / discarded / gesture_cancelled / failed / secure_field / interrupted / no_selection / selection_too_long / assist_not_configured / assist_failed / result_card … |
| `release_to_done` | 松手到上屏（或展开结果卡片）的总耗时（核心指标） |
| `asr` / `llm` | 本地识别 / 智能校对（或改写与回复）耗时 |
| `llm_fail` / `llm_retry` | 校对回落原因；是否因服务拒绝 `thinking` 字段而重发 |
| `finalize_timeout` | 终稿看门狗是否触发 |
| `preview_avg` / `final_wait` | 预览平均耗时 / 终稿等待推理开始 |
| `tail_speech` | 松键那一刻是否仍在说话 |
| `insert_verify` / `clip_backup` | AX 插入回读判定（按写入前后的字符数）/ 提前备份剪贴板耗时（预判走 AX 不备份时为 `-`） |
| `input` / `cold` | 实际输入设备类别（`builtin*` 表示自动改用内置麦克风）/ 引擎是否冷加载 |
| `decode_mode` / `vocab_hits` / `decode_ms` | 终稿解码方式 / 实际采用的热词路径命中次数 / CTC 解码耗时（一位小数）。束搜索成功后回退贪心时仍记 `beam`，命中次数为 0 |
| `asr_hints` | 实际发给 LLM 校对的局部声学备选条数（未启用校对或改写与回复模式下为 `-`；只记数量，不落文本） |
| `intent` / `sel_src` / `sel_chars` / `sel_ms` | 会话意图（`dictate` / `selection` / `generate`）/ 选区来源 / 选区字符数 / 选区探测耗时（ms） |
| `as_source` / `as_fail` / `sel_conf` | 改写与回复 LLM 来源（`reuse` / `model` / `custom`）/ 失败原因枚举（`timeout`、`truncated`、`tag_leak` 等）/ 三档可编辑性置信度（`edit` / `ro` / `unk`） |
| `as_mode` / `as_disp` / `as_disp_by` | 模型模式标签（`rewrite` / `reply` / `missing` / `-`）/ 结果去向（`replace` / `card` / `insert` / `-`）/ 去向裁决依据（`mode` / `fallback` / `editability` / `-`） |

结果卡片关闭时另输出一行独立零文本事件（通过 4 位十六进制 `session` 关联原 `dictation` 行，不阻塞会话收尾）：
`result_card_dismissed session=<4hex> reason=paste|esc|enter|close|superseded|shutdown dwell_ms=<N> as_mode=rewrite|reply|missing sel_conf=edit|ro|unk trunc=0|1`。

词汇编译另有一行 `asr` 日志：`词汇已编译：entries=… sequences=… biased=… too_short=… unsupported=… truncated=… bias=… 耗时=…ms`。

### 校对效果诊断记录与离线分析（`llm.trace_log`）

需要评估 `<asr_hints>` 与 `correction.md` 在真实口述上的效果时，可在「设置 → 识别 → 智能校对」勾选
「记录校对日志（用于效果评估）」（对应 `llm.trace_log: true`，默认关闭；`llm.trace_log_path` 留空时默认写入
`/tmp/voice_typer/correction_trace.jsonl`，权限 `0700`/`0600`，单文件 5 MB、保留 `.1`/`.2` 共上限 15 MB，与主日志
`OSLog` 与 `DictationMetrics` 完全隔离）。配合 `macos/scripts/eval_asr_hints.py` 可离线统计与重放：

```bash
python3 macos/scripts/eval_asr_hints.py --mode trace-summary --from-trace /tmp/voice_typer/correction_trace.jsonl
python3 macos/scripts/eval_asr_hints.py --mode replay --from-trace /tmp/voice_typer/correction_trace.jsonl \
  --base-url https://api.openai.com/v1 --api-key "$API_KEY" --model gpt-4o-mini
```

重置权限（调试授权流程时）：

```bash
tccutil reset Microphone    com.voicetyper.app
tccutil reset Accessibility com.voicetyper.app
tccutil reset ListenEvent   com.voicetyper.app
```

## 共享热键与响应耗时复测

在仓库根目录使用 Python 3.10+ 运行 `python3 macos/scripts/eval_desktop.py export` 可导出 120 条合成任务。`score` 评估匿名结果，`timings` 读取本地指标文件。详见[复测步骤与数据格式](../dev-docs/specs/007-intent-and-responsiveness/acceptance.md)。

在原摘要尾部按需增加毫秒字段。`first_preview` 从触发到录音期首段非空 ASR 预览回调，`as_mode_ms` 和 `as_text_ms` 从助手请求开始到流式模式、正文首次到达控制器。缺失表示没有对应事件。`sel_unavailable=1` 表示未确认选区后按听写处理。以上均不含用户文本，也不表示实际屏幕已画出或目标程序已经粘贴。
