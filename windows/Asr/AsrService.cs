using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Asr.Hotword;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Support;

namespace VoiceTyper.Asr;

internal enum AsrState
{
    Unloaded,
    Loading,
    Ready,
    /// <summary>
    /// 空闲超时后的有意卸载：与 <see cref="Unloaded"/>（尚未加载/加载失败前）区分，避免状态
    /// 变化被无条件转发时又反向触发自动预加载。语义上仍视为"就绪"——热键监听正常，
    /// 下次 <see cref="AsrService.MakeSession"/> 时按需加载。
    /// </summary>
    SuspendedForIdle,
    ModelMissing,
    Failed,
}

/// <summary>
/// 识别引擎的生命周期门面：定位模型 → 后台加载 → 提供录音会话 → 空闲卸载。
/// C# 直译自 <c>macos/Sources/VoiceTyper/ASR/ASRService.swift</c>。所有公共方法必须在 UI 线程调用；
/// 耗时操作（模型加载、推理）都经由 <see cref="AsrPump"/> 串行执行。
/// </summary>
internal sealed class AsrService : IDictationSessionFactory, IDisposable
{
    public AsrState State { get; private set; } = AsrState.Unloaded;
    public string? FailureMessage { get; private set; }
    /// <summary>最近一次定位到的模型所在目录（可能是下载目录、ModelScope 缓存或手动指定的 <c>model_dir</c>）；
    /// 找不到模型时为 null。设置页据此显示真实路径，而不是一律显示下载目录。</summary>
    public string? ModelDirectory { get; private set; }
    public Action<AsrState>? OnStateChange;
    /// <summary>最近一次词汇编译报告；引擎还没加载过时为 null。在 UI 线程更新，更新后回调
    /// <see cref="OnVocabularyReport"/>（设置页「词汇」的状态列据此刷新）。</summary>
    public HotwordCompileReport? VocabularyReport
    {
        get => _vocabularyReport;
        private set
        {
            _vocabularyReport = value;
            OnVocabularyReport?.Invoke(value);
        }
    }
    public Action<HotwordCompileReport?>? OnVocabularyReport;
    private HotwordCompileReport? _vocabularyReport;

    private readonly AsrPump _pump;
    private readonly Func<string, ModelBundle?> _locate;
    private readonly Func<ModelBundle, AsrLanguage, int, IAsrEngine> _build;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    /// <summary>
    /// 引擎引用由 <see cref="_engineLock"/> 保护：<see cref="CurrentEngine"/> 会被
    /// <see cref="LocalAsrSession"/> 从 UI 线程直接读取，而写入发生在 <see cref="AsrPump"/>，
    /// 加锁保证跨线程安全访问。
    /// </summary>
    private readonly object _engineLock = new();
    private IAsrEngine? _engine;
    private AsrConfig _config = new();
    private VocabularyConfig _vocabulary = new();
    /// <summary>只接受最新一次编译的报告：两次更新的报告可能交错回到 UI 线程。只在 UI 线程读写。</summary>
    private int _vocabularyGeneration;
    private IDisposable? _idleTimer;
    private int _loadGeneration;
    /// <summary>当前存活（尚未 Close）的会话数。UI 线程写、pump 线程读，所以用 Volatile/Interlocked。
    /// 大于 0 时不得空闲卸载：会话持有的引擎实例不能在它还在用时被 Dispose。</summary>
    private int _activeSessions;
    private IAsrEngine? _calibratingEngine;
    /// <summary>每次活跃会话抢占后台自校准时递增，用于区分「被会话 Abort 抢占」与真实推理异常。</summary>
    private int _calibrationPreemptGeneration;
    /// <summary>自动校准的预览窗口（采样点）；null 表示尚未校准。只在 UI 线程读写。</summary>
    private int? _calibratedWindowSamples;
    /// <summary>校准结果对应的 (模型文件, 线程数)；二者不变时重载/冷恢复复用结果，不再重测。</summary>
    private string? _calibrationKey;
    /// <summary>校准因「有会话正在用推理线程」而让位时记在这里，SessionEnded 后再跑。
    /// 引擎引用同时保存：重跑前核对它仍是当前引擎，被重载/卸载换掉的就作废。只在 UI 线程读写。</summary>
    private (IAsrEngine Engine, string Key)? _pendingCalibration;
    /// <summary>当前在飞的加载任务（占位在工作开始前发布）。<see cref="PreloadAsync"/>
    /// （EnsureLoaded 语义）在有它时直接共享、绝不追加新加载；只有 <see cref="ReloadAsync"/>
    /// （配置版本变化 / 用户点重载）才会在它非空时记一次 <see cref="_pendingReload"/>。
    /// 这样"重载 → 卸载 → 状态置 Unloaded → 协调器自动 EnsureLoaded"这条链不再自激成无限重载环。
    /// 任务同步完成（如模型缺失）时，清理按身份匹配，不会把已完成的任务留在字段里。</summary>
    private TaskCompletionSource? _inFlightLoad;
    /// <summary>加载进行中又收到一次真正的重载请求：完成后再合并跑一遍，确保最新配置最终生效。</summary>
    private bool _pendingReload;
    private bool _disposed;

