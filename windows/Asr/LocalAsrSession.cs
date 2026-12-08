using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Support;

namespace VoiceTyper.Asr;

/// <summary>
/// 纯算法自适应抗噪语音活动检测器（P1-A2，对齐 macOS <c>AdaptiveVoiceDetector</c>）：
/// 1. 按 50ms 子窗检测，避免句尾轻声被 200ms 整块稀释；
/// 2. 追踪稳态低幅背景底噪（空调、风扇、高增益麦克风），自动抬升门限 <c>max(base, noiseFloor * 2.2)</c>；
/// 3. 通过波峰因数（<c>peak / rms</c>）过滤静默期孤立单发机械键盘敲击/点击瞬态脉冲。
/// 仅驱动预览调度与句间停顿固化，终稿仍由 <c>Finalize</c> 对完整音频识别。
/// </summary>
internal struct AdaptiveVoiceDetector
{
    public const int SubwindowSamples = 800; // 50ms @ 16kHz
    public const float DefaultBaseThreshold = AppConstants.SilenceRmsThreshold;
    public const float MaxTrackableNoiseFloor = 0.025f;
    public const float NoiseMultiplier = 2.2f;
    public const float MaxAdaptiveThreshold = 0.045f;
    public const float ImpulsiveCrestFactor = 6.5f;
    public const int SteadyConfirmSubwindows = 4;

    private readonly float _baseThreshold;
    private float _noiseFloor;
    private float? _lastSubwindowRms;
    private int _steadyLowSubwindows;

    public AdaptiveVoiceDetector(float baseThreshold = DefaultBaseThreshold)
    {
        _baseThreshold = baseThreshold;
        _noiseFloor = 0f;
        _lastSubwindowRms = null;
        _steadyLowSubwindows = 0;
    }

    public float BaseThreshold => _baseThreshold > 0f ? _baseThreshold : DefaultBaseThreshold;

    public float NoiseFloor => _noiseFloor;

    public float EffectiveThreshold =>
        Math.Min(MaxAdaptiveThreshold, Math.Max(BaseThreshold, _noiseFloor * NoiseMultiplier));

    public bool ContainsSpeech(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return false;
        int activeNonImpulsiveCount = 0;
        int activeImpulsiveCount = 0;

        for (int offset = 0; offset < samples.Length; offset += SubwindowSamples)
        {
            int count = Math.Min(SubwindowSamples, samples.Length - offset);
            var slice = samples.Slice(offset, count);
            double sumSquares = 0;
            float peak = 0f;
            foreach (var sample in slice)
            {
                float absVal = Math.Abs(sample);
                if (absVal > peak) peak = absVal;
                sumSquares += sample * (double)sample;
            }
            float rms = (float)Math.Sqrt(sumSquares / count);
            float threshold = EffectiveThreshold;

            if (rms >= threshold)
            {
                float crestFactor = rms > 1e-6f ? peak / rms : 0f;
                bool isImpulsive = crestFactor >= ImpulsiveCrestFactor && count >= SubwindowSamples / 2;
                if (isImpulsive)
                {
                    activeImpulsiveCount++;
                }
                else
                {
                    activeNonImpulsiveCount++;
                }
            }

            UpdateNoiseFloor(rms);
        }

        return activeNonImpulsiveCount > 0 || activeImpulsiveCount >= 2;
    }

    private void UpdateNoiseFloor(float rms)
    {
        float baseThreshold = BaseThreshold;
        try
        {
            if (rms <= baseThreshold)
            {
                _steadyLowSubwindows = Math.Min(SteadyConfirmSubwindows, _steadyLowSubwindows + 1);
                _noiseFloor = _noiseFloor == 0f ? rms : (_noiseFloor * 0.8f + rms * 0.2f);
                return;
            }
            if (rms < _noiseFloor)
            {
                _noiseFloor = _noiseFloor * 0.7f + rms * 0.3f;
                _steadyLowSubwindows = Math.Min(SteadyConfirmSubwindows, _steadyLowSubwindows + 1);
                return;
            }
            if (rms > MaxTrackableNoiseFloor)
            {
                _steadyLowSubwindows = 0;
                return;
            }
            if (_lastSubwindowRms is { } prev && Math.Abs(rms - prev) <= Math.Max(0.001f, prev * 0.25f))
            {
                _steadyLowSubwindows++;
                if (_steadyLowSubwindows >= SteadyConfirmSubwindows)
                {
                    _noiseFloor = _noiseFloor < rms * 0.5f
                        ? (_noiseFloor * 0.4f + rms * 0.6f)
                        : (_noiseFloor * 0.8f + rms * 0.2f);
                }
            }
            else
            {
                _steadyLowSubwindows = 0;
            }
        }
        finally
        {
            _lastSubwindowRms = rms;
        }
    }
}

