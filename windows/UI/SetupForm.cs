using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.Asr;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

internal enum SetupTab { Recognition = 0, Hotkey = 1, Permissions = 2, General = 3, Correction = 4, Vocabulary = 5, Assist = 6 }

/// <summary>麦克风下拉框的一项：<see cref="Value"/> 是写进 <c>audio.input_device</c> 的值。</summary>
internal sealed record MicChoice(string Value, string Label)
{
    public override string ToString() => Label;

    /// <summary>下拉框的全部选项：自动 / 跟随系统 / 当前所有输入设备；已保存的设备不在线时保留一项。
    /// 设置页与首启引导共用，两处的选项与文案必须一致。</summary>
    public static System.Collections.Generic.List<MicChoice> Build(string selectedValue) =>
        Build(selectedValue, AudioDeviceCatalog.ListCaptureDeviceNames());

    /// <summary>纯函数构造下拉选项（供后台枚举回填与单测共用，不触碰 COM）。</summary>
    public static System.Collections.Generic.List<MicChoice> Build(
        string selectedValue,
        System.Collections.Generic.IReadOnlyList<(string Id, string Name)> devices)
    {
        var choices = new System.Collections.Generic.List<MicChoice>(devices.Count + 3)
        {
            new(AudioConfig.Auto, L10n.T("自动（戴蓝牙耳机时改用内置麦克风）")),
            new(AudioConfig.System, L10n.T("跟随系统默认输入")),
        };
        foreach (var (id, name) in devices)
        {
            choices.Add(new MicChoice(id, name));
        }
        if (choices.All(c => c.Value != selectedValue))
        {
            choices.Add(new MicChoice(selectedValue, L10n.T("（已保存的设备，当前未连接）")));
        }
        return choices;
    }
}

/// <summary>
/// 设置窗口：Win11 Fluent 2 侧栏导航、跨页草稿和统一保存。
/// 所有方法必须在 UI 线程调用。
/// </summary>
internal sealed partial class SetupForm : Form
{
    internal const int DefaultClientWidthDip = 860;
    internal const int DefaultClientHeightDip = 600;
    internal const int MinimumWidthDip = 680;
    internal const int MinimumHeightDip = 460;
    internal const int SidebarWidthDip = 200;

    /// <summary>统一保存：draft + 新 API Key（null = 密钥未改动）。由协调器作为单一事务处理
    /// —— 先校验、先判断是否允许应用，通过之后再依次写密钥与配置，任一步失败给出分状态提示，
    /// 不出现"密钥已落盘但提示保存失败"。</summary>
    public Func<AppConfig, string?, Task>? OnSaveRecognition;
    /// <summary>双密钥槽统一保存：优先于 <see cref="OnSaveRecognition"/>，同时传递校对密钥与改写与回复独立密钥。</summary>
    public Func<AppConfig, string?, string?, Task>? OnSaveAll;
    /// <summary>区分"从未保存"与"读取失败"（DPAPI 解密失败等）；后者应向用户展示明确提示。</summary>
    public Func<(SecretReadStatus Status, string ApiKey)>? OnLoadLlmApiKey;
    /// <summary>读取改写独立密钥槽（<see cref="SecretSlot.LlmAssist"/>）。</summary>
    public Func<(SecretReadStatus Status, string ApiKey)>? OnLoadAssistApiKey;
    public Action? OnStartModelDownload;
    public Action? OnCancelModelDownload;
    /// <summary>请求重新加载模型；返回非 null 表示被拒绝（如正在听写），内容是展示给用户的原因。</summary>
    public Func<string?>? OnReloadModel;
    public Func<LlmConfig, string, Task<LlmTestResult>>? OnTestLlmCorrection;
    /// <summary>设置页「改写与回复」并行测试沙盒回调（同时测试 1 条改写样例与 1 条回复样例）。</summary>
    public Func<ResolvedLlmConfig, Task<LlmTestResult>>? OnTestLlmAssist;
    public Action<string?>? OnRevealTraceLog;
    public Action<string?>? OnClearTraceLog;
    /// <summary>用户手动点击"重新检测"。</summary>
    public Action? OnRetryMicProbe;
    /// <summary>权限页轮询触发的自动探测；与手动检测分开，协调器可在听写中跳过它。</summary>
    public Action? OnPollMicProbe;
    /// <summary>改动不透明度（实时预览；撤销 / 隐藏窗口时用已保存的值恢复）。协调器据此调整浮窗并弹一个示例。</summary>
    public Action<double>? OnPreviewHudOpacity;
    /// <summary>改动浮窗位置时的预览：协调器在新位置弹一个示例浮窗。恢复由 <see cref="OnPreviewHudOpacity"/> 的恢复调用带上。</summary>
    public Action<HudPlacement>? OnPreviewHudPlacement;
    /// <summary>生成「复制诊断信息」的正文（环境事实 + 最近听写耗时，不含识别文本）。</summary>
    public Func<string>? OnBuildDiagnostics;
    public Action? OnUserClosedWindow;
    /// <summary>「测试麦克风」：参数是要测的输入设备（配置值，含尚未保存的草稿）。协调器打开采集，
    /// 电平经 <see cref="MicTestLevel"/> 回来；结束或失败经 <see cref="MicTestStopped"/>。</summary>
    public Action<string>? OnStartMicTest;
    public Action? OnStopMicTest;
    /// <summary>开始录制热键前暂停全局热键监听（否则按下当前热键会触发听写，而不是被录进来）。
    /// 返回 false 表示拒绝（例如正在听写）。</summary>
    public Func<bool>? OnBeginHotkeyRecording;
    public Action? OnEndHotkeyRecording;
    /// <summary>界面语言保存后点击「立即重启」时由协调器拉起新实例并退出当前实例。</summary>
    public Action? OnRestartApplication;

