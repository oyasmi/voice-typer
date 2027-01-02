# VoiceTyper · 自定义词汇与 CTC 热词偏置规格（macOS + Windows）

[← Spec 索引](../README.md) · [macOS 架构总账](../../../macos/DESIGN.md) · [Windows 架构总账](../../../windows/DESIGN.md) · [R8 规格](../001-ux-r8/design.md)

| 项 | 内容 |
| --- | --- |
| 状态 | **双端已实施（3.6.0 发布，3.6.1 收敛参数），四档偏置参数待真实录音校准**。算法、配置与两份共享夹具已双端对齐，详见双端 `DESIGN.md` §6 |
| 适用平台 | **macOS**（Swift 6）与 **Windows**（.NET 10）双端同步 |
| 取代 | 原 `001-ux-r8` 的 `R8-F1`（自定义词汇），在其确定性替换与 LLM 词表两层之上新增 CTC 解码期热词偏置主力层 |
| 编号 | `VOC-<序号>`（`VOC-1`–`VOC-11`），已定决策 `VOC-D1`–`VOC-D9` |

> **证据口径**：**S** = 源码或模型文件可直接证明；**C** = 结合 API / 算法契约确认；**V** = 待验证；**E** = 估算。§5.6 偏置参数仍属 **E**，尚未经真实录音批量校准。

---

## 1. 背景、目标与非目标

### 1.1 问题与目标

SenseVoice-Small 无内置热词输入（不像 SeACo-Paraformer），专有名词常出现同音别字（张三丰→张三峰）、英文拆分/大小写错（VoiceTyper→voice typer）、跨文字音译（Claude→克劳德）或 ITN 数字转换（三体→3体）。目标：

1. **离线零网络依赖**地修正高频人名、产品名与术语（不依赖默认关闭的 LLM 校对）；
2. 用户只需写正确写法，可选写「听起来像」，不穷举错法；
3. **没听到的不硬塞**：仅在声学门限内生效，不误改无关文本；
4. 录音预览与终稿一致生效；未配置词汇时行为**逐字节不变**。

### 1.2 非目标

- 不换模型、不重新导出 ONNX、不引入外部语言模型；
- 不从前台应用事后编辑自动学习（持续读屏隐私与复杂度均不可接受）；
- 不做拼音模糊匹配（见 §11）。

---

## 2. 已定决策（`VOC-D1`–`VOC-D9`）

| # | 决策 | 结论 |
| --- | --- | --- |
| VOC-D1 | 主力机制 | **CTC 解码期热词偏置**（前缀束搜索 + Aho–Corasick 上下文图）；确定性替换与 LLM 词表为辅助层。 |
| VOC-D2 | 用户数据模型 | 单一词汇表，每条 = `term`（正确写法）+ 可选 `aliases`（听起来像 / 常被认成），三层共用。 |
| VOC-D3 | `aliases` 语义 | **同时参与 CTC 偏置与确定性替换**：先在声学层稳定到 alias，再替换成 term（支撑跨文字如 克劳德→Claude）。 |
| VOC-D4 | 识别契约 | 词表为空或 `bias == off` 时走原有贪心解码，金标准输出逐字节不变；有词表且开启偏置时整句走束搜索。 |
| VOC-D5 | 偏置强度 | 全局 4 档：`off` / `light` / `standard`（默认）/ `strong`，不提供逐条强度。 |
| VOC-D6 | 短词过滤 | 原样合写变体最优切分仅 **1 个 token** 的写法不参与 CTC 偏置（记 `tooShort`），仅参与替换与 LLM 词表。 |
| VOC-D7 | 拼音模糊匹配 | **不做**（§11）。 |
| VOC-D8 | 容量硬上限 | 最多 **200 条**；每条 `aliases` ≤ **10 个**；`term` / `alias` ≤ **50 字符**。 |
| VOC-D9 | 隐私红线 | 词汇仅存 `config.yaml`；日志与度量只记条数、命中数与耗时，**绝不记录任何词条文本**。 |

