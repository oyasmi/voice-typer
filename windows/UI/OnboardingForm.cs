using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.Asr;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Support;

namespace VoiceTyper.UI;

/// <summary>
/// 首启引导：欢迎 → 麦克风 → 语音模型 → 试一试。对应 macOS 的 <c>OnboardingView</c>。
///
/// 首页采用与 macOS 对齐的「一键三用：听写 · 改写 · 回复」卡片，
/// 并统一接入 Win11 Fluent 2 浅/深/高对比度色板、滚动视口与 <see cref="WindowFit"/> 高 DPI 适配。
/// 最后一步会让用户在窗口自己的输入框里跑一次<b>真实</b>听写（热键 → 麦克风 → 识别 → 文本插入），
/// 哪一环出问题当场指出。窗口本身只负责呈现 <see cref="OnboardingModel"/> 的状态，不驱动听写：
/// 听写事件由协调器推送进模型，避免出现第二条驱动听写的路径。所有方法必须在 UI 线程调用。
/// </summary>
internal sealed class OnboardingForm : Form
{
    internal const int LogicalDefaultWidth = 660;
    internal const int LogicalDefaultHeight = 580;
    internal const int LogicalMinWidth = 560;
    internal const int LogicalMinHeight = 440;

    public Action? OnRetryMicProbe;
    public Action? OnStartModelDownload;
    public Action? OnCancelModelDownload;
    /// <summary>用户在下拉框里换了输入设备：协调器把它存进配置（与设置页保存同一条路径）。</summary>
    public Action<string>? OnSelectInputDevice;
    /// <summary>「测试麦克风」，语义同 <see cref="SetupForm.OnStartMicTest"/>。</summary>
    public Action<string>? OnStartMicTest;
    public Action? OnStopMicTest;
    /// <summary>第 5 步「前往更换热键…」直达设置页听写热键区域。</summary>
    public Action? OnOpenHotkeySettings;
    /// <summary>引导页头部切换界面语言并立即重启。</summary>
    public Action<AppLanguage>? OnSelectInterfaceLanguage;
    /// <summary>第 4 步「AI 增强」测试连接回调。</summary>
    public Func<LlmConfig, string, Task<LlmTestResult>>? OnTestAiConnection;
    /// <summary>第 4 步「AI 增强」保存服务商连接与开关回调。</summary>
    public Func<OnboardingAiSetupDraft, Task>? OnSaveAiSetup;
    /// <summary>第 4 步「AI 增强」未填连接信息跳过回调。</summary>
    public Action? OnSkipAiSetup;

    private readonly OnboardingModel _model;
    private FluentSettingsPalette _theme = FluentSettingsTheme.Current;

    private readonly Panel _headerPanel = new();
    private readonly Label _headerTitleLabel = new();
    private readonly Label _stepLabel = new();
    private readonly FluentButton _languageButton = new();
    private readonly DoubleBufferedPanel _content = new();
    private readonly Panel _footerPanel = new();
    private readonly FluentButton _backButton = new();
    private readonly FluentButton _primaryButton = new();

    // 内容区控件（按步骤显示 / 隐藏）
    private readonly OnboardingHeroIcon _heroIcon = new();
    private readonly Label _heroTitleLabel = new();
    private readonly Label _bodyLabel = new();
    private readonly OnboardingModesCard _welcomeModesCard = new();
    private readonly Label _statusLabel = new();
    private readonly Label _detailLabel = new();
    private readonly FluentProgressBar _progress = new();
    private readonly FluentButton _actionButton = new();
    private readonly FluentButton _secondaryButton = new();
    private readonly TextBox _trialBox = new();
    private readonly Label _deviceCaption = new();
    private readonly ComboBox _deviceCombo = new();
    private readonly MicTestPanel _micTest = new();

    // 第 4 步 AI 增强控件
    private readonly Label _aiPresetsCaption = new();
    private readonly FlowLayoutPanel _aiPresetFlow = new();
    private readonly List<FluentButton> _aiPresetButtons = new();
    private readonly Label _aiBaseUrlCaption = new();
    private readonly TextBox _aiBaseUrlBox = new();
    private readonly Label _aiApiKeyCaption = new();
    private readonly TextBox _aiApiKeyBox = new();
    private readonly SecretInputRow _aiApiKeyRow;
    private readonly Label _aiLoopbackHintLabel = new();
    private readonly Label _aiModelCaption = new();
    private readonly TextBox _aiModelBox = new();
    private readonly CheckBox _aiEnableAssistCheck = new();
    private readonly CheckBox _aiEnableCorrectionCheck = new();
    private readonly Label _aiMessageLabel = new();
    private bool _syncingAiFields;
    private bool _aiBusy;

    /// <summary>设备下拉框已为本次进入麦克风步骤填充过。填充一次后不再随每次刷新重置，免得打断用户的选择。</summary>
    private bool _deviceListLoaded;
    private int _deviceEnumGeneration;
    private bool _populatingDevices;
    private bool _themeRefreshQueued;
    private bool _fittedOnce;
    private float _layoutScale = 1f;
    private int _contentPadX = 28;
    private int _contentInnerWidth = 604;
    /// <summary>本次重排要显示的控件集合（<see cref="Place"/> 系列填入）。重排结束统一做可见性 diff：
    /// 先全部隐藏再逐个显示会在下载进度每 200ms 刷一次时产生可见的闪烁。</summary>
    private readonly HashSet<Control> _shown = new();

    public OnboardingForm(OnboardingModel model)
    {
        _model = model;

        Text = L10n.F("欢迎使用 {0}", "VoiceTyper");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(LogicalDefaultWidth, LogicalDefaultHeight);
        Font = UiFonts.Get(9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        DoubleBuffered = true;

        _headerPanel.Paint += PaintHeaderChrome;
        _footerPanel.Paint += PaintFooterChrome;

        _headerTitleLabel.AutoSize = false;
        _headerTitleLabel.TextAlign = ContentAlignment.MiddleLeft;
        _headerTitleLabel.Font = UiFonts.Get(11.5f, bold: true);

        _stepLabel.AutoSize = false;
        _stepLabel.TextAlign = ContentAlignment.MiddleLeft;
        _stepLabel.Font = UiFonts.Get(8.5f);

        _languageButton.Text = L10n.Current == AppLanguage.Zh ? "English" : "中文";
        _languageButton.Kind = FluentButtonKind.Secondary;
        _languageButton.AutoSize = false;
        _languageButton.Font = UiFonts.Get(8.5f);
        _languageButton.AccessibleName = L10n.T("界面语言");
        _languageButton.Click += (_, _) =>
            OnSelectInterfaceLanguage?.Invoke(L10n.Current == AppLanguage.Zh ? AppLanguage.En : AppLanguage.Zh);

        _headerPanel.Controls.AddRange(new Control[] { _headerTitleLabel, _stepLabel, _languageButton });

        _content.AutoScroll = true;

        _backButton.Text = L10n.T("上一步");
        _backButton.AccessibleName = L10n.T("上一步");
        _backButton.Kind = FluentButtonKind.Secondary;
        _backButton.AutoSize = false;
        _backButton.Click += (_, _) => _model.GoBack();

        _primaryButton.Kind = FluentButtonKind.Primary;
        _primaryButton.AutoSize = false;
        _primaryButton.Click += async (_, _) => await HandlePrimaryButtonClickAsync();
        AcceptButton = _primaryButton;

        _footerPanel.Controls.AddRange(new Control[] { _backButton, _primaryButton });

        _heroTitleLabel.AutoSize = false;
        _heroTitleLabel.UseMnemonic = false;
        _heroTitleLabel.TextAlign = ContentAlignment.TopLeft;
        _heroTitleLabel.Font = UiFonts.Get(13.5f, bold: true);

        _bodyLabel.AutoSize = false;
        _bodyLabel.UseMnemonic = false;
        _bodyLabel.TextAlign = ContentAlignment.TopLeft;
        _bodyLabel.Font = UiFonts.Get(9.25f);

        _statusLabel.AutoSize = false;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.Font = UiFonts.Get(11f, bold: true);

        _detailLabel.AutoSize = false;
        _detailLabel.TextAlign = ContentAlignment.TopLeft;
        _detailLabel.Font = UiFonts.Get(8.75f);

        _progress.Dock = DockStyle.None;
        _progress.Margin = Padding.Empty;

        _actionButton.Kind = FluentButtonKind.Primary;
        _actionButton.Click += (_, _) => HandleAction();

        _secondaryButton.Kind = FluentButtonKind.Secondary;
        _secondaryButton.Click += (_, _) => HandleSecondaryAction();

        _trialBox.Multiline = true;
        _trialBox.ScrollBars = ScrollBars.Vertical;
        _trialBox.BorderStyle = BorderStyle.FixedSingle;
        _trialBox.AccessibleName = L10n.T("试说输入框");
        _trialBox.PlaceholderText = L10n.T("点击此处开始试说…");

        _deviceCaption.AutoSize = true;
        _deviceCaption.Text = L10n.T("麦克风设备：");
        _deviceCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        _deviceCombo.AccessibleName = L10n.T("麦克风设备：");
        _deviceCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_populatingDevices || _deviceCombo.SelectedItem is not MicChoice choice) return;
            _micTest.Stop();
            OnSelectInputDevice?.Invoke(choice.Value);
        };
        _micTest.DeviceValue = () => (_deviceCombo.SelectedItem as MicChoice)?.Value ?? _model.InputDevice;
        _micTest.StartRequested = value => OnStartMicTest?.Invoke(value);
        _micTest.StopRequested = () => OnStopMicTest?.Invoke();

