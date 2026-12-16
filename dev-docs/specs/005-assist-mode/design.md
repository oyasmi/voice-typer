# VoiceTyper ·「改写与回复」模式权威规格（Assist Mode）
> 意图回归、语义保护、计时与显示补充见 [007](../007-intent-and-responsiveness/design.md)。
> 最终写回与中断保护见 [006](../006-safe-assist/design.md)。下文第 6 节为初步分类，缺失模式不再允许直接替换。卡片复制状态以系统写入结果为准。

[← Spec 索引](../README.md) · [macOS 架构总账](../../../macos/DESIGN.md) · [Windows 架构总账](../../../windows/DESIGN.md) · [双端真机验收清单](../../verification/assist-mode.md) · [自定义词汇规格](../002-vocabulary/design.md) · [HUD 重设计规格](../004-hud-redesign/design.md)

| 项 | 内容 |
| --- | --- |
| 状态 | **全仓唯一权威规格（3.6.8 已双端实施，待双端真机验收）**：完整包含 `AS-1`–`AS-8`、`AS-D1`–`AS-D30` 与 `INV-1`–`INV-6` 全部条款 |
| 适用平台 | **macOS**（Apple Silicon，macOS 14+，Swift 6）与 **Windows**（x64 / arm64，.NET 10 WinForms）双端同步 |
| 编号体系 | 模块 `AS-1`–`AS-8`，决策 `AS-D1`–`AS-D30`，核心不变量 `INV-1`–`INV-6` |
| 读者 | 实施 Agent 与开发者；产品决策看 §1–§3、§6 与 §9 |

> **证据口径**沿用 `AGENTS.md`：**S** = 源码可直接证明，**C** = 结合系统 API / 协议契约推断，**E** = 估算值，**V** = 待真机验证。

---

## 1. 产品定位、三层术语与核心不变量

### 1.1 一键三用：听写 · 改写 · 回复（`AS-D20`）

VoiceTyper 既有的「语音听写 + 智能校对」解决高保真录入；开启可选的**改写与回复**后，用户可用**同一个热键**覆盖三种日常场景：

- **听写（Dictate）**：没有选中文字时，按住热键说话，文字直接写进光标处。
- **改写（Rewrite）**：产出选中文字的**新版本**，可以直接顶替原文。包括翻译、润色、改语气、缩写、扩写、**续写或补一句**（保留原文并接着写，输出「原文 + 新增部分」的完整新版本，`AS-D22`）、格式转换、修改代码、纠正错别字，以及用户直接说出的、用来顶替原文的新内容（`AS-D16`）。
- **回复（Reply）**：**针对选中文字作出回应**，原文保持不变。包括回答关于它的提问、解释含义、总结要点（给自己看）、指出问题，以及替用户回复它的作者（来信、消息、评论；默认沿用对方原文语种，`AS-D17`）。固定副标题：**「回答你的提问，或替你回复对方」**。

**模式判断准则（提示词、文档与注释统一引用）**：如果用这段输出替换掉原文，用户会满意吗？会，就是改写；不会，就是回复。**拿不准时选回复。**

### 1.2 权威术语表（全仓唯一用词依据）

| 层次 | 中文（界面 / 文档） | English（UI） | 代码标识 | 定义 |
| --- | --- | --- | --- | --- |
| **使用模式** | 听写 | Dictate | `dictate` | 无选区时直接写入光标处 |
| | 改写 | Rewrite | `AssistMode.rewrite` | 产出选中文字的新版本，可直接顶替原文 |
| | 回复 | Reply | `AssistMode.reply` | 针对选中文字作出回应，原文保持不变 |
| **结果去向** | 原地替换 | Replace in place | `ResultDestination.replaceInPlace` | 原子替换选中的文字，支持一步撤销 |
| | 结果卡片 | Result card | `ResultDestination.resultCard` | 不抢焦点卡片展示并暂存剪贴板，原文不动 |
| | 插入光标处 | Insert at cursor | `ResultDestination.insertAtCursor` | 听写与生成使用 |
| **选区可编辑性** | 可编辑 | Editable | `EditabilityConfidence.editable` | 有明确正向可编辑证据 |
| | 只读 | Read-only | `EditabilityConfidence.readOnly` | 有明确只读证据 |
| | 无法确认 | Unconfirmed | `EditabilityConfidence.uncertain` | 两种证据均无 |
| **功能与配套** | 改写与回复 | Rewrite & Reply | `Assist`（功能前缀） | 改写和回复合称的功能名（界面不出现 Assist） |
| | 生成 | Generate | `AssistTask.generate` | 高级功能：独立热键、无选区、开启选项时按指令生成并插入光标处 |
| | 指令 | instruction | `instruction` | 改写与回复时说出的话（弃用「口令」） |
| | 原文 | original text | — | 失败提示统一用「原文未修改」（弃用「原选区未修改」） |
| | 共享热键 / 独立热键 | Shared / Dedicated hotkey | `AssistTrigger.sharedHotkey / .dedicatedHotkey` | 触发方式 |