/// <summary>
/// 单次录音会话的本地识别接缝层，实现 <see cref="IDictationSession"/> 契约：
/// <see cref="Core.VoiceTyperController"/> 送入音频、请求收尾，并通过回调接收预览、最终文本与错误。
/// C# 直译自 <c>macos/Sources/VoiceTyper/ASR/LocalASRSession.swift</c>。
///
/// 职责映射（对照服务端 <c>app.StreamRecognizeHandler</c>）：
/// - 有预览在跑就跳过（<c>_previewInFlight</c>），跳过的音频在下次预览一并处理
/// - partial 只在文本变化时下发
/// - <c>_isFinalizing</c> 后不再补发 partial
/// - 预览异常 → <c>OnWarning</c>，会话继续
/// - 单段会话上限 → 一次性 <c>OnWarning</c> + <c>OnSessionCapped</c>，之后静默丢弃新音频
/// - finalize → 离线整段识别 → （可选）LLM 纠错 → <c>OnFinal</c>
///
/// 所有公共方法必须在 UI 线程调用；所有回调都在 UI 线程触发。
/// </summary>
internal sealed class LocalAsrSession : IDictationSession
{
    public Action<string>? OnPartial { get; set; }
    /// <summary>流式 LLM 校对期间推送的中间预览（P2-3）：仅供 HUD 实时展示进度，不覆盖完整 ASR 原文兜底。</summary>
    public Action<string>? OnCorrectionPartial { get; set; }
    public Action<string>? OnFinal { get; set; }
    public Action<string>? OnWarning { get; set; }
    public Action<string>? OnError { get; set; }
    /// <summary>
    /// 达到单段录音上限时触发一次：只发 <see cref="OnWarning"/> 无法让用户知道后续说的话已经
    /// 不会被录入（HUD 的警告闪烁只持续 1.2s，随后恢复"录音中"）。调用方应据此立即结束本次
    /// 录音、把已录到的内容正常上屏，而不是任由用户继续说下去、内容却被静默丢弃（R3-03）。
    /// </summary>
    public Action? OnSessionCapped { get; set; }
    /// <summary>ASR 已出结果、开始等待 LLM 纠错时触发一次。没有这个信号时 HUD 会一直停在"识别中"，
    /// 用户分不清自己在等本地推理还是在等网络（后者可能长达 <c>llm.timeout</c> 秒）。</summary>
    public Action? OnCorrectionStarted { get; set; }
    /// <summary>引擎仍在加载、松键后的识别在等它。见 <see cref="IDictationSession.OnEngineWait"/>。</summary>
    public Action<bool>? OnEngineWait { get; set; }

    /// <summary>
    /// 单段录音上限：桌面听写场景 5 分钟不是合理假设，且更长的会话意味着更大的
    /// finalize 峰值内存与耗时。若要恢复到 300 秒，需先补 60/90/300 秒的峰值 RSS
    /// 与 finalize 耗时实测（F-07b）。
    /// </summary>
    private const int MaxSessionSamples = AppConstants.MaxSessionSeconds * AppConstants.TargetSampleRate;

    /// <summary>
    /// 连续说话期间，两次预览之间至少要累计这么多新音频（300ms）：采集块只有 200ms，不设下限的话每一块都会触发一次
    /// 几乎相同的重跑。与 <see cref="_previewNotBefore"/> 一起，把预览节奏交给"上一次跑了多久"决定。
    /// </summary>
    private const int MinPreviewGrowthSamples = AppConstants.TargetSampleRate * 3 / 10;

    /// <summary>说话暂停后累计这么多尾随静音（200ms = 1 块）就触发一次停口收尾刷新，
    /// 让非流式 SenseVoice 在带尾随静音的上下文下立刻吐出句尾，避免停口不出字。</summary>
    private const int SilenceFlushSamples = AppConstants.TargetSampleRate * 2 / 10;

    /// <summary>连续静音达到此时长（400ms = 2 块）视为句间自然停顿，零推理固化最近一次收尾预览。</summary>
    private const int PauseCommitSilenceSamples = AppConstants.TargetSampleRate * 4 / 10;

    /// <summary>跳过句前或句间长段死静音时保留的声学前导静音（200ms）。</summary>
    private const int LeadingSilenceKeepSamples = AppConstants.TargetSampleRate * 2 / 10;

    /// <summary>语音能量检测子窗（50ms）：避免 200ms 整块平均把句尾轻声稀释到静音阈值以下。</summary>
    private const int SpeechSubwindowSamples = AppConstants.TargetSampleRate / 20;

    /// <summary>松键前最后这么长一段（100ms）是否仍有语音，只用于耗时日志（<c>tail_speech</c>）。</summary>
    private const int TailProbeSamples = AppConstants.TargetSampleRate / 10;

    /// <summary>
    /// 会话缓冲区的初始预留。多数听写在半分钟以内，按上限（约 7.7MB）预留既浪费又每次都进大对象堆；
    /// 超过后按倍数扩容（一次几 MB 的 memcpy，约一毫秒，只发生在少数长听写的 30s、60s 处）。
    /// </summary>
    private const int InitialBufferSamples = 30 * AppConstants.TargetSampleRate;

    private readonly AsrPump _pump;
    private readonly Func<IAsrEngine?> _engineAccessor;
    /// <summary>引擎加载已确定失败时返回原因文本（State==Failed/ModelMissing），否则 null。
    /// 让"等引擎"的轮询在加载失败时立刻带真实原因收尾，而不是空转到超时再报无信息的
    /// "识别引擎尚未就绪"（R2-2）。</summary>
    private readonly Func<string?>? _engineLoadError;
    private readonly LlmCorrector? _llmCorrector;
    /// <summary>词汇替换层快照（VOC-7）。听写中不会改配置（保存设置会拒绝重建控制器），快照即可。</summary>
    private readonly VocabularyReplacer _vocabulary;
    /// <summary>零隐私粗粒度前台应用语境（P2-3），仅在录音开始时从静态进程名映射。</summary>
    private readonly AppSceneCategory _scene;
    private readonly bool _traceEnabled;
    private readonly int _previewWindowSamples;
    /// <summary>会话关闭时调用一次，归还 <see cref="AsrService"/> 的会话租约。</summary>
    private readonly Action? _onClosed;
    /// <summary>投递回 UI 线程的入口（默认 <see cref="UiDispatcher.Post"/>，测试可注入）。</summary>
    private readonly Action<Action> _post;
    /// <summary>单调时钟 tick（默认 <see cref="Stopwatch.GetTimestamp"/>，测试可注入）。</summary>
    private readonly Func<long> _getTimestamp;

