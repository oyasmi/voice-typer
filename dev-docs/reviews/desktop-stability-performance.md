# VoiceTyper 3.7.0 常驻稳定性与响应性能审查

[评审索引](README.md) · [双端架构约定](../../AGENTS.md) · [上轮响应实验](../specs/007-intent-and-responsiveness/acceptance.md) · [选区可靠性规格](../specs/008-assist-reliability/design.md)

审查基线为 2026-12-15 的 `e8c538d`。下文是优化建议，应用行为尚未改动。**首轮优先处理取消后的麦克风释放、收不到音频时的恢复和冷启动预览漏句。** 这三处都有可复查的控制流或样本序列，可以先用替身验证。真实故障率还需要原生复测。

[实施任务与交付要求](#六实施任务与交付要求) · [麦克风与会话](#一让麦克风和会话都能按时结束) · [跟手与跟嘴](#二减少按键等待预览回退和松键延迟) · [静息与分配](#三降低静息消耗和长跑负担) · [架构和文件](#四先理顺状态归属再整理文件) · [复测与取舍](#五如何决定一项优化值不值得合入)

| 先后 | 建议独立交付的改动 | 收益与验证方式 | 改动成本 |
| --- | --- | --- | --- |
| 1 | Windows 取消时释放热保持，双端统一处理系统中断时的采集 | 取消或锁屏后不再占麦，下一次可正常开麦。先验证调用，再看系统麦标 | 低到中，沿用已有停止入口 |
| 2 | 区分启动未回调、首帧未到、收音中断和正常静音 | 切换模式异常时能退出，长按没录够时不误报识别完成 | 中，涉及设备与会话边界 |
| 3 | 修正 macOS 不连续静音区间的合并 | 模型回暖时预览保留第一句，终稿仍覆盖全部样本 | 低，可用假引擎验证 |
| 4 | 让待决选区参与忙闲判断，校准耗时与尾音统计 | 避免暂停延后到下一句、设置与启动交错，性能数据可横向比较 | 中，可独立于采集改动 |
| 5 | 减少无关按键查询、隐藏视图和流式快照的工作，再按真机剖析决定是否减少音频复制和调整首轮分块 | 用钩子调用数、实际绘制、分配量、回改和能耗决定保留哪些优化 | 低到中，各自可回退 |

本文用 **S** 表示静态审查，**C** 表示交叉编译，**E** 表示隔离实验，**V** 表示待原生验证。实验用假时钟、合成 PCM 或假 HTTP 响应。没有真实识别时延或常驻泄漏结论。

## 一、让麦克风和会话都能按时结束

### 1. Windows 识别中按 Esc，热保持没有收到释放请求

**S + E**　录音结束时 [Stop](../../windows/Services/AudioCaptureService.cs#L1065) 已可将采集流交给 [15 秒待命](../../windows/Services/AudioCaptureService.cs#L886)。进入识别后，[CancelByUser](../../windows/Core/VoiceTyperController.cs#L728) 跳过停止采集，[Finish](../../windows/Core/VoiceTyperController.cs#L1368) 关闭识别会话，[协调器](../../windows/App/AppCoordinator.cs#L837) 更新界面。三处都没有释放待命流。

在现有控制器测试替身中，按住 1.3 秒、松手、等终稿开始后按 Esc，活动会话已结束，`StopCount=1`，`ReleaseWarmCount=0`。继续模拟锁屏后，后者才变成 1。若开启热保持且仍在有效期，流可继续占用到超时或下一次释放。待命线程仍按设计[直接丢包](../../windows/Services/AudioCaptureService.cs#L762)，没有发现它在待命时缓存音频。

**建议**　在真正取消当前会话的路径调用已有 `ReleaseWarmSession()`，通过音频控制线程串行兑现。正在采集仍走 `StopWithoutResult()`。覆盖补录结束、终稿、校对、改写等待及前一轮仍热时取消选区探测。将“跳过校对并采用原文”与“取消整次输入”分开。正常成功保持 15 秒复用。加断言确保迟到取消不会关闭新一轮。

### 2. 系统中断要覆盖听写以外的麦克风使用

| 平台 | 已核对的路径（S） | 建议与验收（V） |
| --- | --- | --- |
| macOS | [系统中断](../../macos/Sources/VoiceTyper/App/AppCoordinator.swift#L253)只转给听写控制器。[设置页麦测](../../macos/Sources/VoiceTyper/UI/Settings/SettingsViewModel.swift#L636)独立创建采集服务，靠用户停止、离页、关窗、设备变化等退出。正式听写先[启动采集](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1223)，再发录音事件，通过[设置状态](../../macos/Sources/VoiceTyper/UI/Settings/SettingsViewModel.swift#L229)停止麦测 | 增加不创建窗口的停止入口，在锁屏、睡眠、切用户以及正式开麦前调用。用顺序断言验证先停测试再开听写。可对照 [Windows 20 秒自动停止](../../windows/UI/MicTestPanel.cs#L86)评估忘关保护 |
| macOS | [interruptRecording](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1012)明确放过松键后的补录，此时设备尚未停止。Windows [中断路径](../../windows/Core/VoiceTyperController.cs#L526)覆盖补录 | 明确补录中断规则。建议立即停麦，保留松键前已完成的录音，禁止恢复后继续补采。已进入识别的任务沿用现有目标复核。分别在松键后 0、75、150ms 锁屏复验 |
| Windows | [中断入口](../../windows/App/AppCoordinator.cs#L164)已停麦测和听写。[权限页](../../windows/UI/SetupForm.cs#L363)可见且探测失败时每 4 秒重试一次。[自动探测及补跑](../../windows/App/AppCoordinator.cs#L471)没有会话锁定判断，使用[独立的真实采集，成功后监听 600ms](../../windows/Core/MicPermissionProbe.cs#L43) | 中断时暂停自动和待补跑探测，撤销在飞探测，恢复后仅在页面仍需时重试。复验权限页停留、点重试后立即锁屏、锁屏中接入 USB。尚未观察到锁屏后实际开麦 |

### 3. 120 秒限制依赖样本继续到达

**S + E**　[Swift](../../macos/Sources/VoiceTyper/ASR/LocalASRSession.swift#L283) 与 [C#](../../windows/Asr/LocalAsrSession.cs#L321) 都在追加音频时按样本截断。麦克风一直送零值 PCM 仍能达到上限。没有回调时，样本数不再增长。[Windows](../../windows/Core/VoiceTyperController.cs#L1219) 和 [macOS](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1287) 的电平检查只提示，终稿看门狗这时还没有启动。

用 Windows 控制器的组合键切换模式，推进假时钟并手动执行现有定时回调，得到以下结果。

| 注入的情况 | 已安排的静音检查 | 到 130 秒时 | Esc 后 |
| --- | --- | --- | --- |
| `BeginStart` 一直没有完成 | 0 次 | 仍活跃，未请求停止 | 已退出 |
| 启动成功，始终无包 | 2 次，提示 2 次 | 仍活跃，未请求停止 | 已退出 |
| 到达一次有声电平与一块音频后断流 | 2 次，提示 0 次 | 仍活跃，未请求停止 | 已退出 |

这证明状态机依赖外部事件。驱动触发频率未知。Windows 有异常退出处理，但[等待超时后仍尝试取包](../../windows/Services/AudioCaptureService.cs#L718)，零包本身不会报告故障。[权限探测](../../windows/Core/MicPermissionProbe.cs#L38)在成功打开设备后，即使 600ms 内没有电平回调也判为可用，所以权限通过无法证明首帧会到达。macOS [渲染错误计数](../../macos/Sources/VoiceTyper/Services/AUHALCaptureEngine.swift#L94)也不能替代采集进度。

**建议**　先分开记录启动完成、首个可用样本、最后一次样本推进。只在启动和录音期设置一次性超时，到点检查原会话及最近进度，正常持续静音不得被判断流。保留样本上限，另用单调时钟兜底。用蓝牙慢启动、切设备和系统负载测超时余量。不要以每个音频包重建计时器，也不要增加待机轮询。

启动无结果时撤销该次启动，收到迟到成功时不得重入。无样本时提示未录到、释放麦克风，不发起识别、剪贴板预取或云端请求。有部分音频时提示中断，普通听写允许找回，残缺的改写指令不自动替换。一次会话只收尾一次。UI 超时只能使请求失效，仍需检查底层线程能否退出及下一次能否启动。

**短句也要复验**　[Windows](../../windows/Core/VoiceTyperController.cs#L949) 从[建会话](../../windows/Core/VoiceTyperController.cs#L1051)计时，[macOS](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L970) 按触发时间过滤。Windows 假设备第 420ms 报启动成功、第 430ms 松键，未报首帧，测试替身关闭补录、停止时返回 4 个样本，仍进入终稿和剪贴板预取。生产有 150ms 补录，需另测。保留 300ms 误触过滤，再在尾包汇齐后核对实际样本数，含补录仍不足 4,800 样本时不走终稿。对照 4,799、4,800、4,801 样本以及确实够长的短词，防止提高有效门槛。

## 二、减少按键等待、预览回退和松键延迟

### 4. macOS 模型回暖时，后一次静音可能把第一句一起裁掉

**S，Windows 侧有 E**　引擎暂不可用时，两个平台都会一边积攒音频一边检测语音。Swift [合并尚未消费的裁剪区间](../../macos/Sources/VoiceTyper/ASR/LocalASRSession.swift#L445)时沿用最早起点、取最晚终点。[预览缓冲](../../macos/Sources/VoiceTyper/ASR/RecognitionBuffer.swift#L206)只校验起点与已固化游标的关系，无法发现中间夹了一段语音。Windows [只保留第一段](../../windows/Asr/LocalAsrSession.cs#L538)。

按每块 3,200 样本构造下列序列，静音用 0，语音用 0.1。前十块引擎不可用，第十一块前就绪。所有时间均相对首个样本。

| 区间 | 输入 | Swift 待裁剪范围，保留 200ms 前导 |
| --- | --- | --- |
| 0–0.6s | 静音 3 块 | 尚无 |
| 0.6–1.0s | 语音 A，2 块 | 0–0.4s |
| 1.0–1.6s | 静音 3 块 | 0–0.4s |
| 1.6–2.0s | 语音 B，2 块 | **0–1.4s，已跨过 A** |
| 2.0–2.2s | 语音 B，1 块 | 首次预览从 1.4s 开始 |

Windows 假引擎用例验证首轮输入在 25,600–28,800 样本之间（取决于快照是否包含第十一块），终稿收到 35,200 样本。Swift 按代码推导首轮只剩 12,800 样本。**影响预览和依赖预览的找回内容，完整终稿另读全量音频。** 建议保留第一段已确认的连续静音，不跨语音扩张。双端用记录样本的假引擎验证 A、B 均在预览中，终稿逐样本相同，再测只有前导静音、只有一句和已固化后再开口。

### 5. 按键到开口，先分清主线程排队与设备准备

- **macOS**　[事件 tap](../../macos/Sources/VoiceTyper/Services/HotkeyService.swift#L454) 异步交给主线程后才取 [pressedAt](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L602)。安全输入检查、可选的 [AX 首探](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L765)、[同步启动](../../macos/Sources/VoiceTyper/Services/AudioCaptureService.swift#L166)和[停止排空](../../macos/Sources/VoiceTyper/Services/AUHALCaptureEngine.swift#L443)都可能占用主线程。录音态由启动返回触发，[首个电平](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1028)另到。先用同一单调时钟记录 tap、主线程接收、AX 完成、设备启动返回、首个有效缓冲和首次绘制。只有启动或停止实测占主因，才试验把设备控制串行移出主线程，保留实时回调无锁、主线程状态机和取消代号。若时间主要花在硬件等首帧，优先让就绪反馈与首帧一致。
- **Windows**　[异步 L1](../../windows/Core/VoiceTyperController.cs#L839)、[首帧就绪](../../windows/Core/VoiceTyperController.cs#L1199)和[扣除已等待时间的防闪](../../windows/Core/VoiceTyperController.cs#L244)已经实现。分别测 `dispatch`、`sel_ms`、`start_queue`、`init`、`first_buffer` 和 `hud_ready`。不要把零指示灯预激活 `prepared`、流复用 `warm` 和识别模型冷加载 `cold` 混为一组。保留拒止路径零开麦。
- **判据**　[Apple 响应性指南](https://developer.apple.com/documentation/xcode/improving-app-responsiveness/)给出的粗略参考是离散交互同步主线程工作少于 100ms，连续更新尽量在约 5ms 内完成。将它用于筛查主线程阻塞。麦克风就绪、用户开口和文字真正可见分别测量。

### 6. 跟嘴要看第一段可读文字和后续改动

两端现行连续语音每 200ms 交一块，常规预览至少需要 300ms 新样本。已就绪、从第一块开始持续有声时，首次常规调度在 400ms。[已有实验](../../windows/Tests/VoiceTyper.Tests/LocalAsrSessionBehaviorTests.cs#L468)验证 100ms 块可在 300ms 调度。该差值只是调度提前量。长前导静音、停口补刷和冷启动需要另分组。

建议只在首轮试验 100ms 交付，之后恢复生产节奏。对同一音频核对语音起点至首个可读词、相邻不同预览的显示间隔、停口至尾字、前两秒回改次数、累计推理时间和最终文字。**切块会改变语音检测器每次调用的脉冲统计和静音起点**，需加轻声、键盘声、句首短停顿、长前导静音和热词跨块案例。保留现行停口补刷、句间固化、兜底滚窗、预览中止和整段终稿。首词 p95 改善不足 50ms、回改明显增多或漏字时撤回实验。

### 7. 调整时延前先校准三个容易误读的指标

| 指标 | 当前含义与证据 | 建议 |
| --- | --- | --- |
| `tail_speech` | Windows [StopPreviews](../../windows/Asr/LocalAsrSession.cs#L418)取已交付块的最后 100ms，而[分帧器](../../windows/Services/AudioChunker.cs#L26)还可能留着不足 200ms。macOS 取[近期带时间戳的电平](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1019) | 在 Windows 采集端按重采样后的音频维护短时能量与时间，松键时冻结，排除后续补录，不为统计额外留存原音。明确定义统计窗，数据不足报未知 |
| `final_wait` | Windows [从请求终稿开始](../../windows/Core/DictationMetrics.cs#L361)，包含等引擎。Swift [从派发推理开始](../../macos/Sources/VoiceTyper/Core/DictationMetrics.swift#L220)，不含等引擎。两端 `asr` 又都从请求终稿算起 | 保留历史字段，另报派发至开跑、纯推理、回 UI 三段。冷启动额外拆出 `engine_wait`，避免重复相加 |
| `first_preview` | [Windows](../../windows/Core/VoiceTyperController.cs#L1074) 与 [Swift](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1169) 都在非空回调处打点，包含按下后尚未说话的时间，也可能根本没显示 HUD | 保留回调时间，另记首次实际绘制。起声、可读和宿主入屏用受控回放与外部观察，HUD 隐藏单列 |

**E**　用实际 C# 分帧器在 590ms 松键，共 9,440 样本，已送 6,400。分别仅让 490–590ms 或 300–400ms 有声，前者报无声、后者报有声。送完尾包后两个结果仍然相反。终稿可获取尾包，这条实验只证明统计偏差。暂时保留 150ms 补录。

**E**　向[已有汇总工具](../../macos/scripts/eval_desktop.py#L73)输入同为 1.5s、`dictate/open/inserted` 的两行合成记录，分别设模型冷暖和校对开关，结果同属一个桶。建议按版本、设备、宿主、校对开关分文件，至少再按 `cold` 分组，补入 `engine_wait`、`dispatch`、`hud_shown`、`clip_backup`、`mod_wait` 的白名单统计。保持缺失值与零区分，报告有效数和总数。

## 三、降低静息消耗和长跑负担

### 8. 先减少与当前任务无关的工作

区分四种状态采样。完全不操作、只在其他应用打字或移动鼠标、正常松手后 15 秒内、热保持过期后。另对照设置从未打开与打开后隐藏、模型常驻与空闲卸载。**常驻模型有意持有内存，热保持有意保持设备活动。** 对比同一状态反复进入后的稳定值。

**保留已有的停表机制。** macOS [隐藏波形](../../macos/Sources/VoiceTyper/UI/HUDIndicatorViews.swift#L301)会撤销显示时钟，[设置页权限轮询](../../macos/Sources/VoiceTyper/UI/SetupWindowController.swift#L247)有 0.5 秒容差且窗口不可见时停表，[空闲卸载](../../macos/Sources/VoiceTyper/ASR/ASRService.swift#L13)用一次性计时。Windows [隐藏浮窗](../../windows/UI/RecordingHud.cs#L389)会停止动画，[每 250ms 的卡键检查](../../windows/Services/HotkeyService.cs#L371)仅在触发后按需运行。真机发现空闲高频唤醒时，先核对这些退出路径和调用栈。

- **Windows 全局按键。** [HookCallback](../../windows/Services/HotkeyService.cs#L540) 在没有命中热键且没有接管手势时，仍为结果卡查询 Ctrl、Alt、Shift、左右 Win。卡片不可见且没有修饰键时，普通键按下与松开各会走 5 次查询。[卡片过滤器](../../windows/Services/MultiHotkeyCoordinator.cs#L195)在 keyUp、已消费的重复按键和不可见时根本不需要这些值。把查询推迟到可见卡片真正要判断的 Esc、Enter 和 V。保留已吞键的重复与 keyUp 配对，不能简单按可见性跳过整个过滤器。按[微软低级键盘钩子建议](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelkeyboardproc)继续使用专用消息线程。用假查询计数，再测普通打字时钩子负载。
- **Windows 鼠标和托盘。** [鼠标钩子](../../windows/Services/HotkeyService.cs#L675)只处理按键和滚轮，[健康检查](../../windows/Services/HotkeyService.cs#L276)每 30 秒结合最近系统输入与键盘活动判断。连续 120 秒无键盘回调但鼠标仍在动，可能连续两次被判可疑。分别测完全静止和只移动鼠标各 5 分钟，记录重装次数，保留健康自愈。设置窗[关闭时隐藏](../../windows/UI/SetupForm.cs#L918)，之后每次收尾仍[重建最近耗时文本](../../windows/App/AppCoordinator.cs#L866)。保留有界历史，改为诊断页可见时刷新，重新显示时补一次。
- **macOS 波形。** [每批转换结果](../../macos/Sources/VoiceTyper/Services/AudioCaptureService.swift#L590)都会把电平[派发到主队列](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L531)，而波形已有[独立显示时钟](../../macos/Sources/VoiceTyper/UI/HUDIndicatorViews.swift#L310)。先比较实际投递、绘制和主线程时间。若投递明显多于绘制，首帧立即传递，后续只合并展示峰值。保留尾音时间窗、静音提示、引导页和麦测，绝不合并或丢弃识别音频。隐藏后核实显示时钟停转。遵循 [Apple 节能指南](https://developer.apple.com/library/archive/documentation/Performance/Conceptual/power_efficiency_guidelines_osx/BestPractices.html)减少无效唤醒。
- **Windows 慢剪贴板。** [预取](../../windows/Services/TextInsertionService.cs#L132)每次新建 STA 线程，防重复依据是 `_prefetch`。取消或[备份超时](../../windows/Core/VoiceTyperController.cs#L1731)会清引用，先前读取本身可能仍在进行。用延迟提供数据的测试宿主连续取消再听写，观测并存的 `ClipboardPrefetch` 数。若确认叠加，分开记录“读操作仍在执行”和“本轮可使用的快照”，限制同一时刻读取数量，保持超时找回、序列号及继承保护。macOS [提前备份](../../macos/Sources/VoiceTyper/Services/TextInsertionService.swift#L259)与推理并行，仍同步占用主线程。两端分别采大图和表格场景，沿用[既有决策阈值](../verification/windows.md#4-待采集数据与决策阈值)。

### 9. Windows 录音缓冲的分配取舍

**候选方案是去掉块级临时数组，保留会话自己的音频。** [SendAudio](../../windows/Asr/LocalAsrSession.cs#L331)先从字节数组复制出 `float[]`，随后 [Append](../../windows/Asr/RecognitionBuffer.cs#L72) 又将它复制到会话缓冲。在 16kHz、200ms 一块时，每秒有 5 个可消除的 12,800 字节数组。冷启动时[转交积压数据](../../windows/Asr/LocalAsrSession.cs#L525)还会调用一次 `ToArray()`。

**E，独立副本对照。** 保留输入长度检查，改用 `MemoryMarshal.Cast<byte, float>` 取得只读视图，`AcceptWithinCap` 返回切片，`Append(ReadOnlySpan<float>)` 在原锁内把样本复制到会话数组。待引擎就绪时直接传已有的 `CollectionsMarshal.AsSpan` 视图，复制后才清空列表。视图不跨调用，也不交给异步推理。其他策略包括 30 秒预留均不变。

预热 10 次，复用 3,200 样本静音块，每组 7 个新会话，取整个送音循环前后 `GC.GetAllocatedBytesForCurrentThread()` 差值的中位数。引擎延迟 2 秒指前 10 块不可用。两版分别强制重新构建，表内为 Linux x64 Debug 结果。

| 录音时长和引擎状态 | 基线分配（字节） | 只读视图实验（字节） | 减少 |
| --- | ---: | ---: | ---: |
| 1 秒，已就绪 | 1,984,800 | 1,920,680 | 3.2% |
| 5 秒，已就绪 | 2,243,520 | 1,922,920 | 14.3% |
| 5 秒，延迟 2 秒 | 2,767,456 | 2,318,832 | 16.2% |
| 30 秒，已就绪 | 3,860,520 | 1,936,920 | 49.8% |
| 30 秒，延迟 2 秒 | 4,384,456 | 2,332,832 | 46.8% |
| 120 秒，已就绪 | 21,201,768 | 13,513,440 | 36.3% |
| 120 秒，延迟 2 秒 | 21,725,704 | 13,903,280 | 36.0% |

另用 `(i % 111 - 55) / 128f` 生成 80,839 个测试样本，末块 839 个样本。每次 `SendAudio` 返回后立即用 `0xff` 覆盖输入数组，两种就绪条件下假引擎终稿输入均与原始样本逐字节一致。表中没有测采集端、其他线程和真实模型，不能据此推断整机内存或耗时降低了相同比例。

**仍保留[历史评审 WT-14 的实测前提](windows-review-history.md#L48)。** 真机先检查该分配栈是否与 GC 暂停、录音交付或预览延迟重叠。确认有影响时，优先验证这项局部改动，复跑两端金标准与冷热启动，保留单段上限和尾包。若没有可见收益，维持原实现。

**预留容量要另算。** 以下两项仅看基线，分别测首次送音和缓冲对象自身，与上表的整段测量口径不同。

**S + E**　[LocalAsrSession](../../windows/Asr/LocalAsrSession.cs#L202) 首次拿到引擎并创建缓冲时预留 30 秒，即 480,000 个 float。[RecognitionBuffer](../../windows/Asr/RecognitionBuffer.cs#L61) 一次分配 1,920,000 字节的数组载荷，超过 [.NET 默认大对象堆阈值](https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/large-object-heap)。在 Linux x64 Debug 副本中，预热 10 次，100 个新会话复用同一静音输入，测调用线程第一次 `SendAudio` 前后的分配差，**中位数 1,933,056 字节**，推理 0 次。

再单测缓冲对象本身，传入不同的构造预留量，重复追加同一个 3,200 样本数组。表内为调用线程累计分配，单位 MB，按十进制取近似值，含扩容时换下的旧数组。

| 预留 | 1 秒 | 5 秒 | 15 秒 | 30 秒 | 60 秒 | 120 秒 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 30 秒，现行 | 1.92 | 1.92 | 1.92 | 1.92 | 5.76 | 13.44 |
| 5 秒 | 0.32 | 0.32 | 2.24 | 4.80 | 9.92 | 20.16 |
| 4 秒 | 0.26 | 0.77 | 1.79 | 3.84 | 7.94 | 16.13 |

**不直接缩小预留。** 现行倍增策略把成本从首次分配转移到扩容点。表中数值不代表驻留内存、峰值或卡顿。先用原生 Release 记录短句分布、分配栈、Gen 2 暂停、UI 线程追加耗时以及长句扩容点。仅当有同一时间线上的停顿证据时，再比较分段暂存或限制扩容上界。保持已发布给推理线程的快照有效。不能把 Swift 数组预留与托管数组分配直接等同，也不引入跨句保留原音的池。

### 10. 可选功能里的两处放大效应

**流式回复。** Windows 已在[界面层合并为约 40ms 一次](../../windows/Core/VoiceTyperController.cs#L1242)，但[网络解析](../../windows/Llm/OpenAiChatClient.cs#L413)仍逐片构建完整字符串，再[逐次投递 UI](../../windows/Core/VoiceTyperController.cs#L1304)。Swift 也[逐片清理](../../macos/Sources/VoiceTyper/LLM/OpenAIChatClient.swift#L414)并[逐次投递](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L1362)。用 C# 的假 HTTP 服务发送相同的 1,000 个互异汉字，正文每片 1 字时 `onDelta` 调用 1,000 次、累计 500,500 个 UTF-16 单元，每片 20 字时分别为 50 次、25,500 个单元。两次模式仅通知一次，终稿相同。重复同一字的对照组均触发循环保护。这里测的是交给回调的总长度，无法换算为绘制次数、帧率或分配量。

先在投递主线程前合并已通过展示过滤的快照，最多保留一个待绘制更新。模式、首段立即传递，取消清空，结束以最终校验结果为准。若剖析仍显示瓶颈在全量清理，再分开增量协议解析和展示快照生成。逐帧校验、截断拒止、隐藏推理内容与标签、原文找回契约不能退化。

**Windows 词汇匹配。** [递归匹配器](../../windows/Core/VocabularyReplacer.cs#L250)在可选分隔符与字面连字符交错时重复搜索相同位置。[预览格式化](../../windows/Core/OutputFormatter.cs#L80)会调用它。临时副本仅在 `MatchUnits` 入口计数。词条为 k 个用空格分开的短横线再紧接 X，输入为 2k 个连续短横线，经配置校验后调用一次 `Apply`。k 为 10、14、18、20 时分别进入 17,360、344,000、6,553,520、28,311,464 次，输出均未变。这是构造的极端输入，常用词出现概率未知。将[历史待办](windows-review-history.md#22-明确待做的低优先功能与工程欠账)放到词汇维护批次，参考 [Swift 的候选位置去重](../../macos/Sources/VoiceTyper/Text/VocabularyReplacer.swift#L216)，保留最长匹配、词边界与同长度优先级。无需因此改动解码器。

## 四、先理顺状态归属，再整理文件

### 11. 选区还在读取时，谁有权暂停、改配置或接管热键

**Windows（S + E）**　[HasActiveDictation](../../windows/Core/VoiceTyperController.cs#L269) 已包含选区探测、正式会话和待插入。[托盘](../../windows/UI/TrayController.cs#L224)允许在运行中请求暂停，[协调器](../../windows/App/AppCoordinator.cs#L622)在忙时登记请求，通常靠 [MetricsReported](../../windows/App/AppCoordinator.cs#L866) 收尾才执行。若就绪检查强制停用控制器，还有[单独的补偿](../../windows/App/AppCoordinator.cs#L576)。在探测期间[松开按住键](../../windows/Core/VoiceTyperController.cs#L669)、[按 Esc](../../windows/Core/VoiceTyperController.cs#L731) 或[切走目标窗口](../../windows/Core/VoiceTyperController.cs#L867)都可能在建立听写前结束。

临时用例让第一次选区读取延迟，410ms 时分别松键和按 Esc。两次均从忙转空闲，开麦 0 次，耗时统计 0 条。**若在这段等待中已经登记暂停，且没有就绪变化强制停用，暂停可能拖到下一句收尾。** 控制器行为已验证，托盘交互时序和实际触发频率待验证。

建议将暂停交给业务状态变化驱动。控制器在本次处理结束时通知忙闲变化，协调器在 UI 线程下一轮复核 `HasActiveDictation` 后兑现一次。选区转正式录音、待插入被下一次听写接管都不能出现虚假的空闲通知。统计只管记录，不为补暂停虚构一次听写。用假选区分别覆盖取消、拒止、转录音及旧结果迟到，断言空闲后暂停恰好生效一次。

**macOS（S）**　[hasActiveSession](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L245) 已包含选区探测。[协调器](../../macos/Sources/VoiceTyper/App/AppCoordinator.swift#L55)以界面的听写阶段判断是否忙，[配置应用](../../macos/Sources/VoiceTyper/App/AppCoordinator+Config.swift#L124)和[热键录制](../../macos/Sources/VoiceTyper/App/AppCoordinator.swift#L449)依赖此判断。[异步读取](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L787)发生在录音阶段之前，探测上限取自开始时的配置，结束后[按当时配置路由](../../macos/Sources/VoiceTyper/Core/VoiceTyperController.swift#L820)。

建议保留现有显示阶段，给会改动运行状态的操作增加独立忙闲判断，覆盖控制器活跃期和界面仍在插入的时间。用慢 AX 重试、剪贴板回退、请求改热键与配置重载验证。等待中允许纯外观更新，不允许在同一次触发中混用两套运行配置。不要因为探测开始就点亮录音态或开麦。

### 12. 文件按改动原因分开，保持现有线程归属

基线中双端生产 Swift 与 C# 共 183 个文件、67,038 行（含注释和字符串），15 个文件达到千行，共 23,102 行。优先拆已有独立入口和测试的代码。下表每一行都能单独评审，文件移动与行为修改分别提交。

| 顺序与现状 | 建议放置 | 拆分后应保持的契约 |
| --- | --- | --- |
| 先做。[Swift](../../macos/Sources/VoiceTyper/UI/RecordingHUDController.swift#L1544) 的 2,145 行录音窗文件末尾另有完整结果卡控制器 | 将现成类型移到 `UI/ResultCardController.swift`，与 [Windows 结果卡](../../windows/UI/ResultCardForm.cs)职责对应。Windows 录音窗只在改绘制时分离布局计算与绘制 | 保留主线程、焦点、自动关卡、剪贴板恢复和窗口生命周期。验证减少动画、跨屏与圆角两条路径 |
| 先做。配置文件还负责触发、模式兜底与结果去向，[Swift](../../macos/Sources/VoiceTyper/Core/AssistConfig.swift#L433) 与 [C#](../../windows/Core/AssistConfig.cs#L472) 结构近似 | 在两端 `Core/` 分出 `AssistRouting` 和 `ResultDisposition`，随相关类型迁移。原文件保留配置、兼容迁移与模型解析 | 重跑 [assist_cases.json](../../macos/Tests/VoiceTyperTests/Fixtures/assist_cases.json) 和流式协议测试，回复永不覆盖选区，无法确认可写时走结果卡 |
| 结合预览修正。[Swift](../../macos/Sources/VoiceTyper/ASR/LocalASRSession.swift#L10) 和 [C#](../../windows/Asr/LocalAsrSession.cs#L20) 将检测器、裁剪策略、队列与校对写在一起 | 将 `AdaptiveVoiceDetector` 放入各自 ASR 目录。把纯决策分出，输入样本区间、语音标记、上次预览位置及时间，输出裁剪、补刷与固化动作 | 定时器、推理串行队列、取消和销毁仍由会话控制。用相同输入对照动作序列和终稿样本，无需真实时钟 |
| 随选区维护做。[Windows 选区服务](../../windows/Services/SelectionCaptureService.cs#L1367) 混合 UIA 工作线程、[COM 定义](../../windows/Services/SelectionCaptureService.cs#L2199)与剪贴板。macOS 的 [AX](../../macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift#L626) 与[剪贴板](../../macos/Sources/VoiceTyper/Services/SelectionCaptureService.swift#L908)共处 | Windows 先用 `SelectionCaptureService.Uia.cs` 与 `.Interop.cs` 两个 `partial` 文件移动私有实现。macOS 先移出独立的数据类型及可编辑性判定，保留同一捕获入口 | UIA 对象不离开所属线程，保留超时、宿主复核、复制次数与恢复条件。不为分文件放宽私有状态可见性 |
| 最后按实际改动收窄两个控制器。[Windows](../../windows/Core/VoiceTyperController.cs#L1680) 的待插入重试有独立生命周期，两端协调器还兼有设置和事件转发 | 先列出开始、终止、超时与接管路径，再抽出待插入任务。事件订阅归协调器，设备操作归采集服务。沿用已有 [Swift 扩展](../../macos/Sources/VoiceTyper/App/AppCoordinator+Config.swift)等组织方式 | 一个所有者取消定时器，一个位置完成收尾。无需整套状态机重写或跨平台 UI 抽象 |

先清掉两处会误导排障的说明。Windows [备份失败日志](../../windows/Services/TextInsertionService.cs#L159)称将同步备份，常规插入实际会[再次异步读取](../../windows/Services/TextInsertionService.cs#L381)。[终稿看门狗注释](../../windows/Asr/LocalAsrSession.cs#L784)称推理开跑才计时，实际在投递队列前启动，已覆盖排队。建议同步修正表述，诊断仅记阶段、错误类型和计数。

凡增删移动 Swift 文件运行 `make macos-project` 并检查工程差异。跨端规则、用户交互与共享夹具改动按[规格流程](../specs/README.md)先定行为和验收，再改代码。单纯移文件保留现有测试期望。

## 五、如何决定一项优化值不值得合入

**第一批先阻止错误收尾和遗漏释放。** 将第 1–4 项和第 11 项的输入序列转为回归用例，执行前先看到原行为，修改后验证新期望。第 7 项可独立校准。第二批逐项减少无效工作，每次只改一个变量。第三批才做首轮分块、设备控制移出主线程、录音缓冲扩容等有取舍的实验。文件整理可穿插在相应模块的行为测试通过之后。

### 原生复测（V，待执行）

固定同一台机器、Release 构建、ORT 1.24.2、模型、线程数、电源模式、宿主和输入样本。Windows x64、arm64 与 Apple Silicon 分列。每个主场景先冒烟 10 次，再交替跑基线和候选版各至少 50 次，报样本数、p50、p95、最大值、失败数与漏报数。整段延迟逐次测量，分段 p95 不相加。以下沿用[现有响应目标](desktop-experience-roadmap.md#L204)与[验收记录](../specs/007-intent-and-responsiveness/acceptance.md#L39)，均为建议判据。

| 场景 | 可以直接执行的操作 | 判读 |
| --- | --- | --- |
| 触发和第一音节 | 内置、USB、蓝牙分别测，按住与切换分组。按键后 0、100、200、300ms 固定起声。计入无选区、慢选区、拒止三条路径 | Windows 热态组合键到首次绘制 p95 < 100ms，单修饰键暂定 < 220ms。内置或 USB 热保持首帧 p95 < 200ms。双端记录首音节漏识率、拒止开麦次数与下一次触发成功率 |
| 预览和上屏 | 回放 1、5、15、30、60、120 秒固定音频，含两段静音、轻声、混合语言和热词。冷暖、校对开关分组。在文本编辑器、浏览器、VS Code 和聊天框里核对 | 首词要实际可读。热态短句关闭校对，松手到输入入队 p95 暂定 ≤ 600ms，另记宿主可见时间。超过 12 秒和 60 秒的组若普遍在 1 秒内，维持整段终稿 |
| 中断和恢复 | 在选区、启动、录音、补录、终稿及模型请求期间分别取消、锁屏、睡眠。再测麦测、权限页、拔插、无首包与断流。解锁后立即听写两句 | 查系统麦标及采集线程，验证正常热保持 15 秒、取消后释放、迟到回调失效、无重复写入。交替空包与持续零值 PCM，避免把安静误判成故障 |
| 写入和窗口 | 剪贴板放大图或 Excel 多格式内容，延迟供数，连续输入时再手动复制。测试权限不足、跨窗、结果卡粘贴、跨屏和 Windows 100%–250% DPI | 新复制不被覆盖，插入失败可找回，回复不替换选区，HUD 不抢焦点，窗口隐藏后动画停止 |
| 空闲和长跑 | 每个空闲状态稳定后取相同时长样本。按[稳定性矩阵](../verification/windows.md#L65)混合触发 1,000 次，长空闲与周期听写交替 24h，发版前 72h。每百次回到相同模型、窗口与设备状态采样 | Windows 稳态空闲 CPU 目标 < 0.5%。双端看唤醒次数、线程、内存、句柄或文件描述符及下一句延迟趋势。若持续增长，按分配栈定位存活对象，单次工作集峰值不足以判定泄漏 |

macOS 用 Instruments 的 Time Profiler、Allocations 和设备支持的 [Power Profiler](https://developer.apple.com/documentation/xcode/measuring-your-app-s-power-use-with-power-profiler) 对照空闲唤醒、主线程与能耗。Windows 用 WPR 录制短时间窗，再在 [WPA](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/list-of-wpa-graphs) 按线程对照 CPU 采样、调度与等待，另看托管分配、Gen 2、Private Bytes 和句柄。长跑以低频计数为主，出现异常再短时抓取。使用合成内容和独立测试账户，常规日志只增加数字和受限枚举，无需后台读屏或记录音频、识别结果、选区、词表和密钥。

**停止条件**　出现错窗写入、回复替换原文、剪贴板覆盖、拒止后开麦、锁屏后继续采集或前后句音频串入时，阻止相关改动合入。性能收益以同机相同条件下的对照为准。没有证据支持改动 ORT 线程数、强制回收内存或缩短补录。

### 本次实际验证范围

- **S，静态审查。** 双端热键、选区、采集、ASR 会话与缓冲、校对与改写、插入、设置、HUD、统计和历史约束。行号对应文首基线。
- **C，交叉编译。** Linux x64，.NET SDK 10.0.401。在 `git archive` 隔离副本中按 [Windows 开发说明](../../windows/DEVELOPMENT.md#L89)以 Debug、无 RID、`EnableWindowsTargeting=true`、`SelfContained=false`、`NuGetAudit=false` 构建测试工程及应用依赖，0 个警告、0 个错误。仅在临时测试输出中移除 WindowsDesktop 运行时依赖。
- **E，既有测试。** Windows 纯逻辑定向 202 项全部通过。涵盖听写与改写控制器 118 项、ASR 会话与引擎及分帧缓冲 52 项、热键 24 项、耗时 8 项。包括[模拟 1,000 次会话](../../windows/Tests/VoiceTyper.Tests/AssistControllerTests.cs#L1333)，仅 250 次正常松键写入。`python3 -B macos/scripts/test_eval_desktop.py` 的 2 项通过。
- **E，临时实验。** 在副本中另跑 17 个观察现状的用例。启动与断流 3、取消释放 1、慢启动短句 1、取消选区 2、尾音 2、冷加载双静音 1、分配与容量 2、流式分片 4、词汇 1。上文给出构造方法和结论。另用合成日志检查汇总分组。实验未写入产品或常规测试套件，不能作为修复通过的证据。
- **E，音频复制对照。** 在另一份基线和只读视图实验版中各运行 205 项，均通过。包含同一批 202 项既有测试、1 项分配对照和 2 项终稿样本完整性测试。两次构建使用 `-t:Rebuild`，已确认程序集摘要不同。实验代码只用于本次评审。
- **V，未执行。** 原生 Windows 和 macOS 构建、Xcode 测试、CI、真实麦克风及模型、实际宿主输入、功耗和长时间稳定性。本文没有给出真机加速比或泄漏定论。

## 六、实施任务与交付要求

请在当前工作树中完成 macOS 和 Windows 双端加固。独立复核本文 12 项建议，按风险、收益和依赖安排批次，持续推进到代码、测试、复审和文档全部收口。常规技术取舍自行决定。

### 开始前

阅读 [AGENTS.md](../../AGENTS.md)、[Windows 评审历史](windows-review-history.md)、[macOS 架构决策与限制](../../macos/DESIGN.md)、[Windows 架构决策与限制](../../windows/DESIGN.md)和[相关现行规格](../specs/README.md)。对照当前源码和测试确认哪些问题仍然存在，哪些已经解决。文中行号和临时实验均对应审查基线。涉及双端规则、交互、配置、共享夹具或重大架构取舍时，按项目约定先写规格。

### 实施顺序

| 优先级 | 对应条目 | 交付要求 |
| --- | --- | --- |
| P0 稳定性 | 1–3 | 覆盖启动、录音、补录、识别、麦测和权限探测。先复现取消、中断、无包及断流，再修复。验证每次只收尾一次、设备及时释放、迟到回调失效及下一次能正常听写 |
| P1 响应与正确性 | 4–7、11 | 修正冷启动预览裁剪、忙闲判断和统计口径。分别测按键到反馈、起声到可读预览、松键到宿主可见。保留首尾音、整段终稿及选区保护 |
| P1 静息与运行成本 | 8–10 | 减少已确认的无效查询、后台刷新、重复复制和跨线程投递。按第五节同条件对照，分别报告分配、唤醒、CPU 与实际延迟。需要真机证据的候选方案保留原有采用条件 |
| P2 架构与文件 | 11–12 | 按职责分离状态控制、统计、平台接口、纯逻辑和展示。清理确实失效的代码、注释和重复实现。保留必要的平台差异、线程归属及兼容行为 |

### 每批如何验收

1. 先用能复现问题的定向用例记录原行为，再验证修复后的预期。涉及共享规则时复核双端夹具，涉及识别管线时复跑相应金标准。保留既有测试约束、识别质量、日志零文本、剪贴板恢复和安全写入规则。
2. 行为修复、性能实验和纯文件整理分开评审。每次性能实验只改一个主要变量。证据不足时记录需要的测量和采用条件，继续完成其他可验证工作。避免无关依赖升级、版本变更、全局格式化及整套重写。
3. 顺着实际调用链检查同类问题。新增发现写清触发条件、影响、证据和维护成本，遵守项目范围约束。缺少原生环境时完成可行的静态检查、交叉编译和自动化测试，并给出具体的原生复测步骤。

### 最终交付

对全部差异再做一轮代码审查，发现问题后修正并复验。按改动范围同步规格及索引、平台设计文档、评审记录、用户文档和变更日志。保留本报告的基线证据，实施结果单独标明版本与环境。

用中文逐项说明 12 项建议的处理结果、关键改动、验证证据以及未采纳或延期的原因。列出性能前后对照、样本量和失败数，分开报告静态检查、交叉编译、自动化测试、CI 和真机结果。对未验证的设备、模型、功耗及 24/72 小时常驻场景明确标注，附剩余风险和验收步骤。

---

## 七、实施进展与处置记录（2026-12-15）

> 以下记录基于 Linux x64 环境（.NET SDK `10.0.401` + Python 3，无 macOS Xcode/Ruby 工具链）对本报告 12 项建议的逐项复核与实施结果；上文基线证据保持原样不变。

| 条目 | 状态 | 关键改动与验证口径（S / C / E / V） |
| --- | --- | --- |
| 1. Windows 取消释放热保持 | **已完成（S+C+E，待 V）** | `VoiceTyperController.CancelByUser` 在识别、改写等待、启动撤销及选区探测取消时立即调用 `ReleaseWarmSession()`；正常完成与跳过校对保持复用。Windows 新增控制器与助手单测通过 |
| 2. 系统中断覆盖非听写采集与补录 | **已完成（S+C+E，待 V）** | Windows：`MicPermissionProbe.Probe` 接入 `CancellationToken`，`AppCoordinator` 锁屏/睡眠时撤销在飞探测并通知 `SetupForm` 暂停 4s 自动轮询。macOS：新增不建窗的 `stopMicrophoneTestIfRunning()`（锁屏/睡眠与正式开麦前调用）与 20s 麦测忘关保护；`interruptRecording()` 覆盖补录窗口立即停麦并保留已完成音频 |
| 3. 120s 上限、断流恢复与 4,800 样本门槛 | **已完成（S+C+E，待 V）** | 双端分离启动完成、首包到达与最后音频进度时间戳；生产默认启用启动超时（Win 10s）、首包未到超时（6s）、断流看门狗（6s，持续全零 PCM 不误判；残缺改写指令绝不自动替换）、单调时钟 122s 兜底及尾包汇齐后 4,800 样本门槛。Windows 9 项边界与看门狗回归全部通过，macOS 同步补充单测 |
| 4. macOS 冷启动静音裁剪漏句 | **已完成（S+E，待 V）** | 修复 `LocalASRSession.swift` `pendingLeadingSilenceTrim` 跨语音扩张问题，仅保留第一段未消费前导静音；双端补齐冷启动双静音两句语音回归测试 |
| 5. 按键到开口主线程与设备准备 | **延期（待 V）** | 报告明确要求先用 Apple Silicon Time Profiler 确认设备启动/停止占主因后再移出主线程；无原生剖析证据前跳过，避免盲目改写 CoreAudio 线程归属 |
| 6. 首轮 100ms 切块实验 | **延期（待 V）** | 会改变 VAD 脉冲统计与静音起点，须在真实模型与固定语料上对照首词 p95 ≥ 50ms 收益与回改率，无真机模型条件暂不改动生产分帧节奏 |
| 7. 指标口径校准与汇总分组 | **已完成（S+C+E，待 V）** | Windows 采集端累加 30ms 节流窗内峰值 RMS，控制器在松键时刻冻结 100ms 前置窗口统计 `tail_speech`（窗口无样本报 `-`）；双端保留历史 `final_wait`/`asr` 并追加 `final_queue`/`asr_infer`/`asr_ui`；`eval_desktop.py` 按 `cold` 与 `llm` 分组并补齐白名单字段与 `total`（`test_eval_desktop.py` 2/2 通过） |
| 8. 减少无关工作（局部采纳） | **高 ROI 项完成（S+C+E，待 V）；两项延期** | 已完成：Windows `ResultCardKeyFilter.NeedsModifierQuery` 延迟 `GetAsyncKeyState` 至可见卡片 Esc/Enter/V；隐藏 `SetupForm` 跳过耗时刷新、重显补刷；`TextInsertionService` 分离 `_inFlightPrefetch` 与 `_prefetch` 限制并发读取线程为 1。延期：鼠标健康检查改 Raw Input（需 Windows 真机）与 macOS 波形派发合并（需 Instruments 实测） |
| 9. Windows 录音缓冲分配取舍 | **9a 完成（S+C+E，待 V）；9b 延期** | 9a：`RecognitionBuffer.Append(ReadOnlySpan<float>)` + `LocalAsrSession.SendAudio` 改用 `MemoryMarshal.Cast<byte, float>` 与 `CollectionsMarshal.AsSpan`，消除每块 `float[]` 与冷启动 `ToArray()` 分配，附 80,839 样本覆写输入逐字节一致回归。9b：30s 预留容量按报告约定保留，待真机 Release GC 剖析再决策 |
| 10. 流式放大与词汇匹配回溯 | **已完成（S+C+E，待 V）** | 双端流式助手在投递主线程前合并最新快照（最多 1 个待处理 UI 投递，首段立即送达）；Windows `VocabularyReplacer` 同步 macOS 线性 NFA 位置集合算法（关闭 `S-2`，k=20 连字符回归 <1ms） |
| 11. 选区探测忙闲与推迟暂停 | **已完成（S+C+E，待 V）** | Windows 新增 `VoiceTyperController.BusyChanged` 驱动待决暂停（选区取消/拒止及时生效，转录音不误报空闲）；macOS `AppCoordinator.isDictating` 纳入 `hasActiveSession` 并监听 `onSessionActivityChanged`，保护配置重载与热键录制 |
| 12. 职责拆分与误导说明修正 | **高 ROI 项完成（S+C+E，待 V）；macOS 移文件延期** | 已修正 `TextInsertionService` 备份日志与 `LocalAsrSession` 看门狗注释；Windows 拆分 `AssistRouting.cs`、`ResultDisposition.cs`、`AdaptiveVoiceDetector.cs`、`SelectionCaptureService.Uia.cs` 与 `.Interop.cs`（零行为改动）。macOS 移文件因无 Ruby/`xcodeproj` 工具链（`make macos-project` 不可运行）跳过，避免破坏工程文件；`PendingInsert` 拆分性价比偏低跳过 |

- **本轮实际验证**：Windows Debug/Release 交叉编译（含 `make windows-check`）0 警告 0 错误；Windows 非 WinForms 纯逻辑单测 **715/715 通过**（含新增 22 项回归与 `LocalizationTests`）；`python3 -B macos/scripts/test_eval_desktop.py` **2/2 通过**；macOS Swift 修改文件括号配平检查与 **563/563** 双语键集一致性静态检查通过。
- **未验证范围（V）**：Xcode 原生构建与 macOS 单测、Windows WinForms STA 用例与原生 x64/arm64 构建、真实麦克风（内置/USB/蓝牙）及 SenseVoice 模型端到端识别、宿主粘贴与多 DPI 观感、功耗剖析与 24h/72h 常驻稳定性。
