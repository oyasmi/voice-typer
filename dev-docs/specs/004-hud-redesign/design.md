# VoiceTyper · 桌面 HUD 视觉与动效重设计规格（macOS + Windows）
> 意图回归、语义保护、计时与显示补充见 [007](../007-intent-and-responsiveness/design.md)。
> 共享热键的等待、短句和结果反馈由 [006](../006-safe-assist/design.md) 补充。

[← Spec 索引](../README.md) · [macOS 架构总账](../../../macos/DESIGN.md) · [Windows 架构总账](../../../windows/DESIGN.md) · [R8 规格](../001-ux-r8/design.md) · [Windows 评审历史](../../reviews/windows-review-history.md) · [Windows 真机验证](../../verification/windows.md)

| 项 | 内容 |
| --- | --- |
| 状态 | **双端已实施（随 3.6.5 发布），待真机肉眼观感核验**（实施摘要见 `macos/DESIGN.md` §6 与 `windows/DESIGN.md` §6） |
| 适用范围 | `macos/`（macOS 14.0+，Apple Silicon）与 `windows/`（.NET 10 + WinForms，Windows 10 / 11 x64 & arm64） |
| 编号体系 | macOS：`HUD-<序号>` / `HUD-D<序号>`；Windows：`WHUD-<序号>` / `WHUD-D<序号>`。代码注释引用编号时只写编号 |
| 读者 | 实施 Agent / 开发者；产品决策者看 §1–§2 即可 |

> **证据口径**（沿用 `AGENTS.md` 与 `dev-docs/reviews/windows-review-history.md` §4）：交付时严格区分「代码审查通过」「编译与单元测试通过」与「真机肉眼观感验证通过」，不得把估算或交叉环境结果写成实测。

---

## 1. 跨平台共通体验原则与视觉本土化对比

macOS 与 Windows 共享同一套桌面 HUD 体验目标——**极轻起步、活声波单一指示器、流畅形变、不抢焦点、完全鼠标穿透、零配置 schema 变更、零影响 ASR/LLM 管线**——但在桌面视觉语言与底层渲染约束上遵循各自系统原生美学，不强行互相复刻：

| 维度 | macOS 版（Glass Pill） | Windows 版（Fluent Flyout） |
| --- | --- | --- |
| **圆角语言** | 大曲率药丸胶囊（`R=20 / 18pt` continuous squircle） | 干练克制的 **Win11 Fluent 圆角条/卡片**（Region 路径 `10px`，与 Win11 原生 `DWMWCP_ROUND` `8px` 和谐一致） |
| **表面与层级** | 系统 `NSVisualEffectView` 背景模糊 + 外扩透明双层同步阴影 | **Fluent Smoke 纵深渐变面**（`#2A2B30 → #1C1D21`）+ **Control Elevation 顶部受光描边** + 外圈深色 hairline；不透明度 100% 时直接享受 Win11 原生 DWM 圆角与投影 |
| **核心指示器** | 9 柱中心对称滚动波浪（`44 × 22pt`，60fps 阻尼平滑）与 `16 × 16pt` 结果图标二选一 | 9 柱中心对称滚动波浪（`44 × 22px`，`HudWaveformModel` 60fps 阻尼平滑）与 `16 × 16px` 状态圆徽图标二选一 |
| **状态语义** | 录音（珊瑚红）→ 识别（琥珀流波）→ 校对（蓝紫流波）→ 完成 | 完整保留 Windows 独有阶段：**Preparing（冷灰唤醒呼吸波）→ Recording → Recognizing → Correcting（Copilot 蓝紫流光）→ Inserting（冰青收敛流波）→ 完成** |
| **贴底距与光标跟随** | `bottomCenter` 距 `visibleFrame` 底边 `24pt`；`nearCursor` 限宽 `420pt` 且单次听写锁定 `.above/.below` | `BottomInset` 距任务栏 `20px`；`NearCursor` 限宽 `420px` 且单次听写锁定 `Above/Below` |
| **平台红线** | 绝不对 `NSVisualEffectView` 做 `layer.transform` | 严守 `HudCornerStrategyTests` 不变量：**分层窗口（`Opacity < 1`）禁用 DWM 圆角走 Region，不透明（`Opacity = 1`）走 Win11 DWM 圆角**；不复活已否决的 `UpdateLayeredWindow` |
| **无障碍** | `accessibilityDisplayShouldReduceMotion` | 同时尊重 `SystemInformation.UIEffectsEnabled`（减少动画）与 `SystemInformation.HighContrast`（Windows 高对比度模式） |

