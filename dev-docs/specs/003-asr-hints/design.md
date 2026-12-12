# VoiceTyper · 局部声学低置信度备选（`<asr_hints>`）规格（macOS + Windows）

[← Spec 索引](../README.md) · [macOS 架构总账](../../../macos/DESIGN.md) · [Windows 架构总账](../../../windows/DESIGN.md) · [自定义词汇规格](../002-vocabulary/design.md) · [附加规格：校对诊断记录](trace-log.md)

| 项 | 内容 |
| --- | --- |
| 状态 | **3.6.3 已双端实施（待真实录音离线评测与参数微调）**。双端算法、Prompt、独立诊断记录与共享夹具 `asr_hints_cases.json`（11 例）均已落地，后续需在真实口述语料上复核收益与微调阈值 $\tau$ |
| 适用平台 | **macOS**（Swift 6）与 **Windows**（.NET 10）双端同步；`client-server/` 同步 `correction.md` 规则 |
| 编号 | `HINT-0`–`HINT-8`，已定决策 `HINT-D1`–`HINT-D10` |

> **证据口径**：**S** = 源码或模型文件可直接证明；**C** = 结合 API / 算法契约确认；**V** = 待验证；**E** = 估算。当前门限 $\tau = 1.15$ 已由初版 `2.5` 实测收紧，但仍需真实口述离线评测完成最终校准。

---

## 1. 背景、目标与不变量

### 1.1 问题与局部方案理由

开启智能校对时，云端大模型仅能看到本地 ASR 的 1-best 文本，面对近音偏移/吞音（幂等→密等、降级→将近）、语义两可同音句（公事/公式）或未入词表的生僻术语缺乏声学线索。VoiceTyper 本地已完整握有 `ctc_logits`（`[T, 25055]`），因此选择**局部低置信度备选（`<asr_hints>`）**而非整句 Top-3 N-best（纯 CTC 长句 Top-3 易被标点/语气词占满、输入 token 放大 3× 且小模型易缝合噪声）：

- **只增强、不退化**：仅在启用日常 LLM 校对且 `finalize` 存在声学歧义时附带；清晰语音与未启用校对的请求逐字节不变（改写与回复跳过 `<asr_hints>`，`AS-D8`）。
- **高信噪比硬上限**：全句最多 **5 处**，每处 **1–3 个**备选（不凑数）；过滤标点、blank、`<|…|>`、纯填充词与大小写/`▁` 等价项。
- **零新增主配置**：`<asr_hints>` 本身无开关/阈值配置项（效果观察由附加规格 [trace-log.md](trace-log.md) 默认关闭的 `llm.trace_log` 承担）。

### 1.2 不变量

- **识别契约不动**：`recognize(_:)`、`CTCDecoder.decode`、`TextPostprocessor.process` 与既有金标准测试保持逐字不变。
- **隐私红线**：常规日志（OSLog / `app.log`）与 `DictationMetrics` 严禁出现 hint 文本，`DictationMetrics` 保持零 `String` 存储属性。
- **线程与容错**：仅在 `asrQueue` / `AsrPump` 零拷贝读取 logits，任意内部异常回退空数组，绝不阻断听写或校对。
- **跨平台确定性**：双端共用 `macos/Tests/VoiceTyperTests/Fixtures/asr_hints_cases.json`。

---

## 2. 已定决策（`HINT-D1`–`HINT-D10`）

| # | 决策 | 结论 |
| --- | --- | --- |
| HINT-D1 | 候选形态 | 局部低置信度备选（`<asr_hints>`），不做整句 Top-3 N-best。 |
| HINT-D2 | 硬上限 | 全句最多 **5 处**（`maxHintsPerUtterance = 5`），每处 **1–3 个**备选（`maxAltsPerHint = 3`）。 |
| HINT-D3 | 触发时机 | **仅在日常听写 `finalize` 且已启用 LLM 校对时提取**；预览、未开校对、测试校对与改写/回复均不触发。 |
| HINT-D4 | 置信度度量与门限 | 同帧 Logit 分差 $\Delta(t, k) = x_t[y] - x_t[k]$（免全词表 softmax）；现行默认门限 **`τ = 1.15`**（初版 `2.5`，已双端收敛至 `1.15`，待真实录音进一步微调）。 |
| HINT-D5 | 双解码路径统一 | 贪心路径记录每 token 非 blank 峰值核心帧；热词束搜索胜出路径（`hotwordHits > 0`）对胜出序列做单路径 CTC Viterbi 强制对齐（`UInt8`/`byte` 相对步长 + 带宽裁剪）并标记热词命中区间 `protectedByHotword = true`。 |
| HINT-D6 | 位置消歧与词级呈现 | 连续 2–3 个低置信度汉字合并联合打分；孤立单汉字优先吸收高置信度相邻汉字作上下文锚点；英文 BPE（含内部连接符 `-`/`'`/`.`/`_`）组装为完整英文词备选。 |
| HINT-D7 | 词汇表优先 | 已由热词偏置命中、或经 `VocabularyReplacer.apply` 替换消失、或已是精确 `term` 的片段不产出/丢弃 hint；保留的备选同步过 `VocabularyReplacer.apply` 并去重。 |
| HINT-D8 | Prompt 与缓存 | 置于末条 `user` 消息 `<glossary>` 之后、`<asr_text>` 之前；空 hints 不带标签；`correction.md` 加 1 条规则，`fewShotMessages` 追加第 9 组正反合一示例，保住前缀缓存。 |
| HINT-D9 | 配置与诊断分离 | `<asr_hints>` 零配置、零 UI；观测诊断由 [trace-log.md](trace-log.md) 默认关闭的 `llm.trace_log` 独立承载。 |
| HINT-D10 | 离线评测回退预案 | `macos/scripts/eval_asr_hints.py` 支持对比帧级提取（B1）与束搜索 Diff（B2）及离线重放；若真实语料评测证明 B2 显著优于 B1，可只替换底层候选源而保持 `<asr_hints>` 协议不变。 |

