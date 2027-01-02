using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using VoiceTyper.Core;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.Services;

internal sealed class HotkeyServiceException : Exception
{
    public HotkeyServiceException(string message) : base(message) { }
}

/// <summary>
/// 全局热键监听。基于 <c>WH_KEYBOARD_LL</c> 低级钩子，进程范围内只允许一个实例。
///
/// <b>钩子装在专用线程上</b>（<see cref="HookThread"/>，自带消息循环），而不是 UI 线程：低级钩子的回调要等
/// 安装它的线程取消息时才被系统调用，装在 UI 线程上时，UI 线程的任何耽搁（窗体布局、GDI+ 绘制、剪贴板读写）
/// 都会让整机的键盘输入等在钩子上，回调超过 <c>LowLevelHooksTimeout</c> 还会被系统静默摘钩、热键永久失效。
/// 状态机、健康检查、卡键看门狗全部在这条线程上运行；回调只做按键判定，业务一律经
/// <see cref="UiDispatcher.PostAsync"/> 投递到 UI 线程。公共方法与事件回调的线程约定不变：
/// <see cref="Start"/> / <see cref="Stop"/> 在 UI 线程调用（同步等钩子线程完成），事件在 UI 线程触发。
/// </summary>
internal sealed class HotkeyService : IHotkeyListening
{
    /// <summary>热键按下（首次按下，去重过 auto-repeat）。在 UI 线程触发。</summary>
    public Action? OnPress { get; set; }
    /// <summary>热键松开。在 UI 线程触发。</summary>
    public Action? OnRelease { get; set; }
    public Action? OnForcedRelease { get; set; }
    /// <summary>录音中按下 Esc 主动取消。在 UI 线程触发。</summary>
    public Action? OnCancel { get; set; }
    /// <summary>单独修饰键被用作组合快捷键，本次录音应静默丢弃。在 UI 线程触发。</summary>
    public Action? OnGestureCancelled { get; set; }
    /// <summary>双槽位热键按下回调。在 UI 线程触发。</summary>
    public Action<HotkeySlot>? OnSlotPress { get; set; }
    /// <summary>双槽位热键松开回调。在 UI 线程触发。</summary>
    public Action<HotkeySlot>? OnSlotRelease { get; set; }
    /// <summary>双槽位卡键看门狗强制释放回调。在 UI 线程触发。</summary>
    public Action<HotkeySlot>? OnSlotForcedRelease { get; set; }
    /// <summary>双槽位单独修饰键手势作废回调。在 UI 线程触发。</summary>
    public Action<HotkeySlot>? OnSlotGestureCancelled { get; set; }
    /// <summary>钩子健康状态变化：false = 钩子已失效且自愈失败中（应向用户显示不可用），
    /// true = （重新）安装成功。在 UI 线程触发。</summary>
    public Action<bool>? OnHealthChanged { get; set; }
    /// <summary>结果卡片全局键控回调。在 UI 线程触发。</summary>
    public Action<ResultCardDismissReason>? OnResultCardDismiss { get; set; }
    public Action? OnResultCardEnterDisarmed { get; set; }

    /// <inheritdoc/>
    public HotkeyTriggerStamp? LastTrigger { get; private set; }

    private volatile bool _acceptsCancelWhenInactive;
    /// <inheritdoc/>
    public bool AcceptsCancelWhenInactive
    {
        get => _acceptsCancelWhenInactive;
        set
        {
            _acceptsCancelWhenInactive = value;
            var coordinator = _coordinator;
            if (coordinator is not null) coordinator.AcceptsCancelWhenInactive = value;
        }
    }

    /// <summary>
    /// 钩子存活性自愈检查周期。<c>WH_KEYBOARD_LL</c> 的回调若超过
    /// <c>HKEY_CURRENT_USER\Control Panel\Desktop\LowLevelHooksTimeout</c> 未返回，系统会
    /// 直接把钩子卸掉且不通知——现象与 macOS 的 tapDisabledByTimeout 一致：热键突然永久失效。
    /// 具体超时毫秒数随 Windows 版本而变，未在真机上核实，不在此写死。回调始终立即返回、
    /// 业务异步投递（见 <see cref="HookCallback"/> 使用 <see cref="UiDispatcher.PostAsync"/>）。
    /// </summary>
    private const uint HealthCheckIntervalMs = 30_000;