    internal int PreviewWindowSamples => _previewWindowSamples;

    /// <summary>分阶段打点，会话收尾前由控制器读取并入 <see cref="DictationMetrics"/>。</summary>
    public AsrSessionTimings Timings { get; } = new();
    /// <summary>仅在启用校对诊断记录且进入校对阶段时填充的轻量草稿（TRACE-4）。</summary>
    public CorrectionTraceDraft? TraceDraft { get; private set; }
    private bool _hasReceivedAudio;
    private long? _engineWaitStartedAt;
    /// <summary>已经通知过"在等引擎"（<see cref="OnEngineWait"/>(true)），就绪时需要对应地通知结束。
    /// 录音阶段（音频还在往 <see cref="_pendingAudio"/> 里攒）与 finalize 阶段共用这一个标志；
    /// <see cref="FinalizeStream"/> 会复位它，让松键后的等待重新走一遍"超过阈值才提示"的节奏。</summary>
    private bool _engineWaitNotified;
    /// <summary>录音开始后攒了多少音频还没有引擎可用；超过 1 秒值得告诉用户"在等模型加载"。</summary>
    private const int EngineWaitNoticePendingSamples = AppConstants.TargetSampleRate;
    /// <summary>等引擎超过这么多次轮询（每次 100ms）才通知用户；多数冷恢复在几百毫秒内就绪，不值得闪一下提示。</summary>
    private const int EngineWaitNoticeAttempts = 3;

    /// <summary>会话级自适应抗噪语音检测器（追踪环境底噪与过滤瞬态脉冲，P1-A2）。</summary>
    private AdaptiveVoiceDetector _voiceDetector = new(AppConstants.SilenceRmsThreshold);
    /// <summary>
    /// 自上一次预览以来，是否收到过能量高于静音阈值的音频。停口收尾刷新完成后若继续沉默，
    /// 跳过重跑可把思考停顿期 CPU 降至零；松手后的 finalize 永远对完整音频整段重跑（VW-10，对齐 macOS）。
    /// </summary>
    private bool _hasSpeechSinceLastPreview;
    /// <summary>最近一次收到语音后，是否还欠一次带尾随静音的停口收尾预览。</summary>
    private bool _needsSilenceFlush;
    /// <summary>当前连续静音段的起始样本下标（相对整段录音 0）；正在说话时为 null。</summary>
    private int? _contiguousSilenceStartSample = 0;
    /// <summary>最近一次带尾随静音预览覆盖到的样本终点；静音持续满 <see cref="PauseCommitSilenceSamples"/> 时据此零推理固化。</summary>
    private int? _pendingPauseCommitSample;
    /// <summary>紧接在上一轮静音结束后、可安全跳过的死静音区间（由 <see cref="RecognitionBuffer"/> 在 AsrPump 上校验后生效）。</summary>
    private (int Start, int End)? _pendingLeadingSilenceTrim;
    /// <summary>占空比冷却到期时的轻量一次性补调度取消源，避免错过 200ms 采集块网格后白等一整块。</summary>
    private CancellationTokenSource? _previewRetryCts;

    private RecognitionBuffer? _buffer;
    /// <summary><see cref="_buffer"/> 所用的引擎，松键时用它中止仍在跑的预览。</summary>
    private IAsrEngine? _engine;
    /// <summary>上一次预览开始时 buffer 里的样本数，用于 <see cref="MinPreviewGrowthSamples"/>。</summary>
    private int _samplesAtLastPreview;
    /// <summary>占空比限制：上一次预览结束后再等其耗时的一半才允许开始下一次（推理线程占用 ≤ 2/3）。
    /// <see cref="Stopwatch"/> tick。</summary>
    private long _previewNotBefore;
    /// <summary>
    /// 已请求终稿。预览闭包在推理线程上据此短路——排队中尚未开始的预览不必再跑（终稿会整段重来）。
    /// <c>volatile</c>：UI 线程写、推理线程读。
    /// </summary>
    private volatile bool _finalizeRequested;
    private volatile bool _previewsStopped;
    /// <summary>引擎尚未加载完成时，音频先攒在这里；引擎就绪后的第一次 SendAudio 会把它们一并灌入 buffer。</summary>
    private readonly List<float> _pendingAudio = new();

    private bool _previewInFlight;
    private bool _isFinalizing;
    private bool _capped;
    private bool _closed;
    /// <summary>
    /// 与 <see cref="_closed"/> 同步置位，供 <see cref="AsrPump"/> 线程上的推理闭包在跑之前
    /// 短路判断（F-07d）：<see cref="Close"/> 之后已入队的闭包仍会执行，但不应该真的跑一遍
    /// CTC 解码只为丢弃结果。用 <c>volatile</c> 保证跨线程可见性。
    /// </summary>
    private volatile bool _cancelled;
    private string _lastPreview = "";
    private CancellationTokenSource? _finalizeWatchdogCts;
    /// <summary>由 <see cref="FinalizeStream"/> 记下、<see cref="RunFinalize"/> 在推理真正开始时才启用的
    /// 看门狗时长；null 表示不设。引擎等待阶段有自己的轮询上限，不该占用这个看门狗的预算。</summary>
    private TimeSpan? _finalizeWatchdog;
    /// <summary>会话级取消源：Close 时取消，传给 LLM 纠错请求，取消后的迟到结果被静默丢弃（R2-4）。</summary>
    private readonly CancellationTokenSource _sessionCts = new();
    /// <summary>仅覆盖"等 LLM 纠错"这一段，是 <see cref="_sessionCts"/> 的子令牌：<see cref="SkipCorrection"/>
    /// 只取消它，会话本身继续并以识别原文收尾。只在 UI 线程读写。</summary>
    private CancellationTokenSource? _correctionCts;
    private bool _correctionSkipped;
    private CancellationTokenSource? _correctionDeltaFlushCts;
    private string? _pendingCorrectionDelta;
    private long _lastCorrectionDeltaAt;
    private static readonly long CorrectionDeltaMinIntervalTicks = Math.Max(1, Stopwatch.Frequency * 80 / 1000); // 80ms 节流（P2-3）