> **弃用词**：全仓活跃文案与代码不再使用「解读 / 只读解读 / 浮卡解读 / Reading card / Interpretation」「浮卡 / 阅读浮卡 / 结果浮卡 / 只读结果卡」「语音改写（指整个功能）」「口令」「原选区未修改」「指令生成」「`<selection_mode>`」。

### 1.3 目标与非目标

- **目标**：默认关闭零侵入；按用户意图区分改写/回复，按选区可编辑性守住写回硬上限（`INV-6`）；双端代码、配置、Prompt、夹具与文案完全对称。
- **非目标**：不做后台静默读屏或常驻剪贴板监听；不做多轮对话窗或卡片追问；不新增本地 ASR 模型；不修改识别金标准；Windows 不恢复输入框/密码框检测（`windows/DESIGN.md` §3）且不引入 WPF；本期不做续写「插入末尾」与结果卡片流式展示（协议已预留能力）。

### 1.4 核心不变量（任何改动均不得破坏）

| 编号 | 名称 | 硬性约束 |
| --- | --- | --- |
| **INV-1** | 零静默读屏 | 仅在用户显式按下热键瞬间按需读取前台选区；关闭 `assist.enabled` 时 0 开销、0 行为变化。 |
| **INV-2** | 零指令污染 | 指令为空、过短、取消/中断或 `LLMAssistant` 失败时，严禁将指令原文写入前台选区；原地替换与生成遇截断时拒绝覆盖/写入原文。 |
| **INV-3** | 安全与敏感隔离 | macOS 触发前与送 LLM 前均检查密码框；L2 复制前双端拦截敏感剪贴板标记与密码管理器，Windows L2 屏蔽终端防 `SIGINT`。常规日志、`DictationMetrics` 与 `result_card_dismissed` 永不记录用户文本或 API Key。 |
| **INV-4** | 原子替换与一步撤销 | 原地替换统一走安全剪贴板粘贴（`replaceSelection`）并做写前前台与选区内容/范围复核、`restoreSelectionEnvelope` 信封还原；焦点或选区变化则降级复制到剪贴板。 |
| **INV-5** | 选区字数硬上限 | 默认 `8,000` 字（边界 `500–20,000`）。`shared_hotkey` 下检测到超限非空选区直接拒止不开麦，严禁静默退回听写。 |
| **INV-6** | 可编辑性是硬上限 | **选区可编辑性是结果去向的硬上限；模式只能把去向从「原地替换」降级为「结果卡片」，永远不能反向升级。** 只读与无法确认选区一律走结果卡片，由本地代码强制保证，不受模型输出或提示词注入影响。 |

---

## 2. 已定决策总表（`AS-D1`–`AS-D29`）