    public AsrService()
        : this(ModelLocator.Locate, (bundle, language, threads) => new SenseVoiceEngine(bundle, language, threads),
            UiTimer.Once)
    {
    }

    /// <param name="schedule">一次性延迟回调；返回的句柄 Dispose 即取消。回调须在 UI 线程触发。</param>
    internal AsrService(Func<string, ModelBundle?> locate, Func<ModelBundle, AsrLanguage, int, IAsrEngine> build,
        Func<TimeSpan, Action, IDisposable> schedule, AsrPump? pump = null)
    {
        _locate = locate;
        _build = build;
        _schedule = schedule;
        _pump = pump ?? new AsrPump();
    }

    /// <summary>用户显式配置优先；否则用自校准结果；都没有时取默认 9 秒（对齐 macOS）。每次建会话时现算，
    /// 所以保存 <c>preview_window</c> 后对下一次会话立即生效。</summary>
    private int EffectivePreviewWindowSamples =>
        _config.PreviewWindowSeconds > 0
            ? _config.PreviewWindowSeconds * AppConstants.TargetSampleRate
            : _calibratedWindowSamples ?? PreviewWindowMaxSeconds * AppConstants.TargetSampleRate;

    /// <summary>当前生效的预览窗口（秒），诊断信息用。</summary>
    public int PreviewWindowSecondsInUse => EffectivePreviewWindowSamples / AppConstants.TargetSampleRate;

    /// <summary>最近一次自校准测得的实时率（推理耗时 ÷ 音频时长）；尚未校准为 null。诊断信息用。</summary>
    public double? CalibratedRtf { get; private set; }

    /// <summary>是否有校准因「会话在用推理线程」而推迟。测试用来确定性地等待让位发生（时序敏感）。</summary>
    internal bool HasPendingCalibration => _pendingCalibration is not null;

    /// <summary>一次满窗预览允许占用的推理时间。正常多句口述会在句间停顿时零推理固化，
    /// 兜底上限收窄至 9 秒（对齐 macOS），避免连续不停顿口述时窗口拖得过长导致后半段迟滞。</summary>
    internal const double PreviewBudgetSeconds = 0.3;
    internal const int PreviewWindowMinSeconds = 6;
    internal const int PreviewWindowMaxSeconds = 9;

    /// <summary>按实时率选兜底预览窗口：<c>预算 ÷ RTF</c>，限制在 6–9 秒。测不出（RTF ≤ 0）取上限。</summary>
    internal static int ChoosePreviewWindowSeconds(double rtf) =>
        rtf > 0
            ? Math.Clamp((int)(PreviewBudgetSeconds / rtf + 1e-6), PreviewWindowMinSeconds, PreviewWindowMaxSeconds)
            : PreviewWindowMaxSeconds;

