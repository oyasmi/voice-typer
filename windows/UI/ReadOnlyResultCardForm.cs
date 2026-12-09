using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

/// <summary>
/// 只读选区语音解读结果的轻量展示浮卡（P0-1 / RW-D15）：
/// - 采用 Fluent Design 2 Dark 视觉语言与紫光语境色，不抢前台焦点（<c>WS_EX_NOACTIVATE</c>），
///   但保留鼠标交互（不加 <c>WS_EX_TRANSPARENT</c>），支持长文滚动、划选文本、点击「复制」与「关闭」；
/// - 配合 <see cref="Services.ResultCardKeyFilter"/> 支持 <c>[Enter] 复制</c>（外部开始打字即自动解除拦截）与 <c>[Esc] 关闭</c>；
/// - 独立于 <see cref="RecordingHud"/>，零触碰既有点击穿透与 <c>HudCornerStrategyTests</c> 不变量。
/// 所有方法必须在 UI 线程调用。
/// </summary>
internal sealed class ReadOnlyResultCardForm : Form
{
    private const int MinWidthDip = 420;
    private const int MaxWidthDip = 540;
    private const int MinBodyHeightDip = 52;
    private const int MaxBodyHeightDip = 228;
    private const int PaddingDip = 14;
    private const int HeaderHeightDip = 28;
    private const int FooterHeightDip = 22;
    private const int SectionGapDip = 8;
    private const int BottomInsetDip = 20;
    private const int ScreenMarginDip = 16;

    private static readonly Color SurfaceColor = Color.FromArgb(30, 31, 36);
    private static readonly Color BodySurfaceColor = Color.FromArgb(24, 25, 29);
    private static readonly Color BorderColor = Color.FromArgb(78, 80, 92);
    private static readonly Color RewriteAccent = Color.FromArgb(177, 123, 255);
    private static readonly Color PrimaryText = Color.FromArgb(242, 244, 248);
    private static readonly Color SecondaryText = Color.FromArgb(172, 176, 186);
    private static readonly Color ButtonBg = Color.FromArgb(52, 54, 64);

    public Action<string>? OnCopyRequested;
    public Action? OnDismissRequested;

    private readonly Label _titleLabel;
    private readonly Button _copyButton;
    private readonly Button _closeButton;
    private readonly TextBox _bodyTextBox;
    private readonly Label _hintLabel;
    private readonly Label _countLabel;

    private string _currentText = "";
    private bool _enterArmed = true;
    private HudPlacement _placement = HudPlacement.BottomCenter;

    public bool IsCardVisible => Visible;

    public ReadOnlyResultCardForm(UIConfig config)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = SystemInformation.HighContrast ? SystemColors.Window : SurfaceColor;
        ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : PrimaryText;
        _placement = config.HudPositionValue;

        _titleLabel = new Label
        {
            AutoSize = true,
            Font = UiFonts.Get(9.5f, bold: true),
            ForeColor = SystemInformation.HighContrast ? SystemColors.Highlight : RewriteAccent,
            BackColor = Color.Transparent,
            Text = L10n.T("解读结果"),
        };

        _copyButton = new Button
        {
            FlatStyle = FlatStyle.Flat,
            Font = UiFonts.Get(8.5f, bold: true),
            ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText : PrimaryText,
            BackColor = SystemInformation.HighContrast ? SystemColors.Control : ButtonBg,
            Text = L10n.T("复制"),
            Cursor = Cursors.Hand,
            TabStop = false,
        };
        _copyButton.FlatAppearance.BorderColor = SystemInformation.HighContrast ? SystemColors.WindowFrame : BorderColor;
        _copyButton.FlatAppearance.BorderSize = 1;
        _copyButton.Click += (_, _) => CopyAndDismiss();

        _closeButton = new Button
        {
            FlatStyle = FlatStyle.Flat,
            Font = UiFonts.Get(9f, bold: true),
            ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText : SecondaryText,
            BackColor = Color.Transparent,
            Text = "×",
            Cursor = Cursors.Hand,
            TabStop = false,
            AccessibleName = L10n.T("关闭"),
        };
        _closeButton.FlatAppearance.BorderSize = 0;
        _closeButton.Click += (_, _) => DismissCard();

