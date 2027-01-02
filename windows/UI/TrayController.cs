using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;

namespace VoiceTyper.UI;

/// <summary>
/// 系统托盘图标 + 上下文菜单（含状态展示、快捷设置、开机自启与关于）。所有方法必须在 UI 线程调用。
/// </summary>
internal sealed class TrayController : IDisposable
{
    public Action? OnOpenSetup;
    public Action? OnQuit;
    /// <summary>用户点击"暂停听写"菜单项。由调用方决定实际是否切换（托盘只负责发出请求）。</summary>
    public Action? OnTogglePause;
    /// <summary>用户点击"复制上一次识别结果"。</summary>
    public Action? OnCopyLastResult;
    public Action? OnOpenRecognitionHistory;
    public Action? OnOpenOnboarding;
    public Action? OnCheckForUpdates;
    public Func<AppConfig>? CurrentSettings;
    public Func<bool>? CanChangeSettings;
    public Action<AsrLanguage>? OnChangeLanguage;
    public Action<string>? OnChangeInput;
    public Func<bool>? IsLlmConfigured;
    public Action<bool>? OnChangeCorrection;
    public Func<bool>? IsAssistConfigured;
    public Action<bool>? OnChangeAssist;
    /// <summary>返回后台已缓存的可用麦克风列表（不阻塞右键菜单展开）。</summary>
    public Func<System.Collections.Generic.IReadOnlyList<(string Id, string Name)>>? GetCachedInputDevices;
    /// <summary>触发后台异步刷新麦克风列表，供下次打开菜单时呈现最新设备。</summary>
    public Action? OnRefreshInputDevices;

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _hotkeyItem;
    private readonly ToolStripMenuItem _engineItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _copyLastItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _languageItem;
    private readonly ToolStripMenuItem _inputItem;
    private readonly ToolStripMenuItem _correctionItem;
    private readonly ToolStripMenuItem _assistItem;
    private Icon? _currentIcon;
    private AppState _lastState = AppState.Booting;
    private readonly Icon _appIcon;
    /// <summary>最近一次气泡的点击动作；气泡是低频通知，点击后即清空，不区分多个气泡的竞态。</summary>
    private Action? _balloonClickAction;

    public TrayController()
    {
        _appIcon = LoadAppIcon();

        _menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
        };

        _statusItem = new ToolStripMenuItem(L10n.T("启动中")) { Enabled = false };
        _hotkeyItem = new ToolStripMenuItem(L10n.F("热键：{0}", "-")) { Enabled = false };
        _engineItem = new ToolStripMenuItem(L10n.F("引擎：{0}", L10n.T("检查中"))) { Enabled = false };

        var setupItem = new ToolStripMenuItem(L10n.T("设置..."));
        setupItem.Click += (_, _) => OnOpenSetup?.Invoke();

        _pauseItem = new ToolStripMenuItem(L10n.T("暂停听写")) { CheckOnClick = false };
        _pauseItem.Click += (_, _) => OnTogglePause?.Invoke();

        // 粘贴按键发出去不代表目标应用真的收下了文字；这是识别结果的最后一道找回手段。尚无结果时置灰。
        _copyLastItem = new ToolStripMenuItem(L10n.T("复制上一次识别结果")) { Enabled = false };
        _copyLastItem.Click += (_, _) => OnCopyLastResult?.Invoke();

        var historyItem = new ToolStripMenuItem(L10n.T("近期识别历史..."));
        historyItem.Click += (_, _) => OnOpenRecognitionHistory?.Invoke();

        _languageItem = new ToolStripMenuItem(L10n.T("识别语言"));
        foreach (var language in Enum.GetValues<AsrLanguage>())
        {
            var item = new ToolStripMenuItem(language.DisplayName()) { Tag = language };
            item.Click += (_, _) => OnChangeLanguage?.Invoke(language);
            _languageItem.DropDownItems.Add(item);
        }
        _inputItem = new ToolStripMenuItem(L10n.T("麦克风"));
        AddInputPolicy(L10n.T("自动选择"), AudioConfig.Auto);
        AddInputPolicy(L10n.T("跟随系统默认"), AudioConfig.System);
        _inputItem.DropDownItems.Add(new ToolStripSeparator());
        _inputItem.DropDownItems.Add(L10n.T("选择指定设备..."), null, (_, _) => OnOpenSetup?.Invoke());
        _correctionItem = new ToolStripMenuItem(L10n.T("智能校对"));
        _correctionItem.Click += (_, _) =>
        {
            if (CurrentSettings?.Invoke() is { } config) OnChangeCorrection?.Invoke(!config.Llm.Enabled);
        };
        _assistItem = new ToolStripMenuItem(L10n.T("改写与回复"));
        _assistItem.Click += (_, _) =>
        {
            if (CurrentSettings?.Invoke() is { } config) OnChangeAssist?.Invoke(!config.Assist.Enabled);
        };