    /// <summary>卡键看门狗的检查周期；只在状态机处于接管态时开着。</summary>
    private const uint WatchdogIntervalMs = 250;

    /// <summary>掩码哑键的虚拟键码。0xFF 未被任何键盘布局映射、应用与输入法都不产生字符，
    /// 是 AutoHotkey 等工具做"修饰键单击掩码"的惯用值。</summary>
    private const ushort VK_NOOP_MASK = 0xFF;

    private HookThread? _thread;

    // ─── 以下字段只在钩子线程上访问（_coordinator 例外：UI 线程只读引用）───────
    private IntPtr _hookHandle = IntPtr.Zero;
    private LowLevelKeyboardProc? _proc;  // 保活，避免 GC
    /// <summary>仅单独修饰键热键才安装的鼠标钩子：按住修饰键期间点了鼠标 = 组合用法，作废本次手势。</summary>
    private IntPtr _mouseHookHandle = IntPtr.Zero;
    private LowLevelKeyboardProc? _mouseProc;
    private HotkeyConfig? _hotkey;
    private HotkeyConfig? _secondaryHotkey;
    /// <summary>右 Alt 作为单独修饰键时为 true：干净手势开始需要注入哑键掩掉菜单栏激活。</summary>
    private bool _primaryNeedsMenuBarMask;
    private bool _secondaryNeedsMenuBarMask;
    /// <summary>双槽位按键协调器，单槽时退化为单个 <see cref="HotkeyStateMachine"/>。</summary>
    private volatile MultiHotkeyCoordinator? _coordinator;
    private readonly ResultCardKeyFilter _resultCardFilter = new();

    public void SetResultCardKeyState(bool visible, bool enterArmed, bool dismissOnPaste = true)
    {
        _resultCardFilter.SetState(visible, enterArmed, dismissOnPaste);
    }
    private UIntPtr _healthTimerId;
    private UIntPtr _watchdogTimerId;
    /// <summary>最近一次钩子回调被系统调用的时间戳（<see cref="Environment.TickCount"/>）。</summary>
    private int _lastHookActivityTick;
    /// <summary>连续两次健康检查都可疑才真正重装——降低 GetLastInputInfo 含鼠标带来的误判影响。</summary>
    private bool _healthSuspectLastTick;
    private int _recoveryFailures;
    private int _lastRecoveryAttemptTick;
    private bool _lastReportedHealthy = true;

    /// <summary>钩子静默这么久 + 期间确有输入才怀疑被摘钩。取 4 个周期（约 2 分钟），
    /// 远比"用户只是没打字"保守；GetLastInputInfo 无法区分键鼠，故一次多余重装视为可接受
    /// （定时器不受影响、按键状态会被清理）。</summary>
    private const uint SilenceSuspectMs = 4 * HealthCheckIntervalMs;

    public void Start(HotkeyConfig hotkey) => Start(hotkey, null);

    /// <summary>启动单钩子双槽位热键监听。</summary>
    public void Start(HotkeyConfig primary, HotkeyConfig? secondary)
    {
        var primaryVk = MapKeyToVk(primary.Key);
        if (primaryVk == 0)
        {
            throw new HotkeyServiceException(L10n.F("不支持的热键主键: {0}", primary.Key));
        }

        int secondaryVk = 0;
        if (secondary is not null)
        {
            secondaryVk = MapKeyToVk(secondary.Key);
            if (secondaryVk == 0)
            {
                throw new HotkeyServiceException(L10n.F("不支持的热键主键: {0}", secondary.Key));
            }
        }

        var thread = _thread ??= new HookThread("VoiceTyper.HotkeyHook");
        var primaryCopy = primary.Clone();
        var secondaryCopy = secondary?.Clone();
        thread.Invoke(() =>
        {
            StopOnHookThread();
            _hotkey = primaryCopy;
            _secondaryHotkey = secondaryCopy;
            _recoveryFailures = 0;
            _healthSuspectLastTick = false;
            InstallHook(primaryVk, primaryCopy, secondaryVk, secondaryCopy);

            // 健康检查定时器的生命周期独立于钩子实例：重装失败也不销毁它，靠它按退避重试。
            _healthTimerId = thread.StartTimer(HealthCheckIntervalMs, CheckHookHealth);
            ReportHealth(true);
        });

        var desc = secondaryCopy is null
            ? primary.DisplayString
            : $"{primary.DisplayString} + {secondaryCopy.DisplayString}";
        AppLog.Info("hotkey", $"热键监听启动: {desc}");
    }