| # | 议题 | 结论 |
| --- | --- | --- |
| **AS-D1** | 默认开关 | `assist.enabled` 默认 `false`。 |
| **AS-D2** | 默认触发方式 | 默认 `shared_hotkey`（复用主热键）；可选 `dedicated_hotkey`（独立热键）。 |
| **AS-D3** | 选区探测分层 | `shared_hotkey` 走 L1 只读探测（≤80ms）加受控条件 L2；`dedicated_hotkey` 走 L1 → L2 安全剪贴板复制（`VTCP` 魔数 `0x5654_4350` + 敏感/终端保护 + 立即恢复）。 |
| **AS-D4** | 独立热键空选区 | `generate_without_selection` 默认 `false`（提示「请先选中文字」）；`true` 时进入 `.generate`（仅独立热键生效）。 |
| **AS-D5** | 三档模型来源 | `reuse_correction` / `same_provider_model` / `custom`，绝不检查 `llm.enabled`，支持关闭日常校对仅单独开启改写与回复。 |
| **AS-D6** | 共享传输内核 | 统一委托 `OpenAIChatClient` / `OpenAiChatClient`（Bearer 鉴权、SSE 流式与 `application/json` 透明降级、`thinking` 400/422 降级与能力缓存、忽略 `reasoning_content`、脱敏错误分类）。 |
| **AS-D7** | 推理思考开关 | `assist.llm.allow_thinking` 默认 `false`（发 `thinking: disabled`）；`true` 时省略字段并仅取 `content`。 |
| **AS-D8** | 跳过日常校对 LLM | 选区与生成任务只走本地 SenseVoice + `VocabularyReplacer` 识别指令，跳过日常校对 LLM、`<asr_hints>` 与个人词库 `<glossary>` 外发。 |
| **AS-D9** | 不经 `OutputFormatter` | 改写、回复与生成结果不强加中英文空格，保护代码、JSON、URL 与排版。 |
| **AS-D10** | 等待期中断语义 | 等待 LLM 期间按 `Esc` 或再按热键均取消任务且原文不动，HUD 仅显示 `[Esc] 取消`。 |
| **AS-D11** | 双槽位单钩子热键 | 单 `CGEventTap` / 单 `WH_KEYBOARD_LL` 驱动 `.dictation` / `.assist` 双槽位；默认独立热键 macOS `⌃⌥Space`、Windows `Ctrl+Alt+Space`。 |
| **AS-D12** | 写回与一步撤销 | 原地替换统一走安全粘贴 `replaceSelection`，保证全生态一步 `⌘Z` / `Ctrl+Z` 撤销。 |
| **AS-D13** | 共享规则夹具 | 双端共用 `macos/Tests/VoiceTyperTests/Fixtures/assist_cases.json`（Windows 测试工程无条件 Link）。 |
| **AS-D14** | 诊断日志隐私隔离 | `llm.trace_log` 绝不记录改写/回复/生成文本。 |
| **AS-D15** | 结果卡片与 30s 暂存 | 结果卡片不抢焦点、无「复制」按钮、自动暂存剪贴板并于关闭卡片后 30 秒自动无损恢复。 |
| **AS-D16** | 口述新内容并入改写 | 选中旧片段直接说出替代新内容属于 `rewrite`，清洗填充词与自纠并对齐原边界标点。 |
| **AS-D17** | 起草回复与语种自适应 | 起草回复属于 `reply`，完成立场与人称反转，默认沿用对方原文语种。 |
| **AS-D18** | 三档置信度与粘贴关窗 | `EditabilityConfidence`（`editable` / `readOnly` / `uncertain`）；`⌘V` / `Ctrl+V` 放行粘贴并同步自动关闭卡片；30 秒恢复从关窗时起算。 |
| **AS-D19** | 信封还原、写前复核与探测收敛 | 原地替换前执行 `restoreSelectionEnvelope`（含 `\r\n` 归一）；双端写前复核选区内容/范围；Windows `Document` 规则收窄至浏览器；macOS 区分非浏览器/非终端弱只读与整行复制保护；通用 Chromium/Electron 框架探测与 HUD 选区摘要。 |
| **AS-D20** | 三种使用模式 | 一键三用：听写 · 改写 · 回复（Dictate · Rewrite · Reply）。 |
| **AS-D21** | 模型首行 `<mode>` 标签 | 选区会话中模型输出首行须为 `<mode>rewrite</mode>` 或 `<mode>reply</mode>`（只读选区照常标注，只影响卡片文案与度量，不突破 `INV-6`）。 |
| **AS-D22** | 续写和补句属于改写 | 输出包含原文的完整新版本，不新增插入末尾写回方式。 |
| **AS-D23** | 结果去向纯函数 | 由 `ResultDisposition.decide(editability, mode, fallback, isTruncated)` 唯一输出完整 `DispositionPlan`，共享夹具锁死。 |
| **AS-D24** | 保守本地兜底 | `AssistModeFallback.infer(instruction)` 仅在 `mode == nil` 时生效，只返回 `.reply` 或 `.none`。 |
| **AS-D25** | 输入标签改名 | `<selection_mode>readonly</selection_mode>` 改为 `<editability>readonly</editability>`，仅只读时附带。 |
| **AS-D26** | 录音态 HUD 不写模式名 | 录音（及 Windows `Preparing`）不写模式名；录音显示 `已选「…」N 字`（只读追加 `· 只读`）；等待期先 `处理中…`，流式拿到模式后切 `改写中…` / `回复中…`。 |
| **AS-D27** | 失败提示不写模式名 | 失败统一说明原因与「原文未修改」。 |
| **AS-D28** | 全仓命名统一与向前迁移 | 统一标识符、文件、YAML 键（`assist:`）、密钥槽（`assist_llm_api_key`）、度量与规格；持久化提供幂等向前迁移。 |
| **AS-D29** | 流式预览默认开启 | 新装默认 `assist.llm.stream = true`，老配置迁移保留原值；不支持 SSE 的网关由 `OpenAIChatClient` 透明回退 JSON。 |
| **AS-D30** | 系统光标确认自绘输入框 | Windows 专属，仅对完全不暴露 UIA 的自绘应用名单（首批微信 4.x `weixin`）生效：L2 命中后若前台线程存在归属于前台窗口的可见系统光标（`GetGUIThreadInfo.hwndCaret` 且置位 `GUI_CARETBLINKING`），判 `editable`（依据 `caret`）；否则维持 `uncertain`。写回前复核光标仍存活，消失即视为选区变化、停止替换并复制结果。只放行原地替换，不阻断普通听写与上屏，不是输入框类型门禁。仅 Windows 实施：macOS 没有与系统光标等价的公开信号，微信 4.x 继续由 L1 的 AX 焦点元素信号与 `AXMenuBar` 的 `Cut` 启用状态裁决，本项不改变 macOS 行为。 |

