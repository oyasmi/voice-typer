# 技术调研与专项分析

这里记录 VoiceTyper 在模型选型、分发打包、性能剖析等方面的调研过程、实测数据与取舍结论，用于避免后续重复调研或推翻已有决策。

## 调研索引

| 文档 | 日期 | 结论摘要 |
| --- | --- | --- |
| [Fun-ASR-Nano 模型选型调研](./fun-asr-nano-evaluation.md) | 2026-10-23 | **暂缓引入**，双端一体化应用继续唯一内置调优后的 SenseVoice-Small，不新增可选模型或下载入口 |
| [Windows 分发体积检查与瘦身记录](./windows-packaging.md) | 2026-09-30 | 改为框架依赖发布（`.NET 10 Desktop Runtime`）+ 精简 NAudio 引用，x64 解压体积由 135.59 MiB 降至 15.54 MiB（缩小 88.54%）；保留官方 ORT 1.24.2 与 ReadyToRun |
