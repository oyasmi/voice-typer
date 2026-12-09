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

internal enum SetupTab { Recognition = 0, Hotkey = 1, Permissions = 2, General = 3, Correction = 4, Vocabulary = 5, Rewrite = 6 }

/// <summary>麦克风下拉框的一项：<see cref="Value"/> 是写进 <c>audio.input_device</c> 的值。</summary>
internal sealed record MicChoice(string Value, string Label)
{
    public override string ToString() => Label;

    /// <summary>下拉框的全部选项：自动 / 跟随系统 / 当前所有输入设备；已保存的设备不在线时保留一项。
    /// 设置页与首启引导共用，两处的选项与文案必须一致。</summary>
    public static System.Collections.Generic.List<MicChoice> Build(string selectedValue)
    {
        var choices = new System.Collections.Generic.List<MicChoice>
        {
            new(AudioConfig.Auto, L10n.T("自动（戴蓝牙耳机时改用内置麦克风）")),
            new(AudioConfig.System, L10n.T("跟随系统默认输入")),
        };
        foreach (var device in AudioDeviceCatalog.ListCaptureDevices())
        {
            choices.Add(new MicChoice(device.Id, device.Name));
        }
        if (choices.All(c => c.Value != selectedValue))
        {
            choices.Add(new MicChoice(selectedValue, L10n.T("（已保存的设备，当前未连接）")));
        }
        return choices;
    }
}

/// <summary>
/// 设置窗口：侧栏导航、跨页草稿和统一保存。
/// 所有方法必须在 UI 线程调用。
/// </summary>
internal sealed partial class SetupForm : Form
{
    /// <summary>统一保存：draft + 新 API Key（null = 密钥未改动）。由协调器作为单一事务处理
    /// —— 先校验、先判断是否允许应用，通过之后再依次写密钥与配置，任一步失败给出分状态提示，
    /// 不出现"密钥已落盘但提示保存失败"（R2-4）。</summary>
    public Func<AppConfig, string?, Task>? OnSaveRecognition;
    /// <summary>双密钥槽统一保存（RW-2）：优先于 <see cref="OnSaveRecognition"/>，同时传递校对密钥与改写独立密钥。</summary>
    public Func<AppConfig, string?, string?, Task>? OnSaveAll;
    /// <summary>区分"从未保存"与"读取失败"（DPAPI 解密失败等）；后者应向用户展示明确提示（R4-06）。</summary>
    public Func<(SecretReadStatus Status, string ApiKey)>? OnLoadLlmApiKey;
    /// <summary>读取改写独立密钥槽（<see cref="SecretSlot.LlmRewrite"/>）。</summary>
    public Func<(SecretReadStatus Status, string ApiKey)>? OnLoadRewriteApiKey;
    public Action? OnStartModelDownload;
    public Action? OnCancelModelDownload;
    /// <summary>请求重新加载模型；返回非 null 表示被拒绝（如正在听写），内容是展示给用户的原因。</summary>
    public Func<string?>? OnReloadModel;
    public Func<LlmConfig, string, Task<LlmTestResult>>? OnTestLlmCorrection;
    /// <summary>设置页「测试改写」沙盒回调（RW-7 §9.3）。</summary>
    public Func<ResolvedLlmConfig, Task<LlmTestResult>>? OnTestLlmRewrite;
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
    /// <summary>权限页可见且麦克风未就绪时的自愈轮询（R4-14：只刷新勾选状态，绝不
    /// 在轮询路径里抢焦点）。</summary>
    private readonly System.Windows.Forms.Timer _permissionPollTimer = new() { Interval = 4000 };

    // ─ 顶部横幅 ────────────────────────────────────────────────
    private readonly Panel _bannerPanel = new();
    private readonly Label _bannerLabel = new();
    private readonly Button _bannerOpenMicSettings = new();