    private AppConfig _loadedConfig = new();
    /// <summary>已载入配置的序列化结果，供脏检查比较；随 <see cref="_loadedConfig"/> 一起更新（见 <see cref="SetLoadedConfig"/>）。
    /// 脏检查在每次按键、每个控件变化时都会运行，已载入的一侧不必每次重新序列化。</summary>
    private string? _loadedConfigJson;

    private void SetLoadedConfig(AppConfig config)
    {
        _loadedConfig = config;
        _loadedConfigJson = null;
    }

    private AsrState _lastAsrState = AsrState.Unloaded;
    private bool _lastIsDownloading;
    private MicProbeResult _lastMicProbe = MicProbeResult.Unknown;
    /// <summary>权限页可见且麦克风未就绪时的自愈轮询（只刷新勾选状态，绝不
    /// 在轮询路径里抢焦点）。</summary>
    private readonly System.Windows.Forms.Timer _permissionPollTimer = new() { Interval = 4000 };

    // ─ 顶部横幅 ────────────────────────────────────────────────
    private readonly FluentBannerPanel _bannerPanel = new();
    private readonly WrapLabel _bannerLabel = new();
    private readonly FluentButton _bannerOpenMicSettings = new();

    // ─ 语音模型与智能纠错 ──────────────────────────────────────
    private readonly WrapLabel _modelStatusLabel = new();
    private readonly WrapLabel _modelPathLabel = new();
    private readonly WrapLabel _modelErrorLabel = new();
    private readonly FluentProgressBar _modelProgressBar = new();
    private readonly FluentButton _modelActionButton = new();
    private readonly FluentComboBox _languageCombo = new();
    private readonly FluentToggleSwitch _llmEnabledCheck = new();
    private readonly TextBox _llmBaseUrlField = new();
    private readonly TextBox _llmApiKeyField = new();
    /// <summary>LoadEditableContent 时载入的 API Key 原值，用于判断用户是否改动了密钥。</summary>
    private string _loadedApiKey = "";
    private readonly TextBox _llmModelField = new();
    private readonly FluentSlider _llmTemperatureField = new();
    private readonly FluentNumericUpDown _llmMaxTokensField = new();
    private readonly FluentNumericUpDown _llmTimeoutField = new();
    private readonly FluentToggleSwitch _llmStreamCheck = new();
    private readonly FluentToggleSwitch _llmTraceLogCheck = new();
    private readonly TextBox _llmTraceLogPathField = new();
    private readonly FluentButton _revealTraceLogButton = new();
    private readonly FluentButton _clearTraceLogButton = new();
    private readonly FluentButton _llmTestButton = new();
    private readonly WrapLabel _recognitionMessage = new();
    private readonly FluentButton _saveRecognitionButton = new();

    // ─ 热键 ───────────────────────────────────────────────────
    private readonly CheckBox _modCtrl = new();
    private readonly CheckBox _modAlt = new();
    private readonly CheckBox _modShift = new();
    private readonly CheckBox _modWin = new();
    private readonly TextBox _hotkeyKey = new();
    private readonly WrapLabel _hotkeyPreview = new();
    private readonly FluentComboBox _hotkeyModeCombo = new();
    private readonly FluentButton _useRightCtrlButton = new();
    private readonly FluentButton _useCtrlTabButton = new();
    private readonly FluentButton _recordHotkeyButton = new();
    private bool _isRecordingHotkey;
    private bool _recordingAssistHotkey;

    private readonly WrapLabel _hotkeyMessage = new();

    // ─ 权限 ───────────────────────────────────────────────────
    private readonly WrapLabel _micStatusLabel = new();
    private readonly FluentButton _micRetryButton = new();
    private readonly FluentButton _micOpenSettingsButton = new();

    // ─ 通用与语音输入 ──────────────────────────────────────────
    private readonly FluentToggleSwitch _startupCheck = new();
    private readonly FluentComboBox _interfaceLanguageCombo = new();
    private readonly FluentSlider _opacityField = new();
    private readonly FluentNumericUpDown _idleUnloadField = new();
    private readonly FluentNumericUpDown _previewWindowField = new();
    private readonly FluentComboBox _micDeviceCombo = new();
    private readonly FluentToggleSwitch _micKeepWarmCheck = new();
    private readonly FluentToggleSwitch _readySoundCheck = new();
    private readonly FluentComboBox _hudPositionCombo = new();
    private readonly FluentToggleSwitch _preloadCheck = new();

    private readonly WrapLabel _generalMessage = new();

    private SetupTab _selectedTab = SetupTab.Hotkey;
    private readonly WrapLabel _versionLabel = new();
    private readonly TableLayoutPanel _windowLayout = new();
    private FluentSettingsPalette _theme = FluentSettingsTheme.Current;
    private bool _fittingWindow;
    private bool _windowFitPending;
    private bool _themeRefreshPending;
    private bool _hasFittedOnce;
    private int _lastAppliedMetricsDpi;
    private FormWindowState _lastWindowState;
    private System.Collections.Generic.IReadOnlyList<(string Id, string Name)> _cachedMicDevices =
        Array.Empty<(string Id, string Name)>();
    private int _micRefreshGeneration;
    private bool _populatingMicChoices;
    private long _lastMicRefreshTick;

