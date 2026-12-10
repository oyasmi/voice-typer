using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Llm;
using VoiceTyper.Services;

namespace VoiceTyper.Core;

// 控制器依赖的四个外部能力。抽成接口的目的只有一个：让状态机（Esc 取消、切换模式、门禁、
// 连按、收尾幂等……）能脱离真实钩子 / 麦克风 / 剪贴板 / ONNX 单测（对应 macOS 的
// HotkeyListening / AudioCapturing / TextInserting 三个协议，VW-24）。

internal interface IHotkeyListening : IDisposable
{
    Action? OnPress { get; set; }
    Action? OnRelease { get; set; }
    /// <summary>卡键恢复产生的释放：立即收尾，不补录。默认兼容测试替身。</summary>
    Action? OnForcedRelease { get => null; set { } }
    /// <summary>用户按 Esc 主动取消。</summary>
    Action? OnCancel { get; set; }
    /// <summary>单独修饰键被用作组合快捷键（按住期间又按了别的键 / 点了鼠标）。</summary>
    Action? OnGestureCancelled { get; set; }
    /// <summary>双槽位热键回调（AS-6），默认兼容单槽测试替身。</summary>
    Action<HotkeySlot>? OnSlotPress { get => null; set { } }
    Action<HotkeySlot>? OnSlotRelease { get => null; set { } }
    Action<HotkeySlot>? OnSlotForcedRelease { get => null; set { } }
    Action<HotkeySlot>? OnSlotGestureCancelled { get => null; set { } }
    /// <summary>钩子健康状态变化：false = 钩子已失效且自愈失败中，true = （重新）安装成功。</summary>
    Action<bool>? OnHealthChanged { get; set; }
    /// <summary>结果卡片全局键控回调（P0-1 / AS-D15 / AS-8）。默认空实现兼容测试替身。</summary>
    Action<ResultCardDismissReason>? OnResultCardDismiss { get => null; set { } }
    Action? OnResultCardEnterDisarmed { get => null; set { } }
    void SetResultCardKeyState(bool visible, bool enterArmed) { }
    /// <summary>无进行中的组合键时是否仍受理 Esc（见 <see cref="HotkeyStateMachine.AcceptsCancelWhenInactive"/>）。</summary>
    bool AcceptsCancelWhenInactive { get; set; }
    /// <summary>最近一次触发 <see cref="OnPress"/>/<see cref="OnRelease"/> 的按键在钩子里的时间戳，只用于耗时日志。
    /// 钩子在专用线程上，时间戳与回调在同一次 UI 线程投递里先赋值、后触发，回调执行时读到的就是触发它的那次按键。</summary>
    HotkeyTriggerStamp? LastTrigger { get; }
    void Start(HotkeyConfig hotkey);
    void Start(HotkeyConfig primary, HotkeyConfig? secondary) => Start(primary);
    void Stop();
    /// <summary>
    /// 重装钩子并复位按键状态机。睡眠唤醒、解锁、远程会话重连之后调用：钩子可能已被系统摘掉，
    /// 等健康检查发现要约 2 分钟，期间热键是死的。未在监听时无效果。默认空实现（测试替身不需要）。
    /// </summary>
    void Reinstall() { }
}

/// <param name="HookTimestamp">钩子回调收到按键时的 <see cref="System.Diagnostics.Stopwatch"/> 时间戳。</param>
/// <param name="KeyEventLagMs">系统给按键事件打的时间戳到钩子回调之间的毫秒数；钩子线程被耽误或系统繁忙时会明显变大。</param>
internal readonly record struct HotkeyTriggerStamp(long HookTimestamp, int? KeyEventLagMs);

