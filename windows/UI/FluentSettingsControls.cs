using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

internal enum FluentButtonKind
{
    Secondary,
    Primary,
    Subtle,
}

/// <summary>
/// 高 DPI 自适应折行标签：按布局引擎给出的宽度（<c>proposedSize.Width</c> 或 <c>SetBoundsCore</c> 的
/// width）精确测量折行高度，不往父容器挂 <c>Layout</c> 闭包。
/// 可用宽度只取自本次调用参数或宿主显式设置的 <see cref="MaximumSize"/>，自身绝不回写 MaximumSize：
/// 框架给 MaximumSize 赋值时会用控件的旧边界重入 <c>SetBoundsCore</c>，新宽度被旧宽度覆盖后又被基类
/// 夹逼回去，标签宽度会冻结在初始值、放不下的文字被截掉。
/// </summary>
internal sealed class WrapLabel : Label
{
    private string? _cachedText;
    private Font? _cachedFont;
    private int _cachedWidth;
    private int _cachedDpi;
    private Size _cachedSize;

    public WrapLabel()
    {
        AutoSize = true;
        UseMnemonic = false;
        Dock = DockStyle.Top;
        TabStop = false;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = Text;
        if (string.IsNullOrEmpty(text)) return Size.Empty;
        // 框架约定 0 / 1 表示该方向不受约束（表格布局测首选宽度时传的就是 (1, 0)）。
        var width = proposedSize.Width is > 1 and < int.MaxValue
            ? proposedSize.Width
            : MaximumSize.Width > 0 ? MaximumSize.Width : int.MaxValue;
        var font = Font;
        var dpi = DeviceDpi;
        if (_cachedWidth == width
            && _cachedDpi == dpi
            && ReferenceEquals(_cachedFont, font)
            && string.Equals(_cachedText, text, StringComparison.Ordinal))
        {
            return _cachedSize;
        }
        var flags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;
        var measured = TextRenderer.MeasureText(text, font, new Size(Math.Max(1, width), int.MaxValue), flags);
        // 高 DPI 中文降部/行尾像素留 2px 容错，避免容器裁切最后一行底边。
        var safety = Math.Max(2, LogicalToDeviceUnits(2));
        var result = new Size(Math.Min(width, measured.Width), measured.Height + safety);
        _cachedText = text;
        _cachedFont = font;
        _cachedWidth = width;
        _cachedDpi = dpi;
        _cachedSize = result;
        return result;
    }

    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
    {
        if (AutoSize && Dock == DockStyle.Top && width > 1)
        {
            // 高度按即将生效的宽度测量；宽度原样交给基类，由基类按宿主设置的 MaximumSize 夹逼。
            var effectiveWidth = MaximumSize.Width > 0 ? Math.Min(width, MaximumSize.Width) : width;
            height = GetPreferredSize(new Size(effectiveWidth, 0)).Height;
        }
        base.SetBoundsCore(x, y, width, height, specified);
    }
}

/// <summary>
/// Win11 Fluent 2 圆角按钮：继承 <see cref="Button"/> 以保留完整键盘、AcceptButton、UIA 与单测兼容性。
/// 仅在键盘导航时绘制清晰外环，消除 <c>FlatStyle.Flat</c> 点击后的焦点虚线框与高 DPI 1px 细边违和感。
/// </summary>
internal sealed class FluentButton : Button
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private FluentButtonKind _kind = FluentButtonKind.Secondary;
    private bool _hovered;
    private bool _pressed;
    private string? _cachedText;
    private Font? _cachedFont;
    private FluentButtonKind _cachedKind;
    private int _cachedDpi;
    private Size _cachedPreferredSize;

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public FluentButtonKind Kind
    {
        get => _kind;
        set
        {
            if (_kind == value) return;
            _kind = value;
            Invalidate();
        }
    }

    public FluentButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Padding = new Padding(14, 5, 14, 5);
        Margin = new Padding(0, 2, 8, 2);
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = Text ?? "";
        var font = Font;
        var dpi = DeviceDpi;
        if (_cachedDpi == dpi
            && _cachedKind == _kind
            && ReferenceEquals(_cachedFont, font)
            && string.Equals(_cachedText, text, StringComparison.Ordinal))
        {
            return _cachedPreferredSize;
        }
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        var textSize = TextRenderer.MeasureText(text, font, Size.Empty, flags);
        var minH = LogicalToDeviceUnits(30);
        var minW = _kind == FluentButtonKind.Subtle ? LogicalToDeviceUnits(48) : LogicalToDeviceUnits(78);
        var padH = LogicalToDeviceUnits(26);
        var padV = LogicalToDeviceUnits(10);
        var w = Math.Max(minW, textSize.Width + padH);
        var h = Math.Max(minH, textSize.Height + padV);
        _cachedText = text;
        _cachedFont = font;
        _cachedKind = _kind;
        _cachedDpi = dpi;
        _cachedPreferredSize = new Size(w, h);
        return _cachedPreferredSize;
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var parentBack = Parent?.BackColor ?? _palette.CardBack;
        g.Clear(parentBack);

        var scale = DeviceDpi / 96f;
        var inset = Math.Max(1f, scale);
        var rect = new RectangleF(inset, inset, Width - inset * 2f - 0.5f, Height - inset * 2f - 0.5f);
        var radius = 5f * scale;

        Color fill;
        Color border;
        Color textColor;
        var drawBorder = true;

        if (!Enabled)
        {
            fill = _kind == FluentButtonKind.Subtle ? Color.Transparent : _palette.ButtonDisabledBack;
            border = _palette.Divider;
            textColor = _palette.ButtonDisabledText;
            drawBorder = _kind != FluentButtonKind.Subtle;
        }
        else if (_kind == FluentButtonKind.Primary)
        {
            fill = _pressed ? _palette.AccentButtonPressed : _hovered ? _palette.AccentButtonHover : _palette.AccentButtonFill;
            border = fill;
            textColor = _palette.AccentButtonText;
            drawBorder = _palette.IsHighContrast;
        }
        else if (_kind == FluentButtonKind.Subtle)
        {
            fill = _pressed ? _palette.ButtonPressed : _hovered ? _palette.NavHoverFill : Color.Transparent;
            border = _palette.ButtonBorder;
            textColor = _palette.Accent;
            drawBorder = _palette.IsHighContrast && (_hovered || Focused);
        }
        else
        {
            fill = _pressed ? _palette.ButtonPressed : _hovered ? _palette.ButtonHover : _palette.ButtonBack;
            border = _palette.ButtonBorder;
            textColor = _palette.IsHighContrast && (_pressed || _hovered)
                ? SystemColors.HighlightText
                : _palette.ButtonText;
        }

        using var path = FluentSettingsTheme.CreateRoundedRect(rect, radius);
        if (fill != Color.Transparent)
        {
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
        }
        if (drawBorder)
        {
            using var pen = new Pen(border, Math.Max(1f, scale * 0.9f));
            g.DrawPath(pen, path);
        }

        if (Focused && ShowFocusCues)
        {
            var focusRect = RectangleF.Inflate(rect, -1.5f * scale, -1.5f * scale);
            using var focusPath = FluentSettingsTheme.CreateRoundedRect(focusRect, Math.Max(2f, radius - scale));
            using var focusPen = new Pen(_kind == FluentButtonKind.Primary ? _palette.AccentButtonText : _palette.Accent, Math.Max(1.25f, 1.4f * scale));
            g.DrawPath(focusPen, focusPath);
        }

        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, textColor, flags);
    }
}

