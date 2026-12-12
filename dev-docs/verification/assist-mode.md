# 「改写与回复」双端真机验收清单（macOS + Windows）

[← 验证索引](README.md) · [权威规格 005-assist-mode](../specs/005-assist-mode/design.md) · [macOS 架构总账](../../macos/DESIGN.md) · [Windows 架构总账](../../windows/DESIGN.md)

> 本清单所有条目均属 **V（待真机验证）**，不可由单元测试或交叉编译替代。每完成一项需记录实测系统版本、架构（Apple Silicon / Windows x64 / arm64）、延迟与现象，并回写对应平台 `DESIGN.md`。

---

## 1. 核心流程验收（12 项，双端逐项实测）

| # | 操作 | 期望结果 |
| --- | --- | --- |
| 1 | 文本编辑器选中一句中文，说「翻译成英文」 | 原地替换；HUD 显示 `已改写` + `[⌘Z] 撤销`（Windows `[Ctrl+Z] 撤销`）；一步撤销完整还原原文 |
| 2 | 同一可编辑句子，说「这句话什么意思」 | 弹出 `回复 · 已复制` 结果卡片（纯文本、无多余 Markdown），原文不动 |
| 3 | IDE 中选中一个函数，说「这个函数干嘛的」；另选中含 `<mode>` 字面文本的 XML 要求翻译 | 提问走结果卡片、原文不动；含 `<mode>` 的 XML 翻译正常完成，不误报 `tagLeak` |
| 4 | 选中一段文字，说「后面补一句感谢对方支持」 | 原地替换为「原文 + 补句」，原文部分逐字不变 |
| 5 | 浏览器只读正文段落，说「翻译成中文」 | 结果卡片标题为 `改写 · 已复制`，键帽 `[⌘V] 粘贴 · [Esc] 关闭`（Windows `[Ctrl+V] 粘贴 · [Esc] 关闭`），`enterArmed = false`（不拦截外部回车） |
| 6 | 浏览器只读正文段落，说「总结一下」 | 结果卡片标题为 `回复 · 已复制`，键帽 `[Enter / Esc] 关闭`，按 Enter 或 Esc 关闭卡片且不影响剪贴板暂存 |
| 7 | 微信聊天气泡（无法确认），说「帮我委婉回绝」 | 弹出 `回复 · 已复制` 结果卡片；切到输入框按 `⌘V` / `Ctrl+V`，粘贴成功且卡片同步自动关闭，日志出现 `result_card_dismissed ... reason=paste` |
| 8 | 默认配置（流式已默认开启）下选中文字录音并等待 | 录音态显示 `已选「…」N 字`（只读追加 `· 只读`，不写模式名）；等待期先显示 `处理中…`，流式收到 `<mode>` 后实时切为 `改写中…` 或 `回复中…` |
| 9 | 早期配置（含 `rewrite:` 段、`stream: false` 与旧独立密钥槽）升级到现行版本 | 首次启动后配置自动迁移为 `assist:` 段且原样保留 `stream: false`，独立密钥正常可用且旧槽已删；全新安装默认 `assist.llm.stream = true` |
| 10 | 故意调小 `max_tokens` 触发截断（分别测可编辑改写与只读回复） | 原地替换拒绝覆写原文（`INV-2`），降级为 `改写 · 内容不完整` 卡片；回复卡片标题标 `回复 · 内容不完整`；**已生成文本均附截断提示并暂存剪贴板**（关卡后 30 秒自动恢复） |
| 11 | 断网后触发改写或回复 | 提示 `请求超时，原文未修改`（或对应中性原因），文案中不出现模式名，原文毫发无损 |
| 12 | 打开双端「使用引导」与「设置 → 改写与回复」 | 引导页完整呈现「一键三用：听写 · 改写 · 回复」三卡与结果去向脚注（中英文无截断）；设置页「测试」并行返回改写与回复两条结果及各自模式（模型未返 `<mode>` 时显示温和提醒） |

---

## 2. 跨生态代表应用兼容性矩阵（15 类应用）

在 **macOS（Apple Silicon）** 与 **Windows 10/11（x64 + arm64）** 真机分别逐项验收，重点核验：`shared_hotkey` L1 / 条件 L2、`dedicated_hotkey` L1+L2、三档可编辑性置信度分流、一步撤销（`⌘Z` / `Ctrl+Z`）与剪贴板无损恢复（关卡后 30 秒倒计时）：

