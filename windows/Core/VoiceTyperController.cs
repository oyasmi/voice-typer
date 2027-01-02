using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Asr;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.Support;

namespace VoiceTyper.Core;

/// <summary>结果卡片展示载荷（文本 + 结果去向计划 + 零文本关闭遥测）。</summary>
internal sealed record ResultCardPresentation(
    string Text,
    DispositionPlan Plan,
    ResultCardTelemetry Telemetry,
    bool Copied)
{
    public bool EnterArmed => Copied && Plan.EnterArmed;
    public ResultCardKeycapKind Keycap => Copied && Plan.CardKeycap is { } keycap
        ? keycap : ResultCardKeycapKind.EnterOrEscClose;
}

/// <summary>
/// 中央状态机。串起热键 → 录音 → 本地 ASR → 文本插入。所有公共方法和事件回调都在 UI 线程上完成。
/// 逻辑对应 <c>macos/Sources/VoiceTyper/Core/VoiceTyperController.swift</c>。
///
/// <b>一次听写 = 一个 <see cref="Utterance"/></b>，控制器是它的唯一强持有者，同一时刻至多一个
/// （主流程本就是单段 Idle → Recording → Recognizing → Inserting）。
///
/// <b>录音阶段分两步</b>：按下热键立即进入 Recording（HUD 显示"麦克风启动中"），麦克风在采集服务的
/// 控制线程上异步打开（冷启动实测 0.4~1.2s，15s 热保持命中时可即时恢复；不能占用 UI 线程，否则 HUD 要等设备打开后才出现）；
/// 收到第一段音频后触发 <see cref="MicrophoneReady"/>，HUD 才切到"录音中"——这才是用户可以开口的时刻。
/// 启动完成前松开热键，本次没有任何音频，按 <see cref="Outcome.NotReady"/> 收尾。所有终止路径（识别完成、
/// 出错、Esc 取消、短录音丢弃、组合手势作废、Stop）都只走 <see cref="Finish"/>：靠"先取走
/// <c>_active</c> 再处理"保证幂等，已关闭会话的迟到回调不会二次收尾。
/// </summary>
internal sealed class VoiceTyperController : IDisposable
{
    /// <summary>当前会话意图。</summary>
    internal abstract record SessionIntent
    {
        public sealed record Dictate(bool SelectionUnavailable = false) : SessionIntent;
        public sealed record Selection(SelectionContext Context) : SessionIntent;
        public sealed record Generate : SessionIntent;

        public DictationIntentKind MetricsIntent => this switch
        {
            Selection => DictationIntentKind.Selection,
            Generate => DictationIntentKind.Generate,
            _ => DictationIntentKind.Dictate,
        };

        public bool UsesAssistant => this is Selection or Generate;
        public bool IsReadOnlySelection => this is Selection { Context.IsReadOnly: true };
    }

    /// <summary>Starting：已按下热键、麦克风还在打开；Recording：采集已开始。</summary>
    private enum Phase { Starting, Recording, TailCapturing, Recognizing }

    private sealed class Utterance
    {
        public required IDictationSession Session { get; init; }
        public required SessionIntent Intent { get; init; }
        public required HotkeySlot Slot { get; init; }
        public required HotkeyConfig HotkeyConfig { get; init; }
        public required AppSceneCategory Scene { get; init; }
        /// <summary>录音开始时的前台窗口，插入前据此判断焦点是否已变化。局部于本次听写，
        /// 天然按会话隔离。</summary>
        public required ForegroundTarget Target { get; init; }
        public required long StartedAt { get; init; }
        public required DictationMetrics Metrics { get; init; }
        public Phase Phase { get; set; } = Phase.Starting;
        public bool ReadyAnnounced { get; set; }
        /// <summary>识别已出结果、正在等 LLM 纠错（可被再次按下热键跳过）。</summary>
        public bool Correcting { get; set; }
        /// <summary>改写与回复 / 生成口令已识别完成、正在等待 <see cref="IAssistExecuting"/> 返回（此时按热键或 Esc 一律取消）。</summary>
        public bool IsAssisting { get; set; }
        public CancellationTokenSource? AssistCts { get; set; }
        public IDisposable? TailTimer { get; set; }
        public IDisposable? PreviewTimer { get; set; }
        public IDisposable? StartTimeoutTimer { get; set; }
        public IDisposable? AudioProgressTimer { get; set; }
        public IDisposable? MaxDurationTimer { get; set; }
        public long? LastAudioProgressAt { get; set; }
        public int DeliveredSamples { get; set; }
        /// <summary>松键前最近 200ms 的重采样电平样本（零原音留存），供 <c>tail_speech</c> 精确冻结松键前 100ms 是否有语音。</summary>
        public List<(long At, float Level)> RecentLevels { get; } = new();
        public List<float> ObservedLevels { get; } = new();
        public float PeakLevel { get; set; }
        public bool HasObservedLevels { get; set; }
        public bool TailSpeechFrozen { get; set; }
        public bool? TailSpeechAtRelease { get; set; }
        public string? PendingPreview { get; set; }
        public long? LastPreviewAt { get; set; }

        public void DisposeCaptureTimers()
        {
            StartTimeoutTimer?.Dispose();
            StartTimeoutTimer = null;
            AudioProgressTimer?.Dispose();
            AudioProgressTimer = null;
            MaxDurationTimer?.Dispose();
            MaxDurationTimer = null;
        }
    }

    /// <summary>采集生命周期看门狗与尾包样本门槛；生产默认开启，纯逻辑单测可按需注入或关闭。</summary>
    public sealed record CaptureWatchdogOptions(
        TimeSpan StartTimeout,
        TimeSpan FirstAudioTimeout,
        TimeSpan StallTimeout,
        TimeSpan MaxRecordingDuration,
        int MinFinalizeSamples)
    {
        public static readonly CaptureWatchdogOptions Production = new(
            StartTimeout: TimeSpan.FromSeconds(10),
            FirstAudioTimeout: TimeSpan.FromSeconds(6),
            StallTimeout: TimeSpan.FromSeconds(6),
            MaxRecordingDuration: TimeSpan.FromSeconds(122),
            MinFinalizeSamples: DefaultMinFinalizeSamples);

        public static readonly CaptureWatchdogOptions Disabled = new(
            TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0);
    }

    /// <summary>
    /// 识别完成但 Alt/Shift/Win 还按着：这时粘贴会变成别的快捷键。短句识别很快，用户的手往往还没离开修饰键，
    /// 直接降级成"只复制到剪贴板"体验很差，所以先等一小会儿再试，超时才降级。
    /// </summary>
    private sealed record PendingInsert(string Text, ForegroundTarget Target, DictationMetrics Metrics, long FirstAttemptAt,
        int Attempt, int BackupAttempt = 0, long? BackupWaitStartedAt = null, bool WaitingForBackup = false,
        long? ModifierWaitStartedAt = null, SelectionContext? RewriteSelection = null,
        RecognitionHistory.ResultSource HistorySource = RecognitionHistory.ResultSource.Dictate,
        string? HistoryText = null);

    private abstract record Outcome
    {
        public sealed record Text(string Value) : Outcome;
        public sealed record AssistSucceeded(string Value, AssistTask Mode, AssistMode? ParsedMode, bool IsTruncated, string Instruction) : Outcome;
        public sealed record AssistFailed(AssistFailureReason Reason) : Outcome;
        public sealed record Failed(string Message) : Outcome;
        public sealed record Cancelled : Outcome;
        /// <summary>过短录音（误触）丢弃。</summary>
        public sealed record Discarded : Outcome;
        /// <summary>单独修饰键被用作组合快捷键：静默丢弃，不弹"已取消"。</summary>
        public sealed record GestureDiscarded : Outcome;
        /// <summary>麦克风还没打开就松开了热键，且按住时长超过误触阈值：用户多半已经开口，要告诉用户没录到。</summary>
        public sealed record NotReady : Outcome;
        public sealed record StartFailed(bool AccessDenied) : Outcome;
        /// <summary>Stop()：控制器整体停止，不发任何状态变化，也不上报耗时。</summary>
        public sealed record Shutdown : Outcome;
    }

    /// <summary>录音时长低于此阈值的会话直接丢弃，用于防误触。</summary>
    private static readonly TimeSpan MinimumRecordingDuration = TimeSpan.FromMilliseconds(300);

    /// <summary>尾包汇齐后进入终稿识别的最小实际样本数（300ms @ 16kHz），防止慢开麦但几乎无音频时误走终稿与剪贴板预取。</summary>
    internal const int DefaultMinFinalizeSamples = 4800;

    private static readonly TimeSpan TailSpeechWindow = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RecentLevelRetentionWindow = TimeSpan.FromMilliseconds(200);

    /// <summary>松键前 100ms 窗口内是否检测到语音能量；窗口内无电平样本时返回 null（统计记为未知，不误报 0）。</summary>
    internal static bool? TailSpeechDetected(IReadOnlyList<(long At, float Level)> levels, long releasedAt, float threshold)
    {
        bool hasSampleInWindow = false;
        for (int i = levels.Count - 1; i >= 0; i--)
        {
            var (at, level) = levels[i];
            if (at > releasedAt) continue;
            if (Stopwatch.GetElapsedTime(at, releasedAt) > TailSpeechWindow) break;
            hasSampleInWindow = true;
            if (level >= threshold) return true;
        }
        return hasSampleInWindow ? false : null;
    }

    /// <summary>修饰键未松开时重试插入的间隔与最大次数（合计约 0.4s）。</summary>
    internal static readonly TimeSpan ModifierReleasePollInterval = TimeSpan.FromMilliseconds(50);
    internal const int ModifierReleaseMaxRetries = 8;

    /// <summary>
    /// 剪贴板备份还没读完时重试插入的间隔与最大次数（合计 5s）。等待期间 UI 线程是空闲的，
    /// 全局键盘钩子照常响应；超时只会发生在剪贴板来源应用长时间不交出数据的极端情况。
    /// </summary>
    internal static readonly TimeSpan BackupPollInterval = TimeSpan.FromMilliseconds(25);
    internal const int BackupMaxRetries = 200;