internal interface IAudioCapturing : IDisposable
{
    Action<byte[]>? OnChunk { get; set; }
    Action<byte[]>? OnTailChunk { get; set; }
    /// <summary>录音期间输入设备变化导致本次录音被迫结束时触发一次。在 UI 线程触发。</summary>
    Action? OnDeviceChanged { get; set; }
    /// <summary>录音期间的实时线性 RMS 电平（0…1 量级），在音频线程触发，调用方须自行回到 UI 线程。</summary>
    Action<float>? OnLevel { get; set; }
    /// <summary>本次录音实际使用的输入设备；<see cref="BeginStart"/> 成功后才有值。</summary>
    ActiveInputDevice? ActiveDevice { get; }
    /// <summary>空闲时提前解析输入端点（不打开麦克风），让下一次 <see cref="BeginStart"/> 省掉设备枚举。</summary>
    void PrepareInput(AudioInputPolicy policy);
    /// <summary>
    /// 异步打开麦克风（打开设备与 IAudioClient 初始化可能要数百毫秒，不得占用 UI 线程）。
    /// <paramref name="completed"/> 恰好触发一次，在后台线程上，调用方须自行回到 UI 线程。
    /// 完成前调用 <see cref="StopWithoutResult"/> 即撤销本次启动。
    /// </summary>
    void BeginStart(AudioInputPolicy policy, Action<AudioStartResult> completed);
    void Stop();
    void StopWithoutResult();
    /// <summary>作废输入端点缓存并在后台重新解析。睡眠唤醒后端点通知不一定会补发，缓存可能指向已失效的设备。
    /// 默认空实现。</summary>
    void InvalidateInput() { }
}

/// <summary>录音开始时的前台窗口；插入前据此判断焦点是否已变化（F-10）。
/// 进程 id 用来防止窗口句柄被系统复用给另一个窗口时误判为"焦点未变化"。</summary>
internal readonly record struct ForegroundTarget(IntPtr Window, uint ProcessId);

internal interface ITextInserting
{
    ForegroundTarget CaptureForegroundTarget();
    TextInsertionResult Insert(string text, ForegroundTarget expected);
    /// <summary>改写模式原子替换选区写回（INV-4 / AS-D12）；默认转发 <see cref="Insert"/>。</summary>
    TextInsertionResult ReplaceSelection(string text, ForegroundTarget expected) => Insert(text, expected);
    /// <summary>把文本写入剪贴板作为兜底；返回是否真正写入成功。</summary>
    bool CopyToClipboard(string text);
    /// <summary>将浮卡解读/改写结果临时暂存到剪贴板并在 <paramref name="restoreAfter"/> 后自动恢复原剪贴板（AS-D15）。</summary>
    bool CopyTemporarilyToClipboard(string text, TimeSpan restoreAfter) => CopyToClipboard(text);
    /// <summary>支持浮卡关闭后再启动倒计时的剪贴板暂存重载（AS-D18）。</summary>
    bool CopyTemporarilyToClipboard(string text, TimeSpan restoreAfter, bool deferRestoreUntilDismiss) =>
        CopyTemporarilyToClipboard(text, restoreAfter);
    /// <summary>浮卡关闭后启动延迟剪贴板恢复倒计时（AS-D18）。</summary>
    void ScheduleDeferredClipboardRestore(TimeSpan delay) { }
    /// <summary>目标窗口是否以更高权限运行（UIPI 会阻止向它注入输入）。</summary>
    ForegroundElevation CheckForegroundElevation();
    /// <summary>录音结束、进入识别时调用：提前在后台备份用户的剪贴板，让随后的 <see cref="Insert"/> 不必在 UI 线程上做。
    /// 默认空实现（测试替身不需要）。</summary>
    void PrepareForInsert() { }
    /// <summary>这次听写不会再插入文本：丢弃 <see cref="PrepareForInsert"/> 备份下的内容，不再占着内存。</summary>
    void DiscardPreparedBackup() { }
}