---

## 3. 总体处理链与 `tokens.json` 结构

```text
音频 → fbank → LFR/CMVN → ONNX → ctc_logits
  → ① CTC 偏置解码（空表/off = 贪心）→ TextPostprocessor（识别金标准，不变）
  → ② VocabularyReplacer.apply（LLM 之前）
  → ③ 可选 LLM 校对（日常听写附 <glossary>；改写与回复不外发词表）
  → ④ OutputFormatter.formatForOutput：VocabularyReplacer.apply（幂等）→ R8-F2 中英文空格 → 上屏
```

`tokens.json`（25,055 条，**S**）：汉字全为单字无 `▁`（10,123 个）；英文为区分大小写的 SentencePiece BPE（`▁` 标词首）；单字符 ASCII 字母/数字/常用符号齐全；特殊 token `<|…|>` 从 id 24884 起；blank 为 id 0（`<unk>`）。

---

## 4. 配置 Schema（`VOC-1`）

```yaml
vocabulary:
  bias: standard            # off | light | standard | strong，未知值回落 standard
  entries:
    - term: "张三丰"
    - term: "Claude"
      aliases: ["克劳德"]
    - term: "VoiceTyper"    # 大小写/空格/连字符变体自动匹配，无需手写 alias
```

**校验规整（`validated()`）**：越界截断并仅记条数 warning——`term` 去首尾空白、内部空白折为单半角空格、空串丢弃、超 50 截断；`aliases` 规整去空去重（不区分大小写）、去掉与 `term` 同名项、超 10 截断；重复 `term` 合并 `aliases` 并保留首次写法；总条数超 200 截断；手写 YAML 兼容 `- 张三丰` 与 `aliases: "克劳德"` 简写。

---

## 5. 识别层：CTC 热词偏置（`VOC-2`–`VOC-6`）

### 5.1 模块边界（`VOC-2`）

双端对称模块（`ASR/Hotword/` / `Asr/Hotword/`）：`HotwordCompiler`、`ContextGraph`（不可变可共享）、`CTCPrefixBeamSearch` / `CtcPrefixBeamSearch`。词表前缀树懒构建并复用；`setVocabulary` 仅在 `asrQueue` / `AsrPump` 同步编译并返回 `HotwordCompileReport`（`bias == off` 时仍出报告但不建图）；`DecodeStats` 记录 `mode`（`greedy`/`beam`）、`hotwordHits` 与解码耗时。

### 5.2 热词编译（`VOC-3`）

1. **原始串变体**：按连续 ASCII 字母数字 / 单汉字假名谚文 / ASCII 标点（`. - + @ # _`）切运行段（空格仅作分隔）；空格后 ASCII 段前加 `▁`，**串首或汉字后**同时生成带/不带 `▁` 两种；ASCII 段内部在 `小写→大写` / `字母↔数字` 处生成拆词变体并补 `▁`；结合原样 / 全小写 / 首字母大写，按「原样合写 → 原样拆词 → 小写拆词 → 小写合写 → 首字母大写（合写/拆词）」（每种先带 `▁` 后不带 `▁`）优先级去重，**每个写法最多 8 条**。
2. **DP 切分**：词表前缀树排除 id 0–2 与 `<|…|>`；求 token 数最少的前 2 优切分（同数优先首片段更长）；含词表外字符的变体作废。
3. **过滤与汇总**：原样合写最优切分仅 1 token → 整条写法记 `tooShort` 不入图（VOC-D6），否则过滤单 token 变体；全词表序列合计上限 **4000 条**，超出按序截断并记 warning；报告逐条标记 `biased` / `tooShort` / `unsupportedCharacters` / `truncated`。

### 5.3 Aho–Corasick 上下文图与打分（`VOC-4`）

