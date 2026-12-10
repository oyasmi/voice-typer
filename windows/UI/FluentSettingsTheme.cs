using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

/// <summary>
/// 设置窗口 Fluent Design 2 语义色板（浅色 / 深色 / Windows 高对比度三套）。
/// 浅深判定与 .NET 10 WinForms 的 <see cref="Application.IsDarkModeEnabled"/> 保持同源，
/// 避免原生控件（TextBox / ComboBox / ScrollBar）与自绘卡片出现浅深错配。
/// </summary>
internal sealed record FluentSettingsPalette(
    bool IsDark,
    bool IsHighContrast,
    Color WindowBack,
    Color SidebarBack,
    Color SidebarBorder,
    Color CardBack,
    Color CardBorder,
    Color Divider,
    Color FooterBack,
    Color FooterBorder,
    Color TextPrimary,
    Color TextSecondary,
    Color Accent,
    Color AccentHover,
    Color AccentPressed,
    Color AccentButtonFill,
    Color AccentButtonHover,
    Color AccentButtonPressed,
    Color AccentButtonText,
    Color AccentSoftFill,
    Color AccentSoftBorder,
    Color NavHoverFill,
    Color ButtonBack,
    Color ButtonHover,
    Color ButtonPressed,
    Color ButtonBorder,
    Color ButtonText,
    Color ButtonDisabledBack,
    Color ButtonDisabledText,
    Color InputBack,
    Color InputText,
    Color Success,
    Color Warning,
    Color Danger,
    Color BannerBack,
    Color BannerBorder,
    Color BannerText,
    Color ToggleOffTrack,
    Color ToggleOffTrackHover,
    Color ToggleOffBorder,
    Color ToggleOffKnob,
    Color ToggleOnKnob,
    Color SliderTrack,
    Color SliderThumbFill,
    Color SliderThumbRing,
    Color GridHeaderBack,
    Color GridHeaderText,
    Color GridLine,
    Color GridSelectedBack,
    Color GridSelectedText,
    Color MeterTrough,
    Color MeterNormal,
    Color MeterHot);

internal static class FluentSettingsTheme
{
    public static FluentSettingsPalette Light { get; } = new(
        IsDark: false,
        IsHighContrast: false,
        WindowBack: Color.FromArgb(243, 245, 249),
        SidebarBack: Color.FromArgb(235, 239, 246),
        SidebarBorder: Color.FromArgb(220, 226, 236),
        CardBack: Color.FromArgb(255, 255, 255),
        CardBorder: Color.FromArgb(222, 228, 238),
        Divider: Color.FromArgb(236, 240, 246),
        FooterBack: Color.FromArgb(252, 253, 255),
        FooterBorder: Color.FromArgb(220, 226, 236),
        TextPrimary: Color.FromArgb(27, 34, 48),
        TextSecondary: Color.FromArgb(92, 103, 122),
        Accent: Color.FromArgb(30, 98, 208),
        AccentHover: Color.FromArgb(24, 82, 180),
        AccentPressed: Color.FromArgb(19, 68, 153),
        AccentButtonFill: Color.FromArgb(30, 98, 208),
        AccentButtonHover: Color.FromArgb(24, 82, 180),
        AccentButtonPressed: Color.FromArgb(19, 68, 153),
        AccentButtonText: Color.White,
        AccentSoftFill: Color.FromArgb(225, 236, 252),
        AccentSoftBorder: Color.FromArgb(184, 209, 247),
        NavHoverFill: Color.FromArgb(224, 231, 242),
        ButtonBack: Color.FromArgb(255, 255, 255),
        ButtonHover: Color.FromArgb(246, 248, 252),
        ButtonPressed: Color.FromArgb(235, 240, 248),
        ButtonBorder: Color.FromArgb(205, 214, 227),
        ButtonText: Color.FromArgb(34, 43, 58),
        ButtonDisabledBack: Color.FromArgb(244, 246, 249),
        ButtonDisabledText: Color.FromArgb(156, 164, 178),
        InputBack: Color.White,
        InputText: Color.FromArgb(27, 34, 48),
        Success: Color.FromArgb(21, 128, 61),
        Warning: Color.FromArgb(180, 83, 9),
        Danger: Color.FromArgb(198, 40, 40),
        BannerBack: Color.FromArgb(255, 247, 224),
        BannerBorder: Color.FromArgb(242, 210, 139),
        BannerText: Color.FromArgb(122, 70, 0),
        ToggleOffTrack: Color.FromArgb(204, 212, 224),
        ToggleOffTrackHover: Color.FromArgb(186, 196, 212),
        ToggleOffBorder: Color.FromArgb(156, 168, 186),
        ToggleOffKnob: Color.White,
        ToggleOnKnob: Color.White,
        SliderTrack: Color.FromArgb(213, 220, 232),
        SliderThumbFill: Color.White,
        SliderThumbRing: Color.FromArgb(30, 98, 208),
        GridHeaderBack: Color.FromArgb(246, 248, 252),
        GridHeaderText: Color.FromArgb(72, 82, 99),
        GridLine: Color.FromArgb(234, 238, 245),
        GridSelectedBack: Color.FromArgb(228, 238, 252),
        GridSelectedText: Color.FromArgb(27, 34, 48),
        MeterTrough: Color.FromArgb(224, 230, 239),
        MeterNormal: Color.FromArgb(46, 178, 86),
        MeterHot: Color.FromArgb(236, 144, 34));

