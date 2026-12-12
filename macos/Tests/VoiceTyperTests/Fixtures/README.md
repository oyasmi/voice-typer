# Fixtures

本目录下的文件用于 `FbankParityTests` 与 `EndToEndRecognitionTests` 的金标准比对，以及与 Windows 共享的规则用例
（`text_format_cases.json`、`vocabulary_cases.json`、`ctc_hotword_cases.json`、`asr_hints_cases.json`、`assist_cases.json`）。

## speech_zh_en_mixed.wav

- 来源：合成语音（TTS），非真实用户录音，内容为中英混排的测试句，
  文本见同目录 `speech_zh_en_mixed.reference.txt`。不含任何真实用户语音或第三方版权素材。
- 采样率：16kHz，单声道。
- sha256: `e3f176a582cdff3ac30e3b1fb4dd4abc9b6737060533351589f51d9cfdd56b96`
- `speech_zh_en_mixed.reference.txt` 由 `scripts/dump_reference_fixtures.py` 用
  `funasr-onnx` Python 参考识别链路对本文件跑出的参考识别文本生成，
  Swift 侧 `EndToEndRecognitionTests` 据此比对。验收标准是**编辑距离 ≤ 2** 而非逐字相等：
  Python 与 macOS 用的是两套独立编译的 ONNX Runtime 二进制，个别模棱两可的 token 可能因
  浮点求和顺序不同而翻转（详见 `macos/DESIGN.md`「构建、签名与测试门禁」的实测结论）。
- 同一份 wav 还被双端的进程内管线测试使用（macOS `StreamingRecognitionTests`、Windows
  `StreamingRecognitionTests`）：按 200ms 分块送进真实会话，终稿与**同一引擎**的整段贪心比较，不使用这份参考文本。
  无模型时这些用例跳过；`VOICETYPER_REQUIRE_MODEL=1` 时缺模型失败。

## fbank_input.f32 / fbank_reference.f32 / lfrcmvn_reference.f32 / fbank_parity_shapes.json

由 `scripts/dump_reference_fixtures.py` 中的 `dump_fbank_parity()` 生成：
固定随机种子（42）合成的 0.63s 正弦波 + 噪声信号（61 fbank 帧、11 个 LFR 帧），
经同一套 Python fbank/LFR+CMVN 实现算出的参考特征，供 `FbankParityTests` 逐帧比对
（阈值 1e-3）。时长特意选在 61 帧而不是整数倍：`applyLFR`（m=7, n=6）的最后一个 LFR 帧
（第 11 帧）原始帧不够 7 个，必须走尾帧补齐分支——61 帧以下的任何整数倍时长都测不到
这条分支。

全零静音输入触发的对数能量下限分支不在这份夹具里：`FbankParityTests.testAllZeroInputHitsDocumentedLogFloor`
直接在 Swift 里用一帧全零样本对比一个固定的浮点常量（Python 实测得出、等价于
`log(Float.ulpOfOne)`），不需要 Python 环境或模型即可运行。

## 重新生成

需要安装了 `funasr-onnx`、`onnxruntime`、`numpy`、`soundfile` 且已下载
`iic/SenseVoiceSmall-onnx` 模型到 ModelScope 缓存的 Python 环境：

```bash
python3 macos/scripts/dump_reference_fixtures.py
```

`fbank_input.f32` / `fbank_reference.f32` / `lfrcmvn_reference.f32` / `fbank_parity_shapes.json`
会被脚本覆盖重写；`speech_zh_en_mixed.wav` 不会（脚本只读它），需要另行准备合成语音替换。

## text_format_cases.json

「中英文之间统一加空格」的共享用例（`OutputFormatterTests` 逐条读取）。**不是**识别金标准：
它约束的是 `TextPostprocessor` 之后的 `OutputFormatter`，规则见 `dev-docs/specs/001-ux-r8/design.md`。
Windows 侧同规则的 C# 实现已在 `VoiceTyper.Tests.csproj` 中以 `Link` 引用同一份文件，两平台规则只能一起改。
既有用例的期望值不得删改；新增用例须同时在两个平台通过。

## vocabulary_cases.json

自定义词汇替换层（`VocabularyReplacer`）的共享用例（`VocabularyReplacerTests` 与 Windows
`VocabularyTests` 逐组读取）。每组一份词汇表与若干 `input → expected`；`formatted` 若给出，是
`OutputFormatter.formatForOutput` 的完整输出（替换之后再加中英文空格）。测试还会对每条用例与随机拼接
做幂等检查。规则见 `dev-docs/specs/002-vocabulary/design.md`。

