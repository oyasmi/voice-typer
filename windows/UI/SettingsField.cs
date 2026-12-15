using System;
using System.Drawing;
using System.Windows.Forms;

namespace VoiceTyper.UI;

/// <summary>
/// 设置字段：根据实际可用宽度排列说明和编辑器，不让长文字的首选宽度反向撑大页面。
/// 只重排原控件，不重建、移除或改变 Tab 顺序；并排模式下编辑器按行高垂直居中对齐。
/// </summary>
internal sealed class SettingsField : Panel
{
    private readonly Label _title;
    private readonly Label _description;
    private readonly Control _editor;
    private readonly bool _fullWidth;
    private readonly int _editorWidth;
    private bool _layingOut;
    private string? _cachedTitleText;
    private Font? _cachedTitleFont;
    private int _cachedTitleWidth;
    private int _cachedTitleDpi;
    private int _cachedTitleHeight;
    private string? _cachedDescText;
    private Font? _cachedDescFont;
    private int _cachedDescWidth;
    private int _cachedDescDpi;
    private int _cachedDescHeight;

    /// <summary>字段可用宽度低于此逻辑像素值时由左右并排转为上下堆叠（收敛至 460 DIP，适配 700–860 DIP 精致窗宽）。</summary>
    internal const int StackBreakpointDip = 460;

    public SettingsField(Label title, Label description, Control editor, bool fullWidth, int editorWidth)
    {
        _title = title;
        _description = description;
        _editor = editor;
        _fullWidth = fullWidth;
        _editorWidth = editorWidth;
        DoubleBuffered = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Top;
        Margin = new Padding(0, 7, 0, 7);
        foreach (var control in new Control[] { title, description, editor })
        {
            control.Dock = DockStyle.None;
            control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            control.Margin = Padding.Empty;
        }
        title.AutoSize = description.AutoSize = false;
        title.TabStop = description.TabStop = false;
        title.UseMnemonic = description.UseMnemonic = false;
        if (string.IsNullOrEmpty(editor.AccessibleName) && !string.IsNullOrWhiteSpace(title.Text))
        {
            editor.AccessibleName = title.Text;
        }
        Controls.AddRange(new Control[] { title, description, editor });
        editor.TabIndex = 0;
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        var back = Parent?.BackColor ?? palette.CardBack;
        BackColor = back;
        _title.BackColor = back;
        _description.BackColor = back;
        _title.ForeColor = palette.TextPrimary;
        _description.ForeColor = palette.TextSecondary;
    }

    private (Rectangle Title, Rectangle Description, Rectangle Editor, int Height) Measure(int width)
    {
        width = Math.Max(1, width);
        var stacked = _fullWidth || width < LogicalToDeviceUnits(StackBreakpointDip);
        var editorWidth = _fullWidth ? width : Math.Min(width, LogicalToDeviceUnits(_editorWidth));
        var gap = LogicalToDeviceUnits(20);
        var textWidth = stacked ? width : Math.Max(1, width - editorWidth - gap);

        var hasDescription = !string.IsNullOrWhiteSpace(_description.Text);
        var titleHeight = MeasureLabelHeight(
            _title, textWidth,
            ref _cachedTitleText, ref _cachedTitleFont, ref _cachedTitleWidth, ref _cachedTitleDpi, ref _cachedTitleHeight);
        var descriptionHeight = hasDescription
            ? MeasureLabelHeight(
                _description, textWidth,
                ref _cachedDescText, ref _cachedDescFont, ref _cachedDescWidth, ref _cachedDescDpi, ref _cachedDescHeight)
            : 0;
        var descriptionGap = hasDescription ? LogicalToDeviceUnits(3) : 0;
        var textHeight = titleHeight + descriptionGap + descriptionHeight;

        var editorHeight = _editor.GetPreferredSize(new Size(editorWidth, 0)).Height;
        if (editorHeight <= 0) editorHeight = _editor.Height;

        if (stacked)
        {
            var editorTop = textHeight + LogicalToDeviceUnits(8);
            var totalHeight = editorTop + editorHeight;
            return (
                new Rectangle(0, 0, textWidth, titleHeight),
                hasDescription ? new Rectangle(0, titleHeight + descriptionGap, textWidth, descriptionHeight) : Rectangle.Empty,
                new Rectangle(0, editorTop, editorWidth, editorHeight),
                totalHeight);
        }

        // 左右并排时：整体行高取两者最大，文字块与编辑器各自垂直居中，彻底消除右上角悬空感。
        var rowHeight = Math.Max(textHeight, editorHeight);
        var textTop = Math.Max(0, (rowHeight - textHeight) / 2);
        var editorY = Math.Max(0, (rowHeight - editorHeight) / 2);
        return (
            new Rectangle(0, textTop, textWidth, titleHeight),
            hasDescription ? new Rectangle(0, textTop + titleHeight + descriptionGap, textWidth, descriptionHeight) : Rectangle.Empty,
            new Rectangle(width - editorWidth, editorY, editorWidth, editorHeight),
            rowHeight);
    }

    private int MeasureLabelHeight(
        Label label,
        int maxWidth,
        ref string? cachedText,
        ref Font? cachedFont,
        ref int cachedWidth,
        ref int cachedDpi,
        ref int cachedHeight)
    {
        var text = label.Text;
        if (string.IsNullOrEmpty(text)) return 0;
        var font = label.Font;
        var dpi = DeviceDpi;
        if (cachedWidth == maxWidth
            && cachedDpi == dpi
            && ReferenceEquals(cachedFont, font)
            && string.Equals(cachedText, text, StringComparison.Ordinal))
        {
            return cachedHeight;
        }
        var measured = TextRenderer.MeasureText(
            text,
            font,
            new Size(Math.Max(1, maxWidth), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
        var height = measured.Height + Math.Max(2, LogicalToDeviceUnits(2));
        cachedText = text;
        cachedFont = font;
        cachedWidth = maxWidth;
        cachedDpi = dpi;
        cachedHeight = height;
        return height;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        if (_editor is null) return base.GetPreferredSize(proposedSize);
        var width = proposedSize.Width is > 0 and < int.MaxValue ? proposedSize.Width : Width;
        return new Size(width, Measure(width).Height);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_editor is null || _layingOut) return;
        _layingOut = true;
        try
        {
            var layout = Measure(ClientSize.Width);
            _title.Bounds = layout.Title;
            _description.Visible = !layout.Description.IsEmpty;
            _description.Bounds = layout.Description;
            _editor.Bounds = layout.Editor;
        }
        finally { _layingOut = false; }
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        PerformLayout();
    }
}