/// <summary>前台选区安全捕获抽象（AS-5），供控制器脱离真实 UIA / 剪贴板单测。</summary>
internal interface ISelectionCapturing
{
    /// <summary>在控制器启动且启用改写时预热后台 UIA 工作线程，避免首次按热键被冷启动吃掉超时预算。</summary>
    void Warmup() { }
    SelectionCaptureResult CaptureSyncL1(int maxChars);
    /// <summary>复用主热键模式下 L1 未命中时，判断是否应安全触发条件 L2 剪贴板兜底。</summary>
    bool ShouldFallbackToClipboardInSharedMode(SelectionCaptureResult l1Result) => false;
    Task<SelectionCaptureResult> CaptureAsync(bool allowClipboardFallback, int maxChars, CancellationToken cancellationToken = default);
    /// <summary>写回前轻量复核 UIA 选区存活与内容一致（INV-4 / AS-D19）；不可读或非 UIA 来源保守返回 true。</summary>
    bool IsSelectionStillPresent(SelectionContext context) => true;
}

/// <summary>改写/生成执行器抽象（AS-3），供控制器脱离真实网络单测。</summary>
internal interface IAssistExecuting : IDisposable
{
    AssistSourceTag SourceTag { get; }
    Task<AssistOutcome> AssistAsync(
        string selectedText,
        string instruction,
        IReadOnlyList<string>? glossary = null,
        AppSceneCategory scene = AppSceneCategory.General,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default);
    Task<AssistOutcome> AssistAsync(
        string selectedText,
        string instruction,
        IReadOnlyList<string>? glossary,
        AppSceneCategory scene,
        bool isReadOnly,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default) =>
        AssistAsync(selectedText, instruction, glossary, scene, onDelta, cancellationToken);
    Task<AssistOutcome> AssistAsync(
        string selectedText,
        string instruction,
        IReadOnlyList<string>? glossary,
        AppSceneCategory scene,
        bool isReadOnly,
        bool allowPartialOnLength,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default) =>
        AssistAsync(selectedText, instruction, glossary, scene, isReadOnly, onDelta, cancellationToken);
    Task<AssistOutcome> GenerateAsync(
        string instruction,
        IReadOnlyList<string>? glossary = null,
        AppSceneCategory scene = AppSceneCategory.General,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default);
}

/// <summary>单次录音会话的识别接缝（<see cref="Asr.LocalAsrSession"/> 的抽象）。</summary>
internal interface IDictationSession
{
    Action<string>? OnPartial { get; set; }
    /// <summary>流式 LLM 校对期间推送的中间预览（P2-3）：仅供 HUD 实时展示进度，不覆盖兜底原文。默认兼容测试替身。</summary>
    Action<string>? OnCorrectionPartial { get => null; set { } }
    Action<string>? OnFinal { get; set; }
    Action<string>? OnWarning { get; set; }
    Action<string>? OnError { get; set; }
    Action? OnSessionCapped { get; set; }
    /// <summary>ASR 已出结果、开始等待 LLM 纠错时触发一次。</summary>
    Action? OnCorrectionStarted { get; set; }
    /// <summary>松键后引擎仍在加载、会话在等它：true = 开始等待（已等了一小会儿，值得告诉用户），
    /// false = 等待结束、识别开始。每次等待最多各触发一次，只在触发过 true 之后才会触发 false。</summary>
    Action<bool>? OnEngineWait { get; set; }
    /// <summary>分阶段打点；收尾时由控制器并入 <see cref="DictationMetrics"/>。</summary>
    AsrSessionTimings Timings { get; }
    /// <summary>仅在启用校对诊断记录且进入校对阶段时填充的轻量草稿（TRACE-4）。</summary>
    CorrectionTraceDraft? TraceDraft => null;
    void SendAudio(byte[] data);
    /// <summary>松键后停止预览，但继续接受尾音；不改变终稿音频。</summary>
    void StopPreviews() { }
    /// <summary>正在等 LLM 纠错时放弃等待，直接以识别原文收尾；其他阶段无效果。</summary>
    void SkipCorrection();
    void FinalizeStream(TimeSpan timeout);
    void Close();
}

internal interface IDictationSessionFactory
{
    IDictationSession MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary);
    IDictationSession MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary, bool traceEnabled) =>
        MakeSession(corrector, vocabulary);
    IDictationSession MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary, bool traceEnabled, AppSceneCategory scene) =>
        MakeSession(corrector, vocabulary, traceEnabled);
    void SessionEnded();
}