        _startupItem = new ToolStripMenuItem(L10n.T("开机自启")) { CheckOnClick = true };
        _startupItem.Checked = StartupRegistration.IsEnabled;
        _startupItem.Click += (_, _) =>
        {
            if (!StartupRegistration.SetEnabled(_startupItem.Checked))
            {
                // 写失败：勾选状态恢复为注册表真实值，两个入口读取同一状态源。
                _startupItem.Checked = StartupRegistration.IsEnabled;
            }
        };

        // 自启状态可能在别处（设置页）被改过：每次展开菜单时以注册表为准，而不是沿用构造时读到的值。
        _menu.Opening += (_, _) =>
        {
            _startupItem.Checked = StartupRegistration.IsEnabled;
            if (CurrentSettings?.Invoke() is not { } config) return;
            var enabled = CanChangeSettings?.Invoke() ?? false;
            _languageItem.Enabled = _correctionItem.Enabled = _assistItem.Enabled = enabled;
            var llmConfigured = IsLlmConfigured?.Invoke() ?? false;
            _correctionItem.Checked = config.Llm.Enabled;
            _correctionItem.Text = !config.Llm.Enabled && !llmConfigured
                ? L10n.T("智能校对（在设置中配置）")
                : (config.Llm.Enabled && config.Llm.TraceLog
                    ? L10n.T("智能校对（记录中）")
                    : L10n.T("智能校对"));
            var assistConfigured = IsAssistConfigured?.Invoke() ?? false;
            _assistItem.Checked = config.Assist.Enabled;
            _assistItem.Text = !config.Assist.Enabled && !assistConfigured
                ? L10n.T("改写与回复（在设置中配置）")
                : L10n.T("改写与回复");
            foreach (ToolStripMenuItem item in _languageItem.DropDownItems)
                item.Checked = (AsrLanguage)item.Tag! == config.Asr.LanguageValue;
            RebuildInputMenu(config.Audio.InputDevice, enabled);
            OnRefreshInputDevices?.Invoke();
        };

        var onboardingItem = new ToolStripMenuItem(L10n.T("使用引导..."));
        onboardingItem.Click += (_, _) => OnOpenOnboarding?.Invoke();

        var updateItem = new ToolStripMenuItem(L10n.T("检查更新..."));
        updateItem.Click += (_, _) => OnCheckForUpdates?.Invoke();

        var aboutItem = new ToolStripMenuItem(L10n.F("关于 {0}", "VoiceTyper"));
        aboutItem.Click += (_, _) => ShowAbout();

        var quitItem = new ToolStripMenuItem(L10n.T("退出"));
        quitItem.Click += (_, _) => OnQuit?.Invoke();