    public LocalAsrSession(AsrPump pump, Func<IAsrEngine?> engineAccessor, LlmCorrector? llmCorrector,
        int previewWindowSamples, Func<string?>? engineLoadError = null, Action? onClosed = null,
        VocabularyReplacer? vocabulary = null, bool traceEnabled = false,
        Action<Action>? post = null, Func<long>? getTimestamp = null,
        AppSceneCategory scene = AppSceneCategory.General)
    {
        _onClosed = onClosed;
        _pump = pump;
        _engineAccessor = engineAccessor;
        _llmCorrector = llmCorrector;
        _vocabulary = vocabulary ?? VocabularyReplacer.Empty;
        _scene = scene;
        _traceEnabled = traceEnabled;
        _previewWindowSamples = previewWindowSamples;
        _engineLoadError = engineLoadError;
        _post = post ?? UiDispatcher.Post;
        _getTimestamp = getTimestamp ?? Stopwatch.GetTimestamp;
    }

    public void SendAudio(byte[] data)
    {
        if (_closed || _isFinalizing) return;
        if (data.Length % 4 != 0)
        {
            OnWarning?.Invoke(L10n.F("音频帧长度 {0} 不是 4 的倍数，已丢弃", data.Length));
            return;
        }
        if (data.Length == 0) return;

        var samples = new float[data.Length / 4];
        Buffer.BlockCopy(data, 0, samples, 0, data.Length);

        EnsureBufferIfPossible();
        if (!_hasReceivedAudio)
        {
            _hasReceivedAudio = true;
            Timings.ColdAtStart = _buffer is null;
        }
        if (_buffer is null)
        {
            // 引擎仍在加载：先攒着，下次 SendAudio（或 FinalizeStream）时补上。
            // _pendingAudio 同样严格不超过单段上限——引擎长时间不就绪时不能无限积累
            // （R3-03 同源）；单个超大 chunk 也只追加剩余容量内的部分。
            int pendingStart = _pendingAudio.Count;
            var pending = AcceptWithinCap(samples, pendingStart);
            if (pending.Length > 0)
            {
                _pendingAudio.AddRange(pending);
                Timings.ReceivedSamples += pending.Length;
                // 冷启动阶段同步检测语音活动：引擎在停顿期就绪后，首轮预览与前导静音裁剪都能衔接上。
                RecordVoiceActivity(pending, pendingStart);
            }
            // 攒了超过 1 秒还没有引擎可用：告诉用户在等模型而不是识别坏了（对齐松键后
            // WaitForEngineThenFinalize 的提示；HUD 在录音阶段会显示"录音中 · 模型加载中…"）。
            if (!_engineWaitNotified && _pendingAudio.Count >= EngineWaitNoticePendingSamples)
            {
                _engineWaitNotified = true;
                OnEngineWait?.Invoke(true);
            }
            return;
        }

        int chunkStart = _buffer.SampleCount;
        var accepted = AcceptWithinCap(samples, chunkStart);
        if (accepted.Length == 0) return;
        Timings.ReceivedSamples += accepted.Length;

        _buffer.Append(accepted);
        RecordVoiceActivity(accepted, chunkStart);
        CommitPausedPreviewIfReady(_buffer);
        SchedulePreview();
    }

    /// <summary>
    /// 统一的单段上限裁剪：<see cref="_pendingAudio"/> 与已创建 buffer 共用。
    /// 返回可安全追加的样本前缀，保证 <c>currentCount + 返回值.Length &lt;= MaxSessionSamples</c>，
    /// 即单个 chunk 也不会跨越上限。仅当本次 chunk **严格超过**剩余容量时触发一次
    /// <see cref="OnWarning"/> + <see cref="OnSessionCapped"/>（控制器据此走与松键相同的收尾
    /// 路径）；恰好填满不触发，保留"下一入口才触发"的既有兼容语义。
    /// </summary>
    private float[] AcceptWithinCap(float[] samples, int currentCount)
    {
        var remaining = Math.Max(0, MaxSessionSamples - currentCount);
        if (samples.Length <= remaining) return samples;
        TriggerCapOnce();
        return samples[..remaining];
    }

    private void TriggerCapOnce()
    {
        if (_capped) return;
        _capped = true;
        OnWarning?.Invoke(L10n.F("录音已达 {0} 秒上限，自动结束本次听写", MaxSessionSamples / AppConstants.TargetSampleRate));
        OnSessionCapped?.Invoke();
    }

    /// <summary>
    /// 按 50ms 子窗检测这一段音频里是否有可能是语音（任一子窗线性 RMS 超过静音阈值即视为有语音）。
    /// 分窗而非整块平均，避免 200ms 块内 50ms 的句尾轻声被 150ms 静音摊薄而漏检。
    /// 判断只用于"要不要跑这次预览与是否进入句间停顿"，最终文本永远由 finalize 整段重跑决定。
    /// </summary>
    internal static bool ContainsSpeech(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return false;
        double threshold = AppConstants.SilenceRmsThreshold;
        for (int offset = 0; offset < samples.Length; offset += SpeechSubwindowSamples)
        {
            var slice = samples.Slice(offset, Math.Min(SpeechSubwindowSamples, samples.Length - offset));
            double sumSquares = 0;
            foreach (var sample in slice) sumSquares += sample * (double)sample;
            if (Math.Sqrt(sumSquares / slice.Length) >= threshold) return true;
        }
        return false;
    }

