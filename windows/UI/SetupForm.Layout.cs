using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Windows.Forms;
using VoiceTyper.Asr;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

internal sealed partial class SetupForm
{
    private enum MessageTone { Primary, Muted, Accent, Success, Warning, Danger }

    private readonly Panel _pageHost = new() { Dock = DockStyle.Fill };
    private readonly Dictionary<SetupTab, Control> _pages = new();
    private readonly Dictionary<SetupTab, FluentNavButton> _navigation = new();
    private readonly List<ContextMenuStrip> _disposableMenus = new();
    private readonly FluentButton _discardButton = new();
    private readonly FluentButton _modelDetailsButton = new();
    private readonly WrapLabel _modelProgressText = new();
    private Panel? _sidebarScroll;
    private SettingsStack? _sidebarStack;
    private SettingsFooterBar? _footerBar;
    private bool _loading;
    private bool _saving;
    private bool _dirty;
    private bool _dirtyCheckPending;
    private bool _loadedStartup;
    private readonly System.Windows.Forms.Timer _dirtyDebounceTimer = new() { Interval = 150 };
    private readonly MicTestPanel _micTest = new();
    private readonly TextBox _recentDictationsBox = new();
    private Font? _monoFont;
    private readonly FluentButton _copyDiagnosticsButton = new();
    private readonly FluentButton _restartLanguageButton = new();
    private string _downloadDetails = "";
    private List<Control>? _buildSuspended;
    private HashSet<Control>? _buildSuspendedSet;
    private readonly Dictionary<Control, int> _redrawFreezeDepths = new(ReferenceEqualityComparer.Instance);
    private Action? _syncCorrectionVisibility;

    /// <summary>构造设置页期间对所有涉及的容器（含多层嵌套 TableLayoutPanel）做一次性配对暂停，
    /// 避免 180+ 次 Add() 每次触发 O(N²) 向上冒泡布局与重复 GDI 测字。</summary>
    private void BeginBuildLayoutSuspension()
    {
        _buildSuspended = new List<Control>(64);
        _buildSuspendedSet = new HashSet<Control>(ReferenceEqualityComparer.Instance);
        SuspendForBuild(this);
    }

    private void SuspendForBuild(Control control)
    {
        if (_buildSuspended is null || _buildSuspendedSet is null) return;
        if (_buildSuspendedSet.Add(control))
        {
            control.SuspendLayout();
            _buildSuspended.Add(control);
        }
    }

    private void EndBuildLayoutSuspension()
    {
        if (_buildSuspended is null) return;
        var list = _buildSuspended;
        _buildSuspended = null;
        _buildSuspendedSet = null;
        for (var i = list.Count - 1; i >= 1; i--)
        {
            list[i].ResumeLayout(performLayout: false);
        }
        if (list.Count > 0)
        {
            // 构造阶段尚未加载真实配置也未进入目标屏幕 DPI，跳过一次无意义的 96 DPI 全窗布局；
            // 真正的首次布局在 OnLoad（带重绘冻结）一次性收敛完成。
            list[0].ResumeLayout(performLayout: false);
        }
    }

    /// <summary>
    /// 用 Win32 <c>WM_SETREDRAW</c> 冻结控件子树重绘：将惰性 HWND 创建、显隐切换与多轮布局收敛
    /// 压缩成单帧原子刷新，消除切页、展开折叠区与首显时肉眼可见的"组件逐步展开定位"过程。
    /// 支持同一控件重入计数。
    /// </summary>
    private void WithRedrawFrozen(Control target, Action action)
    {
        if (!target.IsHandleCreated || target.IsDisposed)
        {
            action();
            return;
        }

        _redrawFreezeDepths.TryGetValue(target, out var depth);
        _redrawFreezeDepths[target] = depth + 1;
        if (depth == 0)
        {
            SendMessageW(target.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
        }

        try
        {
            action();
        }
        finally
        {
            var remaining = _redrawFreezeDepths.TryGetValue(target, out var current) ? current - 1 : 0;
            if (remaining <= 0)
            {
                _redrawFreezeDepths.Remove(target);
                if (target.IsHandleCreated && !target.IsDisposed)
                {
                    SendMessageW(target.Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                    if (target.Visible)
                    {
                        RedrawWindow(
                            target.Handle,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            RDW_ERASE | RDW_FRAME | RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
                    }
                }
            }
            else
            {
                _redrawFreezeDepths[target] = remaining;
            }
        }
    }

    /// <summary>在重绘冻结期内收敛当前可见页的布局（覆盖 AutoScroll 滚动条出现导致的二次宽度变化）。</summary>
    private void ConvergeActivePageLayout()
    {
        if (!_pages.TryGetValue(_selectedTab, out var activePage)) return;
        PerformLayout();
        var prevW = activePage.ClientSize.Width;
        activePage.PerformLayout();
        if (activePage.ClientSize.Width != prevW)
        {
            activePage.PerformLayout();
        }
    }

    private static void SuspendLayoutTree(Control root)
    {
        root.SuspendLayout();
        foreach (Control child in root.Controls) SuspendLayoutTree(child);
    }

    private static void ResumeLayoutTree(Control root, bool performLayout)
    {
        foreach (Control child in root.Controls) ResumeLayoutTree(child, performLayout: false);
        root.ResumeLayout(performLayout);
    }

    private Color ResolveTone(MessageTone tone) => tone switch
    {
        MessageTone.Primary => _theme.TextPrimary,
        MessageTone.Accent => _theme.Accent,
        MessageTone.Success => _theme.Success,
        MessageTone.Warning => _theme.Warning,
        MessageTone.Danger => _theme.Danger,
        _ => _theme.TextSecondary,
    };

    private void SetLabelTone(Label label, MessageTone tone)
    {
        label.Tag = tone;
        label.ForeColor = ResolveTone(tone);
    }

    private void SetMessage(Label label, string text, MessageTone tone)
    {
        label.Text = text;
        label.Visible = !string.IsNullOrEmpty(text);
        SetLabelTone(label, tone);
    }

    private void BuildSettingsLayout()
    {
        SuspendForBuild(_windowLayout);
        SuspendForBuild(_pageHost);
        _windowLayout.Dock = DockStyle.Fill;
        _windowLayout.Margin = Padding.Empty;
        _windowLayout.ColumnCount = 2;
        _windowLayout.RowCount = 2;
        _windowLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, SidebarWidthDip));
        _windowLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _windowLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _windowLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var sidebar = Stack();
        sidebar.Dock = DockStyle.Top;
        sidebar.Padding = new Padding(12, 20, 12, 16);
        _sidebarStack = sidebar;

        var appTitle = TextLabel("VoiceTyper", 14.5f, bold: true, MessageTone.Primary);
        appTitle.Margin = new Padding(8, 0, 0, 2);
        Add(sidebar, appTitle);

        var appSubtitle = TextLabel(L10n.T("设置"), 8.75f, bold: false, MessageTone.Muted);
        appSubtitle.Margin = new Padding(8, 0, 0, 14);
        Add(sidebar, appSubtitle);

        // 核心功能分组（5 项）
        AddNavigation(sidebar, SetupTab.Hotkey, L10n.T("听写"));
        AddNavigation(sidebar, SetupTab.Recognition, L10n.T("语音模型"));
        AddNavigation(sidebar, SetupTab.Vocabulary, L10n.T("词汇"));
        AddNavigation(sidebar, SetupTab.Correction, L10n.T("智能校对"));
        AddNavigation(sidebar, SetupTab.Assist, L10n.T("改写与回复"));

        Add(sidebar, new FluentDivider());

        // 系统与诊断分组（2 项）
        AddNavigation(sidebar, SetupTab.General, L10n.T("外观与通用"));
        AddNavigation(sidebar, SetupTab.Permissions, L10n.T("诊断与帮助"));

        _versionLabel.Text = L10n.F("版本 {0}", AppConstants.Version);
        StyleLabel(_versionLabel, MessageTone.Muted, 8.5f);
        _versionLabel.Margin = new Padding(10, 18, 0, 0);
        Add(sidebar, _versionLabel);

        var sidebarScroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Margin = Padding.Empty,
        };
        SuspendForBuild(sidebarScroll);
        sidebarScroll.Paint += (_, e) =>
        {
            using var pen = new Pen(_theme.SidebarBorder, Math.Max(1f, DeviceDpi / 96f));
            e.Graphics.DrawLine(pen, sidebarScroll.Width - 1, 0, sidebarScroll.Width - 1, sidebarScroll.Height);
        };
        sidebarScroll.Controls.Add(sidebar);
        _sidebarScroll = sidebarScroll;
        _windowLayout.Controls.Add(sidebarScroll, 0, 0);
        _windowLayout.SetRowSpan(sidebarScroll, 2);

        var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        SuspendForBuild(main);
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        SuspendForBuild(_bannerPanel);
        _bannerPanel.Visible = false;
        var banner = Stack();
        banner.Padding = new Padding(22, 10, 22, 10);
        StyleLabel(_bannerLabel, MessageTone.Warning, 9f);
        Add(banner, _bannerLabel);
        StyleButton(_bannerOpenMicSettings, L10n.T("打开麦克风设置"));
        _bannerOpenMicSettings.Click += (_, _) => OpenMicrophonePrivacySettings();
        Add(banner, ButtonRow(_bannerOpenMicSettings));
        _bannerPanel.Controls.Add(banner);
        main.Controls.Add(_bannerPanel, 0, 0);
        main.Controls.Add(_pageHost, 0, 1);
        _windowLayout.Controls.Add(main, 1, 0);

        BuildDictationSettings();
        BuildModelSettings();
        BuildVocabularySettings();
        BuildCorrectionSettings();
        BuildAssistSettings();
        BuildAppearanceSettings();
        BuildDiagnosticsSettings();
        BuildSaveFooter();
        Controls.Add(_windowLayout);
        ShowSettingsPage(SetupTab.Hotkey);
    }

