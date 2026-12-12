# 技术调研与专项分析

这里记录 VoiceTyper 在模型选型与分发打包方面的调研结论、实测数据与取舍边界，用于避免后续重复调研或推翻已有决策。

## 调研索引

| 文档 | 日期 | 结论摘要 |
| --- | --- | --- |
| [Fun-ASR-Nano 模型选型决策备忘](./fun-asr-nano-evaluation.md) | 2026-10-23 | **暂缓引入**，双端一体化应用继续唯一内置 SenseVoice-Small（int8 ONNX），不新增可选模型或下载入口 |
| [Windows 分发体积检查与瘦身记录](./windows-packaging.md) | 2026-09-30 | 现行采用框架依赖发布（`.NET 10 Desktop Runtime`）+ `PublishReadyToRun=true` + 精简 `NAudio.Wasapi`，较旧自包含包大幅瘦身；保留官方 ORT 1.24.2 |