    /// <summary>松键后不再运行预览，但继续接受补录和尾音；冻结松键时的尾音度量。</summary>
    public void StopPreviews()
    {
        if (_previewsStopped) return;
        if (_buffer is not null) Timings.TailSpeech = ContainsSpeech(_buffer.CopyTail(TailProbeSamples));
        _previewsStopped = true;
        CancelPreviewRetry();
        CancelCorrectionDeltaFlush();
        if (_previewInFlight)
        {
            Timings.PreviewAborted = true;
            _engine?.Abort();
        }
    }

    /// <param name="timeout">
    /// 终稿推理的超时预算，等引擎加载不算在内；零或负值表示不设超时。
    /// </param>
    public void FinalizeStream(TimeSpan timeout)
    {
        if (_closed || _isFinalizing) return;
        bool wasPreviewsStopped = _previewsStopped;
        _isFinalizing = true;
        _finalizeRequested = true;
        _previewsStopped = true;
        CancelPreviewRetry();
        Timings.FinalizeStartedAt = _getTimestamp();
        _finalizeWatchdogCts?.Cancel();
        _finalizeWatchdog = timeout > TimeSpan.Zero ? timeout : null;
        // 录音阶段的"在等模型"提示到此为止：HUD 已切到"识别中"，下面的等待重新按自己的阈值提示。
        _engineWaitNotified = false;
        if (_previewInFlight)
        {
            // 终稿要整段重跑，正在跑的预览结果已经没人要了：中止它，终稿不必排在它后面等（final_wait）。
            Timings.PreviewAborted = true;
            _engine?.Abort();
        }

        EnsureBufferIfPossible();
        if (_buffer is null)
        {
            // 引擎仍未就绪（极短录音、模型刚好还没加载完）：等一小段时间重试，而不是立即报错——
            // Preload 已经在后台跑，多数情况下几百毫秒内就绪。
            _engineWaitStartedAt = _getTimestamp();
            WaitForEngineThenFinalize();
            return;
        }
        if (!wasPreviewsStopped) Timings.TailSpeech = ContainsSpeech(_buffer.CopyTail(TailProbeSamples));
        RunFinalize(_buffer);
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _cancelled = true;
        _previewsStopped = true;
        CancelPreviewRetry();
        CancelCorrectionDeltaFlush();
        if (_previewInFlight)
        {
            _engine?.Abort();
        }
        _finalizeWatchdogCts?.Cancel();
        _finalizeWatchdogCts = null;
        try { _sessionCts.Cancel(); } catch (ObjectDisposedException) { }
        _buffer = null;
        _onClosed?.Invoke(); // 上方 _closed 守卫保证只释放一次
    }

    // ─── 私有实现 ──────────────────────────────────────────────

    private async Task RunFinalizeWatchdogAsync(TimeSpan timeout, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(timeout, cts.Token).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            return; // finalize 已在超时前完成，正常路径。
        }