        _bodyTextBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            Font = UiFonts.Get(10f),
            BackColor = SystemInformation.HighContrast ? SystemColors.Window : BodySurfaceColor,
            ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : PrimaryText,
            TabStop = false,
        };

        _hintLabel = new Label
        {
            AutoSize = true,
            Font = UiFonts.Get(8.25f),
            ForeColor = SystemInformation.HighContrast ? SystemColors.GrayText : SecondaryText,
            BackColor = Color.Transparent,
        };

        _countLabel = new Label
        {
            AutoSize = true,
            Font = UiFonts.Get(8.25f),
            ForeColor = SystemInformation.HighContrast ? SystemColors.GrayText : SecondaryText,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleRight,
        };

        Controls.Add(_titleLabel);
        Controls.Add(_copyButton);
        Controls.Add(_closeButton);
        Controls.Add(_bodyTextBox);
        Controls.Add(_hintLabel);
        Controls.Add(_countLabel);

        HandleCreated += (_, _) => ApplyWindowCorners();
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

    private int S(int dip) => (int)Math.Round(dip * DeviceDpi / 96.0);

    public void ApplyConfig(UIConfig config)
    {
        _placement = config.HudPositionValue;
    }

    public void ShowResult(string text)
    {
        _currentText = text;
        _enterArmed = true;

        _titleLabel.Text = L10n.T("解读结果");
        _copyButton.Text = L10n.T("复制");
        _closeButton.AccessibleName = L10n.T("关闭");
        _countLabel.Text = L10n.F("{0} 字", text.Length);
        UpdateHintText();

        _bodyTextBox.Text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", Environment.NewLine, StringComparison.Ordinal);
        _bodyTextBox.SelectionStart = 0;
        _bodyTextBox.SelectionLength = 0;

        LayoutAndPosition(text);
        if (!Visible)
        {
            Show();
        }
        Invalidate();
    }

    public void SetEnterArmed(bool armed)
    {
        if (!Visible) return;
        _enterArmed = armed;
        UpdateHintText();
    }

    public void CopyAndDismiss()
    {
        if (!Visible) return;
        var text = _currentText;
        DismissCard(notifyDismiss: false);
        OnCopyRequested?.Invoke(text);
    }

    public void DismissCard(bool notifyDismiss = true)
    {
        if (!Visible) return;
        _currentText = "";
        Hide();
        if (notifyDismiss)
        {
            OnDismissRequested?.Invoke();
        }
    }

    private void UpdateHintText()
    {
        _hintLabel.Text = _enterArmed
            ? L10n.T("Enter 复制 · Esc 关闭")
            : L10n.T("Esc 关闭");
    }

    private void LayoutAndPosition(string text)
    {
        var screen = ResolveTargetScreen();
        var wa = screen.WorkingArea;
        var effectivePlacement = _placement == HudPlacement.Hidden ? HudPlacement.BottomCenter : _placement;

        int maxAllowedWidth = Math.Min(S(MaxWidthDip), (int)(wa.Width * 0.5));
        int minWidth = Math.Min(S(MinWidthDip), maxAllowedWidth);
        int width = (text.Length > 60 || text.Contains('\n'))
            ? maxAllowedWidth
            : Math.Clamp(S(440), minWidth, maxAllowedWidth);

        int pad = S(PaddingDip);
        int headerH = S(HeaderHeightDip);
        int footerH = S(FooterHeightDip);
        int gap = S(SectionGapDip);
        int bodyWidth = Math.Max(S(160), width - pad * 2);

        int measuredBodyH;
        using (var g = CreateGraphics())
        {
            var measured = TextRenderer.MeasureText(
                g,
                _bodyTextBox.Text,
                _bodyTextBox.Font,
                new Size(Math.Max(S(120), bodyWidth - S(22)), int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            measuredBodyH = Math.Clamp(measured.Height + S(14), S(MinBodyHeightDip), S(MaxBodyHeightDip));
        }

        int totalHeight = pad + headerH + gap + measuredBodyH + gap + footerH + pad;
        Size = new Size(width, totalHeight);

        int closeW = S(26);
        int copyW = S(58);
        int btnH = S(24);
        _closeButton.Bounds = new Rectangle(width - pad - closeW, pad + (headerH - btnH) / 2, closeW, btnH);
        _copyButton.Bounds = new Rectangle(_closeButton.Left - S(6) - copyW, pad + (headerH - btnH) / 2, copyW, btnH);
        _titleLabel.Location = new Point(pad, pad + (headerH - _titleLabel.Height) / 2);

        _bodyTextBox.Bounds = new Rectangle(pad, pad + headerH + gap, bodyWidth, measuredBodyH);

        int footerY = _bodyTextBox.Bottom + gap;
        _hintLabel.Location = new Point(pad, footerY + Math.Max(0, (footerH - _hintLabel.Height) / 2));
        _countLabel.Location = new Point(
            width - pad - _countLabel.PreferredWidth,
            footerY + Math.Max(0, (footerH - _countLabel.Height) / 2));

        Point loc;
        if (effectivePlacement == HudPlacement.BottomRight)
        {
            loc = new Point(wa.Right - S(ScreenMarginDip) - width, wa.Bottom - S(BottomInsetDip) - totalHeight);
        }
        else if (effectivePlacement == HudPlacement.NearCursor)
        {
            var cursor = Cursor.Position;
            loc = new Point(cursor.X - width / 2, cursor.Y + S(20));
        }
        else
        {
            loc = new Point(wa.Left + (wa.Width - width) / 2, wa.Bottom - S(BottomInsetDip) - totalHeight);
        }

        int margin = S(ScreenMarginDip);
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
                return Screen.FromPoint(Cursor.Position);
            }
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero) return Screen.FromHandle(fg);
        }
        catch
        {
            // 落回主屏。
        }
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private void ApplyWindowCorners()
    {
        if (!IsHandleCreated) return;
        try
        {
            int pref = DWMWCP_ROUND;
            if (DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)) == 0)
            {
                Region?.Dispose();
                Region = null;
                return;
            }
        }
        catch
        {
            // Win10 回退 Region 圆角。
        }

        if (Width <= 0 || Height <= 0) return;
        int radius = S(10);
        int d = radius * 2;
        using var path = new GraphicsPath();
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(Width - d, 0, d, d, 270, 90);
        path.AddArc(Width - d, Height - d, d, d, 0, 90);
        path.AddArc(0, Height - d, d, d, 90, 90);
        path.CloseFigure();
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(SystemInformation.HighContrast ? SystemColors.WindowFrame : BorderColor, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Region?.Dispose();
            Region = null;
        }
        base.Dispose(disposing);
    }
}