/// <summary>
/// Win11 NavigationView 风格侧栏导航按钮：左侧 3×16 DIP 圆角蓝条 + 16×16 矢量图标 + 圆角选中底色。
/// </summary>
internal sealed class FluentNavButton : Button
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private bool _selected;
    private bool _hovered;
    private bool _pressed;

    public SetupTab Tab { get; }

    protected override AccessibleObject CreateAccessibilityInstance() => new FluentNavButtonAccessibleObject(this);

    private sealed class FluentNavButtonAccessibleObject : ControlAccessibleObject
    {
        private readonly FluentNavButton _owner;
        public FluentNavButtonAccessibleObject(FluentNavButton owner) : base(owner) => _owner = owner;
        public override AccessibleRole Role => AccessibleRole.PageTab;
        public override AccessibleStates State =>
            base.State | (_owner.Selected ? AccessibleStates.Selected : AccessibleStates.None);
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            Invalidate();
            if (IsHandleCreated)
            {
                AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
                if (_selected) AccessibilityNotifyClients(AccessibleEvents.Selection, -1);
            }
        }
    }

    public FluentNavButton(SetupTab tab, string title)
    {
        Tab = tab;
        Text = title;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Top;
        AutoSize = false;
        Height = 36;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Margin = new Padding(0, 2, 0, 2);
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = LogicalToDeviceUnits(36);
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(_palette.SidebarBack);

        var scale = DeviceDpi / 96f;
        var rect = new RectangleF(1f, 1f, Width - 2.5f, Height - 2.5f);
        var radius = 6f * scale;

        Color? fill = null;
        if (_selected)
            fill = _palette.AccentSoftFill;
        else if (_pressed)
            fill = _palette.ButtonPressed;
        else if (_hovered)
            fill = _palette.NavHoverFill;

        if (fill is { } bg)
        {
            using var path = FluentSettingsTheme.CreateRoundedRect(rect, radius);
            using var brush = new SolidBrush(bg);
            g.FillPath(brush, path);
        }

        if (_selected)
        {
            var pillW = Math.Max(3f, 3f * scale);
            var pillH = Math.Min(Height - 10f * scale, 16f * scale);
            var pillY = (Height - pillH) / 2f;
            var pillRect = new RectangleF(3f * scale, pillY, pillW, pillH);
            using var pillPath = FluentSettingsTheme.CreateRoundedRect(pillRect, pillW / 2f);
            using var pillBrush = new SolidBrush(_palette.IsHighContrast ? _palette.AccentButtonText : _palette.Accent);
            g.FillPath(pillBrush, pillPath);
        }

        if (Focused && ShowFocusCues)
        {
            using var focusPath = FluentSettingsTheme.CreateRoundedRect(rect, radius);
            using var focusPen = new Pen(_palette.Accent, Math.Max(1.25f, 1.4f * scale));
            g.DrawPath(focusPen, focusPath);
        }

        var textColor = _selected
            ? (_palette.IsHighContrast ? _palette.AccentButtonText : _palette.Accent)
            : _palette.TextPrimary;
        var iconColor = _selected ? textColor : _palette.TextSecondary;

        var iconSize = 15f * scale;
        var iconX = 12f * scale;
        var iconY = (Height - iconSize) / 2f;
        FluentSettingsTheme.DrawNavIcon(g, Tab, new RectangleF(iconX, iconY, iconSize, iconSize), iconColor, Math.Max(1.25f, 1.45f * scale));

        var textLeft = (int)Math.Ceiling(iconX + iconSize + 10f * scale);
        var textRect = new Rectangle(textLeft, 0, Math.Max(1, Width - textLeft - (int)(8f * scale)), Height);
        var drawFont = _selected ? UiFonts.Get(Font.Size, bold: true) : Font;
        var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(g, Text, drawFont, textRect, textColor, flags);
    }
}