---

## 3. 触发路由真值表（`AS-1`）

会话意图：`SessionIntent` = `.dictate` / `.selection(SelectionContext)` / `.generate`。
`AssistTriggerRouter.route(...)` 保持 16 行纯函数真值表（字段/枚举名：`assistEnabled`、`AssistTrigger`、`HotkeySlot.assist`、`generateWithoutSelection`、`AssistRouteDecision.selection`、`assistNotConfigured`），由 `assist_cases.json` 的 `routing_cases` 锁死。

---

## 4. 配置 Schema、迁移与双密钥槽（`AS-2`）

### 4.1 `config.yaml` 的 `assist:` 段与四态迁移

```yaml
assist:                              # 原 rewrite:
  enabled: false
  trigger: shared_hotkey             # shared_hotkey | dedicated_hotkey
  generate_without_selection: false  # 原 allow_without_selection
  max_selection_chars: 8000          # [500, 20000]
  hotkey:
    modifiers: ["ctrl", "alt"]
    key: space
    mode: hold
  llm_source: reuse_correction       # reuse_correction | same_provider_model | custom
  llm:
    base_url: ""
    model: ""
    temperature: 0.3                 # [0.0, 2.0]
    max_tokens: 2048                 # [128, 16384]
    timeout: 20.0                    # [3.0, 120.0]
    stream: true                     # 新装默认 true（AS-D29）；老配置迁移保留原值
    allow_thinking: false
```

- **四态解码迁移**：反序列化层用可空中间结构精确区分「仅 `assist:`」「仅 `rewrite:`」「两者共存（以 `assist:` 为准并删 `rewrite:`）」「两者皆无（新装默认 `stream: true`）」。需回写时在 `ConfigStore.loadOrCreate()` 校验后立即原子写回，失败仅记 warning 并返回内存迁移值，不阻断启动。
- **三档解析（`AssistLLMResolver`）**：沿用既有三档规则（不查 `llm.enabled`），`custom` 槽使用 `SecretSlot.llmAssist`。

### 4.2 独立密钥槽懒迁移