    public SetupForm()
    {
        BeginBuildLayoutSuspension();
        try
        {
            DoubleBuffered = true;
            Text = L10n.F("{0} 设置", "VoiceTyper");
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            ClientSize = new Size(DefaultClientWidthDip, DefaultClientHeightDip);
            MinimumSize = new Size(MinimumWidthDip, MinimumHeightDip);
            StartPosition = FormStartPosition.CenterScreen;
            Font = UiFonts.Get(9.5f);
            BackColor = _theme.WindowBack;
            ForeColor = _theme.TextPrimary;
            BuildSettingsLayout();
            ApplyTheme(_theme);
            WireDraftEvents(this);
            HandleCreated += (_, _) => FluentSettingsTheme.ApplyTitleBar(this, _theme);
            VisibleChanged += (_, _) =>
            {
                RefreshPermissionPolling();
                if (!Visible)
                {
                    StopHotkeyRecording();
                    _micTest.Stop();
                    OnPreviewHudOpacity?.Invoke(_loadedConfig.UI.Opacity);
                }
                else if (_dirty) OnPreviewHudOpacity?.Invoke((double)_opacityField.Value);
            };
            Deactivate += (_, _) => StopHotkeyRecording();
            _permissionPollTimer.Tick += (_, _) => OnPollMicProbe?.Invoke();
            _dirtyDebounceTimer.Tick += (_, _) => FlushPendingDirtyRefresh();
        }
        finally
        {
            EndBuildLayoutSuspension();
        }
    }