/// <summary>
/// 紧凑折叠展开按钮：自绘抗锯齿旋转箭头（› / ⌄），取代 "+ " 文本前缀的大框按钮。
/// </summary>
internal sealed class FluentDisclosureButton : Button
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private bool _expanded;
    private bool _hovered;
    private string? _cachedText;
    private Font? _cachedFont;
    private int _cachedDpi;
    private Size _cachedPreferredSize;

    protected override AccessibleObject CreateAccessibilityInstance() => new FluentDisclosureButtonAccessibleObject(this);

    private sealed class FluentDisclosureButtonAccessibleObject : ControlAccessibleObject
    {
        private readonly FluentDisclosureButton _owner;
        public FluentDisclosureButtonAccessibleObject(FluentDisclosureButton owner) : base(owner) => _owner = owner;
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override AccessibleStates State =>
            base.State | (_owner.Expanded ? AccessibleStates.Expanded : AccessibleStates.Collapsed);
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            Invalidate();
            if (IsHandleCreated)
            {
                AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
            }
        }
    }

    public FluentDisclosureButton(string title)
    {
        Text = title;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Margin = new Padding(0, 6, 0, 4);
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = Text ?? "";
        var font = Font;
        var dpi = DeviceDpi;
        if (_cachedDpi == dpi
            && ReferenceEquals(_cachedFont, font)
            && string.Equals(_cachedText, text, StringComparison.Ordinal))
        {
            return _cachedPreferredSize;
        }
        var textSize = TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        var w = textSize.Width + LogicalToDeviceUnits(30);
        var h = Math.Max(LogicalToDeviceUnits(28), textSize.Height + LogicalToDeviceUnits(8));
        _cachedText = text;
        _cachedFont = font;
        _cachedDpi = dpi;
        _cachedPreferredSize = new Size(w, h);
        return _cachedPreferredSize;
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.CardBack);

        var scale = DeviceDpi / 96f;
        var rect = new RectangleF(1f, 1f, Width - 2.5f, Height - 2.5f);
        var radius = 5f * scale;
        if (_hovered)
        {
            using var path = FluentSettingsTheme.CreateRoundedRect(rect, radius);
            using var brush = new SolidBrush(_palette.NavHoverFill);
            g.FillPath(brush, path);
        }
        if (Focused && ShowFocusCues)
        {
            using var path = FluentSettingsTheme.CreateRoundedRect(rect, radius);
            using var pen = new Pen(_palette.Accent, Math.Max(1.25f, 1.4f * scale));
            g.DrawPath(pen, path);
        }

        // 矢量折叠箭头
        var cx = 11f * scale;
        var cy = Height / 2f;
        var s = 3.6f * scale;
        using var arrowPen = new Pen(_palette.Accent, Math.Max(1.3f, 1.5f * scale))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        if (_expanded)
        {
            g.DrawLines(arrowPen, new[]
            {
                new PointF(cx - s, cy - s * 0.45f),
                new PointF(cx, cy + s * 0.55f),
                new PointF(cx + s, cy - s * 0.45f),
            });
        }
        else
        {
            g.DrawLines(arrowPen, new[]
            {
                new PointF(cx - s * 0.45f, cy - s),
                new PointF(cx + s * 0.55f, cy),
                new PointF(cx - s * 0.45f, cy + s),
            });
        }

        var textLeft = (int)Math.Ceiling(22f * scale);
        var textRect = new Rectangle(textLeft, 0, Math.Max(1, Width - textLeft - (int)(6f * scale)), Height);
        var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, Text, Font, textRect, _palette.Accent, flags);
    }
}