        // 第 4 步 AI 增强控件初始化
        _aiPresetsCaption.AutoSize = true;
        _aiPresetsCaption.Text = L10n.T("选择常用服务商预设：");
        _aiPresetsCaption.Font = UiFonts.Get(8.75f, bold: true);

        _aiPresetFlow.AutoSize = true;
        _aiPresetFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _aiPresetFlow.WrapContents = true;
        _aiPresetFlow.Margin = Padding.Empty;
        foreach (var preset in LlmProviderPreset.All)
        {
            var captured = preset;
            var btn = new FluentButton
            {
                Text = captured.DisplayName,
                Kind = FluentButtonKind.Secondary,
                Margin = new Padding(0, 0, 6, 6),
            };
            btn.Click += (_, _) =>
            {
                _model.ApplyAiPreset(captured);
                SyncAiInputsFromModel();
                _aiMessageLabel.Text = "";
                UpdateAiStepDynamicState();
            };
            _aiPresetButtons.Add(btn);
            _aiPresetFlow.Controls.Add(btn);
        }

        _aiBaseUrlCaption.AutoSize = true;
        _aiBaseUrlCaption.Text = "Base URL";
        _aiBaseUrlBox.PlaceholderText = "https://api.openai.com/v1";
        _aiBaseUrlBox.AccessibleName = "Base URL";
        _aiBaseUrlBox.TextChanged += (_, _) => OnAiFieldChanged();

        _aiApiKeyCaption.AutoSize = true;
        _aiApiKeyCaption.Text = "API Key";
        _aiApiKeyBox.AccessibleName = "API Key";
        _aiApiKeyBox.TextChanged += (_, _) => OnAiFieldChanged();
        _aiApiKeyRow = new SecretInputRow(_aiApiKeyBox, L10n.T("显示"), L10n.T("隐藏"));

        _aiLoopbackHintLabel.AutoSize = false;
        _aiLoopbackHintLabel.Font = UiFonts.Get(8.5f);
        _aiLoopbackHintLabel.Text = L10n.T("检测到本机服务地址（localhost / 127.0.0.1），无需填写 API Key。");

        _aiModelCaption.AutoSize = true;
        _aiModelCaption.Text = L10n.T("模型名称");
        _aiModelBox.PlaceholderText = "gpt-4o-mini";
        _aiModelBox.AccessibleName = L10n.T("模型名称");
        _aiModelBox.TextChanged += (_, _) => OnAiFieldChanged();

        _aiEnableAssistCheck.AutoSize = false;
        _aiEnableAssistCheck.Text = L10n.T("启用「改写与回复」（选中文字说怎么改 / 提问出回复）");
        _aiEnableAssistCheck.Checked = _model.AiEnableAssist;
        _aiEnableAssistCheck.CheckedChanged += (_, _) => OnAiFieldChanged();

        _aiEnableCorrectionCheck.AutoSize = false;
        _aiEnableCorrectionCheck.Text = L10n.T("同时开启日常听写「智能校对」（自动修正同音别字与专有名词）");
        _aiEnableCorrectionCheck.Checked = _model.AiEnableCorrection;
        _aiEnableCorrectionCheck.CheckedChanged += (_, _) => OnAiFieldChanged();

        _aiMessageLabel.AutoSize = false;
        _aiMessageLabel.Font = UiFonts.Get(8.75f);

        VisibleChanged += (_, _) =>
        {
            if (!Visible) _micTest.Stop();
        };
        HandleCreated += (_, _) => FluentSettingsTheme.ApplyTitleBar(this, _theme);

        _content.Controls.AddRange(new Control[]
        {
            _heroIcon, _heroTitleLabel, _bodyLabel, _welcomeModesCard,
            _statusLabel, _detailLabel, _progress, _actionButton, _secondaryButton,
            _trialBox, _deviceCaption, _deviceCombo, _micTest,
            _aiPresetsCaption, _aiPresetFlow, _aiBaseUrlCaption, _aiBaseUrlBox,
            _aiApiKeyCaption, _aiApiKeyRow, _aiLoopbackHintLabel,
            _aiModelCaption, _aiModelBox, _aiEnableAssistCheck, _aiEnableCorrectionCheck, _aiMessageLabel,
        });
        Controls.AddRange(new Control[] { _headerPanel, _content, _footerPanel });