节点记录 `depth` 与 `isEnd`。假设携带 `(node, committed, anchorDepth, hits)`，设相对当前已锁定前缀锚点深度的暂存增量 $\Delta S(\text{node}, \text{anchorDepth}) = b \times \min(\max(0, \text{depth}(\text{node}) - \text{anchorDepth}), D_{\max})$（$D_{\max}=4$），当前偏置 $\text{bias} = \text{committed} + \Delta S(\text{node}, \text{anchorDepth})$：

```text
if node 有子节点 k:  node' = child(node, k); anchorDepth' = anchorDepth
else:                node' = AC 失配链首个有 k 子节点的后继（否则 root）; anchorDepth' = 0
if node'.isEnd:      committed' = committed + ΔS(node', anchorDepth'); anchorDepth' = depth(node'); hits' = hits + 1
```

语义：匹配中逐 token 加暂存分 `b`（任意单段未锁定路径上限封顶 $4b$），**中途失配全部撤回暂存分**，完整匹配后锁定进 `committed` 并推进 `anchorDepth`，使继续延伸的嵌套长热词（如前缀 4 字词已命中后继续匹配 6 字扩展词）后半段仍可获得正常增量偏置；束搜索终稿撤回未完成暂存分，`final = 声学分 + committed`。

### 5.4 带偏置前缀束搜索（`VOC-5`）

- 帧归一化：$\ell_t[k] = x_t[k] - \max_j x_t[j]$（数学上免 log-softmax，`Double` 累加器）。
- 开头 `<|…|>` 标签帧按贪心取值，束搜索中排除特殊 token 与 id 0–2。
- 候选集（blank 常在）：$C_t(h) = \{k \in \text{TopK}_t \cup \text{RootChildren} \cup \text{Children}(h.\text{node}) \cup \{\text{last}(h)\} : \ell_t[k] \ge -G\}$；按 256 token 分块向量化扫描（`vDSP_maxv` / `Vector<float>`），且采用双缓冲零逐帧分配。
- 精确跳帧：若 $x_t[0] - \max_{k \ge 1} x_t[k] > G$，全假设仅做 blank 扩展。
- 标准对数域 CTC 扩展（重复 token 必须隔 blank），按 `rank = total + bias` 保留前 `B` 个（同分按前缀 token id 字典序保确定性）。

### 5.5 声学直觉与四档参数（`VOC-6`）

热词胜出近似条件：$\sum(\text{各 token 声学分差，均} \le G) < b \times \min(n, D_{\max})$。固定参数：`B = 8`、`TopK = 10`、`Dmax = 4`，集中定义在 `CTCPrefixBeamSearch.Parameters`（不入 `config.yaml`）：

| 档位 | `b`（每 token 偏置） | `G`（声学门限） |
| --- | --- | --- |
| 轻（`light`） | `0.75` | `2.0` |
| 标准（`standard`，默认） | `1.25` | `2.0` |
| 强（`strong`） | `1.75` | `4.0` |

*注：3.6.1 已从初版 `(1.0/4.0, 1.5/5.0, 2.5/7.0)` 收敛至上表以抑制无关句子误触发，但仍属 **E**，待真实录音离线校准。*

### 5.6 安全阀与回退

- 束搜索内部异常：记错并回退贪心结果，听写不失败。
- 零命中或纯弱峰保护：胜出路径 `hotwordHits == 0`，或去掉开头标签后无任何普通 token 达到帧最高且超过 blank 时，复用已算 `nonBlankMaxima` 回退贪心（避免二次 25,055 维扫描），命中数记 0，`decode_mode` 仍记 `beam`。

---

## 6. 文本层：确定性替换（`VOC-7`）

`VocabularyReplacer`（双端纯函数值类型）为每条的 `term` 与每个 `alias` 编译模式（目标均为 `term`）：

- **含汉字 / 假名 / 谚文**：按运行段拼接，汉字与 ASCII 段交界允许 `0–1` 空白，其余逐字匹配。
- **纯 ASCII 段**：不区分大小写，两端要求不邻接 `[A-Za-z0-9]` 词边界，拆词处及原空格/连字符处允许 `[\s\-]?`（如 `VoiceTyper` 匹配 `voice typer` / `Voice-Typer` / `voicetyper`）。