    // ─ Tab 1：识别 ────────────────────────────────────────────
    private readonly Label _modelStatusLabel = new();
    private readonly Label _modelPathLabel = new();
    private readonly Label _modelErrorLabel = new();
    private readonly ProgressBar _modelProgressBar = new();
    private readonly Button _modelActionButton = new();
    private readonly ComboBox _languageCombo = new();
    private readonly CheckBox _llmEnabledCheck = new();
    private readonly TextBox _llmBaseUrlField = new();
    private readonly TextBox _llmApiKeyField = new();
    /// <summary>LoadEditableContent 时载入的 API Key 原值，用于判断用户是否改动了密钥。</summary>
    private string _loadedApiKey = "";
    private readonly TextBox _llmModelField = new();
    private readonly NumericUpDown _llmTemperatureField = new();
    private readonly NumericUpDown _llmMaxTokensField = new();
    private readonly NumericUpDown _llmTimeoutField = new();
    private readonly CheckBox _llmStreamCheck = new();
    private readonly CheckBox _llmTraceLogCheck = new();
    private readonly TextBox _llmTraceLogPathField = new();
    private readonly Button _revealTraceLogButton = new();
    private readonly Button _clearTraceLogButton = new();
    private readonly Button _llmTestButton = new();
    private readonly Label _recognitionMessage = new();
    private readonly Button _saveRecognitionButton = new();

    // ─ Tab 2：热键 ────────────────────────────────────────────
    private readonly CheckBox _modCtrl = new();
    private readonly CheckBox _modAlt = new();
    private readonly CheckBox _modShift = new();
    private readonly CheckBox _modWin = new();
    private readonly TextBox _hotkeyKey = new();
    private readonly Label _hotkeyPreview = new();
    private readonly ComboBox _hotkeyModeCombo = new();
    private readonly Button _useRightCtrlButton = new();
    private readonly Button _useCtrlTabButton = new();
    private readonly Button _recordHotkeyButton = new();
    private bool _isRecordingHotkey;
    private bool _recordingRewriteHotkey;

    private readonly Label _hotkeyMessage = new();

    // ─ Tab 3：权限 ────────────────────────────────────────────
    private readonly Label _micStatusLabel = new();
    private readonly Button _micRetryButton = new();
    private readonly Button _micOpenSettingsButton = new();

    // ─ Tab 4：通用 ────────────────────────────────────────────
    private readonly CheckBox _startupCheck = new();
    private readonly ComboBox _interfaceLanguageCombo = new();
    private readonly NumericUpDown _opacityField = new();
    private readonly NumericUpDown _idleUnloadField = new();
    private readonly NumericUpDown _previewWindowField = new();
    private readonly ComboBox _micDeviceCombo = new();
    private readonly ComboBox _hudPositionCombo = new();
    private readonly CheckBox _preloadCheck = new();

    private readonly Label _generalMessage = new();

    private SetupTab _selectedTab = SetupTab.Hotkey;
    private readonly Label _versionLabel = new();
    private readonly TableLayoutPanel _windowLayout = new();
    private bool _fittingWindow;
    private bool _windowFitPending;
    private FormWindowState _lastWindowState;

