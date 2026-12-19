# Qwen3-ASR-0.6B 模型选型评估备忘

[← 调研索引](README.md) · [Fun-ASR-Nano 备忘](fun-asr-nano-evaluation.md) · [macOS 架构总账](../../macos/DESIGN.md) · [Windows 架构总账](../../windows/DESIGN.md)

- **调研与决策日期**：2026-12-19
- **适用范围**：`macos/`、`windows/` 本地一体化桌面应用
- **结论**：**暂缓直接替换 SenseVoice-Small 作为唯一默认内置模型**，双端继续唯一内置 SenseVoice-Small（ONNX int8）；将 Qwen3-ASR-0.6B 列为未来“按需下载可选高精增强引擎”的头号候选，待触发评估门槛并完成同硬件语料实测后再决策。
- **证据范围**：官方模型卡、技术报告（`arXiv:2601.21337`、`arXiv:2407.04051`）、上游仓库公开议题与端侧部署项目基准数据（`sherpa-onnx`、`mlx-qwen3-asr`），结合本仓库既有 M4 性能基线与双端架构契约；**未执行本项目真实听写语料与目标硬件的同条件实测对照**。

---

## 1. 血缘关系、发布时间与背后团队

SenseVoice-Small 与 Qwen3-ASR-0.6B 同属**阿里巴巴通义实验室（Tongyi Lab）**体系，但并非同一代码基线的直接升级，而是**两个并行子团队、两代不同技术范式**的代表：

| 维度 | SenseVoice-Small（现行） | Qwen3-ASR-0.6B | *(参照)* Fun-ASR-Nano-2512 |
| --- | --- | --- | --- |
| **背后团队** | **通义语音团队**（原达摩院语音实验室，FunASR / FunAudioLLM） | **通义千问团队（Qwen Team）**（Qwen-Audio / Qwen-Omni 多模态线） | 通义语音团队（FunAudioLLM） |
| **开源发布时间** | **2024-07**（`arXiv:2407.04051`） | **2026-01-28**（`arXiv:2601.21337`；此前 2025-09 先推闭源 API `Qwen3-ASR-Flash`） | 2025 年底（`arXiv:2509.12508`） |
| **开源协议** | FunASR / 宽松开源 | **Apache 2.0** | Apache 2.0 |
| **技术路线** | 专用非自回归声学模型（SAN-M 编码器 + CTC） | 多模态 LLM 原生语音识别（源于 Qwen3-Omni：AuT 编码器 + Qwen3-0.6B 解码器） | 语音编码器 + 适配器 + Qwen3-0.6B 解码器 |

**关系小结**：通义语音团队与 Qwen 团队均在 2025–2026 年转向以 **Qwen3-0.6B** 作为端侧自回归解码底座；相较 Fun-ASR-Nano，Qwen3-ASR-0.6B 依托 Qwen3-Omni 更大规模的多语种/方言训练，在精度覆盖与端侧社区生态（`sherpa-onnx`、`mlx-qwen3-asr` 等）上明显更成熟。

---

## 2. 架构、参数与识别效果对比

> **参数量注意**：名称中的 `0.6B` 指 Qwen3 文本解码器规格；算上 ~180M 的 AuT 语音编码器（18 层、`d_model=896`）与投影层后，**实际总参数量约 938M（~0.94B）**，约为 SenseVoice-Small（~234M）的 **4 倍**。

| 维度 | SenseVoice-Small（ONNX int8） | Qwen3-ASR-0.6B |
| --- | --- | --- |
| **架构范式** | 非自回归（Encoder-only + CTC） | 自回归（Conv2D + 18 层 AuT Encoder + 28 层 Qwen3 Decoder，GQA 16/8，词表 151,936） |
| **实际总参数量** | **~234M** | **~938M** |
| **语种与方言** | 5 语种（普通话、粤语、英语、日语、韩语） | **52 种语言与方言**（30 语种 + 22 种中文方言/口音、多地区英语口音） |
| **标点与 ITN** | 原生自带 | 原生 LLM 生成，长句语法连贯性更自然 |
| **附加能力** | 情感识别、音频事件检测（笑声/掌声等） | 统一流式/离线、强噪声与歌声鲁棒、Prompt 上下文偏置；另配 `Qwen3-ForcedAligner-0.6B` |
| **热词与纠错机制** | 帧级 CTC logits → `CTCPrefixBeamSearch` 热词偏置 + `<asr_hints>` 声学备选 | Prompt 上下文注入；无帧级 CTC logits |

