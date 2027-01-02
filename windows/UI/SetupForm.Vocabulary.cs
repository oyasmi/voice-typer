using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using VoiceTyper.Asr.Hotword;
using VoiceTyper.Core;
using VoiceTyper.Support;

namespace VoiceTyper.UI;

/// <summary>
/// 「词汇」页：识别偏向强度、词汇表、替换试一试、从最近结果添加。与 macOS
/// <c>VocabularySettingsView</c> 同一功能，但沿用本窗口的草稿 + 统一「保存并应用」：表格改动先进草稿，
/// 保存时与其他页一起走 <c>AppCoordinator.SaveRecognition</c> 的同一事务（听写中保存会被拒绝）。
/// </summary>
internal sealed partial class SetupForm
{
    /// <summary>「从最近结果添加」读取最近的识别文本，新到旧（只在内存）。</summary>
    public Func<IReadOnlyList<RecognitionHistory.Entry>>? OnLoadRecentResults;

    private readonly FluentComboBox _vocabularyBiasCombo = new();
    private readonly DataGridView _vocabularyGrid = new();
    private readonly Panel _vocabularyGridFrame = new();
    private readonly SettingsStack _vocabularyEmptyPanel = Stack();
    private readonly FluentButton _vocabularyAddButton = new();
    private readonly FluentButton _vocabularyRemoveButton = new();
    private readonly FluentButton _vocabularyFromHistoryButton = new();
    private readonly FluentButton _vocabularyImportButton = new();
    private readonly FluentButton _vocabularyExportButton = new();
    private readonly TextBox _vocabularySearchInput = new();
    private readonly WrapLabel _vocabularyCountLabel = new();
    private readonly WrapLabel _vocabularyMessage = new();
    private readonly TextBox _vocabularyTrialInput = new();
    private readonly WrapLabel _vocabularyTrialOutput = new();
    /// <summary>引擎的编译报告；模型从未加载过为 null，状态列显示「—」。</summary>
    private HotwordCompileReport? _vocabularyReport;
    /// <summary>表格的编辑框是复用的同一个 TextBox，只挂一次 TextChanged。</summary>
    private Control? _vocabularyEditingControl;

    private const int VocabularyTermColumn = 0;
    private const int VocabularyAliasesColumn = 1;
    private const int VocabularyStatusColumn = 2;

