using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.App;
using VoiceTyper.Core;
using VoiceTyper.Services;
using VoiceTyper.Support;

namespace VoiceTyper.UI;

/// <summary>
/// 设置窗口「改写与回复」页：三段式信息架构（开关与触发 / 三档模型与并行测试 / 安全上限）。
/// 复用 <see cref="SetupForm"/> 统一的 Fluent 卡片、字段、折叠区、DPI 缩放、常用服务商预设与底部统一保存事务。
/// </summary>
internal sealed partial class SetupForm
{
    private readonly FluentToggleSwitch _assistEnabledCheck = new();
    private readonly FluentComboBox _assistTriggerCombo = new();
    private readonly WrapLabel _assistSharedHintLabel = new();
    private readonly SettingsStack _assistDedicatedPanel = Stack();
    private readonly WrapLabel _rwHotkeyPreview = new();
    private readonly FluentButton _recordAssistHotkeyButton = new();
    private readonly FluentButton _useCtrlAltSpaceButton = new();
    private readonly FluentButton _useCtrlShiftSpaceButton = new();
    private readonly FluentComboBox _rwHotkeyModeCombo = new();
    private readonly CheckBox _rwModCtrl = new();
    private readonly CheckBox _rwModAlt = new();
    private readonly CheckBox _rwModShift = new();
    private readonly CheckBox _rwModWin = new();
    private readonly TextBox _rwHotkeyKey = new();
    private readonly FluentToggleSwitch _assistGenerateWithoutSelectionCheck = new();

    private readonly SettingsStack _assistModelCardHost = Stack();
    private readonly FluentComboBox _assistSourceCombo = new();
    private readonly SettingsStack _assistSharedSummaryPanel = Stack();
    private readonly WrapLabel _assistSharedSummaryLabel = new();
    private readonly FluentButton _assistJumpCorrectionButton = new();
    private readonly SettingsStack _assistCustomUrlPanel = Stack();
    private readonly TextBox _assistBaseUrlField = new();
    private readonly TextBox _assistApiKeyField = new();
    private readonly FluentButton _assistClearApiKeyButton = new();
    private readonly SettingsStack _assistModelNamePanel = Stack();
    private readonly TextBox _assistModelField = new();
    private readonly FluentSlider _assistTemperatureField = new();
    private readonly FluentNumericUpDown _assistMaxTokensField = new();
    private readonly FluentNumericUpDown _assistTimeoutField = new();
    private readonly FluentToggleSwitch _assistStreamCheck = new();
    private readonly FluentToggleSwitch _assistAllowThinkingCheck = new();
    private readonly FluentButton _assistTestButton = new();
    private readonly WrapLabel _assistMessage = new();

    private readonly SettingsStack _assistSafetyCardHost = Stack();
    private readonly FluentNumericUpDown _assistMaxSelectionCharsField = new();

    private string _loadedAssistApiKey = "";
    private Action? _syncAssistVisibility;

