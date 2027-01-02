using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

/// <summary>
/// 改写与回复结果（回复 / 只读 / 不确定 / 截断改写）的 Fluent 2 Dark 结果卡片：
/// - 与低调紧凑的过程态预览浮窗 <see cref="RecordingHud"/> 解耦：采用 11pt 高对比柔白正文、1.45× 舒展行距、6pt 段距、
///   圆角深炭阅读容器（<see cref="FluentReadingViewport"/>）与无箭头极细覆盖式胶囊滚动条；
/// - 三档自适应宽（460 / 560 / 640 DIP，NearCursor 放宽至 560 DIP）与屏幕工作区 52% 动态高度上限（最高 560 DIP），
///   让绝大多数结果一屏完整展示无需滚动；
/// - 保持完全不透明（非 <c>WS_EX_LAYERED</c>）以直享 Win11 原生 DWM 平滑圆角与阴影，Win10 自动回退 Region 圆角双层描边；
/// - 保持 <c>WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE</c> 不抢前台焦点，不加 <c>WS_EX_TRANSPARENT</c> 以支持滚轮、划选与点击关闭；
/// - 出卡前结果已由控制器暂存剪贴板，关窗后才启动 30s 剪贴板自动恢复倒计时；按 <c>Esc</c>、在 <c>enterArmed</c> 时按 <c>Enter</c>、
///   点击 <c>×</c> 或外部按 <c>Ctrl+V</c> 粘贴均会自动关窗；
/// - 独立于 <see cref="RecordingHud"/>，零触碰既有点击穿透与 <c>HudCornerStrategyTests</c> 不变量。
/// 所有方法必须在 UI 线程调用。
/// </summary>
internal sealed class ResultCardForm : Form
{
    private const int RegionCornerRadiusDip = 10;

    // ─── Fluent Design 2 Dark 语义色板（与 RecordingHud 视觉同源）─────────
    private static readonly Color SurfaceTop = Color.FromArgb(42, 43, 48);
    private static readonly Color SurfaceBottom = Color.FromArgb(28, 29, 33);
    private static readonly Color AssistAccent = Color.FromArgb(177, 123, 255);
    private static readonly Color TitleTextColor = Color.FromArgb(220, 224, 234);
    private static readonly Color SecondaryTextColor = Color.FromArgb(148, 152, 164);

    public Action<ResultCardDismissReason>? OnDismissRequested;
    /// <summary>点击头部「复制」按钮时调用，返回是否成功写入剪贴板。</summary>
    public Func<string, bool>? OnCopyRequested;
    /// <summary>卡片经由点击「复制」按钮更新复制状态时通知协调器更新全局热键过滤器。</summary>
    public Action<bool>? OnCopiedStateChanged;
    private ResultCardTelemetry? _activeTelemetry;

    private readonly FluentReadingViewport _readingViewport;
    private readonly CardCopyButton _copyButton;
    private readonly CardCloseButton _closeButton;
    private readonly System.Windows.Forms.Timer _copyResetTimer = new() { Interval = 1500 };
    private readonly Font _titleFont;
    private readonly Font _countFont;
    private readonly Font _keycapKeyFont;
    private readonly Font _keycapActionFont;
    private readonly StringFormat _titleFormat;
    private readonly StringFormat _measureFormat;

    private string _titleText = L10n.T("回复 · 已复制");
    private string _countText = "";
    private string _currentText = "";
    private ResultCardKeycapKind _keycapKind = ResultCardKeycapKind.EnterOrEscClose;
    private bool _enterArmed = true;
    private bool _copied;
    private bool _useDwmRoundCorners;
    private bool _isDragging;
    private Point _dragStartScreen;
    private Point _dragStartLocation;
    private Point? _lastAnchorPoint;
    private HudPlacement _placement = HudPlacement.BottomCenter;

    public bool IsCardVisible => Visible;
    public bool IsEnterArmed => _enterArmed;
    public bool IsCopied => _copied;