- macOS Keychain（`service = com.voicetyper.app`）：`rewrite_llm_api_key` → `assist_llm_api_key`。
- Windows DPAPI：`%APPDATA%\VoiceTyper\rewrite_llm_api_key.dat`（Entropy `com.voicetyper.app.rewrite_llm_api_key`）→ `assist_llm_api_key.dat`（Entropy `com.voicetyper.app.assist_llm_api_key`）。
- 读新槽不存在时自动读旧槽 → 写新槽 → 回读逐字节比对一致后才删旧槽；任一步失败保留旧槽并记不含密钥的 warning；设置页覆盖保存或清除独立密钥时同步清理旧槽。

---

## 5. `LLMAssistant`、协议解析、流式时序与本地兜底（`AS-3` / `AS-4`）

### 5.1 末条 `user` 消息 XML 协议

```xml
<scene>chat</scene>                          <!-- 可选：scene != general -->
<editability>readonly</editability>          <!-- 可选：仅 editability == .readOnly -->
<output_limit>约 1228 字以内（上限 2048 tokens）</output_limit>
<selected_text>
…选中的文字…
</selected_text>
<instruction>
…本地识别出的指令…
</instruction>
```

- `<instruction>` 内 `<` / `>` 转全角；`<selected_text>` 仅对字面协议标签反斜杠转义（含 `<mode>`/`</mode>`/`<editability>`/`</editability>`，移除 `<selection_mode>`/`</selection_mode>`）。
- 动态预算与超时公式不变：`effectiveMaxTokens` / `effectiveTimeout` / `recommendedMaxOutputChars`。

### 5.2 终稿解析（`AssistModeParser`）与输出校验

1. 剥离首部成对 `<think>…</think>`（未闭合返 `.truncated`）；
2. **仅跳过前导空行**，检查首行去除水平空白后是否以 `<mode>值</mode>` 开头（大小写不敏感）：命中则提取 `rewrite` / `reply`（未知值记 `nil` 并剥离整个标签）且消费紧跟至多一个换行（`\r\n` 或 `\n`）或同行水平空白；未命中记 `nil` 且**保留首行水平缩进**；
3. 执行 `trimEdges(preserveLeadingIndent:)` → `<rewritten_text>`/`<output>` 成对剥离 → `leakedProtocolTagPattern`（并入 `mode` 与 `editability`，**继承反引号行内代码与原选区包含豁免**）→ 非空与死循环熔断；
4. `finish_reason == "length"`：对 `AssistTask.selection` 校验通过后返回 `isTruncated = true`；对 `AssistTask.generate` 直接返回 `.failed(.truncated)`。
5. 结果模型：`AssistOutcome.succeeded(text, mode: AssistMode?, isTruncated: Bool, usage, retriedWithoutThinking)`。

### 5.3 流式前缀解析（`AssistStreamParser`）

1. 剥离已闭合 `<think>…</think>`；存在未闭合 `<think` 时不计数、不决策、不推送预览；
2. 跳过前导空白得 `rest`：若首字符不是 `<`，**立刻判 `isModeDecided = true, mode = nil`（零延迟放行）**；
3. 若首字符是 `<`：命中完整 `<mode>…</mode>` 立即决策并去标签推送正文；仍可能是 `<mode` 前缀、不含换行且 UTF-16 长度 `< 48` 时缓冲；否则判 `missing` 放行。
4. 首次决策且 `mode != nil` 时触发一次 `assistModeResolved(mode)`，HUD 从 `处理中…` 切为 `改写中…` / `回复中…`。

### 5.4 本地保守兜底（`AssistModeFallback.infer(instruction)`）

仅 `mode == nil` 时调用，只返回 `.reply` 或 `.none`：
1. **明确改写词优先让位**（命中返 `.none`）：`改成`、`改为`、`改写`、`翻译`、`翻成`、`润色`、`缩写`、`精简`、`扩写`、`续写`、`重构`、`整理成`、`转成`、`加注释`、`改错别字`、`修正标点`、`translate`、`rewrite`、`polish`、`rephrase`。
2. **高精度回复信号**（命中返 `.reply`）：
   - 去首尾空白后以 `？`/`?` 结尾，或再去末尾标点后以 `吗`/`呢` 结尾；
   - 去首尾空白后以 `什么`/`为什么`/`怎么`/`是不是`/`有没有`/`能不能`/`对不对`/`what is `/`what does `/`why ` 开头；
   - 包含 `什么意思`/`解释`/`讲讲`/`帮我回`/`回复他`/`回复她`/`回他`/`回她`/`回一下`/`explain `/`reply to `。

