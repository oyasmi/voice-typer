using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

/// <summary>最近识别文本的浏览与复制。所有操作在 UI 线程执行，剪贴板写入交给协调器。</summary>
internal sealed class RecognitionHistoryForm : Form
{
    private readonly RecognitionHistory _history;
    private readonly Func<string, string?> _copy;
    private FluentSettingsPalette _theme = FluentSettingsTheme.Current;
    private readonly TableLayoutPanel _layout = new() { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5 };
    private readonly WrapLabel _hint = new();
    private readonly ListBox _entries = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox _content = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, WordWrap = true,
    };
    private readonly FlowLayoutPanel _buttons = new() { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
    private readonly FluentButton _copySelected = new() { Kind = FluentButtonKind.Primary };
    private readonly FluentButton _addVocabulary = new() { Kind = FluentButtonKind.Secondary };
    private readonly FluentButton _copyAll = new() { Kind = FluentButtonKind.Secondary };
    private readonly FluentButton _clear = new() { Kind = FluentButtonKind.Secondary };
    private readonly FluentButton _close = new() { Kind = FluentButtonKind.Secondary, DialogResult = DialogResult.Cancel };
    private readonly Label _status = new() { AutoSize = true, Dock = DockStyle.Fill };
    private bool _themeRefreshQueued;

    public RecognitionHistoryForm(
        RecognitionHistory history,
        Func<string, string?> copy,
        Action? onClear = null,
        Action<RecognitionHistory.Entry>? onAddVocabulary = null)
    {
        _history = history;
        _copy = copy;
        DoubleBuffered = true;
        Text = L10n.T("近期识别历史");
        Font = UiFonts.Get(9.5f);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(680, 540);
        MinimumSize = new Size(400, 340);
        StartPosition = FormStartPosition.CenterScreen;
        HandleCreated += (_, _) => FluentSettingsTheme.ApplyTitleBar(this, _theme);
        Load += (_, _) =>
        {
            var area = Screen.FromControl(this).WorkingArea;
            var min = LogicalToDeviceUnits(new Size(400, 340));
            var (size, fittedMin) = WindowFit.Fit(Size, min, area);
            MinimumSize = fittedMin;
            Bounds = new Rectangle(WindowFit.Center(size, area), size);
        };

        _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _hint.Text = L10n.F("最近 {0} 条，新到旧排列；仅保存在内存中，退出即清除。", RecognitionHistory.Capacity);
        _hint.Margin = new Padding(3, 0, 3, 12);
        _layout.Controls.Add(_hint, 0, 0);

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
                e.Value = $"{entry.Time:MM-dd HH:mm:ss}  [{sourceTag}] {preview}{suffix}";
            }
        };
        _entries.SelectedIndexChanged += (_, _) => ShowSelection();
        _layout.Controls.Add(_entries, 0, 1);
        _content.AccessibleName = L10n.T("所选记录全文");
        _layout.Controls.Add(_content, 0, 2);

        _buttons.Margin = new Padding(0, 8, 0, 4);
        _copySelected.Text = L10n.T("复制所选条目");
        _copySelected.Click += (_, _) =>
        {
            if (_entries.SelectedItem is RecognitionHistory.Entry entry) Copy(entry.Text);
        };
        _addVocabulary.Text = L10n.T("添加为词汇…");
        _addVocabulary.Click += (_, _) =>
        {
            if (_entries.SelectedItem is RecognitionHistory.Entry entry) onAddVocabulary?.Invoke(entry);
        };
        _copyAll.Text = L10n.T("全部复制（旧到新）");
        _copyAll.Click += (_, _) => Copy(_history.AllText());
        _clear.Text = L10n.T("清空历史");
        _clear.Click += (_, _) =>
        {
            _history.Clear();
            RefreshEntries();
            onClear?.Invoke();
        };
        _close.Text = L10n.T("关闭");
        _close.Click += (_, _) => Close();
        CancelButton = _close;
        _buttons.Controls.AddRange(new Control[] { _copySelected, _addVocabulary, _copyAll, _clear, _close });
        _layout.Controls.Add(_buttons, 0, 3);
        _layout.Controls.Add(_status, 0, 4);
        Controls.Add(_layout);
        ApplyTheme();
        RefreshEntries();
    }

    protected override void WndProc(ref Message m)
    {
        const int WmSettingChange = 0x001A;
        const int WmThemeChanged = 0x031A;
        base.WndProc(ref m);
        if (m.Msg is WmSettingChange or WmThemeChanged && !_themeRefreshQueued && IsHandleCreated)
        {
            _themeRefreshQueued = true;
            BeginInvoke(() =>
            {
                _themeRefreshQueued = false;
                if (!IsDisposed) ApplyTheme();
            });
        }
    }

    private void ApplyTheme()
    {
        _theme = FluentSettingsTheme.Current;
        BackColor = _theme.WindowBack;
        ForeColor = _theme.TextPrimary;
        _layout.BackColor = _theme.WindowBack;
        _buttons.BackColor = _theme.WindowBack;
        _hint.BackColor = _theme.WindowBack;
        _hint.ForeColor = _theme.TextSecondary;
        _entries.BackColor = _theme.InputBack;
        _entries.ForeColor = _theme.InputText;
        _content.BackColor = _theme.InputBack;
        _content.ForeColor = _theme.InputText;
        _status.BackColor = _theme.WindowBack;
        _status.ForeColor = _theme.TextSecondary;
        _copySelected.ApplyTheme(_theme);
        _addVocabulary.ApplyTheme(_theme);
        _copyAll.ApplyTheme(_theme);
        _clear.ApplyTheme(_theme);
        _close.ApplyTheme(_theme);
        if (IsHandleCreated) FluentSettingsTheme.ApplyTitleBar(this, _theme);
    }

    /// <summary>窗口打开期间的新结果实时可见；正在查看旧记录时尽量保留选择。</summary>
    public void RefreshEntries()
    {
        var previous = _entries.SelectedItem;
        var followNewest = _entries.SelectedIndex <= 0;
        _entries.BeginUpdate();
        try
        {
            _entries.Items.Clear();
            _entries.Items.AddRange(_history.NewestFirst().Cast<object>().ToArray());
            var index = !followNewest && previous is not null ? _entries.Items.IndexOf(previous) : 0;
            if (_entries.Items.Count > 0) _entries.SelectedIndex = Math.Max(0, index);
        }
        finally { _entries.EndUpdate(); }
        _copyAll.Enabled = _entries.Items.Count > 0;
        _clear.Enabled = _entries.Items.Count > 0;
        ShowSelection();
    }

    private void ShowSelection()
    {
        var hasSelection = _entries.SelectedItem is RecognitionHistory.Entry;
        _content.Text = (_entries.SelectedItem as RecognitionHistory.Entry)?.Text ?? "";
        _copySelected.Enabled = hasSelection;
        _addVocabulary.Enabled = hasSelection;
        _status.Text = _entries.Items.Count == 0 ? L10n.T("暂无识别记录") : "";
        _status.ForeColor = _theme.TextSecondary;
    }

    private void Copy(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var error = _copy(text);
        _status.Text = error ?? L10n.T("已复制");
        _status.ForeColor = error is null ? _theme.Success : _theme.Danger;
    }
}