    /// 判断指定热键激活时是否需要注入 0xFF 哑键掩码以阻止孤立 Alt/Win 抬起激活菜单栏或开始菜单：
    /// - 单独修饰键（如右 Alt）沿用 <see cref="ModifierHotkeys.NeedsMenuBarMask"/>；
    /// - 组合热键（如 Ctrl+Alt+Space、Win+Shift+D）在钩子吞掉主键后，系统看不见主键按下，
    ///   若含 Alt 或 Win 修饰键则同步注入哑键掩码。
    internal static bool NeedsMenuBarMask(HotkeyConfig config)
    {
        if (config.IsModifierOnly) return ModifierHotkeys.NeedsMenuBarMask(config.Key);
        var mods = BuildExpected(config.Modifiers);
        return (mods & (HotkeyModifiers.Alt | HotkeyModifiers.Win)) != 0;
    }

    internal static bool ShouldTriggerHealthReinstall(
        bool hookMissing,
        bool isAnyEngaged,
        uint sinceUserInputMs,
        uint sinceHookActivityMs,
        uint healthCheckIntervalMs,
        uint silenceSuspectMs,
        bool suspectLastTick,
        out bool nextSuspect)
    {
        if (hookMissing)
        {
            nextSuspect = false;
            return true;
        }
        // 热键处于按住/接管态时跳过盲目重装，避免打断正在进行的录音会话。
        if (isAnyEngaged)
        {
            nextSuspect = false;
            return false;
        }
        bool suspectNow = sinceUserInputMs < healthCheckIntervalMs && sinceHookActivityMs >= silenceSuspectMs;
        bool shouldReinstall = suspectNow && suspectLastTick;
        nextSuspect = suspectNow;
        return shouldReinstall;
    }

    /// <summary>安装（或重装）低级键盘钩子。失败抛 <see cref="HotkeyServiceException"/>。只在钩子线程上调用。</summary>
    private void InstallHook(int primaryVk, HotkeyConfig primary, int secondaryVk, HotkeyConfig? secondary)
    {
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }

        if (_mouseHookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHookHandle);
            _mouseHookHandle = IntPtr.Zero;
            _mouseProc = null;
        }

        var primaryMachine = primary.IsModifierOnly
            ? HotkeyStateMachine.ForModifierOnly(primaryVk)
            : new HotkeyStateMachine(primaryVk, BuildExpected(primary.Modifiers));
        HotkeyStateMachine? secondaryMachine = secondary is not null
            ? (secondary.IsModifierOnly
                ? HotkeyStateMachine.ForModifierOnly(secondaryVk)
                : new HotkeyStateMachine(secondaryVk, BuildExpected(secondary.Modifiers)))
            : null;

        _coordinator = new MultiHotkeyCoordinator(primaryMachine, secondaryMachine)
        {
            AcceptsCancelWhenInactive = _acceptsCancelWhenInactive,
        };
        _primaryNeedsMenuBarMask = NeedsMenuBarMask(primary);
        _secondaryNeedsMenuBarMask = secondary is not null && NeedsMenuBarMask(secondary);
        SeedPhysicalModifierState();

        _proc = HookCallback;
        var moduleHandle = GetModuleHandleW(null);
        _hookHandle = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, moduleHandle, 0);
        if (_hookHandle == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            _proc = null;
            throw new HotkeyServiceException(L10n.F("安装键盘钩子失败 (Win32 error {0})", err));
        }
        _lastHookActivityTick = Environment.TickCount;

        if (primary.IsModifierOnly || (secondary?.IsModifierOnly ?? false))
        {
            _mouseProc = MouseHookCallback;
            _mouseHookHandle = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, GetModuleHandleW(null), 0);
            if (_mouseHookHandle == IntPtr.Zero)
            {
                AppLog.Warn("hotkey", $"安装鼠标钩子失败 (Win32 error {Marshal.GetLastWin32Error()})，Ctrl+点击将不会作废录音");
                _mouseProc = null;
            }
        }
    }

    private void ReportHealth(bool healthy)
    {
        if (healthy == _lastReportedHealthy) return;
        _lastReportedHealthy = healthy;
        var cb = OnHealthChanged;
        if (cb is not null) UiDispatcher.PostAsync(() => cb(healthy));
    }

    public void Stop()
    {
        var thread = _thread;
        if (thread is null) return;
        try
        {
            thread.Invoke(StopOnHookThread);
        }
        catch (HotkeyServiceException ex)
        {
            AppLog.Error("hotkey", "停止热键监听时钩子线程无响应", ex);
        }
    }

    /// <summary>卸钩子、停定时器、清状态。只在钩子线程上调用。</summary>
    private void StopOnHookThread()
    {
        var thread = _thread;
        if (_healthTimerId != UIntPtr.Zero) { thread?.StopTimer(_healthTimerId); _healthTimerId = UIntPtr.Zero; }
        StopWatchdog();

        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
        _proc = null;
        if (_mouseHookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHookHandle);
            _mouseHookHandle = IntPtr.Zero;
        }
        _mouseProc = null;
        _hotkey = null;
        _secondaryHotkey = null;
        _coordinator = null;
        _resultCardFilter.Reset();
        _lastReportedHealthy = true;
    }

    /// <summary>
    /// 钩子存活性自愈，在钩子线程的定时器上运行：
    /// <list type="bullet">
    /// <item>句柄已丢失（上次重装失败）→ 按退避重试。</item>
    /// <item>句柄仍在但长时间零回调、且期间确有输入 → 连续两次可疑才重装
    ///   （<c>GetLastInputInfo</c> 含鼠标，无法区分键鼠，取保守窗口 + 双次确认降低误判）。</item>
    /// </list>
    /// 重装失败不销毁定时器，下个周期继续按退避重试，并把不可用状态报给上层。
    /// </summary>
    private void CheckHookHealth()
    {
        var hotkey = _hotkey;
        if (hotkey is null) return; // 已 Stop

        var vk = MapKeyToVk(hotkey.Key);
        if (vk == 0) return;

        bool hookMissing = _hookHandle == IntPtr.Zero;
        bool shouldReinstall;
        if (hookMissing)
        {
            shouldReinstall = ShouldTriggerHealthReinstall(
                hookMissing: true,
                isAnyEngaged: false,
                sinceUserInputMs: 0,
                sinceHookActivityMs: 0,
                healthCheckIntervalMs: HealthCheckIntervalMs,
                silenceSuspectMs: SilenceSuspectMs,
                suspectLastTick: _healthSuspectLastTick,
                out _healthSuspectLastTick);
        }
        else
        {
            var lastInput = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref lastInput)) { _healthSuspectLastTick = false; return; }

            var now = Environment.TickCount;
            var sinceUserInputMs = unchecked((uint)now - lastInput.dwTime);
            var sinceHookActivityMs = unchecked((uint)(now - _lastHookActivityTick));

            shouldReinstall = ShouldTriggerHealthReinstall(
                hookMissing: false,
                isAnyEngaged: _coordinator?.IsAnyEngaged ?? false,
                sinceUserInputMs: sinceUserInputMs,
                sinceHookActivityMs: sinceHookActivityMs,
                healthCheckIntervalMs: HealthCheckIntervalMs,
                silenceSuspectMs: SilenceSuspectMs,
                suspectLastTick: _healthSuspectLastTick,
                out _healthSuspectLastTick);
        }
        if (!shouldReinstall) return;

        // 退避：连续失败越多，下一次尝试间隔越长（上限 5 分钟）。
        var backoffMs = Math.Min((int)HealthCheckIntervalMs << Math.Min(_recoveryFailures, 4), 5 * 60_000);
        if (_recoveryFailures > 0 && unchecked((uint)(Environment.TickCount - _lastRecoveryAttemptTick)) < backoffMs)
        {
            return;
        }
        _lastRecoveryAttemptTick = Environment.TickCount;

        AppLog.Warn("hotkey", hookMissing ? "键盘钩子句柄已丢失，尝试重新安装" : "键盘钩子长时间无回调，尝试重新安装");
        ReinstallOnHookThread(hotkey, vk);
    }

    /// <summary>
    /// 重装钩子（新状态机，按键状态归零）。自愈与系统恢复（<see cref="Reinstall"/>）共用。失败不抛：
    /// 记日志、累计失败次数并把不可用状态报给上层，由健康检查按退避继续重试。只在钩子线程上调用。
    /// </summary>
    private void ReinstallOnHookThread(HotkeyConfig hotkey, int vk)
    {
        bool wasEngaged = _coordinator?.IsAnyActivelyRecording ?? false;
        var secondary = _secondaryHotkey;
        int secondaryVk = secondary is not null ? MapKeyToVk(secondary.Key) : 0;
        if (secondary is not null && secondaryVk == 0) secondary = null;
        try
        {
            InstallHook(vk, hotkey, secondaryVk, secondary);
            _recoveryFailures = 0;
            _healthSuspectLastTick = false;
            AppLog.Info("hotkey", "全局键盘钩子已重新安装");
            // 协调正在进行的听写正常收尾：新钩子不会再送出旧那次按下的 OnRelease。
            if (wasEngaged)
            {
                var cancel = OnCancel;
                if (cancel is not null) UiDispatcher.PostAsync(() => cancel());
            }
            ReportHealth(true);
        }
        catch (Exception ex)
        {
            _recoveryFailures++;
            AppLog.Error("hotkey", $"重新安装全局键盘钩子失败（第 {_recoveryFailures} 次）", ex);
            ReportHealth(false);
        }
    }

    /// <inheritdoc/>
    public void Reinstall()
    {
        var thread = _thread;
        if (thread is null) return;
        try
        {
            thread.Invoke(() =>
            {
                if (_hotkey is not { } hotkey) return; // 监听已停止（例如录制热键期间暂停），不要偷偷重新装上
                var vk = MapKeyToVk(hotkey.Key);
                if (vk == 0) return;
                AppLog.Info("hotkey", "系统锁屏 / 睡眠 / 会话切换之后，主动重新安装键盘钩子");
                ReinstallOnHookThread(hotkey, vk);
            });
        }
        catch (HotkeyServiceException ex)
        {
            AppLog.Error("hotkey", "重新安装热键钩子时钩子线程无响应", ex);
        }
    }

    // ─── 卡键看门狗 ────────────────────────────────────────────

    /// <summary>干净手势 / 组合键命中时开启；状态机回到空闲后下一次检查会自行关闭。只在钩子线程上调用。</summary>
    private void EnsureWatchdog()
    {
        if (_watchdogTimerId != UIntPtr.Zero || _thread is not { } thread) return;
        _watchdogTimerId = thread.StartTimer(WatchdogIntervalMs, WatchdogTick);
    }

    private void StopWatchdog()
    {
        if (_watchdogTimerId == UIntPtr.Zero) return;
        _thread?.StopTimer(_watchdogTimerId);
        _watchdogTimerId = UIntPtr.Zero;
    }

    private void WatchdogTick()
    {
        var coordinator = _coordinator;
        if (coordinator is null || !coordinator.IsAnyEngaged)
        {
            StopWatchdog();
            return;
        }
        var (slot, action) = coordinator.ResetIfReleased(static vk => (GetAsyncKeyState(vk) & 0x8000) != 0);
        if (action == HotkeyAction.Release)
        {
            AppLog.Warn("hotkey", "热键在物理上已松开但没有收到松键事件（可能切换到了安全桌面），按松键处理");
            UiDispatcher.PostAsync(() => DispatchForcedRelease(slot));
        }
    }

    public void Dispose()
    {
        Stop();
        _thread?.Dispose();
        _thread = null;
    }

    /// <summary>
    /// 专用线程 + 消息循环。<c>WH_KEYBOARD_LL</c> / <c>WH_MOUSE_LL</c> 的回调由系统在安装线程取消息时调用，
    /// 所以线程必须一直泵消息。其他线程通过 <see cref="Invoke"/> 让它同步执行动作（安装 / 卸载钩子要求在本线程）；
    /// 线程定时器（<c>SetTimer</c>，hWnd 为空）把到点事件作为 WM_TIMER 投到同一队列，由本线程分发。
    /// </summary>
    private sealed class HookThread : IDisposable
    {
        private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(5);

        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _work = new();
        /// <summary>定时器 id → 回调；只在本线程上访问。</summary>
        private readonly Dictionary<UIntPtr, Action> _timers = new();
        private uint _threadId;

        public HookThread(string name)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = name };
            _thread.Start();
            _ready.Wait();
        }

        private void Run()
        {
            // 先"偷看"一次消息，让系统为本线程建好消息队列，PostThreadMessage 才不会失败。
            PeekMessageW(out _, IntPtr.Zero, WM_APP, WM_APP, PM_NOREMOVE);
            _threadId = GetCurrentThreadId();
            _ready.Set();

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP)
                {
                    DrainWork();
                }
                else if (msg.message == WM_TIMER && _timers.TryGetValue(msg.wParam, out var callback))
                {
                    RunGuarded(callback);
                }
            }
            DrainWork(); // WM_QUIT 之后还留在队列里的动作：让等待它们的调用方得到结果而不是超时。
        }

        private void DrainWork()
        {
            while (_work.TryDequeue(out var action)) RunGuarded(action);
        }

        private static void RunGuarded(Action action)
        {
            try { action(); }
            catch (Exception ex) { AppLog.Error("hotkey", "钩子线程动作异常", ex); }
        }

        /// <summary>在钩子线程上同步执行，异常原样抛回调用方。必须从别的线程调用。</summary>
        public void Invoke(Action action)
        {
            // 使用 TaskCompletionSource 而非 ManualResetEventSlim，避免等待超时释放事件后
            // 钩子线程迟到调用 Set() 触发 ObjectDisposedException。
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Enqueue(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            if (!PostThreadMessageW(_threadId, WM_APP, UIntPtr.Zero, IntPtr.Zero))
            {
                throw new HotkeyServiceException(L10n.T("热键监听线程已退出"));
            }
            if (!tcs.Task.Wait(InvokeTimeout)) throw new HotkeyServiceException(L10n.T("热键监听线程没有响应"));
            if (tcs.Task.IsFaulted && tcs.Task.Exception?.InnerException is { } inner)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
            }
        }

        /// <summary>只能在钩子线程上调用。</summary>
        public UIntPtr StartTimer(uint intervalMs, Action callback)
        {
            var id = SetTimer(IntPtr.Zero, UIntPtr.Zero, intervalMs, IntPtr.Zero);
            if (id != UIntPtr.Zero) _timers[id] = callback;
            return id;
        }

        /// <summary>只能在钩子线程上调用。</summary>
        public void StopTimer(UIntPtr id)
        {
            KillTimer(IntPtr.Zero, id);
            _timers.Remove(id);
        }

        public void Dispose()
        {
            PostThreadMessageW(_threadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            if (!_thread.Join(TimeSpan.FromSeconds(2)))
            {
                AppLog.Warn("hotkey", "钩子线程 2 秒内未退出，交给进程退出回收");
                return;
            }
            _ready.Dispose();
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || _hotkey is null)
        {
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        _lastHookActivityTick = Environment.TickCount;

        var msg = wParam.ToInt32();
        var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

        // 忽略 SendInput 注入的事件（含 VTPA 粘贴与 VTCP 安全复制魔数），绝不污染热键状态机。
        if ((data.flags & LLKHF_INJECTED) != 0
            || data.dwExtraInfo == SyntheticPasteMagic
            || data.dwExtraInfo == SyntheticCopyMagic)
        {
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
        bool isKeyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

        if (!isKeyDown && !isKeyUp)
        {
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        int vk = (int)data.vkCode;
        var coordinator = _coordinator;
        var (slot, action, consume) = coordinator?.OnKey(vk, isKeyDown) ?? (HotkeySlot.Dictation, HotkeyAction.None, false);

        if (action == HotkeyAction.None && !consume && !(coordinator?.IsAnyEngaged ?? false))
        {
            bool hasModifiers = false;
            bool isPureCtrl = false;
            if (_resultCardFilter.NeedsModifierQuery(vk, isKeyDown))
            {
                bool ctrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                bool otherModDown =
                    ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0)
                    || ((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0)
                    || ((GetAsyncKeyState(VK_LWIN) & 0x8000) != 0)
                    || ((GetAsyncKeyState(VK_RWIN) & 0x8000) != 0);
                hasModifiers = ctrlDown || otherModDown;
                isPureCtrl = ctrlDown && !otherModDown;
            }
            var (cardAction, cardConsume) = _resultCardFilter.OnKey(vk, isKeyDown, hasModifiers, isPureCtrl);
            if (cardAction.ToDismissReason() is { } dismissReason)
            {
                UiDispatcher.PostAsync(() => OnResultCardDismiss?.Invoke(dismissReason));
            }
            else if (cardAction == ResultCardKeyAction.EnterDisarmed)
            {
                UiDispatcher.PostAsync(() => OnResultCardEnterDisarmed?.Invoke());
            }
            if (cardConsume)
            {
                return (IntPtr)1;
            }
        }

        switch (action)
        {
            case HotkeyAction.Press:
                var pressStamp = StampOf(data);
                bool needsMask = slot == HotkeySlot.Assist ? _secondaryNeedsMenuBarMask : _primaryNeedsMenuBarMask;
                if (needsMask) SendMenuBarMask();
                EnsureWatchdog();
                UiDispatcher.PostAsync(() =>
                {
                    LastTrigger = pressStamp;
                    DispatchPress(slot);
                });
                break;
            case HotkeyAction.Release:
                var releaseStamp = StampOf(data);
                UiDispatcher.PostAsync(() =>
                {
                    LastTrigger = releaseStamp;
                    DispatchRelease(slot);
                });
                break;
            case HotkeyAction.Cancel:
                UiDispatcher.PostAsync(() => OnCancel?.Invoke());
                break;
            case HotkeyAction.GestureCancel:
                UiDispatcher.PostAsync(() => DispatchGestureCancelled(slot));
                break;
        }

        return consume ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void DispatchPress(HotkeySlot slot)
    {
        if (OnSlotPress is not null) OnSlotPress(slot);
        else if (slot == HotkeySlot.Dictation) OnPress?.Invoke();
    }

    private void DispatchRelease(HotkeySlot slot)
    {
        if (OnSlotRelease is not null) OnSlotRelease(slot);
        else if (slot == HotkeySlot.Dictation) OnRelease?.Invoke();
    }

    private void DispatchForcedRelease(HotkeySlot slot)
    {
        if (OnSlotForcedRelease is not null) OnSlotForcedRelease(slot);
        else if (OnSlotRelease is not null) OnSlotRelease(slot);
        else if (slot == HotkeySlot.Dictation) (OnForcedRelease ?? OnRelease)?.Invoke();
    }

    private void DispatchGestureCancelled(HotkeySlot slot)
    {
        if (OnSlotGestureCancelled is not null) OnSlotGestureCancelled(slot);
        else if (slot == HotkeySlot.Dictation) OnGestureCancelled?.Invoke();
    }

    /// <summary>
    /// 按键事件的系统时间戳（GetTickCount 毫秒）到此刻的延迟，用来判断钩子回调是否被耽误（钩子线程忙或系统繁忙）。
    /// 超过一分钟视为时间戳不可用（回绕或异常值），不报。
    /// </summary>
    private static HotkeyTriggerStamp StampOf(KBDLLHOOKSTRUCT data)
    {
        var lag = unchecked((uint)Environment.TickCount - data.time);
        return new HotkeyTriggerStamp(System.Diagnostics.Stopwatch.GetTimestamp(), lag <= 60_000 ? (int)lag : null);
    }

    /// <summary>
    /// 为右 Alt 的干净单击注入掩码：紧跟在（已放行的）Alt down 之后补一对哑键
    /// （VK 0xFF down + up）。Windows 在<b>松开</b>孤立 Alt 时才激活前台窗口的菜单栏，
    /// 且"按住期间出现过其他键"即视为组合用法、不激活——哑键正是利用这一点，它本身
    /// 不映射任何字符、不影响修饰键状态。
    /// 不采用"吞掉 Alt 的 keyup"：低级钩子吞掉的事件不会更新 GetAsyncKeyState 的异步
    /// 键状态表（实测：放行 down、吞 up 会把 VK_MENU 永久卡在按下），
    /// TextInsertionService 的修饰键检查与其后所有 Ctrl+V 都会被误判破坏。掩码方案对
    /// 按键流零干预：AltGr 组合字符、右 Alt+Tab 全部照常工作。GUI_INMENUMODE 实测证据
    /// 见 <see cref="ModifierHotkeys"/> 的类注释。失败只记日志：掩码缺失的后果退化为
    /// 松开右 Alt 时菜单栏被激活，热键与听写本身不受影响。
    /// </summary>
    private static void SendMenuBarMask()
    {
        var inputs = new[]
        {
            MakeMaskInput(keyUp: false),
            MakeMaskInput(keyUp: true),
        };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            AppLog.Warn("hotkey", $"注入右 Alt 菜单栏掩码失败 (Win32 error {Marshal.GetLastWin32Error()})，本次松开右 Alt 可能激活菜单栏");
        }
    }

    /// <summary>哑键没有扫描码映射（MapVirtualKeyW 返回 0），连原始输入层都最安静。</summary>
    private static INPUT MakeMaskInput(bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = VK_NOOP_MASK,
                wScan = (ushort)MapVirtualKeyW(VK_NOOP_MASK, 0),
                dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                time = 0,
                dwExtraInfo = IntPtr.Zero,
            },
        },
    };

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            // 鼠标低级钩子运行在同一钩子线程的消息循环上，收到回调即证明线程消息泵活跃。
            _lastHookActivityTick = Environment.TickCount;
            var msg = wParam.ToInt32();
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN or WM_MOUSEWHEEL or WM_MOUSEHWHEEL
                && _coordinator is { } coordinator)
            {
                var (slot, action) = coordinator.OnMouseButton();
                if (action == HotkeyAction.GestureCancel)
                {
                    UiDispatcher.PostAsync(() => DispatchGestureCancelled(slot));
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static HotkeyModifiers BuildExpected(List<string> modifiers)
    {
        var mask = HotkeyModifiers.None;
        foreach (var m in modifiers)
        {
            switch (m.Trim().ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mask |= HotkeyModifiers.Ctrl;
                    break;
                case "alt":
                case "option":
                    mask |= HotkeyModifiers.Alt;
                    break;
                case "shift":
                    mask |= HotkeyModifiers.Shift;
                    break;
                case "win":
                case "win_l":
                case "win_r":
                case "super":
                case "command":
                case "cmd":
                    mask |= HotkeyModifiers.Win;
                    break;
            }
        }
        return mask;
    }

    /// <summary>安装钩子这一刻取一次系统快照，播种已按住的修饰键（应对自愈重装时用户仍按着键）。</summary>
    private void SeedPhysicalModifierState()
    {
        if (_coordinator is null) return;
        foreach (var vk in HotkeyStateMachine.AllModifierVks)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                _coordinator.SeedModifier(vk);
            }
        }
    }

    /// <summary>供 <see cref="Core.AppConfig.Validated"/> 复用：主键是否在支持表内。</summary>
    public static bool IsSupportedKey(string key) => MapKeyToVk(key) != 0;

    /// <summary>命名键的规范名 ↔ 虚拟键码。规范名是设置页录制时写进配置的名字；
    /// <see cref="MapKeyToVk"/> 另外接受几个别名（return / escape / page_up 等）。</summary>
    private static readonly (string Name, int Vk)[] NamedKeys =
    {
        ("space", 0x20), ("tab", 0x09), ("enter", 0x0D), ("esc", 0x1B), ("backspace", 0x08),
        ("insert", 0x2D), ("delete", 0x2E), ("home", 0x24), ("end", 0x23), ("pageup", 0x21), ("pagedown", 0x22),
        ("up", 0x26), ("down", 0x28), ("left", 0x25), ("right", 0x27),
        ("f1", 0x70), ("f2", 0x71), ("f3", 0x72), ("f4", 0x73), ("f5", 0x74), ("f6", 0x75),
        ("f7", 0x76), ("f8", 0x77), ("f9", 0x78), ("f10", 0x79), ("f11", 0x7A), ("f12", 0x7B),
        ("capslock", 0x14),
    };

    private static readonly (string Alias, string Canonical)[] KeyAliases =
    {
        ("return", "enter"), ("escape", "esc"), ("page_up", "pageup"), ("page_down", "pagedown"), ("caps_lock", "capslock"),
    };

    /// <summary>虚拟键码 → 配置里的规范键名；不支持的键返回 null。设置页「录制热键」用它把按下的键翻译成配置值。</summary>
    public static string? NameForVirtualKey(int vk)
    {
        if (vk is >= 'A' and <= 'Z') return ((char)vk).ToString().ToLowerInvariant();
        if (vk is >= '0' and <= '9') return ((char)vk).ToString();
        foreach (var (name, code) in NamedKeys)
        {
            if (code == vk) return name;
        }
        return null;
    }

    private static int MapKeyToVk(string key)
    {
        if (string.IsNullOrEmpty(key)) return 0;
        var k = key.Trim().ToLowerInvariant();

        // 单独修饰键
        if (ModifierHotkeys.IsModifierOnlyKey(k)) return ModifierHotkeys.VirtualKey(k);

        // 单字符
        if (k.Length == 1)
        {
            var ch = char.ToUpperInvariant(k[0]);
            if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9') return ch;
        }

        foreach (var (alias, canonical) in KeyAliases)
        {
            if (k == alias) { k = canonical; break; }
        }
        foreach (var (name, code) in NamedKeys)
        {
            if (name == k) return code;
        }
        return 0;
    }
}