---

## 3. 总体处理链

```text
音频（finalize 完整段，且已启用日常 LLM 校对）
  → fbank → LFR/CMVN → ONNX → ctc_logits [T, 25055]
  → ① CTC 解码 + 峰值核心帧对齐（热词命中区间标为受保护）
       ├─► 1-best → TextPostprocessor → VocabularyReplacer.apply
       └─► ② AcousticHintExtractor（零拷贝读 logits → 最多 5 处 × 1–3 备选）
  → ③ VocabularyReplacer.reconcileHints（过滤已替换/精确 term、规整备选、防注入）
  → ④ LLMCorrector（<glossary> + <asr_hints> + <asr_text>）
  → OutputFormatter.formatForOutput → 上屏
```

---

## 4. 声学备选提取算法（`HINT-1`–`HINT-4`）

双端纯逻辑实现：`macos/Sources/VoiceTyper/ASR/AcousticHintExtractor.swift`、`windows/Asr/AcousticHintExtractor.cs`。

### 4.1 统一对齐输入 `AlignedToken`（`HINT-1`）

每项含 `(id, peakFrame, protectedByHotword)`，前置跳过开头 `<|…|>` 特殊标签：

1. **贪心路径**：连续相同非 blank token 合并，取区间内非 blank 优势最大帧 $\text{peakFrame} = \arg\max_t (x_t[\text{id}] - x_t[0])$（同分取最早），`protectedByHotword = false`。
2. **热词束搜索胜出路径**：用单路径 Viterbi 对胜出序列做 CTC 强制对齐（仅读 $x_t[0]$ 与 $x_t[y_i]$，`UInt8`/`byte` 回溯表 + 带宽裁剪）取各 token `peakFrame`；同时用 `ContextGraph` 线性步进标记命中区间 `protectedByHotword = true`。

### 4.2 Token 静态属性与单帧扫描（`HINT-2` / `HINT-3`）

预计算静态属性：`isExcluded`（id 0–2/空/`<|…|>`）、`stripped`（去 `▁`）、`hasLeadingSpace`、`isSubstantive`（实字，过滤纯标点/符号）、`isCJKChar`、`isASCIIWordPart`、`isASCIIConnector`（`-`/`'`/`.`/`_`）、`isPureFiller`（`{"呃","嗯","啊","额","哦","噢","唉","哎"}`）。

对每个 `!protectedByHotword && isSubstantive && !isPureFiller` 的核心帧 $t$：
- 计算 $\Delta(t, k) = x_t[y] - x_t[k] \le \tau$（256 token 分块 `vDSP_maxv` / `Vector<float>` 粗筛，跳过整块最大值低于 $s_y - \tau$ 的块）；
- 丢弃与 1-best `stripped` 相同或纯 ASCII 仅大小写不同的候选，过滤单汉字 target 的纯单字母 ASCII 噪声；
- 按 $(\Delta\text{ 升序}, \text{token id 升序})$ 维护 `frameTopK = 4`，去重后留最多 3 个。

### 4.3 词/段组装、锚点消歧与输出排序（`HINT-4`）

1. **英文完整词单元**：连续 `isASCIIWordPart`（含内部无空格连接符 `-`/`'`/`.`/`_`）归为同一词；选词内 $\min\Delta$ 最小的至多 2 个低置信度子词做笛卡尔积拼完整词，去大小写等价项，取前 3 个。
2. **连续低置信度汉字簇**：相邻低置信度 `isCJKChar` 合并（单簇最多 3 字，超 3 贪心切分）；长度 2–3 做 `(1-best ∪ 前 2 备选)` 联合组合，过滤 $\sum\Delta > 1.5\tau$，取前 3 个。
3. **单汉字上下文锚点扩展**：优先吸收未被占用的**高置信度**相邻汉字（右优先于左，不跨标点/英文边界；双侧低置信度时回落既有「未占用右→未占用左→右→左」顺序）；若 2 字片段在整句出现 ≥ 2 次，向另一侧再扩 1 字（上限 3 字）。
4. **排序与截断**：按 `(bestMargin 升序, 起始下标升序)` 硬截断保留前 **5 处**，再改按**原文起始下标升序**重排输出。