**匹配与幂等规则**：
1. 在原文全量查找后，按「起点升序 → 同起点最长 → 同起同长 `term` 优先于 `alias`」贪心不重叠选取；
2. 汉字写法换成英文 `term` 时若紧邻 ASCII 字母数字则补一个半角空格（防 `克劳德code`→`Claudecode`）；
3. 重复至不动点（上限 4 轮），借助 `term` 自我保护保证**不链式替换**且满足硬性幂等 `apply(apply(x)) == apply(x)`。

---

## 7. LLM 层：词表提示（`VOC-8`）

- 仅用于**日常智能校对**（改写与回复不外发词表，见 `AS-D8`）：将去重后的 `term` 列表（清理 `<`/`>`/换行，不含 `aliases`）放在末条 `user` 消息的 `<glossary>…</glossary>` 中、`<asr_text>` 之前，保持 system prompt 与 few-shot 前缀缓存稳定；词表为空时逐字节不变。
- `correction.md` 双端同步（`macos/`、`windows/`）。

---

## 8. 界面、可观测性与隐私（`VOC-9` / `VOC-10`）

- **设置页「词汇」**：支持全局四档识别偏向（含帮助说明）、词条表格（写法 / 听起来像 / 编译状态列 `✓` / `⚠` / `—`）、搜索、导入/导出、「从最近结果添加…」（选错段预填生成 `term + alias`）与离线「试一试替换」沙盒。macOS 即时保存（听写中禁用编辑），Windows 进统一草稿「保存并应用」。
- **零文本日志与度量**：编译日志只记 `entries / sequences / biased / too_short / unsupported / 耗时`；`DictationMetrics` 追加 `decode_mode`、`vocab_hits`、`decode_ms`（继续保持零 `String` 存储属性）。

---

## 9. 共享夹具与测试（`VOC-11`）

- **共享夹具（`macos/Tests/VoiceTyperTests/Fixtures/`，双端共用）**：
  - `vocabulary_cases.json`：替换规则、词边界、幂等与防链式替换用例；
  - `ctc_hotword_cases.json`（27 例）：近分召回、门限拒绝、部分匹配不泄漏、重复 token 隔 blank、开头标签帧贪心、跳帧一致性、共享前缀弱尾字、blank 误插与贪心回退。
- **金标准回归**：空词汇逐字通过既有回归；配置 50 条无关词汇（强档）时输出与本机贪心逐字一致。
- **离线参数校准（Opt-In）**：`HotwordEvaluationTests`（`VT_HOTWORD_EVAL_DIR` 触发，不进 CI）以「标准档误触发为 0、召回尽量高」校准 §5.5 参数。

---

## 10. 实施状态摘要

双端四阶段（核心引擎与共享夹具、macOS 界面、LLM 词表与从最近结果添加、Windows 移植与词汇页）已于 3.6.0–3.6.1 全部落地。剩余未闭环项：① 真实口述录音离线参数校准；② Windows 端 `S-2` 连字符交替词条线性 NFA 匹配同步（见 [windows-review-history.md](../../reviews/windows-review-history.md)）。

---

## 11. 已否决方案

| 方案 | 否决理由 |
| --- | --- |
| 只靠 LLM 校对 | 默认关闭、需联网、增加 0.5–2s 延迟、对预览无效，仅留作第三层 |
| 只靠替换表 | 需预知全部错法、短 alias 易误伤，仅留作第二层 |
| 拼音模糊匹配 | 无声学证据、短词撞音误触发不可控，被带声学门限的 CTC 偏置全面覆盖 |
| 换用 SeACo-Paraformer 等模型 | 破坏 SenseVoice 多语种/标点/ITN 与双端共享夹具体系 |
| N-gram 浅融合 / 逐条强度开关 / 前台自动学习 | 额外资源复杂度高 / 用户难理解 / 持续读屏违反隐私定位 |