/// <summary>
/// Win11 Fluent 2 圆角开关控件：继承 <see cref="CheckBox"/>，天然兼容键盘 Space、Tab、
/// UIA 无障碍、脏检查与现有单测的 <c>CheckBox</c> 反射读取。
/// </summary>
internal sealed class FluentToggleSwitch : CheckBox
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private bool _hovered;

    public FluentToggleSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = false;
        Cursor = Cursors.Hand;
        Text = "";
        Size = new Size(44, 24);
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposedSize) =>
        new(LogicalToDeviceUnits(44), LogicalToDeviceUnits(24));

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.CardBack);

        var scale = DeviceDpi / 96f;
        var trackW = Math.Min(Width - 4f * scale, 40f * scale);
        var trackH = Math.Min(Height - 4f * scale, 20f * scale);
        var trackX = (Width - trackW) / 2f;
        var trackY = (Height - trackH) / 2f;
        var trackRect = new RectangleF(trackX, trackY, trackW, trackH);

        Color trackFill;
        Color knobFill;
        var drawBorder = false;
        Color borderColor = _palette.ToggleOffBorder;

        if (!Enabled)
        {
            trackFill = _palette.ButtonDisabledBack;
            knobFill = _palette.ButtonDisabledText;
            drawBorder = true;
            borderColor = _palette.Divider;
        }
        else if (Checked)
        {
            trackFill = _hovered ? _palette.AccentButtonHover : _palette.AccentButtonFill;
            knobFill = _palette.ToggleOnKnob;
            drawBorder = _palette.IsHighContrast;
            borderColor = _palette.AccentButtonText;
        }
        else
        {
            trackFill = _hovered ? _palette.ToggleOffTrackHover : _palette.ToggleOffTrack;
            knobFill = _palette.ToggleOffKnob;
            drawBorder = true;
        }

        using (var trackPath = FluentSettingsTheme.CreateRoundedRect(trackRect, trackH / 2f))
        {
            using var trackBrush = new SolidBrush(trackFill);
            g.FillPath(trackBrush, trackPath);
            if (drawBorder)
            {
                using var borderPen = new Pen(borderColor, Math.Max(1f, scale));
                g.DrawPath(borderPen, trackPath);
            }
        }

        var knobMargin = 3f * scale;
        var knobD = Math.Max(6f, trackH - knobMargin * 2f);
        var knobX = Checked ? trackRect.Right - knobMargin - knobD : trackRect.Left + knobMargin;
        var knobY = trackRect.Top + (trackH - knobD) / 2f;
        using (var knobBrush = new SolidBrush(knobFill))
        {
            g.FillEllipse(knobBrush, knobX, knobY, knobD, knobD);
        }

        if (Focused && ShowFocusCues)
        {
            var focusRect = RectangleF.Inflate(trackRect, 1.5f * scale, 1.5f * scale);
            using var focusPath = FluentSettingsTheme.CreateRoundedRect(focusRect, focusRect.Height / 2f);
            using var focusPen = new Pen(_palette.Accent, Math.Max(1.25f, 1.4f * scale));
            g.DrawPath(focusPen, focusPath);
        }
    }
}