    private void AddNavigation(TableLayoutPanel sidebar, SetupTab tab, string title)
    {
        var button = new FluentNavButton(tab, title);
        button.Click += (_, _) => ShowSettingsPage(tab);
        _navigation.Add(tab, button);
        Add(sidebar, button);
    }

    private void ShowSettingsPage(SetupTab tab)
    {
        if (!_pages.TryGetValue(tab, out var targetPage)) return;
        if (_selectedTab == tab && targetPage.Visible) return;
        StopHotkeyRecording();
        _micTest.Stop(); // 离开页面就关掉麦克风，不让指示灯一直亮着
        _selectedTab = tab;

        void SwitchCore()
        {
            _pageHost.SuspendLayout();
            targetPage.SuspendLayout();
            try
            {
                foreach (var (key, page) in _pages)
                {
                    if (key != tab && page.Visible) page.Visible = false;
                }
                if (!targetPage.Visible) targetPage.Visible = true;
            }
            finally
            {
                targetPage.ResumeLayout(performLayout: false);
                _pageHost.ResumeLayout(performLayout: false);
            }

            if (Visible && _pageHost.IsHandleCreated)
            {
                _pageHost.PerformLayout();
                var prevW = targetPage.ClientSize.Width;
                targetPage.PerformLayout();
                if (targetPage.ClientSize.Width != prevW)
                {
                    // AutoScroll 滚动条首次显现/隐藏引起可用宽度变化：在重绘冻结期内同步完成第二次收敛，
                    // 杜绝肉眼看到"先按宽屏排一遍、滚条出现后再缩回去折行定位"的跳动。
                    targetPage.PerformLayout();
                }
            }
        }

        if (Visible && _pageHost.IsHandleCreated)
        {
            WithRedrawFrozen(_pageHost, SwitchCore);
        }
        else
        {
            SwitchCore();
        }

        foreach (var (key, button) in _navigation) button.Selected = key == tab;
        RefreshPermissionPolling();
    }

    private TableLayoutPanel Page(SetupTab tab, string title, string description)
    {
        var scroll = new FluentScrollPanel { Visible = false };
        SuspendForBuild(scroll);
        var content = Stack();
        SuspendForBuild(content);
        content.Dock = DockStyle.Top;
        var heading = TextLabel(title, 16.5f, bold: true, MessageTone.Primary);
        heading.Margin = new Padding(0, 0, 0, 4);
        Add(content, heading);
        var hint = TextLabel(description, 9f, bold: false, MessageTone.Muted);
        hint.Margin = new Padding(0, 0, 0, 14);
        Add(content, hint);
        scroll.Controls.Add(content);
        _pageHost.Controls.Add(scroll);
        _pages.Add(tab, scroll);
        return content;
    }

    private void BuildDictationSettings()
    {
        var page = Page(SetupTab.Hotkey, L10n.T("听写"), L10n.T("选择输入方式，按下快捷键即可开始说话。"));
        var hotkey = Card(page, L10n.T("快捷键"));

        var badge = new FluentHotkeyBadge();
        _hotkeyPreview.Dock = DockStyle.None;
        _hotkeyPreview.AutoSize = true;
        _hotkeyPreview.Font = UiFonts.Get(13f, bold: true);
        SetLabelTone(_hotkeyPreview, MessageTone.Accent);
        badge.Controls.Add(_hotkeyPreview);

        StyleButton(_recordHotkeyButton, L10n.T("录制热键"), primary: true);
        _recordHotkeyButton.Click += (_, _) => ToggleHotkeyRecording();
        StyleButton(_useRightCtrlButton, L10n.T("使用右 Ctrl"));
        _useRightCtrlButton.Click += (_, _) =>
        {
            foreach (var modifier in new[] { _modCtrl, _modAlt, _modShift, _modWin }) modifier.Checked = false;
            _hotkeyKey.Text = ModifierHotkeys.RightCtrl;
        };
        StyleButton(_useCtrlTabButton, L10n.T("使用 Ctrl + Tab"));
        _useCtrlTabButton.Click += (_, _) =>
        {
            _hotkeyKey.Text = "tab";
            _modCtrl.Checked = true;
            foreach (var modifier in new[] { _modAlt, _modShift, _modWin }) modifier.Checked = false;
        };

        var hotkeyRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            WrapContents = true,
            Margin = new Padding(0, 2, 0, 4),
        };
        hotkeyRow.Controls.AddRange(new Control[] { badge, _recordHotkeyButton, _useRightCtrlButton, _useCtrlTabButton });
        Add(hotkey, hotkeyRow);
        Add(hotkey, TextLabel(L10n.T("首选右 Ctrl；没有此键时可用 Ctrl + Tab（将替代应用的切换标签页快捷键）。"), 8.75f, false, MessageTone.Muted));