### 4.4 现行参数（`AcousticHintExtractor.Parameters`，不入 `config.yaml`）

| 参数 | 现行值 | 含义 |
| --- | --- | --- |
| `marginThreshold` ($\tau$) | **`1.15`** | 单帧备选采纳的 logit 分差上限（双端源码与单测一致） |
| `maxHintsPerUtterance` | `5` | 全句提示处数硬上限 |
| `maxAltsPerHint` | `3` | 单处备选数硬上限 |
| `maxMergedCJKLength` | `3` | 连续低置信度汉字最大合并字数 |
| `jointMarginMultiplier` | `1.5` | 合并簇联合分差上限系数（`1.5 × τ`） |
| `frameTopK` | `4` | 单帧粗筛保留数 |

---

## 5. 接口、Prompt 协议与可观测性（`HINT-5`–`HINT-7`）

### 5.1 引擎与词汇联动（`HINT-5`）

- `SenseVoiceEngine` 复用私有 `runInference` 实现 `recognize` 与 `recognizeWithHints`；`LocalASRSession` 仅在 `llmCorrector != nil` 的 `finalize` 调用 `finalizeWithHints()`。
- 经 `VocabularyReplacer.reconcileHints(_:inReplacedText:)` 过滤已替换/精确 `term` 片段、对备选过一遍替换并剔除含 `<`/`>`/换行的异常串。

### 5.2 `correction.md` 与 `userMessage`（`HINT-6`）

- 三份 `correction.md`（`macos/`、`windows/`、`client-server/`）`## 总原则` 第 5 条已同步为：
  > `- 若用户消息含 <asr_hints>，其中只是识别引擎的次优声学参考，多数情况下原文已经正确：只有当原文在上下文中明显不通顺或存在错别字、且备选明显更通顺时才采纳；原文已经通顺、或备选涉及无法确认的人名/专名时一律保留原文；采纳局部替换时严禁删改前后相邻字词，也不要输出该标签。`
- `userMessage` 拼接顺序：`<glossary>`（可选）→ `<asr_hints>`（可选，每行 `「surface」可能是：alt1 / alt2`）→ `<asr_text>`；空 hints 逐字节不变。
- `fewShotMessages` 末尾已追加第 9 组正反合一示例；`parseOutcome` 先剥离成对 `<asr_hints>`/`<glossary>` 回显，若残留未闭合标签直接回落原文。

### 5.3 度量与隐私（`HINT-7`）

- `DictationMetrics.summaryLine()` 末尾追加 `asr_hints=<数量|->`（零 `String` 存储属性）；提取耗时计入 `decode_ms`。
- 常规日志绝不记录 hint 内容；需要文本级效果观察与 Prompt 回归重放时使用 [trace-log.md](trace-log.md) 中的 `llm.trace_log`（默认关闭）。

---

## 6. 离线评测、共享夹具与待完成校准（`HINT-0` / `HINT-8`）

- **共享夹具**：`macos/Tests/VoiceTyperTests/Fixtures/asr_hints_cases.json`（11 例，覆盖全高置信度空输出、单字锚点、重复单字 3 字扩展、2–3 字簇与超长簇切分、英文 BPE 组装、标点/blank/填充词过滤、5 处×3 备选截断、热词区间保护、峰值核心帧选择），双端测试工程同步校验。
- **离线评测脚本**：`macos/scripts/eval_asr_hints.py` 支持 `--mode oracle`（扫描 $\tau$ 对比 B1/B2 召回与假阳性）、`--mode llm`（对比 Baseline vs Exp-B1/B2）、`--mode trace-summary` 与 `--mode replay`（读取 `correction_trace.jsonl` 重放 Prompt）。
- **待完成校准目标（Go / 调参参考门槛，须用真实麦克风录音、严禁 TTS 替代）**：困难集剩余错误消减率 ≥ 15%、净收益比（修对 : 误改）≥ 3 : 1、干净集误改率增量 ≤ 0.3%、标签回显 0 次、平均输入增量 ≤ 50 tokens。

---

## 7. 已否决方案

| 方案 | 否决理由 |
| --- | --- |
| 整句 Top-3 N-best | 纯 CTC 长句易被标点/语气词占满、token ×3、小模型易缝合噪声 |
| 裸单字提示（无上下文锚点） | 句中重复字无法定位，易误改同名正确字 |
| 将 `<blank>` 暴露为备选 | 诱导模型随意删字，违反 `correction.md` 保守删词原则 |
| 全词表 Softmax + 熵门限 | 同帧后验比与 logit 差 $\Delta$ 等价，免去每帧 25,055 次 `exp()` |
| 预览阶段提取 / 新增主开关 | 预览无消费者；普通用户无法理解声学备选阈值 |
