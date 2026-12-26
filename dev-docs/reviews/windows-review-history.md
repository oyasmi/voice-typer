# Windows 版评审遗留项、已否决方案与验证口径

[← 评审索引](README.md) · [Windows 架构总账](../../windows/DESIGN.md) · [真机验证清单](../verification/windows.md) · [分发与体积](../research/windows-packaging.md)

> **用途**：修改 `windows/` 代码前必读。本文集中保留历轮代码评审沉淀的**仍开放遗留项**、**全部已否决方案**（防重复踩坑）及**验证口径**；已结案的历史流水账可按需从 git 历史查阅，现行架构与红线见 [windows/DESIGN.md](../../windows/DESIGN.md)。

---

## 1. 评审轮次与代码注释编号速查

代码中若见到以下历史编号前缀，对应归属与处置摘要如下（已结案明细不再展开）：

| 编号体系 | 轮次 / 版本 | 覆盖主题与现状 |
| --- | --- | --- |
| `WR-001…020` / `R0–R4` | 第一轮（3.2.1 → 3.5.0） | 编译、重采样、`INPUT` ABI、热键、剪贴板、安装器基础修复；均已落地 |
| `VW-01…25` | 第二轮（3.2.2 → 3.5.0） | 与 macOS 3.4.0 对齐、引导、分段下载、CI、测试工程；仅底层性能优化与 `packages.lock.json` 留置 §2 |
| `WT-01…20` / `T1–T3` | 第三轮（3.5.0） | 引擎生命周期租约、`HasActiveDictation` 门禁、`CaptureContext`、剪贴板恢复身份、独立钩子线程；均已落地（仅重采样实测留 §2） |
| `A/B/C/D/E` | 体验与性能批次（3.5.x–3.6.9） | 钩子线程、剪贴板后台备份、锁屏恢复、麦测、`A6` 150ms 补录（3.6.1）、`A7` 15s 热保持（HEAD `c8a1a9d`）均已落地；仅 `A5` 留 §2 |
| `W/F/U/P-xx` | 第四轮 UX（3.5.x–3.6.9） | 看门狗、下载气泡、等待反馈、`U-05` 后台设备枚举（3.6.9）、`U-06` Fluent 2 浅/深/高对比度（3.6.8）均已落地；`W-03`/`W-05` 留 §2 |
| `W5-01…09` | 第五轮（3.5.2） | 暂停推迟、配置损坏另存 `config.yaml.broken`、`ReadinessPolicy` / `ModelDownloadOrchestrator` 拆分；均已落地 |
| `VOC` / `HINT` / `WHUD` / `AS` | 跨平台规格批次（3.6.0–3.6.8） | 自定义词汇、`<asr_hints>`、Fluent HUD、「听写 · 改写 · 回复」；均已双端落地，真机验收见 [verification/](../verification/README.md) |

---

## 2. 仍开放的遗留项

> **已落地收口（不再挂待办）**：`WT-07`（独立钩子线程）、`A6`（松键 150ms 补录，3.6.1）、`A7`（15s 连续听写热保持 `audio.keep_warm`，HEAD `c8a1a9d`）、`U-05`（`ListCaptureDeviceNames` 后台异步设备枚举，3.6.9）、`U-06`（Win11 Fluent 2 浅/深色 + 高对比度设置页，3.6.8）、`F-07`（取消保留内存历史，3.6.1）、真实模型发版 CI 门禁（`release.yml`）。

### 2.1 待真机数据决策与验证欠账（阈值见 [verification/windows.md](../verification/windows.md) §4）

| 项 | 内容 | 决策条件 / 验证动作 |
| --- | --- | --- |
| 剪贴板全格式备份开销（`W5-07`） | 每次听写全格式读出（触发来源应用延迟渲染）并在 UI 线程写回 | 用 Excel 大选区/大图片测 `backup_wait` 与 Private Bytes 峰值；>300ms 或峰值过大再设大小上限（须同步 macOS） |
| 重采样音质（`WT-13`） | WDL 拉取模式短读进 flush 分支对 44.1/48kHz 设备的潜在音质影响 | 在 Windows 跑 `VOICETYPER_RESAMPLER_STRICT=1` 的 `ResamplerStreamingTests`：SNR ≥ 40dB 且偏差 <1% 即关闭 |
| `A5` 停顿处提前定稿分段 | 长句松键整段重跑的根治方案（改识别管线，须与 macOS 共评） | 采 >12s / >60s 真机 `release_to_done` 分布；普遍 1s 内则不做 |
| ORT 内存池与 EcoQoS | 长听写 `ctc_logits` arena 回收与 Win11 后台能效核降频 | 真机对比 Private Bytes 与前后台推理耗时后再决定 |
| 系统性真机验证欠账 | Windows 从未完成整体真机验收 | 见 [verification/windows.md](../verification/windows.md) 与 [verification/assist-mode.md](../verification/assist-mode.md)：100%–250% DPI、24h/72h 常驻、Inno Setup 安装器编译与升级、ReadyToRun 启动收益、`win-arm64` 原生硬件、VOC 四档真实录音校准 |