/// <summary>
/// Win11 Fluent 2 精确十进制滑块 + 右侧读数标签（用于浮窗不透明度与 LLM 温度）。
/// 保留完整小数边界（无损加载 ConfigLimits 最小/最大值）与键盘微调能力。
/// </summary>
internal sealed class FluentSlider : Control
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private decimal _minimum;
    private decimal _maximum = 1m;
    private decimal _increment = 0.05m;
    private decimal _value;
    private int _decimalPlaces = 2;
    private bool _dragging;
    private bool _hovered;

    public event EventHandler? ValueChanged;

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<decimal, string>? FormatValue { get; set; }

    protected override AccessibleObject CreateAccessibilityInstance() => new FluentSliderAccessibleObject(this);

    private sealed class FluentSliderAccessibleObject : ControlAccessibleObject
    {
        private readonly FluentSlider _owner;
        public FluentSliderAccessibleObject(FluentSlider owner) : base(owner) => _owner = owner;
        public override AccessibleRole Role => AccessibleRole.Slider;
        public override string Value
        {
            get
            {
                var current = _owner.Value;
                return _owner.FormatValue?.Invoke(current)
                    ?? current.ToString($"F{_owner._decimalPlaces}", System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Minimum
    {
        get => _minimum;
        set { _minimum = value; if (_value < _minimum) Value = _minimum; Invalidate(); }
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Maximum
    {
        get => _maximum;
        set { _maximum = value; if (_value > _maximum) Value = _maximum; Invalidate(); }
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Increment
    {
        get => _increment;
        set { _increment = value > 0m ? value : 0.01m; }
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int DecimalPlaces
    {
        get => _decimalPlaces;
        set { _decimalPlaces = Math.Clamp(value, 0, 4); Invalidate(); }
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Value
    {
        get => _value;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, _decimalPlaces, MidpointRounding.AwayFromZero), _minimum, _maximum);
            if (_value == clamped) return;
            _value = clamped;
            Invalidate();
            if (IsHandleCreated)
            {
                AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            }
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public FluentSlider()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        Cursor = Cursors.Hand;
        Size = new Size(220, 28);
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var w = proposedSize.Width is > 0 and < int.MaxValue ? proposedSize.Width : LogicalToDeviceUnits(220);
        return new Size(w, LogicalToDeviceUnits(28));
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown
        || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Enabled) return;
        switch (e.KeyCode)
        {
            case Keys.Left or Keys.Down: Value = _value - _increment; e.Handled = true; break;
            case Keys.Right or Keys.Up: Value = _value + _increment; e.Handled = true; break;
            case Keys.PageDown: Value = _value - _increment * 4m; e.Handled = true; break;
            case Keys.PageUp: Value = _value + _increment * 4m; e.Handled = true; break;
            case Keys.Home: Value = _minimum; e.Handled = true; break;
            case Keys.End: Value = _maximum; e.Handled = true; break;
        }
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Enabled || e.Button != MouseButtons.Left) return;
        Focus();
        _dragging = true;
        Capture = true;
        UpdateFromPointer(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) UpdateFromPointer(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_dragging) return;
        _dragging = false;
        Capture = false;
        Invalidate();
    }

    private (float Left, float Right, int LabelWidth) TrackGeometry()
    {
        var scale = DeviceDpi / 96f;
        var labelWidth = (int)Math.Round(46f * scale);
        var thumbR = 8f * scale;
        var left = thumbR + 2f * scale;
        var right = Math.Max(left + 20f * scale, Width - labelWidth - 8f * scale - thumbR);
        return (left, right, labelWidth);
    }

    private void UpdateFromPointer(int x)
    {
        var (left, right, _) = TrackGeometry();
        var span = Math.Max(1f, right - left);
        var ratio = Math.Clamp((x - left) / span, 0f, 1f);
        var raw = _minimum + (decimal)ratio * (_maximum - _minimum);
        var steps = Math.Round((raw - _minimum) / _increment, MidpointRounding.AwayFromZero);
        Value = _minimum + steps * _increment;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.CardBack);

        var scale = DeviceDpi / 96f;
        var (left, right, labelWidth) = TrackGeometry();
        var cy = Height / 2f;
        var trackH = Math.Max(4f, 4f * scale);
        var range = _maximum - _minimum;
        var ratio = range <= 0m ? 0f : (float)((_value - _minimum) / range);
        ratio = Math.Clamp(ratio, 0f, 1f);
        var thumbX = left + (right - left) * ratio;

        var trackRect = new RectangleF(left, cy - trackH / 2f, Math.Max(4f, right - left), trackH);
        using (var trackPath = FluentSettingsTheme.CreateRoundedRect(trackRect, trackH / 2f))
        using (var trackBrush = new SolidBrush(_palette.SliderTrack))
        {
            g.FillPath(trackBrush, trackPath);
        }

        if (thumbX > left + 1f)
        {
            var fillRect = new RectangleF(left, cy - trackH / 2f, Math.Max(trackH, thumbX - left), trackH);
            using var fillPath = FluentSettingsTheme.CreateRoundedRect(fillRect, trackH / 2f);
            using var fillBrush = new SolidBrush(Enabled ? _palette.Accent : _palette.ButtonDisabledText);
            g.FillPath(fillBrush, fillPath);
        }

        var outerR = (_dragging ? 8.5f : _hovered ? 8f : 7.5f) * scale;
        var innerR = (_dragging ? 4.2f : _hovered ? 4.8f : 4.2f) * scale;
        var outerRect = new RectangleF(thumbX - outerR, cy - outerR, outerR * 2f, outerR * 2f);
        using (var outerBrush = new SolidBrush(_palette.SliderThumbFill))
        using (var ringPen = new Pen(Enabled ? _palette.SliderThumbRing : _palette.ButtonDisabledText, Math.Max(1.5f, 1.6f * scale)))
        {
            g.FillEllipse(outerBrush, outerRect);
            g.DrawEllipse(ringPen, outerRect);
        }
        using (var innerBrush = new SolidBrush(Enabled ? _palette.Accent : _palette.ButtonDisabledText))
        {
            g.FillEllipse(innerBrush, thumbX - innerR, cy - innerR, innerR * 2f, innerR * 2f);
        }

        if (Focused && ShowFocusCues)
        {
            var focusRect = new RectangleF(1f, 1f, Width - labelWidth - 4f * scale, Height - 2.5f);
            using var focusPath = FluentSettingsTheme.CreateRoundedRect(focusRect, 5f * scale);
            using var focusPen = new Pen(_palette.Accent, Math.Max(1.25f, 1.4f * scale));
            g.DrawPath(focusPen, focusPath);
        }

        var displayText = FormatValue?.Invoke(_value) ?? _value.ToString($"F{_decimalPlaces}", CultureInfo.InvariantCulture);
        var labelRect = new Rectangle(Width - labelWidth, 0, labelWidth, Height);
        var flags = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, displayText, Font, labelRect, Enabled ? _palette.TextSecondary : _palette.ButtonDisabledText, flags);
    }
}

/// <summary>防滚轮误改值的下拉框：未获得焦点或未展开时把鼠标滚轮转交外层页面滚动。</summary>
internal sealed class FluentComboBox : ComboBox
{
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEWHEEL && !DroppedDown && !Focused)
        {
            if (WheelForwarder.ForwardToScrollParent(this, ref m)) return;
        }
        base.WndProc(ref m);
    }
}

/// <summary>纯逻辑数字框编辑解析：不依赖 WinForms 运行时，供 <see cref="FluentNumericUpDown"/> 与跨平台单测共用。</summary>
internal static class NumericEditHelper
{
    public static decimal ParseUncommitted(
        string? rawText,
        bool userEdit,
        decimal committedValue,
        decimal minimum,
        decimal maximum,
        int decimalPlaces,
        IFormatProvider? formatProvider = null)
    {
        var fallback = Math.Clamp(committedValue, minimum, maximum);
        if (!userEdit) return fallback;
        var trimmed = (rawText ?? "").Trim();
        if (trimmed.Length == 0) return fallback;
        var provider = formatProvider ?? CultureInfo.CurrentCulture;
        if (decimal.TryParse(trimmed, NumberStyles.Number, provider, out var parsed)
            || (!ReferenceEquals(provider, CultureInfo.InvariantCulture)
                && decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out parsed)))
        {
            var rounded = Math.Round(parsed, decimalPlaces, MidpointRounding.AwayFromZero);
            return Math.Clamp(rounded, minimum, maximum);
        }
        return fallback;
    }
}

/// <summary>
/// 防滚轮误改值且支持无干扰编辑的数字框：
/// 1. 未获得焦点时把鼠标滚轮转交外层页面滚动；
/// 2. 用户键入多位数期间（<see cref="UpDownBase.UserEdit"/> 为 true），经由 <see cref="UncommittedValue"/>
///    读取预览值而不触发 <see cref="NumericUpDown.ValidateEditText"/>，避免刚输入首字符（如准备输入 4096 先键入 "4"）
///    就被脏检查立刻夹逼并覆写为下限。
/// </summary>
internal sealed class FluentNumericUpDown : NumericUpDown
{
    private decimal _committedValue;