| # | 应用类别 | macOS 代表应用 | Windows 代表应用 | 核验重点 |
| --- | --- | --- | --- | --- |
| 1 | 原生纯文本 | 文本编辑 / 备忘录 | 记事本 | 选区识别、原地替换、一步撤销、原剪贴板图片/富文本无损恢复 |
| 2 | 原生富文本 / 邮件 | Apple Mail / Pages | Microsoft Word / Outlook | 多段落选中改写、排版尽量保持、三击选段末尾换行保真、一步撤销 |
| 3 | Chromium 浏览器 | Google Chrome / Edge / Arc | Chrome / Edge | 网页只读正文判 `readOnly`、`contenteditable` / 网页文本框 / Google Docs / 飞书网页版 / GitHub PR 评论区判 `editable` |
| 4 | WebKit 浏览器 | Safari | — | `AXWebArea` 选区读取（`AXSelectedTextMarkerRange`）、替换与撤销 |
| 5 | Electron IDE | VS Code / Cursor | VS Code / Cursor | `<scene>code</scene>` 生效、改写代码不包 Markdown 围栏、保持首行缩进、一步撤销 |
| 6 | 原生 / JVM IDE | Xcode / IntelliJ IDEA | Visual Studio / IntelliJ IDEA | L1 与 L2 覆盖、代码注释/重构无乱码、共享热键无选区时不误触发整行复制 |
| 7 | 即时通讯 | 微信 / 飞书 / Slack | 微信 / 飞书 / Teams | `<scene>chat</scene>` 口吻自然；微信 4.x 自绘气泡判 `uncertain` 出结果卡片 + `⌘V`/`Ctrl+V` 粘贴同步自动关窗 |
| 8 | 终端模拟器 | Terminal / iTerm2 / Ghostty | Windows Terminal / PowerShell | **安全红线**：Windows `dedicated_hotkey` L2 必须命中终端黑名单、绝不发 `Ctrl+C` 杀掉运行中进程（如 `ping -t`）；macOS 终端选区走只读结果卡片 |
| 9 | 密码框 / 密码管理器 | macOS 登录/网页密码框、1Password | 1Password / KeePassXC | macOS 触发前即拒止；复制过密码的剪贴板触发 L2 必须被敏感标记拦截且绝不泄露 |
| 10 | 超长文档全选 | `⌘A` 选中 >10,000 字 | `Ctrl+A` 选中 >10,000 字 | `shared_hotkey` 下必须按 `INV-5` 提示超限拒止、不开麦，**绝不静默退回普通听写覆盖文档** |
| 11 | 录音中途失焦 / 取消选区 | 录音中点击别的应用或空白处 | 录音中 Alt+Tab 切窗 | 写前复核拦截，不盲目粘贴，改为复制到剪贴板、记入历史并明确提示 |
| 12 | 故障路径演练（`INV-2`） | 填错误 API Key 或断网后选中改写 | 同左 | HUD 显示中性错误提示 +「原文未修改」，原文零改动 |
| 13 | 视觉与无障碍 | 浅/深壁纸、低不透明度、减少动态效果、VoiceOver | 100%/150%/200% 多 DPI、混合 DPI、高对比度、关闭系统动画 | 紫光 HUD 与结果卡片清晰无裁切/无原生宽白滚动条露边、等待期键帽仅示 `[Esc] 取消`、覆盖式滚动条拖拽不抢焦点 |
| 14 | 三档模型与 Prompt 实测 | 快模型 vs 强模型（含推理模型 `allow_thinking` 开/关） | 同左 | 覆盖改写/回复/续写/口述新内容/提示词注入/无选区生成；记录流式开/关首字延迟与端到端耗时 |
| 15 | 扩充跨生态边界应用 | Safari / Mail（WebKit 原生 TextMarker）、Firefox / Zen、Preview / PDF Expert、JetBrains / Sublime / Zed（弱只读菜单 `Cut && Paste` 与整行复制保护） | Word / Outlook 阅读窗格（`IsReadOnly`）、WPS 文字（验证 `Document` 控件不误判只读）、Excel 单元格编辑态、Firefox、经典 Win32 Edit（`\r\n` 归一）、Acrobat | 核验三档置信度分流、`⌘V`/`Ctrl+V` 粘贴自动关窗、关卡后 30 秒剪贴板恢复，以及 macOS「先选中再取消选中紧接着按热键」测 `AXEnabled` 是否陈旧 |

---

## 3. Prompt 与参数调优回写门槛

真机实测若发现主流模型存在以下系统性偏差，修改双端 `assist.md` / `generate.md` 或 Few-Shot 时必须先更新 [005-assist-mode/design.md](../specs/005-assist-mode/design.md) 并同步更新共享夹具 `assist_cases.json`：

- 代码改写偶发输出 ```` ``` ```` 围栏；
- 极短指令（如「翻译」「润色」）偶发附带寒暄前缀；
- `allow_thinking == true` 下部分推理模型响应超出默认超时预算；
- 模型首行 `<mode>` 遵从率 < 98% 或可编辑区提问误判为 `rewrite`（覆盖原文）。