    private void BuildVocabularySettings()
    {
        var page = Page(SetupTab.Vocabulary, L10n.T("词汇"),
            L10n.T("列出容易认错的人名、产品名和术语，识别时会优先往这些写法靠。全部在本机完成。"));

        var bias = Card(page, L10n.T("识别偏向"));
        ConfigureCombo(_vocabularyBiasCombo, Enum.GetValues<VocabularyBias>(), value => ((VocabularyBias)value).DisplayName());
        AddField(bias, L10n.T("强度"),
            L10n.T("越强越容易认出表里的词，也越可能把读音相近的普通词认成它。发音明显不同的词不会被改。觉得被误改时调低一档。"),
            _vocabularyBiasCombo);

        var table = Card(page, L10n.T("词汇表"));
        table.DrawRowDividers = false;
        Add(table, TextLabel(
            L10n.T("「听起来像」可选，写常被识别成的样子，多个用逗号分隔；英文的大小写、空格和连字符变体无需另写。"),
            8.75f, false, MessageTone.Muted));

        _vocabularySearchInput.PlaceholderText = L10n.T("搜索词汇…");
        _vocabularySearchInput.AccessibleName = L10n.T("搜索词汇…");
        _vocabularySearchInput.Dock = DockStyle.Top;
        _vocabularySearchInput.Margin = new Padding(0, 6, 0, 4);
        _vocabularySearchInput.TextChanged += (_, _) => ApplyVocabularySearchFilter();
        Add(table, _vocabularySearchInput);

        ConfigureVocabularyGrid();
        _vocabularyGridFrame.Dock = DockStyle.Top;
        _vocabularyGridFrame.Padding = new Padding(1);
        _vocabularyGridFrame.Margin = new Padding(0, 6, 0, 6);
        _vocabularyGridFrame.Height = 224;
        _vocabularyGrid.Dock = DockStyle.Fill;
        _vocabularyGridFrame.Controls.Add(_vocabularyGrid);
        Add(table, _vocabularyGridFrame);

        // 空状态引导面板（0 条词汇时替代空网格，更友好清爽）
        _vocabularyEmptyPanel.Padding = new Padding(14, 16, 14, 16);
        _vocabularyEmptyPanel.Margin = new Padding(0, 6, 0, 6);
        var emptyTitle = TextLabel(L10n.T("还没有自定义词汇"), 9.5f, bold: true, MessageTone.Primary);
        emptyTitle.Margin = new Padding(0, 0, 0, 4);
        Add(_vocabularyEmptyPanel, emptyTitle);
        var emptyHint = TextLabel(L10n.T("添加专有名词或人名后，离线识别与后处理会优先匹配你的写法。"), 8.75f, false, MessageTone.Muted);
        emptyHint.Margin = new Padding(0, 0, 0, 0);
        Add(_vocabularyEmptyPanel, emptyHint);
        Add(table, _vocabularyEmptyPanel);

        StyleButton(_vocabularyAddButton, L10n.T("添加词汇"), primary: true);
        _vocabularyAddButton.Click += (_, _) => AddVocabularyRow();
        StyleButton(_vocabularyRemoveButton, L10n.T("删除选中的词汇"));
        _vocabularyRemoveButton.Click += (_, _) => RemoveSelectedVocabularyRows();
        StyleButton(_vocabularyFromHistoryButton, L10n.T("从最近结果添加…"));
        _vocabularyFromHistoryButton.Click += (_, _) => AddVocabularyFromHistory();
        StyleButton(_vocabularyImportButton, L10n.T("导入…"));
        _vocabularyImportButton.Click += (_, _) => ImportVocabularyFromFile();
        StyleButton(_vocabularyExportButton, L10n.T("导出…"));
        _vocabularyExportButton.Click += (_, _) => ExportVocabularyToFile();
        Add(table, ButtonRow(_vocabularyAddButton, _vocabularyRemoveButton, _vocabularyFromHistoryButton, _vocabularyImportButton, _vocabularyExportButton));
        StyleLabel(_vocabularyCountLabel, MessageTone.Muted, 8.75f);
        Add(table, _vocabularyCountLabel);
        StyleLabel(_vocabularyMessage, MessageTone.Muted, 8.75f);
        _vocabularyMessage.Visible = false;
        Add(table, _vocabularyMessage);

        var trial = Card(page, L10n.T("试一试替换"));
        trial.DrawRowDividers = false;
        _vocabularyTrialInput.PlaceholderText = L10n.T("输入一句识别结果，例如：用克劳德写一个voice typer的插件");
        _vocabularyTrialInput.AccessibleName = L10n.T("试一试替换");
        _vocabularyTrialInput.Dock = DockStyle.Top;
        _vocabularyTrialInput.Margin = new Padding(0, 4, 0, 6);
        _vocabularyTrialInput.TextChanged += (_, _) => RefreshVocabularyTrial();
        Add(trial, _vocabularyTrialInput);
        StyleLabel(_vocabularyTrialOutput, MessageTone.Primary, 9.5f, bold: true);
        _vocabularyTrialOutput.Visible = false;
        Add(trial, _vocabularyTrialOutput);
        Add(trial, TextLabel(L10n.T("这里只演示替换，用的是表格里尚未保存的内容；识别偏向的效果请保存后直接听写体验。"), 8.75f, false, MessageTone.Muted));
    }