---

## 2. macOS 规格（`HUD-1` – `HUD-10`，Phase 1 + Phase 2）

### 2.1 背景与目标

原有 macOS HUD 在排版健壮性、整行滚动、减动画降级、多屏/插入点定位方面已有基础，但存在 6 处显著观感短板：

1. **起步偏胖、信息冗余**：起步即 `400–460pt × 48pt` 长条；左侧同时放闪烁红点与 5 条声波造成双重动态指示器；麦克风设备名与操作提示用 `·` 糊成一长串；结束态「已输入」继承最高 `600pt` 的 `widthFloor`，右侧空出约 `500pt` 黑条。
2. **波形缺少生命力且存在视觉缺陷**：5 根柱子共用单标量 RMS 乘固定权重同步缩放；识别态 `settleThenPulse()` 将柱高归零到 `3pt` 后再做 `0.4…1.0` 缩放，实际波动仅 `1.8pt` 肉眼几乎静止；校对态圆点变蓝但波形仍停留在橙色，语义分裂。
3. **玻璃质感偏平**：单层 `1pt` 均匀白边在浅色窗口上边缘发虚；不透明度滑杆直接压低 `NSVisualEffectView.alphaValue`，低不透明度下边框与磨砂一起发糊。
4. **形变动画竞争与阴影残影**：首次出预览时 `updateHudWidth`（0.16s）与 `setExpanded`（0.20s）并发竞争 `window.animator().setFrame`；系统默认阴影在缩放期间滞后闪烁。
5. **定位遮挡工作区**：`bottomCenter` 的 `screenBottomOffset = 80pt` 在已扣掉 Dock 的 `visibleFrame` 上方又抬高 80pt，恰好压在聊天/终端底部输入框上；`nearCursor` 沿用 `600pt` 宽条遮挡多行代码，且长高后可能从光标下方突然翻转到上方。
6. **滚动与尾字过渡生硬**：超过三行整行滚动时首行直接闪没，缺少顶部渐隐提示；`R8-D3` 尾部高亮 300ms 后生硬跳色。

目标：极轻起步（`~196–280pt × 40pt` 小胶囊）+ 流畅形变（`380 / 540pt` 展开卡 → `~128–160pt` 确认胶囊）；9 柱中心对称滚动波浪统一四态语义；双层 `0.5pt` 光学描边 + 透明边距自绘同步阴影 + 左侧状态微光；`config.yaml` schema 零变更，保持 `ignoresMouseEvents = true`。

### 2.2 macOS 已定决策（`HUD-D1` – `HUD-D5`）

| # | 决策 | 结论 |
| --- | --- | --- |
| HUD-D1 | 紧凑态形态与设备名策略 | ✅ 起步瘦身为灵动小胶囊（`196...280pt × 40pt`）；常规录音隐藏默认输入设备名，仅在①蓝牙自动切换至内置麦克风（前 1.8s）、②静音探针警告、③中途设备变化时显示设备名 |
| HUD-D2 | 波形形态 | ✅ **方案 B：9 柱中心对称滚动波浪**（`barWidth = 2.5pt`，`spacing = 2.5pt`），由 5 槽滚动能量历史 + 中心对称包络 + 60fps 阻尼插值驱动；无需改动音频采集送往 ASR 的 PCM 链路 |
| HUD-D3 | 鼠标交互策略 | ✅ **保持纯展示、完全鼠标穿透**（`panel.ignoresMouseEvents = true`），本期不引入悬停或点击按钮 |
| HUD-D4 | 交付范围 | ✅ 本期合并落地 **Phase 1 + Phase 2 核心**；配置 schema 零新增字段，不破坏已有 `config.yaml` 兼容与 Windows 对齐边界 |
| HUD-D5 | 不变量红线 | ✅ 绝不对 `NSVisualEffectView` 做 `layer.transform`；严格遵守 `HUDMotion.reduceMotion`；保持 `HUDPosition.hidden` 只隐藏过程、保留错误与无语音提示（D10）；保持 `lastLines` 整行滚动与 `HUDLayoutTests` 精确行数契约 |

