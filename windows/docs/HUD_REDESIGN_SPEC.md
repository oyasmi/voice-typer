# VoiceTyper Windows · 桌面 HUD Fluent 视觉与动效重设计规格

[← Windows 目录](../README.md) · [架构设计](../DESIGN.md) · [评审历史](REVIEW_HISTORY.md) · [真机验证清单](VERIFICATION.md)

| 项 | 内容 |
| --- | --- |
| 状态 | **已实施（静态代码审查通过，待 .NET SDK 测试与 Windows 真机肉眼核验）** |
| 适用范围 | `windows/`（.NET 10 + WinForms，Windows 10 / 11 x64 & arm64） |
| 编号 | `WHUD-<序号>`，例如 `WHUD-1`。代码注释引用编号时只写编号 |
| 对照 | 与 `macos/docs/HUD_REDESIGN_SPEC.md` 保持体验理念一致，视觉语言按 **Windows 11 Fluent Design 2** 习惯本土化 |

> **证据口径**（沿用 `REVIEW_HISTORY.md` §5.2）：本次在无 .NET SDK 的 macOS 主机上完成编码与静态审查，**未运行 `dotnet build` / `dotnet test`，也未在 Windows 真机硬件验证**；必须区分「代码审查通过」与「编译/真机验证通过」。

---

## 1. 设计理念：为什么不直接复刻 macOS，而做 Windows 原生 Fluent 风格

macOS 与 Windows 的桌面视觉语言和底层渲染约束存在本质差异：

| 维度 | macOS 版（Glass Pill） | Windows 版（Fluent Flyout） |
| --- | --- | --- |
| **圆角语言** | 大曲率药丸胶囊（`R=20 / 18pt` continuous squircle） | 干练克制的 **Win11 Fluent 圆角条/卡片**（Region 路径 `10px`，与 Win11 原生 `DWMWCP_ROUND` `8px` 和谐一致） |
| **表面与层级** | 系统 `NSVisualEffectView` 背景模糊 + 外扩透明阴影 | **Fluent Smoke 纵深渐变面**（`#2A2B30 → #1C1D21`）+ **Control Elevation 顶部受光描边** + 外圈深色 hairline；不透明度 100% 时直接享受 Win11 原生 DWM 圆角与投影 |
| **状态语义** | 录音 → 识别 → 校对 → 完成 | 完整保留 Windows 独有阶段：**Preparing（麦克风唤醒中）→ Recording → Recognizing → Correcting（Copilot 蓝紫流光）→ Inserting（正在输入…）→ 完成** |
| **平台红线** | 绝不对 `NSVisualEffectView` 做 transform | 严守 `HudCornerStrategyTests` 不变量：**分层窗口（`Opacity < 1`）禁用 DWM 圆角走 Region，不透明（`Opacity = 1`）走 Win11 DWM 圆角**；不复活已否决的 C5 逐像素 alpha（`UpdateLayeredWindow`） |
| **无障碍** | `accessibilityDisplayShouldReduceMotion` | 同时尊重 `SystemInformation.UIEffectsEnabled`（减少动画）与 `SystemInformation.HighContrast`（Windows 高对比度模式） |

---

## 2. 已定决策

| # | 决策 | 结论 |
| --- | --- | --- |
| WHUD-D1 | 形态与设备名策略 | 起步瘦身为 `196…280px × 40px`（@96DPI）Fluent 圆角条；常规默认麦克风隐藏设备名，仅在蓝牙自动切换内置麦（前 1.8s）与 `FlashWarning` 时附带设备名；单行确认态（「已输入」「已取消」）收束回 `128…340px` 紧凑条 |
| WHUD-D2 | 波形方案 | **9 柱中心对称滚动波浪（方案 B）**，抽出无 UI 依赖的 `HudWaveformModel`（60fps 阻尼平滑），移除左侧冗余的独立圆点，合并为单一核心指示器 |
| WHUD-D3 | 鼠标交互 | **保持纯展示、完全点击穿透**（`WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`） |
| WHUD-D4 | 平台红线与兼容 | 保留 `_useDwmRoundCorners` 与双圆角策略不变量；保留 `ProgressPainted` 首帧打点、`Preparing`/`Inserting` 阶段、`>2s` 等待计时、`15s` 倒计时、`ShowSample` 预览；配置 `config.yaml` schema 零新增字段 |

---

## 3. 详细规格（WHUD-1 ~ WHUD-8）

### WHUD-1 Fluent 紧凑三态尺寸体系与单行收束

- 紧凑高度 `CompactHeight = 40`（@96DPI，原 `48`），Region 圆角 `10px`（@96DPI，与 Win11 `DWMWCP_ROUND` 视觉一致）。
- 录音/识别紧凑宽度：`196…280px`（原 `400…460`）。
- 展开态两档（单次听写只增不减）：短句 `380px`，长句 `540px`（`NearCursor` 限缩至 `420px`）；最多 3 行按整行滚动。
- 单行一次性确认（「已输入」「已取消」等无正文 `Transient`）：重置 `_widthFloor`，收束到 `128…340px` 居中呈现。

### WHUD-2 单一核心指示器与 9 柱中心对称滚动波浪（`HudWaveformModel`）

- 移除左侧重复的 `12px` 脉冲圆点；过程态展示 `44 × 22px` 的 9 柱中心对称滚动波浪，结果态展示 `16 × 16px` Fluent 状态圆徽图标。
- `HudWaveformModel`（`UI/HudWaveformModel.cs`）：
  - 6 种模式：`Idle`、`Preparing`（冷灰低幅温和唤醒呼吸波）、`Recording`（5 槽中心向外推进能量环 + 对称包络 `[1.0, 0.86, 0.68, 0.48, 0.30]` + 珊瑚红高能提亮）、`Recognizing`（琥珀金左→右相移流波，4.2–13.5px 清晰振幅）、`Correcting`（Fluent 蓝紫渐变相移流波）、`Inserting`（冰青柔和收敛流波）。
  - 60fps（`16ms` 定时器，基于 `Stopwatch` 真实 `dt` 推进），快攻慢放阻尼平滑（`attack = 0.42`, `release = 0.22`）；关闭动画（`!MotionEnabled`）时展示静态对称弧线并按需停帧。