    public SetupForm()
    {
        SuspendLayout();
        Text = L10n.F("{0} 设置", "VoiceTyper");
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(1000, 660);
        MinimumSize = new Size(720, 480);
        StartPosition = FormStartPosition.CenterScreen;
        Font = UiFonts.Get(9f);
        BackColor = Color.FromArgb(247, 248, 250);
        BuildSettingsLayout();
        WireDraftEvents(this);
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
        ResumeLayout(true);
    }
    /// <summary>首次显示前按所在屏幕的可用区域收紧窗口：设计尺寸按逻辑像素写死，
    /// 缩放后在常见笔记本屏幕上会超出可用区域（标题栏或保存按钮落到屏幕外）。</summary>
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitToWorkingArea();
    }

    private void FitToWorkingArea()
    {
        if (_fittingWindow || IsDisposed || WindowState != FormWindowState.Normal) return;
        _fittingWindow = true;
        try
        {
            var workingArea = Screen.FromControl(this).WorkingArea;
            // 每次从 96 DPI 基准重算最小值，避免在小屏降低后永久丢失下限。
            // 控件缩放仍完全交给 WinForms，这里只约束顶层窗口的物理像素边界。
            var desiredMinimum = LogicalToDeviceUnits(new Size(720, 480));
            var desired = new Size(Math.Max(Width, desiredMinimum.Width), Math.Max(Height, desiredMinimum.Height));
            var (size, minimum) = WindowFit.Fit(desired, desiredMinimum, workingArea);
            MinimumSize = minimum;
            var bounds = new Rectangle(Location, size);
            Bounds = new Rectangle(WindowFit.ClampLocation(bounds, workingArea), size);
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
            if (Visible && !IsDisposed) FitToWorkingArea();
        }));
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        // 等框架应用建议矩形和子控件缩放后再收紧，避免被后续 DPI 处理覆盖。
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
        base.WndProc(ref m);
        // 分辨率、显示器连接、任务栏工作区变化；不订阅全局静态事件。
        if (m.Msg is WmDisplayChange or WmSettingChange) QueueWindowFit();
    }

    /// <summary>
    /// 权限页可见且权限未齐时启动 2–5s 轮询（对齐 macOS bb25282 权限页轮询、5ac5aab R4-14
    /// 的抢焦点修复）；离开权限页/窗口隐藏/权限已齐时停掉。真开一次 WASAPI 采集才能探测
    /// 麦克风可用性，2s 一次会让系统托盘的"麦克风使用中"指示灯反复闪烁，故放宽到 4s
    /// （Windows 独有的适配，需真机复测）。
    /// </summary>
    private void RefreshPermissionPolling()
    {
        var shouldPoll = Visible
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
        SetLoadedConfig(config.Clone());

        _languageCombo.SelectedItem = config.Asr.LanguageValue;

        _llmEnabledCheck.Checked = config.Llm.Enabled;
        _llmBaseUrlField.Text = config.Llm.BaseUrl;
        var (apiKeyStatus, apiKey) = OnLoadLlmApiKey?.Invoke() ?? (SecretReadStatus.NotSaved, "");
        _llmApiKeyField.Text = apiKey;
        _loadedApiKey = apiKey;
        _llmModelField.Text = config.Llm.Model;
        SetNumberValue(_llmTemperatureField, config.Llm.Temperature);
        _llmMaxTokensField.Value = Math.Clamp(config.Llm.MaxTokens, ConfigLimits.MaxTokensMin, ConfigLimits.MaxTokensMax);
        SetNumberValue(_llmTimeoutField, config.Llm.Timeout);
        _llmStreamCheck.Checked = config.Llm.Stream;
        _llmTraceLogCheck.Checked = config.Llm.TraceLog;
        _llmTraceLogPathField.Text = config.Llm.TraceLogPath ?? "";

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
        SetNumberValue(_opacityField, config.UI.Opacity);
        _idleUnloadField.Value = Math.Clamp(config.Asr.IdleUnloadMinutes, ConfigLimits.IdleUnloadMinutesMin, ConfigLimits.IdleUnloadMinutesMax);
        _previewWindowField.Value = Math.Clamp(config.Asr.PreviewWindowSeconds, ConfigLimits.PreviewWindowSecondsMin, ConfigLimits.PreviewWindowSecondsMax);
        _preloadCheck.Checked = config.Asr.PreloadOnLaunch;
        _hudPositionCombo.SelectedItem = config.UI.HudPositionValue;
        LoadVocabulary(config.Vocabulary);
        LoadRewriteSettings(config.Rewrite);
        if (refreshDevices) RefreshMicChoices(config.Audio.InputDevice);
        else
        {
            _micDeviceCombo.Items.Clear();
            _micDeviceCombo.Items.Add(new MicChoice(config.Audio.InputDevice, config.Audio.InputDevice));
            _micDeviceCombo.SelectedIndex = 0;
        }

        if (apiKeyStatus == SecretReadStatus.Failed)
        {
            SetMessage(_recognitionMessage, L10n.T("无法读取已保存的 API Key，请重新填写并保存。"), Color.Firebrick);
        }
        else
        {
            _recognitionMessage.Text = "";
        }
        _hotkeyMessage.Text = "";
        _hotkeyMessage.Visible = false;
        _generalMessage.Text = "";
        _loadedStartup = _startupCheck.Checked;
        _loading = false;
        RefreshDirtyState();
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
        // 是否非空判定，与 macOS syncSetupWindow(downloadProgress:) 结构一致（W-00）。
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
                micBanner += $"（{micProbeDetail}）";
            _bannerPanel.Visible = true;
            _bannerPanel.BackColor = Color.FromArgb(255, 245, 220);
            _bannerLabel.Text = micBanner;
            _bannerLabel.ForeColor = Color.FromArgb(120, 70, 0);
        }
        else
        {
            _bannerPanel.Visible = false;
        }

        _lastAsrState = asrState;
        _lastIsDownloading = isDownloading;
        _modelStatusLabel.Text = ModelStatusText(asrState, isDownloading, asrFailureMessage);
        // 显示模型实际所在的目录（可能来自 ModelScope 缓存或手动指定的 model_dir），而不是一律显示下载目录。
        _modelPathLabel.Text = (asrState is AsrState.Ready or AsrState.SuspendedForIdle) && !string.IsNullOrEmpty(modelDirectory)
            ? L10n.F("模型目录：{0}", modelDirectory)
            : "";
        _modelErrorLabel.Text = downloadError ?? "";
        _downloadDetails = downloadDetails ?? "";
        _modelDetailsButton.Visible = !string.IsNullOrEmpty(_downloadDetails);
        _modelStatusLabel.ForeColor = asrState == AsrState.Ready ? Color.SeaGreen : ForeColor;
        _modelErrorLabel.Visible = !string.IsNullOrEmpty(downloadError);

        var progress = downloadProgress ?? 0;
        _modelProgressBar.Visible = isDownloading;
        _modelProgressBar.Value = Math.Clamp((int)(progress * 100), 0, 100);
        _modelProgressText.Visible = isDownloading;
        _modelProgressText.Text = downloadStatus ?? DownloadStatusText.Format(progress, ModelDownloader.TotalBytes, null);

        var (actionText, actionEnabled) = isDownloading
            ? (L10n.T("取消下载"), true)
            : asrState switch
            {
                AsrState.ModelMissing => (string.IsNullOrEmpty(downloadError) ? L10n.T("开始下载模型") : L10n.T("重试下载"), true),
                AsrState.Loading => (L10n.T("加载中..."), false),
                AsrState.Ready => (L10n.T("重新加载模型"), true),
                AsrState.SuspendedForIdle => (L10n.T("重新加载模型"), true),
                AsrState.Failed => (L10n.T("重试加载"), true),
                AsrState.Unloaded => (L10n.T("重新加载模型"), true),
                _ => (L10n.T("重新加载模型"), true),
            };
        // 下载期间本方法每 200ms 来一次；AutoSize 按钮的 Text 赋值会触发布局，值没变就别动它。
        if (_modelActionButton.Text != actionText) _modelActionButton.Text = actionText;
        if (_modelActionButton.Enabled != actionEnabled) _modelActionButton.Enabled = actionEnabled;

        (_micStatusLabel.Text, _micStatusLabel.ForeColor) = micProbe switch
        {
            MicProbeResult.Available => (L10n.T("麦克风可用"), Color.SeaGreen),
            MicProbeResult.Silent => (L10n.T("麦克风已打开，但只收到静音"), Color.DarkGoldenrod),
            MicProbeResult.AccessDenied => (L10n.T("麦克风不可用：被系统隐私设置阻止"), Color.Firebrick),
            MicProbeResult.NoDevice => (L10n.T("未检测到麦克风设备"), Color.Firebrick),
            MicProbeResult.DeviceFailure => (L10n.T("麦克风打开失败：可能被其他应用占用"), Color.Firebrick),
            _ => (L10n.T("麦克风状态未知"), Color.DarkGoldenrod),
        };

        _lastMicProbe = micProbe;
        RefreshPermissionPolling();
    }

    public void SelectTab(SetupTab tab)
    {
        ShowSettingsPage(tab);
    }
    public void Present()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        FitToWorkingArea();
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
    // UI 构建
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
        _modelStatusLabel.ForeColor = Color.FromArgb(180, 100, 0);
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
        _hotkeyPreview.Text = parts.Count == 0 ? "—" : string.Join("+", parts);
    }

    private async Task HandleTestLlmCorrection()
    {
        if (OnTestLlmCorrection is null) return;

        var llmConfig = new LlmConfig
        {
            Enabled = true,
            BaseUrl = _llmBaseUrlField.Text.Trim(),
            Model = string.IsNullOrWhiteSpace(_llmModelField.Text) ? "gpt-4o-mini" : _llmModelField.Text.Trim(),
            Temperature = (double)_llmTemperatureField.Value,
            MaxTokens = (int)_llmMaxTokensField.Value,
            Timeout = (double)_llmTimeoutField.Value,
            Stream = _llmStreamCheck.Checked,
        };

        _llmTestButton.Enabled = false;
        SetMessage(_recognitionMessage, L10n.T("正在测试纠错..."), Color.Gray);
        try
        {
            var result = await OnTestLlmCorrection(llmConfig, _llmApiKeyField.Text).ConfigureAwait(true);
            SetMessage(_recognitionMessage, result.Message, result.Ok ? Color.SeaGreen : Color.Firebrick);
        }
        catch (Exception ex)
        {
            SetMessage(_recognitionMessage, L10n.F("纠错测试失败：{0}", ex.Message), Color.Firebrick);
        }
        finally
        {
            _llmTestButton.Enabled = true;
        }
    }

    // ─── 录制热键 ─────────────────────────────────────────────

    private void ToggleHotkeyRecording(bool forRewrite = false)
    {
        if (_isRecordingHotkey)
        {
            var wasSameTarget = _recordingRewriteHotkey == forRewrite;
            StopHotkeyRecording();
            if (wasSameTarget) return;
        }
        var targetMsg = forRewrite ? _rewriteMessage : _hotkeyMessage;
        var targetBtn = forRewrite ? _recordRewriteHotkeyButton : _recordHotkeyButton;
        if (OnBeginHotkeyRecording?.Invoke() == false)
        {
            SetMessage(targetMsg, L10n.T("正在听写，请等这一段结束后再录制热键。"), Color.Firebrick);
            return;
        }
        _isRecordingHotkey = true;
        _recordingRewriteHotkey = forRewrite;
        targetBtn.Text = L10n.T("停止录制");
        SetMessage(targetMsg, L10n.T("请按下要使用的快捷键（Esc 取消）……"), Color.RoyalBlue);
        ActiveControl = null; // 焦点离开输入框，按键才会走到 ProcessCmdKey
    }

    private void StopHotkeyRecording()
    {
        if (!_isRecordingHotkey) return;
        _isRecordingHotkey = false;
        _recordHotkeyButton.Text = L10n.T("录制热键");
        _recordRewriteHotkeyButton.Text = L10n.T("录制改写热键");
        _recordingRewriteHotkey = false;
        OnEndHotkeyRecording?.Invoke();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!_isRecordingHotkey) return base.ProcessCmdKey(ref msg, keyData);

        var forRewrite = _recordingRewriteHotkey;
        var targetMsg = forRewrite ? _rewriteMessage : _hotkeyMessage;
        var code = (int)(keyData & Keys.KeyCode);
        var modifiers = keyData & Keys.Modifiers;
        var win = (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
        var result = HotkeyRecording.Interpret(code, modifiers.HasFlag(Keys.Control), modifiers.HasFlag(Keys.Alt), modifiers.HasFlag(Keys.Shift), win);
        switch (result.Kind)
        {
            case HotkeyRecording.Kind.WaitForMore:
                break;
            case HotkeyRecording.Kind.Cancel:
                SetMessage(targetMsg, L10n.T("已取消录制。"), Color.Gray);
                StopHotkeyRecording();
                break;
            case HotkeyRecording.Kind.NeedModifier:
                SetMessage(targetMsg, L10n.T("至少选择一个修饰键（Ctrl/Alt/Shift/Win），否则会拦截普通输入。"), Color.Firebrick);
                break;
            case HotkeyRecording.Kind.Unsupported:
                SetMessage(targetMsg, L10n.T("这个键不能用作热键，请换一个（字母、数字、F1–F12、方向键等）。"), Color.Firebrick);
                break;
            default:
                if (forRewrite)
                {
                    _rwModCtrl.Checked = result.Modifiers!.Contains("ctrl");
                    _rwModAlt.Checked = result.Modifiers!.Contains("alt");
                    _rwModShift.Checked = result.Modifiers!.Contains("shift");
                    _rwModWin.Checked = result.Modifiers!.Contains("win");
                    _rwHotkeyKey.Text = result.Key!;
                    UpdateRewriteHotkeyPreview();
                    var recorded = L10n.F("已录制：{0}，点「保存并应用」生效。", _rwHotkeyPreview.Text);
                    SetMessage(_rewriteMessage, recorded, Color.SeaGreen);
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
                        SetMessage(_hotkeyMessage, recorded + "\n" + conflict, Color.DarkOrange);
                    else
                        SetMessage(_hotkeyMessage, recorded, Color.SeaGreen);
                }
                StopHotkeyRecording();
                break;
        }
        return true; // 录制期间吞掉所有按键，不让它们落到窗口里的别的控件上
    }

    /// <summary>刷新麦克风下拉框：自动 / 跟随系统 / 当前所有输入设备。已保存的设备不在线时保留一项，
    /// 免得保存别的设置时把它悄悄改回"自动"。</summary>
    private void RefreshMicChoices(string selectedValue)
    {
        var choices = MicChoice.Build(selectedValue);
        _micDeviceCombo.BeginUpdate();
        _micDeviceCombo.Items.Clear();
        foreach (var choice in choices) _micDeviceCombo.Items.Add(choice);
        _micDeviceCombo.SelectedItem = choices.First(c => c.Value == selectedValue);
        _micDeviceCombo.EndUpdate();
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
            SetMessage(_generalMessage, L10n.T("诊断信息已复制到剪贴板。"), Color.SeaGreen);
        }
        catch (Exception error)
        {
            // 剪贴板被别的进程占着：让用户重试，不吞异常。
            AppLog.Warn("ui", $"复制诊断信息失败：{error.GetType().Name}");
            SetMessage(_generalMessage, L10n.T("复制失败，请重试。"), Color.Firebrick);
        }
    }

    private static void SetMessage(Label label, string text, Color color)
    {
        label.Text = text;
        label.Visible = !string.IsNullOrEmpty(text);
        label.ForeColor = color;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 关闭按钮保留草稿并隐藏到托盘；取消浮窗的临时预览。
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            OnUserClosedWindow?.Invoke();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _permissionPollTimer.Stop();
            _permissionPollTimer.Dispose();
            _monoFont?.Dispose();
        }
        base.Dispose(disposing);
    }
}