        // 引导本身可被随时关掉（右上角 ×）：不算"完成"，下次启动还会出现。
        _model.OnStepChanged = RefreshFromModel;
        ApplyTheme(_theme);
        ApplyDpiLayout(96, fitToScreen: false);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ApplyTheme(FluentSettingsTheme.Current);
        ApplyDpiLayout(DeviceDpi, fitToScreen: true);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyDpiLayout(e.DeviceDpiNew, fitToScreen: true);
    }

    protected override void WndProc(ref Message m)
    {
        const int WmSettingChange = 0x001A;
        const int WmThemeChanged = 0x031A;
        base.WndProc(ref m);
        if (m.Msg is WmSettingChange or WmThemeChanged)
        {
            QueueThemeRefresh();
        }
    }

    private void QueueThemeRefresh()
    {
        if (_themeRefreshQueued || !IsHandleCreated || IsDisposed) return;
        _themeRefreshQueued = true;
        BeginInvoke(() =>
        {
            _themeRefreshQueued = false;
            if (IsDisposed) return;
            var latest = FluentSettingsTheme.Current;
            if (!Equals(latest, _theme))
            {
                ApplyTheme(latest);
                RefreshFromModel();
            }
        });
    }

    private void ApplyTheme(FluentSettingsPalette palette)
    {
        _theme = palette;
        BackColor = palette.WindowBack;
        ForeColor = palette.TextPrimary;
        _headerPanel.BackColor = palette.WindowBack;
        _content.BackColor = palette.WindowBack;
        _footerPanel.BackColor = palette.FooterBack;

        _headerTitleLabel.ForeColor = palette.TextPrimary;
        _stepLabel.ForeColor = palette.TextSecondary;
        _heroIcon.BackColor = palette.WindowBack;
        _heroTitleLabel.ForeColor = palette.TextPrimary;
        _bodyLabel.ForeColor = palette.TextSecondary;
        _detailLabel.ForeColor = palette.TextSecondary;
        _deviceCaption.ForeColor = palette.TextPrimary;

        _trialBox.BackColor = palette.InputBack;
        _trialBox.ForeColor = palette.InputText;
        _deviceCombo.BackColor = palette.InputBack;
        _deviceCombo.ForeColor = palette.InputText;

        _aiPresetsCaption.BackColor = palette.WindowBack;
        _aiPresetsCaption.ForeColor = palette.TextSecondary;
        _aiPresetFlow.BackColor = palette.WindowBack;
        foreach (var btn in _aiPresetButtons) btn.ApplyTheme(palette);
        _aiBaseUrlCaption.BackColor = palette.WindowBack;
        _aiBaseUrlCaption.ForeColor = palette.TextPrimary;
        _aiBaseUrlBox.BackColor = palette.InputBack;
        _aiBaseUrlBox.ForeColor = palette.InputText;
        _aiApiKeyCaption.BackColor = palette.WindowBack;
        _aiApiKeyCaption.ForeColor = palette.TextPrimary;
        _aiApiKeyRow.ApplyTheme(palette);
        _aiLoopbackHintLabel.BackColor = palette.WindowBack;
        _aiLoopbackHintLabel.ForeColor = palette.TextSecondary;
        _aiModelCaption.BackColor = palette.WindowBack;
        _aiModelCaption.ForeColor = palette.TextPrimary;
        _aiModelBox.BackColor = palette.InputBack;
        _aiModelBox.ForeColor = palette.InputText;
        _aiEnableAssistCheck.BackColor = palette.WindowBack;
        _aiEnableAssistCheck.ForeColor = palette.TextPrimary;
        _aiEnableCorrectionCheck.BackColor = palette.WindowBack;
        _aiEnableCorrectionCheck.ForeColor = palette.TextPrimary;
        _aiMessageLabel.BackColor = palette.WindowBack;
        if (_aiMessageLabel.ForeColor == Color.Empty) _aiMessageLabel.ForeColor = palette.TextSecondary;

        _backButton.ApplyTheme(palette);
        _primaryButton.ApplyTheme(palette);
        _languageButton.ApplyTheme(palette);
        _actionButton.ApplyTheme(palette);
        _secondaryButton.ApplyTheme(palette);
        _progress.ApplyTheme(palette);
        _micTest.ApplyTheme(palette);
        _welcomeModesCard.ApplyTheme(palette);

        FluentSettingsTheme.ApplyTitleBar(this, palette);
        _headerPanel.Invalidate();
        _footerPanel.Invalidate();
    }

    private int S(int value) => (int)Math.Round(value * _layoutScale);

    private void ApplyDpiLayout(int dpi, bool fitToScreen)
    {
        _layoutScale = Math.Max(1f, dpi / 96f);
        SuspendLayout();
        try
        {
            var desiredClient = new Size(S(LogicalDefaultWidth), S(LogicalDefaultHeight));
            if (fitToScreen && IsHandleCreated)
            {
                var chrome = Size - ClientSize;
                var desiredOuter = desiredClient + chrome;
                var minOuter = new Size(S(LogicalMinWidth), S(LogicalMinHeight)) + chrome;
                var area = Screen.FromControl(this).WorkingArea;
                var (fittedOuter, _) = WindowFit.Fit(desiredOuter, minOuter, area);
                ClientSize = new Size(
                    Math.Max(S(360), fittedOuter.Width - chrome.Width),
                    Math.Max(S(320), fittedOuter.Height - chrome.Height));
                if (!_fittedOnce)
                {
                    _fittedOnce = true;
                    Location = WindowFit.Center(Size, area);
                }
                else
                {
                    Location = WindowFit.ClampLocation(Bounds, area);
                }
            }
            else
            {
                ClientSize = desiredClient;
            }

            LayoutChrome();
            RefreshFromModel();
        }
        finally
        {
            ResumeLayout(performLayout: true);
        }
    }

    private void LayoutChrome()
    {
        var w = ClientSize.Width;
        var h = ClientSize.Height;
        _contentPadX = S(28);
        var headerH = S(62);
        var footerH = S(58);

        _headerPanel.SetBounds(0, 0, w, headerH);
        var dotsW = S(7) * 5 + S(6) * 4;
        var langSize = _languageButton.GetPreferredSize(Size.Empty);
        var langW = Math.Max(S(68), langSize.Width);
        var langH = S(26);
        var langRight = w - _contentPadX - dotsW - S(14);
        var langX = Math.Max(_contentPadX + S(180), langRight - langW);
        var langY = (headerH - langH) / 2;
        _languageButton.SetBounds(langX, langY, langW, langH);
        var headerTextW = Math.Max(S(160), langX - _contentPadX - S(12));
        _headerTitleLabel.SetBounds(_contentPadX, S(12), headerTextW, S(24));
        _stepLabel.SetBounds(_contentPadX, S(36), headerTextW, S(18));

        _footerPanel.SetBounds(0, h - footerH, w, footerH);
        _content.SetBounds(0, headerH, w, Math.Max(S(120), h - headerH - footerH));

        LayoutFooterButtons();
        _micTest.ApplyScale(S(220), S(12), Math.Max(S(320), w - _contentPadX * 2));
        _headerPanel.Invalidate();
        _footerPanel.Invalidate();
    }

    private void LayoutFooterButtons()
    {
        var footerW = _footerPanel.ClientSize.Width;
        var footerH = _footerPanel.ClientSize.Height;
        var btnH = S(32);
        var btnY = Math.Max(S(8), (footerH - btnH) / 2);

        var backW = Math.Max(S(96), _backButton.GetPreferredSize(Size.Empty).Width);
        var primaryW = Math.Max(S(116), _primaryButton.GetPreferredSize(Size.Empty).Width);

        _backButton.SetBounds(_contentPadX, btnY, backW, btnH);
        _primaryButton.SetBounds(Math.Max(_contentPadX + backW + S(12), footerW - _contentPadX - primaryW), btnY, primaryW, btnH);
    }

    private void PaintHeaderChrome(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var divider = new Pen(_theme.Divider, 1f);
        g.DrawLine(divider, 0, _headerPanel.Height - 1, _headerPanel.Width, _headerPanel.Height - 1);

        // 右上角 5 枚步骤进度点（与 macOS OnboardingView 对齐）
        var dot = S(7);
        var gap = S(6);
        var totalW = dot * 5 + gap * 4;
        var startX = _headerPanel.Width - _contentPadX - totalW;
        var y = (_headerPanel.Height - dot) / 2;
        var activeIdx = (int)_model.Step;
        var inactiveColor = _theme.IsHighContrast
            ? _theme.TextSecondary
            : Color.FromArgb(90, _theme.TextSecondary);

        for (int i = 0; i < 5; i++)
        {
            using var brush = new SolidBrush(i <= activeIdx ? _theme.Accent : inactiveColor);
            g.FillEllipse(brush, startX + i * (dot + gap), y, dot, dot);
        }
    }

    private void PaintFooterChrome(object? sender, PaintEventArgs e)
    {
        using var border = new Pen(_theme.FooterBorder, 1f);
        e.Graphics.DrawLine(border, 0, 0, _footerPanel.Width, 0);
    }

    public void Present()
    {
        if (!Visible)
        {
            // 协调器在窗口不可见时只更新模型、不做整体重排；显示前补一次，保证内容是最新的。
            RefreshFromModel();
            Show();
        }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        BringToFront();
        Activate();
        if (_model.Step == OnboardingStep.Trial) _trialBox.Focus();
    }

    /// <summary>按当前模型状态重排整个内容区。步骤内容很简单，整体重排比逐控件增量更新更不容易出错；
    /// 可见性只在重排结束时按 <see cref="_shown"/> 做 diff（见其注释）。</summary>
    public void RefreshFromModel()
    {
        if (IsDisposed) return;

        var step = _model.Step;
        var stepName = step switch
        {
            OnboardingStep.Welcome => L10n.T("欢迎"),
            OnboardingStep.Microphone => L10n.T("麦克风"),
            OnboardingStep.Model => L10n.T("语音模型"),
            OnboardingStep.AiSetup => L10n.T("AI 增强"),
            _ => L10n.T("试一试"),
        };
        _headerTitleLabel.Text = $"VoiceTyper · {stepName}";
        _stepLabel.Text = L10n.F("第 {0} 步，共 {1} 步", (int)step + 1, 5);
        _headerPanel.Invalidate();

        _backButton.Enabled = _model.CanGoBack && !_aiBusy;
        _backButton.Visible = _model.CanGoBack;
        _primaryButton.Enabled = !_aiBusy;
        _primaryButton.Text = _model.PrimaryActionTitle;
        _primaryButton.AccessibleName = _model.PrimaryActionTitle;
        _primaryButton.Kind = (step == OnboardingStep.Trial && _model.Trial.Kind != OnboardingTrialKind.Succeeded)
            || (step == OnboardingStep.AiSetup && !_model.HasValidAiConfigInput)
            ? FluentButtonKind.Secondary
            : FluentButtonKind.Primary;
        AcceptButton = step == OnboardingStep.Trial ? null : _primaryButton;
        LayoutFooterButtons();

        _shown.Clear();
        if (step != OnboardingStep.Microphone)
        {
            // 离开麦克风步骤：关掉测试（指示灯不能一直亮着），下次进来重新列设备。
            _micTest.Stop();
            _deviceListLoaded = false;
            _deviceEnumGeneration++;
        }

        // 重排前重置滚动偏移，避免跨步骤残留上一步的滚动位置。
        _content.AutoScrollPosition = Point.Empty;

        SuspendLayout();
        _content.SuspendLayout();
        try
        {
            // 若在 200% DPI 矮屏上触发滚动，先以当前视口宽度排一次；溢出时预留滚动条宽度复排一次，彻底杜绝横向滚动条。
            var baseWidth = Math.Max(S(320), _content.ClientSize.Width - _contentPadX * 2);
            var bottomY = LayoutStepContent(step, baseWidth);
            var padBottom = S(18);
            if (bottomY + padBottom > _content.ClientSize.Height)
            {
                var scrollW = SystemInformation.VerticalScrollBarWidth;
                var narrowed = Math.Max(S(300), _content.Width - _contentPadX * 2 - scrollW);
                if (narrowed < baseWidth)
                {
                    _shown.Clear();
                    bottomY = LayoutStepContent(step, narrowed);
                }
                _content.AutoScrollMinSize = new Size(0, bottomY + padBottom);
            }
            else
            {
                _content.AutoScrollMinSize = Size.Empty;
            }
        }
        finally
        {
            _content.ResumeLayout(performLayout: true);
            ResumeLayout(performLayout: true);
        }

        foreach (Control control in _content.Controls)
        {
            var want = _shown.Contains(control);
            if (control.Visible != want) control.Visible = want;
        }
    }

    private int LayoutStepContent(OnboardingStep step, int innerWidth)
    {
        _contentInnerWidth = innerWidth;
        return step switch
        {
            OnboardingStep.Welcome => LayoutWelcome(),
            OnboardingStep.Microphone => LayoutMicrophone(),
            OnboardingStep.Model => LayoutModel(),
            OnboardingStep.AiSetup => LayoutAiSetup(),
            _ => LayoutTrial(),
        };
    }

    private void Place(Control control, int yPixels)
    {
        control.Location = new Point(_contentPadX, yPixels);
        _shown.Add(control);
    }

    private void PlaceBelow(Control control, Control above, int gapDip)
    {
        control.Location = new Point(_contentPadX, above.Bottom + S(gapDip));
        _shown.Add(control);
    }

    /// <summary>
    /// 按当前文本把标签撑到刚好放得下（默认宽度对齐 <see cref="_contentInnerWidth"/>）。
    /// 英文通常比中文长出一到两行，动态测高可避免截断与重叠。
    /// </summary>
    private int FitHeight(Label label, int maxHeight = int.MaxValue, int? width = null)
    {
        label.Width = width ?? _contentInnerWidth;
        if (string.IsNullOrEmpty(label.Text))
        {
            label.Height = 0;
            return 0;
        }
        var measured = TextRenderer.MeasureText(label.Text, label.Font, new Size(label.Width, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        label.Height = Math.Max(0, Math.Min(maxHeight, measured + S(6)));
        return label.Height;
    }

    private string HotkeyInstruction() => _model.HotkeyMode == HotkeyMode.Hold
        ? L10n.F("按住 {0} 说话，松开后识别结果会出现在光标所在的位置。", _model.HotkeyDisplay)
        : L10n.F("按一次 {0} 开始说话，再按一次结束，识别结果会出现在光标所在的位置。", _model.HotkeyDisplay);

    private int LayoutWelcome()
    {
        var topY = S(18);
        var hasIcon = _heroIcon.HasImage;
        var iconSize = S(52);
        var iconGap = S(14);
        var textX = hasIcon ? _contentPadX + iconSize + iconGap : _contentPadX;
        var textWidth = Math.Max(S(200), _contentPadX + _contentInnerWidth - textX);

        _heroTitleLabel.Text = L10n.T("一键三用：听写 · 改写 · 回复");
        _heroTitleLabel.Location = new Point(textX, topY);
        _shown.Add(_heroTitleLabel);
        FitHeight(_heroTitleLabel, width: textWidth);

        _bodyLabel.Text = L10n.F("同一个热键 {0} 搞定三种用法；语音识别完全在这台电脑离线完成，录音不离开设备。", _model.HotkeyDisplay);
        _bodyLabel.ForeColor = _theme.TextSecondary;
        _bodyLabel.Location = new Point(textX, _heroTitleLabel.Bottom + S(3));
        _shown.Add(_bodyLabel);
        FitHeight(_bodyLabel, width: textWidth);

        var heroBottom = _bodyLabel.Bottom;
        if (hasIcon)
        {
            var textBlockH = _bodyLabel.Bottom - topY;
            var iconY = topY + Math.Max(0, (textBlockH - iconSize) / 2);
            _heroIcon.SetBounds(_contentPadX, iconY, iconSize, iconSize);
            _shown.Add(_heroIcon);
            heroBottom = Math.Max(heroBottom, _heroIcon.Bottom);
        }

        var dictateHeadline = _model.HotkeyMode == HotkeyMode.Hold
            ? L10n.F("按住 {0} 说话，松开就上屏", _model.HotkeyDisplay)
            : L10n.F("按一下 {0} 说话，再按一下上屏", _model.HotkeyDisplay);
        var rewriteHeadline = _model.HotkeyMode == HotkeyMode.Hold
            ? L10n.T("选中文字说怎么改，松开就改好")
            : L10n.T("选中文字说怎么改，再按一下改好");
        var replyHeadline = _model.HotkeyMode == HotkeyMode.Hold
            ? L10n.T("选中文字提问或回消息，松开出回复")
            : L10n.T("选中文字提问或回消息，再按一下出回复");

        _welcomeModesCard.Configure(
            _contentInnerWidth,
            _layoutScale,
            new OnboardingModeItem(
                OnboardingModeIcon.Mic,
                L10n.T("听写"),
                L10n.T("默认离线"),
                L10n.T("插入光标处"),
                dictateHeadline,
                L10n.T("没有选中文字时直接写进光标处，看到浮窗再开口；随时按 Esc 取消。"),
                OnboardingModeTone.Dictate),
            new OnboardingModeItem(
                OnboardingModeIcon.Wand,
                L10n.T("改写"),
                L10n.T("可选 AI"),
                L10n.T("可编辑处原地替换"),
                rewriteHeadline,
                L10n.T("用同一热键说出要求：翻译、润色、改语气、续写，或直接说出新内容。"),
                OnboardingModeTone.Rewrite),
            new OnboardingModeItem(
                OnboardingModeIcon.Reply,
                L10n.T("回复"),
                L10n.T("可选 AI"),
                L10n.T("结果卡片 · 原文不动"),
                replyHeadline,
                L10n.T("用同一热键说出想法：回答你的提问，或替你回复对方（如问代码含义、总结要点、起草邮件与消息）。"),
                OnboardingModeTone.Reply));
        Place(_welcomeModesCard, heroBottom + S(14));

        var footnote = L10n.T("可编辑的文字原地替换（可 Ctrl+Z 一步撤销）；只读或无法确认的文字、以及所有回复，显示在结果卡片中并暂存到剪贴板。引导中即可一键配置 AI 服务，开箱畅享「听写 · 改写 · 回复」完整体验；之后随时可从托盘菜单的「使用引导...」再次打开。");
        _detailLabel.Text = footnote;
        _detailLabel.ForeColor = _theme.TextSecondary;
        PlaceBelow(_detailLabel, _welcomeModesCard, 10);
        FitHeight(_detailLabel);
        var bottomY = _detailLabel.Bottom;

        if (_model.DownloadProgress is { } background)
        {
            _statusLabel.Text = string.IsNullOrEmpty(_model.DownloadStatus)
                ? L10n.F("语音模型正在后台下载：{0}%", (int)(background * 100))
                : _model.DownloadStatus!;
            _statusLabel.ForeColor = _theme.TextSecondary;
            _statusLabel.Size = new Size(_contentInnerWidth, S(20));
            Place(_statusLabel, bottomY + S(8));
            _progress.AccessibleName = L10n.T("模型下载进度");
            _progress.Value = Math.Clamp((int)(background * 100), 0, 100);
            _progress.Size = new Size(_contentInnerWidth, S(6));
            PlaceBelow(_progress, _statusLabel, 6);
            bottomY = _progress.Bottom;
        }
        return bottomY;
    }

    private int LayoutMicrophone()
    {
        var (text, color) = _model.Mic switch
        {
            MicProbeResult.Available => (L10n.T("麦克风可用"), _theme.Success),
            MicProbeResult.Silent => (L10n.T("麦克风已打开，但只收到静音"), _theme.Warning),
            MicProbeResult.AccessDenied => (L10n.T("麦克风不可用：被系统隐私设置阻止"), _theme.Danger),
            MicProbeResult.NoDevice => (L10n.T("未检测到麦克风设备"), _theme.Danger),
            MicProbeResult.DeviceFailure => (L10n.T("麦克风打开失败：可能被其他应用占用"), _theme.Danger),
            _ => (L10n.T("正在检测麦克风..."), _theme.TextSecondary),
        };
        _statusLabel.Text = text;
        _statusLabel.ForeColor = color;
        _detailLabel.Text = _model.Mic switch
        {
            MicProbeResult.Available => L10n.T("Windows 没有单独的授权弹窗；能打开麦克风就说明桌面应用被允许访问了。"),
            MicProbeResult.Silent => L10n.T("请确认 Windows 设置 → 隐私和安全性 → 麦克风中「让桌面应用访问你的麦克风」已打开，并且麦克风没有被静音（包括键盘 / 耳机上的静音键）。也可能只是当前环境太安静——可以直接进入下一步试说一句话。"),
            MicProbeResult.AccessDenied => L10n.T("请在 Windows 设置 → 隐私和安全性 → 麦克风中，打开「麦克风访问」和「让桌面应用访问你的麦克风」，然后点「重新检测」。"),
            MicProbeResult.NoDevice => L10n.T("请插入麦克风，或在 Windows 设置 → 系统 → 声音 → 输入中启用一个输入设备，然后点「重新检测」。"),
            MicProbeResult.DeviceFailure => AppendMicDetail(L10n.T("请关闭正在独占麦克风的应用（会议软件、录音软件等），然后点「重新检测」。"), _model.MicDetail),
            _ => "",
        };
        _detailLabel.ForeColor = _theme.TextSecondary;
        _actionButton.Text = L10n.T("重新检测");
        _actionButton.AccessibleName = L10n.T("重新检测");
        _actionButton.Kind = FluentButtonKind.Secondary;
        _secondaryButton.Text = L10n.T("打开麦克风设置");
        _secondaryButton.AccessibleName = L10n.T("打开麦克风设置");

        Place(_statusLabel, S(20));
        _statusLabel.Size = new Size(_contentInnerWidth, S(26));
        PlaceBelow(_detailLabel, _statusLabel, 6);
        FitHeight(_detailLabel);

        _actionButton.Size = _actionButton.GetPreferredSize(Size.Empty);
        _secondaryButton.Size = _secondaryButton.GetPreferredSize(Size.Empty);
        PlaceBelow(_actionButton, _detailLabel, 10);
        _secondaryButton.Location = new Point(_actionButton.Right + S(10), _actionButton.Top);
        _shown.Add(_secondaryButton);

        PopulateDevicesIfNeeded();
        var deviceRowY = _actionButton.Bottom + S(22);
        _deviceCaption.Location = new Point(_contentPadX, deviceRowY + S(4));
        _shown.Add(_deviceCaption);
        var comboX = _contentPadX + _deviceCaption.PreferredWidth + S(8);
        var comboW = Math.Max(S(200), _contentPadX + _contentInnerWidth - comboX);
        _deviceCombo.SetBounds(comboX, deviceRowY, comboW, S(28));
        _shown.Add(_deviceCombo);

        _micTest.ApplyScale(S(220), S(12), _contentInnerWidth);
        _micTest.Location = new Point(_contentPadX, _deviceCombo.Bottom + S(14));
        _shown.Add(_micTest);
        return _micTest.Bottom;
    }

    /// <summary>进入麦克风步骤（或点「重新检测」）时在后台线程列一次输入设备，避免音频枚举阻塞 UI。</summary>
    private void PopulateDevicesIfNeeded()
    {
        if (_deviceListLoaded) return;
        _deviceListLoaded = true;
        var selectedValue = _model.InputDevice;
        var generation = ++_deviceEnumGeneration;
        _ = Task.Run(() =>
        {
            var choices = MicChoice.Build(selectedValue);
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || generation != _deviceEnumGeneration || _model.Step != OnboardingStep.Microphone) return;
                    _populatingDevices = true;
                    try
                    {
                        _deviceCombo.BeginUpdate();
                        _deviceCombo.Items.Clear();
                        foreach (var choice in choices) _deviceCombo.Items.Add(choice);
                        var target = choices.FirstOrDefault(c => c.Value == _model.InputDevice) ?? choices.FirstOrDefault();
                        if (target is not null) _deviceCombo.SelectedItem = target;
                        _deviceCombo.EndUpdate();
                    }
                    finally
                    {
                        _populatingDevices = false;
                    }
                });
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        });
    }

    public void MicTestLevel(float rms) => _micTest.ReportLevel(rms);

    public void MicTestStopped(string? reason) => _micTest.ReportStopped(reason);

    /// <summary>「被独占」只是按分类的猜测；探测拿到的真实原因（HRESULT、声道数）拼在后面，便于对照日志反馈。</summary>
    private static string AppendMicDetail(string message, string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? message : $"{message}\n{detail}";

    private int LayoutModel()
    {
        string status;
        Color color;
        string detail = "";
        var downloading = _model.DownloadProgress is not null;

        if (downloading)
        {
            status = L10n.F("正在下载模型 {0}%", (int)((_model.DownloadProgress ?? 0) * 100));
            color = _theme.TextPrimary;
            // 第一行是已下载 / 速度 / 剩余时间，让用户知道在动、还要等多久；其后是固定说明。
            detail = (string.IsNullOrEmpty(_model.DownloadStatus) ? "" : _model.DownloadStatus + "\n")
                + L10n.T("模型约 230 MB，只需下载一次，之后完全离线使用。可以先点「下一步」，下载在后台继续。");
            _progress.Value = Math.Clamp((int)((_model.DownloadProgress ?? 0) * 100), 0, 100);
        }
        else
        {
            switch (_model.AsrState)
            {
                case AsrState.Ready:
                case AsrState.SuspendedForIdle:
                    status = L10n.T("语音模型已就绪");
                    color = _theme.Success;
                    break;
                case AsrState.Loading:
                case AsrState.Unloaded:
                    status = L10n.T("模型加载中...");
                    color = _theme.TextSecondary;
                    break;
                case AsrState.Failed:
                    status = L10n.T("模型加载失败");
                    color = _theme.Danger;
                    detail = L10n.T("可以到设置 → 语音模型中重新加载，或重新下载模型。");
                    break;
                default:
                    status = L10n.T("需要下载语音模型（约 230 MB）");
                    color = _theme.Warning;
                    break;
            }
            if (!string.IsNullOrEmpty(_model.DownloadError)) detail = _model.DownloadError!;
        }

        _statusLabel.Text = status;
        _statusLabel.ForeColor = color;
        _detailLabel.Text = detail;
        _detailLabel.ForeColor = _theme.TextSecondary;

        Place(_statusLabel, S(20));
        _statusLabel.Size = new Size(_contentInnerWidth, S(26));

        Control anchor = _statusLabel;
        if (downloading)
        {
            _progress.AccessibleName = L10n.T("模型下载进度");
            _progress.Size = new Size(Math.Min(_contentInnerWidth, S(460)), S(6));
            PlaceBelow(_progress, _statusLabel, 12);
            anchor = _progress;
        }

        PlaceBelow(_detailLabel, anchor, 10);
        FitHeight(_detailLabel);
        var bottomY = _detailLabel.Bottom;

        if (downloading)
        {
            _actionButton.Text = L10n.T("取消下载");
            _actionButton.AccessibleName = L10n.T("取消下载");
            _actionButton.Kind = FluentButtonKind.Secondary;
            _actionButton.Size = _actionButton.GetPreferredSize(Size.Empty);
            PlaceBelow(_actionButton, _detailLabel, 12);
            bottomY = _actionButton.Bottom;
        }
        else if (_model.AsrState is AsrState.ModelMissing or AsrState.Failed)
        {
            _actionButton.Text = !string.IsNullOrEmpty(_model.DownloadError) ? L10n.T("重试下载") : L10n.T("开始下载模型");
            _actionButton.AccessibleName = _actionButton.Text;
            _actionButton.Kind = FluentButtonKind.Primary;
            _actionButton.Size = _actionButton.GetPreferredSize(Size.Empty);
            PlaceBelow(_actionButton, _detailLabel, 12);
            bottomY = _actionButton.Bottom;
        }

        return bottomY;
    }

    private int LayoutAiSetup()
    {
        SyncAiInputsFromModel();

        _statusLabel.Text = L10n.T("AI 增强（改写 · 回复 · 智能校对）");
        _statusLabel.ForeColor = _theme.TextPrimary;
        Place(_statusLabel, S(16));
        _statusLabel.Size = new Size(_contentInnerWidth, S(24));

        _detailLabel.Text = L10n.T("趁语音模型在后台准备期间，可选配好一个 OpenAI 兼容服务商，走完引导即可畅享改写、回复与日常智能校对。暂时不配也可以直接跳过，先用离线听写。");
        _detailLabel.ForeColor = _theme.TextSecondary;
        PlaceBelow(_detailLabel, _statusLabel, 4);
        FitHeight(_detailLabel);

        PlaceBelow(_aiPresetsCaption, _detailLabel, 10);
        _aiPresetFlow.MaximumSize = new Size(_contentInnerWidth, 0);
        _aiPresetFlow.Size = _aiPresetFlow.GetPreferredSize(new Size(_contentInnerWidth, 0));
        PlaceBelow(_aiPresetFlow, _aiPresetsCaption, 6);

        var labelW = S(84);
        var fieldX = _contentPadX + labelW + S(8);
        var fieldW = Math.Max(S(200), _contentPadX + _contentInnerWidth - fieldX);
        var rowH = S(28);

        var y = _aiPresetFlow.Bottom + S(6);
        _aiBaseUrlCaption.Location = new Point(_contentPadX, y + S(5));
        _shown.Add(_aiBaseUrlCaption);
        _aiBaseUrlBox.SetBounds(fieldX, y, fieldW, rowH);
        _shown.Add(_aiBaseUrlBox);

        y = _aiBaseUrlBox.Bottom + S(8);
        _aiApiKeyCaption.Location = new Point(_contentPadX, y + S(5));
        _shown.Add(_aiApiKeyCaption);
        _aiApiKeyRow.SetBounds(fieldX, y, fieldW, rowH);
        _shown.Add(_aiApiKeyRow);

        y = _aiApiKeyRow.Bottom + S(4);
        if (_model.AiBaseUrlAllowsEmptyKey)
        {
            _aiLoopbackHintLabel.Location = new Point(fieldX, y);
            _shown.Add(_aiLoopbackHintLabel);
            FitHeight(_aiLoopbackHintLabel, width: fieldW);
            y = _aiLoopbackHintLabel.Bottom + S(6);
        }
        else
        {
            y += S(4);
        }

        _aiModelCaption.Location = new Point(_contentPadX, y + S(5));
        _shown.Add(_aiModelCaption);
        _aiModelBox.SetBounds(fieldX, y, fieldW, rowH);
        _shown.Add(_aiModelBox);

        var checkH = S(24);
        _aiEnableAssistCheck.SetBounds(_contentPadX, _aiModelBox.Bottom + S(12), _contentInnerWidth, checkH);
        _shown.Add(_aiEnableAssistCheck);

        _aiEnableCorrectionCheck.SetBounds(_contentPadX, _aiEnableAssistCheck.Bottom + S(4), _contentInnerWidth, checkH);
        _shown.Add(_aiEnableCorrectionCheck);

        _actionButton.Text = L10n.T("测试连接");
        _actionButton.AccessibleName = L10n.T("测试连接");
        _actionButton.Kind = FluentButtonKind.Secondary;
        _actionButton.Enabled = !_aiBusy;
        _actionButton.Size = _actionButton.GetPreferredSize(Size.Empty);
        PlaceBelow(_actionButton, _aiEnableCorrectionCheck, 10);

        var bottomY = _actionButton.Bottom;
        if (!string.IsNullOrEmpty(_aiMessageLabel.Text))
        {
            PlaceBelow(_aiMessageLabel, _actionButton, 8);
            FitHeight(_aiMessageLabel);
            bottomY = _aiMessageLabel.Bottom;
        }
        return bottomY;
    }

    private void SyncAiInputsFromModel()
    {
        _syncingAiFields = true;
        try
        {
            if (_aiBaseUrlBox.Text != _model.AiBaseUrl) _aiBaseUrlBox.Text = _model.AiBaseUrl;
            if (_aiApiKeyBox.Text != _model.AiApiKey) _aiApiKeyBox.Text = _model.AiApiKey;
            if (_aiModelBox.Text != _model.AiModel) _aiModelBox.Text = _model.AiModel;
            if (_aiEnableAssistCheck.Checked != _model.AiEnableAssist) _aiEnableAssistCheck.Checked = _model.AiEnableAssist;
            if (_aiEnableCorrectionCheck.Checked != _model.AiEnableCorrection) _aiEnableCorrectionCheck.Checked = _model.AiEnableCorrection;
            _aiApiKeyBox.PlaceholderText = _model.AiBaseUrlAllowsEmptyKey ? L10n.T("本机服务可留空") : "sk-…";
        }
        finally
        {
            _syncingAiFields = false;
        }
    }

    private void OnAiFieldChanged()
    {
        if (_syncingAiFields) return;
        var prevLoopback = _model.AiBaseUrlAllowsEmptyKey;
        _model.AiBaseUrl = _aiBaseUrlBox.Text;
        _model.AiApiKey = _aiApiKeyBox.Text;
        _model.AiModel = _aiModelBox.Text;
        _model.AiEnableAssist = _aiEnableAssistCheck.Checked;
        _model.AiEnableCorrection = _aiEnableCorrectionCheck.Checked;
        _aiApiKeyBox.PlaceholderText = _model.AiBaseUrlAllowsEmptyKey ? L10n.T("本机服务可留空") : "sk-…";
        UpdateAiStepDynamicState();
        if (prevLoopback != _model.AiBaseUrlAllowsEmptyKey && _model.Step == OnboardingStep.AiSetup)
        {
            RefreshFromModel();
        }
    }

    private void UpdateAiStepDynamicState()
    {
        if (_model.Step != OnboardingStep.AiSetup) return;
        _primaryButton.Text = _model.PrimaryActionTitle;
        _primaryButton.AccessibleName = _model.PrimaryActionTitle;
        _primaryButton.Kind = _model.HasValidAiConfigInput ? FluentButtonKind.Primary : FluentButtonKind.Secondary;
        LayoutFooterButtons();
    }

    private async Task HandlePrimaryButtonClickAsync()
    {
        if (_aiBusy) return;
        if (_model.Step != OnboardingStep.AiSetup)
        {
            _model.GoForward();
            return;
        }

        if (!_model.HasValidAiConfigInput)
        {
            _aiMessageLabel.Text = "";
            OnSkipAiSetup?.Invoke();
            _model.GoForward();
            return;
        }

        if (OnSaveAiSetup is null)
        {
            _model.GoForward();
            return;
        }

        _aiBusy = true;
        _backButton.Enabled = _primaryButton.Enabled = _actionButton.Enabled = false;
        _aiMessageLabel.Text = L10n.T("正在保存 AI 配置…");
        _aiMessageLabel.ForeColor = _theme.TextSecondary;
        RefreshFromModel();
        try
        {
            await OnSaveAiSetup(_model.BuildAiSetupDraft()).ConfigureAwait(true);
            _aiMessageLabel.Text = "";
            _aiBusy = false;
            _model.GoForward();
        }
        catch (Exception ex)
        {
            _aiBusy = false;
            _aiMessageLabel.Text = L10n.F("保存失败：{0}", ex.Message);
            _aiMessageLabel.ForeColor = _theme.Danger;
            RefreshFromModel();
        }
    }

    private async Task HandleTestAiConnectionAsync()
    {
        if (_aiBusy || OnTestAiConnection is null) return;
        var url = _model.AiBaseUrl.Trim();
        var model = _model.AiModel.Trim();
        var key = _model.AiApiKey.Trim();
        if (url.Length == 0)
        {
            _aiMessageLabel.Text = L10n.T("请先选择预设或填写 Base URL。");
            _aiMessageLabel.ForeColor = _theme.Danger;
            RefreshFromModel();
            return;
        }
        var resolved = LlmEndpoint.Resolve(url);
        if (resolved.Url is null)
        {
            _aiMessageLabel.Text = resolved.ErrorMessage;
            _aiMessageLabel.ForeColor = _theme.Danger;
            RefreshFromModel();
            return;
        }
        if (model.Length == 0)
        {
            _aiMessageLabel.Text = L10n.T("请填写模型名称。");
            _aiMessageLabel.ForeColor = _theme.Danger;
            RefreshFromModel();
            return;
        }
        if (key.Length == 0 && !LlmEndpoint.AllowsEmptyApiKey(url))
        {
            _aiMessageLabel.Text = L10n.T("请填写 API Key（本机 localhost 服务可留空）。");
            _aiMessageLabel.ForeColor = _theme.Danger;
            RefreshFromModel();
            return;
        }

        _aiBusy = true;
        _backButton.Enabled = _primaryButton.Enabled = _actionButton.Enabled = false;
        _aiMessageLabel.Text = L10n.T("正在测试连接…");
        _aiMessageLabel.ForeColor = _theme.TextSecondary;
        RefreshFromModel();
        try
        {
            var result = await OnTestAiConnection(new LlmConfig { Enabled = true, BaseUrl = url, Model = model }, key).ConfigureAwait(true);
            _aiMessageLabel.Text = result.Message;
            _aiMessageLabel.ForeColor = result.Ok ? _theme.Success : _theme.Danger;
        }
        catch (Exception ex)
        {
            _aiMessageLabel.Text = L10n.F("连接失败：{0}", ex.Message);
            _aiMessageLabel.ForeColor = _theme.Danger;
        }
        finally
        {
            _aiBusy = false;
            RefreshFromModel();
        }
    }

    private int LayoutTrial()
    {
        _bodyLabel.Text = _model.CanRunTrial
            ? L10n.T("点一下下面的输入框，然后试说一句话：") + "\n" + HotkeyInstruction()
            : (_model.TrialBlockingHint ?? "");
        _bodyLabel.ForeColor = _model.CanRunTrial ? _theme.TextPrimary : _theme.Warning;
        Place(_bodyLabel, S(20));
        FitHeight(_bodyLabel);

        _trialBox.Enabled = _model.CanRunTrial;
        _trialBox.Size = new Size(_contentInnerWidth, S(104));
        PlaceBelow(_trialBox, _bodyLabel, 10);
        var bottomY = _trialBox.Bottom;

        if (_model.Trial.Kind == OnboardingTrialKind.Recording)
        {
            _progress.AccessibleName = L10n.T("实时音量");
            _progress.Value = (int)Math.Round(Math.Clamp(MathF.Sqrt(Math.Max(0f, _model.TrialLevel) * 12f), 0f, 1f) * 100);
            _progress.Size = new Size(_contentInnerWidth, S(8));
            PlaceBelow(_progress, _trialBox, 10);
            bottomY = _progress.Bottom;
        }

        if (_model.TrialSummary is { } summary)
        {
            _statusLabel.Text = summary.Title;
            _statusLabel.ForeColor = _model.Trial.Kind switch
            {
                OnboardingTrialKind.Succeeded => _theme.Success,
                OnboardingTrialKind.Recording => _theme.Danger,
                OnboardingTrialKind.Recognizing or OnboardingTrialKind.NoSpeech or OnboardingTrialKind.Blocked => _theme.Warning,
                OnboardingTrialKind.Failed => _theme.Danger,
                _ => _theme.TextSecondary,
            };
            _detailLabel.Text = summary.Detail;
            _detailLabel.ForeColor = _theme.TextSecondary;

            var anchor = _model.Trial.Kind == OnboardingTrialKind.Recording ? (Control)_progress : _trialBox;
            PlaceBelow(_statusLabel, anchor, 12);
            _statusLabel.Size = new Size(_contentInnerWidth, S(24));
            PlaceBelow(_detailLabel, _statusLabel, 4);
            FitHeight(_detailLabel);
            bottomY = _detailLabel.Bottom;
        }

        if (_model.Trial.Kind is OnboardingTrialKind.Failed or OnboardingTrialKind.NoSpeech or OnboardingTrialKind.Cancelled or OnboardingTrialKind.Blocked)
        {
            _actionButton.Text = L10n.T("再试一次");
            _actionButton.Kind = FluentButtonKind.Primary;
            _actionButton.Size = _actionButton.GetPreferredSize(Size.Empty);
            PlaceBelow(_actionButton, _detailLabel, 12);
            bottomY = _actionButton.Bottom;
        }

        if (_model.Trial.Kind != OnboardingTrialKind.Succeeded && OnOpenHotkeySettings is not null)
        {
            _secondaryButton.Text = L10n.T("前往更换热键…");
            _secondaryButton.Kind = FluentButtonKind.Secondary;
            _secondaryButton.Size = _secondaryButton.GetPreferredSize(Size.Empty);
            if (_shown.Contains(_actionButton))
            {
                _secondaryButton.Location = new Point(_actionButton.Right + S(10), _actionButton.Top);
                _shown.Add(_secondaryButton);
                bottomY = Math.Max(bottomY, _secondaryButton.Bottom);
            }
            else
            {
                var anchor = _shown.Contains(_detailLabel) ? (Control)_detailLabel : _trialBox;
                PlaceBelow(_secondaryButton, anchor, 12);
                bottomY = _secondaryButton.Bottom;
            }
        }
        if (_model.CanRunTrial && _trialBox.CanFocus && !_trialBox.Focused) _trialBox.Focus();
        return bottomY;
    }

    /// <summary>试用录音期间实时刷新步骤 4 音量条，避免整页重排造成闪烁。</summary>
    public void UpdateTrialLevel(float rms)
    {
        if (_model.Step != OnboardingStep.Trial || _model.Trial.Kind != OnboardingTrialKind.Recording) return;
        _progress.Value = (int)Math.Round(Math.Clamp(MathF.Sqrt(Math.Max(0f, rms) * 12f), 0f, 1f) * 100);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _deviceEnumGeneration++;
            _micTest.Stop();
            _model.OnStepChanged = null;
        }
        base.Dispose(disposing);
    }

    private void HandleAction()
    {
        switch (_model.Step)
        {
            case OnboardingStep.Microphone:
                _deviceListLoaded = false; // 用户可能刚插上了麦克风：重新列设备
                OnRetryMicProbe?.Invoke();
                break;
            case OnboardingStep.Model:
                if (_model.DownloadProgress is not null) OnCancelModelDownload?.Invoke();
                else OnStartModelDownload?.Invoke();
                break;
            case OnboardingStep.AiSetup:
                _ = HandleTestAiConnectionAsync();
                break;
            case OnboardingStep.Trial:
                _model.ResetTrial();
                _trialBox.Clear();
                RefreshFromModel();
                if (_trialBox.CanFocus) _trialBox.Focus();
                break;
        }
    }

    private void HandleSecondaryAction()
    {
        if (_model.Step == OnboardingStep.Trial)
        {
            OnOpenHotkeySettings?.Invoke();
            return;
        }
        if (_model.Step != OnboardingStep.Microphone) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "ms-settings:privacy-microphone", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("ui", $"打开麦克风设置失败: {ex.Message}");
        }
    }

    private enum OnboardingModeIcon { Mic, Wand, Reply }
    private enum OnboardingModeTone { Dictate, Rewrite, Reply }
    private readonly record struct OnboardingModeItem(
        OnboardingModeIcon Icon,
        string Title,
        string Badge,
        string Outcome,
        string Headline,
        string Detail,
        OnboardingModeTone Tone);

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            DoubleBuffered = true;
        }
    }

    /// <summary>
    /// 欢迎页左上角高清应用图标：从 <c>Assets\icon.ico</c> 加载高分辨率帧并用双三次插值绘制，
    /// 高 DPI 下保持锐利；资源不可达时自动隐藏不占位。
    /// </summary>
    private sealed class OnboardingHeroIcon : Control
    {
        private Bitmap? _bitmap;

        public bool HasImage => _bitmap is not null;

        public OnboardingHeroIcon()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            _bitmap = TryLoadIconBitmap();
        }

        private static Bitmap? TryLoadIconBitmap()
        {
            try
            {
                var asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(asmDir)) return null;
                var path = Path.Combine(asmDir, "Assets", "icon.ico");
                if (!File.Exists(path)) return null;
                using var icon = new Icon(path, new Size(256, 256));
                return icon.ToBitmap();
            }
            catch
            {
                return null;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (_bitmap is null) return;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(_bitmap, new Rectangle(0, 0, Width, Height));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _bitmap?.Dispose();
                _bitmap = null;
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// 引导首页的「一键三用」三张独立 Fluent 2 模式卡片：每张卡各自绘制圆角边框、左侧语义强调条、
    /// 矢量图标底块与胶囊徽章；文字主体使用原生 <see cref="Label"/> 呈现以保留 UIA 无障碍与精确换行测高。
    /// </summary>
    private sealed class OnboardingModesCard : Panel
    {
        private sealed record ModeCardRow(
            Label Title,
            Label Outcome,
            Label Headline,
            Label Detail,
            OnboardingModeItem Item,
            Rectangle CardRect,
            Rectangle AccentBarRect,
            Rectangle IconRect,
            Rectangle BadgeRect);

        private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
        private readonly List<ModeCardRow> _rows = new();
        private float _scale = 1f;

        public OnboardingModesCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
        }

        public void ApplyTheme(FluentSettingsPalette palette)
        {
            _palette = palette;
            BackColor = palette.WindowBack;
            foreach (var row in _rows)
            {
                row.Title.BackColor = palette.CardBack;
                row.Title.ForeColor = palette.TextPrimary;
                row.Outcome.BackColor = palette.CardBack;
                row.Outcome.ForeColor = palette.TextSecondary;
                row.Headline.BackColor = palette.CardBack;
                row.Headline.ForeColor = palette.TextPrimary;
                row.Detail.BackColor = palette.CardBack;
                row.Detail.ForeColor = palette.TextSecondary;
            }
            Invalidate();
        }

        public void Configure(int width, float scale, params OnboardingModeItem[] items)
        {
            _scale = Math.Max(1f, scale);
            int Sc(int v) => (int)Math.Round(v * _scale);

            SuspendLayout();
            try
            {
                BackColor = _palette.WindowBack;

                while (_rows.Count < items.Length)
                {
                    var title = new Label
                    {
                        AutoSize = false,
                        UseMnemonic = false,
                        Font = UiFonts.Get(9.25f, bold: true),
                        BackColor = _palette.CardBack,
                        ForeColor = _palette.TextPrimary,
                        TextAlign = ContentAlignment.MiddleLeft,
                    };
                    var outcome = new Label
                    {
                        AutoSize = false,
                        UseMnemonic = false,
                        Font = UiFonts.Get(8.25f),
                        BackColor = _palette.CardBack,
                        ForeColor = _palette.TextSecondary,
                        TextAlign = ContentAlignment.MiddleRight,
                    };
                    var headline = new Label
                    {
                        AutoSize = false,
                        UseMnemonic = false,
                        Font = UiFonts.Get(10.75f, bold: true),
                        BackColor = _palette.CardBack,
                        ForeColor = _palette.TextPrimary,
                        TextAlign = ContentAlignment.TopLeft,
                    };
                    var detail = new Label
                    {
                        AutoSize = false,
                        UseMnemonic = false,
                        Font = UiFonts.Get(8.5f),
                        BackColor = _palette.CardBack,
                        ForeColor = _palette.TextSecondary,
                        TextAlign = ContentAlignment.TopLeft,
                    };
                    Controls.Add(title);
                    Controls.Add(outcome);
                    Controls.Add(headline);
                    Controls.Add(detail);
                    _rows.Add(new ModeCardRow(title, outcome, headline, detail, default,
                        Rectangle.Empty, Rectangle.Empty, Rectangle.Empty, Rectangle.Empty));
                }

                var cardGap = Sc(9);
                var accentBarW = Sc(3);
                var padLeft = Sc(16);
                var padRight = Sc(14);
                var padY = Sc(10);
                var iconSize = Sc(36);
                var iconGap = Sc(13);
                var textX = padLeft + iconSize + iconGap;
                var textW = Math.Max(Sc(180), width - textX - padRight);
                var badgeFont = UiFonts.Get(8f, bold: true);

                var y = 0;
                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    var existing = _rows[i];
                    var cardTop = y;
                    var contentTop = cardTop + padY;

                    existing.Title.Text = item.Title;
                    existing.Outcome.Text = item.Outcome;
                    existing.Headline.Text = item.Headline;
                    existing.Detail.Text = item.Detail;

                    existing.Title.BackColor = _palette.CardBack;
                    existing.Title.ForeColor = _palette.TextPrimary;
                    existing.Outcome.BackColor = _palette.CardBack;
                    existing.Outcome.ForeColor = _palette.TextSecondary;
                    existing.Headline.BackColor = _palette.CardBack;
                    existing.Headline.ForeColor = _palette.TextPrimary;
                    existing.Detail.BackColor = _palette.CardBack;
                    existing.Detail.ForeColor = _palette.TextSecondary;

                    var badgeTextSize = TextRenderer.MeasureText(item.Badge, badgeFont, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    var badgeW = badgeTextSize.Width + Sc(12);
                    var badgeH = Math.Max(Sc(18), badgeTextSize.Height + Sc(3));

                    var titleTextSize = TextRenderer.MeasureText(item.Title, existing.Title.Font, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    var titleW = Math.Min(titleTextSize.Width + Sc(4), Math.Max(Sc(60), textW - badgeW - Sc(8)));
                    var titleH = Math.Max(Sc(19), titleTextSize.Height + Sc(2));

                    existing.Title.SetBounds(textX, contentTop, titleW, titleH);
                    var badgeRect = new Rectangle(
                        textX + titleW + Sc(6),
                        contentTop + Math.Max(0, (titleH - badgeH) / 2),
                        badgeW,
                        badgeH);

                    var outcomeMinX = badgeRect.Right + Sc(10);
                    var outcomeAvailW = textX + textW - outcomeMinX;
                    var outcomeTextW = TextRenderer.MeasureText(item.Outcome, existing.Outcome.Font, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + Sc(4);
                    if (outcomeAvailW >= Sc(72))
                    {
                        var outcomeW = Math.Min(outcomeAvailW, outcomeTextW);
                        existing.Outcome.SetBounds(textX + textW - outcomeW, contentTop, outcomeW, titleH);
                        existing.Outcome.Visible = true;
                    }
                    else
                    {
                        existing.Outcome.Visible = false;
                    }

                    var headlineY = contentTop + titleH + Sc(4);
                    var headlineH = TextRenderer.MeasureText(item.Headline, existing.Headline.Font, new Size(textW, int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + Sc(3);
                    existing.Headline.SetBounds(textX, headlineY, textW, headlineH);

                    var detailY = existing.Headline.Bottom + Sc(2);
                    var detailH = TextRenderer.MeasureText(item.Detail, existing.Detail.Font, new Size(textW, int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + Sc(3);
                    existing.Detail.SetBounds(textX, detailY, textW, detailH);

                    var contentBottom = Math.Max(contentTop + iconSize, existing.Detail.Bottom);
                    var cardH = (contentBottom - cardTop) + padY;
                    var cardRect = new Rectangle(0, cardTop, width, cardH);
                    var iconRect = new Rectangle(padLeft, contentTop + Sc(2), iconSize, iconSize);
                    var accentInset = Sc(10);
                    var accentBarRect = new Rectangle(
                        Sc(4),
                        cardTop + accentInset,
                        accentBarW,
                        Math.Max(Sc(16), cardH - accentInset * 2));

                    _rows[i] = new ModeCardRow(
                        existing.Title, existing.Outcome, existing.Headline, existing.Detail,
                        item, cardRect, accentBarRect, iconRect, badgeRect);

                    y = cardRect.Bottom + (i < items.Length - 1 ? cardGap : 0);
                }

                Size = new Size(width, y);
            }
            finally
            {
                ResumeLayout(performLayout: true);
            }
            Invalidate();
        }

        private Color ResolveToneColor(OnboardingModeTone tone) => tone switch
        {
            OnboardingModeTone.Dictate => _palette.Success,
            OnboardingModeTone.Rewrite => _palette.IsHighContrast
                ? _palette.Accent
                : (_palette.IsDark ? Color.FromArgb(184, 134, 255) : Color.FromArgb(139, 92, 246)),
            _ => _palette.IsHighContrast
                ? _palette.Accent
                : (_palette.IsDark ? Color.FromArgb(129, 140, 248) : Color.FromArgb(79, 70, 229)),
        };

        private static Color BlendColor(Color baseColor, Color tintColor, float ratio)
        {
            var inv = 1f - ratio;
            return Color.FromArgb(
                255,
                (int)Math.Round(baseColor.R * inv + tintColor.R * ratio),
                (int)Math.Round(baseColor.G * inv + tintColor.G * ratio),
                (int)Math.Round(baseColor.B * inv + tintColor.B * ratio));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? _palette.WindowBack);

            var radius = 9f * _scale;
            var badgeFont = UiFonts.Get(8f, bold: true);
            var strokeW = Math.Max(1.4f, 1.6f * _scale);

            foreach (var row in _rows)
            {
                var toneColor = ResolveToneColor(row.Item.Tone);
                var softAlpha = _palette.IsHighContrast ? 0 : (_palette.IsDark ? 46 : 30);
                var borderColor = _palette.IsHighContrast
                    ? _palette.CardBorder
                    : BlendColor(_palette.CardBorder, toneColor, _palette.IsDark ? 0.30f : 0.24f);

                // 独立 Fluent 2 圆角卡片
                var cardBounds = new RectangleF(
                    row.CardRect.X + 0.5f,
                    row.CardRect.Y + 0.5f,
                    row.CardRect.Width - 1f,
                    row.CardRect.Height - 1f);
                using (var cardPath = FluentSettingsTheme.CreateRoundedRect(cardBounds, radius))
                using (var fill = new SolidBrush(_palette.CardBack))
                using (var border = new Pen(borderColor, 1f))
                {
                    g.FillPath(fill, cardPath);
                    g.DrawPath(border, cardPath);
                }

                // 左侧语义强调竖条
                var barBounds = new RectangleF(row.AccentBarRect.X, row.AccentBarRect.Y, row.AccentBarRect.Width, row.AccentBarRect.Height);
                using (var barPath = FluentSettingsTheme.CreateRoundedRect(barBounds, barBounds.Width / 2f))
                using (var barFill = new SolidBrush(_palette.IsHighContrast ? toneColor : Color.FromArgb(_palette.IsDark ? 210 : 195, toneColor)))
                {
                    g.FillPath(barFill, barPath);
                }

                // 图标圆角底块 + 矢量图标
                var iconBounds = new RectangleF(row.IconRect.X, row.IconRect.Y, row.IconRect.Width, row.IconRect.Height);
                using (var tilePath = FluentSettingsTheme.CreateRoundedRect(iconBounds, 8f * _scale))
                {
                    if (softAlpha > 0)
                    {
                        using var tileFill = new SolidBrush(Color.FromArgb(softAlpha, toneColor));
                        g.FillPath(tileFill, tilePath);
                    }
                    else
                    {
                        using var tileBorder = new Pen(toneColor, 1f);
                        g.DrawPath(tileBorder, tilePath);
                    }
                }
                var glyphPad = 8f * _scale;
                var glyphRect = RectangleF.Inflate(iconBounds, -glyphPad, -glyphPad);
                DrawModeGlyph(g, row.Item.Icon, glyphRect, toneColor, strokeW);

                // 胶囊徽章
                var badgeBounds = new RectangleF(row.BadgeRect.X, row.BadgeRect.Y, row.BadgeRect.Width, row.BadgeRect.Height);
                using (var badgePath = FluentSettingsTheme.CreateRoundedRect(badgeBounds, badgeBounds.Height / 2f))
                {
                    if (softAlpha > 0)
                    {
                        using var badgeFill = new SolidBrush(Color.FromArgb(softAlpha, toneColor));
                        g.FillPath(badgeFill, badgePath);
                    }
                    else
                    {
                        using var badgeBorder = new Pen(toneColor, 1f);
                        g.DrawPath(badgeBorder, badgePath);
                    }
                }
                TextRenderer.DrawText(g, row.Item.Badge, badgeFont, row.BadgeRect, toneColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        private static void DrawModeGlyph(Graphics g, OnboardingModeIcon icon, RectangleF rect, Color color, float strokeWidth)
        {
            using var pen = new Pen(color, strokeWidth)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            var x = rect.X;
            var y = rect.Y;
            var w = rect.Width;
            var h = rect.Height;

            switch (icon)
            {
                case OnboardingModeIcon.Mic:
                    using (var body = FluentSettingsTheme.CreateRoundedRect(
                        new RectangleF(x + w * 0.34f, y + h * 0.10f, w * 0.32f, h * 0.48f), w * 0.16f))
                    {
                        g.DrawPath(pen, body);
                    }
                    g.DrawArc(pen, x + w * 0.20f, y + h * 0.28f, w * 0.60f, h * 0.44f, 0, 180);
                    g.DrawLine(pen, x + w * 0.50f, y + h * 0.72f, x + w * 0.50f, y + h * 0.90f);
                    g.DrawLine(pen, x + w * 0.32f, y + h * 0.90f, x + w * 0.68f, y + h * 0.90f);
                    break;

                case OnboardingModeIcon.Wand:
                    g.DrawLine(pen, x + w * 0.16f, y + h * 0.84f, x + w * 0.68f, y + h * 0.32f);
                    var sx = x + w * 0.74f;
                    var sy = y + h * 0.24f;
                    var sr = w * 0.15f;
                    g.DrawLine(pen, sx, sy - sr, sx, sy + sr);
                    g.DrawLine(pen, sx - sr, sy, sx + sr, sy);
                    g.DrawLine(pen, x + w * 0.34f, y + h * 0.22f, x + w * 0.34f, y + h * 0.36f);
                    g.DrawLine(pen, x + w * 0.27f, y + h * 0.29f, x + w * 0.41f, y + h * 0.29f);
                    break;

                case OnboardingModeIcon.Reply:
                    using (var bubble = FluentSettingsTheme.CreateRoundedRect(
                        new RectangleF(x + w * 0.12f, y + h * 0.16f, w * 0.76f, h * 0.54f), w * 0.18f))
                    {
                        g.DrawPath(pen, bubble);
                    }
                    g.DrawLine(pen, x + w * 0.32f, y + h * 0.70f, x + w * 0.22f, y + h * 0.86f);
                    g.DrawLine(pen, x + w * 0.22f, y + h * 0.86f, x + w * 0.48f, y + h * 0.70f);
                    break;
            }
        }
    }
}