    public static FluentSettingsPalette Dark { get; } = new(
        IsDark: true,
        IsHighContrast: false,
        WindowBack: Color.FromArgb(32, 33, 38),
        SidebarBack: Color.FromArgb(24, 25, 29),
        SidebarBorder: Color.FromArgb(49, 51, 59),
        CardBack: Color.FromArgb(42, 44, 51),
        CardBorder: Color.FromArgb(59, 62, 72),
        Divider: Color.FromArgb(54, 57, 66),
        FooterBack: Color.FromArgb(36, 37, 43),
        FooterBorder: Color.FromArgb(56, 59, 68),
        TextPrimary: Color.FromArgb(242, 244, 248),
        TextSecondary: Color.FromArgb(164, 172, 188),
        Accent: Color.FromArgb(96, 165, 250),
        AccentHover: Color.FromArgb(124, 182, 252),
        AccentPressed: Color.FromArgb(66, 142, 242),
        AccentButtonFill: Color.FromArgb(43, 116, 228),
        AccentButtonHover: Color.FromArgb(58, 130, 238),
        AccentButtonPressed: Color.FromArgb(35, 98, 198),
        AccentButtonText: Color.White,
        AccentSoftFill: Color.FromArgb(44, 58, 82),
        AccentSoftBorder: Color.FromArgb(72, 102, 150),
        NavHoverFill: Color.FromArgb(38, 40, 48),
        ButtonBack: Color.FromArgb(52, 54, 63),
        ButtonHover: Color.FromArgb(62, 65, 75),
        ButtonPressed: Color.FromArgb(45, 47, 55),
        ButtonBorder: Color.FromArgb(76, 80, 93),
        ButtonText: Color.FromArgb(238, 241, 246),
        ButtonDisabledBack: Color.FromArgb(42, 44, 51),
        ButtonDisabledText: Color.FromArgb(116, 122, 136),
        InputBack: Color.FromArgb(30, 31, 37),
        InputText: Color.FromArgb(242, 244, 248),
        Success: Color.FromArgb(74, 222, 128),
        Warning: Color.FromArgb(251, 191, 36),
        Danger: Color.FromArgb(248, 113, 113),
        BannerBack: Color.FromArgb(58, 45, 22),
        BannerBorder: Color.FromArgb(108, 82, 34),
        BannerText: Color.FromArgb(252, 211, 77),
        ToggleOffTrack: Color.FromArgb(78, 82, 96),
        ToggleOffTrackHover: Color.FromArgb(92, 97, 114),
        ToggleOffBorder: Color.FromArgb(112, 118, 136),
        ToggleOffKnob: Color.FromArgb(232, 235, 242),
        ToggleOnKnob: Color.White,
        SliderTrack: Color.FromArgb(70, 74, 86),
        SliderThumbFill: Color.FromArgb(242, 244, 248),
        SliderThumbRing: Color.FromArgb(96, 165, 250),
        GridHeaderBack: Color.FromArgb(36, 37, 44),
        GridHeaderText: Color.FromArgb(180, 188, 202),
        GridLine: Color.FromArgb(55, 58, 67),
        GridSelectedBack: Color.FromArgb(44, 63, 94),
        GridSelectedText: Color.FromArgb(242, 244, 248),
        MeterTrough: Color.FromArgb(62, 65, 76),
        MeterNormal: Color.FromArgb(74, 222, 128),
        MeterHot: Color.FromArgb(251, 191, 36));