        ConfigureCombo(_hotkeyModeCombo, Enum.GetValues<HotkeyMode>(), value => ((HotkeyMode)value).DisplayName());
        AddField(hotkey, L10n.T("触发方式"), L10n.T("按住说话，或按一次开始、再按一次结束。"), _hotkeyModeCombo, fullWidth: true);

        var manual = Stack();
        var modifiers = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 2, 0, 4) };
        foreach (var (control, title) in new[] { (_modCtrl, "Ctrl"), (_modAlt, "Alt"), (_modShift, "Shift"), (_modWin, "Win") })
        {
            control.Text = title;
            control.AutoSize = true;
            control.Margin = new Padding(0, 2, 14, 2);
            control.CheckedChanged += (_, _) => UpdateHotkeyPreview();
            modifiers.Controls.Add(control);
        }
        Add(manual, modifiers);
        _hotkeyKey.TextChanged += (_, _) => UpdateHotkeyPreview();
        AddField(manual, L10n.T("主键"), L10n.T("字母、数字、F1–F12、Tab 或右 Ctrl。"), _hotkeyKey);
        AddDisclosure(hotkey, L10n.T("手动编辑快捷键"), manual);
        StyleLabel(_hotkeyMessage, MessageTone.Muted, 8.75f);
        _hotkeyMessage.Visible = false;
        Add(hotkey, _hotkeyMessage);

        var input = Card(page, L10n.T("语音输入"));
        _micDeviceCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        AddField(input, L10n.T("麦克风"), L10n.T("自动模式优先避免蓝牙通话模式影响声音。"), _micDeviceCombo, fullWidth: true);
        // 展开时按需后台刷新设备列表：插拔麦克风后不必关窗重开，不阻塞下拉动画。
        _micDeviceCombo.DropDown += (_, _) => BeginRefreshMicChoices();
        // 测试的是下拉框里当前选中的设备（含尚未保存的草稿）；换设备就结束上一次测试，免得电平条对应的是旧设备。
        _micTest.DeviceValue = () => (_micDeviceCombo.SelectedItem as MicChoice)?.Value ?? AudioConfig.Auto;
        _micTest.StartRequested = value => OnStartMicTest?.Invoke(value);
        _micTest.StopRequested = () => OnStopMicTest?.Invoke();
        _micTest.Dock = DockStyle.Top;
        _micTest.FitToWidth = true;
        _micDeviceCombo.SelectedIndexChanged += (_, _) => { if (!_populatingMicChoices) _micTest.Stop(); };
        Add(input, _micTest);
        AddToggleField(
            input,
            L10n.T("连续听写快速响应"),
            L10n.T("听写结束后 15 秒内保持麦克风待命（绝不缓存音频），减少连续说话时开头漏字；期间系统托盘麦克风图标会短暂停留，超时或锁屏自动释放。"),
            _micKeepWarmCheck);
        AddToggleField(
            input,
            L10n.T("麦克风就绪提示音"),
            L10n.T("麦克风真正开始收音时播放一声轻提示音，避免在启动完成前抢先开口。"),
            _readySoundCheck);
        ConfigureCombo(_languageCombo, Enum.GetValues<AsrLanguage>(), value => ((AsrLanguage)value).DisplayName());
        AddField(input, L10n.T("识别语言"), L10n.T("通常使用自动识别，也可以指定语言。"), _languageCombo);
    }

    private void BuildModelSettings()
    {
        var page = Page(SetupTab.Recognition, L10n.T("语音模型"), L10n.T("模型保存在本机，准备完成后即可离线听写。"));
        var model = Card(page, "SenseVoice-Small");
        StyleLabel(_modelStatusLabel, MessageTone.Primary, 10f, bold: true);
        StyleLabel(_modelPathLabel, MessageTone.Muted, 8.5f);
        _modelPathLabel.Visible = false;
        StyleLabel(_modelErrorLabel, MessageTone.Danger, 8.75f);
        _modelErrorLabel.Visible = false;
        _modelProgressBar.Visible = false;
        StyleLabel(_modelProgressText, MessageTone.Muted, 8.75f);
        _modelProgressText.Visible = false;
        Add(model, _modelStatusLabel);
        Add(model, _modelPathLabel);
        Add(model, _modelProgressBar);
        Add(model, _modelProgressText);
        Add(model, _modelErrorLabel);
        StyleButton(_modelActionButton, L10n.T("开始下载模型"), primary: true);
        _modelActionButton.Click += (_, _) => HandleModelAction();
        StyleButton(_modelDetailsButton, L10n.T("查看下载详情"));
        _modelDetailsButton.Visible = false;
        _modelDetailsButton.Click += (_, _) => ShowDownloadDetails();
        Add(model, ButtonRow(_modelActionButton, _modelDetailsButton));

        var performance = Card(page, L10n.T("运行方式"));
        AddToggleField(performance, L10n.T("启动时预加载模型"), L10n.T("提前准备识别引擎，减少首次听写的等待。"), _preloadCheck);
        ConfigureNumber(_idleUnloadField, ConfigLimits.IdleUnloadMinutesMin, ConfigLimits.IdleUnloadMinutesMax, 0, 1);
        AddField(performance, L10n.T("空闲卸载（分钟）"), L10n.T("设为 0 时保持模型常驻（约 510 MB，按热键零等待）；内存紧张可设为 5、10 或 30 分钟自动卸载。"), _idleUnloadField);
        var idlePresets = new[]
        {
            (Label: L10n.T("常驻（0）"), Minutes: 0),
            (Label: L10n.T("5 分钟"), Minutes: 5),
            (Label: L10n.T("10 分钟"), Minutes: 10),
            (Label: L10n.T("30 分钟"), Minutes: 30),
        };
        var idlePresetButtons = new FluentButton[idlePresets.Length];
        for (int i = 0; i < idlePresets.Length; i++)
        {
            var minutes = idlePresets[i].Minutes;
            var btn = new FluentButton();
            StyleButton(btn, idlePresets[i].Label);
            btn.Click += (_, _) => _idleUnloadField.Value = minutes;
            idlePresetButtons[i] = btn;
        }
        Add(performance, ButtonRow(idlePresetButtons));
        var advanced = Stack();
        ConfigureNumber(_previewWindowField, ConfigLimits.PreviewWindowSecondsMin, ConfigLimits.PreviewWindowSecondsMax, 0, 1);
        AddField(advanced, L10n.T("预览窗口（秒）"), L10n.T("设为 0 时自动按本机性能校准。"), _previewWindowField);
        AddDisclosure(performance, L10n.T("高级设置"), advanced);
    }

    private void BuildCorrectionSettings()
    {
        var page = Page(SetupTab.Correction, L10n.T("智能校对"), L10n.T("配置主 AI 服务商与日常自动校对：仅发送识别后的文字，不发送音频。即使关闭日常自动校对，此处服务商仍可供「改写与回复」复用。"));
        var card = Card(page, L10n.T("智能校对与 AI 服务商"));
        AddToggleField(card, L10n.T("启用日常自动智能校对（LLM）"), L10n.T("用兼容 OpenAI 的接口在听写上屏前修正同音错字与口语填充词。"), _llmEnabledCheck);

        var fields = Stack();
        fields.DrawRowDividers = true;

        var presetBtn = CreateProviderPresetButton(preset =>
        {
            _llmBaseUrlField.Text = preset.BaseUrl;
            _llmModelField.Text = preset.RecommendedModel;
            var note = LlmEndpoint.AllowsEmptyApiKey(preset.BaseUrl)
                ? L10n.F("已填入 {0} 预设（本机服务免填 API Key），点击「保存并应用」生效。", preset.DisplayName)
                : L10n.F("已填入 {0} 预设，请补充 API Key 后保存。", preset.DisplayName);
            SetMessage(_recognitionMessage, note, MessageTone.Accent);
        });
        AddField(fields, L10n.T("常用服务商预设"), L10n.T("一键填入服务地址与推荐模型；本机回环地址（localhost / 127.0.0.1）可留空 API Key。"), presetBtn);

        _llmBaseUrlField.PlaceholderText = "https://api.openai.com/v1";
        AddField(fields, L10n.T("服务地址"), L10n.T("兼容 OpenAI 的 API 地址（同样可供「改写与回复」复用）。"), _llmBaseUrlField, fullWidth: true);
        var llmSecretRow = new SecretInputRow(_llmApiKeyField, L10n.T("显示"), L10n.T("隐藏"));
        AddField(fields, "API Key", L10n.T("密钥由 Windows 加密保存；本机 localhost 服务可留空。"), llmSecretRow, fullWidth: true);
        AddField(fields, L10n.T("模型名称"), L10n.T("填写服务提供方支持的模型名称。"), _llmModelField, fullWidth: true);

        var advanced = Stack();
        advanced.DrawRowDividers = true;
        ConfigureSlider(_llmTemperatureField, ConfigLimits.TemperatureMinDecimal, ConfigLimits.TemperatureMaxDecimal, 2, 0.05m,
            v => v.ToString("0.00", CultureInfo.InvariantCulture));
        ConfigureNumber(_llmMaxTokensField, ConfigLimits.MaxTokensMin, ConfigLimits.MaxTokensMax, 0, 64);
        ConfigureNumber(_llmTimeoutField, ConfigLimits.TimeoutSecondsMinDecimal, ConfigLimits.TimeoutSecondsMaxDecimal, 0, 1);
        AddField(advanced, L10n.T("温度"), L10n.T("数值越低，校对结果越稳定。"), _llmTemperatureField);
        AddField(advanced, L10n.T("最大 Token"), L10n.T("限制单次校对响应的长度。"), _llmMaxTokensField);
        AddField(advanced, L10n.T("超时（秒）"), L10n.T("超时后仍使用原识别文本。"), _llmTimeoutField);
        AddDisclosure(fields, L10n.T("高级设置"), advanced);

        AddToggleField(fields, L10n.T("流式显示校对进度"),
            L10n.T("开启后通过流式接口在浮窗实时预览校对进度，待整段校验通过后再一次性上屏；默认关闭以兼容所有接口网关。"),
            _llmStreamCheck);

        AddToggleField(fields, L10n.T("记录校对日志（用于效果评估）"),
            L10n.T("开启后会将识别原文、声学备选与校对结果保存在本机，不会上传。默认写到系统临时目录；如需长期保留可自定义路径。"),
            _llmTraceLogCheck);

        var tracePanel = Stack();
        _llmTraceLogPathField.PlaceholderText = L10n.T("留空默认 %TEMP%\\VoiceTyper\\correction_trace.jsonl");
        AddField(tracePanel, L10n.T("日志路径"), L10n.T("留空则自动保存到系统临时目录，重启后可随时清理。"), _llmTraceLogPathField, fullWidth: true);
        StyleButton(_revealTraceLogButton, L10n.T("打开日志目录"));
        _revealTraceLogButton.Click += (_, _) => OnRevealTraceLog?.Invoke(_llmTraceLogPathField.Text);
        StyleButton(_clearTraceLogButton, L10n.T("清空日志"));
        _clearTraceLogButton.Click += (_, _) =>
        {
            var confirm = MessageBox.Show(
                this,
                L10n.T("确定删除本机保存的全部校对日志？此操作不可撤销。"),
                L10n.T("清空校对日志"),
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning);
            if (confirm == DialogResult.OK)
            {
                OnClearTraceLog?.Invoke(_llmTraceLogPathField.Text);
                SetMessage(_recognitionMessage, L10n.T("已清空本机校对日志。"), MessageTone.Muted);
            }
        };
        Add(tracePanel, ButtonRow(_revealTraceLogButton, _clearTraceLogButton));
        Add(fields, tracePanel);
        void SyncCorrectionVisibility()
        {
            void Apply()
            {
                // 主服务商连接卡片与日常校对开关解耦，始终可见可编辑，供「改写与回复」直接复用。
                fields.Visible = true;
                tracePanel.Visible = _llmTraceLogCheck.Checked;
            }
            if (!_loading && Visible && _pageHost.IsHandleCreated)
            {
                WithRedrawFrozen(_pageHost, () =>
                {
                    card.SuspendLayout();
                    try { Apply(); }
                    finally { card.ResumeLayout(performLayout: true); }
                    ConvergeActivePageLayout();
                });
            }
            else
            {
                Apply();
            }
        }
        _syncCorrectionVisibility = SyncCorrectionVisibility;
        _llmTraceLogCheck.CheckedChanged += (_, _) => { if (!_loading) SyncCorrectionVisibility(); };
        tracePanel.Visible = false;

        StyleButton(_llmTestButton, L10n.T("测试连接"));
        _llmTestButton.Click += async (_, _) => await HandleTestLlmCorrection();
        Add(fields, ButtonRow(_llmTestButton));
        Add(card, fields);
        StyleLabel(_recognitionMessage, MessageTone.Muted, 8.75f);
        _recognitionMessage.Visible = false;
        Add(card, _recognitionMessage);
    }

    private void BuildAppearanceSettings()
    {
        var page = Page(SetupTab.General, L10n.T("外观与通用"), L10n.T("调整浮窗显示和应用启动方式。"));
        var appearance = Card(page, L10n.T("听写浮窗"));
        ConfigureCombo(_hudPositionCombo, Enum.GetValues<HudPlacement>(), value => ((HudPlacement)value).DisplayName());
        AddField(appearance, L10n.T("浮窗位置"), L10n.T("选择听写反馈在屏幕上的位置；修改时会弹出示例。"), _hudPositionCombo);
        ConfigureSlider(_opacityField, ConfigLimits.OpacityMinDecimal, ConfigLimits.OpacityMaxDecimal, 2, 0.05m,
            v => $"{Math.Round(v * 100m, MidpointRounding.AwayFromZero):0}%");
        AddField(appearance, L10n.T("不透明度"), L10n.T("拖动时立即预览并弹出示例；撤销后恢复。"), _opacityField);
        _opacityField.ValueChanged += (_, _) => { if (!_loading) OnPreviewHudOpacity?.Invoke((double)_opacityField.Value); };
        _hudPositionCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_hudPositionCombo.SelectedItem is HudPlacement placement)
            {
                _opacityField.Enabled = placement != HudPlacement.Hidden;
                if (!_loading) OnPreviewHudPlacement?.Invoke(placement);
            }
        };

        var general = Card(page, L10n.T("应用"));
        AddToggleField(general, L10n.T("开机自启"), L10n.T("登录 Windows 时自动启动到系统托盘。"), _startupCheck);
        ConfigureCombo(_interfaceLanguageCombo, Enum.GetValues<AppLanguage>(), value => ((AppLanguage)value).DisplayName());
        AddField(general, L10n.T("界面语言"), L10n.T("保存后重启应用，使全部界面文本生效。"), _interfaceLanguageCombo);
        StyleButton(_restartLanguageButton, L10n.T("立即重启"), primary: true);
        _restartLanguageButton.Visible = false;
        _restartLanguageButton.Click += (_, _) => OnRestartApplication?.Invoke();
        Add(general, ButtonRow(_restartLanguageButton));
    }

    private void BuildDiagnosticsSettings()
    {
        var page = Page(SetupTab.Permissions, L10n.T("诊断与帮助"), L10n.T("检查麦克风访问状态，查看故障与使用说明。"));
        var microphone = Card(page, L10n.T("麦克风访问"));
        StyleLabel(_micStatusLabel, MessageTone.Muted, 10f, bold: true);
        Add(microphone, _micStatusLabel);
        StyleButton(_micRetryButton, L10n.T("重新检测"));
        _micRetryButton.Click += (_, _) => OnRetryMicProbe?.Invoke();
        StyleButton(_micOpenSettingsButton, L10n.T("打开麦克风设置"));
        _micOpenSettingsButton.Click += (_, _) => OpenMicrophonePrivacySettings();
        Add(microphone, ButtonRow(_micRetryButton, _micOpenSettingsButton));
        Add(microphone, TextLabel(L10n.T("如果无法向以管理员身份运行的应用输入文字，请让两个应用以相同权限运行。"), 8.75f, false, MessageTone.Muted));

        var recent = Card(page, L10n.T("最近听写"));
        Add(recent, TextLabel(
            L10n.T("最近 20 次的耗时（毫秒），不含任何识别内容。ready = 按下到可开口，done = 松键到完成，asr = 终稿识别，wait = 终稿排队，preview = 预览平均。"),
            8.75f, false, MessageTone.Muted));
        _recentDictationsBox.Multiline = true;
        _recentDictationsBox.ReadOnly = true;
        _recentDictationsBox.WordWrap = false;
        _recentDictationsBox.ScrollBars = ScrollBars.Both;
        _recentDictationsBox.Height = 150;
        _recentDictationsBox.Dock = DockStyle.Top;
        _recentDictationsBox.BorderStyle = BorderStyle.FixedSingle;
        _recentDictationsBox.Margin = new Padding(0, 4, 0, 8);
        _monoFont = new Font("Consolas", 9f); // 等宽字体让各行的数字对齐；窗体持有并在 Dispose 时释放
        _recentDictationsBox.Font = _monoFont;
        _recentDictationsBox.Text = L10n.T("（还没有听写记录）");
        Add(recent, _recentDictationsBox);
        StyleButton(_copyDiagnosticsButton, L10n.T("复制诊断信息"));
        _copyDiagnosticsButton.Click += (_, _) => CopyDiagnostics();
        Add(recent, ButtonRow(_copyDiagnosticsButton));

        var help = Card(page, L10n.T("帮助与诊断"));
        var logs = new FluentButton();
        StyleButton(logs, L10n.T("打开日志目录"));
        logs.Click += (_, _) => OpenLocalFolder(AppConstants.LogDirectory);
        Add(help, ButtonRow(logs));
        Add(help, TextLabel("Powered by SenseVoice-Small · FunAudioLLM", 8.75f, false, MessageTone.Muted));
    }

    private void BuildSaveFooter()
    {
        StyleLabel(_generalMessage, MessageTone.Muted, 9f);
        StyleButton(_discardButton, L10n.T("撤销更改"));
        _discardButton.Click += (_, _) => DiscardChanges();
        StyleButton(_saveRecognitionButton, L10n.T("保存并应用"), primary: true);
        _saveRecognitionButton.Click += async (_, _) => await HandleSaveAll();

        _footerBar = new SettingsFooterBar(_generalMessage, _discardButton, _saveRecognitionButton);
        _windowLayout.Controls.Add(_footerBar, 1, 1);
        AcceptButton = _saveRecognitionButton;
    }

    private FluentButton CreateProviderPresetButton(Action<LlmProviderPreset> onSelect)
    {
        var button = new FluentButton();
        StyleButton(button, L10n.T("快速填充 ▾"));
        var menu = new ContextMenuStrip { ShowImageMargin = false };
        foreach (var preset in LlmProviderPreset.All)
        {
            var captured = preset;
            var item = new ToolStripMenuItem($"{preset.DisplayName}  ({preset.RecommendedModel})");
            item.Click += (_, _) => onSelect(captured);
            menu.Items.Add(item);
        }
        _disposableMenus.Add(menu);
        button.Click += (_, _) => menu.Show(button, new Point(0, button.Height));
        return button;
    }

    internal void ApplyTheme(FluentSettingsPalette palette)
    {
        var manageSuspension = _buildSuspended is null;
        if (manageSuspension) SuspendLayoutTree(this);
        try
        {
            _theme = palette;
            BackColor = palette.WindowBack;
            ForeColor = palette.TextPrimary;
            _windowLayout.BackColor = palette.WindowBack;
            _pageHost.BackColor = palette.WindowBack;

            if (_sidebarScroll is not null) _sidebarScroll.BackColor = palette.SidebarBack;
            if (_sidebarStack is not null) _sidebarStack.BackColor = palette.SidebarBack;
            _footerBar?.ApplyTheme(palette);
            _bannerPanel.ApplyTheme(palette);
            _micTest.ApplyTheme(palette);

            ApplyThemeRecursive(this, palette);
            ApplyVocabularyTheme(palette);
            FluentSettingsTheme.ApplyTitleBar(this, palette);
        }
        finally
        {
            if (manageSuspension) ResumeLayoutTree(this, performLayout: Visible);
        }
        if (Visible) Invalidate(true);
    }

    private void ApplyThemeRecursive(Control root, FluentSettingsPalette palette)
    {
        foreach (Control control in root.Controls)
        {
            switch (control)
            {
                case SettingsStack stack:
                    stack.ApplyTheme(palette);
                    if (!stack.IsCard && stack != _sidebarStack)
                        stack.BackColor = stack.Parent?.BackColor ?? palette.WindowBack;
                    break;
                case FluentScrollPanel scroll:
                    scroll.BackColor = palette.WindowBack;
                    break;
                case FluentNavButton nav:
                    nav.ApplyTheme(palette);
                    break;
                case FluentButton btn:
                    btn.ApplyTheme(palette);
                    break;
                case FluentDisclosureButton disc:
                    disc.ApplyTheme(palette);
                    break;
                case FluentToggleSwitch toggle:
                    toggle.ApplyTheme(palette);
                    break;
                case FluentSlider slider:
                    slider.ApplyTheme(palette);
                    break;
                case FluentProgressBar progress:
                    progress.ApplyTheme(palette);
                    break;
                case FluentHotkeyBadge badge:
                    badge.ApplyTheme(palette);
                    break;
                case FluentDivider divider:
                    divider.ApplyTheme(palette);
                    break;
                case SecretInputRow secretRow:
                    secretRow.ApplyTheme(palette);
                    break;
                case SettingsField field:
                    field.ApplyTheme(palette);
                    break;
                case FlowLayoutPanel flow when flow is not MicTestPanel:
                    flow.BackColor = flow.Parent?.BackColor ?? palette.CardBack;
                    break;
                case TextBox text:
                    text.BackColor = palette.InputBack;
                    text.ForeColor = palette.InputText;
                    break;
                case ComboBox combo:
                    combo.BackColor = palette.InputBack;
                    combo.ForeColor = palette.InputText;
                    break;
                case NumericUpDown num:
                    num.BackColor = palette.InputBack;
                    num.ForeColor = palette.InputText;
                    break;
                case CheckBox check:
                    check.ForeColor = palette.TextPrimary;
                    check.BackColor = check.Parent?.BackColor ?? palette.CardBack;
                    break;
                case Label label:
                    if (label.Tag is MessageTone tone) label.ForeColor = ResolveTone(tone);
                    else if (label.Parent == _bannerPanel || label == _bannerLabel) label.ForeColor = palette.BannerText;
                    else label.ForeColor = palette.TextPrimary;
                    // 用父容器显式纯色取代 Color.Transparent，彻底消除 WinForms 伪透明导致的卡片 GDI+ 重复重绘风暴。
                    label.BackColor = label.Parent switch
                    {
                        SettingsStack s when s.IsCard => palette.CardBack,
                        SettingsStack s when s == _sidebarStack => palette.SidebarBack,
                        SettingsStack s => s.BackColor,
                        SettingsField => palette.CardBack,
                        FluentBannerPanel => palette.BannerBack,
                        FluentHotkeyBadge => palette.AccentSoftFill,
                        Control p when p.BackColor != Color.Transparent => p.BackColor,
                        _ => palette.WindowBack,
                    };
                    break;
            }
            if (control is not MicTestPanel)
            {
                ApplyThemeRecursive(control, palette);
            }
        }
    }

    private static SettingsStack Stack() => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 1,
        Dock = DockStyle.Top,
        Margin = Padding.Empty,
        Padding = Padding.Empty,
        ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) },
    };

    private void Add(TableLayoutPanel stack, Control control)
    {
        SuspendForBuild(stack);
        var row = stack.RowCount++;
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        stack.Controls.Add(control, 0, row);
    }

    private SettingsStack Card(TableLayoutPanel page, string title)
    {
        // Win11 Settings 风格：分组标题轻巧置顶于圆角卡片上方，卡片内部自带圆角描边与行间分割线。
        var heading = TextLabel(title, 9.5f, bold: true, MessageTone.Primary);
        heading.Margin = new Padding(2, 4, 0, 6);
        Add(page, heading);

        var card = Stack();
        card.IsCard = true;
        card.DrawRowDividers = true;
        card.Padding = new Padding(18, 10, 18, 10);
        card.Margin = new Padding(0, 0, 0, 14);
        Add(page, card);
        return card;
    }

    private WrapLabel TextLabel(string text, float size, bool bold = false, MessageTone tone = MessageTone.Primary)
    {
        var label = new WrapLabel { Text = text };
        StyleLabel(label, tone, size, bold);
        return label;
    }

    private void StyleLabel(Label label, MessageTone tone, float size = 9f, bool bold = false)
    {
        label.AutoSize = true;
        label.Dock = DockStyle.Top;
        label.Margin = new Padding(0, 3, 0, 5);
        label.Font = UiFonts.Get(size, bold);
        SetLabelTone(label, tone);
    }

    private static void StyleButton(FluentButton button, string text, bool primary = false)
    {
        button.Text = text;
        button.Kind = primary ? FluentButtonKind.Primary : FluentButtonKind.Secondary;
    }

    private static FlowLayoutPanel ButtonRow(params Button[] buttons)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 2),
        };
        row.Controls.AddRange(buttons);
        return row;
    }

    private void AddField(TableLayoutPanel card, string title, string description, Control editor, bool fullWidth = false)
    {
        // 按控件类型设定舒适且克制的视觉宽度：开关 44、数值 112、按钮 140、主键 160、滑块 210、常规下拉 230。
        var width = editor switch
        {
            FluentToggleSwitch => 44,
            NumericUpDown => 112,
            FluentButton => 140,
            TextBox => 160,
            FluentSlider => 210,
            _ => 230,
        };
        var heading = new Label { Text = title, Font = UiFonts.Get(9.5f, true), ForeColor = _theme.TextPrimary };
        var hint = new Label { Text = description, Font = UiFonts.Get(8.75f), ForeColor = _theme.TextSecondary };
        Add(card, new SettingsField(heading, hint, editor, fullWidth, width));
    }

    private void AddToggleField(TableLayoutPanel card, string title, string description, FluentToggleSwitch toggle)
    {
        toggle.Text = "";
        toggle.AccessibleName = title;
        AddField(card, title, description, toggle, fullWidth: false);
    }

    private static void ConfigureNumber(NumericUpDown number, decimal min, decimal max, int decimals, decimal step)
    {
        number.DecimalPlaces = decimals;
        number.Minimum = min;
        number.Maximum = max;
        number.Increment = step;
    }

    private static void ConfigureSlider(FluentSlider slider, decimal min, decimal max, int decimals, decimal step, Func<decimal, string> format)
    {
        slider.DecimalPlaces = decimals;
        slider.Minimum = min;
        slider.Maximum = max;
        slider.Increment = step;
        slider.FormatValue = format;
    }

    private static void SetNumberValue(NumericUpDown number, double value)
    {
        var clamped = double.IsFinite(value) ? value : (double)number.Minimum;
        var rounded = Math.Round((decimal)Math.Clamp(clamped, (double)number.Minimum, (double)number.Maximum), number.DecimalPlaces, MidpointRounding.AwayFromZero);
        number.Value = Math.Clamp(rounded, number.Minimum, number.Maximum);
    }

    private static void SetSliderValue(FluentSlider slider, double value)
    {
        var clamped = double.IsFinite(value) ? value : (double)slider.Minimum;
        var rounded = Math.Round((decimal)Math.Clamp(clamped, (double)slider.Minimum, (double)slider.Maximum), slider.DecimalPlaces, MidpointRounding.AwayFromZero);
        slider.Value = Math.Clamp(rounded, slider.Minimum, slider.Maximum);
    }

    private static void ConfigureCombo<T>(ComboBox combo, T[] items, Func<object, string> display) where T : notnull
    {
        combo.DropDownStyle = ComboBoxStyle.DropDownList;
        combo.FormattingEnabled = true;
        foreach (var item in items) combo.Items.Add(item);
        combo.Format += (_, args) => { if (args.ListItem is not null) args.Value = display(args.ListItem); };
    }

    private void AddDisclosure(TableLayoutPanel parent, string title, TableLayoutPanel content)
    {
        var toggle = new FluentDisclosureButton(title);
        content.Visible = false;
        toggle.Click += (_, _) =>
        {
            void ToggleCore()
            {
                parent.SuspendLayout();
                try
                {
                    content.Visible = !content.Visible;
                    toggle.Expanded = content.Visible;
                }
                finally
                {
                    parent.ResumeLayout(performLayout: true);
                }
                ConvergeActivePageLayout();
            }

            if (Visible && _pageHost.IsHandleCreated) WithRedrawFrozen(_pageHost, ToggleCore);
            else ToggleCore();
        };
        Add(parent, toggle);
        Add(parent, content);
    }

    private void ShowDownloadDetails()
    {
        using var dialog = new Form
        {
            Text = L10n.T("下载诊断详情"),
            AutoScaleMode = AutoScaleMode.Dpi,
            AutoScaleDimensions = new SizeF(96f, 96f),
            ClientSize = new Size(640, 440),
            MinimumSize = new Size(420, 300),
            StartPosition = FormStartPosition.CenterParent,
            Font = Font,
            BackColor = _theme.WindowBack,
            ForeColor = _theme.TextPrimary,
            MinimizeBox = false,
            MaximizeBox = true,
        };
        dialog.HandleCreated += (_, _) => FluentSettingsTheme.ApplyTitleBar(dialog, _theme);
        dialog.Load += (_, _) =>
        {
            var area = Screen.FromControl(dialog).WorkingArea;
            var min = dialog.LogicalToDeviceUnits(new Size(420, 300));
            var (size, fittedMin) = WindowFit.Fit(dialog.Size, min, area);
            dialog.MinimumSize = fittedMin;
            dialog.Bounds = new Rectangle(WindowFit.Center(size, area), size);
        };
        var text = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Dock = DockStyle.Fill,
            Font = _monoFont ?? Font,
            BackColor = _theme.InputBack,
            ForeColor = _theme.InputText,
            Text = _downloadDetails.Replace("\n", Environment.NewLine),
        };
        dialog.Controls.Add(text);
        dialog.ShowDialog(this); // 标准文本框支持 Ctrl+A / Ctrl+C；不自动覆盖剪贴板。
    }

    private static void OpenLocalFolder(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true }); }
        catch (Exception error) { AppLog.Error("ui", "打开诊断目录失败", error); }
    }

    private void WireDraftEvents(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            switch (control)
            {
                case TextBox text when !text.ReadOnly:
                    text.TextChanged += (_, _) => ScheduleRefreshDirtyState();
                    break;
                case ComboBox combo:
                    combo.SelectedIndexChanged += (_, _) =>
                    {
                        if (!ReferenceEquals(combo, _micDeviceCombo) || !_populatingMicChoices) RefreshDirtyState();
                    };
                    break;
                case CheckBox check:
                    check.CheckedChanged += (_, _) => RefreshDirtyState();
                    break;
                case FluentNumericUpDown fluentNum:
                    fluentNum.ValueChanged += (_, _) => RefreshDirtyState();
                    fluentNum.EditedTextChanged += (_, _) => ScheduleRefreshDirtyState();
                    continue; // 不递归进入内部 UpDownEdit，避免键入期间误触发 Value 校验重置文本
                case NumericUpDown number:
                    number.ValueChanged += (_, _) => RefreshDirtyState();
                    continue;
                case FluentSlider slider:
                    slider.ValueChanged += (_, _) => ScheduleRefreshDirtyState();
                    break;
            }
            WireDraftEvents(control);
        }
    }

    private static decimal ReadNumericValue(FluentNumericUpDown field, bool commitEdits) =>
        commitEdits ? field.Value : field.UncommittedValue;

    internal AppConfig BuildDraft(bool commitEdits = true)
    {
        var draft = _loadedConfig.Clone();
        draft.Asr.LanguageValue = (AsrLanguage)(_languageCombo.SelectedItem ?? AsrLanguage.Auto);
        draft.Asr.IdleUnloadMinutes = (int)ReadNumericValue(_idleUnloadField, commitEdits);
        draft.Asr.PreviewWindowSeconds = (int)ReadNumericValue(_previewWindowField, commitEdits);
        draft.Asr.PreloadOnLaunch = _preloadCheck.Checked;
        draft.Audio.InputDevice = (_micDeviceCombo.SelectedItem as MicChoice)?.Value ?? AudioConfig.Auto;
        draft.Audio.KeepWarm = _micKeepWarmCheck.Checked;
        draft.UI.Opacity = (double)_opacityField.Value;
        draft.UI.InterfaceLanguageValue = (AppLanguage)(_interfaceLanguageCombo.SelectedItem ?? AppLanguage.Zh);
        draft.UI.HudPositionValue = (HudPlacement)(_hudPositionCombo.SelectedItem ?? HudPlacement.BottomCenter);
        draft.UI.ReadySound = _readySoundCheck.Checked;
        var modifiers = new List<string>();
        if (_modCtrl.Checked) modifiers.Add("ctrl");
        if (_modAlt.Checked) modifiers.Add("alt");
        if (_modShift.Checked) modifiers.Add("shift");
        if (_modWin.Checked) modifiers.Add("win");
        var key = _hotkeyKey.Text.Trim().ToLowerInvariant();
        if (ModifierHotkeys.IsModifierOnlyKey(key)) modifiers.Clear();
        draft.Hotkey = new HotkeyConfig
        {
            Key = key,
            Modifiers = modifiers,
            ModeValue = (HotkeyMode)(_hotkeyModeCombo.SelectedItem ?? HotkeyMode.Hold),
        };
        draft.Llm = new LlmConfig
        {
            Enabled = _llmEnabledCheck.Checked,
            BaseUrl = _llmBaseUrlField.Text.Trim(),
            Model = _llmModelField.Text.Trim(),
            Temperature = (double)_llmTemperatureField.Value,
            MaxTokens = (int)ReadNumericValue(_llmMaxTokensField, commitEdits),
            Timeout = (double)ReadNumericValue(_llmTimeoutField, commitEdits),
            Stream = _llmStreamCheck.Checked,
            TraceLog = _llmTraceLogCheck.Checked,
            TraceLogPath = _llmTraceLogPathField.Text.Trim(),
        };
        draft.Vocabulary = BuildVocabularyDraft();
        draft.Assist = BuildAssistDraft(commitEdits);
        return draft;
    }

    internal bool HasUnsavedChanges
    {
        get
        {
            FlushPendingDirtyRefresh();
            return _dirty;
        }
    }

    /// <summary>文本输入与滑块拖动采用 150ms 防抖：首次从干净态进入编辑时即时点亮保存按钮，连续键入期间合并克隆与序列化开销。</summary>
    private void ScheduleRefreshDirtyState()
    {
        if (_loading || _saving) return;
        _dirtyCheckPending = true;
        if (!IsHandleCreated || !_dirty)
        {
            FlushPendingDirtyRefresh();
            return;
        }
        _dirtyDebounceTimer.Stop();
        _dirtyDebounceTimer.Start();
    }

    internal void FlushPendingDirtyRefresh()
    {
        if (!_dirtyCheckPending) return;
        _dirtyDebounceTimer.Stop();
        _dirtyCheckPending = false;
        RefreshDirtyState();
    }

    private void RefreshDirtyState()
    {
        if (_loading || _saving) return;
        _dirtyDebounceTimer.Stop();
        _dirtyCheckPending = false;
        _loadedConfigJson ??= JsonSerializer.Serialize(_loadedConfig);
        _dirty = JsonSerializer.Serialize(BuildDraft(commitEdits: false)) != _loadedConfigJson
            || _llmApiKeyField.Text != _loadedApiKey
            || _assistApiKeyField.Text != _loadedAssistApiKey
            || _startupCheck.Checked != _loadedStartup;
        _saveRecognitionButton.Enabled = _discardButton.Enabled = _dirty;
        _generalMessage.Text = _dirty ? L10n.T("有未保存的更改") : L10n.T("所有更改已保存");
        SetLabelTone(_generalMessage, _dirty ? MessageTone.Accent : MessageTone.Muted);
        UpdateAssistSharedSummary();
    }

    internal void DiscardChanges()
    {
        StopHotkeyRecording();
        _dirtyDebounceTimer.Stop();
        _dirtyCheckPending = false;
        _dirty = false;
        LoadEditableContent(_loadedConfig);
        OnPreviewHudOpacity?.Invoke(_loadedConfig.UI.Opacity);
    }

    internal async Task HandleSaveAll()
    {
        FlushPendingDirtyRefresh();
        if (_saving || (OnSaveAll is null && OnSaveRecognition is null)) return;
        StopHotkeyRecording();
        _vocabularyGrid.EndEdit(); // 正在编辑的单元格先提交，保存的就是用户看到的内容
        var draft = BuildDraft();
        if (!HotkeyService.IsSupportedKey(draft.Hotkey.Key)
            || (!ModifierHotkeys.IsModifierOnlyKey(draft.Hotkey.Key) && draft.Hotkey.Modifiers.Count == 0))
        {
            ShowSettingsPage(SetupTab.Hotkey);
            SetMessage(_generalMessage, L10n.T("请录制有效快捷键；组合键至少需要一个修饰键。"), MessageTone.Danger);
            return;
        }
        if (draft.Assist.Enabled && draft.Assist.TriggerValue == AssistTrigger.DedicatedHotkey)
        {
            if (!HotkeyService.IsSupportedKey(draft.Assist.Hotkey.Key)
                || (!ModifierHotkeys.IsModifierOnlyKey(draft.Assist.Hotkey.Key) && draft.Assist.Hotkey.Modifiers.Count == 0))
            {
                ShowSettingsPage(SetupTab.Assist);
                SetMessage(_generalMessage, L10n.T("请为改写与回复设置有效的专属快捷键；组合键至少需要一个修饰键。"), MessageTone.Danger);
                return;
            }
            if (draft.Assist.Hotkey.ConflictsWith(draft.Hotkey))
            {
                ShowSettingsPage(SetupTab.Assist);
                SetMessage(_generalMessage, L10n.F("独立热键不能与主听写热键（{0}）冲突。", draft.Hotkey.DisplayString), MessageTone.Danger);
                return;
            }
        }
        var startup = _startupCheck.Checked;
        var startupChanged = startup != _loadedStartup;
        var languageNeedsRestart = draft.UI.InterfaceLanguageValue != L10n.Current;
        var apiKey = _llmApiKeyField.Text;
        string? newKey = apiKey == _loadedApiKey ? null : apiKey;
        var assistApiKey = _assistApiKeyField.Text;
        string? newAssistKey = assistApiKey == _loadedAssistApiKey ? null : assistApiKey;
        _saving = true;
        _pageHost.Enabled = _saveRecognitionButton.Enabled = _discardButton.Enabled = false;
        SetMessage(_generalMessage, L10n.T("保存中..."), MessageTone.Muted);
        try
        {
            if (OnSaveAll is not null)
                await OnSaveAll(draft, newKey, newAssistKey).ConfigureAwait(true);
            else
                await OnSaveRecognition!(draft, newKey).ConfigureAwait(true);
            SetLoadedConfig(draft.Clone());
            _loadedApiKey = apiKey;
            _loadedAssistApiKey = assistApiKey;
            // 先保存并应用配置，之后才改变自启；拒绝保存不会偷偷改变注册表。
            var startupOk = !startupChanged || StartupRegistration.SetEnabled(startup);
            _loadedStartup = StartupRegistration.IsEnabled;
            _startupCheck.Checked = _loadedStartup;
            _dirty = false;
            _restartLanguageButton.Visible = languageNeedsRestart && OnRestartApplication is not null;
            SetMessage(_generalMessage, !startupOk ? L10n.T("设置已保存，但开机自启更新失败，请重试。")
                : languageNeedsRestart ? L10n.T("界面语言已保存。点击「立即重启」使全部界面文本生效。")
                : L10n.T("设置已保存并生效。"), startupOk ? MessageTone.Success : MessageTone.Danger);
        }
        catch (Exception error)
        {
            AppLog.Warn("ui", $"设置保存失败：{error.GetType().Name}");
            SetMessage(_generalMessage, L10n.F("保存失败：{0}", error.Message), MessageTone.Danger);
        }
        finally
        {
            _saving = false;
            _pageHost.Enabled = true;
            _saveRecognitionButton.Enabled = _discardButton.Enabled = _dirty;
        }
    }
}