        _menu.Items.AddRange(new ToolStripItem[]
        {
            _statusItem,
            _hotkeyItem,
            _engineItem,
            new ToolStripSeparator(),
            setupItem,
            _pauseItem,
            _languageItem,
            _inputItem,
            _correctionItem,
            _assistItem,
            _copyLastItem,
            historyItem,
            new ToolStripSeparator(),
            _startupItem,
            onboardingItem,
            updateItem,
            aboutItem,
            new ToolStripSeparator(),
            quitItem,
        });

        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = $"VoiceTyper {AppConstants.Version}",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _notifyIcon.MouseClick += OnTrayClick;
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            var action = _balloonClickAction;
            _balloonClickAction = null;
            action?.Invoke();
        };
    }

    private void AddInputPolicy(string label, string policy)
    {
        var item = new ToolStripMenuItem(label) { Tag = policy };
        item.Click += (_, _) => OnChangeInput?.Invoke(policy);
        _inputItem.DropDownItems.Add(item);
    }

    private void RebuildInputMenu(string selectedDevice, bool enabled)
    {
        // ToolStripItemCollection.Clear() 不会释放项对象，反复右键打开托盘菜单会持续泄漏。
        var stale = new ToolStripItem[_inputItem.DropDownItems.Count];
        _inputItem.DropDownItems.CopyTo(stale, 0);
        _inputItem.DropDownItems.Clear();
        foreach (var item in stale) item.Dispose();
        AddInputPolicy(L10n.T("自动选择"), AudioConfig.Auto);
        AddInputPolicy(L10n.T("跟随系统默认"), AudioConfig.System);

        var devices = GetCachedInputDevices?.Invoke();
        bool matchedDevice = string.Equals(selectedDevice, AudioConfig.Auto, StringComparison.OrdinalIgnoreCase)
            || string.Equals(selectedDevice, AudioConfig.System, StringComparison.OrdinalIgnoreCase);

        if (devices is { Count: > 0 })
        {
            _inputItem.DropDownItems.Add(new ToolStripSeparator());
            foreach (var (id, name) in devices)
            {
                var devItem = new ToolStripMenuItem(name)
                {
                    Tag = id,
                    Enabled = enabled,
                    Checked = string.Equals(id, selectedDevice, StringComparison.OrdinalIgnoreCase),
                };
                if (devItem.Checked) matchedDevice = true;
                devItem.Click += (_, _) => OnChangeInput?.Invoke(id);
                _inputItem.DropDownItems.Add(devItem);
            }
        }
        if (!matchedDevice && !string.IsNullOrWhiteSpace(selectedDevice))
        {
            _inputItem.DropDownItems.Add(new ToolStripSeparator());
            _inputItem.DropDownItems.Add(new ToolStripMenuItem(L10n.T("指定设备（未连接）"))
            {
                Enabled = false,
                Checked = true,
            });
        }

        foreach (ToolStripItem item in _inputItem.DropDownItems)
        {
            if (item is ToolStripMenuItem choice && choice.Tag is string policy)
            {
                choice.Enabled = enabled;
                choice.Checked = string.Equals(policy, selectedDevice, StringComparison.OrdinalIgnoreCase);
            }
        }
        _inputItem.DropDownItems.Add(new ToolStripSeparator());
        _inputItem.DropDownItems.Add(L10n.T("选择指定设备..."), null, (_, _) => OnOpenSetup?.Invoke());
    }

    /// <summary>是否已有可复制的识别结果（菜单项可用状态）。</summary>
    public void SetLastResultAvailable(bool available) => _copyLastItem.Enabled = available;

    /// <summary>
    /// 短暂气泡通知（模型下载完成 / 放弃自动重试这类用户在别处看不到结果的事件）。
    /// 受系统「通知设置」约束：被禁用时静默无效果，调用方不需要补救。
    /// <paramref name="onClick"/>：用户点击气泡时执行（例如打开设置页的对应页面），随后自动清空。
    /// </summary>
    public void ShowBalloonTip(string title, string message, ToolTipIcon icon, Action? onClick = null)
    {
        _balloonClickAction = onClick;
        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.BalloonTipIcon = icon;
        _notifyIcon.ShowBalloonTip(4000);
    }

    public void Update(AppStateInfo info, string hotkeyDisplay, string engineStatus)
    {
        // 下载期间本方法每 200ms 被调一次：文本有变化才真正赋值——ToolStripItem.Text 与
        // NotifyIcon.Text 的 setter 不保证短路相同值，NotifyIcon 每次赋值更是一次系统调用。
        SetTextIfChanged(_statusItem, info.MenuTitle);
        SetTextIfChanged(_hotkeyItem, L10n.F("热键：{0}", hotkeyDisplay));
        SetTextIfChanged(_engineItem, L10n.F("引擎：{0}", engineStatus));
        SetTextIfChanged(_pauseItem, info.State == AppState.Paused ? L10n.T("恢复听写") : L10n.T("暂停听写"));
        var pauseEnabled = info.State is not (AppState.Booting or AppState.SetupRequired);
        if (_pauseItem.Enabled != pauseEnabled) _pauseItem.Enabled = pauseEnabled;

        if (info.State != _lastState)
        {
            _lastState = info.State;
            ApplyStateIcon(info.State);
        }

        var tooltip = $"VoiceTyper · {info.MenuTitle} · {hotkeyDisplay}";
        if (tooltip.Length > 63) tooltip = tooltip[..62] + "…";
        if (_notifyIcon.Text != tooltip) _notifyIcon.Text = tooltip;
    }

    private static void SetTextIfChanged(ToolStripItem item, string text)
    {
        if (item.Text != text) item.Text = text;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _currentIcon?.Dispose();
        _appIcon.Dispose();
    }

    private void OnTrayClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            OnOpenSetup?.Invoke();
        }
    }

    private void ShowAbout()
    {
        var openGithub = new TaskDialogButton(L10n.T("打开 GitHub 项目主页"));
        var okButton = TaskDialogButton.OK;
        var page = new TaskDialogPage
        {
            Caption = L10n.F("关于 {0}", "VoiceTyper"),
            Heading = $"VoiceTyper {AppConstants.Version}",
            Text = L10n.T("本地优先的离线语音输入工具：支持离线听写、改写与回复，录音与识别完全在本机完成，绝不上传音频。"),
            Icon = TaskDialogIcon.Information,
            Buttons = { openGithub, okButton },
            DefaultButton = okButton,
            AllowCancel = true,
        };
        var result = TaskDialog.ShowDialog(page);
        if (ReferenceEquals(result, openGithub))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppConstants.RepositoryUrl,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                AppLog.Warn("ui", $"打开 GitHub 项目主页失败: {ex.Message}");
            }
        }
    }

    private void ApplyStateIcon(AppState state)
    {
        try
        {
            // 空闲态直接用品牌图标；其余状态在品牌图标右下角叠一个状态点。
            // 不再整体换成自绘的浅色麦克风：浅色任务栏上它几乎看不见，品牌图标也就此消失。
            if (BadgeColor(state) is not { } badge)
            {
                _notifyIcon.Icon = _appIcon;
                _currentIcon?.Dispose();
                _currentIcon = null;
                return;
            }
            var icon = RenderBadgedIcon(_appIcon, badge);
            _notifyIcon.Icon = icon;
            _currentIcon?.Dispose();
            _currentIcon = icon;
        }
        catch (Exception ex)
        {
            AppLog.Debug("ui", $"生成状态图标失败，回落到主图标: {ex.Message}");
            _notifyIcon.Icon = _appIcon;
        }
    }

    /// <summary>状态点颜色；null 表示该状态不画状态点（空闲）。</summary>
    internal static Color? BadgeColor(AppState state) => state switch
    {
        AppState.Recording => Color.FromArgb(255, 230, 64, 60),
        AppState.Recognizing => Color.FromArgb(255, 240, 180, 30),
        AppState.Inserting => Color.FromArgb(255, 240, 130, 30),
        AppState.Error => Color.FromArgb(255, 220, 50, 50),
        AppState.SetupRequired => Color.FromArgb(255, 240, 170, 0),
        AppState.ModelMissing or AppState.DownloadingModel => Color.FromArgb(255, 230, 140, 30),
        AppState.ModelLoading or AppState.Booting => Color.FromArgb(255, 160, 160, 160),
        AppState.Paused => Color.FromArgb(255, 150, 150, 155),
        _ => null,
    };

    /// <summary>以系统托盘图标尺寸重绘品牌图标并叠加状态点。返回的 <see cref="Icon"/> 归调用方释放。</summary>
    private static Icon RenderBadgedIcon(Icon baseIcon, Color badge)
    {
        var size = SystemInformation.SmallIconSize;
        using var sized = new Icon(baseIcon, size);
        using var bmp = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.DrawIcon(sized, new Rectangle(Point.Empty, size));

            var diameter = Math.Max(7f, size.Width * 0.5f);
            var dotRect = new RectangleF(size.Width - diameter - 0.5f, size.Height - diameter - 0.5f, diameter, diameter);
            using var dotBrush = new SolidBrush(badge);
            using var dotPen = new Pen(Color.FromArgb(220, 30, 30, 32), Math.Max(1f, size.Width / 16f));
            g.FillEllipse(dotBrush, dotRect);
            g.DrawEllipse(dotPen, dotRect);
        }
        return IconFromBitmap(bmp);
    }

    private static Icon IconFromBitmap(Bitmap bmp)
    {
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            NativeIconCleanup.DestroyIcon(hIcon);
        }
    }

    /// <summary>找不到 icon.ico 时的兜底图标：简化的麦克风，不带状态点。</summary>
    private static Icon RenderFallbackIcon()
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var micBrush = new SolidBrush(Color.FromArgb(220, 235, 235, 240));
            using var stand = new Pen(Color.FromArgb(220, 235, 235, 240), 2.4f);

            var capRect = new RectangleF(11f, 5f, 10f, 14f);
            g.FillRoundedRectangle(micBrush, capRect, 5f);
            g.DrawLine(stand, 16f, 20f, 16f, 25f);
            g.DrawLine(stand, 11f, 25f, 21f, 25f);
            g.DrawArc(stand, 7f, 11f, 18f, 14f, 0, 180);
        }
        return IconFromBitmap(bmp);
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrEmpty(asmDir))
            {
                var path = Path.Combine(asmDir, "Assets", "icon.ico");
                if (File.Exists(path)) return new Icon(path);
            }
        }
        catch { }

        return RenderFallbackIcon();
    }
}

internal static class NativeIconCleanup
{
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);
}

internal static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics g, Brush brush, RectangleF rect, float radius)
    {
        using var path = BuildRoundedPath(rect, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRectangle(this Graphics g, Pen pen, RectangleF rect, float radius)
    {
        using var path = BuildRoundedPath(rect, radius);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath BuildRoundedPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