        _post(() =>
        {
            if (_closed) return;
            Timings.FinalizeTimedOut = true;
            AppLog.Error("asr", $"finalize 超时（{timeout.TotalSeconds}s）");
            OnError?.Invoke(L10n.T("识别超时"));
        });
    }

    private void EnsureBufferIfPossible()
    {
        if (_buffer is not null) return;
        var engine = _engineAccessor();
        if (engine is null) return;

        _engine = engine;
        var newBuffer = new RecognitionBuffer(engine, _previewWindowSamples, reservedSampleCapacity: InitialBufferSamples);
        // 引擎在录音中途就绪：此前若提示过"在等模型"，现在配对地通知结束。
        if (_engineWaitNotified)
        {
            _engineWaitNotified = false;
            OnEngineWait?.Invoke(false);
        }
        if (_pendingAudio.Count > 0)
        {
            var cached = CollectionsMarshal.AsSpan(_pendingAudio);
            newBuffer.Append(cached.ToArray());
            _pendingAudio.Clear();
            _pendingAudio.TrimExcess();
            _buffer = newBuffer;
            CommitPausedPreviewIfReady(newBuffer);
            SchedulePreview();
            return;
        }
        _buffer = newBuffer;
    }

    /// <summary>维护语音 / 静音状态转换、停口收尾需求与可跳过的前导死静音区间。</summary>
    private void RecordVoiceActivity(ReadOnlySpan<float> accepted, int chunkStart)
    {
        if (_voiceDetector.ContainsSpeech(accepted))
        {
            if (_contiguousSilenceStartSample is { } silenceStart)
            {
                int trimEnd = chunkStart - LeadingSilenceKeepSamples;
                if (trimEnd > silenceStart)
                {
                    // 若上一次静音留下的裁剪区间还未被预览消费，保留更早的起始静音（防止冷启动/占空比冷却期被后一段覆盖）。
                    if (_pendingLeadingSilenceTrim is null)
                    {
                        _pendingLeadingSilenceTrim = (silenceStart, trimEnd);
                    }
                }
                _contiguousSilenceStartSample = null;
            }
            _hasSpeechSinceLastPreview = true;
            _needsSilenceFlush = true;
            // 又有新说话：取消尚未确认的句间固化，避免把一句话拦腰切开。
            _pendingPauseCommitSample = null;
        }
        else if (_contiguousSilenceStartSample is null)
        {
            _contiguousSilenceStartSample = chunkStart;
        }
    }

    /// <summary>静音持续达到 <see cref="PauseCommitSilenceSamples"/>（400ms）后，零推理固化最近一次停口收尾预览。</summary>
    private void CommitPausedPreviewIfReady(RecognitionBuffer buffer)
    {
        if (_isFinalizing || _previewsStopped || _previewInFlight
            || _pendingPauseCommitSample is not { } commitSample
            || _contiguousSilenceStartSample is not { } silenceStart
            || buffer.SampleCount - silenceStart < PauseCommitSilenceSamples)
        {
            return;
        }
        _pendingPauseCommitSample = null;
        _pump.Post(() =>
        {
            if (_cancelled || _previewsStopped || _finalizeRequested) return;
            _ = buffer.CommitCachedPreview(commitSample);
        });
    }

    private void CancelPreviewRetry()
    {
        var cts = _previewRetryCts;
        _previewRetryCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void SchedulePreviewRetryIfNeeded(long remainingTicks)
    {
        if (_previewRetryCts is not null || remainingTicks <= 0) return;
        // 额外留 2ms 余量，避免 Task.Delay 与高精度时钟之间的亚毫秒抖动导致醒来仍略早于 _previewNotBefore。
        double delayMs = Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency) + 2.0;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        _previewRetryCts = cts;
        _ = RunPreviewRetryAsync(TimeSpan.FromMilliseconds(delayMs), cts);
    }

    private async Task RunPreviewRetryAsync(TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delay, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _post(() =>
        {
            if (_closed || !ReferenceEquals(_previewRetryCts, cts)) return;
            _previewRetryCts = null;
            cts.Dispose();
            SchedulePreview(countSilenceSkip: false, allowRetryTimer: false);
        });
    }

    /// <summary>
    /// 事件驱动的预览调度（对齐 macOS <c>LocalASRSession.schedulePreview</c>）：
    /// 持续说话期间至少累计 300ms 新样本并遵守 2/3 占空比；说话暂停满 200ms 尾随静音时，
    /// 绕过 300ms 样本下限强制补跑且仅补跑 1 次收尾预览；冷却到期通过一次性定时器补查，不再白等 200ms 采集块。
    /// </summary>
    private void SchedulePreview(bool countSilenceSkip = true, bool allowRetryTimer = true)
    {
        if (_previewsStopped || _isFinalizing || _previewInFlight || _buffer is null) return;

        int sampleCount = _buffer.SampleCount;
        int silenceSamples = _contiguousSilenceStartSample is { } silenceStart
            ? Math.Max(0, sampleCount - silenceStart)
            : 0;
        bool includesTrailingSilence = silenceSamples >= SilenceFlushSamples;
        bool isSilenceFlush = _needsSilenceFlush && includesTrailingSilence;

        // 这一轮既没有新的语音、也不需要停口收尾刷新：跳过重跑，HUD 保持上一次的预览文本。
        if (!_hasSpeechSinceLastPreview && !isSilenceFlush)
        {
            if (countSilenceSkip) Timings.PreviewSkipped++;
            return;
        }
        // 持续说话期间至少累计 300ms 新样本才重跑；停口收尾刷新不受此限，确保嘴停立刻出齐尾字。
        if (!isSilenceFlush && sampleCount - _samplesAtLastPreview < MinPreviewGrowthSamples) return;

        long scheduledAt = _getTimestamp();
        if (scheduledAt < _previewNotBefore)
        {
            if (allowRetryTimer) SchedulePreviewRetryIfNeeded(_previewNotBefore - scheduledAt);
            return;
        }

        CancelPreviewRetry();
        _hasSpeechSinceLastPreview = false;
        if (includesTrailingSilence) _needsSilenceFlush = false;
        _samplesAtLastPreview = sampleCount;
        _previewInFlight = true;
        var trim = _pendingLeadingSilenceTrim;
        _pendingLeadingSilenceTrim = null;
        var buffer = _buffer;
        var engine = _engine;

        _pump.Post(() =>
        {
            if (_cancelled || _previewsStopped || _finalizeRequested) return;
            engine?.ResetAbort();
            if (_cancelled || _previewsStopped || _finalizeRequested) return;
            RecognitionBuffer.PreviewOutcome? outcome = null;
            Exception? error = null;
            var startedAt = _getTimestamp();
            try { outcome = buffer.PreviewWithMetadata(trim?.Start, trim?.End); }
            catch (Exception ex) { error = ex; }
            var elapsed = _getTimestamp() - startedAt;

            _post(() =>
            {
                _previewInFlight = false;
                var deliveredAt = _getTimestamp();
                // 被中止的在飞预览不计入正常预览统计，避免误抬高 PreviewRuns（对齐 macOS）。
                bool abortedByStop = error is not null && (_closed || _previewsStopped || _isFinalizing);
                if (!abortedByStop)
                {
                    Timings.PreviewRuns++;
                    Timings.PreviewMaxTicks = Math.Max(Timings.PreviewMaxTicks, elapsed);
                    Timings.PreviewTotalTicks += deliveredAt - scheduledAt;
                    _previewNotBefore = deliveredAt + elapsed / 2;
                }
                if (_closed || _previewsStopped || _isFinalizing) return;

                if (error is not null)
                {
                    AppLog.Warn("asr", $"预览识别异常: {error}");
                    OnWarning?.Invoke(error.Message);
                }
                else if (outcome is { } previewOutcome)
                {
                    if (includesTrailingSilence
                        && !_hasSpeechSinceLastPreview
                        && _contiguousSilenceStartSample is not null)
                    {
                        _pendingPauseCommitSample = previewOutcome.CoveredSampleCount;
                    }
                    if (!string.IsNullOrEmpty(previewOutcome.Text) && previewOutcome.Text != _lastPreview)
                    {
                        _lastPreview = previewOutcome.Text;
                        OnPartial?.Invoke(previewOutcome.Text);
                    }
                }
                if (_buffer is { } activeBuffer)
                {
                    CommitPausedPreviewIfReady(activeBuffer);
                }
                SchedulePreview(countSilenceSkip: false);
            });
        });
    }

    // 冷启动加载真实模型可能耗时十几秒（冷盘 / 慢机上更久）；每 100ms 探测一次，最多等 60s。
    // 此前是 20s：关闭预加载 + 冷盘首次按键的场景会在这条线上放弃，录音全丢（REVIEW_UX W-01 附带）。
    private const int MaxEngineWaitAttempts = 600;

    private void WaitForEngineThenFinalize(int attempt = 0)
    {
        if (_closed) return;

        // 加载已确定失败：立刻带真实原因收尾，不再空转（R2-2）。
        var loadError = _engineLoadError?.Invoke();
        if (loadError is not null)
        {
            _isFinalizing = false;
            OnError?.Invoke(loadError);
            return;
        }

        if (attempt >= MaxEngineWaitAttempts)
        {
            _isFinalizing = false;
            OnError?.Invoke(L10n.T("识别引擎加载超时，请稍后重试"));
            return;
        }

        if (attempt >= EngineWaitNoticeAttempts && !_engineWaitNotified)
        {
            _engineWaitNotified = true;
            OnEngineWait?.Invoke(true);
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(100).ConfigureAwait(false);
            _post(() =>
            {
                if (_closed) return;
                EnsureBufferIfPossible();
                if (_buffer is not null)
                {
                    if (_engineWaitStartedAt is { } waitStart)
                    {
                        Timings.EngineWaitTicks = _getTimestamp() - waitStart;
                    }
                    if (_engineWaitNotified)
                    {
                        _engineWaitNotified = false;
                        OnEngineWait?.Invoke(false);
                    }
                    RunFinalize(_buffer);
                }
                else
                {
                    WaitForEngineThenFinalize(attempt + 1);
                }
            });
        });
    }

    private void RunFinalize(RecognitionBuffer buffer)
    {
        // 看门狗从这里（推理真正开始）才计时：等引擎加载的那段时间不受它管，也就不必为了
        // 覆盖加载时长而放大推理超时（此前在 FinalizeStream 一进来就计时，两个预算互相挤占）。
        if (_finalizeWatchdog is { } timeout)
        {
            var cts = new CancellationTokenSource();
            _finalizeWatchdogCts = cts;
            _ = RunFinalizeWatchdogAsync(timeout, cts);
        }
        bool shouldCollectHints = _llmCorrector is not null;
        _pump.Post(() =>
        {
            if (_cancelled) return;
            // 松键时可能中止过一次预览（终止标志此时仍置位），终稿开跑前必须清掉。
            _engine?.ResetAbort();
            if (_cancelled) return;
            Timings.FinalizeRunStartedAt = _getTimestamp();
            RecognitionResult recognition = new("", Array.Empty<AcousticHint>());
            Exception? error = null;
            try
            {
                recognition = shouldCollectHints
                    ? buffer.FinalizeWithHints()
                    : new RecognitionResult(buffer.Finalize(), Array.Empty<AcousticHint>());
            }
            catch (Exception ex) { error = ex; }
            // 同在 AsrPump 上、紧跟终稿推理之后读取，不会被预览覆盖。
            var decodeStats = _engine?.LastDecodeStats;

            _post(() =>
            {
                if (_closed) return;
                _finalizeWatchdogCts?.Cancel();
                _finalizeWatchdogCts = null;
                if (decodeStats is { } stats)
                {
                    Timings.DecodeMode = stats.Mode;
                    Timings.HotwordHits = stats.HotwordHits;
                    Timings.DecodeTicks = stats.DecodeTicks;
                }

                if (error is not null)
                {
                    AppLog.Error("asr", $"离线复识别失败: {error}");
                    OnError?.Invoke(error.Message);
                    return;
                }
                Timings.AsrCompletedAt = _getTimestamp();
                CompleteWithAsrText(recognition.Text ?? "", recognition.Hints);
            });
        });
    }

    /// <summary>
    /// 拿到 ASR 原文后：先做词汇替换（VOC-7），若启用了 LLM 纠错，再把文本通过 OnPartial 顶到 HUD 上（让用户立刻看到
    /// 结果，纠错中不会像"卡住"），再异步纠错，最终以纠错结果调用 OnFinal。这一步在跨进程架构下
    /// 没有意义（要多一次网络往返），进程内是免费的。LLM 收到的是替换后的文本（有意放宽「LLM 输入保持 ASR 原貌」）。
    /// </summary>
    internal void CompleteWithAsrText(string asrText, IReadOnlyList<AcousticHint>? rawHints = null)
    {
        var text = _vocabulary.Apply(asrText);
        if (_llmCorrector is null || string.IsNullOrWhiteSpace(text))
        {
            Timings.LlmResult = AsrSessionTimings.LlmOutcome.Off;
            OnFinal?.Invoke(text);
            return;
        }

        var (activeHints, droppedByVocab) = _vocabulary.ReconcileHints(rawHints, text);
        Timings.AsrHintCount = activeHints.Count;
        if (_traceEnabled)
        {
            TraceDraft = new CorrectionTraceDraft
            {
                AsrRawText = asrText,
                AsrReplacedText = text,
                MarginThreshold = AcousticHintExtractor.Parameters.Default.MarginThreshold,
                RawHintsCount = rawHints?.Count ?? 0,
                DroppedByVocab = droppedByVocab,
                ActiveHints = activeHints,
                GlossaryCount = _vocabulary.Terms.Count,
            };
        }

        OnPartial?.Invoke(text);
        OnCorrectionStarted?.Invoke();
        Timings.LlmStartedAt = Stopwatch.GetTimestamp();
        _ = CorrectAndFinishAsync(text, activeHints);
    }

    /// <summary>
    /// 放弃等待 LLM 纠错：取消在飞的请求并以识别原文收尾。用户等纠错时最想要的往往就是"别等了，
    /// 直接用原文"；没有在纠错（尚未开始、已结束、会话已关闭）时什么也不做。
    /// </summary>
    public void SkipCorrection()
    {
        if (_closed || _correctionSkipped || _correctionCts is not { } cts) return;
        _correctionSkipped = true;
        CancelCorrectionDeltaFlush();
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void CancelCorrectionDeltaFlush()
    {
        var cts = _correctionDeltaFlushCts;
        _correctionDeltaFlushCts = null;
        _pendingCorrectionDelta = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void DeliverCorrectionDeltaOnUi(string deltaText, CancellationTokenSource activeCorrectionCts)
    {
        if (_closed || _correctionSkipped || !ReferenceEquals(_correctionCts, activeCorrectionCts)) return;
        var now = _getTimestamp();
        var elapsed = _lastCorrectionDeltaAt == 0 ? CorrectionDeltaMinIntervalTicks : (now - _lastCorrectionDeltaAt);
        if (elapsed >= CorrectionDeltaMinIntervalTicks)
        {
            CancelCorrectionDeltaFlush();
            _lastCorrectionDeltaAt = now;
            OnCorrectionPartial?.Invoke(deltaText);
            return;
        }
        _pendingCorrectionDelta = deltaText;
        if (_correctionDeltaFlushCts is not null) return;
        double waitMs = Math.Max(1.0, (CorrectionDeltaMinIntervalTicks - elapsed) * 1000.0 / Stopwatch.Frequency);
        var flushCts = CancellationTokenSource.CreateLinkedTokenSource(activeCorrectionCts.Token);
        _correctionDeltaFlushCts = flushCts;
        _ = RunCorrectionDeltaFlushAsync(TimeSpan.FromMilliseconds(waitMs), flushCts, activeCorrectionCts);
    }

    private async Task RunCorrectionDeltaFlushAsync(TimeSpan delay, CancellationTokenSource flushCts, CancellationTokenSource activeCorrectionCts)
    {
        try { await Task.Delay(delay, flushCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }

        _post(() =>
        {
            if (_closed || _correctionSkipped || !ReferenceEquals(_correctionDeltaFlushCts, flushCts)
                || !ReferenceEquals(_correctionCts, activeCorrectionCts)) return;
            _correctionDeltaFlushCts = null;
            flushCts.Dispose();
            if (_pendingCorrectionDelta is { } latest)
            {
                _pendingCorrectionDelta = null;
                _lastCorrectionDeltaAt = _getTimestamp();
                OnCorrectionPartial?.Invoke(latest);
            }
        });
    }

    private async Task CorrectAndFinishAsync(string text, IReadOnlyList<AcousticHint> activeHints)
    {
        LlmCorrector.CorrectionReport report;
        var correctionCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        _correctionCts = correctionCts;
        _lastCorrectionDeltaAt = 0;
        _pendingCorrectionDelta = null;
        try
        {
            report = await _llmCorrector!.CorrectWithReportAsync(
                text,
                _vocabulary.Terms,
                activeHints,
                _scene,
                delta => _post(() => DeliverCorrectionDeltaOnUi(delta, correctionCts)),
                correctionCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (!_correctionSkipped || _closed) return; // 会话已取消：丢弃迟到的纠错结果。
            Timings.LlmCompletedAt = Stopwatch.GetTimestamp();
            Timings.LlmResult = AsrSessionTimings.LlmOutcome.Skipped;
            OnFinal?.Invoke(text);
            return;
        }
        finally
        {
            CancelCorrectionDeltaFlush();
            _correctionCts = null;
            correctionCts.Dispose();
        }
        if (_closed) return;
        Timings.LlmCompletedAt = Stopwatch.GetTimestamp();
        Timings.LlmRetriedWithoutThinking = report.Thinking == LlmCorrector.ThinkingParameterUsage.RejectedThenOmitted;
        if (TraceDraft is { } draft)
        {
            draft.TokenUsage = report.TokenUsage;
            draft.ThinkingParameter = report.Thinking;
            draft.FallbackReason = report.FallbackReason;
            if (!report.Outcome.DidFallBack) draft.LlmOutputText = report.Outcome.Text;
        }
        if (report.Outcome.DidFallBack)
        {
            Timings.LlmResult = AsrSessionTimings.LlmOutcome.FellBack;
            // 控制器据此在成功提示上附带"已使用识别原文"的说明（InsertedWithCorrectionFallback）；
            // 这条 warning 本身会被随后的成功提示覆盖，只作即时反馈。
            OnWarning?.Invoke(L10n.T("智能纠错未成功，已使用识别原文"));
        }
        else
        {
            Timings.LlmResult = AsrSessionTimings.LlmOutcome.Corrected;
            // 上屏前把纠错后的文本经 OnPartial 顶到 HUD：正常情况下插入很快、一闪而过；插入被推迟
            // 或降级为复制时，这正是用户校对"纠错改了什么"的唯一窗口（此前只能看到 ASR 原文）。
            OnPartial?.Invoke(report.Outcome.Text);
        }
        OnFinal?.Invoke(report.Outcome.Text);
    }
}
