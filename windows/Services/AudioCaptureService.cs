using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using VoiceTyper.Core;
using VoiceTyper.Support;

namespace VoiceTyper.Services;

internal enum AudioStartFailureKind
{
    /// <summary>系统隐私设置或 COM 层拒绝访问麦克风。</summary>
    AccessDenied,
    /// <summary>没有可用的输入设备。</summary>
    NoDevice,
    /// <summary>设备存在但打开 / 初始化失败（含不支持的声道数）。</summary>
    DeviceFailure,
}

internal sealed class AudioStartException : Exception
{
    public AudioStartFailureKind Kind { get; }
    public bool IsAccessDenied => Kind == AudioStartFailureKind.AccessDenied;

    public AudioStartException(string message, AudioStartFailureKind kind, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
    }
}

/// <summary>一次异步启动（<see cref="IAudioCapturing.BeginStart"/>）的结局。</summary>
internal abstract record AudioStartResult
{
    public sealed record Started(AudioStartTimings Timings) : AudioStartResult;
    /// <summary>启动完成前调用方已经撤销（<see cref="IAudioCapturing.StopWithoutResult"/>）。</summary>
    public sealed record Cancelled : AudioStartResult;
    public sealed record Failed(AudioStartException Error) : AudioStartResult;
}

/// <summary>
/// 打开麦克风的分段耗时（<see cref="Stopwatch"/> tick），并入听写耗时摘要。只允许数字与布尔
/// （<c>DictationMetricsTests</c> 用反射钉死）。
/// </summary>
internal sealed class AudioStartTimings
{
    /// <summary>发起启动到控制线程开始处理：控制线程正忙（例如设备变化后的预解析）时才不为 0。</summary>
    public long QueueTicks;
    /// <summary>选定并打开输入端点（枚举设备、读端点属性；命中缓存或热态时接近 0）。</summary>
    public long ResolveTicks;
    /// <summary>激活 IAudioClient 并读取混音格式（命中预激活缓存或热态时为 0）。</summary>
    public long ActivateTicks;
    /// <summary>IAudioClient.Initialize + Start 与采集线程启动（命中 15 秒热保持时为 0）。</summary>
    public long InitTicks;
    /// <summary>输入端点是否命中缓存（见 <see cref="AudioCaptureService.PrepareInput"/>）。</summary>
    public bool DeviceCached;
    /// <summary>是否命中 15 秒连续听写热保持（无需重新 Initialize/Start）。</summary>
    public bool WarmReused;
    /// <summary>是否命中空闲预激活的 IAudioClient（零指示灯预热）。</summary>
    public bool PrewarmedActivated;
}

/// <summary>
/// 流式录音服务（直接薄封装 WASAPI <see cref="AudioClient"/> / <see cref="AudioCaptureClient"/>）。
/// 录音期间每凑满 200ms（3200 个 16kHz float32 样本）通过 <see cref="OnChunk"/> 发出；
/// 停止时将剩余尾音通过 <see cref="OnTailChunk"/> 发出。
///
/// <b>三级低延迟就绪阶梯</b>：
/// <list type="number">
/// <item>端点缓存（<see cref="_resolved"/>）：通过 <see cref="IMMNotificationClient"/> 监听设备拓扑变化，省去枚举；</item>
/// <item>零指示灯预激活（<see cref="_prewarmed"/>）：空闲或选区探测并行期间提前完成 <see cref="MMDevice"/> 打开与
///   <c>IAudioClient</c> 激活（绝不调用 <c>Initialize</c>/<c>Start</c>，绝不点亮麦克风灯）；</item>
/// <item>20ms 低延迟共享缓冲 + 可选 15 秒连续听写热保持：正常听写结束后可保持采集流 15 秒（期间仅直接丢弃包、
///   绝不拷贝或缓存任何音频样本，严格无 Pre-roll），避免 Windows 声卡空闲 ~10 秒进 D3 休眠造成连续说话开头漏字；
///   取消 / 误触 / 手势作废 / 锁屏 / 睡眠 / 暂停 / 麦克风测试 / 设备变更 / 超时均立即彻底释放。</item>
/// </list>
///
/// <b>控制线程</b>：所有 WASAPI COM 对象的解析、激活、初始化、启停、热保持过期与释放，全部串行在专用 MTA 线程
/// <see cref="_controlThread"/> 上执行，不占用 UI 线程，也消除跨线程竞态。
///
/// <see cref="_lock"/> 同时保护 <see cref="_running"/>、<see cref="_chunker"/> 与启动撤销标记，保证投递到
/// <see cref="_deliveryQueue"/> 的 chunk 与 tail 严格有序。这把锁不在任何 WASAPI 调用期间持有。
/// </summary>
internal sealed class AudioCaptureService : IAudioCapturing
{
    /// <summary>默认连续听写热保持窗口（15 秒）。</summary>
    internal static readonly TimeSpan DefaultKeepWarmDuration = TimeSpan.FromSeconds(15);

    /// <summary>共享模式目标低延迟缓冲时长：20ms（200,000 × 100ns），替代 NAudio WasapiCapture 默认 100ms。</summary>
    private const long TargetSharedBufferDurationHns = 200_000;
    /// <summary>驱动拒绝 20ms 与 0（引擎默认）时的保守兜底缓冲时长（100ms）。</summary>
    private const long FallbackSharedBufferDurationHns = 1_000_000;
    /// <summary>采集线程等待事件超时（ms）：兼顾无信号虚拟驱动的兜底拉取与低唤醒开销。</summary>
    private const int CaptureWaitTimeoutMs = 20;

    public Action<byte[]>? OnChunk { get; set; }
    public Action<byte[]>? OnTailChunk { get; set; }
    /// <summary>
    /// 录音期间输入设备变化（拔麦克风、切换音频设备等）导致本次录音被迫结束时触发一次。
    /// 已采到的音频仍会通过 <see cref="OnTailChunk"/>（本回调触发前已同步投递）正常交给当前会话
    /// 完成识别；这里只做"可见告知"，不做自动重建/自动恢复。在 UI 线程触发。
    /// </summary>
    public Action? OnDeviceChanged { get; set; }

    /// <summary>录音期间的实时线性 RMS 电平，约每 30ms 一次，在音频线程触发（调用方须自行回到 UI 线程）。</summary>
    public Action<float>? OnLevel { get; set; }

    /// <summary>本次录音实际使用的输入设备；启动成功后才有值，停止后保留到下次启动（供收尾日志读取）。</summary>
    public ActiveInputDevice? ActiveDevice { get; private set; }

    public int ChunkSamples { get; } = AppConstants.ChunkSamples;

    private readonly bool _keepWarmEnabled;
    private readonly TimeSpan _keepWarmDuration;