    /// <summary>用户正在编辑内部文本框时触发，供宿主即时更新脏状态而不中断输入。</summary>
    public event EventHandler? EditedTextChanged;

    /// <summary>
    /// 读取当前有效数值但不强制提交正在编辑中的文本；编辑尚未结束时绝不覆写文本框内容。
    /// </summary>
    public decimal UncommittedValue => UserEdit
        ? NumericEditHelper.ParseUncommitted(Text, userEdit: true, _committedValue, Minimum, Maximum, DecimalPlaces)
        : base.Value;

    protected override void OnValueChanged(EventArgs e)
    {
        if (!UserEdit) _committedValue = base.Value;
        base.OnValueChanged(e);
    }

    protected override void UpdateEditText()
    {
        base.UpdateEditText();
        if (!UserEdit) _committedValue = base.Value;
    }

    protected override void OnTextBoxTextChanged(object? source, EventArgs e)
    {
        base.OnTextBoxTextChanged(source, e);
        if (UserEdit)
        {
            EditedTextChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEWHEEL && !Focused && !ContainsFocus)
        {
            if (WheelForwarder.ForwardToScrollParent(this, ref m)) return;
        }
        base.WndProc(ref m);
    }
}

internal static class WheelForwarder
{
    public static bool ForwardToScrollParent(Control source, ref Message m)
    {
        for (var p = source.Parent; p is not null; p = p.Parent)
        {
            if (p is ScrollableControl { AutoScroll: true } scroll && scroll.IsHandleCreated)
            {
                SendMessageW(scroll.Handle, (uint)m.Msg, m.WParam, m.LParam);
                return true;
            }
        }
        return false;
    }
}

/// <summary>Fluent 2 圆角细条进度条（6 DIP 高），替代 Win32 复古宽绿块。</summary>
internal sealed class FluentProgressBar : Control
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private int _value;

    protected override AccessibleObject CreateAccessibilityInstance() => new FluentProgressBarAccessibleObject(this);

    private sealed class FluentProgressBarAccessibleObject : ControlAccessibleObject
    {
        private readonly FluentProgressBar _owner;
        public FluentProgressBarAccessibleObject(FluentProgressBar owner) : base(owner) => _owner = owner;
        public override AccessibleRole Role => AccessibleRole.ProgressBar;
        public override string Value => $"{_owner.Value}%";
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (_value == clamped) return;
            _value = clamped;
            Invalidate();
            if (IsHandleCreated)
            {
                AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            }
        }
    }

    public FluentProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Top;
        Height = 6;
        Margin = new Padding(0, 6, 0, 6);
        TabStop = false;
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = LogicalToDeviceUnits(6);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.CardBack);
        if (Width <= 2 || Height <= 2) return;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        var radius = rect.Height / 2f;
        using (var trackPath = FluentSettingsTheme.CreateRoundedRect(rect, radius))
        using (var trackBrush = new SolidBrush(_palette.SliderTrack))
        {
            g.FillPath(trackBrush, trackPath);
        }
        if (_value <= 0) return;
        var fillW = Math.Max(rect.Height, rect.Width * (_value / 100f));
        var fillRect = new RectangleF(rect.X, rect.Y, Math.Min(rect.Width, fillW), rect.Height);
        using var fillPath = FluentSettingsTheme.CreateRoundedRect(fillRect, radius);
        using var fillBrush = new SolidBrush(_palette.Accent);
        g.FillPath(fillBrush, fillPath);
    }
}

/// <summary>快捷键圆角键帽预览条 + 主按钮组合容器。</summary>
internal sealed class FluentHotkeyBadge : Panel
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;

    public FluentHotkeyBadge()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14, 6, 14, 6);
        Margin = new Padding(0, 2, 10, 2);
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        BackColor = palette.AccentSoftFill;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.CardBack);
        var scale = DeviceDpi / 96f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = FluentSettingsTheme.CreateRoundedRect(rect, 6f * scale);
        using var brush = new SolidBrush(_palette.AccentSoftFill);
        using var pen = new Pen(_palette.AccentSoftBorder, Math.Max(1f, scale));
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
    }
}

/// <summary>1px 水平细分割线（用于侧栏分组）。</summary>
internal sealed class FluentDivider : Control
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;

    public FluentDivider()
    {
        Dock = DockStyle.Top;
        Height = 1;
        Margin = new Padding(6, 10, 6, 10);
        TabStop = false;
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        BackColor = palette.SidebarBorder;
        Invalidate();
    }
}

/// <summary>圆角双缓冲警告横幅（顶部麦克风权限提示）。</summary>
internal sealed class FluentBannerPanel : Panel
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;

    public FluentBannerPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Fill;
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        BackColor = palette.BannerBack;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(_palette.BannerBorder, Math.Max(1f, DeviceDpi / 96f));
        e.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
    }
}

/// <summary>
/// 密钥输入框 + 右侧「显示 / 隐藏」切换按钮组合容器。
/// 直接托管原 <see cref="TextBox"/>，保留 <c>Field&lt;TextBox&gt;</c> 反射与事件绑定语义。
/// </summary>
internal sealed class SecretInputRow : Panel
{
    private readonly TextBox _input;
    private readonly FluentButton _toggle;
    private readonly string _showText;
    private readonly string _hideText;
    private bool _layingOut;

