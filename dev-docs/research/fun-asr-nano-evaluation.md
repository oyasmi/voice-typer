# Fun-ASR-Nano 模型选型决策备忘

[← 调研索引](README.md) · [macOS 架构总账](../../macos/DESIGN.md) · [Windows 架构总账](../../windows/DESIGN.md)

- **调研与决策日期**：2026-10-23
- **适用范围**：`macos/`、`windows/` 本地一体化桌面应用（不涉及 `client-server/`）
- **结论**：**暂缓引入 Fun-ASR-Nano，双端继续唯一内置 SenseVoice-Small（ONNX int8），不新增可选模型或下载入口。**
- **证据范围**：官方模型卡、技术报告、部署仓库文档与仓库既有 M4 性能基线；未执行本项目语料实测对照。

---

## 1. 核心对比

| 维度 | 现行 SenseVoice-Small（int8 ONNX） | Fun-ASR-Nano-2512（0.8B） |
| --- | --- | --- |
| 架构与参数 | 非自回归语音编码器 + CTC（~234M） | 语音编码器 + 适配器 + Qwen3-0.6B 自回归生成（~800M，3.4×） |
| 语言覆盖 | 普通话、粤语、英语、日语、韩语 | 中、英、日及更多中文方言/口音（基础版不含韩语；多语种需另评 MLT 版） |
| 模型文件体积 | **~241 MB**（权重 241,216,270B + 词表） | **~0.95–1.28 GB**（sherpa-onnx int8 ~1 GB；GGUF Q4 ~954 MB / Q8 ~1.28 GB） |
| 桌面 CPU 推理参考 | M4 实测：加载 ~0.9s，1s 21ms、5s 61ms、15s 166ms、30s 262–397ms，常驻 ~510 MB | 公开 CPU 示例：i7-1165G7 Q4 8s 块 ~880ms（RTF 0.11）；sherpa int8 7s 示例 1.15s（RTF 0.165）；均非本机同条件实测 |
| 普通话参考 CER | 官方原生运行时 184 条评测：**8.01%** | 同评测：**8.30%**（未展示对常规普通话的显著优势） |
| 与现行管线契合度 | 已深度集成 9s 预览滚窗、句间固化、CTC 热词偏置与 `<asr_hints>` | 需重写自回归解码、KV cache、长音频分段、取消、预览与热词机制（双端同步） |

---

## 2. 暂缓引入的四条核心理由

1. **分发与存储成本放大约 4 倍**：常见本地量化部署需 ~1 GB 模型文件，大幅抬高首次启动下载成本、磁盘占用与常驻/峰值内存。
2. **实时预览与响应体验未经证实**：VoiceTyper 依赖高频率窗口预览（9s 滚窗 + 200ms 停口补刷）与松键低延迟终稿；自回归解码耗时受输出 token 数影响，公开 CPU 数据不足以证明能维持现有跟嘴体验。
3. **常规普通话收益尚无实证**：官方 Nano 模型卡缺少与 SenseVoice-Small 的直接对照，而官方原生运行时 184 条普通话评测中 Nano 的 CER（8.30%）还略高于 SenseVoice（8.01%）。
4. **双端迁移复杂度高**：CTC logits 契约无法直接复用，需在 macOS（Swift）与 Windows（C#）同步重做解码器、预览语义、中止机制、热词方案与双端金标准验收。

---

## 3. 重启评估门槛

仅在满足以下条件之一时重新立项评估（先做独立离线验证，不直接加用户开关或换默认模型）：

1. 真实用户反馈中，方言、重口音或复杂中英混说成为现有词汇与校对体系无法解决的主要短板；
2. 出现面向 Apple Silicon / Windows x64 & arm64 的可复现低延迟轻量部署（完整模型体积与延迟显著改善）；
3. 在同一真实听写语料（短句 + 30–120s 长录音）、同一硬件与一致计时边界下，测得具有实际意义的准确率收益（例如目标场景错误率相对下降 15%–20%）且首字预览、松键耗时、内存与功耗均满足桌面常驻要求。

---

## 4. 主要参考来源（查阅于 2026-10-23）

- [FunAudioLLM/Fun-ASR-Nano-2512 模型卡](https://huggingface.co/FunAudioLLM/Fun-ASR-Nano-2512) · [FunASR 原生运行时与 BENCHMARKS.md](https://github.com/modelscope/FunASR/blob/main/runtime/llama.cpp/BENCHMARKS.md)
- [sherpa-onnx Nano 预训练文档](https://k2-fsa.github.io/sherpa/onnx/funasr-nano/pretrained.html) · [Fun-ASR-Nano-GGUF 模型卡](https://huggingface.co/FunAudioLLM/Fun-ASR-Nano-GGUF) · [DakeQQ ASR-ONNX](https://github.com/DakeQQ/Automatic-Speech-Recognition-ASR-ONNX)
- [SenseVoice 技术报告](https://arxiv.org/html/2407.04051v2) · [Fun-ASR Technical Report](https://arxiv.org/html/2509.12508v4)