    private readonly object _lock = new();
    /// <summary>当前正在录音的采集上下文；<see cref="_lock"/> 保护。</summary>
    private CaptureContext? _current;
    private WaveFormat? _captureFormat;
    private AudioChunker _chunker;
    private bool _running;
    /// <summary><see cref="Stop"/> 正在锁外排空在途重采样尾音期间置 true，防止重入。<see cref="_lock"/> 保护。</summary>
    private bool _stopping;
    /// <summary>每次 <see cref="BeginStart"/> 递增；<see cref="_lock"/> 保护。</summary>
    private long _startGeneration;
    /// <summary>尚未完成、也未被撤销的那次启动的代号，0 表示没有。<see cref="_lock"/> 保护。</summary>
    private long _pendingStart;

    /// <summary>"stop() 之后的迟到样本"丢帧计数：锁外并发停麦时的正常现象，不代表出错。</summary>
    private int _droppedNotRunningCount;

    /// <summary>串行投递队列：保证 OnChunk 与 OnTailChunk 的相对顺序与 <see cref="_lock"/> 临界区一致。</summary>
    private readonly BlockingCollection<Action> _deliveryQueue = new();
    private readonly Thread _deliveryThread;

    /// <summary>控制线程的任务队列（MTA，串行执行全部 WASAPI COM 生命周期）。</summary>
    private readonly BlockingCollection<Action> _controlQueue = new();
    private readonly Thread _controlThread;
    private bool _disposed;

    // ─── 以下字段只在控制线程上访问 ─────────────────────────────
    private MMDeviceEnumerator? _enumerator;
    private DeviceNotificationClient? _notificationClient;
    /// <summary>端点通知注册成功才允许缓存：收不到拓扑变化就无从知道缓存何时过期。</summary>
    private bool _cacheEnabled;
    private ResolvedInput? _resolved;
    private int _resolvedTopologyVersion;
    /// <summary>最近一次预解析 / 启动所用的策略；拓扑变化后按它在后台重新预解析。</summary>
    private AudioInputPolicy? _preparedPolicy;
    /// <summary>零指示灯预激活的设备与 IAudioClient（仅 Activate + MixFormat，未 Initialize/Start）。</summary>
    private PrewarmedHandle? _prewarmed;
    /// <summary>15 秒连续听写热保持中的采集流（Capturing == false，不拷贝也不缓存音频）。</summary>
    private CaptureContext? _warmSession;
    private long _warmGeneration;
    private System.Threading.Timer? _warmTimer;

    // ─── 跨线程（端点通知在任意 COM 线程触发）─────────────────────
    private int _topologyVersion;
    private int _refreshQueued;

    /// <summary>某一策略解析出的端点 ID 与描述（设备名、传输类型）。</summary>
    private sealed record ResolvedInput(AudioInputPolicy Policy, string DeviceId, ActiveInputDevice Device);