    public ResultCardForm(UIConfig config)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = SystemInformation.HighContrast ? SystemColors.Window : SurfaceBottom;
        ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : TitleTextColor;
        _placement = config.HudPositionValue;

        _titleFont = UiFonts.Get(9.5f, bold: true);
        _countFont = new Font("Consolas", 8.5f, FontStyle.Regular);
        _keycapKeyFont = UiFonts.Get(8.0f, bold: true);
        _keycapActionFont = UiFonts.Get(8.25f);

        _titleFormat = (StringFormat)StringFormat.GenericDefault.Clone();
        _titleFormat.Trimming = StringTrimming.EllipsisCharacter;
        _titleFormat.FormatFlags |= StringFormatFlags.NoWrap;
        _titleFormat.LineAlignment = StringAlignment.Center;

        _measureFormat = (StringFormat)StringFormat.GenericTypographic.Clone();
        _measureFormat.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;

        _copyButton = new CardCopyButton
        {
            AccessibleName = L10n.T("复制"),
        };
        _copyButton.Click += (_, _) => HandleCopyClicked();
        _copyResetTimer.Tick += (_, _) =>
        {
            _copyResetTimer.Stop();
            if (!IsDisposed) _copyButton.SetCopiedFeedback(false);
        };

        _closeButton = new CardCloseButton
        {
            AccessibleName = L10n.T("关闭"),
        };
        _closeButton.Click += (_, _) => DismissCard(ResultCardDismissReason.Close);

        _readingViewport = new FluentReadingViewport();

        Controls.Add(_copyButton);
        Controls.Add(_closeButton);
        Controls.Add(_readingViewport);