    public SecretInputRow(TextBox input, string showText, string hideText)
    {
        _input = input;
        _showText = showText;
        _hideText = hideText;
        DoubleBuffered = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = Padding.Empty;

        _input.Dock = DockStyle.None;
        _input.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _input.UseSystemPasswordChar = true;

        _toggle = new FluentButton
        {
            Text = _showText,
            Kind = FluentButtonKind.Secondary,
            Dock = DockStyle.None,
            Anchor = AnchorStyles.Top | AnchorStyles.Left,
            Margin = Padding.Empty,
        };
        _toggle.Click += (_, _) =>
        {
            _input.UseSystemPasswordChar = !_input.UseSystemPasswordChar;
            _toggle.Text = _input.UseSystemPasswordChar ? _showText : _hideText;
            PerformLayout();
        };

        Controls.Add(_input);
        Controls.Add(_toggle);
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        BackColor = palette.CardBack;
        _input.BackColor = palette.InputBack;
        _input.ForeColor = palette.InputText;
        _toggle.ApplyTheme(palette);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var width = proposedSize.Width is > 0 and < int.MaxValue ? proposedSize.Width : Math.Max(1, Width);
        var inputH = _input.GetPreferredSize(new Size(width, 0)).Height;
        var toggleSize = _toggle.GetPreferredSize(Size.Empty);
        return new Size(width, Math.Max(inputH, toggleSize.Height));
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_layingOut || ClientSize.Width <= 0) return;
        _layingOut = true;
        try
        {
            var gap = LogicalToDeviceUnits(8);
            var toggleSize = _toggle.GetPreferredSize(Size.Empty);
            var inputW = Math.Max(LogicalToDeviceUnits(60), ClientSize.Width - toggleSize.Width - gap);
            var inputH = _input.GetPreferredSize(new Size(inputW, 0)).Height;
            var rowH = Math.Max(inputH, toggleSize.Height);
            _input.Bounds = new Rectangle(0, (rowH - inputH) / 2, inputW, inputH);
            _toggle.Bounds = new Rectangle(inputW + gap, (rowH - toggleSize.Height) / 2, toggleSize.Width, toggleSize.Height);
        }
        finally { _layingOut = false; }
    }
}

/// <summary>双缓冲滚动页容器：超宽屏下通过对称水平内边距将内容优雅居中限宽，避免文字与控件被拉成面条。</summary>
internal sealed class FluentScrollPanel : Panel
{
    private const int MaxContentWidthDip = 720;
    private bool _updatingPadding;

    public FluentScrollPanel()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        Dock = DockStyle.Fill;
        Padding = new Padding(24, 18, 24, 18);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        if (!_updatingPadding && ClientSize.Width > 0)
        {
            var padH = LogicalToDeviceUnits(24);
            var padTop = LogicalToDeviceUnits(18);
            var padBottom = LogicalToDeviceUnits(18);
            var maxW = LogicalToDeviceUnits(MaxContentWidthDip);
            var extra = Math.Max(0, ClientSize.Width - padH * 2 - maxW);
            var side = padH + extra / 2;
            var desired = new Padding(side, padTop, side, padBottom);
            if (Padding != desired)
            {
                // 暂停布局再写 Padding，避免 Padding setter 同步重入跑一遍全页布局后下面 base.OnLayout 又重跑一遍。
                _updatingPadding = true;
                SuspendLayout();
                try { Padding = desired; }
                finally
                {
                    ResumeLayout(performLayout: false);
                    _updatingPadding = false;
                }
            }
        }
        base.OnLayout(levent);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        PerformLayout();
    }
}

/// <summary>
/// 响应式底部操作栏：宽屏下状态提示与按钮单行紧凑排布（~50 DIP，带状态圆点与 1px 顶部分割线）；
/// 窄屏或长错误提示时自动折为两行，确保保存/撤销按钮始终完整可见。
/// </summary>
internal sealed class SettingsFooterBar : Panel
{
    private readonly Label _statusLabel;
    private readonly Button _discardButton;
    private readonly Button _saveButton;
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private bool _layingOut;
    private Rectangle _dotBounds;

    public SettingsFooterBar(Label statusLabel, Button discardButton, Button saveButton)
    {
        _statusLabel = statusLabel;
        _discardButton = discardButton;
        _saveButton = saveButton;

        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;

        _statusLabel.Dock = DockStyle.None;
        _statusLabel.AutoSize = false;
        _discardButton.Dock = DockStyle.None;
        _saveButton.Dock = DockStyle.None;

        Controls.Add(_statusLabel);
        Controls.Add(_discardButton);
        Controls.Add(_saveButton);

        _statusLabel.TextChanged += (_, _) => RequestRelayout();
        _statusLabel.ForeColorChanged += (_, _) => Invalidate();
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        BackColor = palette.FooterBack;
        _statusLabel.BackColor = palette.FooterBack;
        Invalidate();
    }

    private void RequestRelayout()
    {
        if (!IsHandleCreated && !Visible) return;
        PerformLayout();
        if (Visible) Parent?.PerformLayout();
        Invalidate();
    }