### 公开标准集精度对照（CER% / WER%，越低越好）

数据引自原论文 `arXiv:2407.04051` 与 `arXiv:2601.21337`（两篇论文文本归一化口径可能存在细微差异，且为全精度/原版评测而非端侧量化后实测，仅作趋势参考）：

| 数据集 / 子集 | 语种与场景 | SenseVoice-Small | Qwen3-ASR-0.6B | 相对降幅参考 |
| --- | --- | :---: | :---: | :---: |
| **AISHELL-2** (`test_ios`) | 干净普通话（CER） | 3.80% | **3.15%** | ~17% |
| **WenetSpeech** (`test_net`) | 网络/复杂中文（CER） | 7.84% | **5.97%** | ~24% |
| **WenetSpeech** (`test_meeting`) | 会议/远场中文（CER） | 7.44% | **6.88%** | ~7.5% |
| **LibriSpeech** (`test-clean`) | 干净英文（WER） | 3.15% | **2.11%** | ~33% |
| **LibriSpeech** (`test-other`) | 噪声/口音英文（WER） | 7.18% | **4.55%** | ~37% |

### 公开反馈中的已知边界

1. **热词注入复读风险**：`QwenLM/Qwen3-ASR` 上游议题（如 `#140`、`#321`）反映，0.6B 模型在上下文直接传入平铺词表时，遇到近音或弱语音易触发“热词列表复读/回声循环”，需要语义前缀包装与复读检测回退。
2. **静音与底噪幻觉**：自回归 LLM 解码器在纯静音或强底噪音频上存在无中生有或重复输出风险，强依赖前置 VAD 严格剔除静音段。
3. **流式分块边界重复**：2s 分块伪流式模式在边界处可能产生重复字或上下文截断，需要额外交叠去重与状态维护。

---

## 3. 部署模式、体积与端侧性能对比

> **口径澄清**：官方公布的“~92ms TTFT、128 并发下 1 秒处理 2,000 秒音频”是**服务端 GPU + vLLM 高并发吞吐指标**，不可等同于本地桌面单请求 CPU 延迟。

| 维度 | SenseVoice-Small（ONNX int8，现行） | Qwen3-ASR-0.6B（`sherpa-onnx` int8，双端 CPU） | Qwen3-ASR-0.6B（MLX 5-bit，仅 macOS） |
| --- | --- | --- | --- |
| **磁盘下载体积** | **~241 MB**（权重 241,216,270 B + 词表） | **~986 MB（~1 GB）**（`conv_frontend` ~44 MB + `encoder.int8` ~182 MB + `decoder.int8` ~756 MB + tokenizer） | ~0.6–0.8 GB（依量化位宽） |
| **运行内存占用** | **~510 MB**（M4 实测常驻，已启 `disable_prepacking`） | **~1.5–2.0 GB**（含权重与解码 KV Cache） | **~1.03 GB**（公开实测峰值 RSS） |
| **端侧速度（RTF）** | M4 实测：1s 21ms、5s 61ms、15s 166ms、30s 262–397ms（**RTF ~0.01–0.02**） | 公开多核 x86 CPU 基准：**RTF ~0.14–0.25**（4 线程约 0.20，10s 音频约 ~2s；随输出 token 数线性增长） | Apple Silicon Metal 公开基准：**RTF ~0.014**（~70× 实时） |
| **高频实时预览契合度** | 极高：单次非自回归前向，9s 滚窗 + 200ms 停口补刷极轻 | 偏吃力：自回归逐 token 解码，Windows 无独显 CPU 上高频预览易拖慢响应并触发风扇 | 较流畅，但需额外处理分块边界去重 |
| **跨平台运行时统一性** | 双端同源 **ONNX Runtime 1.24.2**（Swift C API + C#） | 可留在 ORT，但需双端同步实现三段图推理与 KV Cache 自回归解码 | **仅限 Apple Silicon**；Windows 无法复用，须另配 ORT CPU / DirectML / `llama.cpp` |

---

## 4. 暂缓直接替换的四条核心理由