### WHUD-3 Fluent 表面质感、顶部受光描边与高对比度回退

- **Fluent Smoke 纵深表面**：纵向微渐变底色（`RGB(42, 43, 48) → RGB(28, 29, 33)`），替代生硬平涂黑底。
- **左侧状态微光**：在左侧波形/图标周边绘制克制（`alpha ≤ 32`）的径向柔光，随状态色同步切换。
- **Fluent Control Elevation 双层描边**：
  - Region 路径（`!_useDwmRoundCorners`）：外圈 `1px` 深色轮廓（`black@105`，浅色窗口下轮廓锐利）+ 内圈 `1px` 顶部高亮渐变描边（顶 `white@56` → 底 `white@16`）；
  - DWM 路径（`_useDwmRoundCorners`）：在客户区顶边内沿补一条极轻的 `1px` 顶部光泽线（`white@26`），与 Win11 原生 DWM 圆角与投影融为一体。
- **高对比度适配**：`SystemInformation.HighContrast == true` 时自动回退系统 `SystemColors.Window`、`SystemColors.WindowText`、`SystemColors.Highlight` 高对比边框。

### WHUD-4 Windows 键帽微徽章（Fluent Keycap）与按需设备名

- 右侧（计时左侧）绘制带细微底部键帽棱边的 Fluent 键帽徽章：
  - **纠错中**：`[<热键>] 跳过`（取代原状态行拼接文案）；
  - **Toggle 模式录音中**：`[<热键>] 结束`。
- 设备名策略：
  - 常规默认麦克风不常驻；
  - `ActiveInputDevice.SwitchedByAuto == true`（蓝牙自动切换内置麦）在录音开头 `1.8s` 展示「录音中 · <设备名>」随后自动回落；
  - `FlashWarning` 在录音期自动附带当前截断后的输入设备名。

### WHUD-5 贴底距优化与插入点方向锁定

- `BottomInset` 从 `80px` 调整为 **`20px`**（Win11 Flyout 距任务栏标准间距，避开底部聊天/终端输入框）。
- `NearCursor` 模式：最大宽度收窄至 `420px`；定锚时调用 `HudTextLayout.ChooseCaretPlacement(...)` 按三行预留高度锁定 `Below` 或 `Above`，整段听写锚定贴近光标的一边，不再说到多行时上下翻跳。

### WHUD-6 平滑几何形变插值

- 窗口已可见且 `MotionEnabled == true` 时，宽/高/位置变更经 `~150ms` `easeOutCubic` 逐帧平滑过渡（复用 16ms 动画定时器，到位后若无活跃波浪自动停帧）；首次呈现或系统关闭动画时立即就位。
- 淡入淡出改用平滑插值（入场 ~140ms / 退场 ~120ms），保留 `CanFade` 守卫不破坏 `Opacity = 1.0` 下的 DWM 圆角。

### WHUD-7 预览顶部渐隐、尾字平滑淡入、脉冲光标与纠错真流光

- **顶部渐隐**：`HudTextLayout.LastLinesWithScroll` 返回 `DidScroll`；仅当超三行滚出顶部时，对第 1 行文字施加纵向 `LinearGradientBrush`（顶 `alpha 95` → 下 `alpha 235`），直观提示上方有已录制文字。
- **尾字平滑淡入**：将 300ms 固定暗色改为 `280ms` 内连续 ease-out 从 `alpha 135 → 235` 平滑过渡。
- **脉冲输入光标**：录音态且有预览文本、开启动画时，在末行末尾绘制 `2 × 13px` 圆角珊瑚白呼吸光标（行满放不下时自动隐藏，不修改文本、不影响折行）。
- **纠错流光文字**：纠错态以横向移动的 `LinearGradientBrush` 在状态文字上扫过高光带，与蓝紫流动波形呼应。

### WHUD-8 真机验证清单（待在 Windows 10 / 11 上执行）

1. **构建与单测**：在带 .NET 10 SDK 的 Windows 环境运行 `cd windows && dotnet test`，确认 `HudTextLayoutTests`、`HudWaveformModelTests`、`HudCornerStrategyTests`、`LocalizationTests` 全量通过且 0 警告。
2. **Win11 双圆角路径对比**：分别在不透明度 `85%`（分层 Region 路径 + 双层 Fluent 描边）与 `100%`（Win11 原生 DWM 圆角 + 顶光细线）下测试，在白色记事本/Word 与深色 VS Code 上确认无消失、无残影、边界清晰。
3. **全阶段视觉流**：观察 `Preparing`（冷灰唤醒波）→ `Recording`（珊瑚红 9 柱对称涟漪 + 脉冲光标）→ 超三行顶部渐隐滚动 → `Recognizing`（琥珀流波）→ `Correcting`（蓝紫流波 + 流光文字 + 跳过键帽）→ `Inserting`（冰青收敛波）→ `已输入` 收束小胶囊。
4. **定位与多 DPI**：检查 100% / 150% / 200% DPI 缩放；检查 `BottomCenter` 贴任务栏 `20px` 不压聊天框；检查 `NearCursor` 在屏幕偏下方说 3 行不翻跳、宽度紧凑。
5. **无障碍**：关闭系统「动画效果」与开启「高对比度」模式各测一次，确认无闪烁且高对比度下完全可读。