    /// <summary>仅完成 Activate + MixFormat 的预热句柄（零麦克风指示灯），只在控制线程访问。</summary>
    private sealed class PrewarmedHandle : IDisposable
    {
        public required AudioInputPolicy Policy { get; init; }
        public required string DeviceId { get; init; }
        public required ActiveInputDevice DeviceInfo { get; init; }
        public required int TopologyVersion { get; init; }
        public required MMDevice Device { get; init; }
        public required AudioClient AudioClient { get; init; }
        /// <summary>WASAPI 原始混音格式（多为 <see cref="WaveFormatExtensible"/>），供 <see cref="AudioClient.Initialize"/> 原样传入。</summary>
        public required WaveFormat MixFormat { get; init; }
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { AudioClient.Dispose(); }
            catch (Exception ex) { AppLog.Debug("audio", $"释放预激活 AudioClient 异常: {ex.Message}"); }
            try { Device.Dispose(); }
            catch (Exception ex) { AppLog.Debug("audio", $"释放预激活设备异常: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 单次采集流的 COM 资源、事件句柄、高优先级采集线程与重采样管线。
    /// 启用 15 秒热保持时，同一实例可在连续多次听写间复用：热保持期间 <see cref="Capturing"/> 为 false，
    /// 采集线程直接丢弃硬件包，不拷贝也不缓存任何音频样本。
    /// </summary>
    private sealed class CaptureContext
    {
        public AudioInputPolicy Policy { get; }
        public int TopologyVersion { get; }
        public ActiveInputDevice DeviceInfo { get; }
        public MMDevice Device { get; }
        public AudioClient AudioClient { get; }
        public AudioCaptureClient CaptureClient { get; }
        public WaveFormat Format { get; }
        public AutoResetEvent DataEvent { get; }
        public ManualResetEventSlim StopEvent { get; }
        public Thread? CaptureThread { get; set; }

        /// <summary>保护重采样管线的重置与读取；采集线程仅在 <see cref="Capturing"/> 为 true 时获取。</summary>
        public readonly object PipelineLock = new();
        public BufferedWaveProvider Input { get; }
        private readonly ISampleProvider _monoSource;
        private readonly MultichannelToMonoSampleProvider? _downmixer;
        public ISampleProvider Resampled { get; private set; }

        /// <summary>true = 正在录入当前听写；false = 处于热保持待命或已停止（采集线程直接丢弃包，零拷贝）。</summary>
        public volatile bool Capturing;
        private int _stopRequested;
        private int _threadExited;
        private int _released;

        public CaptureContext(
            AudioInputPolicy policy,
            int topologyVersion,
            ActiveInputDevice deviceInfo,
            MMDevice device,
            AudioClient audioClient,
            AudioCaptureClient captureClient,
            WaveFormat format,
            AutoResetEvent dataEvent,
            ManualResetEventSlim stopEvent,
            BufferedWaveProvider input,
            ISampleProvider monoSource,
            MultichannelToMonoSampleProvider? downmixer,
            ISampleProvider resampled)
        {
            Policy = policy;
            TopologyVersion = topologyVersion;
            DeviceInfo = deviceInfo;
            Device = device;
            AudioClient = audioClient;
            CaptureClient = captureClient;
            Format = format;
            DataEvent = dataEvent;
            StopEvent = stopEvent;
            Input = input;
            _monoSource = monoSource;
            _downmixer = downmixer;
            Resampled = resampled;
        }

        public bool IsStopRequested => Volatile.Read(ref _stopRequested) != 0;
        public bool IsReleased => Volatile.Read(ref _released) != 0;
        public bool IsCaptureThreadAlive => Volatile.Read(ref _threadExited) == 0 && CaptureThread is { IsAlive: true };

        public void MarkThreadExited() => Volatile.Write(ref _threadExited, 1);

        public void RequestStop()
        {
            Capturing = false;
            if (Interlocked.Exchange(ref _stopRequested, 1) == 0)
            {
                try { StopEvent.Set(); } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>热保持复用到新一轮听写前清空残留输入并复用下混器，同时重建重采样器以清除滤波器状态。</summary>
        public void ResetPipeline()
        {
            lock (PipelineLock)
            {
                Input.ClearBuffer();
                _downmixer?.ResetBufferOnly();
                Resampled = BuildResampler(_monoSource);
            }
        }

        /// <summary>停止流、等待采集线程退出并释放全部 COM 与内核句柄；幂等。仅在控制线程调用。</summary>
        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            RequestStop();
            try { AudioClient.Stop(); }
            catch (Exception ex) { AppLog.Debug("audio", $"AudioClient.Stop 异常: {ex.Message}"); }

            var thread = CaptureThread;
            if (thread is not null && !ReferenceEquals(thread, Thread.CurrentThread))
            {
                if (!thread.Join(TimeSpan.FromMilliseconds(1500)))
                {
                    AppLog.Warn("audio", "音频采集线程 1.5 秒内未退出，跳过句柄释放避免竞态");
                    return;
                }
            }

            try { CaptureClient.Dispose(); }
            catch (Exception ex) { AppLog.Warn("audio", $"释放 AudioCaptureClient 异常: {ex.Message}"); }
            try { AudioClient.Dispose(); }
            catch (Exception ex) { AppLog.Warn("audio", $"释放 AudioClient 异常: {ex.Message}"); }
            try { Device.Dispose(); }
            catch (Exception ex) { AppLog.Warn("audio", $"释放设备异常: {ex.Message}"); }
            try { DataEvent.Dispose(); } catch { }
            try { StopEvent.Dispose(); } catch { }
        }
    }

    /// <summary>端点拓扑变化通知。在任意 COM 线程触发，只作废缓存，不得在回调里回调枚举器。</summary>
    private sealed class DeviceNotificationClient : IMMNotificationClient
    {
        private readonly Action _changed;
        public DeviceNotificationClient(Action changed) => _changed = changed;
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _changed();
        public void OnDeviceAdded(string pwstrDeviceId) => _changed();
        public void OnDeviceRemoved(string deviceId) => _changed();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            // 输入和自动策略的输出端点均只查询 Console。通话角色单独变化无需拆掉热保持流。
            if (role == Role.Console) _changed();
        }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    public bool IsRunning
    {
        get { lock (_lock) return _running; }
    }

    public AudioCaptureService(bool keepWarm = false, TimeSpan? keepWarmDuration = null)
    {
        _keepWarmEnabled = keepWarm;
        _keepWarmDuration = keepWarmDuration is { } d && d > TimeSpan.Zero ? d : DefaultKeepWarmDuration;
        _chunker = new AudioChunker(ChunkSamples);
        _deliveryThread = new Thread(RunDeliveryLoop) { IsBackground = true, Name = "VoiceTyper.AudioDelivery" };
        _deliveryThread.Start();
        // WASAPI 推荐在 MTA 中使用；UI 线程是 STA。
        _controlThread = new Thread(RunControlLoop) { IsBackground = true, Name = "VoiceTyper.AudioControl" };
        _controlThread.SetApartmentState(ApartmentState.MTA);
        _controlThread.Start();
    }

    // ─── 预解析 / 预激活 / 启动 ──────────────────────────────────

    /// <summary>
    /// 在控制线程上提前解析输入端点并预激活 <see cref="AudioClient"/>（绝不 Initialize/Start、不点亮麦克风指示灯）。
    /// 空闲时调用，让按下热键时省掉设备枚举与 COM 激活。
    /// </summary>
    public void PrepareInput(AudioInputPolicy policy) => EnqueueControl(() => PrepareOnControlThread(policy));

    /// <summary>
    /// 与选区探测（L1/L2）并行预热设备与 <see cref="AudioClient"/>；若已有热保持流或预激活句柄则立即短路。
    /// 绝不开启录音流、不点亮麦克风指示灯，严守「拒止不开麦」不变量。
    /// </summary>
    public void PrewarmForStart(AudioInputPolicy policy) => EnqueueControl(() => PrewarmForStartOnControlThread(policy));

    /// <summary>立即释放 15 秒热保持中的空闲麦克风流（锁屏、暂停、麦克风测试、退出时调用）。</summary>
    public void ReleaseWarmSession() => EnqueueControl(ReleaseWarmOnControlThread);

    /// <summary>
    /// 异步打开麦克风。<paramref name="completed"/> 恰好触发一次，在控制线程上（队列已关闭时在调用线程上），
    /// 调用方须自行回到 UI 线程。完成前调用 <see cref="StopWithoutResult"/> 或 <see cref="Stop"/> 会撤销本次启动。
    /// </summary>
    public void BeginStart(AudioInputPolicy policy, Action<AudioStartResult> completed)
    {
        var requestedAt = Stopwatch.GetTimestamp();
        long generation;
        lock (_lock)
        {
            generation = ++_startGeneration;
            _pendingStart = generation;
        }
        if (EnqueueControl(() => RunStart(policy, generation, requestedAt, completed))) return;

        lock (_lock)
        {
            if (_pendingStart == generation) _pendingStart = 0;
        }
        completed(new AudioStartResult.Failed(new AudioStartException(L10n.T("开始录音失败"), AudioStartFailureKind.DeviceFailure)));
    }

    /// <summary>同步打开的等待上限：正常 0.01~1.2s；驱动卡在 IAudioClient 初始化里时不能让调用方永远挂着。</summary>
    internal static readonly TimeSpan SyncStartTimeout = TimeSpan.FromSeconds(8);

    /// <summary>同步打开麦克风，阻塞调用线程直到完成或超时。只供不在 UI 线程上的一次性探测使用（<see cref="Core.MicPermissionProbe"/>）。</summary>
    public void Start(AudioInputPolicy policy)
    {
        var done = new ManualResetEventSlim();
        AudioStartResult? result = null;
        BeginStart(policy, r =>
        {
            result = r;
            done.Set();
        });
        if (!done.Wait(SyncStartTimeout))
        {
            StopWithoutResult();
            throw new AudioStartException(L10n.F("打开麦克风超时（{0:F0}s 无响应）", SyncStartTimeout.TotalSeconds),
                AudioStartFailureKind.DeviceFailure);
        }
        if (result is AudioStartResult.Failed failed) ExceptionDispatchInfo.Capture(failed.Error).Throw();
    }

    private bool IsPending(long generation)
    {
        lock (_lock) return _pendingStart == generation;
    }

    private void RunStart(AudioInputPolicy policy, long generation, long requestedAt, Action<AudioStartResult> completed)
    {
        var timings = new AudioStartTimings { QueueTicks = Stopwatch.GetTimestamp() - requestedAt };
        AudioStartResult result;
        try
        {
            result = StartOnControlThread(policy, generation, timings);
        }
        catch (AudioStartException ex)
        {
            result = new AudioStartResult.Failed(ex);
        }
        catch (Exception ex)
        {
            result = new AudioStartResult.Failed(new AudioStartException(L10n.F("启动录音失败: {0}", ex.Message), AudioStartFailureKind.DeviceFailure, ex));
        }

        lock (_lock)
        {
            if (_pendingStart == generation) _pendingStart = 0;
        }

        if (result is AudioStartResult.Started)
        {
            AppLog.Info("audio", $"录音启动: format={_captureFormat}, transport={ActiveDevice?.Transport.LogName() ?? "-"}{(ActiveDevice?.SwitchedByAuto == true ? "*" : "")}, "
                + $"warm={(timings.WarmReused ? 1 : 0)} prewarm={(timings.PrewarmedActivated ? 1 : 0)} "
                + $"queue={Ms(timings.QueueTicks)}ms resolve={Ms(timings.ResolveTicks)}ms{(timings.DeviceCached ? "(cached)" : "")} "
                + $"activate={Ms(timings.ActivateTicks)}ms init={Ms(timings.InitTicks)}ms");
        }

        try { completed(result); }
        catch (Exception ex) { AppLog.Error("audio", "录音启动完成回调异常", ex); }
    }

    private static long Ms(long ticks) => (long)(ticks * 1000.0 / Stopwatch.Frequency);

    // 热保持与新开流使用同一提交点。撤销启动后的 Stop、Join 和 COM 释放必须留在锁外。
    private bool TryBeginCapture(CaptureContext ctx, long generation)
    {
        lock (_lock)
        {
            if (_pendingStart != generation) return false;
            _captureFormat = ctx.Format;
            _chunker = new AudioChunker(ChunkSamples);
            _droppedNotRunningCount = 0;
            _lastLevelTicks = 0;
            _pendingPeakLevel = 0;
            _current = ctx;
            _running = true;
            _stopping = false;
            ctx.Capturing = true;
            return true;
        }
    }

    private AudioStartResult StartOnControlThread(AudioInputPolicy policy, long generation, AudioStartTimings timings)
    {
        if (!IsPending(generation)) return new AudioStartResult.Cancelled();
        lock (_lock)
        {
            if (_running) return new AudioStartResult.Started(timings);
        }

        _preparedPolicy = policy;
        var currentVersion = Volatile.Read(ref _topologyVersion);

        // ─── 1. 极速路径：复用 15 秒连续听写热保持流（0ms Initialize/Start）───
        if (_warmSession is { } warm)
        {
            CancelWarmTimerOnControlThread();
            if (!warm.IsReleased
                && warm.IsCaptureThreadAlive
                && warm.Policy == policy
                && warm.TopologyVersion == currentVersion)
            {
                _warmSession = null;
                ActiveDevice = warm.DeviceInfo;
                warm.ResetPipeline();

                if (!TryBeginCapture(warm, generation))
                {
                    warm.Release();
                    return new AudioStartResult.Cancelled();
                }
                timings.DeviceCached = true;
                timings.WarmReused = true;
                return IsPending(generation) ? new AudioStartResult.Started(timings) : new AudioStartResult.Cancelled();
            }

            // 策略或拓扑已变化，释放旧热保持流再重新打开。
            _warmSession = null;
            warm.Release();
        }

        // ─── 2. 次快路径：复用零指示灯预激活的 MMDevice + AudioClient ───
        MMDevice? device = null;
        AudioClient? audioClient = null;
        WaveFormat? mixFormat = null;
        ActiveInputDevice? deviceInfo = null;

        if (_prewarmed is { } pre)
        {
            _prewarmed = null;
            if (pre.Policy == policy && pre.TopologyVersion == currentVersion)
            {
                try
                {
                    if (pre.Device.State == DeviceState.Active)
                    {
                        device = pre.Device;
                        audioClient = pre.AudioClient;
                        mixFormat = pre.MixFormat;
                        deviceInfo = pre.DeviceInfo;
                        timings.DeviceCached = true;
                        timings.PrewarmedActivated = true;
                    }
                    else
                    {
                        pre.Dispose();
                    }
                }
                catch
                {
                    pre.Dispose();
                }
            }
            else
            {
                pre.Dispose();
            }
        }

        // ─── 3. 常规路径：解析输入端点 + 激活 AudioClient ───
        if (device is null || audioClient is null || mixFormat is null || deviceInfo is null)
        {
            var resolveStartedAt = Stopwatch.GetTimestamp();
            try
            {
                (device, deviceInfo, timings.DeviceCached) = OpenInputDevice(policy);
            }
            catch (COMException ex) when ((uint)ex.HResult == 0x80070005u)
            {
                throw new AudioStartException(L10n.T("麦克风访问被拒绝，请在 Windows 设置中允许应用访问麦克风"), AudioStartFailureKind.AccessDenied, ex);
            }
            catch (Exception ex)
            {
                throw new AudioStartException(L10n.T("未找到可用麦克风设备"), AudioStartFailureKind.NoDevice, ex);
            }
            timings.ResolveTicks = Stopwatch.GetTimestamp() - resolveStartedAt;

            var activateStartedAt = Stopwatch.GetTimestamp();
            try
            {
                audioClient = device.AudioClient;
                mixFormat = audioClient.MixFormat;
            }
            catch (COMException ex) when ((uint)ex.HResult == 0x80070005u)
            {
                device.Dispose();
                throw new AudioStartException(L10n.T("麦克风访问被拒绝，请在 Windows 设置中允许应用访问麦克风"), AudioStartFailureKind.AccessDenied, ex);
            }
            catch (Exception ex)
            {
                device.Dispose();
                throw new AudioStartException(L10n.F("启动录音失败: {0}", $"{ex.Message} (0x{ex.HResult:X8})"),
                    AudioStartFailureKind.DeviceFailure, ex);
            }
            timings.ActivateTicks = Stopwatch.GetTimestamp() - activateStartedAt;
        }

        ActiveDevice = deviceInfo;

        CaptureContext? created = null;
        AutoResetEvent? dataEvent = null;
        ManualResetEventSlim? stopEvent = null;
        AudioCaptureClient? captureClient = null;
        try
        {
            var input = CreateInputBuffer(mixFormat);
            var sampleFormat = input.WaveFormat;
            var (monoSource, downmixer, resampled) = BuildResamplingPipeline(input, sampleFormat.Channels);

            var initStartedAt = Stopwatch.GetTimestamp();
            dataEvent = new AutoResetEvent(false);
            stopEvent = new ManualResetEventSlim(false);
            // WASAPI 共享模式初始化必须传入原始 MixFormat（通常为 WaveFormatExtensible），
            // 采样与重采样链路则使用规整后的标准 WaveFormat（与 WasapiCapture.WaveFormat 一致）。
            InitializeSharedEventCapture(audioClient, mixFormat, dataEvent);
            captureClient = audioClient.AudioCaptureClient;

            var ctx = new CaptureContext(
                policy,
                currentVersion,
                deviceInfo,
                device,
                audioClient,
                captureClient,
                sampleFormat,
                dataEvent,
                stopEvent,
                input,
                monoSource,
                downmixer,
                resampled);
            created = ctx;
            // 所有权已移交 ctx，清空局部引用防止 catch 重复释放。
            dataEvent = null;
            stopEvent = null;
            captureClient = null;
            audioClient = null;

            if (!TryBeginCapture(ctx, generation))
            {
                created = null;
                ctx.Release();
                return new AudioStartResult.Cancelled();
            }
            ctx.AudioClient.Start();
            var thread = new Thread(() => RunCaptureLoop(ctx))
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "VoiceTyper.AudioCapture",
            };
            ctx.CaptureThread = thread;
            thread.Start();
            timings.InitTicks = Stopwatch.GetTimestamp() - initStartedAt;
        }
        catch (AudioStartException)
        {
            FailStart(created, device, audioClient, captureClient, dataEvent, stopEvent);
            throw;
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005u)
        {
            FailStart(created, device, audioClient, captureClient, dataEvent, stopEvent);
            throw new AudioStartException(L10n.T("麦克风访问被拒绝，请在 Windows 设置中允许应用访问麦克风"), AudioStartFailureKind.AccessDenied, ex);
        }
        catch (Exception ex)
        {
            FailStart(created, device, audioClient, captureClient, dataEvent, stopEvent);
            throw new AudioStartException(L10n.F("启动录音失败: {0}", $"{ex.Message} (0x{ex.HResult:X8})"),
                AudioStartFailureKind.DeviceFailure, ex);
        }

        return IsPending(generation) ? new AudioStartResult.Started(timings) : new AudioStartResult.Cancelled();
    }

    /// <summary>
    /// 以共享模式 + 事件驱动初始化 WASAPI 采集流：优先申请 20ms 低延迟缓冲（至少 2 倍引擎周期），
    /// 遇驱动兼容异常依次回退到 0（引擎默认）与 100ms，兼顾低延迟与驱动兼容性。
    /// </summary>
    private static void InitializeSharedEventCapture(AudioClient audioClient, WaveFormat format, AutoResetEvent dataEvent)
    {
        long preferredHns = TargetSharedBufferDurationHns;
        try
        {
            var defaultPeriod = audioClient.DefaultDevicePeriod;
            if (defaultPeriod > 0)
            {
                preferredHns = Math.Max(TargetSharedBufferDurationHns, defaultPeriod * 2);
            }
        }
        catch
        {
            // 部分虚拟声卡读取 DefaultDevicePeriod 可能失败，沿用 20ms 目标值。
        }

        var flags = AudioClientStreamFlags.EventCallback;
        try
        {
            audioClient.Initialize(AudioClientShareMode.Shared, flags, preferredHns, 0, format, Guid.Empty);
        }
        catch (COMException ex) when ((uint)ex.HResult != 0x80070005u)
        {
            AppLog.Debug("audio", $"20ms 缓冲初始化回退引擎默认周期 (0x{ex.HResult:X8})");
            try
            {
                audioClient.Initialize(AudioClientShareMode.Shared, flags, 0, 0, format, Guid.Empty);
            }
            catch (COMException ex2) when ((uint)ex2.HResult != 0x80070005u)
            {
                AppLog.Debug("audio", $"引擎默认周期初始化回退 100ms 缓冲 (0x{ex2.HResult:X8})");
                audioClient.Initialize(AudioClientShareMode.Shared, flags, FallbackSharedBufferDurationHns, 0, format, Guid.Empty);
            }
        }
        audioClient.SetEventHandle(dataEvent.SafeWaitHandle.DangerousGetHandle());
    }

    private void FailStart(
        CaptureContext? created,
        MMDevice device,
        AudioClient? audioClient,
        AudioCaptureClient? captureClient,
        AutoResetEvent? dataEvent,
        ManualResetEventSlim? stopEvent)
    {
        lock (_lock)
        {
            if (created is not null && ReferenceEquals(_current, created))
            {
                _running = false;
                _stopping = false;
                _current = null;
            }
        }
        _resolved = null;
        if (created is not null)
        {
            created.Release();
            return;
        }
        try { captureClient?.Dispose(); } catch { }
        try { audioClient?.Dispose(); } catch { }
        try { device.Dispose(); } catch { }
        try { dataEvent?.Dispose(); } catch { }
        try { stopEvent?.Dispose(); } catch { }
    }

    // ─── 采集线程主循环（高优先级、零分配 ArrayPool、热保持期零拷贝丢弃）─────

    private void RunCaptureLoop(CaptureContext ctx)
    {
        Exception? failure = null;
        var waitHandles = new WaitHandle[] { ctx.DataEvent, ctx.StopEvent.WaitHandle };
        int blockAlign = Math.Max(1, ctx.Format.BlockAlign);

        try
        {
            while (!ctx.IsStopRequested)
            {
                int signalled = WaitHandle.WaitAny(waitHandles, CaptureWaitTimeoutMs);
                if (signalled == 1 || ctx.IsStopRequested) break;

                DrainCapturePackets(ctx, blockAlign);
            }
        }
        catch (ObjectDisposedException)
        {
            // 正常退出竞态。
        }
        catch (Exception ex)
        {
            if (!ctx.IsStopRequested) failure = ex;
        }
        finally
        {
            ctx.MarkThreadExited();
        }

        if (failure is not null)
        {
            OnCaptureLoopFailed(ctx, failure);
        }
    }

    private void DrainCapturePackets(CaptureContext ctx, int blockAlign)
    {
        var captureClient = ctx.CaptureClient;
        int packetFrames = captureClient.GetNextPacketSize();
        while (packetFrames > 0 && !ctx.IsStopRequested)
        {
            IntPtr dataPtr = captureClient.GetBuffer(out int framesAvailable, out AudioClientBufferFlags flags);
            try
            {
                if (framesAvailable > 0 && ctx.Capturing)
                {
                    int byteCount = framesAvailable * blockAlign;
                    byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
                    try
                    {
                        if ((flags & AudioClientBufferFlags.Silent) != 0 || dataPtr == IntPtr.Zero)
                        {
                            Array.Clear(rented, 0, byteCount);
                        }
                        else
                        {
                            Marshal.Copy(dataPtr, rented, 0, byteCount);
                        }
                        ProcessCapturedBytes(ctx, rented, byteCount);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
                // 热保持期间 ctx.Capturing == false：不租借缓冲、不 Marshal.Copy、不进重采样，直接释放硬件包（严格无 Pre-roll）。
            }
            finally
            {
                captureClient.ReleaseBuffer(framesAvailable);
            }

            packetFrames = captureClient.GetNextPacketSize();
        }
    }

    private void ProcessCapturedBytes(CaptureContext ctx, byte[] buffer, int bytesRecorded)
    {
        if (bytesRecorded <= 0 || ctx.IsReleased || !ctx.Capturing) return;

        try
        {
            lock (ctx.PipelineLock)
            {
                if (!ctx.Capturing || ctx.IsReleased) return;
                ctx.Input.AddSamples(buffer, 0, bytesRecorded);
                // 常规采集按不触发上游短读的安全帧上限拉取，避免每 10ms 包误入 WDL EOS flush 分支截断滤波历史。
                int safeOutputFrames = ComputeSafeOutputFrames(ctx.Input.BufferedBytes, ctx.Format, AppConstants.TargetSampleRate);
                if (safeOutputFrames > 0)
                {
                    DrainResampled(ctx.Resampled, (samples, count) => AppendSamples(ctx, samples, count), safeOutputFrames);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("audio", "处理音频数据异常", ex);
        }
    }

    private void OnCaptureLoopFailed(CaptureContext ctx, Exception ex)
    {
        if (IsCurrentAndRunning(ctx))
        {
            AppLog.Warn("audio", $"音频设备意外停止（可能是设备被拔出/切换）: {ex.Message}");
            UiDispatcher.Post(() =>
            {
                HandleDeviceChangedDuringRecording(ctx);
                ReleaseStopped(ctx);
            });
            return;
        }

        // 热保持待命期间设备被拔出或重置：静默清理，不打扰用户。
        AppLog.Debug("audio", $"待命音频流结束（设备变更或休眠）: {ex.Message}");
        ReleaseStopped(ctx);
    }

    // ─── 输入端点解析、预激活与热保持管理（控制线程）──────────────

    private void PrepareOnControlThread(AudioInputPolicy policy)
    {
        try
        {
            var version = Volatile.Read(ref _topologyVersion);
            if (_prewarmed is { } existing && existing.Policy == policy && existing.TopologyVersion == version)
            {
                return;
            }

            var (device, info, _) = OpenInputDevice(policy);
            try
            {
                var audioClient = device.AudioClient;
                var mixFormat = audioClient.MixFormat;
                _prewarmed?.Dispose();
                _prewarmed = new PrewarmedHandle
                {
                    Policy = policy,
                    DeviceId = device.ID,
                    DeviceInfo = info,
                    TopologyVersion = version,
                    Device = device,
                    AudioClient = audioClient,
                    MixFormat = mixFormat,
                };
            }
            catch
            {
                device.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            // 预解析 / 预激活只是优化：失败时按下热键会再走完整路径，并在那里给出用户可见的错误。
            AppLog.Warn("audio", $"预解析输入设备失败，将在开始录音时重试: {ex.Message}");
        }
    }

    private void PrewarmForStartOnControlThread(AudioInputPolicy policy)
    {
        var version = Volatile.Read(ref _topologyVersion);
        if (_warmSession is { IsReleased: false } warm
            && warm.IsCaptureThreadAlive
            && warm.Policy == policy
            && warm.TopologyVersion == version)
        {
            return;
        }
        PrepareOnControlThread(policy);
    }

    private void EnterWarmStandbyOnControlThread(CaptureContext ctx)
    {
        if (_disposed
            || !_keepWarmEnabled
            || ctx.IsReleased
            || !ctx.IsCaptureThreadAlive
            || ctx.TopologyVersion != Volatile.Read(ref _topologyVersion))
        {
            ctx.Release();
            return;
        }

        if (_warmSession is not null && !ReferenceEquals(_warmSession, ctx))
        {
            _warmSession.Release();
        }
        _warmSession = ctx;
        var warmGen = ++_warmGeneration;
        CancelWarmTimerOnControlThread();
        _warmTimer = new System.Threading.Timer(
            _ => EnqueueControl(() => ExpireWarmSessionOnControlThread(ctx, warmGen)),
            null,
            _keepWarmDuration,
            Timeout.InfiniteTimeSpan);
        AppLog.Debug("audio", $"麦克风进入 {_keepWarmDuration.TotalSeconds:F0}s 连续听写热保持待命（不缓存音频）");
    }

    private void ExpireWarmSessionOnControlThread(CaptureContext expected, long expectedGen)
    {
        if (expectedGen != _warmGeneration || !ReferenceEquals(_warmSession, expected)) return;
        CancelWarmTimerOnControlThread();
        _warmSession = null;
        expected.Release();
        AppLog.Debug("audio", "麦克风 15s 热保持到期，已释放");
        // 顺手恢复零指示灯预激活句柄，让下一轮冷启动依旧省掉 Resolve + Activate。
        if (!_disposed && _preparedPolicy is { } policy)
        {
            PrepareOnControlThread(policy);
        }
    }

    private void ReleaseWarmOnControlThread()
    {
        ++_warmGeneration;
        CancelWarmTimerOnControlThread();
        if (_warmSession is { } warm)
        {
            _warmSession = null;
            warm.Release();
        }
    }

    private void CancelWarmTimerOnControlThread()
    {
        var timer = _warmTimer;
        _warmTimer = null;
        try { timer?.Dispose(); } catch { }
    }

    private MMDeviceEnumerator EnsureEnumerator()
    {
        if (_enumerator is not null) return _enumerator;
        var enumerator = new MMDeviceEnumerator();
        var client = new DeviceNotificationClient(OnDeviceTopologyChanged);
        try
        {
            var hr = enumerator.RegisterEndpointNotificationCallback(client);
            if (hr == 0)
            {
                _notificationClient = client;
                _cacheEnabled = true;
            }
            else
            {
                AppLog.Warn("audio", $"注册音频端点变化通知失败 (0x{hr:X8})，输入设备缓存停用");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("audio", $"注册音频端点变化通知失败，输入设备缓存停用: {ex.Message}");
        }
        _enumerator = enumerator;
        return enumerator;
    }

    /// <inheritdoc cref="IAudioCapturing.InvalidateInput"/>
    public void InvalidateInput() => OnDeviceTopologyChanged();

    /// <summary>端点通知回调（任意 COM 线程）：作废缓存与热保持流，并合并成一次后台重新预解析。</summary>
    private void OnDeviceTopologyChanged()
    {
        Interlocked.Increment(ref _topologyVersion);
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
        {
            if (!EnqueueControl(RefreshPreparedInput)) Volatile.Write(ref _refreshQueued, 0);
        }
    }

    private void RefreshPreparedInput()
    {
        Volatile.Write(ref _refreshQueued, 0);
        _prewarmed?.Dispose();
        _prewarmed = null;
        ReleaseWarmOnControlThread();
        if (_preparedPolicy is { } policy) PrepareOnControlThread(policy);
    }

    private (MMDevice Device, ActiveInputDevice Info, bool Cached) OpenInputDevice(AudioInputPolicy policy)
    {
        var enumerator = EnsureEnumerator();
        _preparedPolicy = policy;
        var version = Volatile.Read(ref _topologyVersion);

        if (_cacheEnabled && _resolved is { } hit && hit.Policy == policy && _resolvedTopologyVersion == version)
        {
            try
            {
                var device = enumerator.GetDevice(hit.DeviceId);
                if (device.State == DeviceState.Active) return (device, hit.Device, true);
                device.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Warn("audio", $"缓存的输入设备不可用，重新解析: {ex.Message}");
            }
            _resolved = null;
        }

        var (chosen, info) = ResolveInputDevice(enumerator, policy);
        _resolved = _cacheEnabled ? new ResolvedInput(policy, chosen.ID, info) : null;
        _resolvedTopologyVersion = version;
        return (chosen, info, false);
    }

    private static (MMDevice Device, ActiveInputDevice Info) ResolveInputDevice(MMDeviceEnumerator enumerator, AudioInputPolicy policy)
    {
        MMDevice systemDefault = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        try
        {
            IReadOnlyList<AudioDeviceInfo> devices = Array.Empty<AudioDeviceInfo>();
            var outputTransport = AudioTransport.Unknown;
            if (policy is not AudioInputPolicy.SystemDefault)
            {
                devices = AudioDeviceCatalog.ListCaptureDevices(enumerator);
                if (policy is AudioInputPolicy.Automatic) outputTransport = AudioDeviceCatalog.DefaultRenderTransport(enumerator);
            }

            var (deviceId, switchedByAuto) = AudioInputSelector.Resolve(policy, devices, systemDefault.ID, outputTransport);
            var chosen = systemDefault;
            if (deviceId is not null && deviceId != systemDefault.ID)
            {
                try
                {
                    chosen = enumerator.GetDevice(deviceId);
                }
                catch (Exception ex)
                {
                    AppLog.Warn("audio", $"打开指定输入设备失败，回落系统默认: {ex.Message}");
                    switchedByAuto = false;
                }
            }

            var info = AudioDeviceCatalog.Describe(chosen);
            if (!ReferenceEquals(chosen, systemDefault)) systemDefault.Dispose();
            return (chosen, new ActiveInputDevice(info.Name, info.Transport, switchedByAuto));
        }
        catch
        {
            systemDefault.Dispose();
            throw;
        }
    }

    // ─── 停止 ─────────────────────────────────────────────────────

    /// <summary>
    /// 正常结束录音，发出尾音帧。若开启连续听写热保持，保留采集流 15 秒待命（期间不缓存任何音频）；
    /// 否则立即释放设备与流。启动尚未完成时只撤销启动，不发尾音。
    /// </summary>
    public void Stop()
    {
        CaptureContext? ctx;
        lock (_lock)
        {
            _pendingStart = 0;
            if (!_running || _stopping) return;
            _stopping = true;
            ctx = _current;
        }

        if (ctx is not null)
        {
            // 先禁止采集线程开启新包重采样，再获取 PipelineLock 等待正在重采样的在途块写入 chunker，
            // 随后对残余输入与滤波器尾样本做最后一次完整拉取 flush。锁序严格为 PipelineLock → _lock，无死锁。
            ctx.Capturing = false;
            lock (ctx.PipelineLock)
            {
                if (!ctx.IsReleased)
                {
                    DrainResampled(ctx.Resampled, (samples, count) => AppendSamples(ctx, samples, count));
                }
            }
        }

        int tailLength;
        bool finalized = false;
        lock (_lock)
        {
            _stopping = false;
            if (_running && ReferenceEquals(_current, ctx))
            {
                _current = null;
                _running = false;
                tailLength = DrainAndEnqueueTailLocked();
                finalized = true;
            }
            else
            {
                tailLength = 0;
            }
        }

        if (!finalized) return;

        if (ctx is not null)
        {
            if (_keepWarmEnabled && !_disposed)
            {
                if (!EnqueueControl(() => EnterWarmStandbyOnControlThread(ctx))) ctx.Release();
            }
            else
            {
                if (!EnqueueControl(ctx.Release)) ctx.Release();
            }
        }

        LogDroppedBuffersIfAny();
        AppLog.Info("audio", $"录音停止，尾音 {tailLength} bytes");
    }

    /// <summary>不发出尾音直接终止（取消 / 误触 / 组合手势作废 / 错误清理）；绝不进入热保持，立即释放麦克风。</summary>
    public void StopWithoutResult()
    {
        CaptureContext? ctx;
        lock (_lock)
        {
            _pendingStart = 0;
            if (!_running) return;
            ctx = _current;
            _current = null;
            _running = false;
            _stopping = false;
            _chunker.Drain();
        }
        if (ctx is not null)
        {
            ctx.Capturing = false;
            if (!EnqueueControl(ctx.Release)) ctx.Release();
        }
        LogDroppedBuffersIfAny();
    }

    private void ReleaseStopped(CaptureContext ctx)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_current, ctx))
            {
                _current = null;
                _running = false;
                _stopping = false;
            }
        }
        if (!EnqueueControl(() =>
        {
            if (ReferenceEquals(_warmSession, ctx))
            {
                ++_warmGeneration;
                CancelWarmTimerOnControlThread();
                _warmSession = null;
            }
            ctx.Release();
        }))
        {
            ctx.Release();
        }
    }

    private bool IsCurrentAndRunning(CaptureContext ctx)
    {
        lock (_lock) return _running && ReferenceEquals(_current, ctx);
    }

    private int DrainAndEnqueueTailLocked()
    {
        var tail = _chunker.Drain();
        var handler = OnTailChunk;
        EnqueueDelivery(() => handler?.Invoke(tail));
        return tail.Length;
    }

    // ─── 重采样与分帧（测试与生产共用）────────────────────────────

    /// <summary>
    /// 将 WASAPI <see cref="AudioClient.MixFormat"/> 规整为 NAudio 采样管线可识别的标准格式：
    /// <see cref="WaveFormatExtensible"/>（Encoding=Extensible）必须原样用于 <see cref="AudioClient.Initialize"/>，
    /// 而 <see cref="BufferedWaveProvider"/> 经 <c>ToSampleProvider()</c> 仅接受标准 PCM / IEEE Float 编码。
    /// </summary>
    internal static WaveFormat NormalizeCaptureFormat(WaveFormat mixFormat) => mixFormat.AsStandardWaveFormat();

    internal static BufferedWaveProvider CreateInputBuffer(WaveFormat mixFormat, TimeSpan? bufferDuration = null) =>
        new(NormalizeCaptureFormat(mixFormat))
        {
            BufferDuration = bufferDuration ?? TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
            // 关键：ReadFully=false，防止重采样器把短读补零陷入死循环。
            ReadFully = false,
        };

    internal static (ISampleProvider MonoSource, MultichannelToMonoSampleProvider? Downmixer, ISampleProvider Resampled)
        BuildResamplingPipeline(BufferedWaveProvider input, int channels)
    {
        var sampleProvider = input.ToSampleProvider();
        MultichannelToMonoSampleProvider? downmixer = null;
        if (channels >= 2)
        {
            downmixer = new MultichannelToMonoSampleProvider(sampleProvider);
            sampleProvider = downmixer;
        }
        return (sampleProvider, downmixer, BuildResampler(sampleProvider));
    }

    private static ISampleProvider BuildResampler(ISampleProvider monoSource)
    {
        // 原生 16kHz 单声道直接旁路重采样器，省去每帧过滤与缓冲拷贝开销。
        if (monoSource.WaveFormat.SampleRate == AppConstants.TargetSampleRate)
        {
            return monoSource;
        }
        return new WdlResamplingSampleProvider(monoSource, AppConstants.TargetSampleRate);
    }

    internal static ISampleProvider BuildResamplingChain(BufferedWaveProvider input, int channels) =>
        BuildResamplingPipeline(input, channels).Resampled;

    /// <summary>
    /// 按当前已缓冲字节数折算常规采集期安全可读的输出帧数：为 WDL 重采样器预留少量输入帧余量，
    /// 避免每次 10ms 包都触发上游短读进入 EOS flush 分支截断滤波历史；停止录音时再做完整排空。
    /// </summary>
    internal static int ComputeSafeOutputFrames(int bufferedBytes, WaveFormat inputFormat, int targetSampleRate)
    {
        int blockAlign = Math.Max(1, inputFormat.BlockAlign);
        int availableInputFrames = bufferedBytes / blockAlign;
        if (availableInputFrames <= 0) return 0;
        if (inputFormat.SampleRate == targetSampleRate) return availableInputFrames;

        const int marginInputFrames = 24;
        int consumableInputFrames = availableInputFrames - marginInputFrames;
        if (consumableInputFrames <= 0) return 0;

        return (int)((long)consumableInputFrames * targetSampleRate / inputFormat.SampleRate);
    }

    internal static void DrainResampled(ISampleProvider resampled, Action<float[], int> sink, int? maxOutputFrames = null)
    {
        if (maxOutputFrames is <= 0) return;

        var pool = ArrayPool<float>.Shared;
        var tmp = pool.Rent(4096);
        try
        {
            int maxIterations = (AppConstants.TargetSampleRate * 3) / tmp.Length + 1;
            int remaining = maxOutputFrames ?? int.MaxValue;
            int iterations = 0;
            while (remaining > 0)
            {
                int toRequest = Math.Min(tmp.Length, remaining);
                int read = resampled.Read(tmp, 0, toRequest);
                if (read <= 0) break;
                sink(tmp, read);
                if (maxOutputFrames.HasValue)
                {
                    remaining -= read;
                }
                if (read < toRequest) break;
                if (++iterations >= maxIterations)
                {
                    AppLog.Warn("audio", "重采样单次回调迭代触顶，提前退出（疑似补零回退）");
                    break;
                }
            }
        }
        finally
        {
            pool.Return(tmp);
        }
    }

    private void HandleDeviceChangedDuringRecording(CaptureContext ctx)
    {
        bool wasRunning;
        lock (_lock)
        {
            if (!ReferenceEquals(ctx, _current)) return;
            wasRunning = _running;
            if (_running)
            {
                _running = false;
                _stopping = false;
                _current = null;
                DrainAndEnqueueTailLocked();
            }
        }
        if (!wasRunning) return;

        LogDroppedBuffersIfAny();
        OnDeviceChanged?.Invoke();
    }

    private long _lastLevelTicks;
    private float _pendingPeakLevel;

    private void ReportLevel(float[] buffer, int count)
    {
        var callback = OnLevel;
        if (callback is null || count <= 0) return;

        double sum = 0;
        for (int i = 0; i < count; i++) sum += buffer[i] * (double)buffer[i];
        var rms = (float)Math.Sqrt(sum / count);
        if (rms > _pendingPeakLevel) _pendingPeakLevel = rms;

        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastLevelTicks, now).TotalMilliseconds < 30) return;
        _lastLevelTicks = now;

        var reported = _pendingPeakLevel;
        _pendingPeakLevel = 0;
        callback(reported);
    }

    private void AppendSamples(CaptureContext ctx, float[] buffer, int count)
    {
        lock (_lock)
        {
            if (!_running || !ReferenceEquals(ctx, _current))
            {
                _droppedNotRunningCount++;
                return;
            }

            var chunks = _chunker.Append(buffer.AsSpan(0, count));
            var handler = OnChunk;
            foreach (var chunk in chunks)
            {
                EnqueueDelivery(() => handler?.Invoke(chunk));
            }
        }
        ReportLevel(buffer, count);
    }

    private void LogDroppedBuffersIfAny()
    {
        int notRunning;
        lock (_lock)
        {
            notRunning = _droppedNotRunningCount;
            _droppedNotRunningCount = 0;
        }
        if (notRunning > 0)
        {
            AppLog.Info("audio", $"录音期间丢弃了 {notRunning} 个音频缓冲区（stop() 之后的迟到样本，属预期行为）");
        }
    }

    private void RunDeliveryLoop()
    {
        foreach (var action in _deliveryQueue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AppLog.Error("audio", "音频投递任务异常", ex);
            }
        }
    }

    private void RunControlLoop()
    {
        foreach (var action in _controlQueue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AppLog.Error("audio", "音频控制任务异常", ex);
            }
        }
    }

