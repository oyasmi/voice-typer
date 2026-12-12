using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace VoiceTyper.UI;

/// <summary>
/// 设置页的单列纵向容器。嵌套 TableLayoutPanel 默认会按内容的自然宽度测量高度，
/// 再把实际多出来的高度留给最后一行，导致宽卡片仍保留窄布局的空白。
/// 统一用分配到的宽度测量每个可见子项，实际排列仍由 WinForms 处理。
/// 启用 <see cref="IsCard"/> 时自动绘制 Win11 Fluent 2 圆角卡片外框与行间极细分割线。
/// </summary>
internal class SettingsStack : TableLayoutPanel
{
    private FluentSettingsPalette _palette = FluentSettingsTheme.Current;
    private readonly List<Control> _dividerScratch = new();

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsCard { get; set; }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool DrawRowDividers { get; set; }

    public SettingsStack()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    public void ApplyTheme(FluentSettingsPalette palette)
    {
        _palette = palette;
        if (IsCard) BackColor = palette.CardBack;
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var width = proposedSize.Width is > 0 and < int.MaxValue ? proposedSize.Width : Math.Max(1, Width);
        var available = Math.Max(1, width - Padding.Horizontal);
        var height = Padding.Vertical;
        foreach (Control child in Controls)
        {
            if (!child.Visible) continue;
            var childWidth = Math.Max(1, available - child.Margin.Horizontal);
            // 多行诊断框保留用户可滚动的固定视口，其他 AutoSize 控件按当前宽度折行。
            var childHeight = child.AutoSize && child is not TextBox { Multiline: true }
                ? child.GetPreferredSize(new Size(childWidth, 0)).Height : child.Height;
            height += Math.Max(child.MinimumSize.Height, childHeight) + child.Margin.Vertical;
        }
        return new Size(width, height);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!IsCard)
        {
            base.OnPaintBackground(e);
            return;
        }

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.WindowBack);

        var scale = DeviceDpi / 96f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        var radius = 8f * scale;
        using var path = FluentSettingsTheme.CreateRoundedRect(rect, radius);
        using var fill = new SolidBrush(_palette.CardBack);
        using var border = new Pen(_palette.CardBorder, Math.Max(1f, scale));
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        if (!DrawRowDividers) return;

        // 在相邻可见主设置项之间绘制 1px 极淡行分割线（不增加额外布局高度）；复用集合避免每帧分配。
        _dividerScratch.Clear();
        foreach (Control child in Controls)
        {
            if (child.Visible && child.Height > 0) _dividerScratch.Add(child);
        }
        if (_dividerScratch.Count < 2) return;
        _dividerScratch.Sort(static (a, b) => a.Top.CompareTo(b.Top));

        var lineLeft = Padding.Left;
        var lineRight = Width - Padding.Right;
        if (lineRight <= lineLeft) return;

        using var dividerPen = new Pen(_palette.Divider, Math.Max(1f, scale * 0.9f));
        for (var i = 0; i < _dividerScratch.Count - 1; i++)
        {
            var current = _dividerScratch[i];
            var next = _dividerScratch[i + 1];
            // 仅在独立字段或独立分段之间画线，避免在「按钮 + 状态提示」或「折叠开关 + 展开内容」之间生硬切断。
            if (!ShouldDrawDividerBetween(current, next)) continue;
            var y = (current.Bottom + next.Top) / 2f;
            g.DrawLine(dividerPen, lineLeft, y, lineRight, y);
        }
    }

    private static bool ShouldDrawDividerBetween(Control upper, Control lower)
    {
        if (upper is FluentDisclosureButton) return false;
        if (lower is Label) return false;
        return upper is SettingsField || lower is SettingsField;
    }
}