    /// <summary>
    /// 词汇表变化时调用：与语言一样热更新到已加载的引擎，不重新加载模型。引擎未加载时只记下，
    /// <see cref="LoadAsync"/> 完成时补一次。编译在 AsrPump 上执行，报告回到 UI 线程。
    /// </summary>
    public void UpdateVocabulary(VocabularyConfig newVocabulary)
    {
        if (_vocabulary.ContentEquals(newVocabulary)) return;
        _vocabulary = newVocabulary.Clone();
        var snapshot = _vocabulary.Clone();
        var generation = ++_vocabularyGeneration;
        _pump.Post(() =>
        {
            if (CurrentEngine() is not { } engine) return;
            var report = engine.SetVocabulary(snapshot);
            UiDispatcher.Post(() =>
            {
                if (generation == _vocabularyGeneration) VocabularyReport = report;
            });
        });
    }

    /// <summary>配置变化时调用：语言变化直接热更新引擎；模型目录/线程数变化触发重新加载。</summary>
    public void UpdateConfig(AsrConfig newConfig)
    {
        bool languageChanged = _config.LanguageValue != newConfig.LanguageValue;
        bool reloadNeeded = _config.ModelDir != newConfig.ModelDir || _config.Threads != newConfig.Threads;
        _config = newConfig;

        if (languageChanged)
        {
            var lang = newConfig.LanguageValue;
            _pump.Post(() => CurrentEngine()?.SetLanguage(lang));
        }
        if (reloadNeeded)
        {
            // 「启动时不预加载」下引擎不在内存里时，改 model_dir / threads 只需要重新确认文件在不在，
            // 不能借机把 ~500MB 的引擎拉进内存，否则等于绕过了用户的设置。
            if (CurrentEngine() is null && !_config.PreloadOnLaunch) PrepareWithoutLoading();
            else _ = ReloadAsync();
        }
        else
        {
            ScheduleIdleUnloadIfNeeded();
        }
    }

    /// <summary>
    /// EnsureLoaded 语义：确保引擎最终会被加载，但不强制"卸载重来"。已就绪/加载中直接返回；
    /// 有加载在飞则共享它；否则发起一次不带卸载的加载。<b>绝不设置 <see cref="_pendingReload"/></b>——
    /// 这是打断无限重载环的关键。空闲卸载后（<see cref="AsrState.SuspendedForIdle"/>）
    /// 引擎为 null，这里会真正发起加载。
    /// </summary>
    public Task PreloadAsync()
    {
        if (State is AsrState.Loading or AsrState.Ready) return Task.CompletedTask;
        return _inFlightLoad?.Task ?? StartLoad(unloadFirst: false);
    }

    /// <summary>
    /// 只确认模型文件在不在，<b>不</b>构建 ORT session。用于「启动时不预加载」
    /// （<see cref="AsrConfig.PreloadOnLaunch"/> 为 false）：文件就绪时进入
    /// <see cref="AsrState.SuspendedForIdle"/>——这个状态的语义本来就是"就绪，但引擎不在内存里，
    /// 下次 <see cref="MakeSession"/> 时按需加载"，正好是我们想要的启动态：热键监听照常工作、
    /// 托盘显示就绪，却不为一次可能根本不会发生的听写常驻数百 MB 内存。
    /// </summary>
    public void PrepareWithoutLoading()
    {
        if (_inFlightLoad is not null) return;
        // 引擎已经在内存里就别往回降级。
        if (CurrentEngine() is not null) return;
        var bundle = _locate(_config.ModelDir);
        ModelDirectory = bundle?.ModelDir;
        var target = bundle is null ? AsrState.ModelMissing : AsrState.SuspendedForIdle;
        if (State != target) SetState(target);
    }

    /// <summary>真正的重新加载：配置版本变化或用户手动点击。加载在飞时记一次合并重载。</summary>
    public Task ReloadAsync()
    {
        if (_inFlightLoad is { } inFlight)
        {
            _pendingReload = true;
            return inFlight.Task;
        }
        return StartLoad(unloadFirst: true);
    }

