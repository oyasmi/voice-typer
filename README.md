<div align="center">

<img src="design/icon-candidates/candidate-02-speech-drop.png" width="116" height="116" alt="VoiceTyper 图标（语落成章）" />

# VoiceTyper

### 一键三用：听写 · 改写 · 回复

**本地离线的桌面语音助手** —— 录音不出电脑，不替换输入法，任何能打字或选中文字的地方都能直接说。

[![Release](https://img.shields.io/github/v/release/oyasmi/voice-typer?style=flat-square)](https://github.com/oyasmi/voice-typer/releases)
[![License](https://img.shields.io/github/license/oyasmi/voice-typer?style=flat-square)](LICENSE)
![Platform](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-blue?style=flat-square)
![ASR](https://img.shields.io/badge/ASR-100%25%20Local%20Offline-success?style=flat-square)

**简体中文** · [English](README.en.md)

[一键三用](#一键三用) · [核心亮点](#核心亮点) · [下载安装](#下载安装) · [隐私承诺](#隐私承诺) · [常见问题](#常见问题) · [参与开发](#参与开发)

</div>

---

## 一键三用

安静常驻在 macOS 菜单栏或 Windows 系统托盘里，**全程只记一个热键**（macOS 默认 <kbd>Fn</kbd> · Windows 默认右 <kbd>Ctrl</kbd>），根据你是否选中文字以及说出的内容，自动覆盖三种日常场景：

| 🎙️ 听写 `默认离线` | ✨ 改写 `可选 AI` | 💬 回复 `可选 AI` |
| :---: | :---: | :---: |
| **按住热键说话，松开就上屏** | **选中文字说怎么改，松开就改好** | **选中文字提问或回消息，松开出回复** |
| 没有选中文字时直接写进光标处。<br>浮窗实时预览与回溯修正，自动补标点与中英空格。 | 翻译、润色、改语气、续写、改代码，或直接说出新内容。<br>**可编辑处原地替换**，支持一步撤销。 | 回答你的提问，或替你回复对方（解代码、总结、起草邮件与消息）。<br>**原文不动**，结果显示在**结果卡片**并暂存剪贴板。 |

> [!NOTE]
> **日常怎么用？开口就能搞定：**
> - **直接录入**：在聊天框、文档或终端里按住热键说话 → 自动排好标点与中英文空格，松开直接上屏。
> - **原地改稿**：选中一段英文或草稿，按住热键说*「翻译成自然的中文」*或*「语气改委婉一点」* → 原地替换，不满意按 <kbd>⌘</kbd><kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Z</kbd> 一步还原。
> - **随时提问**：在网页、PDF 或 IDE 中选中内容，说*「这个函数干嘛的」*或*「总结三个要点」* → 原文不动，结果卡片直接给出答案。
> - **快速回信**：选中对方的邮件或聊天消息，说*「委婉推到下周二」* → 自动沿用对方语种起草回复，按 <kbd>⌘</kbd><kbd>V</kbd> / <kbd>Ctrl</kbd>+<kbd>V</kbd> 粘贴并自动收起卡片。

---

## 核心亮点

- **🔒 100% 本地离线，免费无限**  
  内置 SenseVoice 引擎在本机完成识别，无需注册账号，无时长与次数限制，断网照常可用。
- **⌨️ 随处可写，不换输入法**  
  不接管你的拼音、五笔或英文输入法；聊天软件、浏览器、文档、IDE、终端，光标在哪就写在哪。
- **✍️ 边说边修，出字即成稿**  
  浮窗实时展示预览并随语境回头修正同音误字；自动加标点、规范口述数字（`六十四兆` → `64兆`）、中英文自动加空格；支持中文、英文、粤语、日语、韩语混说。
- **📖 认得你的专属词库**  
  在「设置 → 词汇」添加常被认错的人名、品牌或项目术语（可附近音提示），本机热词偏置离线生效。
- **🎧 为真实桌面打磨的细节**  
  不抢当前窗口焦点；说错了按 <kbd>Esc</kbd> 秒取消；戴蓝牙耳机时自动避让内置麦、音乐不中断也不降音质；支持「按住说话 / 按一下切换」双模式；近 20 条结果随时可从历史窗口找回。
- **🧠 开箱即用 AI 增强，安全有硬上限**  
  **改写与回复**默认开启（可在首次引导中一键配好 AI 服务商，**日常智能校对**亦可按需同开），支持任意 OpenAI 兼容接口（内置 OpenAI、DeepSeek、通义千问、硅基流动、本地 Ollama 免密钥预设）。未配置模型时日常离线听写零影响且自动保护已选文字不被误覆盖；只读、无法确认可编辑性或被截断的结果统一进结果卡片（自带一键重复制）并暂存剪贴板（关闭卡片 30 秒后自动恢复原剪贴板）。

---

## 下载安装

| 平台 | 系统要求 | 默认热键 | 下载与用户指南 |
| --- | --- | --- | --- |
| **macOS** | Apple Silicon（M 系列），macOS 14+ | <kbd>Fn</kbd> | [**下载 DMG**](https://github.com/oyasmi/voice-typer/releases) · [macOS 简介](macos/README.md) · [用户文档](macos/docs/README.md) |
| **Windows** | Windows 10 (1809+) / 11，x64 或 arm64<br>需安装 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0) | 右 <kbd>Ctrl</kbd> | [**下载安装包 / 便携版**](https://github.com/oyasmi/voice-typer/releases) · [Windows 简介](windows/README.md) · [用户文档](windows/docs/README.md) |

> [!TIP]
> **首次打开系统拦截放行（仅需一次）**：安装包尚未进行 Apple 公证或 Windows 代码签名。macOS 请前往「系统设置 → 隐私与安全性」点击 **仍要打开**；Windows 请在弹窗中点击 **更多信息 → 仍要运行**。

### 三步上手

1. **跟随引导一步配齐**：打开应用按五步引导完成授权（macOS 需麦克风、输入监控与辅助功能；Windows 确认麦克风即可），趁后台自动下载约 240 MB 语音模型时顺手选好 AI 服务商（或先跳过仅用离线听写），并在引导页内完成一次真实试听写。
2. **按住说话，松开上屏**：把光标放在任意可输入位置，按住热键、看到浮窗后开口说话，松开即落字成章（短于 0.3 秒的误触会自动忽略）。
3. **选中文字，直接改写或提问**：配好 AI 模型后，选中任意文字按同一热键说出想法即可原地改写或弹出回复卡片（详见 [macOS 实战指南](macos/docs/assist-mode.md) / [Windows 实战指南](windows/docs/assist-mode.md)）。

---

## 隐私承诺

语音包含比文字更多的私人信息，**本地离线识别是 VoiceTyper 的设计前提，而非附加选项**：

| 模式 | 录音去向 | 网络外发内容 | 本地与安全保障 |
| --- | --- | --- | --- |
| **听写（默认）** | 仅在本机内存实时处理，不落盘、不上传 | **无**（模型就绪后可完全断网） | 常规日志零文本留痕；历史记录仅存内存、退出清空；macOS 自动避开密码框 |
| **AI 智能校对（可选开启）** | 同上，**永不发送音频** | 仅发识别文本、自定义词汇与低置信度备选 | API Key 加密存入 macOS 钥匙串 / Windows DPAPI；接入 Ollama 等本地模型可全程离线 |
| **改写与回复（默认开启，配置模型后生效）** | 同上，**永不发送音频** | 仅发当前选区与口述指令（不发个人词库） | 仅按热键瞬间按需读选区，绝不后台读屏；拦截密码框、受保护剪贴板与终端；结果永不写入任何日志 |

> 检查更新仅在你手动点击时触发；本机校对诊断记录默认关闭且绝不上传。

---

## 常见问题

<details>
<summary><strong>它是输入法吗？会影响平时打字吗？</strong></summary>

不是。VoiceTyper 不注册为系统输入法，只在你松开热键的那一刻把整理好的文字写入当前焦点窗口，和你正在使用的拼音、五笔或英文输入法互不干扰。

</details>

<details>
<summary><strong>开启「改写与回复」后，如何判断听写、改写还是回复？</strong></summary>

在默认的「复用主热键」模式下无需记忆多套快捷键，判断分为三层：

1. **有无选区决定是否听写**：按下热键时没有选中文字 → 直接听写；选中了文字 → 进入选区处理。
2. **你说的话决定改写还是回复**：要得到选中文字的新版本（翻译、润色、改语气、续写，或直接说出新内容）→ **改写**；提问或替你回复对方（解释、总结、起草邮件或消息）→ **回复**，原文保持不变。
3. **选区可编辑性作为硬上限决定结果去向**：只有明确**可编辑**的文字在**改写**时才会原地替换（一步撤销）；**只读**或**无法确认**的文字，以及**所有回复**，一律显示在结果卡片中并暂存到剪贴板，绝不盲目覆盖原文。

如需把听写与选区处理完全分开，也可以在设置中切换为**独立热键**（并可按需开启无选区时的「生成」高级选项）。

</details>

<details>
<summary><strong>为什么常驻几百 MB 内存？可以省内存吗？</strong></summary>

默认启动时会将语音模型预加载进内存（macOS 实测约 500 MB），换取每次按热键零等待收音。如果不常口述，可在设置中关闭启动预加载，或开启「空闲后自动释放内存」——下次按热键时会边录音边加载模型。

</details>

<details>
<summary><strong>哪些地方可能写不进去文字？</strong></summary>

绝大多数支持粘贴的输入框都能直接写入。部分密码框、全屏游戏、远程桌面，以及 Windows 上以管理员身份运行的窗口会拒绝外部模拟输入；此时结果仍会保留在剪贴板和近期历史窗口中，手动粘贴即可。

</details>

<details>
<summary><strong>可以添加热词或更换语音模型吗？</strong></summary>

- **支持热词**：在「设置 → 词汇」添加常被认错的专有名词即可，全部在本机生效（详见 [macOS 词汇说明](macos/README.md#自定义词汇) / [Windows 词汇说明](windows/README.md#自定义词汇)）。
- **不支持更换语音模型**：应用专注于把 SenseVoice-Small 打磨得稳定顺手，不堆砌未充分调优的模型选项。

</details>

<details>
<summary><strong>Windows 版目前的成熟度与平台差异如何？</strong></summary>

**Windows 版现已可用，适合日常听写及改写与回复使用。** 采用原生系统托盘与 Win11 Fluent 2 风格界面（自动跟随浅/深色与高对比度主题），核心能力与 macOS 同步，提供安装程序与免安装便携版。

当前使用 CPU 推理，且少量系统行为与 macOS 存在平台差异（例如 Windows 不会自动跳过密码输入框，详见 [Windows 已知限制](windows/README.md#已知限制)）；arm64 设备、多显示器高 DPI 缩放等场景欢迎通过 [Issues](https://github.com/oyasmi/voice-typer/issues) 反馈。

</details>

---

## 参与开发

```text
voice-typer/
├── macos/           # macOS 应用：Swift 6 + AppKit/SwiftUI + ONNX Runtime（含 macos/docs/ 用户文档）
├── windows/         # Windows 应用：.NET 10 + WinForms + ONNX Runtime（含 windows/docs/ 用户文档）
└── dev-docs/        # 跨平台开发文档中心：specs/、reviews/、verification/ 与 research/
```

双端共享同一套状态机与识别管线，使用同一组金标准夹具校验跨平台一致性。根目录提供统一 `Makefile` 入口：

```bash
make          # 按当前系统构建（macOS 或 Windows）
make test     # 运行当前平台的自动化测试
make help     # 查看全部构建、测试与清理目标
```

- **用户文档中心**：[macOS 用户文档](macos/docs/README.md) · [Windows 用户文档](windows/docs/README.md)
- **开发与架构文档**：[dev-docs 总入口](dev-docs/README.md) · [功能规格（Specs）](dev-docs/specs/README.md) · [macOS 开发与架构](macos/DEVELOPMENT.md)（[DESIGN](macos/DESIGN.md) / [CHANGELOG](macos/CHANGELOG.md)） · [Windows 开发与架构](windows/DEVELOPMENT.md)（[DESIGN](windows/DESIGN.md) / [CHANGELOG](windows/CHANGELOG.md)）
- **调研与评测**：[共享热键意图评估与响应耗时复测](dev-docs/specs/007-intent-and-responsiveness/acceptance.md) · [Fun-ASR-Nano 调研与暂缓引入决定](dev-docs/research/fun-asr-nano-evaluation.md)

欢迎通过 [GitHub Issues](https://github.com/oyasmi/voice-typer/issues) 报告问题或交流想法。

## 致谢与许可证

- 本地语音识别建立在 [SenseVoice](https://github.com/FunAudioLLM/SenseVoice) 与 [ONNX Runtime](https://github.com/microsoft/onnxruntime) 之上，感谢开源社区让高质量离线识别得以跑在普通电脑里。
- 本项目基于 [Apache License 2.0](LICENSE) 开源；第三方组件遵循各自的许可证条款。
