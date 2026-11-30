# VoiceTyper 应用图标候选方案（Candidates 01–04）

> **定稿说明**：已选定 **Candidate 02「语落成章 · Speech Drop」**（[`candidate-02-speech-drop.svg`](candidate-02-speech-drop.svg) / [`candidate-02-speech-drop.png`](candidate-02-speech-drop.png)）作为正式应用图标来源，并落地为 `macos/Resources/AppIcon.icns` 与 `windows/Assets/icon.ico`。本目录完整保留 01–04 全部候选资产，作为设计决策的可追溯归档。

![VoiceTyper 应用图标候选总览](overview-comparison.png)

- **总览对比图**：[`overview-comparison.png`](overview-comparison.png)（含浅色/深色背景、64–16px 实寸与 macOS Dock / Windows 11 任务栏模拟）
- **交互式画板**：[`preview-board.html`](preview-board.html)（浏览器离线直开）

---

## 交付清单与目录结构

所有主源稿采用 `1024 × 1024` 画布（透明 RGBA 背景 + Apple 连续曲率超椭圆主体 `[100..924]`，纯 SVG 1.1 滤镜与矢量路径）：

| 候选编号 | 方案名称 | SVG 矢量源稿 | 1024×1024 主预览图 | 多尺寸预览（`sizes/`） |
| --- | --- | --- | --- | --- |
| **01** | **声波凝针 · Wave to Caret** | [`candidate-01-wave-to-caret.svg`](candidate-01-wave-to-caret.svg) | [`candidate-01-wave-to-caret.png`](candidate-01-wave-to-caret.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |
| **02** | **语落成章 · Speech Drop** | [`candidate-02-speech-drop.svg`](candidate-02-speech-drop.svg) | [`candidate-02-speech-drop.png`](candidate-02-speech-drop.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |
| **03** | **声轨折印 · VT Monogram** | [`candidate-03-vt-monogram.svg`](candidate-03-vt-monogram.svg) | [`candidate-03-vt-monogram.png`](candidate-03-vt-monogram.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |
| **04** | **静默声舱 · Local Capsule** | [`candidate-04-local-capsule.svg`](candidate-04-local-capsule.svg) | [`candidate-04-local-capsule.png`](candidate-04-local-capsule.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |

> 注：`sizes/` 目录已覆盖 macOS `AppIcon.icns`（`16, 32, 64, 128, 256, 512` + 根目录 `1024`）与 Windows `icon.ico`（`16, 32, 48, 64, 128, 256`）所需的全套位图预览尺寸，本阶段**未打包生成最终 `.icns` / `.ico` 容器**。

---

## 四套候选横向对比

| 维度 | 01 · 声波凝针 | 02 · 语落成章 | 03 · 声轨折印 | 04 · 静默声舱 |
| --- | --- | --- | --- | --- |
| **视觉隐喻** | 从左至右：声波收敛化作编辑光标 | 对话气泡化作右下落字笔尖 | V 声波折线一笔连入 T 光标横梁 | 物理热键键帽 + 本机对称声波舱 |
| **底板调性** | 深曜石午夜蓝黑（暗色玻璃风） | 日光白瓷（清爽亮色生产力风） | 暖钛石墨金属（专业硬核工具风） | 苍松深翡翠立体键帽（离线安全风） |
| **主色搭配** | 电光青蓝 `#38BDF8` + 珊瑚橙 `#FF6448` | 宝石靛蓝 `#2563EB` → 青碧 `#0D9488` | 琥珀金橙 `#F59E0B` → 暖象牙白 `#FFFBEB` | 薄荷翠绿 `#34D399` → 冰白 `#ECFDF5` |
| **推荐首选场景** | 与新版暗色桌面 HUD 视觉完全统一的主力桌面图标 | 偏爱 Apple 原生亮色体系、亲和轻快的日常写作群体 | GitHub 仓库/组织品牌徽标、跨平台强识别符号 | 突出「按住热键 + 100% 本地离线零上传」产品特质 |

---

## 各候选详细说明

### Candidate 01：声波凝针（`candidate-01-wave-to-caret`）

<img src="candidate-01-wave-to-caret.png" width="180" alt="Candidate 01 Wave to Caret" />

- **核心隐喻**：左侧三道圆润声波胶囊逐级聚焦，在右侧定格为一枚带柔和内倒角的现代编辑器 `I-Beam` 插入光标——不画具象麦克风或碎键盘，直观表达「开口说话 → 文字即刻落在光标处」。
- **配色方案**：
  - 底板：深曜石蓝黑渐变（`#1B2642` → `#0F172A` → `#080C17`）+ 顶部微白光学内高光；
  - 声波：天空蓝至冰青渐变（`#3B82F6` → `#38BDF8` → `#F0F9FF`）；
  - 光标：活力珊瑚琥珀渐变（`#FFA06A` → `#FF6448` → `#E13D2D`），与 macOS 新版 HUD 的录音珊瑚色视觉语言一脉相承。
- **适用理由**：功能指向性最直接，冷暖双色分区让用户第一眼同时读出「语音」与「文本光标」，与桌面常驻 HUD 的暗色磨砂质感高度协调。
- **缩小与跨平台注意点**：最小笔宽 `≥ 56px`（1024 基准），在 `16×16` 下冷蓝声波与暖橙光标仍呈清晰左蓝右橙双色对比；定稿生成 Windows 托盘 `16×16` / `32×32` 专用帧时，可将外圈 `100px` 留白适度裁至 `36–48px` 以放大托盘视觉占比。

---

### Candidate 02：语落成章（`candidate-02-speech-drop`）

<img src="candidate-02-speech-drop.png" width="180" alt="Candidate 02 Speech Drop" />

- **核心隐喻**：三圆角一落尖的「水滴气泡印章」右下角自然收束为 45° 插入尖角；内部上方为柔和流动的人声曲线（`∿`），下方化为整齐成稿的纯白横条与青绿光标竖拍（`— |`），象征口述自然整理成带标点的书面文字并落入当前焦点。
- **配色方案**：
  - 底板：日光白瓷渐变（`#FFFFFF` → `#E4ECF7`）配中性冷灰蓝外沿描边（`#CBD5E1` → `#94A3B8`）；
  - 主体：宝石靛蓝至青碧斜向渐变（`#3B82F6` → `#2563EB` → `#0D9488`）；
  - 内部符号：冰蓝白声线 `#E0F2FE`、纯白文本条 `#FFFFFF`、亮薄荷光标 `#5EEAD4`。
- **适用理由**：四套中唯一的明快亮色底板方案，亲和力强、无技术压迫感；外沿灰阶收边保证在 GitHub 纯白背景（`#FFFFFF`）下轮廓依然干净利落，在深色桌面与 Windows 深色任务栏上更是一眼跳出。
- **缩小与跨平台注意点**：`32×32` 及以上能完整辨识内部声线与文本横条；在 `16×16` 极小尺寸下，内部细节退居为白色微横纹，整体依靠高饱和蓝青水滴剪影保持辨识度。若用于 macOS 顶部菜单栏单色状态图标（Template Image），建议单独提取水滴轮廓与内部负空间镂空。

---

### Candidate 03：声轨折印（`candidate-03-vt-monogram`）

<img src="candidate-03-vt-monogram.png" width="180" alt="Candidate 03 VT Monogram" />

- **核心隐喻**：以包豪斯几何宽丝带将品牌首字母 **V（Voice，震荡下探又跃升的声波折角）** 与 **T（Typer，稳定平直的输入顶梁与竖直光标落柱）** 一笔贯通——左动右静，既构成专属字母徽标，又隐喻波动语音归于工整字句。
- **配色方案**：
  - 底板：暖钛石墨渐变（`#302D32` → `#1D1B1F` → `#111013`）+ 暖金中心微光；
  - V 声翼：暖橙至琥珀金渐变（`#EA580C` → `#F59E0B` → `#FDE68A`）；
  - T 光标梁柱：暖象牙白渐变（`#FFFBEB` → `#D6D3D1`）。
- **适用理由**：品牌识别度最高、记忆点最强，避开了市面上语音软件同质化的蓝紫声波柱，兼具硬件级本机工具的克制与稳重，极其适合 GitHub 项目主页、Release 海报与跨平台统一品牌标识。
- **缩小与跨平台注意点**：笔画粗达 `78px` 且负空间开阔，在 `16×16` 尺寸下 `VT` 连字结构依然锐利可读；定稿制作小尺寸 `.ico` 时无需简化内部结构。

---

### Candidate 04：静默声舱（`candidate-04-local-capsule`）

<img src="candidate-04-local-capsule.png" width="180" alt="Candidate 04 Local Capsule" />

- **核心隐喻**：外框采用带微倒角裙边的实体**热键键帽（Tactile Keycap）**造型，呼应「无需切换输入法，按住 `Fn` / 右 `Ctrl` 即说」的核心交互；键帽凹盘中央悬浮中心对称三柱声波与底部落字横标，以翡翠绿安全色系传达「100% 本机离线运行、录音绝不出电脑」的隐私承诺。
- **配色方案**：
  - 键帽裙边与顶面：深苍松墨绿（`#133832` → `#051210`）与翡翠暗玉（`#16423B` → `#0B221F`）；
  - 声波与基准横标：薄荷青绿至纯白渐变（`#10B981` → `#5EEAD4` → `#FFFFFF`）。
- **适用理由**：紧扣 VoiceTyper 最核心的两个差异点——「物理热键触发」与「本机离线隐私」（与根 README 的绿色 `100% Local Offline` 徽章呼应），中心轴对称图形稳重耐看。
- **缩小与跨平台注意点**：`1024–128px` 下键帽双层阶梯质感细腻；缩至 `32×32` / `16×16` 时外圈键帽微倒角自然弱化为单层深绿底板，中心高明度三竖一横主图形占主导。若定稿为 Windows 托盘图标，建议在 `16×16` / `24×24` 帧省去外层键帽裙边、仅保留内层圆角底板与三柱一横图形以获得最大像素清晰度。

---

## GitHub 页面与宣发字标搭配建议（不入图标本体）

所有候选图标本体均保持**纯图形无文字**，避免小尺寸糊字。在 GitHub `README.md` 顶部横幅、DMG 安装背景或官网页面与图标并排展示时，建议在图标右侧或下方独立排版字标：

- **字体建议**：英文使用无衬线几何/人文体 `Inter`、`SF Pro Display` 或 `Plus Jakarta Sans`（字重 `600 SemiBold` 或 `700 Bold`，字距 `-0.02em`），拼写保持驼峰 **`VoiceTyper`**；中文副标题搭配 `PingFang SC` / `HarmonyOS Sans SC` 常体。
- **字标取色**：浅色页面统一取深石板色 `#0F172A`，深色页面取 `#F8FAFC`；无需对字母做花哨渐变，让主图标承担唯一色彩焦点。

---

## 定稿与落地记录

最终选定 **Candidate 02：语落成章（`candidate-02-speech-drop`）** 正式接入两端工程：

1. **macOS (`macos/Resources/AppIcon.icns`)**：包含 `16 / 32 / 64 / 128 / 256 / 512 / 1024` 全尺寸层（`ic04`、`ic05` ARGB PackBits 层及 `ic11`、`ic12`、`ic07`、`ic13`、`ic08`、`ic14`、`ic09`、`ic10` Retina PNG 层，保留圆角与透明通道）。
2. **Windows (`windows/Assets/icon.ico`)**：包含 `16 / 24 / 32 / 48 / 64 / 128 / 256` 七层 32-bit RGBA 图标资源（`256×256` PNG 压缩帧与其余尺寸 32-bit DIB 帧）。