    private Task StartLoad(bool unloadFirst)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 先发布占位再启动工作：加载同步完成（模型缺失）或状态回调重入时，都能看到"有加载在飞"。
        _inFlightLoad = tcs;
        _ = RunLoadAsync(unloadFirst, tcs);
        return tcs.Task;
    }

    private async Task RunLoadAsync(bool unloadFirst, TaskCompletionSource tcs)
    {
        try
        {
            try
            {
                if (unloadFirst)
                {
                    await UnloadNowAsync(dueToIdle: false).ConfigureAwait(true);
                }
                await LoadAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // LoadAsync 内部已把失败转成 Failed 状态；这里只兜底卸载阶段等意外异常。
                AppLog.Error("asr", "加载任务异常", ex);
            }
            finally
            {
                // 覆盖异常与正常完成：按身份清除，加载标志不会卡在"永远在飞"。
                if (ReferenceEquals(_inFlightLoad, tcs)) _inFlightLoad = null;
            }

            // 合并重载完成后 tcs 才完成：等待 ReloadAsync 的调用方看到的是最新配置的结果。
            if (_pendingReload)
            {
                _pendingReload = false;
                await StartLoad(unloadFirst: true).ConfigureAwait(true);
            }
        }
        finally
        {
            tcs.TrySetResult();
        }
    }

    /// <summary>引擎当前实例。可从任意线程调用（<see cref="LocalAsrSession"/> 会在 UI 线程上直接
    /// 读取，而写入发生在 <see cref="AsrPump"/>）——引用本身由 <see cref="_engineLock"/> 保护，
    /// 可安全跨线程访问。</summary>
    public IAsrEngine? CurrentEngine()
    {
        lock (_engineLock) return _engine;
    }

    /// <summary>写入引擎引用；只应在 AsrPump 上调用，与推理串行化的约定保持一致。</summary>
    private void SetEngine(IAsrEngine? newEngine)
    {
        lock (_engineLock) _engine = newEngine;
    }

    /// <summary>原子地取走并清空当前引擎引用，供调用方在 AsrPump 上 Dispose。</summary>
    private IAsrEngine? TakeAndClearEngine()
    {
        lock (_engineLock)
        {
            var old = _engine;
            _engine = null;
            return old;
        }
    }

    /// <summary>
    /// 创建一次录音会话。若引擎当前未加载（首次使用、或刚从空闲卸载中恢复），会异步触发
    /// 重新加载并与录音并行——用户通常正在说第一句话，加载耗时对感知延迟几乎不可见。
    /// </summary>
    /// <param name="vocabulary">替换层快照；听写中不会改配置，快照即可。</param>
    public LocalAsrSession MakeSession(LlmCorrector? llmCorrector, VocabularyReplacer? vocabulary = null,
        bool traceEnabled = false, AppSceneCategory scene = AppSceneCategory.General)
    {
        // 先登记会话再发起冷加载。引擎同步就绪时，校准也必须让位给用户的首句。
        CancelIdleTimer();
        Interlocked.Increment(ref _activeSessions);
        // 若后台自校准正在运行，标记抢占代号并立即请求中止，以免阻塞用户首轮预览/终稿。
        Interlocked.Increment(ref _calibrationPreemptGeneration);
        Volatile.Read(ref _calibratingEngine)?.Abort();
        try
        {
            // SuspendedForIdle 下引擎已被 Dispose 且引用置 null，必须真正发起加载，
            // 否则空闲卸载后每一次听写都拿不到引擎。
            if (State is not (AsrState.Ready or AsrState.Loading))
            {
                _ = PreloadAsync();
            }
            return new LocalAsrSession(_pump, CurrentEngine, llmCorrector, EffectivePreviewWindowSamples,
                vocabulary: vocabulary ?? VocabularyReplacer.Empty,
                traceEnabled: traceEnabled,
                scene: scene,
                engineLoadError: () => State switch
                {
                    AsrState.Failed => FailureMessage ?? L10n.T("模型加载失败"),
                    AsrState.ModelMissing => L10n.T("识别模型缺失，请在设置中下载模型"),
                    _ => null,
                },
                onClosed: () => Interlocked.Decrement(ref _activeSessions));
        }
        catch
        {
            Interlocked.Decrement(ref _activeSessions);
            SessionEnded();
            throw;
        }
    }

    IDictationSession IDictationSessionFactory.MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary) =>
        MakeSession(corrector, vocabulary, traceEnabled: false);

    IDictationSession IDictationSessionFactory.MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary, bool traceEnabled) =>
        MakeSession(corrector, vocabulary, traceEnabled);

    IDictationSession IDictationSessionFactory.MakeSession(LlmCorrector? corrector, VocabularyReplacer vocabulary, bool traceEnabled, AppSceneCategory scene) =>
        MakeSession(corrector, vocabulary, traceEnabled, scene);

    /// <summary>录音会话结束后由调用方（VoiceTyperController）调用，重新安排空闲卸载计时。</summary>
    public void SessionEnded()
    {
        ScheduleIdleUnloadIfNeeded();
        TryRunPendingCalibration();
    }

    /// <summary>有推迟的校准时补跑。仍有会话在用就继续等；引擎已被换掉就作废（新引擎加载完成时会自己发起）。</summary>
    private void TryRunPendingCalibration()
    {
        if (_pendingCalibration is not { } pending) return;
        if (Volatile.Read(ref _activeSessions) > 0) return;
        if (!ReferenceEquals(CurrentEngine(), pending.Engine))
        {
            _pendingCalibration = null;
            return;
        }
        _pendingCalibration = null;
        _ = CalibratePreviewWindowIfNeededAsync(pending.Engine, pending.Key);
    }

    private async Task LoadAsync()
    {
        _loadGeneration++;
        var generation = _loadGeneration;

        var bundle = _locate(_config.ModelDir);
        ModelDirectory = bundle?.ModelDir;
        if (bundle is null)
        {
            SetState(AsrState.ModelMissing);
            return;
        }
        SetState(AsrState.Loading);

        var language = _config.LanguageValue;
        var threads = _config.Threads;

        try
        {
            var built = await _pump.PostAsync(() => _build(bundle, language, threads)).ConfigureAwait(true);

            if (generation != _loadGeneration)
            {
                // 期间又发起了一次 reload，丢弃过期结果。
                _pump.Post(() => built.Dispose());
                return;
            }

            // load() 开始时用来构造 built 的 language 快照可能已经过期：UpdateConfig 在加载期间
            // 收到的语言变化会走 _pump.Post(() => CurrentEngine()?.SetLanguage(...))，这次入队与
            // 下面这次 SetEngine(built) 的相对顺序不保证——若前者先执行，它当时要么作用在旧引擎、
            // 要么作用在 null 上，随后被这里的 SetEngine 覆盖掉，语言设置静默丢失，要等下一次
            // reload 才会生效。用装载完成这一刻的最新 _config.LanguageValue 重放一次，
            // 保证无论期间发生过什么，最终生效的语言一定是最新配置。
            var latestLanguage = _config.LanguageValue;
            // 词汇同理：加载期间的 UpdateVocabulary 可能作用在 null 引擎上，这里用最新值重放一次。
            var latestVocabulary = _vocabulary.Clone();
            var vocabularyGeneration = _vocabularyGeneration;
            var report = await _pump.PostAsync(() =>
            {
                SetEngine(built);
                built.SetLanguage(latestLanguage);
                return built.SetVocabulary(latestVocabulary);
            }).ConfigureAwait(true);
            if (vocabularyGeneration == _vocabularyGeneration) VocabularyReport = report;

            _ = CalibratePreviewWindowIfNeededAsync(built, $"{bundle.OnnxFilePath}|{threads}");
            SetState(AsrState.Ready);
            ScheduleIdleUnloadIfNeeded();
        }
        catch (Exception ex)
        {
            AppLog.Error("asr", "模型加载失败", ex);
            SetState(AsrState.Failed, ex.Message);
        }
    }

    /// <param name="dueToIdle">true 表示由空闲计时器触发的有意卸载，卸载完成后进入
    /// <see cref="AsrState.SuspendedForIdle"/> 而非 <see cref="AsrState.Unloaded"/>，避免被
    /// 无差别转发的状态变化误判为"尚未加载"从而立即触发自动预加载。
    /// <see cref="ReloadAsync"/> 内部调用时传 false。</param>
    private async Task UnloadNowAsync(bool dueToIdle)
    {
        CancelIdleTimer();
        var capturedGeneration = _loadGeneration;
        if (dueToIdle && _inFlightLoad is not null) return;

        // 取走引用与 Dispose 都在 AsrPump 上完成：Dispose 必须与"推理仍在跑"这件事互斥，
        // 而正在执行中的 Recognize() 调用同样跑在 AsrPump 上——两者天然靠这条串行队列互斥，
        // 换到别的线程 Dispose 就可能与一次仍在进行的推理调用竞争同一个 ONNX session。
        var hadEngine = await _pump.PostAsync(() =>
        {
            // 空闲卸载在入队后、执行前可能已有新会话开始或发起新一轮加载：再查一次租约与代号。
            if (dueToIdle && (Volatile.Read(ref _activeSessions) > 0 || _loadGeneration != capturedGeneration || _inFlightLoad is not null))
                return false;
            var old = TakeAndClearEngine();
            old?.Dispose();
            return old is not null;
        }).ConfigureAwait(true);
        if (!hadEngine) return;

        // 归还工作集给系统（Windows 特有，macOS 无对应概念）。
        try
        {
            NativeMethods.SetProcessWorkingSetSize(NativeMethods.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
        }
        catch (Exception ex)
        {
            AppLog.Debug("asr", $"SetProcessWorkingSetSize 失败（忽略）: {ex.Message}");
        }

        if (State == AsrState.Ready)
        {
            SetState(dueToIdle ? AsrState.SuspendedForIdle : AsrState.Unloaded);
        }

        // 与新会话的开始竞态：会话在引擎被取走之后才拿到租约时，它看到的状态仍是 Ready、
        // 不会自己发起加载，这里补一次。
        if (dueToIdle && Volatile.Read(ref _activeSessions) > 0) _ = PreloadAsync();
    }

    internal const int CalibrationWarmupSamples = AppConstants.TargetSampleRate / 2;      // 0.5s
    internal const int CalibrationMeasureSamples = AppConstants.TargetSampleRate * 5 / 2; // 2.5s
    private const double CalibrationMeasureSeconds = 2.5;

    /// <summary>
    /// 用 0.5 秒静音预热 + 2.5 秒静音测速测算本机 RTF，据此按耗时预算选预览窗口（<see cref="ChoosePreviewWindowSeconds"/>）——
    /// 不改识别算法，只调既有参数（<c>asr.preview_window</c>）。
    /// 先预热再测速：首次推理需要分配内存池并触发惰性初始化，单独计时 2.5 秒测速阶段才能反映稳态速度。
    /// 用户显式指定了非 0 值时不需要校准（见 <see cref="EffectivePreviewWindowSamples"/>）；
    /// 模型文件与线程数没变时复用上次结果，空闲卸载后的冷恢复不再多跑一次。
    /// <b>让位规则</b>：校准任务在运行前及被活跃会话抢占中止时均不写死默认窗口，而是记入
    /// <see cref="_pendingCalibration"/> 待 <see cref="SessionEnded"/> 后自动补跑。
    /// </summary>
    private async Task CalibratePreviewWindowIfNeededAsync(IAsrEngine engine, string key)
    {
        if (_config.PreviewWindowSeconds > 0) return;
        if (_calibratedWindowSamples is not null && _calibrationKey == key) return;

        // 已在录音时直接挂起，不给推理队列增加探测任务。入队后仍需检查是否新开会话。
        if (Volatile.Read(ref _activeSessions) > 0)
        {
            _pendingCalibration = (engine, key);
            return;
        }

        // NaN 作为「让位」哨兵：实测 RTF 不可能是 NaN（Elapsed.TotalSeconds ≥ 0）。
        const double deferred = double.NaN;
        int capturedPreemptGen = Volatile.Read(ref _calibrationPreemptGeneration);
        bool WasPreempted() =>
            Volatile.Read(ref _activeSessions) > 0
            || Volatile.Read(ref _calibrationPreemptGeneration) != capturedPreemptGen;

        double rtf;
        try
        {
            rtf = await _pump.PostAsync(() =>
            {
                if (WasPreempted()) return deferred;
                Volatile.Write(ref _calibratingEngine, engine);
                float[] silence = ArrayPool<float>.Shared.Rent(CalibrationMeasureSamples);
                try
                {
                    Array.Clear(silence, 0, CalibrationMeasureSamples);
                    // 与预览 / 终稿一样，开跑前清掉上一段会话可能留下的中止标志（见 IAsrEngine.Abort）。
                    engine.ResetAbort();
                    if (WasPreempted()) return deferred;
                    engine.Recognize(silence.AsSpan(0, CalibrationWarmupSamples)); // 0.5s 预热
                    if (WasPreempted()) return deferred;
                    var sw = Stopwatch.StartNew();
                    engine.Recognize(silence.AsSpan(0, CalibrationMeasureSamples)); // 2.5s 测速
                    sw.Stop();
                    if (WasPreempted()) return deferred;
                    return sw.Elapsed.TotalSeconds / CalibrationMeasureSeconds;
                }
                catch (Exception) when (WasPreempted())
                {
                    // 被活跃会话 Abort() 抢占中止：让位等待会话结束后补跑，绝不写死默认窗口。
                    return deferred;
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(silence);
                    Interlocked.CompareExchange(ref _calibratingEngine, null, engine);
                }
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (WasPreempted())
            {
                _pendingCalibration = (engine, key);
                TryRunPendingCalibration();
                return;
            }
            // 非抢占导致的异常（例如引擎已被空闲卸载/重载）：已有校准就保留，没有才落默认值。
            AppLog.Warn("asr", $"预览窗口自校准失败: {ex.Message}");
            if (_calibratedWindowSamples is null)
            {
                _calibratedWindowSamples = PreviewWindowMaxSeconds * AppConstants.TargetSampleRate;
                _calibrationKey = key;
            }
            return;
        }
        if (double.IsNaN(rtf))
        {
            _pendingCalibration = (engine, key);
            // 推理线程让位到 UI 续体执行之间，会话可能已经结束。
            TryRunPendingCalibration();
            return;
        }

        CalibratedRtf = rtf;
        var seconds = ChoosePreviewWindowSeconds(rtf);
        AppLog.Info("asr", $"预览窗口自校准: RTF={rtf:F3} → preview_window={seconds}s");
        if (_disposed) return;
        _calibratedWindowSamples = seconds * AppConstants.TargetSampleRate;
        _calibrationKey = key;
    }

    private void CancelIdleTimer()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
    }

    private void ScheduleIdleUnloadIfNeeded()
    {
        CancelIdleTimer();
        if (State != AsrState.Ready) return;
        if (_config.IdleUnloadMinutes <= 0) return;
        // 有存活会话时不计时；会话 Close 后由 SessionEnded 重新安排。
        if (Volatile.Read(ref _activeSessions) > 0) return;

        _idleTimer = _schedule(TimeSpan.FromMinutes(_config.IdleUnloadMinutes), () => _ = IdleUnloadAsync());
    }

    private async Task IdleUnloadAsync()
    {
        CancelIdleTimer(); // 一次性计时器已触发，释放句柄
        try
        {
            await UnloadNowAsync(dueToIdle: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("asr", "空闲卸载失败", ex);
        }
    }

    private void SetState(AsrState state, string? message = null)
    {
        State = state;
        FailureMessage = message;
        OnStateChange?.Invoke(state);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelIdleTimer();
        _pump.Post(() => TakeAndClearEngine()?.Dispose());
        _pump.Dispose();
    }
}