### 2.3 macOS 详细规格（`HUD-1` – `HUD-9`）

#### HUD-1 形态尺寸与三态收束

- **紧凑态（录音起步 / 识别未出字）**：
  - `topInset = 8pt`，`topRowHeight = 24pt`，`compactHeight = 40pt`，`compactCornerRadius = 20pt`（完美药丸全圆角）。
  - `compactWidthRange = 196...280pt`：按顶部内容实测宽度自适应并夹在范围内。
- **展开态（1–3 行预览 / 多行错误详情）**：
  - `previewTopSpacing = 6pt`，`bottomInset = 12pt`，`expandedCornerRadius = 18pt`（`.continuous` 连续曲率）。
  - 窗口（卡片）高度严格由 `previewLineHeight` 推导：`expandedHeight(lineCount:) = 38 + lineHeight * lines + 12`（14pt 字体下 1 / 2 / 3 行为 `67 / 84 / 101pt`）。
  - 宽度档位（单次听写期间只增不减）：
    - 短句预览（单行放得进 `expandedShortWidth = 380pt`）：展到 `380pt`；
    - 长句预览（单行超出 `380pt`）：一次跳到上限 `maximumHudWidth = 540pt`（`nearCursor` 模式下限缩为 `nearCursorMaximumHudWidth = 420pt`），之后按整行滚动换行；
    - 窄屏仍受 `visible.width * 0.5` 与 `visible.width - screenMargin * 2` 约束。
- **紧凑结束态（「已输入」「已取消」「已复制到剪贴板」「背景预览」等单行一次性提示）**：
  - 不继承 `widthFloor`，重置并收束到 `transientCompactWidthRange = 128...320pt` 内的紧凑实测宽度，围绕当前锚点平滑收敛为轻巧确认胶囊。
  - 多行一次性提示（「已输入 · 未校对」、错误、无语音、密码框拒绝）按展开态规则计算宽度（上限 `540pt` / `nearCursor` `420pt`），保证完整可读。

#### HUD-2 单一核心指示器与 9 柱中心对称滚动波浪

- 移除独立的 `PulseDotView`，左侧指示槽位只保留 **声波视图（`WaveformView`）与结果图标（`glyphView`）二选一**：
  - 录音 / 识别 / 校对期间显示 `WaveformView`（`44 × 22pt`），结果一次性提示显示 `glyphView`（`16 × 16pt`，占位按状态收紧，不留 28pt 空隙）。
- **9 柱中心对称滚动波浪（`WaveformView`）**：
  - 几何：9 根竖胶囊，`barWidth = 2.5pt`，`barSpacing = 2.5pt`（总宽 `42.5pt`），`cornerRadius = 1.25pt`，`minBarHeight = 3.0pt`，`maxBarHeight = 18.0pt`。
  - **录音态（`.listening`）**：
    - 维护 5 槽历史能量环 `ringLevels[0…4]`（对应距中心距离 `d = |i - 4| ∈ {0…4}`），每 ~55ms 将新归一化能量从中心向外推进一格。
    - 对称包络 `envelope = [1.0, 0.86, 0.68, 0.48, 0.30]`；静音时叠加极轻的微呼吸基线（`~3.2–4.2pt`），开口时波纹由中心向两侧荡开。
    - 配色：活力珊瑚红（`#FF5252`），高能量中心柱微提亮，一眼辨识“正在录音”。
  - **识别态（`.recognizing`）**：
    - 彻底修复原版 3pt 缩放到 1.2pt 几乎静止的缺陷：目标高度在 `4.5–13.5pt` 间做正弦相移波浪（从左向右流动），配色平滑过渡到琥珀橙（`.systemOrange`）。
  - **校对态（`.correcting`）**：
    - 波形配色同步过渡到星云蓝紫（`#739EFF` → 柔和紫蓝），以更舒缓的相移波浪与「校对中…」文字流光形成统一视觉语言。
  - **60fps 阻尼驱动与低功耗**：
    - 仅在 `.listening / .recognizing / .correcting` 且 `!HUDMotion.reduceMotion` 时运行 60fps `Timer`（`.common` 模式），每帧对每根柱子做快攻慢放阻尼插值（`alphaUp = 0.42`, `alphaDown = 0.22`）并以禁用隐式动画的 `CATransaction` 更新几何；隐藏或切结果态立刻停止定时器，后台零消耗。
    - `reduceMotion == true` 时不启定时器，呈现静态对称弧线并随状态切换纯色。

