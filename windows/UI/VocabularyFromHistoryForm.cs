using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;

namespace VoiceTyper.UI;

/// <summary>
/// 「从最近结果添加」：选一条最近结果，在全文里选中被认错的片段，填上正确写法。
/// 与 macOS <c>VocabularyFromHistorySheet</c> 同一流程。识别文本只在本窗口内显示，不进日志。
/// </summary>
internal sealed class VocabularyFromHistoryForm : Form
{
    private readonly FluentSettingsPalette _theme = FluentSettingsTheme.Current;
    private readonly ListBox _entries = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox _content = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, WordWrap = true,
    };
    private readonly Label _heardLabel = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 6) };
    private readonly TextBox _termField = new() { Dock = DockStyle.Fill };
    private readonly FluentButton _addButton = new() { Kind = FluentButtonKind.Primary, DialogResult = DialogResult.OK };
    private bool _hasUserEditedTerm;
    private bool _suppressTermChange;

    /// <summary>用户选中的、被认错的片段（「听起来像」）。</summary>
    public string Heard { get; private set; } = "";
    /// <summary>正确写法。</summary>
    public string Term => _termField.Text.Trim();

    public VocabularyFromHistoryForm(
        IReadOnlyList<RecognitionHistory.Entry> newestFirst,
        RecognitionHistory.Entry? initialEntry = null)
    {
        DoubleBuffered = true;
        Text = L10n.T("从最近结果添加词汇");
        Font = UiFonts.Get(9.5f);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(620, 500);
        MinimumSize = new Size(420, 380);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = _theme.WindowBack;
        ForeColor = _theme.TextPrimary;
        HandleCreated += (_, _) => FluentSettingsTheme.ApplyTitleBar(this, _theme);
        Load += (_, _) =>
        {
            var area = Screen.FromControl(this).WorkingArea;
            var min = LogicalToDeviceUnits(new Size(420, 380));
            var (size, fittedMin) = WindowFit.Fit(Size, min, area);
            MinimumSize = fittedMin;
            Bounds = new Rectangle(WindowFit.Center(size, area), size);
        };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 2, RowCount = 6, BackColor = _theme.WindowBack };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var hint = new WrapLabel
        {
            Margin = new Padding(3, 0, 3, 10),
            ForeColor = _theme.TextSecondary,
            Text = newestFirst.Count == 0
                ? L10n.T("还没有最近结果。听写一次后再来；最近结果只保存在内存里，退出应用即清空。")
                : L10n.T("选一条最近结果，可选划选被认错的部分，直接填上正确写法即可添加。"),
        };
        layout.Controls.Add(hint, 0, 0);
        layout.SetColumnSpan(hint, 2);

        _entries.BackColor = _theme.InputBack;
        _entries.ForeColor = _theme.InputText;
        _entries.AccessibleName = L10n.T("识别记录列表");
        _entries.FormattingEnabled = true;
        _entries.Format += (_, e) =>
        {
            if (e.ListItem is RecognitionHistory.Entry entry)
            {
                var preview = entry.Text.ReplaceLineEndings(" ").Replace('\t', ' ');
                if (preview.Length > 120) preview = preview[..120] + "…";
                var sourceTag = entry.Source switch
                {
                    RecognitionHistory.ResultSource.Rewrite => L10n.T("改写"),
                    RecognitionHistory.ResultSource.Reply => L10n.T("回复"),
                    RecognitionHistory.ResultSource.Generate => L10n.T("生成"),
                    _ => L10n.T("听写"),
                };
                var suffix = entry.Kind switch
                {
                    RecognitionHistory.ResultKind.ResultCard => L10n.T("（结果卡片）"),
                    RecognitionHistory.ResultKind.CopiedFallback => L10n.T("（未输入）"),
                    RecognitionHistory.ResultKind.Cancelled => L10n.T("（已取消）"),
                    RecognitionHistory.ResultKind.Partial => L10n.T("（部分结果）"),
                    _ => "",
                };
                e.Value = $"{entry.Time:HH:mm:ss}  [{sourceTag}] {preview}{suffix}";
            }
        };
        _entries.Items.AddRange(newestFirst.Cast<object>().ToArray());
        _entries.SelectedIndexChanged += (_, _) =>
        {
            _content.Text = (_entries.SelectedItem as RecognitionHistory.Entry)?.Text ?? "";
            _hasUserEditedTerm = false;
            SetHeard("");
        };
        layout.Controls.Add(_entries, 0, 1);
        layout.SetColumnSpan(_entries, 2);

        // TextBox 没有选区变化事件：鼠标拖选、Shift+方向键选择结束后读一次选中的文字。
        _content.BackColor = _theme.InputBack;
        _content.ForeColor = _theme.InputText;
        _content.AccessibleName = L10n.T("所选记录全文");
        _content.MouseUp += (_, _) => SetHeard(_content.SelectedText);
        _content.KeyUp += (_, _) => SetHeard(_content.SelectedText);
        layout.Controls.Add(_content, 0, 2);
        layout.SetColumnSpan(_content, 2);

        layout.Controls.Add(FieldLabel(L10n.T("听起来像")), 0, 3);
        layout.Controls.Add(_heardLabel, 1, 3);
        layout.Controls.Add(FieldLabel(L10n.T("正确写法")), 0, 4);
        _termField.BackColor = _theme.InputBack;
        _termField.ForeColor = _theme.InputText;
        _termField.AccessibleName = L10n.T("正确写法");
        _termField.TextChanged += (_, _) =>
        {
            if (!_suppressTermChange)
            {
                _hasUserEditedTerm = _termField.Text.Trim().Length > 0;
            }
            RefreshAddButton();
        };
        layout.Controls.Add(_termField, 1, 4);

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false,
            BackColor = _theme.WindowBack, Margin = new Padding(0, 8, 0, 0),
        };
        var cancel = new FluentButton { Text = L10n.T("取消"), Kind = FluentButtonKind.Secondary, DialogResult = DialogResult.Cancel };
        cancel.ApplyTheme(_theme);
        _addButton.Text = L10n.T("添加");
        _addButton.ApplyTheme(_theme);
        buttons.Controls.AddRange(new Control[] { cancel, _addButton });
        layout.Controls.Add(buttons, 0, 5);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);
        AcceptButton = _addButton;
        CancelButton = cancel;

        var hasEntries = newestFirst.Count > 0;
        _entries.Enabled = _content.Enabled = _termField.Enabled = hasEntries;
        if (hasEntries)
        {
            var initialIndex = initialEntry is not null ? _entries.Items.IndexOf(initialEntry) : -1;
            _entries.SelectedIndex = initialIndex >= 0 ? initialIndex : 0;
        }
        SetHeard("");
    }

    private void SetHeard(string selected)
    {
        var heard = selected.Trim();
        if (heard == Heard && _heardLabel.Text.Length > 0) return;
        Heard = heard;
        _heardLabel.Text = heard.Length == 0 ? L10n.T("（可选，在上面选中错词片段）") : heard;
        _heardLabel.ForeColor = heard.Length == 0 ? _theme.TextSecondary : _theme.TextPrimary;
        // 仅当用户尚未手动编辑「正确写法」时才同步预填选中片段，防止微调选区冲掉用户输入。
        if (!_hasUserEditedTerm)
        {
            _suppressTermChange = true;
            try { _termField.Text = heard; }
            finally { _suppressTermChange = false; }
        }
        RefreshAddButton();
    }

    private void RefreshAddButton() => _addButton.Enabled = Term.Length > 0;

    private Label FieldLabel(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 12, 6), ForeColor = _theme.TextPrimary,
    };
}