    private void BuildAssistSettings()
    {
        var page = Page(
            SetupTab.Assist,
            L10n.T("改写与回复"),
            L10n.T("选中文字说出指令即可改写或回复：可编辑文字原地替换（支持 Ctrl+Z 一步撤销），只读或无法确认的文字与所有回复展示在结果卡片中并暂存剪贴板。"));

        // 1. 开关与触发方式
        var triggerCard = Card(page, L10n.T("开关与触发"));
        AddToggleField(triggerCard,
            L10n.T("启用改写与回复"),
            L10n.T("仅在按下热键瞬间按需读取当前选区，绝不在后台轮询或读屏；关闭本项时完全保持原听写行为。"),
            _assistEnabledCheck);

        var triggerBody = Stack();
        triggerBody.DrawRowDividers = true;
        ConfigureCombo(_assistTriggerCombo, Enum.GetValues<AssistTrigger>(), value => (AssistTrigger)value switch
        {
            AssistTrigger.DedicatedHotkey => L10n.T("使用独立专属热键"),
            _ => L10n.T("复用主热键（有选区时改写或回复，无选区时听写）"),
        });
        AddField(triggerBody, L10n.T("触发方式"), L10n.T("选择复用主听写热键或独立热键。"), _assistTriggerCombo, fullWidth: true);

        _assistSharedHintLabel.Text = L10n.T("复用主热键时，无选区将直接开始常规听写。若常用应用无法自动识别选区，可切换为独立专属热键（支持安全剪贴板读取）。");
        StyleLabel(_assistSharedHintLabel, MessageTone.Muted, 8.75f);
        Add(triggerBody, _assistSharedHintLabel);

        // 独立专属热键展开区
        _assistDedicatedPanel.DrawRowDividers = true;
        var rwBadge = new FluentHotkeyBadge();
        _rwHotkeyPreview.Dock = DockStyle.None;
        _rwHotkeyPreview.AutoSize = true;
        _rwHotkeyPreview.Font = UiFonts.Get(12.5f, bold: true);
        SetLabelTone(_rwHotkeyPreview, MessageTone.Accent);
        rwBadge.Controls.Add(_rwHotkeyPreview);

        StyleButton(_recordAssistHotkeyButton, L10n.T("录制独立热键"), primary: true);
        _recordAssistHotkeyButton.Click += (_, _) => ToggleHotkeyRecording(forAssist: true);
        StyleButton(_useCtrlAltSpaceButton, L10n.T("使用 Ctrl + Alt + Space"));
        _useCtrlAltSpaceButton.Click += (_, _) => ApplyAssistHotkeyPreset(ctrl: true, alt: true, shift: false, key: "space");
        StyleButton(_useCtrlShiftSpaceButton, L10n.T("使用 Ctrl + Shift + Space"));
        _useCtrlShiftSpaceButton.Click += (_, _) => ApplyAssistHotkeyPreset(ctrl: true, alt: false, shift: true, key: "space");
        var rwHotkeyRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 4),
        };
        rwHotkeyRow.Controls.AddRange(new Control[] { rwBadge, _recordAssistHotkeyButton, _useCtrlAltSpaceButton, _useCtrlShiftSpaceButton });
        Add(_assistDedicatedPanel, rwHotkeyRow);

        ConfigureCombo(_rwHotkeyModeCombo, Enum.GetValues<HotkeyMode>(), value => ((HotkeyMode)value).DisplayName());
        AddField(_assistDedicatedPanel, L10n.T("按键模式"), L10n.T("按住说话，或按一次开始、再按一次结束。"), _rwHotkeyModeCombo, fullWidth: true);

        var rwManual = Stack();
        var rwModifiers = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 2, 0, 4) };
        foreach (var (control, title) in new[] { (_rwModCtrl, "Ctrl"), (_rwModAlt, "Alt"), (_rwModShift, "Shift"), (_rwModWin, "Win") })
        {
            control.Text = title;
            control.AutoSize = true;
            control.Margin = new Padding(0, 2, 14, 2);
            control.CheckedChanged += (_, _) => UpdateAssistHotkeyPreview();
            rwModifiers.Controls.Add(control);
        }
        Add(rwManual, rwModifiers);
        _rwHotkeyKey.TextChanged += (_, _) => UpdateAssistHotkeyPreview();
        AddField(rwManual, L10n.T("主键"), L10n.T("字母、数字、F1–F12、Space 或 Tab。"), _rwHotkeyKey);
        AddDisclosure(_assistDedicatedPanel, L10n.T("手动编辑独立快捷键"), rwManual);

        AddToggleField(_assistDedicatedPanel,
            L10n.T("无选区时按口述指令直接生成内容"),
            L10n.T("开启后在没有选中文本时按独立热键，将直接根据语音指令生成正文并插入光标；默认关闭以避免误触发。"),
            _assistGenerateWithoutSelectionCheck);
        Add(triggerBody, _assistDedicatedPanel);
        Add(triggerCard, triggerBody);

        // 2. 模型配置
        var modelCard = Card(_assistModelCardHost, L10n.T("模型"));
        ConfigureCombo(_assistSourceCombo, Enum.GetValues<AssistLlmSource>(), value => (AssistLlmSource)value switch
        {
            AssistLlmSource.SameProviderModel => L10n.T("同服务商，仅换用更强模型"),
            AssistLlmSource.Custom => L10n.T("完全独立配置（独立地址、密钥与模型）"),
            _ => L10n.T("沿用智能校对模型"),
        });
        AddField(modelCard, L10n.T("模型来源"), L10n.T("支持关闭日常「智能纠错」仅单独启用改写与回复；独立密钥单独加密保存。"), _assistSourceCombo, fullWidth: true);

        StyleLabel(_assistSharedSummaryLabel, MessageTone.Muted, 8.75f);
        Add(_assistSharedSummaryPanel, _assistSharedSummaryLabel);
        StyleButton(_assistJumpCorrectionButton, L10n.T("前往「智能纠错」页配置服务商"));
        _assistJumpCorrectionButton.Click += (_, _) => ShowSettingsPage(SetupTab.Correction);
        Add(_assistSharedSummaryPanel, ButtonRow(_assistJumpCorrectionButton));
        Add(modelCard, _assistSharedSummaryPanel);

        _assistCustomUrlPanel.DrawRowDividers = true;
        var rwPresetBtn = CreateProviderPresetButton(preset =>
        {
            _assistBaseUrlField.Text = preset.BaseUrl;
            _assistModelField.Text = preset.RecommendedModel;
            SetMessage(_assistMessage, L10n.F("已填入 {0} 预设，请补充独立 API Key 后保存。", preset.DisplayName), MessageTone.Accent);
        });
        AddField(_assistCustomUrlPanel, L10n.T("常用服务商预设"), L10n.T("一键填入服务地址与推荐模型；独立 API Key 需自行填写。"), rwPresetBtn);

        _assistBaseUrlField.PlaceholderText = "https://api.openai.com/v1";
        AddField(_assistCustomUrlPanel, L10n.T("服务地址"), L10n.T("独立服务的 OpenAI 兼容 API 地址。"), _assistBaseUrlField, fullWidth: true);
        var rwSecretRow = new SecretInputRow(_assistApiKeyField, L10n.T("显示"), L10n.T("隐藏"));
        AddField(_assistCustomUrlPanel, L10n.T("独立 API Key"), L10n.T("使用独立 DPAPI 密钥槽加密保存，与智能纠错互不干扰。"), rwSecretRow, fullWidth: true);
        StyleButton(_assistClearApiKeyButton, L10n.T("清除独立 API Key"));
        _assistClearApiKeyButton.Click += (_, _) => { _assistApiKeyField.Text = ""; };
        Add(_assistCustomUrlPanel, ButtonRow(_assistClearApiKeyButton));
        Add(modelCard, _assistCustomUrlPanel);

        _assistModelField.PlaceholderText = "gpt-4.1 / qwen-max / claude-sonnet-4";
        AddField(_assistModelNamePanel, L10n.T("模型名称"), L10n.T("可填更强指令遵循模型（如 gpt-4.1 / qwen-max / claude-sonnet-4）。"), _assistModelField, fullWidth: true);
        Add(modelCard, _assistModelNamePanel);

        var rwAdvanced = Stack();
        rwAdvanced.DrawRowDividers = true;
        ConfigureSlider(_assistTemperatureField, ConfigLimits.TemperatureMinDecimal, ConfigLimits.TemperatureMaxDecimal, 2, 0.05m,
            v => v.ToString("0.00", CultureInfo.InvariantCulture));
        ConfigureNumber(_assistMaxTokensField, ConfigLimits.AssistMaxTokensMin, ConfigLimits.AssistMaxTokensMax, 0, 256);
        ConfigureNumber(_assistTimeoutField, ConfigLimits.AssistTimeoutSecondsMinDecimal, ConfigLimits.AssistTimeoutSecondsMaxDecimal, 0, 5);
        AddField(rwAdvanced, L10n.T("温度"), L10n.T("默认 0.3，兼顾输出自然度与指令遵循稳定度。"), _assistTemperatureField);
        AddField(rwAdvanced, L10n.T("最大输出 Token"), L10n.T("默认 2048；较长选区会自动按选区字数放大上限。"), _assistMaxTokensField);
        AddField(rwAdvanced, L10n.T("超时（秒）"), L10n.T("默认 20 秒；长选区与推理模型会自动放宽上限。"), _assistTimeoutField);
        AddToggleField(rwAdvanced, L10n.T("启用流式预览"),
            L10n.T("默认开启：通过流式接口在浮窗实时预览进度并即时区分改写/回复，待整段安全校验通过后再落盘。"),
            _assistStreamCheck);
        AddToggleField(rwAdvanced, L10n.T("允许推理模型深度思考"),
            L10n.T("默认关闭以追求低延迟；仅在使用推理模型（如 o3/R1/Qwen3）做复杂重构时建议开启，会增加首字耗时。"),
            _assistAllowThinkingCheck);
        AddDisclosure(modelCard, L10n.T("高级参数"), rwAdvanced);

        StyleButton(_assistTestButton, L10n.T("测试"));
        _assistTestButton.Click += async (_, _) => await HandleTestLlmAssist();
        Add(modelCard, ButtonRow(_assistTestButton));
        StyleLabel(_assistMessage, MessageTone.Muted, 8.75f);
        _assistMessage.Visible = false;
        Add(modelCard, _assistMessage);
        Add(page, _assistModelCardHost);

        // 3. 安全上限
        var safetyCard = Card(_assistSafetyCardHost, L10n.T("安全上限"));
        ConfigureNumber(_assistMaxSelectionCharsField, ConfigLimits.AssistMaxSelectionCharsMin, ConfigLimits.AssistMaxSelectionCharsMax, 0, 500);
        AddField(
            safetyCard,
            L10n.T("最大选中文本字数"),
            L10n.T("选中字数超过上限时将直接跳过且不会覆盖原文，防止误全选整篇长文时意外发送给模型。"),
            _assistMaxSelectionCharsField);
        Add(page, _assistSafetyCardHost);

        void SyncVisibility()
        {
            void Apply()
            {
                var enabled = _assistEnabledCheck.Checked;
                triggerBody.Visible = enabled;
                _assistModelCardHost.Visible = enabled;
                _assistSafetyCardHost.Visible = enabled;

                var isDedicated = _assistTriggerCombo.SelectedItem is AssistTrigger.DedicatedHotkey;
                _assistSharedHintLabel.Visible = !isDedicated;
                _assistDedicatedPanel.Visible = isDedicated;

                var source = _assistSourceCombo.SelectedItem is AssistLlmSource s ? s : AssistLlmSource.ReuseCorrection;
                _assistSharedSummaryPanel.Visible = source != AssistLlmSource.Custom;
                _assistCustomUrlPanel.Visible = source == AssistLlmSource.Custom;
                _assistModelNamePanel.Visible = source != AssistLlmSource.ReuseCorrection;
                UpdateAssistSharedSummary();
            }

            if (!_loading && Visible && _pageHost.IsHandleCreated)
            {
                WithRedrawFrozen(_pageHost, () =>
                {
                    page.SuspendLayout();
                    try { Apply(); }
                    finally { page.ResumeLayout(performLayout: true); }
                    ConvergeActivePageLayout();
                });
            }
            else
            {
                Apply();
            }
        }

        _syncAssistVisibility = SyncVisibility;
        _assistEnabledCheck.CheckedChanged += (_, _) => { if (!_loading) SyncVisibility(); };
        _assistTriggerCombo.SelectedIndexChanged += (_, _) => { if (!_loading) SyncVisibility(); };
        _assistSourceCombo.SelectedIndexChanged += (_, _) => { if (!_loading) SyncVisibility(); };
        SyncVisibility();
    }

    private void ApplyAssistHotkeyPreset(bool ctrl, bool alt, bool shift, string key)
    {
        _rwModCtrl.Checked = ctrl;
        _rwModAlt.Checked = alt;
        _rwModShift.Checked = shift;
        _rwModWin.Checked = false;
        _rwHotkeyKey.Text = key;
        UpdateAssistHotkeyPreview();
    }

    private void UpdateAssistHotkeyPreview()
    {
        var key = _rwHotkeyKey.Text.Trim();
        var modifierOnly = ModifierHotkeys.IsModifierOnlyKey(key);
        foreach (var c in new[] { _rwModCtrl, _rwModAlt, _rwModShift, _rwModWin }) c.Enabled = !modifierOnly;
        if (modifierOnly)
        {
            _rwHotkeyPreview.Text = ModifierHotkeys.DisplayName(key) ?? key;
            return;
        }
        var parts = new List<string>();
        if (_rwModCtrl.Checked) parts.Add("Ctrl");
        if (_rwModAlt.Checked) parts.Add("Alt");
        if (_rwModShift.Checked) parts.Add("Shift");
        if (_rwModWin.Checked) parts.Add("Win");
        if (!string.IsNullOrEmpty(key)) parts.Add(key.ToUpperInvariant());
        _rwHotkeyPreview.Text = parts.Count == 0 ? "—" : string.Join(" + ", parts);
    }

    private void UpdateAssistSharedSummary()
    {
        var url = _llmBaseUrlField.Text.Trim();
        var model = _llmModelField.Text.Trim();
        var source = _assistSourceCombo.SelectedItem is AssistLlmSource s ? s : AssistLlmSource.ReuseCorrection;
        if (string.IsNullOrEmpty(url))
        {
            _assistSharedSummaryLabel.Text = L10n.T("尚未配置智能纠错服务商");
            SetLabelTone(_assistSharedSummaryLabel, MessageTone.Warning);
            _assistJumpCorrectionButton.Visible = true;
            return;
        }
        _assistJumpCorrectionButton.Visible = false;
        SetLabelTone(_assistSharedSummaryLabel, MessageTone.Muted);
        _assistSharedSummaryLabel.Text = source == AssistLlmSource.ReuseCorrection
            ? L10n.F("当前复用：{0}", string.IsNullOrEmpty(model) ? url : $"{url} · {model}")
            : L10n.F("复用接口地址：{0}", url);
    }

    private void LoadAssistSettings(AssistConfig rewrite)
    {
        var rw = rewrite ?? new AssistConfig();
        _assistEnabledCheck.Checked = rw.Enabled;
        _assistTriggerCombo.SelectedItem = rw.TriggerValue;
        _assistGenerateWithoutSelectionCheck.Checked = rw.GenerateWithoutSelection;
        _assistMaxSelectionCharsField.Value = Math.Clamp(
            rw.MaxSelectionChars,
            ConfigLimits.AssistMaxSelectionCharsMin,
            ConfigLimits.AssistMaxSelectionCharsMax);

        var hk = rw.Hotkey ?? AssistConfig.CreateDefaultHotkey();
        var mods = hk.Modifiers.Select(m => m.ToLowerInvariant()).ToHashSet();
        _rwModCtrl.Checked = mods.Contains("ctrl") || mods.Contains("control");
        _rwModAlt.Checked = mods.Contains("alt") || mods.Contains("option");
        _rwModShift.Checked = mods.Contains("shift");
        _rwModWin.Checked = mods.Any(m => m is "win" or "win_l" or "win_r" or "super" or "command" or "cmd");
        _rwHotkeyKey.Text = hk.Key;
        _rwHotkeyModeCombo.SelectedItem = hk.ModeValue;
        UpdateAssistHotkeyPreview();

        _assistSourceCombo.SelectedItem = rw.LlmSourceValue;
        var rwLlm = rw.Llm ?? new AssistLlmConfig();
        _assistBaseUrlField.Text = rwLlm.BaseUrl ?? "";
        _assistModelField.Text = rwLlm.Model ?? "";
        SetSliderValue(_assistTemperatureField, rwLlm.Temperature);
        _assistMaxTokensField.Value = Math.Clamp(rwLlm.MaxTokens, ConfigLimits.AssistMaxTokensMin, ConfigLimits.AssistMaxTokensMax);
        SetNumberValue(_assistTimeoutField, rwLlm.Timeout);
        _assistStreamCheck.Checked = rwLlm.Stream;
        _assistAllowThinkingCheck.Checked = rwLlm.AllowThinking;

        var (rwKeyStatus, rwKey) = OnLoadAssistApiKey?.Invoke() ?? (SecretReadStatus.NotSaved, "");
        _assistApiKeyField.Text = rwKey;
        _loadedAssistApiKey = rwKey;
        if (rwKeyStatus == SecretReadStatus.Failed && rw.Enabled && rw.LlmSourceValue == AssistLlmSource.Custom)
        {
            SetMessage(_assistMessage, L10n.T("无法读取已保存的独立 API Key，请重新填写并保存。"), MessageTone.Danger);
        }
        else
        {
            SetMessage(_assistMessage, "", MessageTone.Muted);
        }
        _syncAssistVisibility?.Invoke();
    }

    private AssistConfig BuildAssistDraft(bool commitEdits = true)
    {
        var modifiers = new List<string>();
        if (_rwModCtrl.Checked) modifiers.Add("ctrl");
        if (_rwModAlt.Checked) modifiers.Add("alt");
        if (_rwModShift.Checked) modifiers.Add("shift");
        if (_rwModWin.Checked) modifiers.Add("win");
        var key = _rwHotkeyKey.Text.Trim().ToLowerInvariant();
        if (ModifierHotkeys.IsModifierOnlyKey(key)) modifiers.Clear();

        return new AssistConfig
        {
            Enabled = _assistEnabledCheck.Checked,
            TriggerValue = _assistTriggerCombo.SelectedItem is AssistTrigger t ? t : AssistTrigger.SharedHotkey,
            GenerateWithoutSelection = _assistGenerateWithoutSelectionCheck.Checked,
            MaxSelectionChars = (int)ReadNumericValue(_assistMaxSelectionCharsField, commitEdits),
            Hotkey = new HotkeyConfig
            {
                Key = key,
                Modifiers = modifiers,
                ModeValue = _rwHotkeyModeCombo.SelectedItem is HotkeyMode m ? m : HotkeyMode.Hold,
            },
            LlmSourceValue = _assistSourceCombo.SelectedItem is AssistLlmSource s ? s : AssistLlmSource.ReuseCorrection,
            Llm = new AssistLlmConfig
            {
                BaseUrl = _assistBaseUrlField.Text.Trim(),
                Model = _assistModelField.Text.Trim(),
                Temperature = (double)_assistTemperatureField.Value,
                MaxTokens = (int)ReadNumericValue(_assistMaxTokensField, commitEdits),
                Timeout = (double)ReadNumericValue(_assistTimeoutField, commitEdits),
                Stream = _assistStreamCheck.Checked,
                AllowThinking = _assistAllowThinkingCheck.Checked,
            },
        };
    }

    private async Task HandleTestLlmAssist()
    {
        if (OnTestLlmAssist is null) return;
        var draft = BuildDraft();
        var resolved = AssistLlmResolver.Resolve(
            draft.Llm,
            _llmApiKeyField.Text,
            draft.Assist,
            _assistApiKeyField.Text);
        if (!resolved.IsOk || resolved.Config is null)
        {
            SetMessage(_assistMessage, AppCoordinator.AssistConfigIssueMessage(resolved, draft.Assist.LlmSourceValue), MessageTone.Danger);
            return;
        }

        _assistTestButton.Enabled = false;
        SetMessage(_assistMessage, L10n.T("正在测试..."), MessageTone.Muted);
        try
        {
            var result = await OnTestLlmAssist(resolved.Config).ConfigureAwait(true);
            SetMessage(_assistMessage, result.Message, result.Ok ? MessageTone.Success : MessageTone.Danger);
        }
        catch (Exception ex)
        {
            SetMessage(_assistMessage, L10n.F("测试失败：{0}", ex.Message), MessageTone.Danger);
        }
        finally
        {
            _assistTestButton.Enabled = true;
        }
    }
}