---

## 6. 结果去向判定与截断处理（`ResultDisposition.decide`）

纯函数输入：`editability × mode × fallback × isTruncated` → `DispositionPlan(destination, cardTitle, cardKeycap, enterArmed, decisionReason, effectiveModeForHistory)`。

### 6.1 正常输出判定表（`isTruncated == false`）

| # | 可编辑性 | 模式 | 兜底 | 去向 | 卡片标题 | 卡片键帽 | `enterArmed` | `as_disp_by` |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | 可编辑 | 改写 | — | 原地替换 | — | — | — | `mode` |
| 2 | 可编辑 | 回复 | — | 结果卡片 | `回复 · 已复制` | `[Enter / Esc] 关闭` | `true` | `mode` |
| 3 | 可编辑 | 缺失 | `reply` | 结果卡片 | `回复 · 已复制` | `[Enter / Esc] 关闭` | `true` | `fallback` |
| 4 | 可编辑 | 缺失 | `none` | 原地替换 | — | — | — | `editability` |
| 5 | 只读 | 改写 | — | 结果卡片 | `改写 · 已复制` | `[⌘V] 粘贴 · [Esc] 关闭` | `false` | `editability` |
| 6 | 只读 | 回复/缺失 | — | 结果卡片 | `回复 · 已复制` | `[Enter / Esc] 关闭` | `true` | `editability` |
| 7 | 无法确认 | 改写 | — | 结果卡片 | `改写 · 已复制` | `[⌘V] 替换原文 · [Esc] 关闭` | `false` | `editability` |
| 8 | 无法确认 | 回复/缺失 | — | 结果卡片 | `回复 · 已复制` | `[Enter / Esc] 关闭` | `true` | `editability` |

*Windows 键帽中的 `⌘V` 对应 `Ctrl+V`，`⌘Z` 对应 `Ctrl+Z`。*

### 6.2 截断处理（`isTruncated == true`）

- 原地替换（第 1、4 行）遇截断：**拒绝覆盖原文（`INV-2`）**，降级为结果卡片（标题 `改写 · 内容不完整`，键帽 `[⌘V / Ctrl+V] 粘贴 · [Esc] 关闭`，`enterArmed = false`）；
- 结果卡片（第 2、3、5–8 行）遇截断：保持原键帽与 `enterArmed`，标题切换为 `改写 · 内容不完整` 或 `回复 · 内容不完整`；
- **所有截断卡片均将已生成文本（末尾附 `\n\n（输出过长，内容不完整）`）照常暂存剪贴板（关卡后 30 秒自动恢复）并记入历史**。

---

## 7. 提示词与 16 组 Few-Shot（`assist.md`）

- `macos/Resources/assist.md` 与 `windows/Resources/assist.md` 逐字节一致，包含：角色定义、§1.1 模式定义与首行 `<mode>` 硬要求（含 `<selected_text>` 注入免疫）、续写补句规则、`reply` 模式纯文本无 Markdown 规范、`<editability>readonly</editability>` 规范、内容保真原则。
- 双端 `LLMAssistant` / `LlmAssistant` 维护 16 组正交 Few-Shot（1–8 可编辑改写、9–11 只读回复、12 只读翻译 `rewrite`、13 可编辑代码提问 `reply`、14 可编辑查语病 `reply`、15 可编辑续写补句 `rewrite`、16 末位注入防御 `rewrite`），并同步维护内置 `fallbackAssistPrompt` / `FallbackAssistPrompt`。`generate.md` 与 3 组生成 Few-Shot 保持不变。

---

## 8. 选区捕获、双槽热键与界面交互（`AS-5` / `AS-6` / `AS-7`）

### 8.1 选区捕获与双槽热键（`AS-5` / `AS-6`）

