# VoiceTyper 应用图标候选方案（Candidates 01–04）

> **定稿说明**：已选定 **Candidate 02「语落成章 · Speech Drop」**（[`candidate-02-speech-drop.svg`](candidate-02-speech-drop.svg) / [`candidate-02-speech-drop.png`](candidate-02-speech-drop.png)）作为正式应用图标来源，并根据真实 macOS 打包反馈完成 **V2 优化**（去掉外层白瓷圆角方底、外描边与大面积外投影，四角与主体外部保持真正透明，将蓝青水滴气泡主体放大至画布跨度 `87.5%`，解决白色/浅色背景下有效图形偏小、辨识不清的问题），同步更新 `macos/Resources/AppIcon.icns` 与 `windows/Assets/icon.ico`。V1 初版源稿与预览已完整归档至 [`archive/candidate-02-speech-drop-v1.svg`](archive/candidate-02-speech-drop-v1.svg) 与 [`archive/candidate-02-speech-drop-v1.png`](archive/candidate-02-speech-drop-v1.png)，其余 01 / 03 / 04 候选保持原样留档。

![VoiceTyper 应用图标候选总览](overview-comparison.png)

- **总览对比图**：[`overview-comparison.png`](overview-comparison.png)（含浅色/深色背景、64–16px 实寸与 macOS Dock / Windows 11 任务栏模拟）
- **交互式画板**：[`preview-board.html`](preview-board.html)（浏览器离线直开）

---

## 交付清单与目录结构

所有主源稿采用 `1024 × 1024` 透明 RGBA 画布（纯矢量路径与 SVG 滤镜，不含 `<text>` 节点；Candidates 01 / 03 / 04 采用 `[100..924]` 连续曲率超椭圆底板，定稿 **Candidate 02 V2** 采用去底板自由轮廓 `[64..960]` 放大主体）：