#### HUD-3 键帽徽章（Keycap Pill）与设备名按需展示

- 新增 `HUDShortcutBadge(key:action:)` 与 `HUDKeycapBadgeView`：
  - 键帽部分用半透明底（`white@0.10`）、`0.5pt` 描边（`white@0.20`）、`4pt` 圆角、`10.5pt` 半粗字体呈现按键名（如 `Esc`、`Fn🌐`）；动作词用 `11pt` 次级色紧随其后（`取消` / `结束` / `跳过`）。
  - 排在顶部行右侧、计时标签左侧；无提示或空间不足时自动隐藏，计时标签保持 `.required` 永不被挤出。
- 设备名展示策略：
  - 常规默认设备录音：状态行仅显示「录音中」。
  - `activeInputDevice.switchedByAuto == true`（蓝牙耳机自动改用内置麦克风）：录音开始前 `1.8s` 状态行显示「录音中 · <设备名>」，随后平滑回落「录音中」。
  - `flashWarning`（如静音探针、设备变化）：若当前已知输入设备名且文案未包含设备名，则在警示行附带缩短后的设备名线索，便于第一时间定位静音麦克风。

#### HUD-4 光学玻璃表面、不透明度映射与状态微光

- 拆分独立背景/装饰视图（`HUDChromeViews.swift`）：
  1. `HUDShadowView`：位于卡片外围，承载双层 `CALayer` 柔和投影（近距接触影 + 远距弥散影），`shadowPath` 在 `layout()` 中随卡片圆角矩形逐帧同步更新，窗口关闭系统 `hasShadow = false`，彻底消除变形时的阴影滞后与闪烁。
  2. `effectView`（`NSVisualEffectView`，`.hudWindow` / `.behindWindow` / `.active`）+ 内部 `dimView`：
     - `hudOpacity`（`0.4…1.0`，归一化 `t = (opacity - 0.4) / 0.6`）映射为：
       - `effectView.alphaValue = 0.58 + 0.42 * t`（通透磨砂 → 满载磨砂，拖动滑杆变化清晰可辨）；
       - `dimView.opacity = 0.12 + 0.56 * t`（轻烟玻璃 → 深曜石底）。
     - **绝不对 `effectView` 做 `layer.transform`**。
  3. `HUDAmbientGlowView`：位于 `effectView` 之上、前景之下，被卡片圆角裁剪；在左侧波形区域投射极克制（`alpha 0.11–0.15`）的径向状态柔光，随状态平滑切色（珊瑚红 / 琥珀橙 / 蓝紫 / 翠绿 / 警示红）。
  4. `HUDOpticalBorderView`：作为**独立顶层透明覆盖层**置于 `effectView` 之上（不随 `effectView.alphaValue` 变淡），绘制双层 `0.5pt` 描边：
     - 外层 `0.5pt` 深色 hairline（`black@0.38`），在浅色网页/白色窗口上轮廓利落；
     - 内层 `0.5pt` 顶部高光渐变（顶部 `white@0.26` → 底部 `white@0.06`），呈现玻璃受光厚度。

#### HUD-5 单事务流体布局提交与透明阴影边距