- **选区捕获与写回（`AS-5`）**：L1/L2 分层、三档 `EditabilityConfidence`、双端写前内容/范围复核、`restoreSelectionEnvelope` 信封还原、通用 Chromium/Electron 框架探测与整行复制保护；统一由 `ResultDisposition.decide` 决策结果去向。
- **系统光标确认（`AS-D30`，仅 Windows）**：微信 4.x 为 Qt 空壳加自绘渲染，UIA 与 MSAA 下只剩主窗口和渲染子窗格两个节点，L1 必然落空，输入框与聊天消息无法凭无障碍信号区分。其文本输入持有键盘焦点时会在前台线程创建系统光标，因此仅当名单内进程 L2 命中、且该光标存活可见时才给出 `editable`；聊天消息等无光标场景继续按 `uncertain` 走结果卡片。该证据只用于把原地替换从「降级」恢复为可用，不改变 `INV-6` 的裁决方向，也不参与普通听写。验证口径：**S** 纯逻辑单测锁定三态；**C** `GetGUIThreadInfo` 为公开 Win32 契约；**V** 输入框聚焦时光标存活已在 Windows 10 x64 / 微信 4.2.1.52 / 200% 缩放下只读采样确认，聊天消息选中态光标消失与原地替换、一步撤销仍待真机验收（见 [验收清单](../../verification/assist-mode.md)）。
- **双槽位单钩子热键（`AS-6`）**：`HotkeySlot` 为 `.dictation` / `.assist`；`ResultCardKeyFilter` 区分关闭原因（`paste` / `esc` / `enter`）。

### 8.2 HUD 与结果卡片中英文案（双端逐字对齐，纳入 `LocalizationTests`）

| 阶段 / 场景 | 中文 | English |
| --- | --- | --- |
| Windows `Preparing` | `麦克风启动中…`（只读加 `· 只读`） | `Starting mic…`（只读加 `· Read-only`） |
| 录音态（不写模式名） | `已选「{摘要}」{N} 字`（只读加 `· 只读`） | `Selected "{snippet}" · {N} chars`（只读加 `· Read-only`） |
| 识别指令 / 等待期 | `识别指令中` → `处理中…` → `改写中…` / `回复中…` | `Recognizing instruction` → `Working…` → `Rewriting…` / `Replying…` |
| 原地替换成功 | `已改写` + `[⌘Z / Ctrl+Z] 撤销` | `Rewritten` + `[⌘Z / Ctrl+Z] Undo` |
| 生成态 | `生成` / `生成中…` / `已生成` | `Generate` / `Generating…` / `Generated` |
| 结果卡片标题（4 态） | `改写 · 已复制` / `回复 · 已复制` / `改写 · 内容不完整` / `回复 · 内容不完整` | `Rewrite · Copied` / `Reply · Copied` / `Rewrite · Incomplete` / `Reply · Incomplete` |
| 失败 / 拒止提示（中性） | 超时 `请求超时，原文未修改`；鉴权 `API Key 无效，原文未修改`；限流 `请求过于频繁，原文未修改`；截断 `输出过长被截断，原文未修改`；其他 `处理失败，原文未修改`；未选中 `请先选中文字`；超长 `选中的文字超过 {N} 字，已跳过`；未配置 `请先在「改写与回复」设置中配置模型与 API Key`；变化 `选区已变化 / 目标窗口已切换，结果已复制到剪贴板` | `Request timed out / Invalid API key / Too many requests / Output truncated / Couldn't complete; original text unchanged`; `Select some text first`; `Selection exceeds {N} characters; skipped`; `Set up a model and API key in Rewrite & Reply settings first`; `Selection / Target window changed; result copied to clipboard` |

- **结果卡片底栏布局**：支持渲染 1–2 组键帽（`[Enter / Esc] 关闭`、`[⌘V / Ctrl+V] 粘贴 · [Esc] 关闭`、`[⌘V / Ctrl+V] 替换原文 · [Esc] 关闭`）；外部打字仅在 `enterArmed == true` 时将键帽降级为 `[Esc] 关闭`，绝不覆写粘贴键帽；卡片不设「复制」按钮。

### 8.3 设置页、使用引导与正交历史