| 候选编号 | 方案名称 | SVG 矢量源稿 | 1024×1024 主预览图 | 多尺寸预览（`sizes/`） |
| --- | --- | --- | --- | --- |
| **01** | **声波凝针 · Wave to Caret** | [`candidate-01-wave-to-caret.svg`](candidate-01-wave-to-caret.svg) | [`candidate-01-wave-to-caret.png`](candidate-01-wave-to-caret.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |
| **02（定稿 V2）** | **语落成章 · Speech Drop** | [`candidate-02-speech-drop.svg`](candidate-02-speech-drop.svg) | [`candidate-02-speech-drop.png`](candidate-02-speech-drop.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |
| **02（归档 V1）** | **语落成章 · 白瓷底初版** | [`archive/candidate-02-speech-drop-v1.svg`](archive/candidate-02-speech-drop-v1.svg) | [`archive/candidate-02-speech-drop-v1.png`](archive/candidate-02-speech-drop-v1.png) | 初版留档 |
| **03** | **声轨折印 · VT Monogram** | [`candidate-03-vt-monogram.svg`](candidate-03-vt-monogram.svg) | [`candidate-03-vt-monogram.png`](candidate-03-vt-monogram.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |
| **04** | **静默声舱 · Local Capsule** | [`candidate-04-local-capsule.svg`](candidate-04-local-capsule.svg) | [`candidate-04-local-capsule.png`](candidate-04-local-capsule.png) | `512 / 256 / 128 / 64 / 48 / 32 / 16` px |

> 注：`sizes/` 目录覆盖 `512 / 256 / 128 / 64 / 48 / 32 / 16` 多尺寸 PNG 预览；定稿 Candidate 02 V2 已正式打包更新至 `macos/Resources/AppIcon.icns` 与 `windows/Assets/icon.ico`。

---

## 四套候选横向对比

| 维度 | 01 · 声波凝针 | 02 · 语落成章（定稿 V2） | 03 · 声轨折印 | 04 · 静默声舱 |
| --- | --- | --- | --- | --- |
| **视觉隐喻** | 从左至右：声波收敛化作编辑光标 | 对话气泡化作右下落字笔尖 | V 声波折线一笔连入 T 光标横梁 | 物理热键键帽 + 本机对称声波舱 |
| **底板调性** | 深曜石午夜蓝黑（暗色玻璃风） | 全透明去底板，高饱和水滴主体直出 | 暖钛石墨金属（专业硬核工具风） | 苍松深翡翠立体键帽（离线安全风） |
| **主色搭配** | 电光青蓝 `#38BDF8` + 珊瑚橙 `#FF6448` | 宝石靛蓝 `#2563EB` → 青碧 `#0D9488` | 琥珀金橙 `#F59E0B` → 暖象牙白 `#FFFBEB` | 薄荷翠绿 `#34D399` → 冰白 `#ECFDF5` |
| **推荐首选场景** | 与新版暗色桌面 HUD 视觉完全统一的主力桌面图标 | 纯白/浅灰/深色全背景通吃、亲和明快的跨平台主力图标 | GitHub 仓库/组织品牌徽标、跨平台强识别符号 | 突出「按住热键 + 100% 本地离线零上传」产品特质 |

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

### Candidate 02：语落成章（`candidate-02-speech-drop`，定稿 V2）

<img src="candidate-02-speech-drop.png" width="180" alt="Candidate 02 Speech Drop V2" />

- **核心隐喻**：三圆角一落尖的「水滴气泡印章」右下角自然收束为指向插入点的落字尖角；内部上方为柔和流动的人声曲线（`∿`），下方化为整齐成稿的纯白横条与青绿光标竖拍（`— |`），象征口述自然整理成带标点的书面文字并落入当前焦点。
- **V2 去背景放大优化（基于真实 macOS 打包反馈）**：
  - **旧版问题与归档**：初版 V1（已归档于 [`archive/candidate-02-speech-drop-v1.svg`](archive/candidate-02-speech-drop-v1.svg) / [`archive/candidate-02-speech-drop-v1.png`](archive/candidate-02-speech-drop-v1.png)）在外层包裹了白色陶瓷圆角方底，导致在白色/浅色背景下外底板与背景融为一体，中间有效蓝青气泡跨度仅占画布 `50.8%`（有效气泡像素面积仅占 `21.6%`），小尺寸辨识不清。
  - **V2 改进措施**：彻底移除外层白瓷圆角方底、外描边与大面积外投影，保持四角与主体外部真正透明；将蓝青水滴气泡主体放大至 `[64..960]`（跨度 `896×896 px`，占画布宽高 `87.5%`，有效主体面积提升至 V1 气泡的约 `3.0×`），四周保留 `64px`（`6.25%`）透明安全边距，完整保留右下落字尖角与圆润水滴轮廓。
- **配色与边界层次**：
  - 主体：宝石靛蓝至青碧斜向渐变（`#3B82F6` → `#2563EB` → `#0D9488`）叠加左上柔光与右下内景深；
  - 轮廓收边：严格裁剪在气泡内部的深蓝青边缘收束环与微内高光（无外部大投影），确保在纯白、浅灰与深色背景上轮廓均锐利分明，不会糊成无边界色块；
  - 内部符号：冰白声线 `#F0F9FF`（笔宽加粗至 `92px`）、纯白文本条 `#FFFFFF`（高 `96px`）、薄荷青绿光标 `#99F6E4` → `#5EEAD4`（`84×208 px`）。
- **缩小与跨平台像素对齐**：主体外框 `[64..960]` 在 `512 / 256 / 128 / 64 / 48 / 32 / 16` 全尺寸下均精确落于整数像素边界（`16×16` 下为 `1px` 透明边距 + `14×14` 主体），Windows `icon.ico` 的 `24×24` 帧同步做 `1px` 整数边距对齐（`22×22` 主体），使 `16 / 24 / 32 px` 下水滴尖角、声波曲线、文本横条与光标竖线依然清晰可辨。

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

最终选定 **Candidate 02：语落成章（`candidate-02-speech-drop`）** 正式接入两端工程，并根据真实 macOS 打包反馈升级至 **V2（去白瓷底板、全透明外部边距、放大蓝青水滴主体至 `87.5%` 画布跨度）**；初版 V1 归档于 `design/icon-candidates/archive/candidate-02-speech-drop-v1.{svg,png}`：

1. **macOS (`macos/Resources/AppIcon.icns`)**：包含 `16 / 32 / 64 / 128 / 256 / 512 / 1024` 全尺寸层（`TOC ` 索引 + `ic04`、`ic05` ARGB PackBits 平面压缩层及 `ic11`、`ic12`、`ic07`、`ic13`、`ic08`、`ic14`、`ic09`、`ic10` 32-bit RGBA Retina PNG 层，四角与主体外完全透明）。
2. **Windows (`windows/Assets/icon.ico`)**：包含 `16 / 24 / 32 / 48 / 64 / 128 / 256` 七层 32-bit RGBA 图标资源（`256×256` PNG 压缩帧与其余尺寸 32-bit BGRA DIB + AND 透明掩码帧，其中 `24×24` 帧针对托盘/任务栏做整数像素安全边距对齐）。