### 2.2 明确待做的低优先功能与工程欠账

| 项 | 说明 |
| --- | --- |
| **macOS R10 同步（`S-3`）** | `S-2`（确定性线性 NFA 匹配）已落地；`S-3` 已补齐下载已校验文件的 `.part`/`.seg*` 残余清理与原子覆写，仅余 `.segmeta` ETag 跨版本续传校验待评估 |
| **UX 尾项（`W-03`）** | `W-03`：120s 上限在引擎未就绪阶段收尾（窗口极窄）；~~`W-05`~~ 剪贴板恢复延迟已双端同步延长至 `2s` |
| **交互与多屏边角** | Alt/Win 组合键孤立松开可能弹菜单（复用哑键掩码，待真机确认）；只动鼠标时钩子自检每 ~2.5 分钟误重装（用 Raw Input 区分键盘）；混合 DPI 多屏浮窗字体缩放一致性；`VW-21` 托盘静态图标预渲染缓存；退出或移除模型时兜底复制预览文本 |
| **工程与测试欠账** | 在带 SDK 环境跑 `dotnet restore --lock-mode` 生成 `packages.lock.json`；`AppCoordinator` 界面接线覆盖测试；高对比度/读屏/纯键盘全栈无障碍审计 |

### 2.3 有意搁置的性能优化（无真机基线前勿动手）

`VW-18` 特征前端锯齿数组扁平化、`VW-19` 打包实数 FFT、`WT-14` 120s 缓冲与 float↔byte 分配消除。**硬约束**：触碰 fbank/LFR/CMVN/CTC/模型 I/O 契约必须同步评估 macOS 并通过共享金标准（浮点重排可能翻转 argmax），**先真机 Profiler 定位瓶颈再动手**。

---

## 3. 明确否决的方案（条件不变绝不重复提案）

