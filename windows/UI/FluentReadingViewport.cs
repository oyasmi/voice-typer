using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

/// <summary>
/// Windows Fluent 2 风格的深色阅读视口控件（专供只读解读结果浮卡使用）：
/// - 外层为圆角深炭阅读底衬（<c>#16171C</c> + 1px 柔光内边），消除文字贴边与背景透色；
/// - 内层 <see cref="ReadingRichTextBox"/> 保留完整原生划选、拖选自动滚动、触控板像素滚动、Ctrl+C 与 UIA 无障碍能力，
///   同时通过 <c>PARAFORMAT2</c> 应用 <c>1.45×</c> 舒适行高与 <c>6pt</c> 段距；
/// - 利用裁剪容器宽度偏移（<c>GetSystemMetricsForDpi(SM_CXVSCROLL) + S(6)</c>）将 Win32 宽白带箭头原生滚动条
///   100% 推至可视区之外，并以 <see cref="FluentOverlayScrollBar"/> 呈现极细无箭头圆角胶囊滑块：
///   未溢出彻底隐藏、静止态 3px 淡灰白、悬停/滚动平滑微扩至 6px、拖拽不抢前台焦点。
/// 全部调用必须在 WinForms UI 线程执行。
/// </summary>
internal sealed class FluentReadingViewport : Control
{
    private const int WellCornerRadiusDip = 8;
    private const int PadLeftDip = 12;
    private const int PadRightNoScrollDip = 12;
    private const int PadRightWithScrollDip = 14;
    private const int PadVerticalDip = 10;
    private const int ScrollBarLaneWidthDip = 12;

    private static readonly Color WellFillColor = Color.FromArgb(22, 23, 28);
    private static readonly Color WellBorderColor = Color.FromArgb(24, 255, 255, 255);
    private static readonly Color ReadingTextColor = Color.FromArgb(244, 246, 250);
    private static readonly Color ScrollCueColor = Color.FromArgb(30, 255, 255, 255);

    private readonly Panel _clipPanel;
    private readonly ReadingRichTextBox _richText;
    private readonly FluentOverlayScrollBar _scrollBar;

    private int _lastContentsResizedHeight;
    private bool _hasOverflow;
    private bool _canScrollUp;
    private bool _canScrollDown;