- 窗口子类化 `HUDPanel: NSPanel`，重写 `constrainFrameRect(_:to:)` 返回原值，使透明阴影边距 `shadowOutset`（上 `12pt`、左右 `20pt`、下 `26pt`）可自由贴近屏幕边缘而不被 AppKit 暗自顶偏；卡片可视矩形仍严格按 `screenMargin` 夹逼在 `screen.visibleFrame` 内。
- 所有宽高/展开/收起/行数变化收敛到统一的 `commitLayout(animated:)`：
  - 单次计算目标 `cardFrame`、`windowFrame`、`cornerRadius` 与 `previewLabel.alphaValue`；
  - 用单次 `NSAnimationContext.runAnimationGroup`（曲线 `CAMediaTimingFunction(controlPoints: 0.22, 1.0, 0.36, 1.0)`，时长 `0.20s`；`reduceMotion` 下 `≤ 0.15s`）原子完成，彻底消灭 `updateHudWidth` 与 `setExpanded` 并发打架。

#### HUD-6 智能贴底距与跟随插入点方向锁定

- `bottomCenter` 与 `bottomRight` 的 `screenBottomOffset` 从 `80pt` 调整为 **`24pt`**（`visibleFrame` 已避开 Dock，不再压住聊天/终端底部输入框）。
- `nearCursor`（跟随输入位置）：
  - 最大宽度收紧至 `420pt`；
  - 浮窗出现时调用 `FocusGeometry.preferredCaretPlacement(caret:reservedHeight:visible:gap:margin:)`（按 3 行展开高度预判空间），在本次听写期间锁定 `.below`（顶边锚定、向下生长）或 `.above`（底边锚定、向上生长），杜绝说长句时从光标下方突然瞬移到光标上方。

#### HUD-7 实时预览顶部渐隐、尾字平滑淡入与脉冲光标

- **顶部渐隐遮罩**：`fitPreview` 额外返回 `didScroll: Bool`。仅当触发整行滚动（`didScroll == true`）时，在 `previewClipView.layer` 上启用顶部 `10pt` 的 `CAGradientLayer` 透明度遮罩（顶部 `0.28` → 下方 `1.0`），暗示上方还有已录制的文字；未滚动时移除遮罩保持首行 100% 锐利。
- **尾字平滑淡入（`R8-D3` 升级）**：将 300ms 后的生硬跳色改为在 `0.26s` 内以平滑步进将新增/改写尾部文字从 `white@0.52` 淡入到 `labelColor`，减少连续出字时的闪烁感。
- **脉冲输入光标**：录音态且预览非空、非 `reduceMotion` 时，通过纯几何函数 `caretPoint(for:width:font:)`（不往字符串插字符、绝不影响断行与 `HUDLayoutTests`）在末字后方 `3pt` 放置一个 `2 × 13pt` 圆角珊瑚红/亮白脉冲微光标；行满贴边或进入识别/结果态时立即隐藏。

#### HUD-8 校对流光与入场/退场打磨

- 「校对中…」流光由纯灰阶微调为更通透的高光流扫，与蓝紫波形和蓝紫左侧微光协调。
- 入场动画：alpha `0 → 1` + 上移 `8pt`（`0.20s`，流畅减速曲线）；退场动画：alpha `1 → 0` + 轻下移 `4pt`（`0.18s`）；连读时平滑就位不闪烁。
- 所有动画严格响应 `HUDMotion.reduceMotion`。

#### HUD-9 非本期范围（留待后续 Phase 3 评估）

- 鼠标悬停暂停消失与非激活点击按钮（按 `HUD-D3` 保持完全鼠标穿透）。
- 新增配置项（如「极简胶囊模式」「顶部居中落点」「深浅色外观切换」「提示音开关」）。
- macOS 26+ `NSGlassEffectView`（Liquid Glass）条件接入（留待升级 macOS 26 后实测校准）。

### 2.4 macOS 文件变更清单