| 否决项 | 否决理由 | 依据 |
| --- | --- | --- |
| **输入框 / 密码框类型检测（UIA 门禁 + WPF）** | 实测普通输入框因 UIA 属性缺失/超时误报未知阻断上屏，已于 3.6.1 彻底回滚并移除 WPF 引用；严禁重提 | [windows/DESIGN.md §3](../../windows/DESIGN.md#3-已知限制与红线不变量) |
| **HUD 使用 `UpdateLayeredWindow` / C5 逐像素 alpha** | 破坏现有双圆角互斥策略与维护边界；现行分层走 Region + 禁 DWM、不透明走 Win11 DWM 已由 `HudCornerStrategyTests` 锁定 | [windows/DESIGN.md §3](../../windows/DESIGN.md#3-已知限制与红线不变量) |
| **`WrapLabel` 在 `SetBoundsCore` 回写 `MaximumSize`** | 赋值 `MaximumSize` 会用旧边界重入 `SetBoundsCore`，导致 200% DPI 宽度冻结与文字截断（3.6.8 回归）；宽度只取调用参数或宿主显式限宽 | [windows/DESIGN.md §3](../../windows/DESIGN.md#3-已知限制与红线不变量) |
| **常驻麦克风预录（2D Pre-roll）** | 与隐私定位冲突；改用薄封装 `AudioClient` + 选区并行零指示灯预激活 + 可关的 15s 热保持（待命期零缓存丢包） | [windows/DESIGN.md §3](../../windows/DESIGN.md#3-已知限制与红线不变量) |
| **UI Automation 逐控件写入 / 完整输入法** | 跨生态覆盖远低于剪贴板 + `SendInput`；`SendInput` 成功≠已粘贴与 2s 恢复窗作为固有限制接受 | [windows/DESIGN.md §3](../../windows/DESIGN.md#3-已知限制与红线不变量) |
| **WinForms IL 裁剪 / `PublishSingleFile` / `PublishTrimmed` / 更换 UI 栈** | WinForms 不支持裁剪，自解压有启动与 AV 误报风险；框架依赖发布已减重 88.54% | [windows-packaging.md](../research/windows-packaging.md) |
| **自定义编译裁剪算子的 ORT** | 维护与跨平台金标准复测成本过高；保持官方同源 ORT 1.24.2 | [windows-packaging.md](../research/windows-packaging.md) |
| **`RegisterHotKey` 冲突检测 / 短按长按自动判别** | `RegisterHotKey` 无释放语义；自动判别会把误触升级为无察觉持续录音（双端共同否决） | 一轮 / 二轮评审 |
| **查询系统「启动应用」禁用态（`StartupApproved`）** | 微软未承诺注册表布局稳定；改用 UI 文案引导在系统设置核对 | 一轮评审 |
| **二次启动经 IPC 激活已有实例 / 判 `UninstallDelete` 为缺陷** | 需命名管道+ACL 安全评审且现状非故障；私有安装目录递归清理是 Inno Setup 常规做法 | 一轮评审 |
| **活跃听写对象全量重构（`WR-008` 原案） / 设置变动改长生命周期服务** | 现有 `ReferenceEquals` + `Utterance` 收口已足够，全量重构风险收益不成比例 | 一轮 / 体验批次 |
| **界面语言热切换 / 切换模式改在停止时记录目标窗口** | 控件构造期取值重绘风险高；行为分叉需双端共评 | 体验批次 |
| **`WT-05` 应用级 Closing 门禁 / 机械补 CTS Dispose** | 消息泵退出后迟到投递不执行；无计时器 CTS 不漏原生句柄（注：取消中止在飞终稿推理已于 2026-12-15 对齐 macOS 开启） | 三轮 / 五轮评审 |
| **`WT-09` 异步日志队列 / `WT-12` 加载热身三态 / `WT-17` 探测 Unknown / 终稿作废未开跑预览** | 日志非热路径；首会话用默认窗口无害；可取消窗口极窄 | 三轮评审 |
| **无真机数据前调整 ORT 自旋/线程数/无条件工作集修剪** | `SetProcessWorkingSetSize` ≠ 释放托管/原生分配，须先测基线 | 三轮评审 |
| **引导页加选热键步骤（`E1`）与引导/设置共用控件大重构** | 引导页已有欢迎卡「一键三用」与直达设置入口，不增加首启步骤负担 | 体验批次 |

> **边界说明**：微信 4.x 的系统光标确认（`AS-D30`，[windows/DESIGN.md](../../../windows/DESIGN.md) D8）与已否决的「输入框类型门禁」方向相反——它只在 `GetGUIThreadInfo` 给出正面证据时把原地替换从降级恢复为可用，从不阻断普通听写与上屏，不属于重提。

---

## 4. 评审证据分级与交付口径

- **证据与级别**：**S** = 源码可明确证明（≠ 真机复现）；**C** = 结合依赖或官方 API 契约推断；**V** = 待真机验证；**R** = 改进建议。严重度：`P0` 阻断构建/录音/输入、`P1` 影响主路径或故障恢复、`P2` 体验与工程完善。
- **诚实交付红线（`AGENTS.md` 硬性要求）**：每批结果严格分三栏记录 **代码+自动化 / Windows x64 真机 / Windows arm64 真机**；交叉编译与非 STA 测试通过**绝不等于**真机验证通过，x64 运行**绝不等于** arm64 验收。
- **四条核心教训**：① 编译与自动化 CI 永远排在静态审查之前；② 不夸大静态推理结论；③ 性能与金标准相关改动必须先测基线、严守 `< 1e-3` 与编辑距离 `≤ 2` 红线；④ 新代码注释只表达现行不变量，不堆砌修复流水史。

## 5. 后续增量回写（2026-12-27）

| 批次 | 代码 + 自动化（Linux 环境） | Windows x64 真机 | Windows arm64 真机 |
| --- | --- | --- | --- |
| 稳定性/安全加固 + 无障碍/CI/对齐 + 预热/旁路/下混/Assist 精度（见 [windows/DESIGN.md](../../windows/DESIGN.md)） | `make windows-check` 0 错误、`win-x64`/`win-arm64` 交叉发布通过、非 STA 纯逻辑单测 **763/763 通过**（`YamlDotNet 16.3.0` 既有 `NU1903` 告警未变） | 待验收（STA UI、多 DPI、钩子/硬件、热保持与 24h/72h 常驻） | 待验收 |