    /// <summary>首次显示前按所在屏幕的可用区域收紧窗口：在高 DPI 小屏上若发生压缩则重新居中，
    /// 避免窗口标题栏或底部保存按钮落到屏幕外或偏置左上角。整个过程包裹在重绘冻结内，避免首显跳动。</summary>
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        WithRedrawFrozen(this, () =>
        {
            ApplyDpiDependentMetrics();
            FitToWorkingArea(centerIfShrunk: !_hasFittedOnce);
            _hasFittedOnce = true;
            ConvergeActivePageLayout();
        });
    }

    private void FitToWorkingArea(bool centerIfShrunk = false)
    {
        if (_fittingWindow || IsDisposed || WindowState != FormWindowState.Normal) return;
        _fittingWindow = true;
        try
        {
            var workingArea = Screen.FromControl(this).WorkingArea;
            // 每次从 96 DPI 基准重算最小值，避免在小屏降低后永久丢失下限。
            var desiredMinimum = LogicalToDeviceUnits(new Size(MinimumWidthDip, MinimumHeightDip));
            var desired = new Size(Math.Max(Width, desiredMinimum.Width), Math.Max(Height, desiredMinimum.Height));
            var (size, minimum) = WindowFit.Fit(desired, desiredMinimum, workingArea);
            if (MinimumSize != minimum) MinimumSize = minimum;
            var shrunk = size.Width < Width || size.Height < Height;
            var location = centerIfShrunk && shrunk
                ? WindowFit.Center(size, workingArea)
                : WindowFit.ClampLocation(new Rectangle(Location, size), workingArea);
            var targetBounds = new Rectangle(location, size);
            if (Bounds != targetBounds) Bounds = targetBounds;
        }
        finally { _fittingWindow = false; }
    }

    private void QueueWindowFit()
    {
        if (_windowFitPending || !IsHandleCreated || IsDisposed || Disposing) return;
        _windowFitPending = true;
        BeginInvoke((Action)(() =>
        {
            _windowFitPending = false;
            if (Visible && !IsDisposed)
            {
                ApplyDpiDependentMetrics();
                FitToWorkingArea();
            }
        }));
    }

    private void QueueThemeRefresh()
    {
        if (_themeRefreshPending || !IsHandleCreated || IsDisposed || Disposing) return;
        _themeRefreshPending = true;
        BeginInvoke((Action)(() =>
        {
            _themeRefreshPending = false;
            if (IsDisposed) return;
            var latest = FluentSettingsTheme.Current;
            if (latest != _theme)
            {
                ApplyTheme(latest);
            }
        }));
    }

    private void ApplyDpiDependentMetrics()
    {
        var dpi = DeviceDpi;
        if (_lastAppliedMetricsDpi == dpi) return;
        _lastAppliedMetricsDpi = dpi;
        SuspendLayoutTree(this);
        try
        {
            if (_windowLayout.ColumnStyles.Count > 0)
            {
                _windowLayout.ColumnStyles[0].Width = LogicalToDeviceUnits(SidebarWidthDip);
            }
            _recentDictationsBox.Height = LogicalToDeviceUnits(150);
            ApplyVocabularyGridMetrics();
        }
        finally
        {
            ResumeLayoutTree(this, performLayout: Visible);
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        // 等框架应用建议矩形和子控件缩放后再同步网格/侧栏度量并收紧窗口。
        QueueWindowFit();
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        FitToWorkingArea();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        var restored = _lastWindowState != FormWindowState.Normal && WindowState == FormWindowState.Normal;
        _lastWindowState = WindowState;
        if (restored) QueueWindowFit();
    }

    protected override void WndProc(ref Message m)
    {
        const int WmDisplayChange = 0x007E;
        const int WmSettingChange = 0x001A;
        const int WmThemeChanged = 0x031A;
        base.WndProc(ref m);
        // 分辨率、显示器连接、任务栏工作区变化与系统浅/深色或高对比度切换；不订阅全局静态事件。
        if (m.Msg is WmDisplayChange or WmSettingChange) QueueWindowFit();
        if (m.Msg is WmSettingChange or WmThemeChanged) QueueThemeRefresh();
    }

    private bool _systemInterrupted;

    /// <summary>系统锁屏 / 睡眠期间暂停权限页自动探测轮询，恢复后再按页面可见性与当前状态决定是否重启。</summary>
    public void SetSystemInterrupted(bool interrupted)
    {
        if (_systemInterrupted == interrupted) return;
        _systemInterrupted = interrupted;
        RefreshPermissionPolling();
    }

    /// <summary>
    /// 权限页可见且权限未齐时启动定期轮询（只刷新勾选状态、绝不抢焦点）；离开权限页 / 窗口隐藏 / 系统锁屏 / 权限已齐时停掉。
    /// 真开一次 WASAPI 采集才能探测麦克风可用性，间隔过短会让系统托盘的"麦克风使用中"指示灯反复闪烁，故取 4s。
    /// </summary>
    private void RefreshPermissionPolling()
    {
        var shouldPoll = !_systemInterrupted
            && Visible
            && _selectedTab == SetupTab.Permissions
            && _lastMicProbe is MicProbeResult.AccessDenied or MicProbeResult.NoDevice or MicProbeResult.DeviceFailure;

        if (shouldPoll && !_permissionPollTimer.Enabled)
        {
            _permissionPollTimer.Start();
        }
        else if (!shouldPoll && _permissionPollTimer.Enabled)
        {
            _permissionPollTimer.Stop();
        }
    }

    // ─────────────────────────────────────────────────────────
    // 公共接口
    // ─────────────────────────────────────────────────────────

    public void LoadEditableContent(AppConfig config, bool refreshDevices = true)
    {
        if (_dirty && !_saving) return; // 后台状态刷新或重复打开不能覆盖用户的草稿。
        _loading = true;
        SuspendLayoutTree(this);
        try
        {
            SetLoadedConfig(config.Clone());

            _languageCombo.SelectedItem = config.Asr.LanguageValue;

            _llmEnabledCheck.Checked = config.Llm.Enabled;
            _llmBaseUrlField.Text = config.Llm.BaseUrl;
            var (apiKeyStatus, apiKey) = OnLoadLlmApiKey?.Invoke() ?? (SecretReadStatus.NotSaved, "");
            _llmApiKeyField.Text = apiKey;
            _loadedApiKey = apiKey;
            _llmModelField.Text = config.Llm.Model;
            SetSliderValue(_llmTemperatureField, config.Llm.Temperature);
            _llmMaxTokensField.Value = Math.Clamp(config.Llm.MaxTokens, ConfigLimits.MaxTokensMin, ConfigLimits.MaxTokensMax);
            SetNumberValue(_llmTimeoutField, config.Llm.Timeout);
            _llmStreamCheck.Checked = config.Llm.Stream;
            _llmTraceLogCheck.Checked = config.Llm.TraceLog;
            _llmTraceLogPathField.Text = config.Llm.TraceLogPath ?? "";
            _syncCorrectionVisibility?.Invoke();

            var mods = config.Hotkey.Modifiers.Select(m => m.ToLowerInvariant()).ToHashSet();
            _modCtrl.Checked = mods.Contains("ctrl") || mods.Contains("control");
            _modAlt.Checked = mods.Contains("alt") || mods.Contains("option");
            _modShift.Checked = mods.Contains("shift");
            _modWin.Checked = mods.Any(m => m is "win" or "win_l" or "win_r" or "super" or "command" or "cmd");
            _hotkeyKey.Text = config.Hotkey.Key;
            _hotkeyModeCombo.SelectedItem = config.Hotkey.ModeValue;
            UpdateHotkeyPreview();

            _startupCheck.Checked = StartupRegistration.IsEnabled;
            _interfaceLanguageCombo.SelectedItem = config.UI.InterfaceLanguageValue;
            _readySoundCheck.Checked = config.UI.ReadySound;
            SetSliderValue(_opacityField, config.UI.Opacity);
            _idleUnloadField.Value = Math.Clamp(config.Asr.IdleUnloadMinutes, ConfigLimits.IdleUnloadMinutesMin, ConfigLimits.IdleUnloadMinutesMax);
            _previewWindowField.Value = Math.Clamp(config.Asr.PreviewWindowSeconds, ConfigLimits.PreviewWindowSecondsMin, ConfigLimits.PreviewWindowSecondsMax);
            _preloadCheck.Checked = config.Asr.PreloadOnLaunch;
            _micKeepWarmCheck.Checked = config.Audio.KeepWarm;
            _hudPositionCombo.SelectedItem = config.UI.HudPositionValue;
            _opacityField.Enabled = config.UI.HudPositionValue != HudPlacement.Hidden;
            LoadVocabulary(config.Vocabulary);
            LoadAssistSettings(config.Assist);
            if (refreshDevices)
            {
                // 先用已有缓存（或静态选项）瞬间填充，再在后台线程异步枚举 WASAPI 设备，避免阻塞打开设置窗口。
                PopulateMicChoices(config.Audio.InputDevice, _cachedMicDevices);
                BeginRefreshMicChoices(force: true);
            }
            else
            {
                _populatingMicChoices = true;
                try
                {
                    _micDeviceCombo.Items.Clear();
                    _micDeviceCombo.Items.Add(new MicChoice(config.Audio.InputDevice, config.Audio.InputDevice));
                    _micDeviceCombo.SelectedIndex = 0;
                }
                finally { _populatingMicChoices = false; }
            }

            if (apiKeyStatus == SecretReadStatus.Failed)
            {
                SetMessage(_recognitionMessage, L10n.T("无法读取已保存的 API Key，请重新填写并保存。"), MessageTone.Danger);
            }
            else
            {
                SetMessage(_recognitionMessage, "", MessageTone.Muted);
            }
            SetMessage(_hotkeyMessage, "", MessageTone.Muted);
            _loadedStartup = _startupCheck.Checked;
            // 刚从 _loadedConfig 完整加载完毕，草稿天然干净：直接复位脏状态，推迟 JsonSerializer.Serialize 到用户首次修改时，
            // 避免每次打开设置窗口都在 UI 线程跑两遍全量 JSON 序列化（含首次反射元数据冷启动）。
            _dirty = false;
            _saveRecognitionButton.Enabled = _discardButton.Enabled = false;
            _generalMessage.Text = L10n.T("所有更改已保存");
            SetLabelTone(_generalMessage, MessageTone.Muted);
            UpdateAssistSharedSummary();
            _loading = false;
        }
        finally
        {
            _loading = false;
            ResumeLayoutTree(this, performLayout: Visible);
        }
    }

    /// <summary>二次打开设置窗且配置未变化时跳过全量 LoadEditableContent，仅轻量刷新可能被外部改动的自启勾选与异步设备表。</summary>
    public void RefreshLightweightOnReopen()
    {
        if (!_dirty && !_saving)
        {
            _loading = true;
            try
            {
                _loadedStartup = StartupRegistration.IsEnabled;
                if (_startupCheck.Checked != _loadedStartup)
                {
                    _startupCheck.Checked = _loadedStartup;
                }
            }
            finally
            {
                _loading = false;
            }
        }
        BeginRefreshMicChoices(force: false);
    }

    public void UpdateStatus(
        MicProbeResult micProbe,
        AsrState asrState,
        string? asrFailureMessage,
        double? downloadProgress,
        string hotkeyDisplay,
        string engineStatus,
        string? downloadError = null, string? downloadDetails = null,
        string? modelDirectory = null, string? micProbeDetail = null, string? downloadStatus = null)
    {
        // 下载态不是 AsrState 的成员——下载是 AppCoordinator 的职责，用 downloadProgress
        // 是否非空判定，与 macOS syncSetupWindow(downloadProgress:) 结构一致。
        var isDownloading = downloadProgress is not null;

        var micBanner = micProbe switch
        {
            MicProbeResult.AccessDenied => L10n.T("麦克风权限可能被禁用：请在 Windows 设置 → 隐私和安全 → 麦克风中允许桌面应用访问。"),
            MicProbeResult.NoDevice => L10n.T("未检测到麦克风设备：请插入麦克风或在系统声音设置中启用输入设备。"),
            MicProbeResult.DeviceFailure => L10n.T("麦克风设备打开失败：可能被其他应用独占，或驱动异常。"),
            MicProbeResult.Silent => L10n.T("麦克风已打开但只收到静音：请确认「让桌面应用访问你的麦克风」已打开，且麦克风没有被静音。"),
            _ => null,
        };
        if (micBanner is not null)
        {
            // 「被独占 / 驱动异常」只是按分类的猜测；真实原因（HRESULT、声道数、端点错误）来自探测，
            // 拼在后面让用户与日志可以直接对照，不再需要靠猜。
            if (micProbe == MicProbeResult.DeviceFailure && !string.IsNullOrWhiteSpace(micProbeDetail))
                micBanner = L10n.F("{0}（{1}）", micBanner, micProbeDetail);
            _bannerPanel.Visible = true;
            _bannerPanel.BackColor = _theme.BannerBack;
            _bannerLabel.Text = micBanner;
            _bannerLabel.ForeColor = _theme.BannerText;
        }
        else
        {
            _bannerPanel.Visible = false;
        }

        _lastAsrState = asrState;
        _lastIsDownloading = isDownloading;
        var modelStatusText = ModelStatusText(asrState, isDownloading, asrFailureMessage);
        if (_modelStatusLabel.Text != modelStatusText) _modelStatusLabel.Text = modelStatusText;
        var modelTone = asrState switch
        {
            AsrState.Ready => MessageTone.Success,
            AsrState.Failed => MessageTone.Danger,
            _ => MessageTone.Primary,
        };
        SetLabelTone(_modelStatusLabel, modelTone);

        // 显示模型实际所在的目录（可能来自 ModelScope 缓存或手动指定的 model_dir），而不是一律显示下载目录。
        var pathText = (asrState is AsrState.Ready or AsrState.SuspendedForIdle) && !string.IsNullOrEmpty(modelDirectory)
            ? L10n.F("模型目录：{0}", modelDirectory)
            : "";
        if (_modelPathLabel.Text != pathText) _modelPathLabel.Text = pathText;
        _modelPathLabel.Visible = !string.IsNullOrEmpty(pathText);

        var errText = downloadError ?? "";
        if (_modelErrorLabel.Text != errText) _modelErrorLabel.Text = errText;
        SetLabelTone(_modelErrorLabel, MessageTone.Danger);
        _modelErrorLabel.Visible = !string.IsNullOrEmpty(errText);

        _downloadDetails = downloadDetails ?? "";
        _modelDetailsButton.Visible = !string.IsNullOrEmpty(_downloadDetails);

        var progress = downloadProgress ?? 0;
        _modelProgressBar.Visible = isDownloading;
        _modelProgressBar.Value = Math.Clamp((int)(progress * 100), 0, 100);
        _modelProgressText.Visible = isDownloading;
        var progressText = downloadStatus ?? DownloadStatusText.Format(progress, ModelDownloader.TotalBytes, null);
        if (_modelProgressText.Text != progressText) _modelProgressText.Text = progressText;

        var (actionText, actionEnabled, isPrimary) = isDownloading
            ? (L10n.T("取消下载"), true, false)
            : asrState switch
            {
                AsrState.ModelMissing => (string.IsNullOrEmpty(downloadError) ? L10n.T("开始下载模型") : L10n.T("重试下载"), true, true),
                AsrState.Loading => (L10n.T("加载中..."), false, false),
                AsrState.Ready => (L10n.T("重新加载模型"), true, false),
                AsrState.SuspendedForIdle => (L10n.T("重新加载模型"), true, false),
                AsrState.Failed => (L10n.T("重试加载"), true, true),
                AsrState.Unloaded => (L10n.T("重新加载模型"), true, false),
                _ => (L10n.T("重新加载模型"), true, false),
            };
        // 下载期间本方法每 200ms 来一次；AutoSize 按钮的 Text 赋值会触发布局，值没变就别动它。
        if (_modelActionButton.Text != actionText) _modelActionButton.Text = actionText;
        if (_modelActionButton.Enabled != actionEnabled) _modelActionButton.Enabled = actionEnabled;
        _modelActionButton.Kind = isPrimary ? FluentButtonKind.Primary : FluentButtonKind.Secondary;

        var (micText, micTone) = micProbe switch
        {
            MicProbeResult.Available => (L10n.T("麦克风可用"), MessageTone.Success),
            MicProbeResult.Silent => (L10n.T("麦克风已打开，但只收到静音"), MessageTone.Warning),
            MicProbeResult.AccessDenied => (L10n.T("麦克风不可用：被系统隐私设置阻止"), MessageTone.Danger),
            MicProbeResult.NoDevice => (L10n.T("未检测到麦克风设备"), MessageTone.Danger),
            MicProbeResult.DeviceFailure => (L10n.T("麦克风打开失败：可能被其他应用占用"), MessageTone.Danger),
            _ => (L10n.T("麦克风状态未知"), MessageTone.Warning),
        };
        if (_micStatusLabel.Text != micText) _micStatusLabel.Text = micText;
        SetLabelTone(_micStatusLabel, micTone);

        _lastMicProbe = micProbe;
        RefreshPermissionPolling();
    }

    public void SelectTab(SetupTab tab)
    {
        ShowSettingsPage(tab);
    }

    public void Present()
    {
        var latest = FluentSettingsTheme.Current;
        if (latest != _theme) ApplyTheme(latest);
        var loadedDuringShow = false;
        if (!Visible)
        {
            var wasLoaded = _hasFittedOnce;
            Show();
            loadedDuringShow = !wasLoaded;
        }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        // 首次 Show() 已在 OnLoad 中完成 DPI 度量同步与工作区适配，不立刻重复执行一次全窗重排。
        if (!loadedDuringShow)
        {
            ApplyDpiDependentMetrics();
            FitToWorkingArea();
        }
        BringToFront();
        Activate();
    }

    private static string ModelStatusText(AsrState state, bool isDownloading, string? failureMessage)
    {
        if (isDownloading) return L10n.T("正在下载模型...");

        return state switch
        {
            AsrState.ModelMissing => L10n.T("需要下载语音模型（约 230 MB）"),
            AsrState.Loading => L10n.T("模型加载中..."),
            AsrState.Ready => L10n.T("SenseVoice-Small（int8）· 已就绪"),
            AsrState.SuspendedForIdle => L10n.T("引擎已空闲卸载（下次录音自动重新加载）"),
            AsrState.Unloaded => L10n.T("引擎未加载（空闲卸载后会在下次录音时自动重新加载）"),
            AsrState.Failed => L10n.F("模型加载失败：{0}", failureMessage),
            _ => "",
        };
    }

    // ─────────────────────────────────────────────────────────
    // UI 动作
    // ─────────────────────────────────────────────────────────

    private static void OpenMicrophonePrivacySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "ms-settings:privacy-microphone", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("ui", $"打开麦克风设置失败: {ex.Message}");
        }
    }

    private void HandleModelAction()
    {
        if (_lastIsDownloading)
        {
            OnCancelModelDownload?.Invoke();
            return;
        }

        switch (_lastAsrState)
        {
            case AsrState.ModelMissing:
                OnStartModelDownload?.Invoke();
                break;
            default:
                if (OnReloadModel?.Invoke() is { } rejection) ShowModelActionMessage(rejection);
                break;
        }
    }

    /// <summary>在模型卡片的状态行显示一条操作被拒绝的说明；下一次状态刷新会恢复正常文案。</summary>
    internal void ShowModelActionMessage(string message)
    {
        _modelStatusLabel.Text = message;
        SetLabelTone(_modelStatusLabel, MessageTone.Warning);
    }

    private void UpdateHotkeyPreview()
    {
        var key = _hotkeyKey.Text.Trim();
        // 单独修饰键本身就是完整热键：组合键的修饰键选择不再适用。
        var modifierOnly = ModifierHotkeys.IsModifierOnlyKey(key);
        foreach (var c in new[] { _modCtrl, _modAlt, _modShift, _modWin }) c.Enabled = !modifierOnly;
        if (modifierOnly)
        {
            _hotkeyPreview.Text = ModifierHotkeys.DisplayName(key) ?? key;
            return;
        }

        var parts = new System.Collections.Generic.List<string>();
        if (_modCtrl.Checked) parts.Add("Ctrl");
        if (_modAlt.Checked) parts.Add("Alt");
        if (_modShift.Checked) parts.Add("Shift");
        if (_modWin.Checked) parts.Add("Win");
        if (!string.IsNullOrEmpty(key)) parts.Add(key.ToUpperInvariant());
        _hotkeyPreview.Text = parts.Count == 0 ? "—" : string.Join(" + ", parts);
    }

    private async Task HandleTestLlmCorrection()
    {
        if (OnTestLlmCorrection is null) return;

        var baseUrl = _llmBaseUrlField.Text.Trim();
        var model = _llmModelField.Text.Trim();
        var apiKey = _llmApiKeyField.Text.Trim();
        if (baseUrl.Length == 0)
        {
            SetMessage(_recognitionMessage, L10n.T("请先填写服务地址（Base URL）。"), MessageTone.Danger);
            return;
        }
        var resolved = LlmEndpoint.Resolve(baseUrl);
        if (resolved.Url is null)
        {
            SetMessage(_recognitionMessage, resolved.ErrorMessage, MessageTone.Danger);
            return;
        }
        if (model.Length == 0)
        {
            SetMessage(_recognitionMessage, L10n.T("请填写模型名称。"), MessageTone.Danger);
            return;
        }
        if (apiKey.Length == 0 && !LlmEndpoint.AllowsEmptyApiKey(baseUrl))
        {
            SetMessage(_recognitionMessage, L10n.T("请填写 API Key（本机 localhost 服务可留空）。"), MessageTone.Danger);
            return;
        }

        var llmConfig = new LlmConfig
        {
            Enabled = true,
            BaseUrl = baseUrl,
            Model = model,
            Temperature = (double)_llmTemperatureField.Value,
            MaxTokens = (int)_llmMaxTokensField.Value,
            Timeout = (double)_llmTimeoutField.Value,
            Stream = _llmStreamCheck.Checked,
        };

        _llmTestButton.Enabled = false;
        SetMessage(_recognitionMessage, L10n.T("正在测试连接…"), MessageTone.Muted);
        try
        {
            var result = await OnTestLlmCorrection(llmConfig, _llmApiKeyField.Text).ConfigureAwait(true);
            SetMessage(_recognitionMessage, result.Message, result.Ok ? MessageTone.Success : MessageTone.Danger);
        }
        catch (Exception ex)
        {
            SetMessage(_recognitionMessage, L10n.F("连接测试失败：{0}", ex.Message), MessageTone.Danger);
        }
        finally
        {
            _llmTestButton.Enabled = true;
        }
    }

    // ─── 录制热键 ─────────────────────────────────────────────

    private void ToggleHotkeyRecording(bool forAssist = false)
    {
        if (_isRecordingHotkey)
        {
            var wasSameTarget = _recordingAssistHotkey == forAssist;
            StopHotkeyRecording();
            if (wasSameTarget) return;
        }
        var targetMsg = forAssist ? _assistMessage : _hotkeyMessage;
        var targetBtn = forAssist ? _recordAssistHotkeyButton : _recordHotkeyButton;
        if (OnBeginHotkeyRecording?.Invoke() == false)
        {
            SetMessage(targetMsg, L10n.T("正在听写，请等这一段结束后再录制热键。"), MessageTone.Danger);
            return;
        }
        _isRecordingHotkey = true;
        _recordingAssistHotkey = forAssist;
        targetBtn.Text = L10n.T("停止录制");
        SetMessage(targetMsg, L10n.T("请按下要使用的快捷键（Esc 取消）……"), MessageTone.Accent);
        ActiveControl = null; // 焦点离开输入框，按键才会走到 ProcessCmdKey
    }

    private void StopHotkeyRecording()
    {
        if (!_isRecordingHotkey) return;
        _isRecordingHotkey = false;
        _recordHotkeyButton.Text = L10n.T("录制热键");
        _recordAssistHotkeyButton.Text = L10n.T("录制独立热键");
        _recordingAssistHotkey = false;
        OnEndHotkeyRecording?.Invoke();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!_isRecordingHotkey) return base.ProcessCmdKey(ref msg, keyData);

        var forAssist = _recordingAssistHotkey;
        var targetMsg = forAssist ? _assistMessage : _hotkeyMessage;
        var code = (int)(keyData & Keys.KeyCode);
        var modifiers = keyData & Keys.Modifiers;
        var win = (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
        var result = HotkeyRecording.Interpret(code, modifiers.HasFlag(Keys.Control), modifiers.HasFlag(Keys.Alt), modifiers.HasFlag(Keys.Shift), win);
        switch (result.Kind)
        {
            case HotkeyRecording.Kind.WaitForMore:
                break;
            case HotkeyRecording.Kind.Cancel:
                SetMessage(targetMsg, L10n.T("已取消录制。"), MessageTone.Muted);
                StopHotkeyRecording();
                break;
            case HotkeyRecording.Kind.NeedModifier:
                SetMessage(targetMsg, L10n.T("至少选择一个修饰键（Ctrl/Alt/Shift/Win），否则会拦截普通输入。"), MessageTone.Danger);
                break;
            case HotkeyRecording.Kind.Unsupported:
                SetMessage(targetMsg, L10n.T("这个键不能用作热键，请换一个（字母、数字、F1–F12、方向键等）。"), MessageTone.Danger);
                break;
            default:
                if (forAssist)
                {
                    _rwModCtrl.Checked = result.Modifiers!.Contains("ctrl");
                    _rwModAlt.Checked = result.Modifiers!.Contains("alt");
                    _rwModShift.Checked = result.Modifiers!.Contains("shift");
                    _rwModWin.Checked = result.Modifiers!.Contains("win");
                    _rwHotkeyKey.Text = result.Key!;
                    UpdateAssistHotkeyPreview();
                    var recorded = L10n.F("已录制：{0}，点「保存并应用」生效。", _rwHotkeyPreview.Text);
                    if (HotkeyRecording.ConflictNote(result.Key!, result.Modifiers!) is { } conflict)
                        SetMessage(_assistMessage, recorded + "\n" + conflict, MessageTone.Warning);
                    else
                        SetMessage(_assistMessage, recorded, MessageTone.Success);
                }
                else
                {
                    _modCtrl.Checked = result.Modifiers!.Contains("ctrl");
                    _modAlt.Checked = result.Modifiers!.Contains("alt");
                    _modShift.Checked = result.Modifiers!.Contains("shift");
                    _modWin.Checked = result.Modifiers!.Contains("win");
                    _hotkeyKey.Text = result.Key!;
                    UpdateHotkeyPreview();
                    var recorded = L10n.F("已录制：{0}，点「保存并应用」生效。", _hotkeyPreview.Text);
                    if (HotkeyRecording.ConflictNote(result.Key!, result.Modifiers!) is { } conflict)
                        SetMessage(_hotkeyMessage, recorded + "\n" + conflict, MessageTone.Warning);
                    else
                        SetMessage(_hotkeyMessage, recorded, MessageTone.Success);
                }
                StopHotkeyRecording();
                break;
        }
        return true; // 录制期间吞掉所有按键，不让它们落到窗口里的别的控件上
    }

    /// <summary>用给定设备列表填充麦克风下拉框：若选项与当前选中值均无变化则跳过，避免闪烁或打断展开态。</summary>
    private void PopulateMicChoices(string selectedValue, System.Collections.Generic.IReadOnlyList<(string Id, string Name)> devices)
    {
        var choices = MicChoice.Build(selectedValue, devices);
        var selected = choices.First(c => c.Value == selectedValue);
        if (_micDeviceCombo.Items.Count == choices.Count
            && Equals(_micDeviceCombo.SelectedItem, selected)
            && Enumerable.Range(0, choices.Count).All(i => Equals(_micDeviceCombo.Items[i], choices[i])))
        {
            return;
        }

        _populatingMicChoices = true;
        try
        {
            _micDeviceCombo.BeginUpdate();
            _micDeviceCombo.Items.Clear();
            foreach (var choice in choices) _micDeviceCombo.Items.Add(choice);
            _micDeviceCombo.SelectedItem = selected;
            _micDeviceCombo.EndUpdate();
        }
        finally
        {
            _populatingMicChoices = false;
        }
    }

    /// <summary>后台线程枚举 WASAPI 采集设备并回填下拉框；版本号保证乱序结果不覆盖最新刷新。</summary>
    private void BeginRefreshMicChoices(bool force = false)
    {
        if (!force && _lastMicRefreshTick != 0 && Environment.TickCount64 - _lastMicRefreshTick < 2000) return;
        var generation = ++_micRefreshGeneration;
        _ = Task.Run(AudioDeviceCatalog.ListCaptureDeviceNames).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var devices = t.Result;
            void Apply()
            {
                if (IsDisposed || Disposing || generation != _micRefreshGeneration) return;
                _cachedMicDevices = devices;
                _lastMicRefreshTick = Environment.TickCount64;
                PopulateMicChoices(CurrentMicDraftValue(), devices);
            }
            if (IsHandleCreated && !IsDisposed)
            {
                try { BeginInvoke((Action)Apply); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
            else
            {
                UiDispatcher.Post(Apply);
            }
        }, TaskScheduler.Default);
    }

    /// <summary>下拉框当前选中的设备（配置值）；没有选中项时回落到已保存值。</summary>
    private string CurrentMicDraftValue() =>
        (_micDeviceCombo.SelectedItem as MicChoice)?.Value ?? _loadedConfig.Audio.InputDevice;

    public void MicTestLevel(float rms) => _micTest.ReportLevel(rms);

    /// <summary>麦克风测试已结束；<paramref name="reason"/> 非空时是失败 / 被打断的原因。</summary>
    public void MicTestStopped(string? reason) => _micTest.ReportStopped(reason);

    /// <summary>刷新「诊断与帮助」里的最近听写耗时（从新到旧）。</summary>
    public void UpdateRecentDictations(IReadOnlyList<string> newestFirst)
    {
        _recentDictationsBox.Text = newestFirst.Count == 0
            ? L10n.T("（还没有听写记录）")
            : string.Join(Environment.NewLine, newestFirst);
    }

    private void CopyDiagnostics()
    {
        var report = OnBuildDiagnostics?.Invoke();
        if (string.IsNullOrEmpty(report)) return;
        try
        {
            Clipboard.SetText(report);
            SetMessage(_generalMessage, L10n.T("诊断信息已复制到剪贴板。"), MessageTone.Success);
        }
        catch (Exception error)
        {
            // 剪贴板被别的进程占着：让用户重试，不吞异常。
            AppLog.Warn("ui", $"复制诊断信息失败：{error.GetType().Name}");
            SetMessage(_generalMessage, L10n.T("复制失败，请重试。"), MessageTone.Danger);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            FlushPendingDirtyRefresh();
            if (_dirty)
            {
                var saveAndClose = new TaskDialogButton(L10n.T("保存并关闭"));
                var discardAndClose = new TaskDialogButton(L10n.T("放弃更改"));
                var cancelClose = new TaskDialogButton(L10n.T("取消"));
                var page = new TaskDialogPage
                {
                    Caption = L10n.T("有未保存的更改"),
                    Heading = L10n.T("关闭窗口前是否保存更改？"),
                    Text = L10n.T("选择「放弃更改」将恢复为当前已生效的配置，不保留未保存草稿。"),
                    Icon = TaskDialogIcon.Warning,
                    Buttons = { saveAndClose, discardAndClose, cancelClose },
                    DefaultButton = saveAndClose,
                    AllowCancel = true,
                };
                var chosen = TaskDialog.ShowDialog(this, page);
                if (ReferenceEquals(chosen, saveAndClose))
                {
                    _ = SaveAndHideAfterCloseAsync();
                    return;
                }
                if (ReferenceEquals(chosen, discardAndClose))
                {
                    DiscardChanges();
                    Hide();
                    OnUserClosedWindow?.Invoke();
                    return;
                }
                // 取消关窗：停留在当前页面继续编辑。
                return;
            }
            Hide();
            OnUserClosedWindow?.Invoke();
        }
        base.OnFormClosing(e);
    }

    private async Task SaveAndHideAfterCloseAsync()
    {
        await HandleSaveAll().ConfigureAwait(true);
        if (!_dirty && !IsDisposed)
        {
            Hide();
            OnUserClosedWindow?.Invoke();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _permissionPollTimer.Stop();
            _permissionPollTimer.Dispose();
            _dirtyDebounceTimer.Stop();
            _dirtyDebounceTimer.Dispose();
            _monoFont?.Dispose();
            foreach (var menu in _disposableMenus) menu.Dispose();
            _disposableMenus.Clear();
        }
        base.Dispose(disposing);
    }
}