| 文件 | 变更 |
| --- | --- |
| `macos/Sources/VoiceTyper/UI/HUDChromeViews.swift` | **新增**：`HUDPanel`、`HUDShadowView`、`HUDOpticalBorderView`、`HUDAmbientGlowView`、`HUDKeycapBadgeView` |
| `macos/Sources/VoiceTyper/UI/HUDIndicatorViews.swift` | **重构**：移除 `PulseDotView`；升级 `WaveformView` 为 9 柱中心对称滚动波浪 + 60fps 阻尼平滑 + 识别/校对相移波浪 |
| `macos/Sources/VoiceTyper/UI/HUDMotion.swift` | **升级**：流体曲线、入场/退场时长、状态色板、流光与 `reduceMotion` 统一参数 |
| `macos/Sources/VoiceTyper/UI/RecordingHUDLayout.swift` | **升级**：新胶囊尺寸体系、`fitPreview` 返回 `didScroll`、`caretPoint`、双层不透明度映射、窗口/卡片阴影边距换算、按需设备名格式化 |
| `macos/Sources/VoiceTyper/UI/RecordingHUDController.swift` | **重构**：接入新视觉层、单事务 `commitLayout`、顶部渐隐遮罩、尾字平滑淡入、脉冲光标、结束态小胶囊收束、插入点方向锁定 |
| `macos/Sources/VoiceTyper/Support/RecordingHint.swift` | **升级**：新增 `HUDShortcutBadge`，返回结构化键帽提示 |
| `macos/Sources/VoiceTyper/Services/FocusGeometry.swift` | **升级**：新增 `CaretPlacement`、`preferredCaretPlacement`、锁定方向的 `originNearCaret` |
| `macos/Sources/VoiceTyper/Core/VoiceTyperController.swift` | **微调**：暴露 `recordingInputDevice: ActiveInputDevice?` |
| `macos/Sources/VoiceTyper/App/AppCoordinator.swift` | **微调**：传入 `ActiveInputDevice?` 与 `HUDShortcutBadge?` |
| `macos/Sources/VoiceTyper/Support/Localization/Strings+en.swift` | **同步**：增补 `结束` / `跳过`，清理不再使用的旧拼接键 |
| `macos/Tests/VoiceTyperTests/HUDLayoutTests.swift` 等 | **更新与增补**：覆盖新尺寸体系、`didScroll`、`caretPoint`、滚动波形纯算法、阴影边距换算、插入点方向锁定、双语完整性 |

---

## 3. Windows Fluent 规格（`WHUD-1` – `WHUD-8`）

### 3.1 Windows 已定决策（`WHUD-D1` – `WHUD-D4`）

| # | 决策 | 结论 |
| --- | --- | --- |
| WHUD-D1 | 形态与设备名策略 | 起步瘦身为 `196…280px × 40px`（@96DPI）Fluent 圆角条；常规默认麦克风隐藏设备名，仅在蓝牙自动切换内置麦（前 1.8s）与 `FlashWarning` 时附带设备名；单行确认态（「已输入」「已取消」）收束回 `128…340px` 紧凑条 |
| WHUD-D2 | 波形方案 | **9 柱中心对称滚动波浪（方案 B）**，抽出无 UI 依赖的 `HudWaveformModel`（60fps 阻尼平滑），移除左侧冗余的独立圆点，合并为单一核心指示器 |
| WHUD-D3 | 鼠标交互 | **保持纯展示、完全点击穿透**（`WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`） |
| WHUD-D4 | 平台红线与兼容 | 保留 `_useDwmRoundCorners` 与双圆角策略不变量；保留 `ProgressPainted` 首帧打点、`Preparing`/`Inserting` 阶段、`>2s` 等待计时、`15s` 倒计时、`ShowSample` 预览；配置 `config.yaml` schema 零新增字段 |

### 3.2 Windows 详细规格（`WHUD-1` – `WHUD-7`）

#### WHUD-1 Fluent 紧凑三态尺寸体系与单行收束

- 紧凑高度 `CompactHeight = 40`（@96DPI，原 `48`），Region 圆角 `10px`（@96DPI，与 Win11 `DWMWCP_ROUND` 视觉一致）。
- 录音/识别紧凑宽度：`196…280px`（原 `400…460`）。
- 展开态两档（单次听写只增不减）：短句 `380px`，长句 `540px`（`NearCursor` 限缩至 `420px`）；最多 3 行按整行滚动。
- 单行一次性确认（「已输入」「已取消」等无正文 `Transient`）：重置 `_widthFloor`，收束到 `128…340px` 居中呈现。

#### WHUD-2 单一核心指示器与 9 柱中心对称滚动波浪（`HudWaveformModel`）

