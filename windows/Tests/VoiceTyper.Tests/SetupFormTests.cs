using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Forms;
using VoiceTyper.Asr;
using VoiceTyper.Core;
using VoiceTyper.Services;
using VoiceTyper.Support;
using VoiceTyper.UI;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>在 STA 上验证真实控件的跨页草稿、保存失败、撤销与布局；不写用户配置和密钥。</summary>
[Collection("Settings UI")]
public class SetupFormTests
{
    private static void OnUiThread(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { Application.EnableVisualStyles(); test(); }
            catch (Exception caught) { error = caught; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static T Field<T>(SetupForm form, string name) =>
        (T)typeof(SetupForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;

    private const TextFormatFlags WrapFlags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;

    [Fact]
    public void HotkeyPresets_SwitchFromLegacyRightAlt_AndPreserveTriggerMode() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Key = ModifierHotkeys.RightAlt, Modifiers = new(), ModeValue = HotkeyMode.Toggle };
        form.LoadEditableContent(config, refreshDevices: false);
        form.Show();
        form.SelectTab(SetupTab.Hotkey);
        Field<Button>(form, "_useCtrlTabButton").PerformClick();
        var draft = form.BuildDraft().Hotkey;
        Assert.Equal("tab", draft.Key);
        Assert.Equal(new[] { "ctrl" }, draft.Modifiers);
        Assert.Equal(HotkeyMode.Toggle, draft.ModeValue);
        Field<Button>(form, "_useRightCtrlButton").PerformClick();
        draft = form.BuildDraft().Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, draft.Key);
        Assert.Empty(draft.Modifiers);
        Assert.Equal(HotkeyMode.Toggle, draft.ModeValue);
        Field<Button>(form, "_useCtrlTabButton").PerformClick();
        Assert.Equal(new[] { "ctrl" }, form.BuildDraft().Hotkey.Modifiers);
        form.DiscardChanges();
        Assert.Equal(ModifierHotkeys.RightAlt, form.BuildDraft().Hotkey.Key);
    });

    [Fact]
    public void DraftSurvivesNavigationAndBackgroundReload_AndDiscardRestoresPreview() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        var config = new AppConfig();
        form.LoadEditableContent(config, refreshDevices: false);
        Assert.False(form.HasUnsavedChanges);
        double preview = 0;
        form.OnPreviewHudOpacity = value => preview = value;
        Field<FluentSlider>(form, "_opacityField").Value = 0.55m;
        Field<ComboBox>(form, "_languageCombo").SelectedItem = AsrLanguage.En;
        form.SelectTab(SetupTab.Correction);
        form.LoadEditableContent(new AppConfig(), refreshDevices: false);
        Assert.True(form.HasUnsavedChanges);
        Assert.Equal(0.55, form.BuildDraft().UI.Opacity);
        Assert.Equal(AsrLanguage.En, form.BuildDraft().Asr.LanguageValue);
        form.DiscardChanges();
        Assert.False(form.HasUnsavedChanges);
        Assert.Equal(config.UI.Opacity, preview);
    });

    [Fact]
    public void UnifiedSaveIncludesEveryPageAndChangedKey_AndFailureRetainsDraft() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        form.LoadEditableContent(new AppConfig(), refreshDevices: false);
        Field<TextBox>(form, "_llmApiKeyField").Text = "test-only-key";
        Field<NumericUpDown>(form, "_idleUnloadField").Value = 15;
        Field<FluentSlider>(form, "_opacityField").Value = 0.6m;
        Field<ComboBox>(form, "_hotkeyModeCombo").SelectedItem = HotkeyMode.Toggle;
        var microphones = Field<ComboBox>(form, "_micDeviceCombo");
        microphones.Items.Add(new MicChoice("test-device", "测试麦克风"));
        microphones.SelectedIndex = 1;
        form.OnSaveRecognition = (_, _) => Task.FromException(new InvalidOperationException("模拟保存拒绝"));
        form.HandleSaveAll().GetAwaiter().GetResult();
        Assert.True(form.HasUnsavedChanges);
        form.OnSaveRecognition = (draft, key) =>
        {
            Assert.Equal(15, draft.Asr.IdleUnloadMinutes);
            Assert.Equal(0.6, draft.UI.Opacity);
            Assert.Equal("test-only-key", key);
            Assert.Equal(HotkeyMode.Toggle, draft.Hotkey.ModeValue);
            Assert.Equal("test-device", draft.Audio.InputDevice);
            return Task.CompletedTask;
        };
        form.HandleSaveAll().GetAwaiter().GetResult();
        Assert.False(form.HasUnsavedChanges);
    });

    /// <summary>「词汇」页：载入不算改动；编辑中的文字立即进草稿；保存时与其他页同一事务；撤销恢复表格。</summary>
    [Fact]
    public void VocabularyPage_EditsEnterDraft_SaveIncludesThem_AndDiscardRestores() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        var config = new AppConfig();
        config.Vocabulary = new VocabularyConfig { BiasValue = VocabularyBias.Light, Entries = { new VocabularyEntry("Claude", "克劳德") } };
        form.LoadEditableContent(config, refreshDevices: false);
        form.Show();
        form.SelectTab(SetupTab.Vocabulary);
        Assert.False(form.HasUnsavedChanges);

        var grid = Field<DataGridView>(form, "_vocabularyGrid");
        Assert.Equal(1, grid.Rows.Count);
        Assert.Equal("克劳德", grid.Rows[0].Cells[1].Value);

        // 「添加词汇」进入新行的编辑；尚未离开单元格时「保存并应用」就应可用。
        Field<Button>(form, "_vocabularyAddButton").PerformClick();
        Assert.True(grid.IsCurrentCellInEditMode);
        grid.EditingControl!.Text = "张三丰";
        Assert.True(form.HasUnsavedChanges);
        Assert.Equal(new[] { "Claude", "张三丰" }, form.BuildDraft().Vocabulary.Entries.Select(e => e.Term));

        Field<ComboBox>(form, "_vocabularyBiasCombo").SelectedItem = VocabularyBias.Strong;
        Field<TextBox>(form, "_vocabularyTrialInput").Text = "用克劳德写插件";
        Assert.Equal("→ 用 Claude 写插件", Field<Label>(form, "_vocabularyTrialOutput").Text);

        VocabularyConfig? saved = null;
        form.OnSaveRecognition = (draft, _) => { saved = draft.Vocabulary; return Task.CompletedTask; };
        form.HandleSaveAll().GetAwaiter().GetResult();
        Assert.NotNull(saved);
        Assert.Equal(VocabularyBias.Strong, saved!.BiasValue);
        Assert.Equal(new[] { new VocabularyEntry("Claude", "克劳德"), new VocabularyEntry("张三丰") }, saved.Entries);
        Assert.False(form.HasUnsavedChanges);

        grid.Rows.RemoveAt(0);
        Assert.True(form.HasUnsavedChanges);
        form.DiscardChanges();
        Assert.Equal(2, grid.Rows.Count);
        Assert.False(form.HasUnsavedChanges);

        // 编译报告到达后状态列刷新：已生效 ✓，未知词条（不在报告里）显示 —。
        form.UpdateVocabularyReport(new Asr.Hotword.HotwordCompileReport
        {
            Entries = new[] { ("Claude", Asr.Hotword.HotwordCompileReport.Status.Biased) },
        });
        Assert.Equal("✓", grid.Rows[0].Cells[2].Value);
        Assert.Equal("—", grid.Rows[1].Cells[2].Value);
    });

    /// <summary>配置允许的边界值必须能被控件无损载入：不被夹逼、不被误判为"已修改"，BuildDraft 原值不变。</summary>
    [Fact]
    public void BoundaryConfigValues_LoadWithoutClampingOrDirtyState() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        var config = new AppConfig();
        config.Asr.IdleUnloadMinutes = ConfigLimits.IdleUnloadMinutesMax;
        config.Llm.Timeout = ConfigLimits.TimeoutSecondsMax;
        config.Llm.MaxTokens = ConfigLimits.MaxTokensMax;
        config.UI.Opacity = ConfigLimits.OpacityMin;
        config.Llm.Temperature = 0.75;
        form.LoadEditableContent(config, refreshDevices: false);

        Assert.False(form.HasUnsavedChanges);
        var draft = form.BuildDraft();
        Assert.Equal(1440, draft.Asr.IdleUnloadMinutes);
        Assert.Equal(120, draft.Llm.Timeout);
        Assert.Equal(8192, draft.Llm.MaxTokens);
        Assert.Equal(0.1, draft.UI.Opacity);
        Assert.Equal(0.75, draft.Llm.Temperature);
    });

    /// <summary>
    /// 回归测试：在最大输出 Token 等带下限的 FluentNumericUpDown 中逐字符输入 "4096" 时，
    /// 输入首字符 "4" 绝不得被脏检查提前触发 ValidateEditText() 重置为下限 128，且编辑中即可点「保存并应用」。
    /// </summary>
    [Fact]
    public void NumericFields_AllowTypingMultiDigitValue_WithoutPrematureClamping() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        var config = new AppConfig();
        config.Assist.Enabled = true;
        config.Assist.Llm.MaxTokens = 2048;
        form.LoadEditableContent(config, refreshDevices: false);
        form.Show();
        form.SelectTab(SetupTab.Assist);

        var tokensField = Field<FluentNumericUpDown>(form, "_assistMaxTokensField");
        var tokensEdit = tokensField.Controls.OfType<TextBox>().Single();

        foreach (var step in new[] { "", "4", "40", "409", "4096" })
        {
            tokensEdit.Text = step;
            Assert.Equal(step, tokensEdit.Text);
        }
        Assert.True(form.HasUnsavedChanges);
        Assert.True(Field<Button>(form, "_saveRecognitionButton").Enabled);

        var maxCharsField = Field<FluentNumericUpDown>(form, "_assistMaxSelectionCharsField");
        var maxCharsEdit = maxCharsField.Controls.OfType<TextBox>().Single();
        foreach (var step in new[] { "", "2", "25", "250", "2500" })
        {
            maxCharsEdit.Text = step;
            Assert.Equal(step, maxCharsEdit.Text);
        }

        AppConfig? saved = null;
        form.OnSaveAll = (draft, _, _) => { saved = draft; return Task.CompletedTask; };
        form.HandleSaveAll().GetAwaiter().GetResult();

        Assert.NotNull(saved);
        Assert.Equal(4096, saved!.Assist.Llm.MaxTokens);
        Assert.Equal(2500, saved.Assist.MaxSelectionChars);
        Assert.Equal(4096m, tokensField.Value);
        Assert.Equal(2500m, maxCharsField.Value);
        Assert.False(form.HasUnsavedChanges);
    });

    [Fact]
    public void ReloadRejection_IsShownOnModelCard() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        form.LoadEditableContent(new AppConfig(), refreshDevices: false);
        form.ShowModelActionMessage("正在听写");
        Assert.Equal("正在听写", Field<Label>(form, "_modelStatusLabel").Text);
    });

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    [Fact]
    public void SettingsFields_ReflowWithoutLosingValuesOrChangingParents() => OnUiThread(() =>
    {
        using var title = new Label { Text = "超时 / Timeout" };
        using var hint = new Label { Text = "超时后仍使用原识别文本。Keep the original recognition result when the request times out." };
        using var editor = new NumericUpDown { Value = 17 };
        using var field = new SettingsField(title, hint, editor, fullWidth: false, editorWidth: 120);
        foreach (var width in new[] { 700, 320, 700, 320 })
        {
            var pixels = width * field.DeviceDpi / 96;
            field.Size = field.GetPreferredSize(new Size(pixels, 0));
            field.PerformLayout();
            Assert.True(field.ClientRectangle.Contains(editor.Bounds));
            Assert.True(field.ClientRectangle.Contains(hint.Bounds));
            Assert.True(title.Bottom <= hint.Top);
            if (width == 320) Assert.True(hint.Bottom <= editor.Top);
            else Assert.True(hint.Right <= editor.Left);
            Assert.Same(field, editor.Parent);
            Assert.Equal(17, editor.Value);
            Assert.True(editor.Width < pixels / 2);
        }
    });

    [Fact]
    public void NarrowSettings_AllPagesScrollVertically_AndKeepSaveActionsVisible() => OnUiThread(() =>
    {
        try
        {
            foreach (var language in new[] { AppLanguage.Zh, AppLanguage.En })
            {
                L10n.SetLanguage(language);
                using var form = new SetupForm();
                form.LoadEditableContent(new AppConfig(), refreshDevices: false);
                form.Show();
                form.MicTestStopped("麦克风测试已停止。The microphone test stopped because the selected device is unavailable. Please reconnect it and retry.");
                Field<CheckBox>(form, "_llmEnabledCheck").Checked = true;
                Field<CheckBox>(form, "_assistEnabledCheck").Checked = true;
                Field<Label>(form, "_generalMessage").Text = string.Join(" ", Enumerable.Repeat("保存失败，请检查设置后重试。Please check settings and retry.", 3));
                foreach (var width in new[] { 1000, 860, 680, 900, 680 })
                {
                    form.ClientSize = new Size(width, 540);
                    foreach (var tab in Enum.GetValues<SetupTab>())
                    {
                        form.SelectTab(tab);
                        foreach (var toggle in Descendants(form).OfType<FluentDisclosureButton>().Where(b => b.Visible && !b.Expanded).ToArray())
                            toggle.PerformClick();
                        form.PerformLayout(); Application.DoEvents();
                        var pages = Field<Dictionary<SetupTab, Control>>(form, "_pages");
                        var page = (ScrollableControl)pages[tab];
                        Assert.False(page.HorizontalScroll.Visible, $"页面横向溢出：{language} / {tab} / {width}");
                        foreach (var button in new[] { Field<Button>(form, "_saveRecognitionButton"), Field<Button>(form, "_discardButton") })
                        {
                            var bounds = form.RectangleToClient(button.RectangleToScreen(button.ClientRectangle));
                            Assert.True(form.ClientRectangle.Contains(bounds), $"底部按钮被裁切：{language} / {tab} / {width}");
                        }
                        foreach (var field in Descendants(page).OfType<SettingsField>().Where(f => f.Visible))
                        {
                            Assert.True(field.Height <= field.GetPreferredSize(new Size(field.Width, 0)).Height + 2,
                                $"字段存在多余留白：{language} / {tab} / {width} / {field.Height}");
                            foreach (Control control in field.Controls)
                                if (control.Visible)
                                    Assert.True(field.ClientRectangle.Contains(control.Bounds), $"字段被裁切：{language} / {tab} / {width} / {control.GetType().Name}");
                        }
                        foreach (var stack in Descendants(page).OfType<SettingsStack>().Where(s => s.Visible))
                        {
                            var bottom = stack.Controls.Cast<Control>().Where(c => c.Visible)
                                .Select(c => c.Bottom + c.Margin.Bottom).DefaultIfEmpty(stack.Padding.Top).Max();
                            Assert.InRange(stack.Height - bottom - stack.Padding.Bottom, 0, 2);
                        }
                        if (tab == SetupTab.Vocabulary)
                        {
                            var grid = Field<DataGridView>(form, "_vocabularyGrid");
                            Assert.True(grid.RowTemplate.Height >= grid.DefaultCellStyle.Font!.Height + 6,
                                $"词汇表行高不足，高 DPI 下会切字：{grid.RowTemplate.Height} vs font {grid.DefaultCellStyle.Font.Height}");
                            Assert.True(grid.ColumnHeadersHeight >= grid.ColumnHeadersDefaultCellStyle.Font!.Height + 6,
                                $"词汇表表头高度不足：{grid.ColumnHeadersHeight}");
                        }
                    }
                }
            }
        }
        finally { L10n.SetLanguage(AppLanguage.Zh); }
    });

    /// <summary>标签宽度被冻结在初始值时，框架仍会按更宽的宽度只留一行高度：放不下的文字既不折行也看不见，
    /// 只检查容器留白与按钮可见的断言发现不了。中英文 × 宽窄两种窗宽 × 展开全部折叠区逐个核对。</summary>
    [Fact]
    public void WrapLabels_ShowFullText_OnEveryPageAndWindowWidth() => OnUiThread(() =>
    {
        try
        {
            foreach (var language in new[] { AppLanguage.Zh, AppLanguage.En })
            {
                L10n.SetLanguage(language);
                using var form = new SetupForm();
                form.LoadEditableContent(new AppConfig(), refreshDevices: false);
                form.Opacity = 0;
                form.Show();
                Field<CheckBox>(form, "_llmEnabledCheck").Checked = true;
                Field<CheckBox>(form, "_assistEnabledCheck").Checked = true;
                foreach (var width in new[] { 1000, 680 })
                {
                    form.ClientSize = new Size(width, 540);
                    foreach (var tab in Enum.GetValues<SetupTab>())
                    {
                        form.SelectTab(tab);
                        foreach (var toggle in Descendants(form).OfType<FluentDisclosureButton>().Where(b => b.Visible && !b.Expanded).ToArray())
                            toggle.PerformClick();
                        form.PerformLayout(); Application.DoEvents();
                        foreach (var label in Descendants(form).OfType<WrapLabel>())
                        {
                            if (!label.Visible || string.IsNullOrEmpty(label.Text)) continue;
                            // 按标签当前宽度折行后所需的高度，不得超过标签实际高度。
                            var needed = TextRenderer.MeasureText(label.Text, label.Font,
                                new Size(Math.Max(1, label.Width), int.MaxValue), WrapFlags).Height;
                            Assert.True(needed <= label.Height + 1,
                                $"标签放不下自己的文字：{language} / {tab} / 窗宽 {width} / 标签 {label.Width}x{label.Height}，需要高度 {needed}");
                        }
                    }
                }
            }
        }
        finally { L10n.SetLanguage(AppLanguage.Zh); }
    });

    [SkippableFact]
    public void RenderSettingsPreviews() => OnUiThread(() =>
    {
        var directory = Environment.GetEnvironmentVariable("VOICETYPER_SETTINGS_PREVIEW");
        Skip.If(string.IsNullOrEmpty(directory), "显式设置 VOICETYPER_SETTINGS_PREVIEW 才输出真实窗口预览");
        Directory.CreateDirectory(directory!);
        try
        {
            foreach (var language in new[] { AppLanguage.Zh, AppLanguage.En })
            {
                L10n.SetLanguage(language);
                using var form = new SetupForm();
                form.LoadEditableContent(new AppConfig(), refreshDevices: false);
                // 本测试窗只显示虚构数据，密钥从未接入 SecretStore。
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-4000, -4000);
                form.Show();
                form.UpdateStatus(MicProbeResult.Available, AsrState.ModelMissing, null, null, "Right Ctrl", "", null);
                foreach (var tab in Enum.GetValues<SetupTab>())
                {
                    form.SelectTab(tab);
                    if (tab == SetupTab.Correction) Field<CheckBox>(form, "_llmEnabledCheck").Checked = true;
                    if (tab == SetupTab.Assist) Field<CheckBox>(form, "_assistEnabledCheck").Checked = true;
                    form.PerformLayout(); Application.DoEvents();
                    var save = Field<Button>(form, "_saveRecognitionButton");
                    var saveBounds = new Rectangle(form.PointToClient(save.PointToScreen(Point.Empty)), save.Size);
                    Assert.True(form.ClientRectangle.Contains(saveBounds), $"保存按钮被裁切：{language} / {tab} / {saveBounds}");
                    using var bitmap = new Bitmap(form.Width, form.Height);
                    form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
                    bitmap.Save(Path.Combine(directory!, $"settings-{language}-{tab}.png"), ImageFormat.Png);
                    // 只输出本测试的虚构界面数据，不记录编辑器文本，便于定位容器的意外留白。
                    var layout = Descendants(form).Where(c => c.Visible).Select(c => new
                    {
                        Type = c.GetType().Name,
                        Caption = c is Label or Button ? c.Text : "",
                        Bounds = c.Bounds.ToString(),
                        Preferred = c.GetPreferredSize(new Size(c.Width, 0)).ToString(),
                        Rows = c is TableLayoutPanel table ? table.GetRowHeights() : Array.Empty<int>(),
                    });
                    File.WriteAllText(Path.Combine(directory!, $"settings-{language}-{tab}.json"), JsonSerializer.Serialize(layout, new JsonSerializerOptions { WriteIndented = true }));
                }
                form.ClientSize = new Size(740, 550);
                form.SelectTab(SetupTab.Recognition);
                form.UpdateStatus(MicProbeResult.AccessDenied, AsrState.ModelMissing, null, null, "", "",
                    "ModelScope：HTTP 403\nHugging Face：安全连接失败\n请检查系统代理与证书后手动重试。", "AuthenticationException: test");
                Application.DoEvents();
                using var errorBitmap = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(errorBitmap, new Rectangle(Point.Empty, form.Size));
                errorBitmap.Save(Path.Combine(directory!, $"settings-{language}-errors.png"), ImageFormat.Png);

                // 同时输出深色主题预览，方便 CI 附件直接复查浅/深双色板质感。
                form.ClientSize = new Size(SetupForm.DefaultClientWidthDip, SetupForm.DefaultClientHeightDip);
                form.ApplyTheme(FluentSettingsTheme.Dark);
                form.UpdateStatus(MicProbeResult.Available, AsrState.Ready, null, null, "Right Ctrl", "", null);
                form.SelectTab(SetupTab.Hotkey);
                form.PerformLayout(); Application.DoEvents();
                using var darkBitmap = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(darkBitmap, new Rectangle(Point.Empty, form.Size));
                darkBitmap.Save(Path.Combine(directory!, $"settings-{language}-dark-Hotkey.png"), ImageFormat.Png);
                form.Hide();
            }
        }
        finally { L10n.SetLanguage(AppLanguage.Zh); }
    });

    [Fact]
    public void AudioQuickWarmAndReadySound_LoadDraftSaveDiscard_AndLabelsAreOpaque() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        var config = new AppConfig();
        form.LoadEditableContent(config, refreshDevices: false);
        Assert.False(form.HasUnsavedChanges);
        Assert.True(Field<CheckBox>(form, "_micKeepWarmCheck").Checked);
        Assert.False(Field<CheckBox>(form, "_readySoundCheck").Checked);

        // 卡片与字段标签采用显式纯色底而非 Color.Transparent，避免 WinForms 伪透明重绘风暴。
        foreach (var label in Descendants(form).OfType<Label>())
        {
            Assert.NotEqual(Color.Transparent, label.BackColor);
        }

        Field<CheckBox>(form, "_micKeepWarmCheck").Checked = false;
        Field<CheckBox>(form, "_readySoundCheck").Checked = true;
        Assert.True(form.HasUnsavedChanges);
        var draft = form.BuildDraft();
        Assert.False(draft.Audio.KeepWarm);
        Assert.True(draft.UI.ReadySound);

        form.DiscardChanges();
        Assert.False(form.HasUnsavedChanges);
        Assert.True(Field<CheckBox>(form, "_micKeepWarmCheck").Checked);
        Assert.False(Field<CheckBox>(form, "_readySoundCheck").Checked);
    });

    [Fact]
    public void ProviderInputsRemainVisibleWhenCorrectionDisabled_AndDiscardClearsDirtyState() => OnUiThread(() =>
    {
        using var form = new SetupForm();
        var config = new AppConfig();
        config.Llm.Enabled = false;
        form.LoadEditableContent(config, refreshDevices: false);
        form.Show();
        form.SelectTab(SetupTab.Correction);

        // 即使日常自动校对关闭，主服务商连接三要素依然可见可编辑，供改写与回复复用。
        var urlField = Field<TextBox>(form, "_llmBaseUrlField");
        var modelField = Field<TextBox>(form, "_llmModelField");
        Assert.True(urlField.Visible);
        Assert.True(modelField.Visible);

        urlField.Text = "https://api.deepseek.com/v1";
        modelField.Text = "deepseek-chat";
        Assert.True(form.HasUnsavedChanges);
        Assert.False(form.BuildDraft().Llm.Enabled);
        Assert.Equal("https://api.deepseek.com/v1", form.BuildDraft().Llm.BaseUrl);

        // 放弃更改后彻底清零脏状态，避免托盘菜单被幽灵草稿锁死。
        form.DiscardChanges();
        Assert.False(form.HasUnsavedChanges);
        Assert.Equal("", urlField.Text);
    });
}

// 界面语言和共享字体缓存属于进程状态，布局检查不能与其他测试并行切换它们。
[CollectionDefinition("Settings UI", DisableParallelization = true)]
public class SettingsUiCollection { }
