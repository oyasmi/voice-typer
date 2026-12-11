# 「改写与回复」模式评审追踪（macOS + Windows，原 `REWRITE_MODE_REVIEW.md`）

> **审查基线**：`3ea7a1b` → `80dda59`（3.6.8），现已纳入版本库统一追踪。
> **落地状态总览（对应 [`ASSIST_SPEC.md`](design.md)）**：
> - `1.1 可编辑选区提问覆盖原文`：**已被 `AS-D20`–`AS-D24` / `INV-6` 取代并实施**（采用模型首行 `<mode>` + 本地保守兜底 + `ResultDisposition.decide`）；
> - `1.2 三档可编辑性置信度`：**已实施（`AS-D18`）**（统一安全结果卡片 + 粘贴自动关窗，不做粘贴回读与按应用记忆）；
> - `1.3 写回复核增强`：**已实施（`AS-D19`）**（双端选区内容/范围复核，不做 `CFEqual`/`RuntimeId`）；
> - `1.4 选区首尾换行信封还原与 CRLF 归一`：**已实施（`AS-D19`）**；
> - `1.5 整行复制保护与空选区确证`：**已实施（`AS-D19`）**；
> - `1.6 Windows Document 规则收窄至浏览器`：**已实施（`AS-D19`）**；
> - `2.3 macOS 强/弱只读拆分`、`2.4 HUD 选区摘要`、`3.2 通用框架探测`、`4-1 关卡后 30s 恢复`、`4-3/4/5`：**已实施（`AS-D18` / `AS-D19`）**；
> - `2.1 预录并行裁决`、`2.2 macOS 菜单 Copy`、`2.6 选区诊断工具`、`3.2 应用画像 JSON`、`4-2 卡片追问`：**待定 / 后续评估**。
>
> **证据口径**沿用项目约定：**S** = 源码可直接证明；**C** = 结合系统 API 行为推断；**V** = 必须真机验证。

---

## 0. 总体判断

当前实现的工程底子是扎实的：触发路由真值表、INV-1~5 不变量、L2 剪贴板的安全收口、零文本度量、标签泄漏/截断熔断、双端共享夹具，这些都做得很规范。现在主要的问题不在“安全”，而在**判定模型**本身：

1. **“改写还是解读”只看控件能不能编辑，没看用户说了什么。** 在可编辑区域问一句“这是什么意思”，得到的解释会**直接覆盖原文**。
2. **只读判定只有两种结果（只读 / 可编辑），判不准时一律当可编辑。** 可是两种判错的代价并不对称：把只读当成可编辑时，粘贴什么也没发生，HUD 却显示“已改写”，结果也找不到了；把可编辑当成只读时，只是多弹一张卡片，剪贴板里有结果，用户自己 ⌘V 一下就能补救。**现在“不确定就当可编辑”的保守策略，恰好选中了代价更大的那一种错误。**
3. **适配方式靠不断加名单**（Chromium、Electron、自绘聊天应用、终端、整行复制 IDE、浏览器……双端加起来大约 8 张进程/Bundle 名单）。名单维护越来越重，而且一些通用信号（窗口类名、框架探测、TextPattern 明确返回空选区）还没用上。

我的核心建议是把整套判定从“二值判定 + 名单”升级为 **“三档置信度 + 口令意图 + 失败可自愈”**：

```mermaid
flowchart TD
    A["按下热键"] --> B["选区探测（L1 / L2）"]
    B --> C{"可编辑性置信度"}
    C -->|"确认可编辑"| D{"口令意图"}
    C -->|"确认只读"| R["解读浮卡（现状）"]
    C -->|"不确定"| P["预览卡：Enter 替换 / Esc 关闭"]
    D -->|"编辑类"| W["直接替换 + 粘贴后回读校验"]
    D -->|"提问 / 解释类"| P
    W -->|"回读发现原文没变"| P
```

---

## 1. P0：设计层面的问题（建议优先处理）