- 移除左侧重复的 `12px` 脉冲圆点；过程态展示 `44 × 22px` 的 9 柱中心对称滚动波浪，结果态展示 `16 × 16px` Fluent 状态圆徽图标。
- `HudWaveformModel`（`windows/UI/HudWaveformModel.cs`）：
  - 6 种模式：`Idle`、`Preparing`（冷灰低幅温和唤醒呼吸波）、`Recording`（5 槽中心向外推进能量环 + 对称包络 `[1.0, 0.86, 0.68, 0.48, 0.30]` + 珊瑚红高能提亮）、`Recognizing`（琥珀金左→右相移流波，4.2–13.5px 清晰振幅）、`Correcting`（Fluent 蓝紫渐变相移流波）、`Inserting`（冰青柔和收敛流波）。
  - 60fps（`16ms` 定时器，基于 `Stopwatch` 真实 `dt` 推进），快攻慢放阻尼平滑（`attack = 0.42`, `release = 0.22`）；关闭动画（`!MotionEnabled`）时展示静态对称弧线并按需停帧。

#### WHUD-3 Fluent 表面质感、顶部受光描边与高对比度回退

- **Fluent Smoke 纵深表面**：纵向微渐变底色（`RGB(42, 43, 48) → RGB(28, 29, 33)`），替代生硬平涂黑底。
- **左侧状态微光**：在左侧波形/图标周边绘制克制（`alpha ≤ 32`）的径向柔光，随状态色同步切换。
- **Fluent Control Elevation 双层描边**：
  - Region 路径（`!_useDwmRoundCorners`）：外圈 `1px` 深色轮廓（`black@105`，浅色窗口下轮廓锐利）+ 内圈 `1px` 顶部高亮渐变描边（顶 `white@56` → 底 `white@16`）；
  - DWM 路径（`_useDwmRoundCorners`）：在客户区顶边内沿补一条极轻的 `1px` 顶部光泽线（`white@26`），与 Win11 原生 DWM 圆角与投影融为一体。
- **高对比度适配**：`SystemInformation.HighContrast == true` 时自动回退系统 `SystemColors.Window`、`SystemColors.WindowText`、`SystemColors.Highlight` 高对比边框。

#### WHUD-4 Windows 键帽微徽章（Fluent Keycap）与按需设备名

- 右侧（计时左侧）绘制带细微底部键帽棱边的 Fluent 键帽徽章：
  - **纠错中**：`[<热键>] 跳过`（取代原状态行拼接文案）；
  - **Toggle 模式录音中**：`[<热键>] 结束`。
- 设备名策略：
  - 常规默认麦克风不常驻；
  - `ActiveInputDevice.SwitchedByAuto == true`（蓝牙自动切换内置麦）在录音开头 `1.8s` 展示「录音中 · <设备名>」随后自动回落；
  - `FlashWarning` 在录音期自动附带当前截断后的输入设备名。

#### WHUD-5 贴底距优化与插入点方向锁定

- `BottomInset` 从 `80px` 调整为 **`20px`**（Win11 Flyout 距任务栏标准间距，避开底部聊天/终端输入框）。
- `NearCursor` 模式：最大宽度收窄至 `420px`；定锚时调用 `HudTextLayout.ChooseCaretPlacement(...)` 按三行预留高度锁定 `Below` 或 `Above`，整段听写锚定贴近光标的一边，不再说到多行时上下翻跳。

#### WHUD-6 平滑几何形变插值

- 窗口已可见且 `MotionEnabled == true` 时，宽/高/位置变更经 `~150ms` `easeOutCubic` 逐帧平滑过渡（复用 16ms 动画定时器，到位后若无活跃波浪自动停帧）；首次呈现或系统关闭动画时立即就位。
- 淡入淡出改用平滑插值（入场 ~140ms / 退场 ~120ms），保留 `CanFade` 守卫不破坏 `Opacity = 1.0` 下的 DWM 圆角。

#### WHUD-7 预览顶部渐隐、尾字平滑淡入、脉冲光标与纠错真流光