    public static FluentSettingsPalette HighContrast() => new(
        IsDark: false,
        IsHighContrast: true,
        WindowBack: SystemColors.Window,
        SidebarBack: SystemColors.Window,
        SidebarBorder: SystemColors.WindowText,
        CardBack: SystemColors.Window,
        CardBorder: SystemColors.WindowText,
        Divider: SystemColors.GrayText,
        FooterBack: SystemColors.Window,
        FooterBorder: SystemColors.WindowText,
        TextPrimary: SystemColors.WindowText,
        TextSecondary: SystemColors.GrayText,
        Accent: SystemColors.Highlight,
        AccentHover: SystemColors.Highlight,
        AccentPressed: SystemColors.Highlight,
        AccentButtonFill: SystemColors.Highlight,
        AccentButtonHover: SystemColors.Highlight,
        AccentButtonPressed: SystemColors.Highlight,
        AccentButtonText: SystemColors.HighlightText,
        AccentSoftFill: SystemColors.Highlight,
        AccentSoftBorder: SystemColors.HighlightText,
        NavHoverFill: SystemColors.Control,
        ButtonBack: SystemColors.Control,
        ButtonHover: SystemColors.Highlight,
        ButtonPressed: SystemColors.Highlight,
        ButtonBorder: SystemColors.WindowText,
        ButtonText: SystemColors.ControlText,
        ButtonDisabledBack: SystemColors.Control,
        ButtonDisabledText: SystemColors.GrayText,
        InputBack: SystemColors.Window,
        InputText: SystemColors.WindowText,
        Success: SystemColors.WindowText,
        Warning: SystemColors.WindowText,
        Danger: SystemColors.WindowText,
        BannerBack: SystemColors.Window,
        BannerBorder: SystemColors.Highlight,
        BannerText: SystemColors.WindowText,
        ToggleOffTrack: SystemColors.Control,
        ToggleOffTrackHover: SystemColors.Control,
        ToggleOffBorder: SystemColors.WindowText,
        ToggleOffKnob: SystemColors.WindowText,
        ToggleOnKnob: SystemColors.HighlightText,
        SliderTrack: SystemColors.GrayText,
        SliderThumbFill: SystemColors.Window,
        SliderThumbRing: SystemColors.Highlight,
        GridHeaderBack: SystemColors.Control,
        GridHeaderText: SystemColors.ControlText,
        GridLine: SystemColors.WindowText,
        GridSelectedBack: SystemColors.Highlight,
        GridSelectedText: SystemColors.HighlightText,
        MeterTrough: SystemColors.Control,
        MeterNormal: SystemColors.Highlight,
        MeterHot: SystemColors.WindowText);

    public static FluentSettingsPalette Resolve(bool isDark, bool isHighContrast)
    {
        if (isHighContrast) return HighContrast();
        return isDark ? Dark : Light;
    }

    public static FluentSettingsPalette Current
    {
        get
        {
            var highContrast = SystemInformation.HighContrast;
            var isDark = false;
            try
            {
                isDark = Application.IsDarkModeEnabled;
            }
            catch
            {
                isDark = false;
            }
            return Resolve(isDark, highContrast);
        }
    }