1. **轻量常驻定位与分发成本翻 4 倍**：VoiceTyper 默认 `preload_on_launch = true` 且 `idleUnloadMinutes = 0`（开机常驻不卸载）。ONNX int8 版 Qwen3-ASR-0.6B 下载体积近 1 GB、常驻/峰值内存约 1.5–2 GB，大幅抬高首次启动门槛与桌面常驻资源压力。
2. **Windows 纯 CPU 实时预览与松键体验承压**：本项目承诺双端无独显可用，并依赖 50ms VAD + 200ms 停口补刷 + 9s 滚窗实时预览与低延迟终稿；在多核 x86 CPU 上 RTF ~0.15–0.25 且耗时随输出字数线性增长，难以维持与 SenseVoice-Small 同等级的跟嘴响应。
3. **既有 CTC 专属能力与金标准契约失效**：当前双端共享的 `CTCPrefixBeamSearch` 热词偏置与 `AcousticHintExtractor`（`<asr_hints>` 低置信度声学备选）均深度绑定 CTC 帧级 logits；切换自回归模型后两套机制均需推倒重做，且 0.6B Prompt 热词目前存在复读风险。
4. **双端架构分裂或迁移成本高**：若坚持双端统一 ORT，需在 Swift 与 C# 同步重写编码器/解码器三段图、KV Cache、BPE Tokenizer、流式去重、静音防幻觉与在飞推理中止；若在 macOS 上单独引入 MLX 换取高速，则会打破双端统一运行时基线与共享测试夹具契约。

---

## 5. 重启评估门槛与后续演进建议

相较此前评估的 Fun-ASR-Nano，Qwen3-ASR-0.6B 的**多语种/方言与英文精度优势显著，且 Apple Silicon MLX 路线已展现出接近实用线的速度（RTF ~0.014、~1 GB RSS）**。未来若满足以下任一条件，建议按“**可选按需下载的高精增强引擎**（而非替换默认轻量底座）”方向立项，先做零侵入离线实测再决策：

### 触发门槛

1. **明确的产品场景扩张**：需要重点支持 22 种中文方言、重口音英文、50+ 多语种，或服务不愿接入云端 LLM 校对但要求更高纯离线准确率的用户群；
2. **双端运行时策略放宽**：允许 macOS（Apple Silicon）独立引入 MLX / CoreML 后端，或 Windows 端出现成熟的低内存/低延迟端侧加速方案（如 DirectML / 4-bit 量化运行时）；
3. **同硬件实测达标**：在同一真实听写语料与目标硬件上，实测满足目标场景错误率相对下降 ≥ 15%–20%，且首字预览、松键终稿耗时、峰值内存与热词复读率均满足桌面常驻要求。

### 立项前的最小离线验证清单

在改动应用代码前，用独立脚本分别运行 `sherpa-onnx-qwen3-asr-0.6B-int8`（双端统一 ORT 基线）与 `mlx-qwen3-asr`（Apple Silicon 上限），对照现行 SenseVoice-Small int8：

- **测试样本**：涵盖 [speech_zh_en_mixed.wav](../../macos/Tests/VoiceTyperTests/Fixtures/speech_zh_en_mixed.wav)、常规中文短句（3–5s）、30–60s 长口述、纯静音/环境底噪、中英混说技术词与个人热词表；
- **必测指标**：统一文本归一化后的 CER/WER、首字与终稿端到端耗时（macOS M 系列 + 典型 Windows 无独显笔记本 CPU）、峰值 RSS 内存、连续 20 次热词注入的复读/幻觉发生率。

---

## 6. 主要参考来源（查阅于 2026-12-19）

- [Qwen/Qwen3-ASR-0.6B 模型卡（Hugging Face）](https://huggingface.co/Qwen/Qwen3-ASR-0.6B) · [QwenLM/Qwen3-ASR 仓库（GitHub）](https://github.com/QwenLM/Qwen3-ASR)
- [Qwen3-ASR Technical Report（arXiv:2601.21337）](https://arxiv.org/abs/2601.21337)
- [FunAudioLLM / SenseVoice Technical Report（arXiv:2407.04051）](https://arxiv.org/abs/2407.04051)
- [k2-fsa/sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx)（`sherpa-onnx-qwen3-asr-0.6B-int8` 打包与 CPU RTF 参考）
- [moona3k/mlx-qwen3-asr](https://github.com/moona3k/mlx-qwen3-asr)（Apple Silicon MLX 端侧推理参考）