    private (Rectangle Dot, Rectangle Status, Rectangle Discard, Rectangle Save, int Height) Measure(int width)
    {
        width = Math.Max(1, width);
        var padH = LogicalToDeviceUnits(22);
        var padV = LogicalToDeviceUnits(10);
        var gap = LogicalToDeviceUnits(8);
        var dotSize = LogicalToDeviceUnits(8);
        var dotGap = LogicalToDeviceUnits(8);
        var innerW = Math.Max(1, width - padH * 2);

        var saveSize = _saveButton.GetPreferredSize(Size.Empty);
        var discardSize = _discardButton.GetPreferredSize(Size.Empty);
        var buttonsH = Math.Max(saveSize.Height, discardSize.Height);
        var buttonsTotalW = saveSize.Width + gap + discardSize.Width;

        var hasText = !string.IsNullOrEmpty(_statusLabel.Text);
        var dotAdvance = hasText ? dotSize + dotGap : 0;
        var singleRowStatusMaxW = innerW - buttonsTotalW - LogicalToDeviceUnits(16) - dotAdvance;

        var singleLineStatusW = hasText
            ? TextRenderer.MeasureText(_statusLabel.Text, _statusLabel.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + LogicalToDeviceUnits(4)
            : 0;
        var singleLineStatusH = hasText
            ? _statusLabel.GetPreferredSize(new Size(Math.Max(1, singleRowStatusMaxW), 0)).Height
            : 0;

        var canSingleRow = singleRowStatusMaxW >= LogicalToDeviceUnits(120)
            && (!hasText || (singleLineStatusW <= singleRowStatusMaxW && singleLineStatusH <= buttonsH + LogicalToDeviceUnits(4)));

        if (canSingleRow)
        {
            var rowH = Math.Max(buttonsH, singleLineStatusH);
            var top = padV;
            var saveX = padH + innerW - saveSize.Width;
            var discardX = saveX - gap - discardSize.Width;
            var statusX = padH + dotAdvance;
            var statusW = Math.Max(1, discardX - LogicalToDeviceUnits(12) - statusX);
            var statusY = top + Math.Max(0, (rowH - singleLineStatusH) / 2);
            var dotRect = hasText
                ? new Rectangle(padH, top + (rowH - dotSize) / 2, dotSize, dotSize)
                : Rectangle.Empty;

            return (
                dotRect,
                new Rectangle(statusX, statusY, statusW, singleLineStatusH),
                new Rectangle(discardX, top + (rowH - discardSize.Height) / 2, discardSize.Width, discardSize.Height),
                new Rectangle(saveX, top + (rowH - saveSize.Height) / 2, saveSize.Width, saveSize.Height),
                padV * 2 + rowH);
        }

        // 两行回退：状态折行在上，按钮右对齐在下（窄窗口或长报错永不裁切按钮）。
        var y = padV;
        var statusAreaW = Math.Max(1, innerW - dotAdvance);
        var wrappedH = hasText ? _statusLabel.GetPreferredSize(new Size(statusAreaW, 0)).Height : 0;
        var dotR = hasText
            ? new Rectangle(padH, y + Math.Max(0, (_statusLabel.Font.Height - dotSize) / 2), dotSize, dotSize)
            : Rectangle.Empty;
        var statusR = hasText ? new Rectangle(padH + dotAdvance, y, statusAreaW, wrappedH) : Rectangle.Empty;
        if (hasText) y += wrappedH + LogicalToDeviceUnits(8);

        Rectangle discardR;
        Rectangle saveR;
        if (buttonsTotalW <= innerW)
        {
            var saveX = padH + innerW - saveSize.Width;
            var discardX = saveX - gap - discardSize.Width;
            saveR = new Rectangle(saveX, y + (buttonsH - saveSize.Height) / 2, saveSize.Width, saveSize.Height);
            discardR = new Rectangle(discardX, y + (buttonsH - discardSize.Height) / 2, discardSize.Width, discardSize.Height);
            y += buttonsH;
        }
        else
        {
            saveR = new Rectangle(Math.Max(padH, padH + innerW - saveSize.Width), y, Math.Min(innerW, saveSize.Width), saveSize.Height);
            y += saveSize.Height + LogicalToDeviceUnits(6);
            discardR = new Rectangle(Math.Max(padH, padH + innerW - discardSize.Width), y, Math.Min(innerW, discardSize.Width), discardSize.Height);
            y += discardSize.Height;
        }

        return (dotR, statusR, discardR, saveR, y + padV);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var width = proposedSize.Width is > 0 and < int.MaxValue ? proposedSize.Width : Math.Max(1, Width);
        return new Size(width, Measure(width).Height);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_layingOut || ClientSize.Width <= 0) return;
        _layingOut = true;
        try
        {
            var layout = Measure(ClientSize.Width);
            _dotBounds = layout.Dot;
            _statusLabel.Bounds = layout.Status;
            _discardButton.Bounds = layout.Discard;
            _saveButton.Bounds = layout.Save;
        }
        finally { _layingOut = false; }
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        RequestRelayout();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(_palette.FooterBack);

        using (var pen = new Pen(_palette.FooterBorder, Math.Max(1f, DeviceDpi / 96f)))
        {
            g.DrawLine(pen, 0, 0, Width, 0);
        }

        if (!_dotBounds.IsEmpty && !string.IsNullOrEmpty(_statusLabel.Text))
        {
            using var brush = new SolidBrush(_statusLabel.ForeColor);
            g.FillEllipse(brush, _dotBounds);
        }
    }
}