    /// <summary>同步 Win11 原生标题栏的暗色模式与融合色（Win10 或不支持时安全忽略）。</summary>
    public static void ApplyTitleBar(Form form, FluentSettingsPalette palette)
    {
        if (!form.IsHandleCreated || form.IsDisposed) return;
        try
        {
            var dark = palette.IsDark ? 1 : 0;
            _ = DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            var captionColor = palette.IsHighContrast ? DWMWA_COLOR_DEFAULT : ToColorRef(palette.WindowBack);
            _ = DwmSetWindowAttribute(form.Handle, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));

            var textColor = palette.IsHighContrast ? DWMWA_COLOR_DEFAULT : ToColorRef(palette.TextPrimary);
            _ = DwmSetWindowAttribute(form.Handle, DWMWA_TEXT_COLOR, ref textColor, sizeof(int));
        }
        catch
        {
            // 非 Win11 或受限图形环境回退系统默认标题栏。
        }
    }

    /// <summary>生成抗锯齿圆角矩形路径。</summary>
    public static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var r = Math.Max(0f, Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2f));
        if (r <= 0.1f)
        {
            path.AddRectangle(bounds);
            path.CloseFigure();
            return path;
        }
        var d = r * 2f;
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>绘制设置页侧栏 16×16 矢量线框图标（随 DPI 无限锐利，不依赖系统图标字体）。</summary>
    public static void DrawNavIcon(Graphics g, SetupTab tab, RectangleF rect, Color color, float strokeWidth)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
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

        switch (tab)
        {
            case SetupTab.Hotkey:
                // 麦克风轮廓
                using (var micBody = CreateRoundedRect(new RectangleF(x + w * 0.34f, y + h * 0.12f, w * 0.32f, h * 0.48f), w * 0.16f))
                    g.DrawPath(pen, micBody);
                g.DrawArc(pen, x + w * 0.20f, y + h * 0.28f, w * 0.60f, h * 0.46f, 0, 180);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.74f, x + w * 0.50f, y + h * 0.90f);
                g.DrawLine(pen, x + w * 0.32f, y + h * 0.90f, x + w * 0.68f, y + h * 0.90f);
                break;

            case SetupTab.Recognition:
                // 声波波形
                g.DrawLine(pen, x + w * 0.14f, y + h * 0.42f, x + w * 0.14f, y + h * 0.58f);
                g.DrawLine(pen, x + w * 0.32f, y + h * 0.25f, x + w * 0.32f, y + h * 0.75f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.14f, x + w * 0.50f, y + h * 0.86f);
                g.DrawLine(pen, x + w * 0.68f, y + h * 0.28f, x + w * 0.68f, y + h * 0.72f);
                g.DrawLine(pen, x + w * 0.86f, y + h * 0.40f, x + w * 0.86f, y + h * 0.60f);
                break;

            case SetupTab.Vocabulary:
                // 词典书本
                using (var book = CreateRoundedRect(new RectangleF(x + w * 0.18f, y + h * 0.12f, w * 0.64f, h * 0.76f), w * 0.10f))
                    g.DrawPath(pen, book);
                g.DrawLine(pen, x + w * 0.34f, y + h * 0.12f, x + w * 0.34f, y + h * 0.88f);
                g.DrawLine(pen, x + w * 0.46f, y + h * 0.38f, x + w * 0.68f, y + h * 0.38f);
                g.DrawLine(pen, x + w * 0.46f, y + h * 0.56f, x + w * 0.64f, y + h * 0.56f);
                break;

            case SetupTab.Correction:
                // 文本 + 校对星光
                g.DrawLine(pen, x + w * 0.14f, y + h * 0.26f, x + w * 0.62f, y + h * 0.26f);
                g.DrawLine(pen, x + w * 0.14f, y + h * 0.50f, x + w * 0.48f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.14f, y + h * 0.74f, x + w * 0.44f, y + h * 0.74f);
                // 四角星
                var cx = x + w * 0.74f;
                var cy = y + h * 0.66f;
                var sr = w * 0.18f;
                g.DrawLine(pen, cx, cy - sr, cx, cy + sr);
                g.DrawLine(pen, cx - sr, cy, cx + sr, cy);
                break;

            case SetupTab.Rewrite:
                // 魔法棒 / 改写斜笔
                g.DrawLine(pen, x + w * 0.18f, y + h * 0.82f, x + w * 0.68f, y + h * 0.32f);
                var sx = x + w * 0.74f;
                var sy = y + h * 0.26f;
                var r = w * 0.14f;
                g.DrawLine(pen, sx, sy - r, sx, sy + r);
                g.DrawLine(pen, sx - r, sy, sx + r, sy);
                g.DrawLine(pen, x + w * 0.36f, y + h * 0.22f, x + w * 0.36f, y + h * 0.36f);
                g.DrawLine(pen, x + w * 0.29f, y + h * 0.29f, x + w * 0.43f, y + h * 0.29f);
                break;

            case SetupTab.General:
                // 滑块 / 外观调节
                g.DrawLine(pen, x + w * 0.14f, y + h * 0.30f, x + w * 0.86f, y + h * 0.30f);
                g.DrawLine(pen, x + w * 0.14f, y + h * 0.70f, x + w * 0.86f, y + h * 0.70f);
                using (var fill = new SolidBrush(color))
                {
                    var d = w * 0.24f;
                    g.FillEllipse(fill, x + w * 0.28f - d / 2f, y + h * 0.30f - d / 2f, d, d);
                    g.FillEllipse(fill, x + w * 0.70f - d / 2f, y + h * 0.70f - d / 2f, d, d);
                }
                break;

            case SetupTab.Permissions:
                // 诊断盾牌 + 对勾
                var shield = new[]
                {
                    new PointF(x + w * 0.50f, y + h * 0.12f),
                    new PointF(x + w * 0.82f, y + h * 0.24f),
                    new PointF(x + w * 0.82f, y + h * 0.52f),
                    new PointF(x + w * 0.50f, y + h * 0.88f),
                    new PointF(x + w * 0.18f, y + h * 0.52f),
                    new PointF(x + w * 0.18f, y + h * 0.24f),
                };
                g.DrawPolygon(pen, shield);
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.36f, y + h * 0.50f),
                    new PointF(x + w * 0.47f, y + h * 0.61f),
                    new PointF(x + w * 0.66f, y + h * 0.40f),
                });
                break;
        }
    }
}