- **顶部渐隐**：`HudTextLayout.LastLinesWithScroll` 返回 `DidScroll`；仅当超三行滚出顶部时，对第 1 行文字施加纵向 `LinearGradientBrush`（顶 `alpha 95` → 下 `alpha 235`），直观提示上方有已录制文字。
- **尾字平滑淡入**：将 300ms 固定暗色改为 `280ms` 内连续 ease-out 从 `alpha 135 → 235` 平滑过渡。
- **脉冲输入光标**：录音态且有预览文本、开启动画时，在末行末尾绘制 `2 × 13px` 圆角珊瑚白呼吸光标（行满放不下时自动隐藏，不修改文本、不影响折行）。
- **纠错流光文字**：纠错态以横向移动的 `LinearGradientBrush` 在状态文字上扫过高光带，与蓝紫流动波形呼应。

---

## 4. 双端验证清单

### 4.1 macOS 自动化与真机手工核验

- **自动化验证**：运行 `cd macos && ruby scripts/generate_xcodeproj.rb` 与 `xcodebuild -project VoiceTyper.xcodeproj -scheme VoiceTyper -destination 'platform=macOS' test`，全量单元测试通过（含 `HUDLayoutTests`、`HUDMotionTests`、`FocusGeometryTests`、`LocalizationTests`）。
- **真机手工核验（Apple Silicon macOS）**：
  1. **起步与三态形变**：按住热键说话 → 确认起步为紧凑小胶囊（不含默认麦克风名）→ 说短句平滑展宽 → 说长句超三行整行滚动且顶部有微弱渐隐 → 松键进入识别（琥珀流波清晰可见）→ 开启校对时平滑过渡蓝紫流波 + 流光文字 + 跳过键帽 → 插入完成平滑收束为小确认胶囊淡出。
  2. **双背景材质对比**：分别在深色 IDE（Xcode / VS Code）和纯白网页/备忘录上唤出 HUD，在「设置 → 通用」拖动不透明度 `40%…100%`，确认边缘双层描边始终清晰、文字可读、背景透明度变化明显。
  3. **9 柱滚动声波**：轻声说话、大声说话、停顿静音交替，观察声波从中心向两侧流畅荡开与回落；连续说话无卡顿、无阴影重影。
  4. **定位与方向锁定**：`bottomCenter` 确认不压住微信/Slack/终端底部输入框；`nearCursor` 在屏幕中下部接近底沿位置说 3 行长句，确认宽度紧凑且不发生从下方瞬移到上方的跳动。
  5. **蓝牙自动切换与静音排障**：静音麦克风录音 1.5s，确认橙色警示行带出当前设备名。
  6. **无障碍减动画**：打开「系统设置 → 辅助功能 → 显示 → 减少动态效果」，确认无弹跳、无波浪滚动、无流光、无脉冲光标，仅保留静态对称声波与 ≤0.15s 颜色/透明度过渡。

### 4.2 Windows 自动化与真机手工核验（`WHUD-8`）

1. **构建与单测**：在带 .NET 10 SDK 的 Windows 环境运行 `cd windows && dotnet test`，确认 `HudTextLayoutTests`、`HudWaveformModelTests`、`HudCornerStrategyTests`、`LocalizationTests` 全量通过且 0 警告。
2. **Win11 双圆角路径对比**：分别在不透明度 `85%`（分层 Region 路径 + 双层 Fluent 描边）与 `100%`（Win11 原生 DWM 圆角 + 顶光细线）下测试，在白色记事本/Word 与深色 VS Code 上确认无消失、无残影、边界清晰。
3. **全阶段视觉流**：观察 `Preparing`（冷灰唤醒波）→ `Recording`（珊瑚红 9 柱对称涟漪 + 脉冲光标）→ 超三行顶部渐隐滚动 → `Recognizing`（琥珀流波）→ `Correcting`（蓝紫流波 + 流光文字 + 跳过键帽）→ `Inserting`（冰青收敛波）→ `已输入` 收束小胶囊。
4. **定位与多 DPI**：检查 100% / 150% / 200% DPI 缩放；检查 `BottomCenter` 贴任务栏 `20px` 不压聊天框；检查 `NearCursor` 在屏幕偏下方说 3 行不翻跳、宽度紧凑。
5. **无障碍**：关闭系统「动画效果」与开启「高对比度」模式各测一次，确认无闪烁且高对比度下完全可读。