    private void ConfigureVocabularyGrid()
    {
        var grid = _vocabularyGrid;
        grid.AllowUserToAddRows = false; // 用「添加词汇」按钮，避免末尾「新行」半提交的语义
        grid.AllowUserToDeleteRows = true; // 选中整行按 Delete 删除
        grid.AllowUserToResizeRows = false;
        grid.RowHeadersVisible = false;
        grid.EnableHeadersVisualStyles = false; // 禁用 Win7 复古渐变表头，采用现代扁平 Fluent 表头
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ShowCellToolTips = true;
        grid.AccessibleName = L10n.T("词汇表");
        grid.ColumnHeadersDefaultCellStyle.Font = UiFonts.Get(9f, bold: true);
        grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        grid.DefaultCellStyle.Font = UiFonts.Get(9.5f);
        grid.DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);

        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = L10n.T("写法"),
            FillWeight = 38,
            MaxInputLength = VocabularyConfig.MaxSurfaceLength,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });
        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = L10n.T("听起来像（可选，逗号分隔）"),
            FillWeight = 50,
            SortMode = DataGridViewColumnSortMode.NotSortable,
        });
        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = L10n.T("状态"),
            FillWeight = 12,
            MinimumWidth = 64,
            ReadOnly = true,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            DefaultCellStyle = { Alignment = DataGridViewContentAlignment.MiddleCenter },
        });

        // 编辑中的文字也要进脏检查（否则「保存并应用」要等离开单元格才可用）：编辑框每变一次就刷新，
        // 草稿读取时用编辑框里的文字代替尚未提交的单元格值（见 ReadVocabularyRows）。
        grid.EditingControlShowing += (_, e) =>
        {
            if (e.Control is TextBox tb)
            {
                tb.BackColor = _theme.InputBack;
                tb.ForeColor = _theme.InputText;
            }
            if (ReferenceEquals(_vocabularyEditingControl, e.Control)) return;
            _vocabularyEditingControl = e.Control;
            e.Control.TextChanged += (_, _) => { if (grid.IsCurrentCellInEditMode) OnVocabularyEdited(immediateDirtyCheck: false); };
        };
        grid.CellValueChanged += (_, e) =>
        {
            if (e.ColumnIndex != VocabularyStatusColumn) OnVocabularyEdited();
        };
        grid.RowsRemoved += (_, _) => OnVocabularyEdited();
        grid.SelectionChanged += (_, _) => _vocabularyRemoveButton.Enabled = grid.SelectedRows.Count > 0;
        ApplyVocabularyGridMetrics();
    }

    /// <summary>按当前 DeviceDpi 同步词汇表行高、表头高度与列最小宽，根治 150%/200%/250% 切字。</summary>
    private void ApplyVocabularyGridMetrics()
    {
        var rowHeight = LogicalToDeviceUnits(34);
        var headerHeight = LogicalToDeviceUnits(34);
        _vocabularyGrid.RowTemplate.Height = rowHeight;
        _vocabularyGrid.ColumnHeadersHeight = headerHeight;
        foreach (DataGridViewRow row in _vocabularyGrid.Rows)
        {
            if (row.Height != rowHeight) row.Height = rowHeight;
        }
        if (_vocabularyGrid.Columns.Count > VocabularyStatusColumn)
        {
            _vocabularyGrid.Columns[VocabularyStatusColumn].MinimumWidth = LogicalToDeviceUnits(64);
        }
        _vocabularyGridFrame.Height = LogicalToDeviceUnits(224);
    }

    private void ApplyVocabularyTheme(FluentSettingsPalette palette)
    {
        _vocabularyGridFrame.BackColor = palette.CardBorder;
        _vocabularyEmptyPanel.BackColor = palette.WindowBack;
        _vocabularySearchInput.BackColor = palette.InputBack;
        _vocabularySearchInput.ForeColor = palette.InputText;

        var grid = _vocabularyGrid;
        grid.BackgroundColor = palette.InputBack;
        grid.GridColor = palette.GridLine;
        grid.ColumnHeadersDefaultCellStyle.BackColor = palette.GridHeaderBack;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = palette.GridHeaderText;
        grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = palette.GridHeaderBack;
        grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = palette.GridHeaderText;
        grid.DefaultCellStyle.BackColor = palette.InputBack;
        grid.DefaultCellStyle.ForeColor = palette.InputText;
        grid.DefaultCellStyle.SelectionBackColor = palette.GridSelectedBack;
        grid.DefaultCellStyle.SelectionForeColor = palette.GridSelectedText;
        RefreshVocabularyStatuses();
    }

    /// <summary>载入已保存的词汇（<see cref="LoadEditableContent"/> 调用，_loading 期间不触发脏检查）。</summary>
    private void LoadVocabulary(VocabularyConfig vocabulary)
    {
        _vocabularyBiasCombo.SelectedItem = vocabulary.BiasValue;
        // 正在编辑时清空表格会让编辑框指向已删除的行；先放弃编辑（草稿未改时才会走到这里）。
        _vocabularyGrid.CancelEdit();
        _vocabularyGrid.EndEdit();
        _vocabularyGrid.Rows.Clear();
        var rowHeight = LogicalToDeviceUnits(34);
        foreach (var row in VocabularyRows.FromConfig(vocabulary))
        {
            var idx = _vocabularyGrid.Rows.Add(row.Term, row.AliasesText, "");
            _vocabularyGrid.Rows[idx].Height = rowHeight;
        }
        _vocabularyGrid.ClearSelection();
        _vocabularySearchInput.Text = "";
        SetMessage(_vocabularyMessage, "", MessageTone.Muted);
        RefreshVocabularyDecorations();
    }

    /// <summary>编译报告到达（模型加载完成、保存后重新编译）：只刷新状态列。</summary>
    public void UpdateVocabularyReport(HotwordCompileReport? report)
    {
        _vocabularyReport = report;
        RefreshVocabularyStatuses();
    }

    /// <summary>表格当前内容，含编辑框里尚未提交的文字。</summary>
    private List<VocabularyRow> ReadVocabularyRows()
    {
        var rows = new List<VocabularyRow>(_vocabularyGrid.Rows.Count);
        // 编辑框还没挂上（开始编辑的过程中）时读单元格原值，不能当成空串，否则会误判为「有改动」。
        var editingControl = _vocabularyGrid.IsCurrentCellInEditMode ? _vocabularyGrid.EditingControl : null;
        var editing = editingControl is null ? null : _vocabularyGrid.CurrentCell;
        foreach (DataGridViewRow gridRow in _vocabularyGrid.Rows)
        {
            string Cell(int column) =>
                editing is not null && editing.RowIndex == gridRow.Index && editing.ColumnIndex == column
                    ? editingControl!.Text
                    : gridRow.Cells[column].Value as string ?? "";
            rows.Add(new VocabularyRow(Cell(VocabularyTermColumn), Cell(VocabularyAliasesColumn)));
        }
        return rows;
    }

    private VocabularyConfig BuildVocabularyDraft() => VocabularyRows.BuildConfig(
        (VocabularyBias)(_vocabularyBiasCombo.SelectedItem ?? VocabularyBias.Standard), ReadVocabularyRows());

    private void OnVocabularyEdited(bool immediateDirtyCheck = true)
    {
        if (_loading) return;
        RefreshVocabularyDecorations();
        if (immediateDirtyCheck) RefreshDirtyState();
        else ScheduleRefreshDirtyState();
    }

    private void RefreshVocabularyDecorations()
    {
        var count = _vocabularyGrid.Rows.Count;
        var hasRows = count > 0;
        _vocabularySearchInput.Visible = hasRows;
        _vocabularyGridFrame.Visible = hasRows;
        _vocabularyEmptyPanel.Visible = !hasRows;
        _vocabularyExportButton.Enabled = hasRows;
        _vocabularyCountLabel.Text = L10n.F("{0} / {1} 条", count, VocabularyConfig.MaxEntries);
        _vocabularyAddButton.Enabled = count < VocabularyConfig.MaxEntries;
        _vocabularyRemoveButton.Enabled = _vocabularyGrid.SelectedRows.Count > 0;
        ApplyVocabularySearchFilter();
        RefreshVocabularyStatuses();
        RefreshVocabularyTrial();
    }

    private void RefreshVocabularyStatuses()
    {
        var rows = ReadVocabularyRows();
        var savedBias = _loadedConfig.Vocabulary.BiasValue;
        for (var index = 0; index < rows.Count; index++)
        {
            var status = VocabularyRows.Status(rows[index].Term, _vocabularyReport, savedBias);
            var cell = _vocabularyGrid.Rows[index].Cells[VocabularyStatusColumn];
            if (cell.Value as string != status.Symbol) cell.Value = status.Symbol;
            cell.ToolTipText = status.Reason;
            cell.Style.ForeColor = status.Status switch
            {
                VocabularyRowStatus.Kind.Active => _theme.Success,
                VocabularyRowStatus.Kind.Warning => _theme.Warning,
                _ => _theme.TextSecondary,
            };
        }
    }

    private void RefreshVocabularyTrial()
    {
        var input = _vocabularyTrialInput.Text;
        _vocabularyTrialOutput.Text = input.Length == 0
            ? ""
            : "→ " + OutputFormatter.FormatForOutput(input, new VocabularyReplacer(BuildVocabularyDraft()));
        _vocabularyTrialOutput.Visible = input.Length > 0;
    }

    private void AddVocabularyRow()
    {
        if (_vocabularyGrid.Rows.Count >= VocabularyConfig.MaxEntries)
        {
            SetMessage(_vocabularyMessage, L10n.F("最多 {0} 条词汇。", VocabularyConfig.MaxEntries), MessageTone.Danger);
            return;
        }
        _vocabularyGrid.EndEdit();
        if (!string.IsNullOrEmpty(_vocabularySearchInput.Text))
        {
            _vocabularySearchInput.Text = "";
        }
        var index = _vocabularyGrid.Rows.Add("", "", "");
        _vocabularyGrid.Rows[index].Height = LogicalToDeviceUnits(34);
        _vocabularyGridFrame.Visible = true;
        _vocabularyEmptyPanel.Visible = false;
        FocusVocabularyCell(index, VocabularyTermColumn, beginEdit: true);
        OnVocabularyEdited();
    }

    private void RemoveSelectedVocabularyRows()
    {
        _vocabularyGrid.EndEdit();
        foreach (var row in _vocabularyGrid.SelectedRows.Cast<DataGridViewRow>().ToList())
        {
            _vocabularyGrid.Rows.Remove(row); // RowsRemoved 会刷新脏检查
        }
    }

    /// <summary>切换至「词汇」页并打开「从最近结果添加」弹窗（可选预选某条历史记录）。</summary>
    public void OpenAddVocabularyFromHistory(RecognitionHistory.Entry? initialEntry = null)
    {
        SelectTab(SetupTab.Vocabulary);
        AddVocabularyFromHistory(initialEntry);
    }

    private void AddVocabularyFromHistory(RecognitionHistory.Entry? initialEntry = null)
    {
        _vocabularyGrid.EndEdit();
        var entries = OnLoadRecentResults?.Invoke() ?? Array.Empty<RecognitionHistory.Entry>();
        using var dialog = new VocabularyFromHistoryForm(entries, initialEntry);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var rows = ReadVocabularyRows();
        if (VocabularyRows.AddFromHistory(rows, dialog.Term, dialog.Heard) is not { } index)
        {
            SetMessage(_vocabularyMessage, L10n.F("最多 {0} 条词汇。", VocabularyConfig.MaxEntries), MessageTone.Danger);
            return;
        }
        if (index == _vocabularyGrid.Rows.Count)
        {
            var added = _vocabularyGrid.Rows.Add("", "", "");
            _vocabularyGrid.Rows[added].Height = LogicalToDeviceUnits(34);
        }
        var gridRow = _vocabularyGrid.Rows[index];
        gridRow.Cells[VocabularyTermColumn].Value = rows[index].Term;
        gridRow.Cells[VocabularyAliasesColumn].Value = rows[index].AliasesText;
        _vocabularyGridFrame.Visible = true;
        _vocabularyEmptyPanel.Visible = false;
        FocusVocabularyCell(index, VocabularyTermColumn, beginEdit: false);
        SetMessage(_vocabularyMessage, L10n.T("已加入词汇表，点「保存并应用」生效。"), MessageTone.Success);
        OnVocabularyEdited();
    }

    private void FocusVocabularyCell(int row, int column, bool beginEdit)
    {
        if (!_vocabularyGrid.Rows[row].Visible) _vocabularySearchInput.Text = "";
        _vocabularyGrid.ClearSelection();
        _vocabularyGrid.CurrentCell = _vocabularyGrid.Rows[row].Cells[column];
        _vocabularyGrid.Rows[row].Selected = true;
        if (!beginEdit) return;
        _vocabularyGrid.Focus();
        _vocabularyGrid.BeginEdit(selectAll: true);
    }

    private void ApplyVocabularySearchFilter()
    {
        var query = _vocabularySearchInput.Text;
        var rows = ReadVocabularyRows();
        for (int i = 0; i < rows.Count && i < _vocabularyGrid.Rows.Count; i++)
        {
            var visible = VocabularyRows.MatchesSearch(rows[i], query);
            // 正在单元格内编辑时不要中途隐藏当前行，避免按键输入导致编辑态被强行中断。
            if (!visible && _vocabularyGrid.IsCurrentCellInEditMode && _vocabularyGrid.CurrentCell?.RowIndex == i)
            {
                continue;
            }
            if (_vocabularyGrid.Rows[i].Visible != visible)
            {
                if (!visible && _vocabularyGrid.CurrentCell?.RowIndex == i)
                {
                    _vocabularyGrid.EndEdit();
                    _vocabularyGrid.CurrentCell = null;
                }
                _vocabularyGrid.Rows[i].Visible = visible;
            }
        }
    }

    private void ImportVocabularyFromFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = L10n.T("导入自定义词汇"),
            Filter = L10n.T("文本或 CSV 文件 (*.txt;*.csv)|*.txt;*.csv|所有文件 (*.*)|*.*"),
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var raw = System.IO.File.ReadAllText(dialog.FileName, System.Text.Encoding.UTF8);
            var parsed = VocabularyRows.ParseImportText(raw);
            if (parsed.Count == 0)
            {
                SetMessage(_vocabularyMessage, L10n.T("文件中未找到可导入的词汇行。"), MessageTone.Warning);
                return;
            }
            _vocabularyGrid.EndEdit();
            var rows = ReadVocabularyRows();
            var (added, merged, skipped) = VocabularyRows.MergeImported(rows, parsed);
            _vocabularyGrid.Rows.Clear();
            var rowHeight = LogicalToDeviceUnits(34);
            foreach (var r in rows)
            {
                var idx = _vocabularyGrid.Rows.Add(r.Term, r.AliasesText, "");
                _vocabularyGrid.Rows[idx].Height = rowHeight;
            }
            _vocabularySearchInput.Text = "";
            SetMessage(
                _vocabularyMessage,
                L10n.F("已导入：新增 {0} 条、合并 {1} 条、跳过 {2} 条；点「保存并应用」生效。", added, merged, skipped),
                added > 0 || merged > 0 ? MessageTone.Success : MessageTone.Muted);
            OnVocabularyEdited();
        }
        catch (Exception ex)
        {
            SetMessage(_vocabularyMessage, L10n.F("导入失败：{0}", ex.Message), MessageTone.Danger);
        }
    }

    private void ExportVocabularyToFile()
    {
        _vocabularyGrid.EndEdit();
        var rows = ReadVocabularyRows();
        if (rows.Count == 0) return;

        using var dialog = new SaveFileDialog
        {
            Title = L10n.T("导出自定义词汇"),
            Filter = L10n.T("文本文件 (*.txt)|*.txt|CSV 文件 (*.csv)|*.csv"),
            FileName = "voicetyper-vocabulary.txt",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            System.IO.File.WriteAllText(dialog.FileName, VocabularyRows.ExportText(rows), new System.Text.UTF8Encoding(false));
            SetMessage(_vocabularyMessage, L10n.P("已导出 {0} 条词汇。", rows.Count, rows.Count), MessageTone.Success);
        }
        catch (Exception ex)
        {
            SetMessage(_vocabularyMessage, L10n.F("导出失败：{0}", ex.Message), MessageTone.Danger);
        }
    }
}