- **设置页与菜单**：标签、总开关与菜单/托盘项统一为「改写与回复 / Rewrite & Reply」；流式默认开启；「测试」并行发 1 条改写 + 1 条回复样例，展示各自模式并在缺失 `<mode>` 时给出温和提醒。
- **使用引导首页「一键三用」三模式聚焦设计（双端对齐）**：
  - 顶部主标题直接突出三模式：`一键三用：听写 · 改写 · 回复` / `One hotkey, three ways: Dictate · Rewrite · Reply`（配应用图标）；副标题点明同一热键与本地离线录音隐私（按当前热键动态显示）。
  - 下方采用三张平级独立模式卡片（绿 · 紫 · 靛蓝），每张包含「模式名 + 属性胶囊 + 结果去向眉标」「大号直白营销金句（随 `hold`/`toggle` 动态切换）」「精炼场景说明」三层：
    - 卡片 1（`听写` / `默认离线` / `插入光标处`）：`按住 {热键} 说话，松开就上屏`（切换模式：`按一下 {热键} 说话，再按一下上屏`）；
    - 卡片 2（`改写` / `可选 AI` / `可编辑处原地替换`）：`选中文字说怎么改，松开就改好`（切换模式：`选中文字说怎么改，再按一下改好`）；
    - 卡片 3（`回复` / `可选 AI` / `结果卡片 · 原文不动`）：`选中文字提问或回消息，松开出回复`（切换模式：`选中文字提问或回消息，再按一下出回复`）。
  - 下方脚注说明结果去向（可编辑原地替换可一步撤销；只读/无法确认及所有回复进结果卡片并暂存剪贴板）与设置入口（Windows 同步展示后台模型下载进度）。
- **正交历史**：双端最近结果历史拆为正交 `source`（`dictate / rewrite / reply / generate`）× `delivery`（`inserted / resultCard / copiedFallback / cancelled / partial`）。

---

## 9. 零文本度量、独立卡片关闭埋点与共享夹具（`AS-8`）

- **`DictationMetrics.summaryLine()`**：`intent=dictate/selection/generate`、`as_source`、`as_fail`、`as_mode=rewrite/reply/missing/-`、`as_disp=replace/card/insert/-`、`as_disp_by=mode/fallback/editability/-`、`outcome=result_card/assist_failed/assist_not_configured`（反射强制零 `String` 存储属性）。
- **独立卡片关闭日志**：卡片关闭时输出单行零文本事件 `result_card_dismissed session=<4hex> reason=paste|esc|enter|close|superseded|shutdown dwell_ms=<N> as_mode=<mode> sel_conf=<conf> trunc=<0|1>`，不阻塞会话收尾。
- **共享夹具**：`macos/Tests/VoiceTyperTests/Fixtures/assist_cases.json`（Windows 测试工程无条件 Link），共 9 组 136 条用例（`routing_cases`、`resolver_cases`、`budget_cases`、`envelope_restore_cases`、`prompt_assembly_cases`、`output_validation_cases`、`assist_mode_parse_cases`、`disposition_cases`、`mode_fallback_cases`）。
- **真机验收**：双端 12 项核心验收与 15 类应用跨生态矩阵见 [dev-docs/verification/assist-mode.md](../../verification/assist-mode.md)。

---

## 10. 后续评估（未立项观察项）

| 原项 | 议题 | 评估前提 / 备注 |
| --- | --- | --- |
| 2.1 | 预录并行裁决（先开麦再异步裁决选区） | 需先以真机 `sel_ms` p95 评估收益；须确保不违反 `INV-5` 拒止不开麦（Windows 已落地选区探测与设备预激活并行，未开麦） |
| 2.2 | macOS L2 优先按 `AXMenuBar` Copy 菜单项 | 需真机核验菜单栏闪烁副作用与 `AXEnabled` 延迟刷新问题后再决定是否替代合成 `⌘C` |
| 2.6 | 设置页「选区识别诊断」工具 | 倒计时读取当前应用选区元信息（零日志）辅助用户反馈适配，按实际反馈量决定是否立项 |
| 3.2 | 双端共享应用画像 JSON（含用户覆盖） | 当硬编码名单继续增长时，评估收拢为双端共享数据表 + 夹具校验 |
| AS-D30 | 系统光标确认扩展到其他自绘应用 | 仅微信 4.x 入名单。QQ、钉钉、飞书等须先取得输入框与只读区域两种状态的 `caret` 真机数据，确认能区分后再逐个加入，不整体放开 |
| 4-2 | 结果卡片多轮追问 | 触及 §1.3「不做多轮对话窗」非目标边界，需独立产品决策 |