### 1.1 可编辑选区里的“提问类口令”会覆盖原文（S）

- 只要 `isReadOnly == false`，结果就一定走 `replaceSelection`（[VoiceTyperController.swift](../../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1521-L1560)、[VoiceTyperController.cs](../../../windows/Core/VoiceTyperController.cs#L1412-L1427)）。
- 而 `rewrite.md` 意图分流第 4 条明确要求：遇到提问、解释类指令要“直接给出简洁清晰的答案”，**而且没有限定只在 readonly 下这样做**（SPEC §6.2）。
- 结果就是：在自己的文档、邮件草稿、IDE 里选中一段，说“这段什么意思 / 有没有语病 / 这个函数干嘛的”，模型给出的解释会把原文换掉。虽然能 ⌘Z 撤回，但这是用户最容易碰到的“惊吓”场景。

**建议（分两步）：**

1. **本地口令意图分类器**（确定性规则，双端共享夹具 `instruction_intent_cases.json`）：
   - 提问 / 解释类：`什么意思|是什么|为什么|怎么理解|解释|讲讲|有没有(问题|错|语病)|对不对|对吗|帮我看看|分析一下`，或句末是 `吗/呢/？`。
   - 明确的编辑类动词（翻译成、改成、润色、缩写、扩写、整理成……）优先判为编辑。
   - 判为 `answer` 时，即使选区可编辑也**不粘贴**，改走浮卡（见 1.2 的“可替换预览卡”），用户按 Enter 仍然可以替换。
2. **（可选的第二阶段）让 LLM 判定意图**：要求模型首行输出 `<mode>replace|answer</mode>`，复用现有的标签剥离和流式隐藏逻辑。不同模型对这种格式的遵从程度不一样，建议本地规则先上，LLM 判定只用于规则判不出来的情况。

> 这条与 RW-D16（直接口述替换）不冲突：如果分类器判不出提问意图，仍走替换路径。

### 1.2 只读判定改成三档置信度，并引入“可替换预览卡”（S + V）

**现状（S）：**
- macOS [resolveReadOnly](../../../macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift#L371-L399) 与 Windows [ResolveReadOnly](../../../windows/Services/SelectionCaptureService.cs#L339-L364) 最后都是 `return false`（不确定就当可编辑）。
- 可编辑路径粘贴后**没有任何结果校验**：macOS [replaceSelection](../../../macos/Sources/VoiceTyper/Services/TextInsertionService.swift#L185-L192) 只要粘贴动作发出去了就返回 `.inserted(.paste)`；Windows [ReplaceSelection](../../../windows/Services/TextInsertionService.cs#L183-L184) 就是直接调 `Insert`。
- 所以当只读区被误判为可编辑时（例如 Windows 微信 4.x 聊天气泡、各种自绘阅读器），会出现：粘贴无效 → HUD 显示“已改写” → 约 1 秒后剪贴板被恢复 → 结果只能去历史菜单里找。

**建议：**

| 置信度 | 判定依据（示例） | 处理方式 |
| --- | --- | --- |
| **确认可编辑** | `AXEditable==true`、属性可写、UIA `IsReadOnly` 文本属性为 `false`、`ValueIsReadOnly==false`、Win32 Edit 没有 `ES_READONLY`、`contenteditable` 祖先 | 直接替换 + 粘贴后回读校验 |
| **确认只读** | `AXEditable==false`、`AXStaticText/AXHeading/AXLink`、UIA `IsReadOnly` 为 `true`、`ES_READONLY`、终端 | 解读浮卡（现状） |
| **不确定** | 以上信号都没有，例如 L2 捕获的自绘应用、粗粒度容器 | **可替换预览卡**：卡片展示结果，`Enter` = 替换（卡片不抢焦点，原选区仍在），`Esc` = 关闭；剪贴板照常暂存 |

- **粘贴后回读校验，失败时自动降级**（macOS 的 AX 来源、Windows 的 UIA 来源都能做）：粘贴后约 80–120ms 重新读一次焦点元素的选中文本或字符数。如果**选中文本和原选区逐字相同**（说明粘贴根本没生效），就改走“解读浮卡 + 30 秒暂存”，提示改为“目标区域不可编辑，结果已暂存剪贴板”。macOS 已经有 `verifyLastInsertion` 和 `kAXNumberOfCharacters` 回读的基础设施（DESIGN R9-10），可以直接复用。
- **按应用自适应记忆（可选）**：在“不确定”卡片上，同一个应用里用户连续 N 次都按了 Enter，就把这个应用记为“直接替换”。只记录 bundle ID / 进程名，不记录任何文本，用户可以在设置里清除。

> 这样一来，**所有判错的情况都能被用户当场补救**。对 INV-4 的“绝不盲目覆盖”也是一种更强的落实。

### 1.3 写回前的复核太弱，Windows 端完全没有选区复核（S）

- macOS [isSelectionStillPresent](../../../macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift#L655-L665) 只检查 `range.length > 0`，而且只对“AX 标准路径并且读到了 range”的情况生效；网页 TextMarker 命中时 range 为 `nil`、L2 剪贴板来源时一律返回 `true`。
- Windows 只核对前台窗口句柄和 PID（[TextInsertionService.cs](../../../windows/Services/TextInsertionService.cs#L196-L201)）。
- **典型风险**：在 LLM 等待的 3~10 秒里，用户在**同一个窗口**内切了微信会话、浏览器标签页，或者在同一篇文档里另选了一段，改写结果会被粘贴到新的位置。

**建议：**
1. 写回前先比较**焦点元素身份**：macOS 用 `CFEqual(AXUIElement)`，Windows 用 UIA `GetRuntimeId()` 或 `CompareElements`。不一致时降级为复制到剪贴板。
2. 能读到选区时，比较**选中文本是否和捕获时逐字相同**（上限 8k 字，跨进程读取一次的代价可以接受）；macOS 还可以同时比较 `location/length` 是否相等。
3. Windows 端补齐同样的 UIA 复核（复用 `UiaMtaWorker`，预算 50ms）。SPEC §7.4 目前写的是“macOS 额外复核”，建议改成双端一致。

### 1.4 选区首尾的换行和空白会丢失（S）

- [trimEdges](../../../macos/Sources/VoiceTyper/LLM/LLMAssistant.swift#L603-L628) 会无条件裁掉输出末尾的空白和换行，控制器也是原样粘贴。
- 但很多应用里**三击选段落、拖选整行时，选区本身就带着末尾的 `\n`**。替换后下一段会被拼到这一段末尾，段落结构被破坏。
- **建议**：在控制器写回前做一层“信封还原”：把原选区的前导空白（如果首行缩进规则还没处理）和**末尾的换行/空白序列**原样补回到输出上。只对可编辑替换生效，解读卡片不需要。补夹具用例到 `rewrite_cases.json`。
- **Windows 附带问题**：输出没有做换行符归一。原选区是 `\r\n` 时，建议把输出统一转成 `\r\n`。经典 Win32 多行 Edit 控件不认单独的 `\n`（C）。

### 1.5 共享热键下“整行复制”会误进入改写或解读（S + V）

- **macOS**：只有在焦点元素**被判为可编辑**、并且 AX 明确返回空串时，才认定“确实没有选区”（[L903-L906](../../../macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift#L903-L906)）。像 JetBrains、Sublime、Zed 这类编辑器，如果它们的 `AXTextArea` 报告 `kAXValue` 不可写（C/V），会被判成**只读**，于是不能确认空选区 → 菜单里的 Copy 一直可用 → 条件 L2 发出 ⌘C → **这些编辑器在没有选区时按 ⌘C 会复制整行** → 一次普通听写变成了对当前行的“解读”。macOS 端没有 Windows 那样的 `CopyWholeLineEditorProcessNames` 保护。
- **Windows**：焦点元素自身有 TextPattern 但 `GetSelection` 为空、而焦点信号又不是 Editable 时，会继续往祖先和 Document 找，最后仍可能走到 L2（[L1169-L1176](../../../windows/Services/SelectionCaptureService.cs#L1169-L1176)）。

**建议（用通用规则替代不断加名单）：**
1. **放宽“确认空选区”的条件**：只要焦点是文本类角色（`AXTextArea/AXTextField`，或者 UIA 元素实现了 TextPattern），并且明确返回了空选区，就认定没有选区，不再走 L2。浏览器正文选区已经由 TextMarker / Document 路径单独处理，不受影响。
2. **加一道 L2 结果的“整行复制”特征过滤**：在 L1 没有任何选区证据的前提下，如果 L2 拿到的是**单行并且以换行结尾**，就判定为整行复制，丢弃结果并回到听写。
3. macOS 补一张与 Windows 对等的整行复制编辑器名单作为兜底（`com.jetbrains.*` 前缀、`com.sublimetext.*`、`dev.zed.Zed`），后续并入第 3 节的应用画像表。

### 1.6 Windows 的“Document 控件就是只读”这条规则作用范围太大（S + V）

- 只要 L1 是从 Document 命中的，或者焦点就是 Document，在没有其他信号时一律判为**只读**（[L357-L361](../../../windows/Services/SelectionCaptureService.cs#L357-L361)）。这条规则本来是为浏览器网页正文设计的，但实际上对**所有进程**都生效。
- 风险：WPS 文字（并且 `wps` 在共享热键 L2 名单里）、部分 Office 或自绘编辑器把编辑区暴露成 Document 控件，而文本范围又不支持 `IsReadOnly` 属性时，**在可编辑文档里选中文字也会进入“解读”**（V）。
- macOS 对应的“无焦点就判只读”规则已经限定只对 Chromium 生效；**建议 Windows 对齐，只对浏览器 / Chromium 系进程启用这条规则**，其余应用交给 1.2 的“不确定 → 可替换预览卡”。

---

## 2. P1：体验与性能

### 2.1 “先探测、后开麦”会吞掉开头的字（S + E）

- 双端都要等选区探测完成才 `beginDictationSession`（[macOS beginRecording](../../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L669-L778)、[Windows BeginRecording](../../../windows/Core/VoiceTyperController.cs#L662-L735)），而且 L1 是在**主线程 / UI 线程上同步执行**的（Windows 用 `done.Wait(timeoutMs)`，首次激活时最长 220ms，[L1003](../../../windows/Services/SelectionCaptureService.cs#L1003)）。
- 最坏情况下的叠加（E）：macOS 的焦点元素读取、应用回退读取、SelectedText、祖先爬树、菜单探针以及首次激活的 90ms 重试，每一步都有各自的超时，叠起来可能达到数百毫秒。**共享热键在微信这类应用里没有选区时，L2 一定会跑满 80ms 轮询**（剪贴板没有变化就一直等到超时）。也就是说，最常见的“在微信里普通听写”这条路径，每次都会多出至少 80ms 的开麦延迟。
- **建议：并行“预录”，推迟裁决。** 按下热键立即开始录音、写入环形缓冲（与现有 Windows `Preparing` 态和 macOS hold 模式“按下即采集”的思路一致），选区探测并行进行：
  - 探测结果是听写 / 改写 / 生成时：切换 HUD 主题，音频不丢一帧；
  - 探测结果是拒绝（超长、未配置、敏感剪贴板）时：停止采集并丢弃，HUD 显示拒绝原因。
  - Windows 的 L1 改为异步等待，不再阻塞 UI 线程（HUD 可以先画出“准备中”）。
- 建议把 `sel_ms` 的 p50/p95 纳入真机验收指标，用来衡量改进效果。

### 2.2 macOS 的 L2 优先用“按下菜单项 Copy”，合成 ⌘C 留作兜底（C + V）

现在已经在读 `AXMenuBar` 编辑菜单的状态（[inspectMenuBarEditState](../../../macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift#L1150-L1232)），那就可以直接对 `Copy` 菜单项执行 `AXUIElementPerformAction(kAXPressAction)`：
- 不会和用户正按着的热键修饰键冲突（Fn、右 ⌥，以及专属热键 ⌃⌥Space 按住时）；
- 与键盘布局无关，也不需要 `PasteKeyResolver`；
- 菜单项被禁用时本身就不会执行，天然没有副作用；
- 可能有菜单栏标题短暂高亮的视觉副作用，需要真机确认（V）。只有拿不到菜单项时才回退到合成 ⌘C。

另外有一个需要真机确认的风险：AppKit 的菜单项启用状态是延迟刷新的，`AXEnabled` 有可能是旧值（C/V）。建议在验收矩阵里专门测一下：先选中文字再取消选中，紧接着按热键，看 Copy 的状态是否准确。

### 2.3 区分“强只读”与“弱只读”信号（macOS，S + V）

- [classifyElementReadOnlySignal](../../../macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift#L321-L346) 对 `AXTextArea/AXGroup/AXScrollArea` 等角色，只要“Value 和 SelectedText 都不可写”就判为 `.readOnly`，而且**不再参考菜单信号**。
- 但“属性不可写”只是**弱证据**：很多自研文本引擎（Java AX 桥、自绘编辑器）可以编辑，却不支持通过 AX 写值（C）。
- **建议**：把信号拆成“强只读”（`AXEditable==false`、静态文本类角色、终端）和“弱只读”（只是属性不可写）。弱只读时再参考菜单信号：`Cut` 和 `Paste` 都可用就判可编辑；判不出来就落到 1.2 的“不确定”档。

### 2.4 让用户看见到底捕获到了什么（S）

- 目前 HUD 只显示 `改写 · 已选 N 字`（[AppCoordinator.swift](../../../macos/Sources/VoiceTyper/App/AppCoordinator.swift#L1088-L1089)、[AppCoordinator.cs](../../../windows/App/AppCoordinator.cs#L887-L888)）。像“整行复制”、“读到了别的元素”这类误判，用户在 HUD 上根本发现不了。
- **建议**：录音态的副标题显示**选区开头约 12 个字的摘要**，例如 `改写 · 「不好意思，这个需求…」32 字`。只在 HUD 上渲染，不进日志也不进度量，不违反零文本红线。用户看到内容不对，可以马上按 Esc 取消。

### 2.5 可观测性：补充零文本诊断字段（S）

为了让后续适配有数据可依，建议在 `DictationMetrics` 末尾追加以下枚举或数字字段：

| 字段 | 取值示例 | 用途 |
| --- | --- | --- |
| `sel_path` | `ax` / `marker` / `ancestor` / `doc` / `clip_menu` / `clip_key` | 选区是从哪条路径命中的 |
| `ro_basis` | `attr` / `role` / `range_attr` / `menu_cut` / `doc_heur` / `default` | 只读结论是由哪个信号决定的 |
| `ro_conf` | `edit` / `ro` / `unk` | 置信度三档 |
| `rw_verify` | `changed` / `unchanged` / `na` | 粘贴后回读的结果，可以直接算出误判率 |

### 2.6 设置页增加“选区识别诊断”工具（S）

- 增加一个“测试当前应用选区识别”按钮：倒计时 3 秒，让用户切回目标应用并选中文字，然后在设置窗口显示 `app / role / 命中路径 / 只读判定 / 依据 / 耗时`。选区文本只在界面上本地展示，不写日志。
- 同时提供“复制诊断信息”（零文本），方便用户反馈“某某应用识别不对”。这样适配工作就能从“开发者逐个应用试”变成“用户上报 → 补一条应用画像”。

---

## 3. 适配策略：从“多张硬编码名单”到“应用画像注册表 + 通用信号”

### 3.1 现状（S）

| 名单 | macOS | Windows |
| --- | --- | --- |
| 终端 | `terminalBundleIDs` | `TerminalProcessNames` |
| 密码管理器 | `passwordManagerBundleIDs` | `PasswordManagerProcessNames` |
| Chromium | `chromiumBundleIDs` | `ChromiumLazyActivationProcessNames`（同时混入了 Electron） |
| Electron | `electronBundleIDs` | （见上一行） |
| 共享热键 L2 白名单 | `sharedModeClipboardFallbackBundleIDs` | `SharedModeClipboardFallbackProcessNames` |
| 整行复制 IDE | **没有** | `CopyWholeLineEditorProcessNames` |
| 浏览器 | （复用 Chromium 名单） | `BrowserProcessNames` |

### 3.2 建议

1. **统一的应用画像注册表**：一张双端共享的 JSON（放进 `Fixtures/` 或 `Resources/`），每条记录包含：
   ```json
   { "mac": ["com.tencent.xinwechat"], "win": ["weixin", "wechat"],
     "ax_activation": null, "shared_l2": true, "copy_whole_line": false,
     "readonly_policy": "menu_cut|uncertain", "notes": "自绘无 AX" }
   ```
   - 双端代码只读这一份数据，规则变更不用改代码；共享夹具负责锁住解析行为。
   - 预留用户覆盖项 `rewrite.app_overrides`（例如强制某应用直接替换 / 总是弹卡 / 禁用共享热键 L2）。
2. **用通用框架探测代替逐个列名**（缓存到 PID 粒度）：
   - **Windows**：Chromium 和 Electron 的顶层窗口类名都是 `Chrome_WidgetWin_1`，可以直接用它来决定是否做 UIA 惰性激活与重试，不必列进程名（C）。
   - **macOS**：检查应用包内是否存在 `Contents/Frameworks/Electron Framework.framework`，或 Chromium / CEF 框架，来决定写 `AXManualAccessibility` 还是 `AXEnhancedUserInterface`（C）。
3. **共享热键 L2 的隐性风险：网页应用会接管 Ctrl+C（V）。** Windows 对所有浏览器进程都允许 L2（[L405](../../../windows/Services/SelectionCaptureService.cs#L405)）。但在 Google Sheets、Figma 这类网页应用里，没有文本选区时 Ctrl+C 会复制**当前单元格或图层**，从而误进入改写。建议在 L1 没有任何选区证据时，对 L2 结果加一道过滤：剪贴板里如果只有应用私有格式、或者 HTML 是表格 / 图层结构，就判为“不是文本选区”，再配合 2.4 的摘要显示兜底。
4. **建议补进真机验收矩阵的应用**（在 Phase 4 已有的 14 类基础上）：
   - macOS：Safari / Mail（WebKit 原生 TextMarker）、Firefox / Zen（没在激活名单里）、Preview / PDF Expert、Pages / Word、JetBrains / Sublime / Zed（1.5 的整行复制风险）、Xcode。
   - Windows：Word / Outlook 阅读窗格（`IsReadOnly` 属性）、WPS 文字（1.6 的 Document 风险）、Excel 单元格编辑态、Firefox（UIA 覆盖程度）、经典 Win32 Edit（1.4 的换行问题）、微信 4.x 的气泡与输入框（1.2）、Acrobat。

---

## 4. P2：细节与一致性

| # | 问题 | 位置 | 建议 |
| --- | --- | --- | --- |
| 1 | 30 秒剪贴板暂存从卡片**弹出**时开始计时。用户读完、切到输入框、组织好回复，常常已经超过 30 秒，这时 ⌘V 粘出来的是旧内容 | `readOnlyClipboardRestoreDelay` | 改为从卡片**关闭**时开始计时，卡片显示期间暂停计时；或者放宽到 60 秒 |
| 2 | 卡片显示时再按热键，会关闭卡片并对同一选区开启新一轮解读，之前的问答上下文就丢了 | SPEC §12.1 | 可以考虑“追问”：卡片还在、选区没变时，把上一轮的问答作为一轮上下文带上。**这会触及 §1.3 的非目标“不做多轮对话”，需要产品决策** |
| 3 | Windows 改写器为空时返回 `Malformed`，macOS 返回 `auth` | [VoiceTyperController.cs](../../../windows/Core/VoiceTyperController.cs#L1160-L1163) | 双端统一成同一个原因（建议 `auth`，或新增 `notConfigured`） |
| 4 | Windows 多个 UIA range 直接拼接，中间不加分隔符 | [L1523-L1535](../../../windows/Services/SelectionCaptureService.cs#L1523-L1535) | 多段选区之间插入 `\n`，与 macOS 跨节点 TextMarker 的行为对齐 |
| 5 | Windows 的 UIA 事务超时（150ms）比 L1 预算（90ms）长，调用方超时返回后工作线程可能还在忙，下一次按键会拿到 `busy` | [L84](../../../windows/Services/SelectionCaptureService.cs#L84)、[L999-L1002](../../../windows/Services/SelectionCaptureService.cs#L999-L1002) | 事务超时压到不超过 L1 预算；或者遇到 `busy` 时短暂等待后重试一次 |
| 6 | 共享热键下，“选中文字后直接口述替换”的经典听写行为现在必须经过 LLM（RW-D16），延迟和改写风险都变高了 | SPEC RW-D16 | 维持现状，但在设置页明确告知；1.1 的意图分类器上线后，可以评估“非指令口令走本地直替”的快速路径（需谨慎） |

---

## 5. 建议的落地顺序

| 批次 | 内容 | 涉及 | 验证方式 |
| --- | --- | --- | --- |
| **A（体验止血）** | 1.1 意图分流（本地规则）、1.2 三档置信度 + 可替换预览卡 + 粘贴回读降级、1.4 首尾换行还原 | 双端控制器、改写器、浮卡、共享夹具 | 单测 + 共享夹具，然后真机抽样 |
| **B（误判收敛）** | 1.3 写回复核增强（含 Windows 补齐）、1.5 空选区确证放宽 + 整行复制过滤、1.6 Document 规则收窄、2.3 强/弱只读拆分 | 双端 `SelectionCaptureService` | 单测 + 3.2 第 4 点的扩充矩阵 |
| **C（性能与可观测）** | 2.1 预录并行裁决、2.4 HUD 摘要、2.5 诊断字段、2.6 诊断工具 | 控制器、HUD、度量 | 用 `sel_ms` p95 和 `rw_verify` 的误判率量化 |
| **D（适配体系）** | 3.2 应用画像注册表 + 通用框架探测、2.2 macOS 菜单 Copy 作为 L2 | 双端捕获服务 + 共享 JSON | 用矩阵回归 |

> [!IMPORTANT]
> 按 `AGENTS.md` 的要求，A、B 两批会修改共享夹具和 `rewrite.md` 的意图规则，**动手前需要先更新 `REWRITE_MODE_SPEC.md`**，并同步回写双端 `DESIGN.md`。

---

## 6. 需要你拍板的问题

1. **意图分流**：在可编辑区域问问题时，默认“弹卡 + Enter 替换”，还是维持“直接替换”？（我建议弹卡。）
2. **“不确定”档的默认行为**：弹出可替换预览卡（安全，多一次按键），还是继续默认直接替换？
3. **卡片追问**（4-2）：是否愿意为“解读”放开一轮上下文？这会改动 SPEC §1.3 的非目标。
4. **应用画像是否开放给用户覆盖**（`rewrite.app_overrides`）：会增加配置面，但能大幅减少“某个应用没适配”的反馈。