    /// <summary>
    /// 录音开始后的两次"是不是根本没采到声音"探测时刻。1.5s 足以越过设备启动延迟和用户按下热键后的
    /// 起始停顿；4.5s 再补一次，因为 HUD 的警告闪现只有 1.2s，一次很容易被没在看屏幕的人错过。
    /// 只探两次：真正静音说明设备有问题，多提示无益；正常说话时第一次探测就会被电平否掉，不会打扰。
    /// </summary>
    internal static readonly TimeSpan[] SilenceProbeDelays = { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4.5) };

    /// <summary>
    /// 终稿看门狗：finalize 对整段音频重跑，耗时约等于 <c>音频时长 × RTF</c>，慢机器上两分钟的长听写
    /// 可能要跑半分钟以上——固定 30s 会在识别中途把整段结果判死。按音频时长放大
    /// （覆盖 RTF 到 5×），下限 30s 保证真正的卡死仍能被发现，上限 5 分钟避免极端挂死让 HUD 永远停在"识别中"。
    /// </summary>
    internal static TimeSpan FinalizeWatchdogTimeout(double audioSeconds)
    {
        var seconds = Math.Clamp(audioSeconds * 5, 30, 300);
        return TimeSpan.FromSeconds(seconds);
    }

    // ─── 事件（均在 UI 线程触发）─────────────────────────────────

    public Action<AppStateInfo>? StateChanged;
    public Action<string>? PreviewUpdate;
    public Action<string>? RecognizedText;
    /// <summary>非致命提示（预览失败、上一段听写尚未完成等），UI 可短暂闪烁但不打断录音。</summary>
    public Action<string>? PreviewWarning;
    /// <summary>用户主动取消（录音中或识别中按 Esc）。与 Idle 区分，便于 UI 给出"已取消"提示。</summary>
    public Action? Cancelled;
    /// <summary>识别成功但结果为空（没说话、麦克风静音、环境噪声被判为无语音）。与"插入成功"和
    /// "识别失败"都要区分：否则 HUD 静默消失，用户分不清是没识别到还是插进去了没看见。</summary>
    public Action? EmptyRecognition;
    /// <summary>未就绪时按下热键。参数是 <see cref="BlockedReason"/> 的内容，UI 据此引导用户。</summary>
    public Action<string>? BlockedAttempt;
    /// <summary>ASR 已出结果、开始等待 LLM 纠错。UI 据此把"识别中"改成"纠错中"。</summary>
    public Action? CorrectionStarted;
    /// <summary>改写与回复/生成指令已识别完毕、开始等待 <see cref="IAssistExecuting"/> 返回。</summary>
    public Action<AssistTask>? AssistStarted;
    /// <summary>流式首行 <c>&lt;mode&gt;</c> 标签解析完成时触发，供 HUD 从「处理中…」实时切为「改写中…」/「回复中…」。</summary>
    public Action<AssistMode>? AssistModeResolved;
    /// <summary>改写与回复前置门禁拒止（无选区 / 超限 / 未配置 / 敏感剪贴板 / 终端黑名单）。</summary>
    public Action<AssistRejectReason, string>? AssistRejected;
    /// <summary>松键后引擎仍在加载：true = 值得告诉用户"在等模型加载"，false = 等待结束。</summary>
    public Action<bool>? EngineWait;
    /// <summary>文本已成功插入，但智能纠错失败、插入的是识别原文。在回到 Idle 之前触发，
    /// 让 UI 的成功提示能带上这条说明（否则回落警告会被"已输入"覆盖，用户无从得知）。</summary>
    public Action? InsertedWithCorrectionFallback;
    /// <summary>识别结果已上屏，但 LLM 校对失败回落了原文（携带零文本枚举原因）。</summary>
    public Action<AsrSessionTimings.LlmFallbackKind>? InsertedWithCorrectionFallbackReason;
    /// <summary>录音期间的实时音量电平（0…1 量级），供 HUD 波形显示。</summary>
    public Action<float>? AudioLevel;
    /// <summary>麦克风已开始产出音频（采集已启动且收到第一段数据）：用户从这一刻起可以开口。
    /// 每次听写至多触发一次，在 <see cref="StateChanged"/>(Recording) 之后。</summary>
    public Action? MicrophoneReady;
    /// <summary>长按后因探测或开麦等待而没有录到足够的声音。</summary>
    public Action? ReleasedBeforeReady;
    /// <summary>最终文本已定（纠错之后、插入之前）：无论随后是粘贴成功还是退化为只复制，都会触发。
    /// 供界面保留"上一次识别结果"。文本只应留在内存里，不得落日志。</summary>
    public Action<string>? FinalTextReady;
    /// <summary>取消或失败留下的部分结果，仅供内存历史，不触发自动粘贴。</summary>
    public Action<string, RecognitionHistory.ResultKind>? PartialTextReady;
    /// <summary>带正交来源与去向的最近结果记录（供内存历史展示，绝不落日志）。</summary>
    public Action<string, RecognitionHistory.ResultSource, RecognitionHistory.ResultKind>? HistoryEntryReady;
    /// <summary>每次听写收尾时恰好触发一次（<see cref="Stop"/> 除外），内容只含数字与枚举。</summary>
    public Action<DictationMetrics>? MetricsReported;
    /// <summary>业务忙闲状态变化（含选区探测、正式会话与推迟插入），用于在真正空闲时兑现推迟的暂停等操作。</summary>
    public Action<bool>? BusyChanged;
    /// <summary>结果需由结果卡片展示时触发：已暂存剪贴板 30 秒，交由结果卡片呈现。</summary>
    public Action<ResultCardPresentation>? ResultCardReady;
    public Action<ResultCardDismissReason>? ResultCardDismissRequested;
    public Action? ResultCardEnterDisarmed;

    public void SetResultCardKeyState(bool visible, bool enterArmed, bool dismissOnPaste = true) =>
        _hotkey.SetResultCardKeyState(visible, enterArmed, dismissOnPaste);

    /// <summary>结果卡片关闭收口：解除全局键控拦截，并从关闭时刻起启动 30 秒剪贴板延迟恢复倒计时。
    /// 幂等守卫由应用级 <see cref="TextInsertionService.ScheduleDeferredClipboardRestore"/> 统一承担，避免控制器重建后孤立恢复任务。</summary>
    public void NotifyResultCardDismissed()
    {
        _hotkey.SetResultCardKeyState(false, false);
        _text.ScheduleDeferredClipboardRestore(TextInsertionService.ReadOnlyClipboardRestoreDelay);
    }

    private AppConfig _config;
    private readonly IDictationSessionFactory _sessions;
    private readonly IHotkeyListening _hotkey;
    private readonly IAudioCapturing _audio;
    private readonly ITextInserting _text;
    private readonly ISelectionCapturing? _selectionCapture;
    private readonly bool _ownsSelectionCapture;
    private LlmCorrector? _llm;
    private IAssistExecuting? _assistant;
    private readonly CorrectionTraceLogger? _traceLogger;
    /// <summary>由 <c>config.Vocabulary</c> 编译；支持非热键变更时原地热更新。</summary>
    private VocabularyReplacer _vocabulary;
    private readonly Func<long> _now;
    private readonly Action<Action> _post;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly TimeSpan _releaseTailCapture;
    private readonly CaptureWatchdogOptions _watchdogs;

    private Utterance? _active;
    private bool _isRunning;
    private string _previewText = "";
    private float _recordingPeakLevel;
    private readonly List<IDisposable> _silenceProbes = new();
    private string? _blockedReason;
    private PendingInsert? _pendingInsert;
    private IDisposable? _pendingInsertTimer;
    /// <summary>异步选区捕获代号与槽位：捕获期间松键 / 按 Esc / Stop 递增作废迟到回调。</summary>
    private ulong _pendingCaptureGeneration;
    private CancellationTokenSource? _pendingCaptureCts;
    private HotkeySlot? _pendingCaptureSlot;
    // 等待模型时，单修饰键必须等到干净松开才能确认取消意图。
    private HotkeySlot? _pendingAssistCancelSlot;
    private long _probePressedAt;
    private IDisposable? _selectionNotice;
    private bool _selectionNoticeVisible;
    private bool _wasBusy;
    public Action<bool>? SelectionWaiting;

    private void NotifyBusyIfChanged()
    {
        var busy = HasActiveDictation;
        if (busy == _wasBusy) return;
        _wasBusy = busy;
        BusyChanged?.Invoke(busy);
    }
    public int HudDelayMs => _active is { HotkeyConfig.IsModifierOnly: true } active
        ? Math.Clamp(150 - (int)Stopwatch.GetElapsedTime(active.Metrics.PressedAt, _now()).TotalMilliseconds, 0, 150)
        : 0;

    private bool IsCapturingSelection => _pendingCaptureCts is not null;

    /// <summary>
    /// 非 null 表示"热键监听已启动，但现在还不能听写"，字符串是给用户看的原因（模型还在下载…）。
    /// 未就绪期间仍保持热键监听，按下时明确告知用户缺失的准备项，避免按下热键毫无反应。
    /// </summary>
    public string? BlockedReason
    {
        get => _blockedReason;
        set
        {
            _blockedReason = value;
            // 门禁期间不可能有进行中的听写，顺手关掉识别阶段的 Esc 取消窗口。
            if (value is not null) _hotkey.AcceptsCancelWhenInactive = false;
        }
    }

    public bool IsRunning => _isRunning;

    /// <summary>是否有一次听写正在进行（录音 / 识别 / 纠错 / 改写 / 插入）。这是破坏性操作（重载模型、
    /// 重建控制器、暂停热键）的门禁依据——比协调器的显示状态可靠：显示状态会被错误提示等覆盖。</summary>
    public bool HasActiveDictation => _active is not null || _pendingInsert is not null || IsCapturingSelection;

    /// <summary>当前活跃会话的意图（常规听写 / 选中改写与回复 / 无选区生成），供 HUD 驱动紫光主题。</summary>
    public SessionIntent ActiveSessionIntent => _active?.Intent ?? new SessionIntent.Dictate();

    /// <summary>当前活跃会话使用的热键配置。</summary>
    public HotkeyConfig ActiveHotkeyConfig => _active?.HotkeyConfig ?? _config.Hotkey;

    private HotkeyConfig? SecondaryHotkeyConfig =>
        _config.Assist.Enabled && _config.Assist.TriggerValue == AssistTrigger.DedicatedHotkey
            ? _config.Assist.Hotkey
            : null;

    private HotkeyConfig HotkeyConfigFor(HotkeySlot slot) =>
        slot == HotkeySlot.Assist ? _config.Assist.Hotkey : _config.Hotkey;

    /// <summary>派生自 <see cref="_active"/>，不是独立事实源。</summary>
    private bool IsRecording => _active?.Phase == Phase.Recording;

    /// <summary>录音阶段（含麦克风仍在打开的 Starting）：松键 / 再按一次 / Esc 都要结束它。</summary>
    private bool IsCapturing => _active?.Phase is Phase.Starting or Phase.Recording;

    /// <summary>当前录音实际使用的输入设备信息（含是否蓝牙自动切换），供 HUD 按需展示；Start 成功后才有值。</summary>
    public ActiveInputDevice? RecordingInputDevice => _audio.ActiveDevice;

    /// <summary>当前录音实际使用的输入设备名，供 HUD 显示；Start 成功后才有值。</summary>
    public string? RecordingInputDeviceName
    {
        get
        {
            var name = _audio.ActiveDevice?.Name?.Trim();
            return string.IsNullOrEmpty(name) ? null : name;
        }
    }

    /// <summary>生产环境入口：装配真实的钩子 / 麦克风服务。剪贴板服务由调用方（协调器）持有并借给
    /// 控制器：重建控制器不能丢掉尚未完成的剪贴板恢复状态，控制器 Dispose 时也不释放它。</summary>
    public VoiceTyperController(AppConfig config, AsrService asrService, TextInsertionService textInsertion,
        CorrectionTraceLogger? traceLogger = null)
        : this(config, asrService, new HotkeyService(), new AudioCaptureService(keepWarm: config.Audio.KeepWarm), textInsertion,
            CreateLlmCorrector(config), releaseTailCapture: TimeSpan.FromMilliseconds(150), traceLogger: traceLogger,
            selectionCapture: new SelectionCaptureService(textInsertion), ownsSelectionCapture: true,
            llmAssistant: CreateLlmAssistant(config), watchdogs: CaptureWatchdogOptions.Production)
    {
    }

    /// <param name="post">把音频线程上的回调送回 UI 线程；测试传同步实现。</param>
    /// <param name="schedule">延迟执行（静音探测）；测试传手动触发的实现。回调必须在 UI 线程执行。</param>
    public VoiceTyperController(
        AppConfig config,
        IDictationSessionFactory sessions,
        IHotkeyListening hotkey,
        IAudioCapturing audio,
        ITextInserting text,
        LlmCorrector? llmCorrector,
        Func<long>? now = null,
        Action<Action>? post = null,
        Func<TimeSpan, Action, IDisposable>? schedule = null,
        TimeSpan? releaseTailCapture = null,
        CorrectionTraceLogger? traceLogger = null,
        ISelectionCapturing? selectionCapture = null,
        IAssistExecuting? llmAssistant = null,
        bool ownsSelectionCapture = false,
        CaptureWatchdogOptions? watchdogs = null)
    {
        _config = config;
        _sessions = sessions;
        _hotkey = hotkey;
        _audio = audio;
        _text = text;
        _selectionCapture = selectionCapture;
        _ownsSelectionCapture = ownsSelectionCapture;
        _llm = llmCorrector;
        _assistant = llmAssistant;
        _traceLogger = traceLogger;
        _vocabulary = new VocabularyReplacer(config.Vocabulary);
        _now = now ?? Stopwatch.GetTimestamp;
        _post = post ?? UiDispatcher.Post;
        _schedule = schedule ?? DefaultSchedule;
        _releaseTailCapture = releaseTailCapture ?? TimeSpan.Zero;
        _watchdogs = watchdogs ?? CaptureWatchdogOptions.Disabled;
    }

    private IDisposable DefaultSchedule(TimeSpan delay, Action action)
    {
        var post = _post;
        return new System.Threading.Timer(_ => post(action), null, delay, Timeout.InfiniteTimeSpan);
    }

    private static LlmCorrector? CreateLlmCorrector(AppConfig config)
    {
        if (!config.Llm.Enabled) return null;

        if (LlmEndpoint.ChatCompletionsUrl(config.Llm.BaseUrl) is not { } chatUrl)
        {
            AppLog.Error("controller", "LLM Base URL 无法解析为合法请求地址，本次运行禁用智能纠错");
            return null;
        }
        var (apiKeyStatus, apiKey) = SecretStore.LoadLlmApiKeyResult();
        if (apiKeyStatus == SecretReadStatus.Failed)
        {
            AppLog.Error("controller", "无法读取已保存的 LLM API Key，本次运行禁用智能纠错");
            return null;
        }
        return new LlmCorrector(new LlmCorrector.Config
        {
            ChatCompletionsUrl = chatUrl,
            ApiKey = apiKey,
            Model = config.Llm.Model,
            Temperature = config.Llm.Temperature,
            MaxTokens = config.Llm.MaxTokens,
            Timeout = config.Llm.Timeout,
            Stream = config.Llm.Stream,
        }, capabilityStore: FileLlmCapabilityStore.Shared);
    }

    private static LlmAssistant? CreateLlmAssistant(AppConfig config)
    {
        if (!config.Assist.Enabled) return null;
        var (corrStatus, corrKey) = SecretStore.LoadApiKeyResult(SecretSlot.LlmCorrection);
        var (rwStatus, rwKey) = SecretStore.LoadApiKeyResult(SecretSlot.LlmAssist);
        var effectiveCorrKey = corrStatus == SecretReadStatus.Ok ? corrKey : "";
        var effectiveRwKey = rwStatus == SecretReadStatus.Ok ? rwKey : "";
        var resolved = AssistLlmResolver.Resolve(config.Llm, effectiveCorrKey, config.Assist, effectiveRwKey);
        if (!resolved.IsOk || resolved.Config is null) return null;
        return new LlmAssistant(resolved.Config, capabilityStore: FileLlmCapabilityStore.Shared);
    }

    // ─── 生命周期 ─────────────────────────────────────────────────

    public void Start()
    {
        if (_isRunning) return;

        BindHotkeyCallbacks();

        // 电平回调在音频线程触发，跳回 UI 线程再转发。15s 热保持空闲期不对外推送音频与电平，
        // 仅在活跃录音期间触发，故无需按会话单独装卸此回调。
        _audio.OnLevel = level =>
        {
            // 首帧时间必须在音频线程上取，跳到 UI 线程之后再取会把调度延迟算进去。
            var receivedAt = _now();
            _post(() =>
            {
                if (_active is not { Phase: Phase.Starting or Phase.Recording } utterance || receivedAt < utterance.StartedAt) return;
                if (utterance.Metrics.FirstBufferAt is null)
                {
                    utterance.Metrics.FirstBufferAt = receivedAt;
                    // 先宣布就绪再转发电平：HUD 要先切到"录音中"，第一格波形才画得出来。
                    AnnounceReadyIfPossible(utterance);
                }
                // 持续全零 PCM 同样会推进最后音频活动时间，避免把安静环境误判成收音断流。
                utterance.LastAudioProgressAt = receivedAt;
                utterance.HasObservedLevels = true;
                utterance.PeakLevel = Math.Max(utterance.PeakLevel, level);
                if (utterance.ObservedLevels.Count < 2400) utterance.ObservedLevels.Add(level);
                utterance.RecentLevels.Add((receivedAt, level));
                int prune = 0;
                while (prune < utterance.RecentLevels.Count
                    && receivedAt >= utterance.RecentLevels[prune].At
                    && Stopwatch.GetElapsedTime(utterance.RecentLevels[prune].At, receivedAt) > RecentLevelRetentionWindow)
                {
                    prune++;
                }
                if (prune > 0) utterance.RecentLevels.RemoveRange(0, prune);
                _recordingPeakLevel = Math.Max(_recordingPeakLevel, level);
                AudioLevel?.Invoke(level);
            });
        };
        _audio.OnDeviceChanged = HandleDeviceChanged;

        _hotkey.Start(_config.Hotkey, SecondaryHotkeyConfig);
        _isRunning = true;
        // 空闲时先把输入端点解析好，按下热键时只剩打开设备本身。
        _audio.PrepareInput(AudioInputPolicy.FromConfigValue(_config.Audio.InputDevice));
        // 启用改写模式时预热后台 UIA 工作线程，消灭首次按热键冷启动吃掉超时预算的问题。
        if (_config.Assist.Enabled) _selectionCapture?.Warmup();
        // 被门禁时不能发 Idle：那会把协调器的当前状态从"下载中"覆盖成"就绪"，托盘显示与真实能力脱节。
        // 就绪后由协调器自己置 Idle。
        if (_blockedReason is null) StateChanged?.Invoke(AppStateInfo.Idle);
        AppLog.Info("controller", "Controller started");
    }

    private void BindHotkeyCallbacks()
    {
        // 同时绑定单槽（兼容旧单测替身）与双槽回调（实机 HotkeyService 仅触发 OnSlot*，不双发）。
        _hotkey.OnPress = () => HandleHotkeyPress(HotkeySlot.Dictation);
        _hotkey.OnRelease = () => HandleHotkeyRelease(HotkeySlot.Dictation);
        _hotkey.OnForcedRelease = () => HandleForcedRelease(HotkeySlot.Dictation);
        _hotkey.OnCancel = CancelByUser;
        _hotkey.OnGestureCancelled = () => DiscardByGesture(HotkeySlot.Dictation);
        _hotkey.OnSlotPress = HandleHotkeyPress;
        _hotkey.OnSlotRelease = HandleHotkeyRelease;
        _hotkey.OnSlotForcedRelease = HandleForcedRelease;
        _hotkey.OnSlotGestureCancelled = DiscardByGesture;
        _hotkey.OnHealthChanged = OnHotkeyHealthChanged;
        _hotkey.OnResultCardDismiss = reason => ResultCardDismissRequested?.Invoke(reason);
        _hotkey.OnResultCardEnterDisarmed = () => ResultCardEnterDisarmed?.Invoke();
    }

    /// <summary>热键监听健康状态变化：失效时向用户显示不可用，恢复后回到就绪。</summary>
    private void OnHotkeyHealthChanged(bool healthy)
    {
        if (!_isRunning) return;
        if (!healthy)
        {
            AppLog.Error("controller", "热键监听已失效，自愈重试中");
            // 听写进行中不能改状态：显示状态被改成 Error 会让协调器的门禁误以为没有听写，
            // 而且 HUD 会被错误提示打断。只给一条非致命提示，会话继续。
            if (_active is not null) PreviewWarning?.Invoke(L10n.T("热键监听已失效，正在尝试自动恢复"));
            else StateChanged?.Invoke(AppStateInfo.ErrorWith(L10n.T("热键监听已失效，正在尝试自动恢复")));
        }
        else if (_active is null && _blockedReason is null)
        {
            StateChanged?.Invoke(AppStateInfo.Idle);
        }
    }

    public void Stop()
    {
        if (!_isRunning) return;
        _pendingAssistCancelSlot = null;
        CancelPendingSelectionCapture();
        _hotkey.AcceptsCancelWhenInactive = false;
        _hotkey.SetResultCardKeyState(false, false);
        CancelSilenceProbes();
        _hotkey.Stop();
        _audio.StopWithoutResult();
        _audio.ReleaseWarmSession();
        if (_active is not null) Finish(new Outcome.Shutdown());
        AbandonPendingInsert();
        _isRunning = false;
        NotifyBusyIfChanged();
        AppLog.Info("controller", "Controller stopped");
    }

    /// <summary>
    /// 暂停全局热键监听但不销毁进行中的听写：设置页保存热键、重新加载模型等
    /// 操作只应停掉按键钩子，不应该销毁用户正在说的内容。调用方须先确认当前没有进行中
    /// 的听写（<see cref="HasActiveDictation"/>），否则应拒绝暂停请求。
    /// </summary>
    public void SuspendHotkeyListening() => _hotkey.Stop();

    /// <summary>
    /// 恢复热键监听。<see cref="Start"/> 过才有效。
    ///
    /// 恢复失败时把 <see cref="_isRunning"/> 复位为 false 再把异常抛出：
    /// <see cref="SuspendHotkeyListening"/> 已经停掉了底层键盘钩子，如果这里失败又不复位，
    /// 控制器会"自认为在跑、实际热键已死"，UI 却显示就绪。复位后交由外层
    /// <c>AppCoordinator.ActivateReadyState()</c> → <see cref="Start"/> 的重试路径重新拉起
    /// （失败会落到 .error）。对齐 macOS <c>VoiceTyperController.resumeHotkeyListening</c>。
    /// </summary>
    public void ResumeHotkeyListening()
    {
        if (!_isRunning) return;
        BindHotkeyCallbacks();
        try
        {
            _hotkey.Start(_config.Hotkey, SecondaryHotkeyConfig);
        }
        catch
        {
            _isRunning = false;
            throw;
        }
    }

    /// <summary>原地热更新非热键配置（语言、词汇、输入设备、LLM/改写参数与密钥、校对日志），
    /// 避免重建控制器导致卸载键盘钩子、释放 15s 热保持流与重建 UIA 工作线程。</summary>
    public void ApplyConfigInPlace(AppConfig newConfig)
    {
        if (HasActiveDictation) return;
        var validated = newConfig.Validated();
        var oldDevice = _config.Audio.InputDevice;
        _config = validated;
        _vocabulary = new VocabularyReplacer(validated.Vocabulary);
        if (!string.Equals(oldDevice, validated.Audio.InputDevice, StringComparison.Ordinal))
        {
            _audio.InvalidateInput();
            _audio.PrepareInput(AudioInputPolicy.FromConfigValue(validated.Audio.InputDevice));
        }
        var oldLlm = _llm;
        _llm = CreateLlmCorrector(validated);
        oldLlm?.Dispose();
        var oldAssistant = _assistant;
        _assistant = CreateLlmAssistant(validated);
        (oldAssistant as IDisposable)?.Dispose();
    }

    /// <summary>立即释放 15 秒连续听写热保持中的空闲麦克风流（例如开始麦克风电平测试前）。</summary>
    public void ReleaseWarmAudio() => _audio.ReleaseWarmSession();

    /// <summary>
    /// 系统锁屏 / 睡眠 / 会话断开：立即释放热保持中的麦克风流；正在录音的这一段不可能再有意义
    /// （锁屏后的键盘和麦克风不属于用户的当前输入），静默丢弃。识别阶段不动——结果插入时的焦点检查会兜底。
    /// </summary>
    public void HandleSystemInterruption()
    {
        if (!_isRunning) return;
        _pendingAssistCancelSlot = null;
        if (IsCapturingSelection)
        {
            CancelPendingSelectionCapture();
            _hotkey.AcceptsCancelWhenInactive = false;
        }
        // 即使当前没有活跃听写，也要立刻释放 15 秒热保持中的麦克风流，避免锁屏期间亮麦或阻塞睡眠。
        _audio.ReleaseWarmSession();
        if (_active?.Phase is not (Phase.Starting or Phase.Recording or Phase.TailCapturing)) return;
        AppLog.Info("controller", "系统锁屏或睡眠，丢弃进行中的录音");
        _audio.StopWithoutResult();
        Finish(new Outcome.GestureDiscarded());
    }

    /// <summary>
    /// 睡眠唤醒 / 解锁 / 会话重连：钩子可能已被系统摘掉、输入端点缓存可能已失效，立即处理，
    /// 不等健康检查（最长约 2 分钟）与端点通知（唤醒后不一定补发）。
    /// </summary>
    public void HandleSystemResumed()
    {
        if (!_isRunning) return;
        _hotkey.Reinstall();
        _audio.InvalidateInput();
    }

    public void Dispose()
    {
        Stop();
        _hotkey.Dispose();
        _audio.Dispose();
        _llm?.Dispose();
        _assistant?.Dispose();
        if (_ownsSelectionCapture && _selectionCapture is IDisposable disposableSelection)
        {
            disposableSelection.Dispose();
        }
    }

    private void ClearSelectionNotice()
    {
        _selectionNotice?.Dispose();
        _selectionNotice = null;
        if (!_selectionNoticeVisible) return;
        _selectionNoticeVisible = false;
        SelectionWaiting?.Invoke(false);
    }

    private void CancelPendingSelectionCapture(bool notifyBusy = true)
    {
        _pendingCaptureGeneration++;
        _pendingCaptureSlot = null;
        ClearSelectionNotice();
        if (_pendingCaptureCts is { } cts)
        {
            _pendingCaptureCts = null;
            try { cts.Cancel(); }
            catch (AggregateException ex) { AppLog.Warn("selection", $"取消选区探测时回调异常: {ex.GetType().Name}"); }
            finally { cts.Dispose(); }
        }
        if (notifyBusy) NotifyBusyIfChanged();
    }

    // ─── 热键分发 ─────────────────────────────────────────────────

    /// <summary>
    /// 热键按下的唯一入口，按槽位与 <c>hotkey.mode</c> 分发。
    /// Hold：按下开始，交给 <see cref="HandleHotkeyRelease"/> 结束（默认）。
    /// Toggle：按下开始，<b>再按一次</b>结束；松开事件被忽略。
    /// </summary>
    private void HandleHotkeyPress(HotkeySlot slot)
    {
        var pressedAt = _now();
        if (!_isRunning) return;
        var slotHotkey = HotkeyConfigFor(slot);
        // 门禁只拦"新开一段听写"。已有听写进行中时（例如空闲卸载后首次按热键触发了模型加载，
        // 协调器因此把门禁置上）放行，否则按住模式下松键、切换模式下再按一次都会被吞掉，
        // 录音停不下来。
        if (_active is null && _blockedReason is { } reason)
        {
            // 单独修饰键在每次组合快捷键时都会"按下"，此时提示会变成骚扰；
            // 改为在干净的单击（松开）时才说明原因，见 HandleHotkeyRelease。
            if (!slotHotkey.IsModifierOnly) BlockedAttempt?.Invoke(reason);
            return;
        }

        if (_active is { } current && current.Slot != slot) return;
        if (_active is { IsAssisting: true })
        {
            if (slotHotkey.IsModifierOnly) _pendingAssistCancelSlot = slot;
            else CancelByUser();
            return;
        }
        if (IsCapturingSelection && _pendingCaptureSlot == slot
            && slotHotkey.ModeValue == HotkeyMode.Toggle && !slotHotkey.IsModifierOnly)
        {
            CancelByUser();
            return;
        }

        if (_active is { Correcting: true } && slotHotkey.IsModifierOnly)
        {
            _pendingAssistCancelSlot = slot;
            return;
        }

        switch (slotHotkey.ModeValue)
        {
            case HotkeyMode.Hold:
                BeginRecording(pressedAt, slot);
                break;
            case HotkeyMode.Toggle:
                // 单独修饰键的 toggle：只有干净的单击才算，改在 Release 里切换，
                // 这样按住右 Ctrl 再按 C 之类的组合快捷键不会误开录音。
                if (slotHotkey.IsModifierOnly) return;
                if (IsCapturing) FinishRecording();
                // 非录音态（含 _active 已进入 Recognizing）统一走 BeginRecording：
                // 它自带"上一段听写尚未完成"的拒绝分支，toggle 模式无需重复判断。
                else BeginRecording(pressedAt, slot);
                break;
        }
    }

    private void HandleForcedRelease(HotkeySlot slot)
    {
        if (_pendingAssistCancelSlot == slot) _pendingAssistCancelSlot = null;
        if (_pendingCaptureSlot == slot && HotkeyConfigFor(slot).ModeValue == HotkeyMode.Hold)
        {
            CancelPendingSelectionCapture();
            _hotkey.AcceptsCancelWhenInactive = false;
        }
        if (_active?.Slot == slot) FinishRecording(captureTail: false);
    }

    /// <summary>热键松开。仅 Hold 模式有意义；Toggle 模式下松开不是结束信号（单独修饰键除外）。</summary>
    private void HandleHotkeyRelease(HotkeySlot slot)
    {
        if (!_isRunning) return;
        var slotHotkey = HotkeyConfigFor(slot);
        if (_pendingAssistCancelSlot == slot)
        {
            _pendingAssistCancelSlot = null;
            if (_active is { IsAssisting: true } pending && pending.Slot == slot) CancelByUser();
            else if (_active is { Correcting: true } correcting && correcting.Slot == slot)
            {
                correcting.Session.SkipCorrection();
                PreviewWarning?.Invoke(L10n.T("已跳过纠错，使用识别原文"));
            }
            return;
        }
        if (_active is { } current && current.Slot != slot) return;
        if (IsCapturingSelection && _pendingCaptureSlot == slot)
        {
            if (slotHotkey.ModeValue == HotkeyMode.Hold || slotHotkey.IsModifierOnly)
            {
                CancelPendingSelectionCapture();
                _hotkey.AcceptsCancelWhenInactive = false;
                if (slotHotkey.ModeValue == HotkeyMode.Hold
                    && Stopwatch.GetElapsedTime(_probePressedAt, _now()) >= MinimumRecordingDuration)
                    ReleasedBeforeReady?.Invoke();
            }
            return;
        }
        if (_active is { IsAssisting: true }) return;
        if (_active is { Correcting: true })
        {
            // 仅响应本次等待期间新鲜按下的修饰键，避免录音自动收尾后松开旧修饰键误跳过校对。
            return;
        }
        if (_active is null && _blockedReason is { } reason)
        {
            if (slotHotkey.IsModifierOnly) BlockedAttempt?.Invoke(reason);
            return;
        }

        switch (slotHotkey.ModeValue)
        {
            case HotkeyMode.Hold:
                FinishRecording();
                break;
            case HotkeyMode.Toggle:
                // 普通热键的松开不是结束信号；单独修饰键的松开才是"一次干净的单击"。
                if (!slotHotkey.IsModifierOnly) return;
                if (IsCapturing) FinishRecording();
                else BeginRecording(_now(), slot);
                break;
        }
    }

    /// <summary>单独修饰键（Hold 模式）在按住期间被用作组合快捷键：静默丢弃本次录音，不弹任何提示。</summary>
    private void DiscardByGesture(HotkeySlot slot)
    {
        if (_pendingAssistCancelSlot == slot) _pendingAssistCancelSlot = null;
        if (_active is { } current && current.Slot != slot) return;
        if (IsCapturingSelection && _pendingCaptureSlot == slot)
        {
            CancelPendingSelectionCapture();
            _hotkey.AcceptsCancelWhenInactive = false;
            return;
        }
        var slotHotkey = _active?.HotkeyConfig ?? HotkeyConfigFor(slot);
        if (slotHotkey.ModeValue != HotkeyMode.Hold || !IsCapturing) return;
        _audio.StopWithoutResult();
        _audio.ReleaseWarmSession();
        Finish(new Outcome.GestureDiscarded());
    }

    /// <summary>
    /// 用户按 Esc 主动取消，通过 <see cref="Cancelled"/> 让 UI 给出"已取消"提示。
    /// 录音中、异步选区捕获中、识别中、改写等待中与待插入等待期（<see cref="_pendingInsert"/>）一律受理，整段作废一字不上屏。
    /// </summary>
    private void CancelByUser()
    {
        _pendingAssistCancelSlot = null;
        if (IsCapturingSelection)
        {
            CancelPendingSelectionCapture();
            _hotkey.AcceptsCancelWhenInactive = false;
            _audio.ReleaseWarmSession();
            Cancelled?.Invoke();
            return;
        }
        if (_active is null && _pendingInsert is { } pending)
        {
            _pendingInsertTimer?.Dispose();
            _pendingInsertTimer = null;
            _pendingInsert = null;
            _hotkey.AcceptsCancelWhenInactive = false;
            _text.DiscardPreparedBackup();
            _audio.ReleaseWarmSession();
            var cancelText = pending.HistoryText ?? pending.Text;
            if (!string.IsNullOrWhiteSpace(cancelText))
            {
                if (pending.HistorySource == RecognitionHistory.ResultSource.Dictate)
                {
                    PartialTextReady?.Invoke(cancelText, RecognitionHistory.ResultKind.Cancelled);
                }
                HistoryEntryReady?.Invoke(cancelText, pending.HistorySource, RecognitionHistory.ResultKind.Cancelled);
            }
            if (_isRunning)
            {
                AppLog.Info("controller", "用户在待插入等待期按 Esc 取消了本次输入");
                Cancelled?.Invoke();
            }
            CompleteMetrics(pending.Metrics, DictationOutcome.Cancelled);
            NotifyBusyIfChanged();
            return;
        }
        if (_active is not { } utterance) return;
        if (utterance.IsAssisting)
        {
            try { utterance.AssistCts?.Cancel(); } catch { }
        }
        if (utterance.Phase is Phase.Starting or Phase.Recording or Phase.TailCapturing)
        {
            // 麦克风仍在打开时，这一步撤销启动或终止采集。
            _audio.StopWithoutResult();
        }
        // 识别、校对、改写等待或启动撤销期间，前一轮留下的 15 秒热保持流可能仍在待命；
        // 主动取消整次输入必须立刻释放麦克风，绝不延续热保持。
        _audio.ReleaseWarmSession();
        // Session.Close() 在 Finish 中抑制迟到回调。
        Finish(new Outcome.Cancelled());
    }

    // ─── 录音生命周期与触发路由 ──────────────────────────────────

    private void BeginRecording(long pressedAt, HotkeySlot slot)
    {
        if (!_isRunning) return;
        if (IsCapturingSelection) return;
        if (_active is { IsAssisting: true })
        {
            CancelByUser();
            return;
        }
        if (_active is { Correcting: true } correcting)
        {
            // 等纠错时再按热键：用户不想等了。不直接开始新录音（上一段还没上屏），而是放弃纠错、
            // 让识别原文立刻上屏，并说明发生了什么。
            correcting.Session.SkipCorrection();
            PreviewWarning?.Invoke(L10n.T("已跳过纠错，使用识别原文"));
            return;
        }
        if (_active is not null || _pendingInsert is not null)
        {
            // 上一段听写仍在识别或待插入等待期：拒绝新会话并给出可见反馈，防止新老会话剪贴板踩踏。
            PreviewWarning?.Invoke(L10n.T("上一段听写尚未完成，请稍候再试"));
            return;
        }

        // 未启用改写与回复时零开销短路：0 次调用选区探测。
        if (!_config.Assist.Enabled)
        {
            if (slot == HotkeySlot.Dictation)
            {
                BeginDictationSession(pressedAt, slot, new SessionIntent.Dictate(), selectionSource: null, selectionProbeTicks: null);
            }
            return;
        }

        var trigger = _config.Assist.TriggerValue;
        // 专属热键模式下按主热键：直接常规听写，零选区探测开销。
        if (slot == HotkeySlot.Dictation && trigger == AssistTrigger.DedicatedHotkey)
        {
            BeginDictationSession(pressedAt, slot, new SessionIntent.Dictate(), selectionSource: null, selectionProbeTicks: null);
            return;
        }

        var probeStart = _now();
        // 在执行选区探测（L1 UIA / L2 异步剪贴板）的同时，后台并行预热输入端点与 IAudioClient
        // （绝不调用 Start / 不点亮指示灯，严守「拒止不开麦」不变量），将设备激活耗时与选区探测完全重叠。
        _audio.PrewarmForStart(AudioInputPolicy.FromConfigValue(_config.Audio.InputDevice));
        if (_selectionCapture is null)
        {
            HandleSelectionCaptureOutcome(pressedAt, slot, SelectionCaptureResult.None, probeTicks: 0);
            return;
        }
        CancelPendingSelectionCapture(notifyBusy: false);
        var generation = ++_pendingCaptureGeneration;
        var cts = new CancellationTokenSource();
        _pendingCaptureCts = cts;
        _pendingCaptureSlot = slot;
        _probePressedAt = pressedAt;
        NotifyBusyIfChanged();
        _selectionNotice = _schedule(TimeSpan.FromMilliseconds(HotkeyConfigFor(slot).IsModifierOnly ? 150 : 80), () =>
        {
            if (!ReferenceEquals(_pendingCaptureCts, cts)) return;
            _selectionNoticeVisible = true;
            SelectionWaiting?.Invoke(true);
        });
        _hotkey.AcceptsCancelWhenInactive = true;
        var maxChars = _config.Assist.MaxSelectionChars;

        // 必须在当前 UI/STA 线程启动异步捕获，绝不用 Task.Run 切到 MTA 线程（WinForms Clipboard.* 要求 STA，
        // 在 MTA 线程调用会 100% 抛出 ThreadStateException 并被静默吞掉）。
        _ = RunAsyncSelectionCaptureAsync(pressedAt, slot, probeStart, generation, cts, maxChars);
    }

    private async Task RunAsyncSelectionCaptureAsync(
        long pressedAt,
        HotkeySlot slot,
        long probeStart,
        ulong generation,
        CancellationTokenSource cts,
        int maxChars)
    {
        var token = cts.Token;
        var target = _text.CaptureForegroundTarget();
        SelectionCaptureResult result;
        try
        {
            var capture = _selectionCapture!;
            // 共享热键在未配置 AI 服务时仅执行快速只读 L1（防止有选区时误覆写原文），
            // 绝不进入慢激活重试或 L2 剪贴板复制兜底，保证无选区日常听写零额外延迟与零剪贴板触碰。
            bool allowSlowProbe = slot == HotkeySlot.Assist || _assistant is not null;
            result = await capture.CaptureL1Async(maxChars, allowActivationRetry: allowSlowProbe, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            bool needsClipboard = slot == HotkeySlot.Dictation
                ? (allowSlowProbe && capture.ShouldFallbackToClipboardInSharedMode(result))
                : result.ProbeOutcome.Kind is SelectionProbeKind.None or SelectionProbeKind.Unavailable or SelectionProbeKind.WhitespaceOnly;
            if (needsClipboard && target == _text.CaptureForegroundTarget())
            {
                result = await capture.CaptureAsync(allowClipboardFallback: true, maxChars, token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLog.Warn("selection", $"异步选区捕获异常: {ex.GetType().Name}");
            result = SelectionCaptureResult.Unavailable;
        }
        var probeTicks = Math.Max(0, _now() - probeStart);
        _post(() =>
        {
            if (!_isRunning || generation != _pendingCaptureGeneration || cts.IsCancellationRequested) return;
            _pendingCaptureCts = null;
            _pendingCaptureSlot = null;
            ClearSelectionNotice();
            cts.Dispose();
            _hotkey.AcceptsCancelWhenInactive = false;
            if (target != _text.CaptureForegroundTarget())
            {
                Cancelled?.Invoke();
                NotifyBusyIfChanged();
                return;
            }
            HandleSelectionCaptureOutcome(pressedAt, slot, result, probeTicks);
            NotifyBusyIfChanged();
        });
    }

    private void HandleSelectionCaptureOutcome(long pressedAt, HotkeySlot slot, SelectionCaptureResult capture, long probeTicks)
    {
        var decision = AssistTriggerRouter.Route(
            assistEnabled: _config.Assist.Enabled,
            trigger: _config.Assist.TriggerValue,
            slot: slot,
            isSecureField: false,
            probe: capture.ProbeOutcome,
            allowWithoutSelection: _config.Assist.GenerateWithoutSelection,
            llmConfigured: _assistant is not null);

        switch (decision.Kind)
        {
            case AssistRouteKind.Dictate:
                BeginDictationSession(pressedAt, slot, new SessionIntent.Dictate(capture.ProbeOutcome.Kind == SelectionProbeKind.Unavailable), capture.Source, probeTicks);
                break;
            case AssistRouteKind.Selection when capture.Context is { } ctx:
                BeginDictationSession(pressedAt, slot, new SessionIntent.Selection(ctx), ctx.Source, probeTicks);
                break;
            case AssistRouteKind.Generate:
                BeginDictationSession(pressedAt, slot, new SessionIntent.Generate(), capture.Source, probeTicks);
                break;
            default:
                EmitAssistRejection(decision.RejectReason, pressedAt, slot, capture, probeTicks);
                break;
        }
    }

    private void EmitAssistRejection(
        AssistRejectReason reason,
        long pressedAt,
        HotkeySlot slot,
        SelectionCaptureResult capture,
        long probeTicks)
    {
        var (outcome, message) = reason switch
        {
            AssistRejectReason.Conflict => (DictationOutcome.NoSelection, L10n.T("选区无法确认，请重新选择文字")),
            AssistRejectReason.SelectionTooLong => (
                DictationOutcome.SelectionTooLong,
                L10n.F("选中的文字超过 {0} 字，已跳过", _config.Assist.MaxSelectionChars)),
            AssistRejectReason.AssistNotConfigured => (
                DictationOutcome.AssistNotConfigured,
                L10n.T("请先在「改写与回复」设置中配置模型与 API Key")),
            AssistRejectReason.SensitiveClipboard => (
                DictationOutcome.NoSelection,
                L10n.T("当前剪贴板含受保护内容，已跳过")),
            AssistRejectReason.TerminalBlocked => (
                DictationOutcome.NoSelection,
                L10n.T("当前终端窗口不支持剪贴板读取选区，已跳过")),
            _ => (
                DictationOutcome.NoSelection,
                L10n.T("请先选中文字")),
        };

        var slotHotkey = HotkeyConfigFor(slot);
        var metrics = new DictationMetrics
        {
            SessionId = (ushort)Random.Shared.Next(0x10000),
            Mode = slotHotkey.ModeValue,
            Hotkey = slotHotkey.IsModifierOnly ? HotkeyKind.Modifier : HotkeyKind.Combo,
            PressedAt = pressedAt,
            EcoQosOptedOut = PowerThrottling.OptedOut,
            Intent = DictationIntentKind.Selection,
            SelectionSource = capture.Source,
            SelectionCharCount = capture.ProbeOutcome.CharCount > 0 ? capture.ProbeOutcome.CharCount : null,
            SelectionProbeTicks = probeTicks,
            AssistSource = _assistant?.SourceTag,
        };
        AssistRejected?.Invoke(reason, message);
        CompleteMetrics(metrics, outcome);
    }

    private void FinishRecording(bool captureTail = true)
    {
        if (_active is not { Phase: Phase.Starting or Phase.Recording } utterance) return;
        var releasedAt = _now();
        utterance.Metrics.ReleasedAt = releasedAt;
        if (utterance.HasObservedLevels)
        {
            utterance.TailSpeechFrozen = true;
            utterance.TailSpeechAtRelease = TailSpeechDetected(utterance.RecentLevels, releasedAt, AppConstants.SilenceRmsThreshold);
        }
        var heldLongEnough = Stopwatch.GetElapsedTime(utterance.StartedAt, releasedAt) >= MinimumRecordingDuration;
        var longPress = Stopwatch.GetElapsedTime(utterance.Metrics.PressedAt, releasedAt) >= MinimumRecordingDuration;

        if (utterance.Phase == Phase.Starting)
        {
            // 麦克风还没打开：没有任何音频可识别，撤销启动并释放上一轮遗留的热保持流。
            AppLog.Info("controller", "麦克风尚未就绪即结束录音，本次没有音频");
            _audio.StopWithoutResult();
            _audio.ReleaseWarmSession();
            Finish(longPress ? new Outcome.NotReady() : new Outcome.Discarded());
            return;
        }

        // 短录音过滤：低于阈值的录音视为误触，立即取消。
        if (!heldLongEnough)
        {
            AppLog.Info("controller", "录音时长低于阈值，已丢弃");
            _audio.StopWithoutResult();
            Finish(longPress ? new Outcome.NotReady() : new Outcome.Discarded());
            return;
        }

        // 先读取会话停口静音补刷状态再停预览：非蓝牙输入在松键前 100ms 已无声且会话已完成停口补刷时，
        // 直接跳过 150ms 补录等待立即停麦进终稿。
        bool canSkipTail = utterance.Metrics.InputTransport != AudioTransport.Bluetooth
            && utterance.TailSpeechAtRelease == false
            && utterance.Session.CanSkipReleaseTailCapture;

        utterance.Session.StopPreviews();
        utterance.DisposeCaptureTimers();
        CancelSilenceProbes();
        if (captureTail && _releaseTailCapture > TimeSpan.Zero && !canSkipTail)
        {
            utterance.Phase = Phase.TailCapturing;
            StateChanged?.Invoke(AppStateInfo.Recognizing);
            utterance.TailTimer = _schedule(_releaseTailCapture, () =>
            {
                if (ReferenceEquals(_active, utterance) && utterance.Phase == Phase.TailCapturing) _audio.Stop();
            });
        }
        else _audio.Stop();
    }

    /// <summary>录音期间输入设备变化：采集服务已自行走过收尾路径把已采到的音频交给当前会话继续识别，
    /// 这里只需要把"设备变了"这件事明确告知用户。</summary>
    private void HandleDeviceChanged()
    {
        if (_active is null) return;
        PreviewWarning?.Invoke(L10n.T("输入设备已变化，本次录音已结束"));
    }

    /// <summary>会话达到单段录音上限：不能任由用户继续说下去而内容被静默丢弃，主动走一次与松键完全
    /// 相同的收尾路径——<c>Stop()</c> 会触发 OnTailChunk，把已录到的内容正常推进到 Recognizing 并上屏。</summary>
    private void HandleSessionCapped()
    {
        if (_active is not { Phase: Phase.Recording or Phase.TailCapturing }) return;
        _audio.Stop();
    }

    // ─── 识别路径 ─────────────────────────────────────────────────

    private void BeginDictationSession(
        long pressedAt,
        HotkeySlot slot,
        SessionIntent intent,
        SelectionSource? selectionSource,
        long? selectionProbeTicks)
    {
        var target = intent is SessionIntent.Selection rw && rw.Context.Target.Window != IntPtr.Zero
            ? rw.Context.Target
            : _text.CaptureForegroundTarget();
        var scene = AppSceneCategoryClassifier.FromProcessId(target.ProcessId);
        // 改写 / 生成模式只用本地 ASR + VocabularyReplacer 识别口令，绝不经日常 LlmCorrector / <asr_hints> / TraceLogger。
        var isRewriteFamily = intent.UsesAssistant;
        var sessionCorrector = isRewriteFamily ? null : _llm;
        bool traceEnabled = !isRewriteFamily && _config.Llm.TraceLog && _traceLogger is not null;
        var session = _sessions.MakeSession(sessionCorrector, _vocabulary, traceEnabled, scene);
        if (!isRewriteFamily)
        {
            // 说话期间并行建好纠错服务的连接，识别完成后的请求直接复用。
            _llm?.WarmUp();
        }
        else
        {
            // 改写与回复同样在口述期间预热 TLS 连接，缩短松键后首字延迟。
            _assistant?.WarmUp();
        }
        var slotHotkey = HotkeyConfigFor(slot);
        var metrics = new DictationMetrics
        {
            SessionId = (ushort)Random.Shared.Next(0x10000),
            Mode = slotHotkey.ModeValue,
            Hotkey = slotHotkey.IsModifierOnly ? HotkeyKind.Modifier : HotkeyKind.Combo,
            PressedAt = pressedAt,
            EcoQosOptedOut = PowerThrottling.OptedOut,
            Intent = intent.MetricsIntent,
            Scene = scene,
            SelectionSource = selectionSource,
            SelectionCharCount = intent is SessionIntent.Selection assistIntent ? assistIntent.Context.CharCount : null,
            SelectionConfidence = intent is SessionIntent.Selection rwConf ? rwConf.Context.Editability : null,
            SelectionProbeTicks = selectionProbeTicks,
            SelectionUnavailable = intent is SessionIntent.Dictate { SelectionUnavailable: true },
            AssistSource = isRewriteFamily ? _assistant?.SourceTag : null,
        };
        // LastTrigger 在触发本次回调的那次 UI 线程投递里刚赋值，就是触发这次听写的按键；时间顺序不对（理论上不会）就不报。
        if (_hotkey.LastTrigger is { } trigger && trigger.HookTimestamp <= pressedAt
            && Stopwatch.GetElapsedTime(trigger.HookTimestamp, pressedAt) < TimeSpan.FromSeconds(5))
        {
            metrics.HookAt = trigger.HookTimestamp;
            metrics.KeyEventLagMs = trigger.KeyEventLagMs;
        }
        var utterance = new Utterance
        {
            Session = session,
            Intent = intent,
            Slot = slot,
            HotkeyConfig = slotHotkey,
            Scene = scene,
            Target = target,
            StartedAt = _now(),
            Metrics = metrics,
        };

        // 回调只认"当前会话"：Finish 会同步关闭会话，正常情况下不会有迟到回调；这里的身份校验是
        // 防御——连按热键时旧会话的排队回调绝不能碰新会话的状态。
        bool IsCurrent() => ReferenceEquals(_active, utterance);

        // partial 是全量预览文本，直接替换：本地识别引擎对已累积音频滑窗重跑，后一次结果会修正
        // 前一次的文字，增量语义无法表达这种回溯修改。
        session.OnPartial = text =>
        {
            if (!IsCurrent()) return;
            // _previewText 保存原始文本（供终稿超时兜底）；浮窗显示的是上屏用的格式化文本。
            _previewText = text;
            if (utterance.Phase == Phase.Recording && !string.IsNullOrWhiteSpace(text)) utterance.Metrics.FirstPreviewAt ??= _now();
            PreviewUpdate?.Invoke(OutputFormatter.FormatForOutput(_previewText, _vocabulary));
        };
        // 流式校对中间预览只刷新 HUD，不覆盖完整 ASR 原文兜底。
        session.OnCorrectionPartial = text =>
        {
            if (!IsCurrent()) return;
            PreviewUpdate?.Invoke(OutputFormatter.FormatForOutput(text, _vocabulary));
        };
        session.OnFinal = text =>
        {
            if (!IsCurrent()) return;
            if (utterance.Intent.UsesAssistant)
            {
                BeginAssistPhase(utterance, text);
            }
            else
            {
                Finish(new Outcome.Text(text));
            }
        };
        session.OnWarning = message =>
        {
            if (!IsCurrent()) return;
            AppLog.Warn("controller", "识别预览告警");
            PreviewWarning?.Invoke(message);
        };
        session.OnError = message =>
        {
            // 具体识别异常已由会话在产生错误的位置记录；控制器只负责把错误转换为统一的收尾状态。
            if (IsCurrent()) Finish(new Outcome.Failed(message));
        };
        session.OnSessionCapped = () =>
        {
            if (IsCurrent()) HandleSessionCapped();
        };
        session.OnCorrectionStarted = () =>
        {
            if (!IsCurrent()) return;
            utterance.Correcting = true;
            CorrectionStarted?.Invoke();
        };
        session.OnEngineWait = waiting =>
        {
            if (IsCurrent()) EngineWait?.Invoke(waiting);
        };

        _audio.OnChunk = data =>
        {
            var chunkAt = _now();
            _post(() =>
            {
                if (!IsCurrent()) return;
                if (data.Length > 0)
                {
                    if (utterance.Metrics.FirstBufferAt is null)
                    {
                        utterance.Metrics.FirstBufferAt = chunkAt;
                        AnnounceReadyIfPossible(utterance);
                    }
                    utterance.LastAudioProgressAt = chunkAt;
                    utterance.DeliveredSamples += data.Length / 4;
                }
                session.SendAudio(data);
            });
        };
        _audio.OnTailChunk = data => _post(() =>
        {
            if (!IsCurrent()) return;
            session.StopPreviews();
            utterance.DisposeCaptureTimers();
            if (data.Length > 0)
            {
                utterance.DeliveredSamples += data.Length / 4;
                session.SendAudio(data);
            }
            var announced = utterance.Phase == Phase.TailCapturing;
            utterance.TailTimer?.Dispose();
            CancelSilenceProbes(); // 录音已结束，不再需要"没采到声音"的提示
            // 设备变化 / 达到会话上限时没有"松手"，以尾音到达的时刻作为收音结束点。
            var tailAt = _now();
            utterance.Metrics.ReleasedAt ??= tailAt;
            // 尾包汇齐后复核实际样本数：慢开麦或无首帧时含补录仍不足 300ms（4,800 样本），不发起终稿识别或剪贴板预取。
            if (_watchdogs.MinFinalizeSamples > 0 && utterance.DeliveredSamples < _watchdogs.MinFinalizeSamples)
            {
                AppLog.Info("controller", $"尾包汇齐后实际样本不足（{utterance.DeliveredSamples} < {_watchdogs.MinFinalizeSamples}），跳过终稿识别");
                _audio.ReleaseWarmSession();
                var longPress = Stopwatch.GetElapsedTime(utterance.Metrics.PressedAt, utterance.Metrics.ReleasedAt.Value) >= MinimumRecordingDuration;
                Finish(longPress ? new Outcome.NotReady() : new Outcome.Discarded());
                return;
            }
            utterance.Phase = Phase.Recognizing;
            utterance.Metrics.FinalizeCalledAt = tailAt;
            // 松手之后到结果上屏之前，Esc 仍可取消。收尾时由 Finish 统一关闭这个窗口。
            _hotkey.AcceptsCancelWhenInactive = true;
            // 识别（以及可能的纠错）本来就要等一会儿：趁这段时间在后台把用户的剪贴板备份好。
            _text.PrepareForInsert();
            // 看门狗按音频时长缩放：长听写在慢机器上的整段重跑要远超 30 秒（见 FinalizeWatchdogTimeout）。
            // 终稿回调可能同步完成，不能在它之后再覆盖最终状态。
            if (!announced) StateChanged?.Invoke(AppStateInfo.Recognizing);
            if (!IsCurrent()) return;
            session.FinalizeStream(FinalizeWatchdogTimeout(utterance.Session.Timings.ReceivedSamples
                / (double)AppConstants.TargetSampleRate));
        });

        _active = utterance;
        NotifyBusyIfChanged();
        _previewText = "";
        _recordingPeakLevel = 0;
        // 切换模式下录音阶段没有"按住的主键"，Esc 必须在整个听写期间都能取消（含麦克风仍在打开时）。
        _hotkey.AcceptsCancelWhenInactive = true;
        // 先进入 Recording 再打开麦克风：HUD 立即出现（"麦克风启动中"），不再等设备打开。
        StateChanged?.Invoke(AppStateInfo.Recording);
        if (!IsCurrent()) return;
        if (_watchdogs.StartTimeout > TimeSpan.Zero)
        {
            utterance.StartTimeoutTimer = _schedule(_watchdogs.StartTimeout, () => OnCaptureStartTimeout(utterance));
        }

        _audio.BeginStart(AudioInputPolicy.FromConfigValue(_config.Audio.InputDevice),
            result => _post(() => OnAudioStartCompleted(utterance, result)));
    }

    /// <summary>麦克风启动完成（UI 线程）。</summary>
    private void OnAudioStartCompleted(Utterance utterance, AudioStartResult result)
    {
        // 启动期间本次听写已经结束（松键、Esc、组合手势、Stop、启动超时）：收尾时已撤销启动，结果作废。
        if (!ReferenceEquals(_active, utterance) || utterance.Phase != Phase.Starting) return;
        utterance.StartTimeoutTimer?.Dispose();
        utterance.StartTimeoutTimer = null;

        switch (result)
        {
            case AudioStartResult.Started started:
                var metrics = utterance.Metrics;
                metrics.CaptureStartedAt = _now();
                metrics.AudioStart = started.Timings;
                if (_audio.ActiveDevice is { } device)
                {
                    metrics.InputTransport = device.Transport;
                    metrics.InputSwitchedByAuto = device.SwitchedByAuto;
                }
                utterance.Phase = Phase.Recording;
                ScheduleSilenceProbes();
                StartRecordingWatchdogs(utterance);
                // 第一段音频可能先于本回调到达（两者从不同线程投递到 UI 线程）。
                AnnounceReadyIfPossible(utterance);
                break;

            case AudioStartResult.Failed failed:
                AppLog.Error("controller", "启动录音失败", failed.Error);
                Finish(new Outcome.StartFailed(failed.Error.IsAccessDenied));
                break;

            default:
                // 没有人撤销却收到"已取消"：不能让 HUD 停在"麦克风启动中"，按启动失败收尾。
                AppLog.Error("controller", "录音启动被意外撤销");
                Finish(new Outcome.StartFailed(AccessDenied: false));
                break;
        }
    }

    private void AnnounceReadyIfPossible(Utterance utterance)
    {
        if (utterance.ReadyAnnounced || utterance.Phase != Phase.Recording || utterance.Metrics.FirstBufferAt is null) return;
        utterance.ReadyAnnounced = true;
        MicrophoneReady?.Invoke();
    }

    /// <summary>HUD 把"麦克风启动中"/"录音中"真正画到屏幕上的时刻，只用于耗时日志。</summary>
    public void NoteHudPainted(bool ready, long timestamp)
    {
        if (_active is not { } utterance) return;
        utterance.Metrics.HudShownAt ??= timestamp;
        if (ready) utterance.Metrics.HudReadyAt ??= timestamp;
    }

    /// <summary>
    /// 录音开始后若迟迟采不到声音，主动提示检查输入设备。麦克风被静音、系统选中了错误的输入设备、
    /// 蓝牙耳机走了错误的输入端——这几种情况下用户会对着一个什么都没录到的会话一直说，直到松手
    /// 才发现结果是空的。这段录音时间是白花的，而信号（电平一直为 0）在第一秒就已经有了。
    /// </summary>
    private void ScheduleSilenceProbes()
    {
        CancelSilenceProbes();
        foreach (var delay in SilenceProbeDelays)
        {
            var seconds = delay.TotalSeconds;
            _silenceProbes.Add(_schedule(delay, () =>
            {
                if (!IsRecording || _recordingPeakLevel >= AppConstants.SilenceRmsThreshold) return;
                AppLog.Warn("audio", $"录音已进行 {seconds:F1}s 仍未检测到声音");
                PreviewWarning?.Invoke(L10n.T("没有检测到声音，请检查麦克风与输入设备"));
            }));
        }
    }

    private void CancelSilenceProbes()
    {
        foreach (var probe in _silenceProbes) probe.Dispose();
        _silenceProbes.Clear();
    }

    private void OnCaptureStartTimeout(Utterance utterance)
    {
        if (!ReferenceEquals(_active, utterance) || utterance.Phase != Phase.Starting) return;
        AppLog.Error("controller", "麦克风启动超时，已撤销本次启动");
        _audio.StopWithoutResult();
        _audio.ReleaseWarmSession();
        Finish(new Outcome.StartFailed(AccessDenied: false));
    }

    private void StartRecordingWatchdogs(Utterance utterance)
    {
        if (_watchdogs.MaxRecordingDuration > TimeSpan.Zero)
        {
            utterance.MaxDurationTimer = _schedule(_watchdogs.MaxRecordingDuration, () => OnMaxRecordingDurationTimeout(utterance));
        }
        var initialCheck = utterance.Metrics.FirstBufferAt is null && _watchdogs.FirstAudioTimeout > TimeSpan.Zero
            ? _watchdogs.FirstAudioTimeout
            : _watchdogs.StallTimeout;
        if (initialCheck > TimeSpan.Zero)
        {
            utterance.AudioProgressTimer = _schedule(initialCheck, () => OnAudioProgressCheck(utterance));
        }
    }

    private void OnAudioProgressCheck(Utterance utterance)
    {
        if (!ReferenceEquals(_active, utterance) || utterance.Phase != Phase.Recording) return;
        utterance.AudioProgressTimer?.Dispose();
        utterance.AudioProgressTimer = null;

        if (utterance.Metrics.FirstBufferAt is null)
        {
            AppLog.Warn("audio", "麦克风启动后迟迟未收到音频数据，已停止本次录音");
            _audio.StopWithoutResult();
            _audio.ReleaseWarmSession();
            Finish(new Outcome.Failed(L10n.T("未采集到麦克风音频，请检查输入设备")));
            return;
        }

        if (_watchdogs.StallTimeout <= TimeSpan.Zero) return;
        var last = utterance.LastAudioProgressAt ?? utterance.Metrics.FirstBufferAt.Value;
        var idle = Stopwatch.GetElapsedTime(last, _now());
        if (idle < _watchdogs.StallTimeout)
        {
            var remaining = _watchdogs.StallTimeout - idle;
            if (remaining < TimeSpan.FromMilliseconds(50)) remaining = TimeSpan.FromMilliseconds(50);
            utterance.AudioProgressTimer = _schedule(remaining, () => OnAudioProgressCheck(utterance));
            return;
        }

        HandleAudioStreamStalled(utterance);
    }

    private void HandleAudioStreamStalled(Utterance utterance)
    {
        AppLog.Warn("audio", $"麦克风音频流长时间无新数据，已结束本次录音 samples={utterance.DeliveredSamples}");
        if (utterance.DeliveredSamples == 0)
        {
            _audio.StopWithoutResult();
            _audio.ReleaseWarmSession();
            Finish(new Outcome.Failed(L10n.T("未采集到麦克风音频，请检查输入设备")));
            return;
        }
        if (utterance.Intent.UsesAssistant)
        {
            // 残缺的改写/回复/生成口令绝不能自动替换选区或触发云端请求。
            _audio.StopWithoutResult();
            _audio.ReleaseWarmSession();
            Finish(new Outcome.Failed(L10n.T("麦克风音频中断，原文未修改")));
            return;
        }
        if (_watchdogs.MinFinalizeSamples > 0 && utterance.DeliveredSamples < _watchdogs.MinFinalizeSamples)
        {
            _audio.StopWithoutResult();
            _audio.ReleaseWarmSession();
            Finish(new Outcome.Failed(L10n.T("麦克风音频中断，已结束本次录音")));
            return;
        }
        PreviewWarning?.Invoke(L10n.T("麦克风音频中断，已结束本次录音"));
        // 断流意味着当前采集流可能已损坏：先标记结束，再释放热保持流，避免下一次听写复用坏流。
        _audio.Stop();
        _audio.ReleaseWarmSession();
    }

    private void OnMaxRecordingDurationTimeout(Utterance utterance)
    {
        if (!ReferenceEquals(_active, utterance) || utterance.Phase != Phase.Recording) return;
        if (utterance.Metrics.FirstBufferAt is null || utterance.DeliveredSamples == 0)
        {
            AppLog.Warn("audio", "录音达到时钟上限但未收到有效音频，已结束本次录音");
            _audio.StopWithoutResult();
            _audio.ReleaseWarmSession();
            Finish(new Outcome.Failed(L10n.T("未采集到麦克风音频，请检查输入设备")));
            return;
        }
        AppLog.Warn("audio", "录音达到单调时钟兜底上限，主动结束本次听写");
        HandleSessionCapped();
    }

    // ─── 改写与回复 / 生成 LLM 阶段 ───────────────────────────────

    // 流式预览传递全量快照。首段立即可见，后续每帧只对最新文本排版一次。
    private void ShowAssistPreview(Utterance utterance, string text)
    {
        utterance.PendingPreview = text;
        if (utterance.PreviewTimer is not null) return;
        var delay = utterance.LastPreviewAt is { } last
            ? TimeSpan.FromMilliseconds(40) - Stopwatch.GetElapsedTime(last, _now())
            : TimeSpan.Zero;
        if (delay <= TimeSpan.Zero) FlushAssistPreview(utterance);
        else utterance.PreviewTimer = _schedule(delay, () => FlushAssistPreview(utterance));
    }

    private void FlushAssistPreview(Utterance utterance)
    {
        utterance.PreviewTimer?.Dispose();
        utterance.PreviewTimer = null;
        if (!ReferenceEquals(_active, utterance) || !utterance.IsAssisting || utterance.PendingPreview is not { } text) return;
        utterance.PendingPreview = null;
        utterance.LastPreviewAt = _now();
        PreviewUpdate?.Invoke(text);
    }

    private void BeginAssistPhase(Utterance utterance, string rawInstruction)
    {
        var instruction = _vocabulary.Apply((rawInstruction ?? "").Trim()).Trim();
        if (string.IsNullOrEmpty(instruction))
        {
            // 口令为空时绝不调用 LLM，也绝不覆写原选区。
            Finish(new Outcome.Text(""));
            return;
        }
        if (_assistant is not { } assistant)
        {
            Finish(new Outcome.AssistFailed(AssistFailureReason.Auth));
            return;
        }

        var mode = utterance.Intent is SessionIntent.Selection ? AssistTask.Selection : AssistTask.Generate;
        utterance.IsAssisting = true;
        utterance.Metrics.Timings.LlmStartedAt = _now();
        utterance.Metrics.AssistSource = assistant.SourceTag;
        var cts = new CancellationTokenSource();
        utterance.AssistCts = cts;
        _hotkey.AcceptsCancelWhenInactive = true;
        AssistStarted?.Invoke(mode);

        var selectedText = utterance.Intent is SessionIntent.Selection rw ? rw.Context.Text : null;
        var editability = utterance.Intent is SessionIntent.Selection rwEdit ? rwEdit.Context.Editability : EditabilityConfidence.Editable;
        // 指令识别阶段已走完本地 ASR 热词偏置与 VocabularyReplacer 别名替换；
        // 不再向改写与回复/生成 LLM 附带个人听写词库 <glossary>，避免干扰输出或外发无关个人词条。
        IReadOnlyList<string> glossary = Array.Empty<string>();
        var scene = utterance.Scene;
        Action<AssistMode>? onModeResolved = _config.Assist.Llm.Stream && mode == AssistTask.Selection
            ? resolvedMode => _post(() =>
            {
                if (ReferenceEquals(_active, utterance) && utterance.IsAssisting)
                {
                    utterance.Metrics.AssistModeAt ??= _now();
                    AssistModeResolved?.Invoke(resolvedMode);
                }
            })
            : null;
        string? latestStreamDelta = null;
        int deltaPostScheduled = 0;
        Action? drainStreamDelta = null;
        drainStreamDelta = () =>
        {
            var latest = Interlocked.Exchange(ref latestStreamDelta, null);
            Interlocked.Exchange(ref deltaPostScheduled, 0);
            if (latest is not null && ReferenceEquals(_active, utterance) && utterance.IsAssisting)
            {
                if (!string.IsNullOrWhiteSpace(latest)) utterance.Metrics.AssistTextAt ??= _now();
                ShowAssistPreview(utterance, latest);
            }
            // 双重检查：避免在读取最新快照与清除调度标记之间的极窄窗口丢失最后一片增量。
            if (Volatile.Read(ref latestStreamDelta) is not null
                && ReferenceEquals(_active, utterance)
                && utterance.IsAssisting
                && Interlocked.Exchange(ref deltaPostScheduled, 1) == 0)
            {
                _post(drainStreamDelta!);
            }
        };
        Action<string>? onDelta = _config.Assist.Llm.Stream
            ? delta =>
            {
                Volatile.Write(ref latestStreamDelta, delta);
                if (Interlocked.Exchange(ref deltaPostScheduled, 1) == 0)
                {
                    _post(drainStreamDelta);
                }
            }
            : null;

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            AssistOutcome outcome;
            try
            {
                outcome = mode == AssistTask.Selection
                    ? await assistant.AssistAsync(selectedText!, instruction, glossary, scene, editability, onModeResolved, onDelta, token).ConfigureAwait(false)
                    : await assistant.GenerateAsync(instruction, glossary, scene, onDelta, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                outcome = AssistOutcome.Fail(AssistFailureReason.Cancelled);
            }
            catch (Exception ex)
            {
                AppLog.Warn("controller", $"改写与回复执行未捕获异常: {ex.GetType().Name}");
                outcome = AssistOutcome.Fail(AssistFailureReason.Network);
            }
            finally
            {
                cts.Dispose();
            }

            var completedAt = _now();
            _post(() =>
            {
                if (!ReferenceEquals(_active, utterance)) return;
                if (outcome.Succeeded) FlushAssistPreview(utterance);
                utterance.IsAssisting = false;
                utterance.Metrics.Timings.LlmCompletedAt = completedAt;
                utterance.Metrics.Timings.LlmRetriedWithoutThinking = outcome.RetriedWithoutThinking;
                if (outcome.Succeeded && !string.IsNullOrEmpty(outcome.Text))
                {
                    Finish(new Outcome.AssistSucceeded(outcome.Text, mode, outcome.Mode, outcome.IsTruncated, instruction));
                }
                else if (outcome.FailureReason == AssistFailureReason.Cancelled)
                {
                    Finish(new Outcome.Cancelled());
                }
                else
                {
                    Finish(new Outcome.AssistFailed(outcome.FailureReason));
                }
            });
        });
    }

    private static string AssistFailureMessage(AssistFailureReason reason) => reason switch
    {
        AssistFailureReason.Auth => L10n.T("API Key 无效，原文未修改"),
        AssistFailureReason.Timeout => L10n.T("请求超时，原文未修改"),
        AssistFailureReason.Truncated => L10n.T("输出不完整，原文未修改"),
        AssistFailureReason.RateLimited => L10n.T("请求过于频繁，原文未修改"),
        _ => L10n.T("处理失败，原文未修改"),
    };

    // ─── 唯一收尾入口 ─────────────────────────────────────────────

    private void Finish(Outcome outcome)
    {
        if (_active is not { } utterance) return;
        _active = null;
        utterance.TailTimer?.Dispose();
        utterance.PreviewTimer?.Dispose();
        utterance.DisposeCaptureTimers();
        utterance.PendingPreview = null;
        if (utterance.AssistCts is { } rwCts)
        {
            utterance.AssistCts = null;
            // 仅在此处取消，Dispose 交由后台任务 finally 执行，避免与 Task.Run 读取 Token 竞态。
            try { rwCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        CancelSilenceProbes();
        _hotkey.AcceptsCancelWhenInactive = false;

        // 必须在 Close() 之前取：这是会话内分阶段打点的唯一读取点。
        var metrics = utterance.Metrics;
        // 只有拿到文本或改写成功才会走到插入；其余收尾不再需要提前备份的剪贴板内容。
        if (outcome is not (Outcome.Text or Outcome.AssistSucceeded)) _text.DiscardPreparedBackup();
        var sessionTimings = utterance.Session.Timings;
        if (utterance.Intent.UsesAssistant)
        {
            // 选区和生成请求由控制器执行，ASR 会话中没有这段耗时。
            sessionTimings.LlmStartedAt = metrics.Timings.LlmStartedAt;
            sessionTimings.LlmCompletedAt = metrics.Timings.LlmCompletedAt;
            sessionTimings.LlmRetriedWithoutThinking = metrics.Timings.LlmRetriedWithoutThinking;
        }
        if (utterance.TailSpeechFrozen)
        {
            // 以松键时刻在采集重采样流上冻结的 100ms 窗口为准，排除分帧器缓冲滞后与松键补录。
            sessionTimings.TailSpeech = utterance.TailSpeechAtRelease;
        }
        if (utterance.HasObservedLevels)
        {
            metrics.PeakLevel = AudioLevelBucketExtensions.Classify(utterance.PeakLevel);
            metrics.NoiseFloor = AudioLevelBucketExtensions.Classify(EstimateNoiseFloor(utterance.ObservedLevels));
        }
        metrics.Timings = sessionTimings;
        var traceDraft = utterance.Session.TraceDraft;
        utterance.Session.Close();
        _sessions.SessionEnded();
        _audio.OnChunk = null;
        _audio.OnTailChunk = null;
        var lastPreview = _previewText; // 清空前留一份：finalize 超时的兜底复制要用（见 Outcome.Failed）
        _previewText = "";
        PreviewUpdate?.Invoke("");

        DictationOutcome result;
        switch (outcome)
        {
            case Outcome.Text text:
                // null = 修饰键仍被按住，插入已推迟；耗时摘要由推迟的流程在最终结局确定后上报。
                if (HandleFinalText(text.Value, utterance.Target, traceDraft, metrics) is not { } inserted) return;
                result = inserted;
                break;
            case Outcome.AssistSucceeded assisted:
                // 改写与回复 / 生成结果跳过 OutputFormatter（保留代码缩进与格式）；去向统一由 ResultDisposition.Decide 裁决。
                var assistContext = utterance.Intent is SessionIntent.Selection rwIntent ? rwIntent.Context : null;
                if (HandleAssistFinalText(assisted, assistContext, utterance.Target, metrics) is not { } rwInserted) return;
                result = rwInserted;
                break;
            case Outcome.AssistFailed rwFailed:
                // 改写与回复失败绝不写入指令原文，绝不修改选区。
                metrics.AssistFailure = rwFailed.Reason;
                StateChanged?.Invoke(AppStateInfo.ErrorWith(AssistFailureMessage(rwFailed.Reason)));
                result = DictationOutcome.AssistFailed;
                break;
            case Outcome.Failed failed:
                if (!utterance.Intent.UsesAssistant)
                {
                    RetainPartial(lastPreview, RecognitionHistory.ResultKind.Partial);
                    // 终稿推理看门狗超时：预览里已经固化了大部分文字，复制到剪贴板兜底，
                    // 不让用户说了很久的话一个字都找不回来。
                    if (metrics.Timings.FinalizeTimedOut && !string.IsNullOrWhiteSpace(lastPreview))
                    {
                        var salvaged = _text.CopyToClipboard(OutputFormatter.FormatForOutput(lastPreview.Trim(), _vocabulary));
                        if (salvaged) failed = new Outcome.Failed(
                            L10n.T("识别超时，已把已识别的部分复制到剪贴板"));
                    }
                }
                StateChanged?.Invoke(AppStateInfo.ErrorWith(failed.Message));
                result = DictationOutcome.Failed;
                break;
            case Outcome.Cancelled:
                if (!utterance.Intent.UsesAssistant)
                {
                    RetainPartial(lastPreview, RecognitionHistory.ResultKind.Cancelled);
                }
                if (_isRunning)
                {
                    AppLog.Info("controller", "用户取消录音");
                    Cancelled?.Invoke();
                }
                result = DictationOutcome.Cancelled;
                break;
            case Outcome.Discarded:
                if (_isRunning) StateChanged?.Invoke(AppStateInfo.Idle);
                result = DictationOutcome.Discarded;
                break;
            case Outcome.GestureDiscarded:
                if (_isRunning) StateChanged?.Invoke(AppStateInfo.Idle);
                result = DictationOutcome.GestureCancelled;
                break;
            case Outcome.NotReady:
                if (_isRunning)
                {
                    StateChanged?.Invoke(AppStateInfo.Idle);
                    ReleasedBeforeReady?.Invoke();
                }
                result = DictationOutcome.NotReady;
                break;
            case Outcome.StartFailed startFailed:
                StateChanged?.Invoke(AppStateInfo.ErrorWith(startFailed.AccessDenied
                    ? L10n.T("麦克风权限被拒绝，请在 Windows 设置中允许应用访问麦克风")
                    : L10n.T("开始录音失败")));
                result = DictationOutcome.StartFailed;
                break;
            default: // Shutdown：Stop() 不是一次完整听写，不上报。
                NotifyBusyIfChanged();
                return;
        }

        CompleteMetrics(metrics, result);
        NotifyBusyIfChanged();
    }

    private void RetainPartial(string text, RecognitionHistory.ResultKind kind)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            var formatted = OutputFormatter.FormatForOutput(text.Trim(), _vocabulary);
            PartialTextReady?.Invoke(formatted, kind);
            HistoryEntryReady?.Invoke(formatted, RecognitionHistory.ResultSource.Dictate, kind);
        }
    }

    internal static float EstimateNoiseFloor(IReadOnlyList<float> levels)
    {
        if (levels.Count == 0) return 0f;
        var sorted = new float[levels.Count];
        for (int i = 0; i < levels.Count; i++) sorted[i] = levels[i];
        Array.Sort(sorted);
        int index = Math.Clamp((int)((sorted.Length - 1) * 0.15), 0, sorted.Length - 1);
        return sorted[index];
    }

    private void CompleteMetrics(DictationMetrics metrics, DictationOutcome result)
    {
        metrics.Outcome = result;
        metrics.DoneAt = _now();
        MetricsReported?.Invoke(metrics);
    }

    /// <summary>插入最终文本并更新状态，返回本次听写的结局；返回 null 表示插入推迟了（见 <see cref="PendingInsert"/>）。
    /// 调用方（<see cref="Finish"/>）负责在调用前完成会话拆解。</summary>
    private DictationOutcome? HandleFinalText(string text, ForegroundTarget target, CorrectionTraceDraft? traceDraft, DictationMetrics metrics)
    {
        var trimmed = (text ?? "").Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            // 识别链路跑通了但一个字都没有：几乎总是"没说话/麦克风静音/选错输入设备"。
            // 必须给一个可见反馈，否则 HUD 静默消失，与"插进去了但没看见"无法区分。
            AppLog.Info("controller", "识别结果为空，未插入任何文本");
            _text.DiscardPreparedBackup();
            // 先回 Idle 再通知：协调器在 Idle 分支会收起 HUD，"没有识别到内容"的提示要在其后浮出。
            StateChanged?.Invoke(AppStateInfo.Idle);
            EmptyRecognition?.Invoke();
            return DictationOutcome.Empty;
        }

        if (!_isRunning) return DictationOutcome.Discarded;

        // 上屏用的最终文本：位于识别契约之后的确定性格式化，与是否启用 LLM 无关。
        // 插入、复制兜底、重试、RecognizedText、FinalTextReady 一律用它；LLM 校对输入不经过 OutputFormatter 空格格式化（仍按会话管线应用确定性词汇替换）。
        var output = OutputFormatter.FormatForOutput(trimmed, _vocabulary);
        EmitTraceRecordIfEnabled(traceDraft, output, metrics);
        FinalTextReady?.Invoke(output);
        StateChanged?.Invoke(AppStateInfo.Inserting);
        return TryInsertFinalText(new PendingInsert(output, target, metrics, _now(), Attempt: 0));
    }

    private DictationOutcome? HandleAssistFinalText(
        Outcome.AssistSucceeded assisted,
        SelectionContext? assistContext,
        ForegroundTarget target,
        DictationMetrics metrics)
    {
        if (!_isRunning) return DictationOutcome.Discarded;
        var finalText = assisted.Value;
        FinalTextReady?.Invoke(finalText);

        if (assisted.Mode == AssistTask.Selection && assistContext is not null)
        {
            var plan = ResultDisposition.DecideForCommit(
                assistContext.Editability, assisted.ParsedMode, assisted.Instruction, assisted.IsTruncated,
                assistContext.Text, finalText);

            metrics.AssistMode = assisted.ParsedMode switch
            {
                AssistMode.Rewrite => AssistModeTag.Rewrite,
                AssistMode.Reply => AssistModeTag.Reply,
                _ => AssistModeTag.Missing,
            };
            metrics.AssistDisposition = plan.Destination;
            metrics.AssistDispositionBy = plan.DecisionReason;

            if (plan.Destination == ResultDestination.ResultCard)
            {
                var historySource = plan.EffectiveModeForHistory == AssistMode.Reply
                    ? RecognitionHistory.ResultSource.Reply
                    : RecognitionHistory.ResultSource.Rewrite;
                var copied = _text.CopyTemporarilyToClipboard(finalText, TextInsertionService.ReadOnlyClipboardRestoreDelay, deferRestoreUntilDismiss: true);
                HistoryEntryReady?.Invoke(finalText, historySource, RecognitionHistory.ResultKind.ResultCard);
                StateChanged?.Invoke(AppStateInfo.Idle);
                var telemetry = new ResultCardTelemetry(
                    metrics.SessionId,
                    _now(),
                    metrics.AssistMode.Value,
                    assistContext.Editability,
                    assisted.IsTruncated);
                ResultCardReady?.Invoke(new ResultCardPresentation(finalText, plan, telemetry, copied));
                return DictationOutcome.ResultCard;
            }

            var insertionText = LlmAssistant.RestoreSelectionEnvelope(finalText, assistContext.Text);
            StateChanged?.Invoke(AppStateInfo.Inserting);
            return TryInsertFinalText(new PendingInsert(
                insertionText,
                target,
                metrics,
                _now(),
                Attempt: 0,
                RewriteSelection: assistContext,
                HistorySource: RecognitionHistory.ResultSource.Rewrite,
                HistoryText: finalText));
        }

        // 无选区生成（Generate）
        metrics.AssistDisposition = ResultDestination.InsertAtCursor;
        StateChanged?.Invoke(AppStateInfo.Inserting);
        return TryInsertFinalText(new PendingInsert(
            finalText,
            target,
            metrics,
            _now(),
            Attempt: 0,
            HistorySource: RecognitionHistory.ResultSource.Generate,
            HistoryText: finalText));
    }

    /// <summary>拼装并异步投递独立本机诊断记录；关闭时直接返回、零开销。</summary>
    private void EmitTraceRecordIfEnabled(CorrectionTraceDraft? draft, string finalText, DictationMetrics metrics)
    {
        if (!_config.Llm.TraceLog || _traceLogger is not { } logger || draft is null) return;
        if (metrics.Timings.LlmResult is not { } llmResult || llmResult == AsrSessionTimings.LlmOutcome.Off) return;

        var timings = metrics.Timings;
        int asrMs = timings.FinalizeStartedAt is { } asrStart && timings.AsrCompletedAt is { } asrEnd && asrEnd >= asrStart
            ? (int)Stopwatch.GetElapsedTime(asrStart, asrEnd).TotalMilliseconds : 0;
        int llmMs = timings.LlmStartedAt is { } llmStart && timings.LlmCompletedAt is { } llmEnd && llmEnd >= llmStart
            ? (int)Stopwatch.GetElapsedTime(llmStart, llmEnd).TotalMilliseconds : 0;
        double decodeMs = Math.Round(Stopwatch.GetElapsedTime(0, timings.DecodeTicks).TotalMilliseconds, 1);
        double audioSec = Math.Round(timings.ReceivedSamples / 16000.0, 1);

        string resultStr = llmResult switch
        {
            AsrSessionTimings.LlmOutcome.Corrected => "corrected",
            AsrSessionTimings.LlmOutcome.FellBack => "fell_back",
            AsrSessionTimings.LlmOutcome.Skipped => "skipped",
            _ => "off",
        };
        string? thinkingParam = llmResult == AsrSessionTimings.LlmOutcome.Skipped
            ? null
            : draft.ThinkingParameter switch
            {
                LlmCorrector.ThinkingParameterUsage.Sent => "sent",
                LlmCorrector.ThinkingParameterUsage.OmittedByCache => "omitted_by_cache",
                LlmCorrector.ThinkingParameterUsage.RejectedThenOmitted => "rejected_then_omitted",
                _ => null,
            };

        var items = new List<CorrectionTraceRecord.HintItem>(draft.ActiveHints.Count);
        foreach (var h in draft.ActiveHints)
        {
            items.Add(new CorrectionTraceRecord.HintItem
            {
                Surface = h.Surface,
                Alternatives = h.Alternatives,
                BestMargin = Math.Round(h.BestMargin, 2),
            });
        }

        var record = new CorrectionTraceRecord
        {
            Ts = CorrectionTraceLogger.Iso8601Timestamp(),
            SessionId = metrics.SessionId.ToString("x4", System.Globalization.CultureInfo.InvariantCulture),
            AppVersion = AppConstants.Version,
            AudioSec = audioSec,
            Asr = new CorrectionTraceRecord.AsrSection
            {
                LanguageSetting = _config.Asr.LanguageValue.ToYamlValue(),
                DecodeMode = timings.DecodeMode == Asr.Hotword.DecodeStats.DecodeMode.Beam ? "beam" : "greedy",
                VocabHits = timings.HotwordHits,
                AsrMs = asrMs,
                DecodeMs = decodeMs,
                RawText = draft.AsrRawText,
                ReplacedText = draft.AsrReplacedText,
            },
            Hints = new CorrectionTraceRecord.HintsSection
            {
                MarginThreshold = draft.MarginThreshold,
                RawCount = draft.RawHintsCount,
                ActiveCount = draft.ActiveHints.Count,
                DroppedByVocab = draft.DroppedByVocab,
                Items = items,
            },
            Llm = new CorrectionTraceRecord.LlmSection
            {
                Model = _config.Llm.Model,
                Temperature = _config.Llm.Temperature,
                GlossaryCount = draft.GlossaryCount,
                HintsSent = draft.ActiveHints.Count > 0,
                Result = resultStr,
                FallbackReason = llmResult == AsrSessionTimings.LlmOutcome.FellBack ? draft.FallbackReason : null,
                ThinkingParam = thinkingParam,
                LlmMs = llmMs,
                PromptTokens = draft.TokenUsage?.PromptTokens,
                CompletionTokens = draft.TokenUsage?.CompletionTokens,
                CachedTokens = draft.TokenUsage?.CachedTokens,
                OutputText = llmResult == AsrSessionTimings.LlmOutcome.Corrected ? draft.LlmOutputText : null,
                FinalText = finalText,
            },
        };
        _ = Task.Run(() => logger.Append(record));
    }

    /// <summary>一次插入尝试。剪贴板备份未就绪或修饰键仍被按住时，可登记 <see cref="_pendingInsert"/> 并返回 null。</summary>
    private DictationOutcome? TryInsertFinalText(PendingInsert attempt)
    {
        var (trimmed, target, metrics) = (attempt.Text, attempt.Target, attempt.Metrics);
        var insertStartedAt = _now();
        var result = attempt.RewriteSelection is { } selection
            ? _text.ReplaceSelection(trimmed, target, () =>
            {
                var started = _now();
                metrics.Verification = _selectionCapture?.VerifySelection(selection) ?? SelectionVerification.Unknown;
                metrics.VerificationTicks = (metrics.VerificationTicks ?? 0) + (_now() - started);
                return _selectionCapture is not null && metrics.Verification != SelectionVerification.Changed;
            })
            : _text.Insert(trimmed, target);
        metrics.InsertTicks = (metrics.InsertTicks ?? 0) + (_now() - insertStartedAt);

        if (result == TextInsertionResult.BackupPending && attempt.BackupAttempt < BackupMaxRetries
            && (attempt.BackupWaitStartedAt is not { } backupStart
                || Stopwatch.GetElapsedTime(backupStart, _now()) < BackupPollInterval * BackupMaxRetries))
        {
            _pendingInsert = attempt with
            {
                BackupAttempt = attempt.BackupAttempt + 1,
                BackupWaitStartedAt = attempt.BackupWaitStartedAt ?? insertStartedAt,
                WaitingForBackup = true,
            };
            _hotkey.AcceptsCancelWhenInactive = true;
            _pendingInsertTimer = _schedule(BackupPollInterval, RetryPendingInsert);
            return null;
        }
        if (result == TextInsertionResult.ModifiersHeld && attempt.Attempt < ModifierReleaseMaxRetries
            && (attempt.ModifierWaitStartedAt is not { } modifierStart
                || Stopwatch.GetElapsedTime(modifierStart, _now()) < ModifierReleasePollInterval * ModifierReleaseMaxRetries))
        {
            _pendingInsert = attempt with { Attempt = attempt.Attempt + 1, WaitingForBackup = false,
                ModifierWaitStartedAt = attempt.ModifierWaitStartedAt ?? insertStartedAt };
            _hotkey.AcceptsCancelWhenInactive = true;
            _pendingInsertTimer = _schedule(ModifierReleasePollInterval, RetryPendingInsert);
            return null;
        }
        if (_active is null && !IsCapturingSelection)
        {
            _hotkey.AcceptsCancelWhenInactive = false;
        }
        var finishedAt = _now();
        // 两种等待分开记：备份等待从第一次返回 BackupPending 算起，其余（修饰键）才是 mod_wait。
        metrics.BackupWaitTicks = attempt.BackupWaitStartedAt is { } backupSince
            ? Math.Max(0, (attempt.ModifierWaitStartedAt ?? finishedAt) - backupSince) : 0;
        metrics.ModifierWaitTicks = attempt.ModifierWaitStartedAt is { } modifierSince ? finishedAt - modifierSince : 0;

        var historyText = attempt.HistoryText ?? trimmed;
        switch (result)
        {
            case TextInsertionResult.BackupPending:
                // 备份始终读不出来：不碰剪贴板（用户原内容还在），结果仍可从托盘菜单找回。
                _text.DiscardPreparedBackup();
                HistoryEntryReady?.Invoke(historyText, attempt.HistorySource, RecognitionHistory.ResultKind.CopiedFallback);
                AppLog.Error("controller", "剪贴板备份等待超时，未自动粘贴");
                StateChanged?.Invoke(AppStateInfo.ErrorWith(L10n.T("读取剪贴板超时，未自动粘贴。可在托盘菜单中复制上一次识别结果。")));
                return DictationOutcome.InsertFailed;

            case TextInsertionResult.Inserted:
                HistoryEntryReady?.Invoke(historyText, attempt.HistorySource, RecognitionHistory.ResultKind.Final);
                RecognizedText?.Invoke(trimmed);
                if (metrics.Timings.LlmResult == AsrSessionTimings.LlmOutcome.FellBack)
                {
                    InsertedWithCorrectionFallbackReason?.Invoke(metrics.Timings.LlmFallback);
                    InsertedWithCorrectionFallback?.Invoke();
                }
                StateChanged?.Invoke(AppStateInfo.Idle);
                return DictationOutcome.Inserted;

            case TextInsertionResult.SelectionChanged:
                _text.DiscardPreparedBackup();
                HistoryEntryReady?.Invoke(historyText, attempt.HistorySource, RecognitionHistory.ResultKind.CopiedFallback);
                StateChanged?.Invoke(AppStateInfo.ErrorWith(_text.CopyToClipboard(historyText)
                    ? L10n.T("选区已变化，结果已复制到剪贴板")
                    : L10n.T("复制失败，可从近期识别历史找回")));
                return DictationOutcome.FocusChanged;

            case TextInsertionResult.FocusChanged:
                // 录音开始到插入之间前台窗口已切换：不写入用户未预期的窗口，只复制到剪贴板。
                HistoryEntryReady?.Invoke(historyText, attempt.HistorySource, RecognitionHistory.ResultKind.CopiedFallback);
                AppLog.Warn("controller", "目标窗口已变化，插入已取消，改为复制到剪贴板");
                StateChanged?.Invoke(AppStateInfo.ErrorWith(_text.CopyToClipboard(historyText)
                    ? L10n.T("目标窗口已切换，结果已复制到剪贴板")
                    : L10n.T("目标窗口已变化，且复制到剪贴板也失败了，请重新听写")));
                return DictationOutcome.FocusChanged;

            case TextInsertionResult.ModifiersHeld:
                HistoryEntryReady?.Invoke(historyText, attempt.HistorySource, RecognitionHistory.ResultKind.CopiedFallback);
                AppLog.Warn("controller", "检测到修饰键被按住，未自动粘贴，改为复制到剪贴板");
                StateChanged?.Invoke(AppStateInfo.ErrorWith(_text.CopyToClipboard(historyText)
                    ? L10n.T("检测到有修饰键按住，未自动粘贴，结果已复制到剪贴板")
                    : L10n.T("检测到有修饰键按住，且复制到剪贴板失败，请重新听写")));
                return DictationOutcome.ModifiersHeld;

            default:
                // 插入失败兜底：把结果写入剪贴板，避免长听写内容彻底丢失。
                HistoryEntryReady?.Invoke(historyText, attempt.HistorySource, RecognitionHistory.ResultKind.CopiedFallback);
                var copied = _text.CopyToClipboard(historyText);
                var elevation = _text.CheckForegroundElevation();
                if (elevation == ForegroundElevation.Elevated)
                {
                    metrics.UipiElevated = true;
                }
                string reason;
                if (!copied)
                {
                    reason = L10n.T("插入失败，且复制到剪贴板也失败了，请重新听写");
                }
                else
                {
                    // UIPI 会阻止向提权窗口 SendInput；无法判定权限时用不确定语气。
                    reason = elevation switch
                    {
                        ForegroundElevation.Elevated => L10n.T("目标窗口以管理员身份运行，Windows 安全机制阻止了输入注入，已复制到剪贴板，可手动粘贴"),
                        ForegroundElevation.Unknown => L10n.T("无法判断目标窗口权限，输入注入未生效，已复制到剪贴板，可手动粘贴"),
                        _ => L10n.T("插入失败，已复制到剪贴板，可手动粘贴"),
                    };
                }
                AppLog.Error("controller", "文本插入失败，已复制到剪贴板");
                StateChanged?.Invoke(AppStateInfo.ErrorWith(reason));
                return DictationOutcome.InsertFailed;
        }
    }

    /// <summary>计时器到点（UI 线程）：再试一次插入。期间用户已经开始新的听写或控制器已停止时不再等。</summary>
    private void RetryPendingInsert()
    {
        if (_pendingInsert is not { } pending) return;
        _pendingInsertTimer?.Dispose();
        _pendingInsertTimer = null;
        _pendingInsert = null;

        if (!_isRunning || _active is not null || IsCapturingSelection)
        {
            // 继续等下去会和新的听写或选区 L2 探测抢状态与剪贴板：改为只复制，结果不丢。
            FinishPendingByClipboard(pending);
            NotifyBusyIfChanged();
            return;
        }
        if (TryInsertFinalText(pending) is { } outcome) CompleteMetrics(pending.Metrics, outcome);
        NotifyBusyIfChanged();
    }

    /// <summary>停止控制器时仍有推迟的插入：把识别结果复制到剪贴板，不让已经说出口的内容凭空消失。</summary>
    private void AbandonPendingInsert()
    {
        if (_pendingInsert is not { } pending) return;
        _pendingInsertTimer?.Dispose();
        _pendingInsertTimer = null;
        _pendingInsert = null;
        if (_active is null && !IsCapturingSelection) _hotkey.AcceptsCancelWhenInactive = false;
        FinishPendingByClipboard(pending);
        NotifyBusyIfChanged();
    }

    private void FinishPendingByClipboard(PendingInsert pending)
    {
        var copyText = pending.HistoryText ?? pending.Text;
        HistoryEntryReady?.Invoke(copyText, pending.HistorySource, RecognitionHistory.ResultKind.CopiedFallback);
        var copied = _text.CopyToClipboard(copyText);
        AppLog.Warn("controller", copied ? "推迟的插入被打断，结果已复制到剪贴板" : "推迟的插入被打断，且复制到剪贴板失败");
        if (pending.WaitingForBackup)
        {
            PreviewWarning?.Invoke(copied
                ? L10n.T("上一段识别结果未能自动粘贴，已复制到剪贴板")
                : L10n.T("上一段识别结果未能自动粘贴，且复制到剪贴板失败"));
            CompleteMetrics(pending.Metrics, DictationOutcome.InsertFailed);
            return;
        }
        PreviewWarning?.Invoke(copied
            ? L10n.T("检测到有修饰键按住，未自动粘贴，结果已复制到剪贴板")
            : L10n.T("检测到有修饰键按住，且复制到剪贴板失败，请重新听写"));
        CompleteMetrics(pending.Metrics, DictationOutcome.ModifiersHeld);
    }
}