## ctc_hotword_cases.json

带热词偏置的 CTC 前缀束搜索（`CTCPrefixBeamSearch`）的共享用例（`CTCPrefixBeamSearchTests` 与 Windows
`HotwordDecodingTests` 逐条读取），两平台读取相同的 27 例：合成小词表、逐帧 logits（未列出的 token 取 `floor`）、
热词 token 序列与档位，期望采用的 token 序列与热词命中次数。覆盖同音替换、声学门限与三档弱候选拒绝/近分候选召回、
部分匹配不泄漏、重复 token 需隔 blank、开头标签帧、跳帧、同分可复现、嵌套热词、长词累计奖励、共享前缀与贴近门限的
弱尾字、blank 误插、整段 blank 占优、部分热词挤出原文，以及束搜索不得自行改变普通文本等回归场景。规则见
`dev-docs/specs/002-vocabulary/design.md`。

以上两份与 `text_format_cases.json` 同一约定：规则变更须先改规格；既有用例的期望值不得删改；新增用例须同时在
两个平台通过。Windows 的 `VoiceTyper.Tests.csproj` 以 `Link` 引用同一份文件。

## asr_hints_cases.json

局部声学低置信度备选提取器（`AcousticHintExtractor`）的共享用例（macOS
`AcousticHintExtractorTests` 与 Windows `AcousticHintExtractorTests` 逐条读取），共 13 例：覆盖全句高置信度空返回、
单汉字上下文锚点扩展、重复片段双向扩展消歧、连续 2–3 汉字合并、超过 3 字切分、英文 BPE 词级组装与大小写去重、
含连字符/点号/撇号的英文词组装、相邻高置信度汉字锚点优先、标点/blank/填充词/单字母 ASCII 过滤、全句 5 处硬上限与
原文顺序重排、单处 3 备选截断、热词束搜索强制对齐保护区间，以及贪心多帧发射峰值核心帧选择。规则见
`dev-docs/specs/003-asr-hints/design.md`。Windows 的 `VoiceTyper.Tests.csproj` 以 `Link` 引用同一份文件。

## assist_cases.json

`intent_tasks` 是独立的合成任务分区，40 组共 120 条。每组用 `group` 标识，`split` 区分开发与留出组。`dictate` 无选区，`rewrite` 与 `reply` 使用相同的 `selection`，`check` 提醒人工评审核对事实。其余 136 条规则用例保留原义。见[复测方法](../../../../dev-docs/specs/007-intent-and-responsiveness/acceptance.md)。

改写与回复模式的跨平台共享用例（macOS `AssistConfigTests` /
`LLMAssistantTests` 与 Windows `AssistConfigTests` / `LlmAssistantTests` 逐组读取），共 9 组用例：

- `routing_cases`（21 例）：`AssistTriggerRouter` 路由真值表（含关闭态、共享/独立热键、密码框、超限拒止、未配置与无选区生成）；
- `resolver_cases`（7 例）：`AssistLLMResolver` 三档模型配置解析与独立于 `llm.enabled` 的行为；
- `prompt_assembly_cases`（7 例）：XML 协议组装、`<editability>readonly</editability>`、`<output_limit>` 与 `<mode>`/`<editability>` 防逃逸转义；
- `output_validation_cases`（31 例）：`<think>` 剥离、首行 `<mode>` 剥离、外层包装标签剥离、行内代码与原选区豁免、协议标签泄漏/截断与死循环熔断、代码块首行缩进保真；
- `budget_cases`（7 例）：按选区长度与 `allow_thinking` 动态放大 `max_tokens` 与 `timeout`；
- `envelope_restore_cases`（9 例）：`restoreSelectionEnvelope` 还原原选区首尾空白、缩进与 `\r\n` 换行风格；
- `assist_mode_parse_cases`（18 例）：`AssistModeParser` 终稿解析与 `AssistStreamParser` 流式前缀触发（首字符非 `<` 零缓冲、分块边界、48 UTF-16 单元上限、遇换行终止）；
- `disposition_cases`（16 例）：`ResultDisposition.decide` 正常 8 行判定表与截断组合（含 `enterArmed`、卡片标题与键帽）；
- `mode_fallback_cases`（20 例）：`AssistModeFallback.infer` 中英文正反例、标点边界与明确改写动词优先让位。

规则见 `dev-docs/specs/005-assist-mode/design.md`。Windows 的 `VoiceTyper.Tests.csproj` 以无条件 `Link` 引用同一份文件；
规则变更须先改规格，既有用例期望值不得擅自删改，新增用例须在两平台同时通过。