    public FluentReadingViewport()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);
        TabStop = false;

        _clipPanel = new Panel
        {
            BackColor = EffectiveWellFill(),
            BorderStyle = BorderStyle.None,
            TabStop = false,
        };

        _richText = new ReadingRichTextBox
        {
            BorderStyle = BorderStyle.None,
            ReadOnly = true,
            WordWrap = true,
            DetectUrls = false,
            ShortcutsEnabled = true,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            TabStop = false,
            Font = UiFonts.Get(11f),
            BackColor = EffectiveWellFill(),
            ForeColor = EffectiveTextColor(),
        };
        _richText.ContentsResized += (_, e) => _lastContentsResizedHeight = Math.Max(0, e.NewRectangle.Height);
        _richText.ScrollStateChanged += (_, _) => SyncScrollState(markActive: true);
        _richText.KeyDown += (_, e) =>
        {
            // 允许 Ctrl+C / Ctrl+A 局部复制，其余键由全局钩子或前台应用接管。
            if (e.Control && e.KeyCode is Keys.C or Keys.A)
            {
                return;
            }
        };

        _scrollBar = new FluentOverlayScrollBar
        {
            Visible = false,
            TabStop = false,
            WheelForwardTarget = _richText,
            WellFillProvider = EffectiveWellFill,
        };
        _scrollBar.ScrollRequested += (_, targetY) => ApplyScrollPos(targetY);

        _clipPanel.Controls.Add(_richText);
        Controls.Add(_clipPanel);
        Controls.Add(_scrollBar);
        _scrollBar.BringToFront();
    }

    public string ReadingText => _richText.Text;

    private int S(int dip) => (int)Math.Round(dip * DeviceDpi / 96.0);
    private float S(float dip) => dip * DeviceDpi / 96f;

    private static Color EffectiveWellFill() =>
        SystemInformation.HighContrast ? SystemColors.Window : WellFillColor;

    private static Color EffectiveTextColor() =>
        SystemInformation.HighContrast ? SystemColors.WindowText : ReadingTextColor;

    /// <summary>刷新高对比度/系统主题颜色并重绘。</summary>
    public void RefreshTheme()
    {
        var fill = EffectiveWellFill();
        var text = EffectiveTextColor();
        BackColor = fill;
        _clipPanel.BackColor = fill;
        _richText.BackColor = fill;
        _richText.ForeColor = text;
        _richText.Font = UiFonts.Get(11f);
        _scrollBar.BackColor = fill;
        _scrollBar.Invalidate();
        Invalidate();
    }

    /// <summary>
    /// 写入正文、应用 1.45× 行高与 6pt 段距，并基于 RichEdit 真实排版测算所需阅读容器高度（像素）。
    /// 返回最终夹逼后的容器高度与是否真正溢出需要显示覆盖滚动条。
    /// </summary>
    public (int WellHeightPx, bool DidOverflow) PrepareContentAndMeasureHeight(
        string text,
        int targetWellWidthPx,
        int minWellHeightPx,
        int maxWellHeightPx)
    {
        RefreshTheme();
        EnsureHandlesCreated();

        string normalized = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);

        int padLeft = S(PadLeftDip);
        int padVert = S(PadVerticalDip);
        int noScrollClipW = Math.Max(S(120), targetWellWidthPx - padLeft - S(PadRightNoScrollDip));
        int measureClipH = Math.Max(S(60), maxWellHeightPx - padVert * 2);

        // 先按无滚动条宽度排版测高，避免短文或刚满屏文本误留滚动条空道。
        LayoutRichTextForMeasurement(noScrollClipW, measureClipH);
        SetRichTextAndParagraphFormat(normalized);

        int measuredContentH = MeasureCurrentContentHeight(measureClipH);
        int neededWellH = measuredContentH + padVert * 2 + S(4);
        var (wellHeightPx, didOverflow) = ReadOnlyCardLayout.ResolveBodyHeight(
            neededWellH,
            minWellHeightPx,
            maxWellHeightPx);

        _hasOverflow = didOverflow;
        if (didOverflow)
        {
            // 溢出时收窄右边界避开右侧覆盖式胶囊轨道，再重排以保证折行与滚动度量精确一致。
            int withScrollClipW = Math.Max(S(120), targetWellWidthPx - padLeft - S(PadRightWithScrollDip));
            int finalClipH = Math.Max(S(24), wellHeightPx - padVert * 2);
            LayoutRichTextForMeasurement(withScrollClipW, finalClipH);
        }

        ApplyScrollPos(0);
        return (wellHeightPx, didOverflow);
    }

    /// <summary>在窗体确定尺寸后最终对齐内部裁剪区、RichTextBox 排版矩形与覆盖滚动条。</summary>
    public void CommitInnerLayout()
    {
        if (Width <= 0 || Height <= 0) return;

        int padLeft = S(PadLeftDip);
        int padVert = S(PadVerticalDip);
        int padRight = _hasOverflow ? S(PadRightWithScrollDip) : S(PadRightNoScrollDip);
        int clipW = Math.Max(S(80), Width - padLeft - padRight);
        int clipH = Math.Max(S(24), Height - padVert * 2);

        _clipPanel.Bounds = new Rectangle(padLeft, padVert, clipW, clipH);
        LayoutRichTextForMeasurement(clipW, clipH);

        int barW = S(ScrollBarLaneWidthDip);
        int barPadY = S(6);
        _scrollBar.Bounds = new Rectangle(
            Math.Max(0, Width - barW - S(2)),
            barPadY,
            barW,
            Math.Max(0, Height - barPadY * 2));

        SyncScrollState(markActive: false);
        Invalidate();
    }

    public void ScrollToTop()
    {
        ApplyScrollPos(0);
        SyncScrollState(markActive: false);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (IsHandleCreated && _richText.IsHandleCreated)
        {
            CommitInnerLayout();
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEWHEEL && _richText.IsHandleCreated)
        {
            SendMessageW(_richText.Handle, WM_MOUSEWHEEL, m.WParam, m.LParam);
            SyncScrollState(markActive: true);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        bool highContrast = SystemInformation.HighContrast;
        var rect = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 1f), Math.Max(1f, Height - 1f));
        float radius = S(WellCornerRadiusDip);

        using var path = BuildRoundedPath(rect, radius);
        using (var fill = new SolidBrush(EffectiveWellFill()))
        {
            g.FillPath(fill, path);
        }

        using (var border = new Pen(highContrast ? SystemColors.WindowFrame : WellBorderColor, 1f))
        {
            g.DrawPath(border, path);
        }

        // 轻量滚动边缘线索：上下有未读内容时，在阅读容器内沿画一条极淡提示线。
        if (!highContrast && _hasOverflow)
        {
            using var cuePen = new Pen(ScrollCueColor, 1f);
            float inset = S(12f);
            float rightX = Math.Max(inset, Width - S(16f));
            if (_canScrollUp)
            {
                g.DrawLine(cuePen, inset, S(4f), rightX, S(4f));
            }
            if (_canScrollDown)
            {
                g.DrawLine(cuePen, inset, Height - S(4f), rightX, Height - S(4f));
            }
        }
    }

    private void EnsureHandlesCreated()
    {
        if (!IsHandleCreated) CreateControl();
        if (!_clipPanel.IsHandleCreated) _clipPanel.CreateControl();
        if (!_richText.IsHandleCreated) _richText.CreateControl();
    }

    private void LayoutRichTextForMeasurement(int clipWidth, int clipHeight)
    {
        int nativeBarW = GetNativeVerticalScrollBarWidth();
        // RichTextBox 比裁剪面板多出 nativeBarW + S(6)，将原生白滚动条 100% 推至可视区之外。
        _richText.Bounds = new Rectangle(0, 0, clipWidth + nativeBarW + S(6), clipHeight);
        if (_richText.IsHandleCreated)
        {
            var formatRect = new RECT
            {
                Left = 0,
                Top = 0,
                Right = Math.Max(S(60), clipWidth - S(2)),
                Bottom = Math.Max(S(20), clipHeight),
            };
            SendMessageW(_richText.Handle, EM_SETRECT, IntPtr.Zero, ref formatRect);
        }
    }

    private void SetRichTextAndParagraphFormat(string text)
    {
        _lastContentsResizedHeight = 0;
        _richText.Text = text;

        if (_richText.IsHandleCreated)
        {
            var pf = PARAFORMAT2.Create();
            pf.dwMask = PFM_LINESPACING | PFM_SPACEAFTER;
            pf.bLineSpacingRule = LineSpacingRuleMultiple; // 5: 倍数行距 (dyLineSpacing / 20)
            pf.dyLineSpacing = 29;                         // 1.45× 行高
            pf.dySpaceAfter = 120;                         // 6pt 段距 (120 twips)

            _richText.SelectAll();
            SendMessageW(_richText.Handle, EM_SETPARAFORMAT, IntPtr.Zero, ref pf);
            _richText.Select(0, 0);
            SendMessageW(_richText.Handle, EM_REQUESTRESIZE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private int MeasureCurrentContentHeight(int fallbackViewportHeight)
    {
        int height = _lastContentsResizedHeight;

        if (_richText.IsHandleCreated)
        {
            // RichEdit 的 SB_VERT nMax 在多行溢出时会直接给出文档像素总高。
            var si = new SCROLLINFO
            {
                cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(),
                fMask = SIF_RANGE | SIF_PAGE,
            };
            if (GetScrollInfo(_richText.Handle, SB_VERT, ref si))
            {
                int docHeight = si.nMax - si.nMin + 1;
                if (docHeight > height && docHeight > fallbackViewportHeight)
                {
                    height = docHeight;
                }
            }

            // 兜底：若 ContentsResized 尚未触发（或空串），按末字符坐标 + 1.45× 行高测算。
            if (height <= 0)
            {
                int lineH = (int)Math.Ceiling(_richText.Font.GetHeight(DeviceDpi) * 1.45);
                if (_richText.TextLength == 0)
                {
                    height = lineH;
                }
                else
                {
                    var lastPos = _richText.GetPositionFromCharIndex(_richText.TextLength);
                    var scrollPos = ReadScrollPos();
                    height = Math.Max(lineH, lastPos.Y + scrollPos.Y + lineH + S(2));
                }
            }
        }

        return Math.Max(S(24), height);
    }

    private int GetNativeVerticalScrollBarWidth()
    {
        try
        {
            int metric = GetSystemMetricsForDpi(SM_CXVSCROLL, (uint)Math.Max(96, DeviceDpi));
            if (metric > 0) return metric;
        }
        catch
        {
            // 极老系统回退 SystemInformation。
        }
        return Math.Max(17, SystemInformation.VerticalScrollBarWidth);
    }

    private POINT ReadScrollPos()
    {
        var pt = new POINT();
        if (_richText.IsHandleCreated)
        {
            SendMessageW(_richText.Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref pt);
        }
        return pt;
    }

    private void ApplyScrollPos(int y)
    {
        if (!_richText.IsHandleCreated) return;
        var pt = new POINT { X = 0, Y = Math.Max(0, y) };
        SendMessageW(_richText.Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref pt);
        SyncScrollState(markActive: true);
    }

    private void SyncScrollState(bool markActive)
    {
        if (!_richText.IsHandleCreated) return;

        var si = new SCROLLINFO
        {
            cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(),
            fMask = SIF_RANGE | SIF_PAGE | SIF_POS,
        };

        int viewportH = _clipPanel.Height;
        int contentH = Math.Max(_lastContentsResizedHeight, viewportH);
        int pos = ReadScrollPos().Y;

        if (GetScrollInfo(_richText.Handle, SB_VERT, ref si))
        {
            int docH = si.nMax - si.nMin + 1;
            if (docH > 0) contentH = Math.Max(contentH, docH);
            if (si.nPage > 0) viewportH = (int)si.nPage;
            if (pos <= 0 && si.nPos > 0) pos = si.nPos;
        }

        int maxScroll = Math.Max(0, contentH - viewportH);
        bool showBar = maxScroll > S(2);
        if (_hasOverflow != showBar)
        {
            _hasOverflow = showBar;
            // 若实际滚动条可见性与预期不同（例如切屏 DPI 变更），立即刷新内部排版宽。
            if (Width > 0 && Height > 0)
            {
                int padLeft = S(PadLeftDip);
                int padVert = S(PadVerticalDip);
                int padRight = _hasOverflow ? S(PadRightWithScrollDip) : S(PadRightNoScrollDip);
                int clipW = Math.Max(S(80), Width - padLeft - padRight);
                int clipH = Math.Max(S(24), Height - padVert * 2);
                _clipPanel.Bounds = new Rectangle(padLeft, padVert, clipW, clipH);
                LayoutRichTextForMeasurement(clipW, clipH);
            }
        }

        _scrollBar.Visible = showBar;
        _scrollBar.UpdateScrollState(viewportH, contentH, pos, markActive);

        bool nextUp = showBar && pos > S(2);
        bool nextDown = showBar && pos < maxScroll - S(2);
        if (nextUp != _canScrollUp || nextDown != _canScrollDown)
        {
            _canScrollUp = nextUp;
            _canScrollDown = nextDown;
            Invalidate();
        }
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

    /// <summary>轻量子类化 RichTextBox，捕获滚轮、垂直滚动与拖选引起的滚动变化并通知外层同步胶囊滑块。</summary>
    private sealed class ReadingRichTextBox : RichTextBox
    {
        public event EventHandler? ScrollStateChanged;
        private bool _mouseSelecting;

        protected override void OnVScroll(EventArgs e)
        {
            base.OnVScroll(e);
            ScrollStateChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnSelectionChanged(EventArgs e)
        {
            base.OnSelectionChanged(e);
            if (_mouseSelecting)
            {
                ScrollStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) _mouseSelecting = true;
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _mouseSelecting = false;
            base.OnMouseUp(e);
            ScrollStateChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg is (int)WM_MOUSEWHEEL or (int)WM_VSCROLL or WM_KEYUP)
            {
                ScrollStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}

/// <summary>
/// Windows Fluent 2 极简覆盖式胶囊滚动条：
/// - 零上下箭头、零白底轨道，仅绘制圆角胶囊滑块；
/// - 静止态 3px 淡灰白，滚动中或鼠标悬停平滑微扩至 6px，离开 1.0s 后自动收细；
/// - 拦截 <c>WM_MOUSEACTIVATE</c> 返回 <c>MA_NOACTIVATE</c>，拖拽滑块绝不抢前台应用焦点；
/// - 几何计算全部委托无 UI 依赖的 <see cref="FluentScrollBarMath"/>。
/// </summary>
internal sealed class FluentOverlayScrollBar : Control
{
    private const int MinThumbHeightDip = 28;
    private const int TrackInsetDip = 2;
    private const float IdleThumbWidthDip = 3.0f;
    private const float ActiveThumbWidthDip = 6.0f;
    private const float RightMarginDip = 2.0f;
    private const int CollapseDelayMs = 1000;

    public event EventHandler<int>? ScrollRequested;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Control? WheelForwardTarget { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<Color>? WellFillProvider { get; set; }

    private int _viewportHeight;
    private int _contentHeight;
    private int _scrollPos;
    private FluentScrollBarMetrics _metrics;

    private bool _isHovering;
    private bool _isDragging;
    private bool _isScrollActive;
    private int _dragStartMouseY;
    private int _dragStartScrollPos;

    private float _expandProgress;
    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly System.Windows.Forms.Timer _collapseTimer;

    public FluentOverlayScrollBar()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);
        TabStop = false;
        Cursor = Cursors.Default;

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += (_, _) => StepAnimation();

        _collapseTimer = new System.Windows.Forms.Timer { Interval = CollapseDelayMs };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            _isScrollActive = false;
            UpdateExpansionTarget();
        };
    }

    private int S(int dip) => (int)Math.Round(dip * DeviceDpi / 96.0);
    private float S(float dip) => dip * DeviceDpi / 96f;

    public void UpdateScrollState(int viewportHeight, int contentHeight, int scrollPos, bool markActive)
    {
        _viewportHeight = viewportHeight;
        _contentHeight = contentHeight;
        _scrollPos = scrollPos;
        RecomputeMetrics();

        if (markActive && _metrics.IsVisible)
        {
            _isScrollActive = true;
            _collapseTimer.Stop();
            _collapseTimer.Start();
            UpdateExpansionTarget();
        }
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        RecomputeMetrics();
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _isHovering = true;
        UpdateExpansionTarget();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovering = false;
        UpdateExpansionTarget();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || !_metrics.IsVisible) return;

        bool hitThumb = e.Y >= _metrics.ThumbTop && e.Y <= _metrics.ThumbTop + _metrics.ThumbHeight;
        if (hitThumb)
        {
            _isDragging = true;
            _dragStartMouseY = e.Y;
            _dragStartScrollPos = _scrollPos;
            Capture = true;
            UpdateExpansionTarget();
            Invalidate();
            return;
        }

        int target = FluentScrollBarMath.ScrollPosFromTrackClick(
            e.Y,
            Height,
            _metrics.ThumbHeight,
            _metrics.MaxScroll,
            S(TrackInsetDip));
        ScrollRequested?.Invoke(this, target);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging || !_metrics.IsVisible) return;

        int target = FluentScrollBarMath.ScrollPosFromDragDelta(
            _dragStartScrollPos,
            e.Y - _dragStartMouseY,
            Height,
            _metrics.ThumbHeight,
            _metrics.MaxScroll,
            S(TrackInsetDip));
        ScrollRequested?.Invoke(this, target);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_isDragging) return;
        _isDragging = false;
        Capture = false;
        UpdateExpansionTarget();
        Invalidate();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            // 拖动或点击滚动条时不抢夺前台应用焦点。
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }
        if (m.Msg == WM_MOUSEWHEEL && WheelForwardTarget is { IsHandleCreated: true } target)
        {
            SendMessageW(target.Handle, WM_MOUSEWHEEL, m.WParam, m.LParam);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var bg = WellFillProvider?.Invoke() ?? BackColor;
        g.Clear(bg);

        if (!_metrics.IsVisible || Width <= 0 || Height <= 0) return;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool highContrast = SystemInformation.HighContrast;

        float t = Math.Clamp(_expandProgress, 0f, 1f);
        float thumbW = S(IdleThumbWidthDip + (ActiveThumbWidthDip - IdleThumbWidthDip) * t);
        float rightMargin = S(RightMarginDip);
        float thumbX = Math.Max(0f, Width - rightMargin - thumbW);

        // 悬停或拖拽时映出极淡圆角轨道，强化可拖拽感而不破坏暗色整体。
        if (!highContrast && (_isHovering || _isDragging) && t > 0.05f)
        {
            float trackW = S(ActiveThumbWidthDip);
            float trackX = Math.Max(0f, Width - rightMargin - trackW);
            var trackRect = new RectangleF(trackX, S(TrackInsetDip), trackW, Math.Max(1f, Height - S(TrackInsetDip) * 2));
            using var trackPath = BuildCapsulePath(trackRect);
            using var trackBrush = new SolidBrush(Color.FromArgb((int)Math.Round(16 * t), 255, 255, 255));
            g.FillPath(trackBrush, trackPath);
        }

        Color thumbColor;
        if (highContrast)
        {
            thumbColor = (_isHovering || _isDragging) ? SystemColors.Highlight : SystemColors.WindowText;
        }
        else
        {
            int alpha = _isDragging
                ? 184
                : (int)Math.Round(62 + (128 - 62) * t);
            thumbColor = Color.FromArgb(alpha, 255, 255, 255);
        }

        var thumbRect = new RectangleF(thumbX, _metrics.ThumbTop, thumbW, Math.Max(thumbW, _metrics.ThumbHeight));
        using var thumbPath = BuildCapsulePath(thumbRect);
        using var thumbBrush = new SolidBrush(thumbColor);
        g.FillPath(thumbBrush, thumbPath);
    }

    private void RecomputeMetrics()
    {
        _metrics = FluentScrollBarMath.Compute(
            Height,
            _viewportHeight,
            _contentHeight,
            _scrollPos,
            S(MinThumbHeightDip),
            S(TrackInsetDip));
    }

    private void UpdateExpansionTarget()
    {
        float target = (_isHovering || _isDragging || _isScrollActive) ? 1f : 0f;
        if (!SystemInformation.UIEffectsEnabled)
        {
            _expandProgress = target;
            _animTimer.Stop();
            Invalidate();
            return;
        }
        if (Math.Abs(_expandProgress - target) > 0.01f)
        {
            if (!_animTimer.Enabled) _animTimer.Start();
        }
        else
        {
            _expandProgress = target;
            _animTimer.Stop();
            Invalidate();
        }
    }

    private void StepAnimation()
    {
        float target = (_isHovering || _isDragging || _isScrollActive) ? 1f : 0f;
        const float step = 0.14f;
        if (_expandProgress < target)
        {
            _expandProgress = Math.Min(target, _expandProgress + step);
        }
        else
        {
            _expandProgress = Math.Max(target, _expandProgress - step);
        }
        Invalidate();
        if (Math.Abs(_expandProgress - target) <= 0.005f)
        {
            _expandProgress = target;
            _animTimer.Stop();
        }
    }

    private static GraphicsPath BuildCapsulePath(RectangleF rect)
    {
        var path = new GraphicsPath();
        float radius = Math.Min(rect.Width, rect.Height) / 2f;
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
            _animTimer.Dispose();
            _collapseTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