        HandleCreated += (_, _) => ApplyWindowCorners();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !Visible) return;
        UiDispatcher.PostAsync(() =>
        {
            if (IsDisposed || !Visible) return;
            LayoutAndPosition(_currentText);
        });
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_THEMECHANGED = 0x031A;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }
        base.WndProc(ref m);
        if (m.Msg is WM_SETTINGCHANGE or WM_THEMECHANGED)
        {
            BackColor = SystemInformation.HighContrast ? SystemColors.Window : SurfaceBottom;
            ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : TitleTextColor;
            _readingViewport.RefreshTheme();
            Invalidate(true);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        // 仅在头部标题栏或底栏空白区允许拖拽卡片，避免正文阅读区边缘划选文字时误拖。
        bool inDragZone = e.Y < _readingViewport.Top || e.Y > _readingViewport.Bottom;
        if (e.Button == MouseButtons.Left && inDragZone)
        {
            _isDragging = true;
            _dragStartScreen = Cursor.Position;
            _dragStartLocation = Location;
            Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isDragging)
        {
            var now = Cursor.Position;
            Location = new Point(
                _dragStartLocation.X + (now.X - _dragStartScreen.X),
                _dragStartLocation.Y + (now.Y - _dragStartScreen.Y));
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isDragging && e.Button == MouseButtons.Left)
        {
            _isDragging = false;
            Capture = false;
        }
    }

    private int S(int dip) => (int)Math.Round(dip * DeviceDpi / 96.0);
    private float S(float dip) => dip * DeviceDpi / 96f;

    public void ApplyConfig(UIConfig config)
    {
        _placement = config.HudPositionValue;
    }

    public void ShowResult(ResultCardPresentation presentation)
    {
        _copyResetTimer.Stop();
        _copyButton.SetCopiedFeedback(false);
        _copyButton.AccessibleName = L10n.T("复制");
        _currentText = presentation.Text ?? string.Empty;
        _keycapKind = presentation.Keycap;
        _enterArmed = presentation.EnterArmed;
        _copied = presentation.Copied;
        _activeTelemetry = presentation.Telemetry;

        _titleText = presentation.Plan.CardTitle switch
        {
            ResultCardTitleKind.ResultCopied => L10n.T("处理结果 · 已复制"),
            ResultCardTitleKind.ResultIncomplete => L10n.T("处理结果 · 内容不完整"),
            ResultCardTitleKind.RewriteCopied => L10n.T("改写 · 已复制"),
            ResultCardTitleKind.RewriteIncomplete => L10n.T("改写 · 内容不完整"),
            ResultCardTitleKind.ReplyIncomplete => L10n.T("回复 · 内容不完整"),
            _ => L10n.T("回复 · 已复制"),
        };
        _closeButton.AccessibleName = L10n.T("关闭");
        if (!presentation.Copied)
            _titleText = presentation.Telemetry.IsTruncated ? L10n.T("内容不完整 · 未复制") : L10n.T("未复制");
        _countText = presentation.Copied ? L10n.P("{0} 字", _currentText.Length, _currentText.Length) : L10n.T("可从近期识别历史复制");
        AccessibleName = _titleText;
        AccessibleDescription = _copied ? L10n.T("粘贴") : _countText;
        if (IsHandleCreated)
        {
            AccessibilityNotifyClients(AccessibleEvents.NameChange, -1);
        }

        int initialDpi = DeviceDpi;
        LayoutAndPosition(_currentText);
        if (!Visible)
        {
            Show();
            // 初次移到不同缩放的目标屏时，隐藏窗口可能已错过可见态的 DPI 重排。
            if (DeviceDpi != initialDpi) LayoutAndPosition(_currentText);
        }
        _readingViewport.ScrollToTop();
        Invalidate();
    }

    public void SetEnterArmed(bool armed)
    {
        // 仅 EnterOrEscClose 变体受外部打字降级，绝不覆盖 PasteAndEscClose / ReplaceAndEscClose。
        if (!Visible || _keycapKind != ResultCardKeycapKind.EnterOrEscClose) return;
        _enterArmed = armed;
        Invalidate();
    }

    public void SetTelemetry(ResultCardTelemetry telemetry)
    {
        _activeTelemetry = telemetry;
    }

    public void DismissCard(ResultCardDismissReason reason = ResultCardDismissReason.Close, bool notifyDismiss = true)
    {
        _copyResetTimer.Stop();
        if (!Visible) return;
        Hide();
        if (_activeTelemetry is { } telemetry)
        {
            _activeTelemetry = null;
            AppLog.Info("metrics", telemetry.FormatDismissedLine(reason, System.Diagnostics.Stopwatch.GetTimestamp()));
        }
        if (notifyDismiss)
        {
            OnDismissRequested?.Invoke(reason);
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (Visible && !string.IsNullOrEmpty(_currentText))
        {
            LayoutAndPosition(_currentText);
            Invalidate();
        }
    }

    private void LayoutAndPosition(string text)
    {
        var screen = ResolveTargetScreen();
        var wa = screen.WorkingArea;
        var effectivePlacement = _placement == HudPlacement.Hidden ? HudPlacement.BottomCenter : _placement;

        int workWidthDip = (int)Math.Floor(wa.Width * 96.0 / Math.Max(96, DeviceDpi));
        int workHeightDip = (int)Math.Floor(wa.Height * 96.0 / Math.Max(96, DeviceDpi));

        int requestedWidthDip = ResultCardLayout.PreferredWidthDip(text, effectivePlacement);
        int clampedWidthDip = ResultCardLayout.ClampCardWidthDip(requestedWidthDip, effectivePlacement, workWidthDip);
        int width = S(clampedWidthDip);

        int padX = S(ResultCardLayout.PaddingHorizontalDip);
        int padY = S(ResultCardLayout.PaddingVerticalDip);
        int headerH = S(ResultCardLayout.HeaderHeightDip);
        int footerH = S(ResultCardLayout.FooterHeightDip);
        int gap = S(ResultCardLayout.SectionGapDip);
        int bodyWidth = Math.Max(S(180), width - padX * 2);

        int minBodyH = S(ResultCardLayout.MinBodyHeightDip);
        int maxBodyH = S(ResultCardLayout.MaxBodyHeightDip(workHeightDip));
        var (measuredBodyH, _) = _readingViewport.PrepareContentAndMeasureHeight(text, bodyWidth, minBodyH, maxBodyH);

        int totalHeight = padY + headerH + gap + measuredBodyH + gap + footerH + padY;
        Size = new Size(width, totalHeight);

        int closeSize = S(26);
        _closeButton.Bounds = new Rectangle(
            width - padX - closeSize,
            padY + (headerH - closeSize) / 2,
            closeSize,
            closeSize);

        int copyHeight = S(24);
        int copyWidth = _copyButton.MeasureDesiredWidth(DeviceDpi);
        _copyButton.Bounds = new Rectangle(
            _closeButton.Left - S(6) - copyWidth,
            padY + (headerH - copyHeight) / 2,
            copyWidth,
            copyHeight);

        _readingViewport.Bounds = new Rectangle(padX, padY + headerH + gap, bodyWidth, measuredBodyH);
        _readingViewport.CommitInnerLayout();

        int margin = S(ResultCardLayout.ScreenMarginDip);
        Point loc;
        if (effectivePlacement == HudPlacement.BottomRight)
        {
            loc = new Point(
                wa.Right - margin - width,
                wa.Bottom - S(ResultCardLayout.BottomInsetDip) - totalHeight);
        }
        else if (effectivePlacement == HudPlacement.NearCursor && _lastAnchorPoint is { } anchor)
        {
            int top = ResultCardLayout.ResolveNearCursorTop(
                anchor.Y,
                totalHeight,
                wa.Top,
                wa.Bottom,
                S(ResultCardLayout.CursorGapDip),
                margin);
            loc = new Point(anchor.X - width / 2, top);
        }
        else
        {
            loc = new Point(
                wa.Left + (wa.Width - width) / 2,
                wa.Bottom - S(ResultCardLayout.BottomInsetDip) - totalHeight);
        }

        loc.X = Math.Clamp(loc.X, wa.Left + margin, Math.Max(wa.Left + margin, wa.Right - width - margin));
        loc.Y = Math.Clamp(loc.Y, wa.Top + margin, Math.Max(wa.Top + margin, wa.Bottom - totalHeight - margin));
        Location = loc;
        ApplyWindowCorners();
    }

    private Screen ResolveTargetScreen()
    {
        try
        {
            if (_placement == HudPlacement.NearCursor)
            {
                if (CaretLocator.TryGetScreenRect(out var caret))
                {
                    var caretAnchor = new Point(caret.Left + caret.Width / 2, caret.Bottom);
                    _lastAnchorPoint = caretAnchor;
                    return Screen.FromPoint(caretAnchor);
                }
                var cursor = Cursor.Position;
                var cursorScreen = Screen.FromPoint(cursor);
                var fgNear = GetForegroundWindow();
                if (fgNear != IntPtr.Zero)
                {
                    var fgScreen = Screen.FromHandle(fgNear);
                    if (!ResultCardLayout.ShouldFollowMouseFallback(fgScreen.DeviceName, cursorScreen.DeviceName))
                    {
                        // 鼠标停在非焦点副屏时锁定前台焦点窗口所在屏幕底部居中，不跨屏漂移。
                        _lastAnchorPoint = null;
                        return fgScreen;
                    }
                    _lastAnchorPoint = cursor;
                    return fgScreen;
                }
                _lastAnchorPoint = cursor;
                return cursorScreen;
            }
            _lastAnchorPoint = null;
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero) return Screen.FromHandle(fg);
        }
        catch
        {
            // 落回主屏。
        }
        _lastAnchorPoint = null;
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private void HandleCopyClicked()
    {
        if (!Visible || string.IsNullOrEmpty(_currentText)) return;
        bool copied;
        if (OnCopyRequested is not null)
        {
            copied = OnCopyRequested(_currentText);
        }
        else
        {
            try
            {
                Clipboard.SetText(_currentText);
                copied = true;
            }
            catch
            {
                copied = false;
            }
        }
        if (!copied) return;
        if (!_copied)
        {
            _copied = true;
            _countText = L10n.P("{0} 字", _currentText.Length, _currentText.Length);
            OnCopiedStateChanged?.Invoke(true);
            Invalidate();
        }
        _copyButton.SetCopiedFeedback(true);
        _copyResetTimer.Stop();
        _copyResetTimer.Start();
    }

    private void ApplyWindowCorners()
    {
        if (!IsHandleCreated) return;
        try
        {
            int pref = DWMWCP_ROUND;
            if (DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)) == 0)
            {
                _useDwmRoundCorners = true;
                Region?.Dispose();
                Region = null;
                return;
            }
        }
        catch
        {
            // Win10 回退 Region 圆角。
        }

        _useDwmRoundCorners = false;
        if (Width <= 0 || Height <= 0) return;
        using var path = BuildRoundedPath(new RectangleF(0, 0, Width, Height), S(RegionCornerRadiusDip));
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        bool highContrast = SystemInformation.HighContrast;
        DrawSurface(g, highContrast);
        DrawHeader(g, highContrast);
        DrawFooter(g, highContrast);
    }

    private void DrawSurface(Graphics g, bool highContrast)
    {
        var rect = new RectangleF(0, 0, Width, Height);
        if (highContrast)
        {
            g.Clear(SystemColors.Window);
            using var hcBorder = new Pen(SystemColors.Highlight, Math.Max(1f, S(1.5f)));
            var hcRect = new RectangleF(0.75f, 0.75f, Width - 1.5f, Height - 1.5f);
            if (_useDwmRoundCorners)
            {
                g.DrawRectangle(hcBorder, hcRect.X, hcRect.Y, hcRect.Width, hcRect.Height);
            }
            else
            {
                using var hcPath = BuildRoundedPath(hcRect, S(RegionCornerRadiusDip - 0.5f));
                g.DrawPath(hcBorder, hcPath);
            }
            return;
        }

        // 1. Fluent Smoke 纵深微渐变面（与 RecordingHud 同源）
        using (var bgBrush = new LinearGradientBrush(
            new PointF(0, 0),
            new PointF(0, Math.Max(1f, Height)),
            SurfaceTop,
            SurfaceBottom))
        {
            g.FillRectangle(bgBrush, rect);
        }

        // 2. 左上角克制紫光径向微光（呼应解读模式主题色，不干扰正文阅读区）
        float glowW = Math.Clamp(Width * 0.42f, S(150f), S(240f));
        float glowH = S(92f);
        float headerCenterY = S(ResultCardLayout.PaddingVerticalDip) + S(ResultCardLayout.HeaderHeightDip) / 2f;
        var glowRect = new RectangleF(-glowW * 0.22f, headerCenterY - glowH / 2f, glowW, glowH);
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(glowRect);
            using var glowBrush = new PathGradientBrush(glowPath)
            {
                CenterPoint = new PointF(S(ResultCardLayout.PaddingHorizontalDip + 16f), headerCenterY),
                CenterColor = Color.FromArgb(26, AssistAccent.R, AssistAccent.G, AssistAccent.B),
                SurroundColors = new[] { Color.FromArgb(0, AssistAccent.R, AssistAccent.G, AssistAccent.B) },
            };
            g.FillPath(glowBrush, glowPath);
        }

        // 3. 双路径圆角光学描边：Win11 DWM 圆角补顶光细线；Win10 Region 补圆角外暗内亮双层边。
        if (!_useDwmRoundCorners)
        {
            float radius = S(RegionCornerRadiusDip);
            using (var outerPen = new Pen(Color.FromArgb(115, 0, 0, 0), 1f))
            using (var outerPath = BuildRoundedPath(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), radius))
            {
                g.DrawPath(outerPen, outerPath);
            }
            using var innerGrad = new LinearGradientBrush(
                new PointF(0, 0),
                new PointF(0, Math.Max(1f, Height)),
                Color.FromArgb(60, 255, 255, 255),
                Color.FromArgb(16, 255, 255, 255));
            using var innerPen = new Pen(innerGrad, 1f);
            using var innerPath = BuildRoundedPath(new RectangleF(1.5f, 1.5f, Width - 3f, Height - 3f), Math.Max(1f, radius - 1f));
            g.DrawPath(innerPen, innerPath);
        }
        else
        {
            using var topGlowPen = new Pen(Color.FromArgb(32, 255, 255, 255), 1f);
            g.DrawLine(topGlowPen, S(6f), 0.5f, Math.Max(S(6f), Width - S(6f)), 0.5f);
        }
    }

    private void DrawHeader(Graphics g, bool highContrast)
    {
        float padX = S(ResultCardLayout.PaddingHorizontalDip);
        float padY = S(ResultCardLayout.PaddingVerticalDip);
        float headerH = S(ResultCardLayout.HeaderHeightDip);
        float centerY = padY + headerH / 2f;

        // 左侧 16×16 Fluent 紫光圆徽（带四芒星点缀）
        float badgeSize = S(16f);
        var badgeRect = new RectangleF(padX, centerY - badgeSize / 2f, badgeSize, badgeSize);
        var accent = highContrast ? SystemColors.Highlight : AssistAccent;

        if (!highContrast)
        {
            var halo = RectangleF.Inflate(badgeRect, S(2.5f), S(2.5f));
            using var haloBrush = new SolidBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
            g.FillEllipse(haloBrush, halo);
        }
        using (var badgeBrush = new SolidBrush(accent))
        {
            g.FillEllipse(badgeBrush, badgeRect);
        }
        DrawSparkleGlyph(g, badgeRect, highContrast ? SystemColors.HighlightText : Color.FromArgb(245, 255, 255, 255));

        float titleX = badgeRect.Right + S(9f);
        float titleRight = Math.Max(titleX, _copyButton.Left - S(8f));
        var titleRect = new RectangleF(titleX, padY, Math.Max(0, titleRight - titleX), headerH);
        using var titleBrush = new SolidBrush(highContrast ? SystemColors.WindowText : TitleTextColor);
        g.DrawString(_titleText, _titleFont, titleBrush, titleRect, _titleFormat);
    }

    private void DrawFooter(Graphics g, bool highContrast)
    {
        float padX = S(ResultCardLayout.PaddingHorizontalDip);
        float footerH = S(ResultCardLayout.FooterHeightDip);
        float footerY = _readingViewport.Bottom + S(ResultCardLayout.SectionGapDip);
        float centerY = footerY + footerH / 2f;

        string closeKey = _enterArmed ? "Enter / Esc" : "Esc";
        string close = L10n.T("关闭");
        string paste = L10n.T("粘贴");
        float BadgeWidth(string key, string action) =>
            g.MeasureString(key, _keycapKeyFont, PointF.Empty, _measureFormat).Width + S(18f)
            + g.MeasureString(action, _keycapActionFont, PointF.Empty, _measureFormat).Width;
        float dot = g.MeasureString("·", _keycapActionFont, PointF.Empty, _measureFormat).Width + S(12f);
        float available = Width - 2 * padX;
        var countSize = g.MeasureString(_countText, _countFont, PointF.Empty, _measureFormat);
        var fit = ResultCardLayout.FitFooter(available,
            _copied ? BadgeWidth("Ctrl+V", paste) : BadgeWidth(closeKey, close),
            _copied ? dot + BadgeWidth(closeKey, close) : 0, countSize.Width, S(8f));
        float right = padX;
        if (_copied)
        {
            right = DrawKeycapBadge(g, "Ctrl+V", paste, right, centerY, highContrast);
            if (fit.ShowClose) right = DrawFooterDot(g, right, centerY, highContrast);
        }
        if (fit.ShowClose) right = DrawKeycapBadge(g, closeKey, close, right, centerY, highContrast);
        if (fit.ShowCount)
        {
            using var countBrush = new SolidBrush(highContrast ? SystemColors.WindowText : SecondaryTextColor);
            g.DrawString(_countText, _countFont, countBrush, Width - padX - countSize.Width,
                centerY - countSize.Height / 2f, _measureFormat);
        }
        else if (!_copied)
        {
            var hint = Rectangle.FromLTRB((int)Math.Ceiling(right + S(6f)), (int)footerY,
                Width - (int)padX, (int)(footerY + footerH));
            TextRenderer.DrawText(g, _countText, _countFont, hint,
                highContrast ? SystemColors.WindowText : SecondaryTextColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    private float DrawFooterDot(Graphics g, float startX, float centerY, bool highContrast)
    {
        const string dot = "·";
        var dotSize = g.MeasureString(dot, _keycapActionFont, PointF.Empty, _measureFormat);
        float gap = S(6f);
        using var dotBrush = new SolidBrush(highContrast ? SystemColors.GrayText : SecondaryTextColor);
        g.DrawString(dot, _keycapActionFont, dotBrush, startX + gap, centerY - dotSize.Height / 2f, _measureFormat);
        return startX + gap + dotSize.Width + gap;
    }

    private float DrawKeycapBadge(Graphics g, string keyText, string actionText, float startX, float centerY, bool highContrast)
    {
        var keySize = g.MeasureString(keyText, _keycapKeyFont, PointF.Empty, _measureFormat);
        float keyPadX = S(6f);
        float capHeight = S(18f);
        float capWidth = keySize.Width + keyPadX * 2;
        var capRect = new RectangleF(startX, centerY - capHeight / 2f, capWidth, capHeight);
        float radius = S(4f);

        using (var capPath = BuildRoundedPath(capRect, radius))
        {
            using var fillBrush = new SolidBrush(highContrast ? SystemColors.Window : Color.FromArgb(24, 255, 255, 255));
            g.FillPath(fillBrush, capPath);

            using var borderPen = new Pen(highContrast ? SystemColors.WindowText : Color.FromArgb(52, 255, 255, 255), 1f);
            g.DrawPath(borderPen, capPath);
        }

        if (!highContrast)
        {
            using var bevelPen = new Pen(Color.FromArgb(38, 255, 255, 255), 1f);
            g.DrawLine(bevelPen, capRect.X + radius, capRect.Bottom - 0.5f, capRect.Right - radius, capRect.Bottom - 0.5f);
        }

        using (var keyBrush = new SolidBrush(highContrast ? SystemColors.WindowText : Color.FromArgb(220, 255, 255, 255)))
        {
            g.DrawString(keyText, _keycapKeyFont, keyBrush, capRect.X + keyPadX, centerY - keySize.Height / 2f, _measureFormat);
        }

        var actionSize = g.MeasureString(actionText, _keycapActionFont, PointF.Empty, _measureFormat);
        float actionX = capRect.Right + S(6f);
        using var actionBrush = new SolidBrush(highContrast ? SystemColors.WindowText : SecondaryTextColor);
        g.DrawString(actionText, _keycapActionFont, actionBrush, actionX, centerY - actionSize.Height / 2f, _measureFormat);
        return actionX + actionSize.Width;
    }

    private static void DrawSparkleGlyph(Graphics g, RectangleF rect, Color color)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float outer = rect.Width * 0.27f;
        float inner = rect.Width * 0.09f;
        var pts = new[]
        {
            new PointF(cx, cy - outer),
            new PointF(cx + inner, cy - inner),
            new PointF(cx + outer, cy),
            new PointF(cx + inner, cy + inner),
            new PointF(cx, cy + outer),
            new PointF(cx - inner, cy + inner),
            new PointF(cx - outer, cy),
            new PointF(cx - inner, cy - inner),
        };
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, pts);
    }

    private static GraphicsPath BuildRoundedPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
        float d = radius * 2f;
        if (d <= 0.1f)
        {
            path.AddRectangle(rect);
            return path;
        }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _copyResetTimer.Stop();
            _copyResetTimer.Dispose();
            Region?.Dispose();
            Region = null;
            _countFont.Dispose();
            _titleFormat.Dispose();
            _measureFormat.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Fluent 2 极简圆角「复制 / 已复制」按钮（不抢前台焦点、带悬停与成功态反馈）。</summary>
    private sealed class CardCopyButton : Control
    {
        private bool _hovering;
        private bool _pressed;
        private bool _copiedFeedback;
        private readonly Font _font;

        public CardCopyButton()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.SupportsTransparentBackColor
                | ControlStyles.UserPaint,
                true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
            _font = UiFonts.Get(8.25f, bold: true);
        }

        private float S(float dip) => dip * DeviceDpi / 96f;

        public void SetCopiedFeedback(bool copied)
        {
            if (_copiedFeedback == copied) return;
            _copiedFeedback = copied;
            AccessibleName = copied ? L10n.T("已复制") : L10n.T("复制");
            Invalidate();
        }

        public int MeasureDesiredWidth(int dpi)
        {
            var scale = Math.Max(1f, dpi / 96f);
            var labelA = TextRenderer.MeasureText(L10n.T("复制"), _font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            var labelB = TextRenderer.MeasureText(L10n.T("已复制"), _font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            return Math.Max((int)Math.Round(56 * scale), Math.Max(labelA, labelB) + (int)Math.Round(18 * scale));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovering = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovering = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_pressed)
            {
                _pressed = false;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool highContrast = SystemInformation.HighContrast;

            var rect = new RectangleF(1f, 1f, Math.Max(1f, Width - 2f), Math.Max(1f, Height - 2f));
            var bg = highContrast
                ? ((_hovering || _pressed) ? SystemColors.Highlight : SystemColors.Window)
                : Color.FromArgb(_pressed ? 44 : (_hovering ? 30 : 18), 255, 255, 255);
            var borderColor = highContrast
                ? SystemColors.WindowText
                : Color.FromArgb(_hovering ? 72 : 42, 255, 255, 255);

            using (var path = BuildRoundedPath(rect, S(5f)))
            using (var brush = new SolidBrush(bg))
            using (var pen = new Pen(borderColor, 1f))
            {
                g.FillPath(brush, path);
                g.DrawPath(pen, path);
            }

            var fg = highContrast
                ? ((_hovering || _pressed) ? SystemColors.HighlightText : SystemColors.WindowText)
                : (_copiedFeedback ? Color.FromArgb(84, 214, 128) : Color.FromArgb(228, 255, 255, 255));
            var label = _copiedFeedback ? L10n.T("已复制") : L10n.T("复制");
            TextRenderer.DrawText(g, label, _font, ClientRectangle, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Fluent 2 极简圆角关闭按钮（不抢前台焦点、带悬停/按下微亮态、零焦点虚线框）。</summary>
    private sealed class CardCloseButton : Control
    {
        private bool _hovering;
        private bool _pressed;

        public CardCloseButton()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.SupportsTransparentBackColor
                | ControlStyles.UserPaint,
                true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        private float S(float dip) => dip * DeviceDpi / 96f;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovering = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovering = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_pressed)
            {
                _pressed = false;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            bool highContrast = SystemInformation.HighContrast;
            if (_hovering || _pressed)
            {
                var bg = highContrast
                    ? SystemColors.Highlight
                    : Color.FromArgb(_pressed ? 42 : 24, 255, 255, 255);
                using var path = BuildRoundedPath(new RectangleF(1f, 1f, Math.Max(1f, Width - 2f), Math.Max(1f, Height - 2f)), S(5f));
                using var brush = new SolidBrush(bg);
                g.FillPath(brush, path);
            }

            var fg = highContrast
                ? ((_hovering || _pressed) ? SystemColors.HighlightText : SystemColors.WindowText)
                : Color.FromArgb(_hovering ? 235 : 168, 255, 255, 255);
            float cx = Width / 2f;
            float cy = Height / 2f;
            float half = S(4.2f);
            using var pen = new Pen(fg, Math.Max(1.4f, S(1.5f)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawLine(pen, cx - half, cy - half, cx + half, cy + half);
            g.DrawLine(pen, cx - half, cy + half, cx + half, cy - half);
        }
    }
}