    private bool EnqueueControl(Action action)
    {
        try
        {
            return _controlQueue.TryAdd(action);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void ShutdownOnControlThread()
    {
        CaptureContext? ctx;
        lock (_lock)
        {
            ctx = _current;
            _current = null;
            _running = false;
            _stopping = false;
        }
        ctx?.Release();
        ReleaseWarmOnControlThread();
        _prewarmed?.Dispose();
        _prewarmed = null;

        if (_enumerator is not null && _notificationClient is not null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(_notificationClient); }
            catch (Exception ex) { AppLog.Warn("audio", $"注销音频端点变化通知异常: {ex.Message}"); }
        }
        _notificationClient = null;
        _enumerator?.Dispose();
        _enumerator = null;
        _resolved = null;
    }

    private void EnqueueDelivery(Action action)
    {
        try
        {
            if (!_deliveryQueue.TryAdd(action)) AppLog.Debug("audio", "投递队列已关闭，丢弃任务");
        }
        catch (InvalidOperationException) { AppLog.Debug("audio", "投递队列已关闭或已释放，丢弃任务"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWithoutResult();
        if (!EnqueueControl(ShutdownOnControlThread)) ShutdownOnControlThread();
        _controlQueue.CompleteAdding();
        if (_controlThread.Join(TimeSpan.FromSeconds(3))) _controlQueue.Dispose();
        else AppLog.Warn("audio", "音频控制线程 3 秒内未退出，保留队列由进程退出回收");

        _deliveryQueue.CompleteAdding();
        if (_deliveryThread.Join(TimeSpan.FromSeconds(2))) _deliveryQueue.Dispose();
        else AppLog.Warn("audio", "音频投递线程 2 秒内未退出，保留队列由进程退出回收");
    }
}
