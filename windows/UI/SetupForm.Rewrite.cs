using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.App;
using VoiceTyper.Core;
using VoiceTyper.Services;
using VoiceTyper.Support;

namespace VoiceTyper.UI;

/// <summary>
/// 设置窗口「语音改写」页（RW-7 §9.3）：三段式信息架构（开关与触发 / 三档改写模型与沙盒测试 / 安全上限）。
/// 复用 <see cref="SetupForm"/> 统一的卡片、字段、折叠区、DPI 缩放与底部统一保存事务。
/// </summary>
internal sealed partial class SetupForm
{
    private readonly CheckBox _rewriteEnabledCheck = new();
    private readonly ComboBox _rewriteTriggerCombo = new();
    private readonly Label _rewriteSharedHintLabel = new();
    private readonly TableLayoutPanel _rewriteDedicatedPanel = Stack();
    private readonly Label _rwHotkeyPreview = new();
    private readonly Button _recordRewriteHotkeyButton = new();
    private readonly Button _useCtrlAltSpaceButton = new();
    private readonly Button _useCtrlShiftSpaceButton = new();
    private readonly ComboBox _rwHotkeyModeCombo = new();
    private readonly CheckBox _rwModCtrl = new();
    private readonly CheckBox _rwModAlt = new();
    private readonly CheckBox _rwModShift = new();
    private readonly CheckBox _rwModWin = new();
    private readonly TextBox _rwHotkeyKey = new();
    private readonly CheckBox _rewriteAllowWithoutSelectionCheck = new();

    private readonly TableLayoutPanel _rewriteModelCardHost = Stack();
    private readonly ComboBox _rewriteSourceCombo = new();
    private readonly TableLayoutPanel _rewriteSharedSummaryPanel = Stack();
    private readonly Label _rewriteSharedSummaryLabel = new();
    private readonly Button _rewriteJumpCorrectionButton = new();
    private readonly TableLayoutPanel _rewriteCustomUrlPanel = Stack();
    private readonly TextBox _rewriteBaseUrlField = new();
    private readonly TextBox _rewriteApiKeyField = new();
    private readonly Button _rewriteClearApiKeyButton = new();
    private readonly TableLayoutPanel _rewriteModelNamePanel = Stack();
    private readonly TextBox _rewriteModelField = new();
    private readonly NumericUpDown _rewriteTemperatureField = new();
    private readonly NumericUpDown _rewriteMaxTokensField = new();
    private readonly NumericUpDown _rewriteTimeoutField = new();
    private readonly CheckBox _rewriteStreamCheck = new();
    private readonly CheckBox _rewriteAllowThinkingCheck = new();
    private readonly Button _rewriteTestButton = new();
    private readonly Label _rewriteMessage = new();

    private readonly TableLayoutPanel _rewriteSafetyCardHost = Stack();
    private readonly NumericUpDown _rewriteMaxSelectionCharsField = new();

    private string _loadedRewriteApiKey = "";

    private void BuildRewriteSettings()
    {
        var page = Page(
            SetupTab.Rewrite,
            L10n.T("语音改写"),
            L10n.T("选中任意文本后说出修改指令，由大模型直接改写并替换原选区（支持 Ctrl+Z 一步撤销）。"));

        // 1. 开关与触发方式
        var triggerCard = Card(page, L10n.T("开关与触发"));
        _rewriteEnabledCheck.Text = L10n.T("启用「选中文本 + 语音改写」");
        _rewriteEnabledCheck.AutoSize = true;
        Add(triggerCard, _rewriteEnabledCheck);
        Add(triggerCard, TextLabel(
            L10n.T("仅在按下热键瞬间按需读取当前选区，绝不在后台轮询或读屏；关闭本项时完全保持原听写行为。"),
            9, false, Muted));

        var triggerBody = Stack();
        ConfigureCombo(_rewriteTriggerCombo, Enum.GetValues<RewriteTriggerMode>(), value => (RewriteTriggerMode)value switch
        {
            RewriteTriggerMode.DedicatedHotkey => L10n.T("使用独立专属热键"),
            _ => L10n.T("复用主热键（有选区自动改写，无选区正常听写）"),
        });
        AddField(triggerBody, L10n.T("触发方式"), L10n.T("选择复用主听写热键或独立改写热键。"), _rewriteTriggerCombo, fullWidth: true);

        _rewriteSharedHintLabel.Text = L10n.T("复用主热键时，无选区将直接开始常规听写。若常用应用无法自动识别选区，可切换为独立专属改写热键（支持安全剪贴板读取）。");
        StyleLabel(_rewriteSharedHintLabel, Muted);
        Add(triggerBody, _rewriteSharedHintLabel);

        // 独立专属热键展开区
        StyleLabel(_rwHotkeyPreview, Accent, 15, true);
        Add(_rewriteDedicatedPanel, _rwHotkeyPreview);
        StyleButton(_recordRewriteHotkeyButton, L10n.T("录制改写热键"), true);
        _recordRewriteHotkeyButton.Click += (_, _) => ToggleHotkeyRecording(forRewrite: true);
        StyleButton(_useCtrlAltSpaceButton, L10n.T("使用 Ctrl + Alt + Space"));
        _useCtrlAltSpaceButton.Click += (_, _) => ApplyRewriteHotkeyPreset(ctrl: true, alt: true, shift: false, key: "space");
        StyleButton(_useCtrlShiftSpaceButton, L10n.T("使用 Ctrl + Shift + Space"));
        _useCtrlShiftSpaceButton.Click += (_, _) => ApplyRewriteHotkeyPreset(ctrl: true, alt: false, shift: true, key: "space");
        Add(_rewriteDedicatedPanel, ButtonRow(_recordRewriteHotkeyButton, _useCtrlAltSpaceButton, _useCtrlShiftSpaceButton));

        ConfigureCombo(_rwHotkeyModeCombo, Enum.GetValues<HotkeyMode>(), value => ((HotkeyMode)value).DisplayName());
        AddField(_rewriteDedicatedPanel, L10n.T("按键模式"), L10n.T("按住说话，或按一次开始、再按一次结束。"), _rwHotkeyModeCombo);

        var rwManual = Stack();
        var rwModifiers = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true };
        foreach (var (control, title) in new[] { (_rwModCtrl, "Ctrl"), (_rwModAlt, "Alt"), (_rwModShift, "Shift"), (_rwModWin, "Win") })
        {
            control.Text = title;
            control.AutoSize = true;
            control.CheckedChanged += (_, _) => UpdateRewriteHotkeyPreview();
            rwModifiers.Controls.Add(control);
        }
        Add(rwManual, rwModifiers);
        _rwHotkeyKey.TextChanged += (_, _) => UpdateRewriteHotkeyPreview();
        AddField(rwManual, L10n.T("主键"), L10n.T("字母、数字、F1–F12、Space 或 Tab。"), _rwHotkeyKey);
        AddDisclosure(_rewriteDedicatedPanel, L10n.T("手动编辑改写快捷键"), rwManual);

        _rewriteAllowWithoutSelectionCheck.Text = L10n.T("无选区时按口述指令直接生成内容");
        _rewriteAllowWithoutSelectionCheck.AutoSize = true;
        Add(_rewriteDedicatedPanel, _rewriteAllowWithoutSelectionCheck);
        Add(_rewriteDedicatedPanel, TextLabel(
            L10n.T("开启后在没有选中文本时按改写热键，将直接根据语音指令生成正文并插入光标；默认关闭以避免误触发。"),
            9, false, Muted));
        Add(triggerBody, _rewriteDedicatedPanel);
        Add(triggerCard, triggerBody);

        // 2. 改写模型配置
        var modelCard = Card(_rewriteModelCardHost, L10n.T("改写模型"));
        ConfigureCombo(_rewriteSourceCombo, Enum.GetValues<RewriteLlmSource>(), value => (RewriteLlmSource)value switch
        {
            RewriteLlmSource.SameProviderModel => L10n.T("同服务商，仅换用更强模型"),
            RewriteLlmSource.Custom => L10n.T("完全独立配置（独立地址、密钥与模型）"),
            _ => L10n.T("沿用智能校对模型"),
        });
        AddField(modelCard, L10n.T("模型来源"), L10n.T("支持关闭日常「智能纠错」仅单独启用改写；独立密钥单独加密保存。"), _rewriteSourceCombo, fullWidth: true);

        StyleLabel(_rewriteSharedSummaryLabel, Muted);
        Add(_rewriteSharedSummaryPanel, _rewriteSharedSummaryLabel);
        StyleButton(_rewriteJumpCorrectionButton, L10n.T("前往「智能纠错」页配置服务商"));
        _rewriteJumpCorrectionButton.Click += (_, _) => ShowSettingsPage(SetupTab.Correction);
        Add(_rewriteSharedSummaryPanel, ButtonRow(_rewriteJumpCorrectionButton));
        Add(modelCard, _rewriteSharedSummaryPanel);

        _rewriteBaseUrlField.PlaceholderText = "https://api.openai.com/v1";
        AddField(_rewriteCustomUrlPanel, L10n.T("服务地址"), L10n.T("独立改写服务的 OpenAI 兼容 API 地址。"), _rewriteBaseUrlField, fullWidth: true);
        _rewriteApiKeyField.UseSystemPasswordChar = true;
        AddField(_rewriteCustomUrlPanel, L10n.T("独立 API Key"), L10n.T("使用独立 DPAPI 密钥槽加密保存，与智能纠错互不干扰。"), _rewriteApiKeyField, fullWidth: true);
        StyleButton(_rewriteClearApiKeyButton, L10n.T("清除独立 API Key"));
        _rewriteClearApiKeyButton.Click += (_, _) => { _rewriteApiKeyField.Text = ""; };
        Add(_rewriteCustomUrlPanel, ButtonRow(_rewriteClearApiKeyButton));
        Add(modelCard, _rewriteCustomUrlPanel);

        _rewriteModelField.PlaceholderText = "gpt-4.1 / qwen-max / claude-sonnet-4";
        AddField(_rewriteModelNamePanel, L10n.T("改写模型名称"), L10n.T("可填更强指令遵循模型（如 gpt-4.1 / qwen-max / claude-sonnet-4）。"), _rewriteModelField, fullWidth: true);
        Add(modelCard, _rewriteModelNamePanel);

        var rwAdvanced = Stack();
        ConfigureNumber(_rewriteTemperatureField, ConfigLimits.TemperatureMinDecimal, ConfigLimits.TemperatureMaxDecimal, 2, 0.05m);
        ConfigureNumber(_rewriteMaxTokensField, ConfigLimits.RewriteMaxTokensMin, ConfigLimits.RewriteMaxTokensMax, 0, 256);
        ConfigureNumber(_rewriteTimeoutField, ConfigLimits.RewriteTimeoutSecondsMinDecimal, ConfigLimits.RewriteTimeoutSecondsMaxDecimal, 0, 5);
        AddField(rwAdvanced, L10n.T("温度"), L10n.T("默认 0.3，兼顾改写自然度与指令遵循稳定度。"), _rewriteTemperatureField);
        AddField(rwAdvanced, L10n.T("最大输出 Token"), L10n.T("默认 2048；较长选区会自动按选区字数放大上限。"), _rewriteMaxTokensField);
        AddField(rwAdvanced, L10n.T("超时（秒）"), L10n.T("默认 20 秒；长选区与推理模型会自动放宽上限。"), _rewriteTimeoutField);
        _rewriteStreamCheck.Text = L10n.T("启用流式预览");
        _rewriteStreamCheck.AutoSize = true;
        Add(rwAdvanced, _rewriteStreamCheck);
        Add(rwAdvanced, TextLabel(L10n.T("开启后通过流式接口在浮窗实时预览改写进度，待整段安全校验通过后再一次性替换选区。"), 9, false, Muted));
        _rewriteAllowThinkingCheck.Text = L10n.T("允许推理模型深度思考");
        _rewriteAllowThinkingCheck.AutoSize = true;
        Add(rwAdvanced, _rewriteAllowThinkingCheck);
        Add(rwAdvanced, TextLabel(L10n.T("默认关闭以追求低延迟；仅在使用推理模型（如 o3/R1/Qwen3）做复杂重构时建议开启，会增加首字耗时。"), 9, false, Muted));
        AddDisclosure(modelCard, L10n.T("高级参数"), rwAdvanced);

        StyleButton(_rewriteTestButton, L10n.T("测试改写"));
        _rewriteTestButton.Click += async (_, _) => await HandleTestLlmRewrite();
        Add(modelCard, ButtonRow(_rewriteTestButton));
        StyleLabel(_rewriteMessage, Muted);
        Add(modelCard, _rewriteMessage);
        Add(page, _rewriteModelCardHost);

        // 3. 安全上限
        var safetyCard = Card(_rewriteSafetyCardHost, L10n.T("安全上限"));
        ConfigureNumber(_rewriteMaxSelectionCharsField, ConfigLimits.RewriteMaxSelectionCharsMin, ConfigLimits.RewriteMaxSelectionCharsMax, 0, 500);
        AddField(
            safetyCard,
            L10n.T("最大选中文本字数"),
            L10n.T("选中字数超过上限时将拒绝改写且不会覆盖选区，防止误全选整篇长文时意外发送给模型。"),
            _rewriteMaxSelectionCharsField);
        Add(page, _rewriteSafetyCardHost);

        void SyncVisibility()
        {
            var enabled = _rewriteEnabledCheck.Checked;
            triggerBody.Visible = enabled;
            _rewriteModelCardHost.Visible = enabled;
            _rewriteSafetyCardHost.Visible = enabled;

            var isDedicated = _rewriteTriggerCombo.SelectedItem is RewriteTriggerMode.DedicatedHotkey;
            _rewriteSharedHintLabel.Visible = !isDedicated;
            _rewriteDedicatedPanel.Visible = isDedicated;

            var source = _rewriteSourceCombo.SelectedItem is RewriteLlmSource s ? s : RewriteLlmSource.ReuseCorrection;
            _rewriteSharedSummaryPanel.Visible = source != RewriteLlmSource.Custom;
            _rewriteCustomUrlPanel.Visible = source == RewriteLlmSource.Custom;
            _rewriteModelNamePanel.Visible = source != RewriteLlmSource.ReuseCorrection;
            UpdateRewriteSharedSummary();
        }

        _rewriteEnabledCheck.CheckedChanged += (_, _) => SyncVisibility();
        _rewriteTriggerCombo.SelectedIndexChanged += (_, _) => SyncVisibility();
        _rewriteSourceCombo.SelectedIndexChanged += (_, _) => SyncVisibility();
        SyncVisibility();
    }

    private void ApplyRewriteHotkeyPreset(bool ctrl, bool alt, bool shift, string key)
    {
        _rwModCtrl.Checked = ctrl;
        _rwModAlt.Checked = alt;
        _rwModShift.Checked = shift;
        _rwModWin.Checked = false;
        _rwHotkeyKey.Text = key;
        UpdateRewriteHotkeyPreview();
    }

    private void UpdateRewriteHotkeyPreview()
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
        _rwHotkeyPreview.Text = parts.Count == 0 ? "—" : string.Join("+", parts);
    }

    private void UpdateRewriteSharedSummary()
    {
        var url = _llmBaseUrlField.Text.Trim();
        var model = _llmModelField.Text.Trim();
        var source = _rewriteSourceCombo.SelectedItem is RewriteLlmSource s ? s : RewriteLlmSource.ReuseCorrection;
        if (string.IsNullOrEmpty(url))
        {
            _rewriteSharedSummaryLabel.Text = L10n.T("尚未配置智能纠错服务商");
            _rewriteSharedSummaryLabel.ForeColor = Color.DarkOrange;
            _rewriteJumpCorrectionButton.Visible = true;
            return;
        }
        _rewriteJumpCorrectionButton.Visible = false;
        _rewriteSharedSummaryLabel.ForeColor = Muted;
        _rewriteSharedSummaryLabel.Text = source == RewriteLlmSource.ReuseCorrection
            ? L10n.F("当前复用：{0}", string.IsNullOrEmpty(model) ? url : $"{url} · {model}")
            : L10n.F("复用接口地址：{0}", url);
    }

    private void LoadRewriteSettings(RewriteConfig rewrite)
    {
        var rw = rewrite ?? new RewriteConfig();
        _rewriteEnabledCheck.Checked = rw.Enabled;
        _rewriteTriggerCombo.SelectedItem = rw.TriggerValue;
        _rewriteAllowWithoutSelectionCheck.Checked = rw.AllowWithoutSelection;
        _rewriteMaxSelectionCharsField.Value = Math.Clamp(
            rw.MaxSelectionChars,
            ConfigLimits.RewriteMaxSelectionCharsMin,
            ConfigLimits.RewriteMaxSelectionCharsMax);

        var hk = rw.Hotkey ?? RewriteConfig.CreateDefaultHotkey();
        var mods = hk.Modifiers.Select(m => m.ToLowerInvariant()).ToHashSet();
        _rwModCtrl.Checked = mods.Contains("ctrl") || mods.Contains("control");
        _rwModAlt.Checked = mods.Contains("alt") || mods.Contains("option");
        _rwModShift.Checked = mods.Contains("shift");
        _rwModWin.Checked = mods.Any(m => m is "win" or "win_l" or "win_r" or "super" or "command" or "cmd");
        _rwHotkeyKey.Text = hk.Key;
        _rwHotkeyModeCombo.SelectedItem = hk.ModeValue;
        UpdateRewriteHotkeyPreview();

        _rewriteSourceCombo.SelectedItem = rw.LlmSourceValue;
        var rwLlm = rw.Llm ?? new RewriteLlmConfig();
        _rewriteBaseUrlField.Text = rwLlm.BaseUrl ?? "";
        _rewriteModelField.Text = rwLlm.Model ?? "";
        SetNumberValue(_rewriteTemperatureField, rwLlm.Temperature);
        _rewriteMaxTokensField.Value = Math.Clamp(rwLlm.MaxTokens, ConfigLimits.RewriteMaxTokensMin, ConfigLimits.RewriteMaxTokensMax);
        SetNumberValue(_rewriteTimeoutField, rwLlm.Timeout);
        _rewriteStreamCheck.Checked = rwLlm.Stream;
        _rewriteAllowThinkingCheck.Checked = rwLlm.AllowThinking;

        var (rwKeyStatus, rwKey) = OnLoadRewriteApiKey?.Invoke() ?? (SecretReadStatus.NotSaved, "");
        _rewriteApiKeyField.Text = rwKey;
        _loadedRewriteApiKey = rwKey;
        if (rwKeyStatus == SecretReadStatus.Failed && rw.Enabled && rw.LlmSourceValue == RewriteLlmSource.Custom)
        {
            SetMessage(_rewriteMessage, L10n.T("无法读取已保存的改写 API Key，请重新填写并保存。"), Color.Firebrick);
        }
        else
        {
            _rewriteMessage.Text = "";
            _rewriteMessage.Visible = false;
        }
        UpdateRewriteSharedSummary();
    }

    private RewriteConfig BuildRewriteDraft()
    {
        var modifiers = new List<string>();
        if (_rwModCtrl.Checked) modifiers.Add("ctrl");
        if (_rwModAlt.Checked) modifiers.Add("alt");
        if (_rwModShift.Checked) modifiers.Add("shift");
        if (_rwModWin.Checked) modifiers.Add("win");
        var key = _rwHotkeyKey.Text.Trim().ToLowerInvariant();
        if (ModifierHotkeys.IsModifierOnlyKey(key)) modifiers.Clear();

        return new RewriteConfig
        {
            Enabled = _rewriteEnabledCheck.Checked,
            TriggerValue = _rewriteTriggerCombo.SelectedItem is RewriteTriggerMode t ? t : RewriteTriggerMode.SharedHotkey,
            AllowWithoutSelection = _rewriteAllowWithoutSelectionCheck.Checked,
            MaxSelectionChars = (int)_rewriteMaxSelectionCharsField.Value,
            Hotkey = new HotkeyConfig
            {
                Key = key,
                Modifiers = modifiers,
                ModeValue = _rwHotkeyModeCombo.SelectedItem is HotkeyMode m ? m : HotkeyMode.Hold,
            },
            LlmSourceValue = _rewriteSourceCombo.SelectedItem is RewriteLlmSource s ? s : RewriteLlmSource.ReuseCorrection,
            Llm = new RewriteLlmConfig
            {
                BaseUrl = _rewriteBaseUrlField.Text.Trim(),
                Model = _rewriteModelField.Text.Trim(),
                Temperature = (double)_rewriteTemperatureField.Value,
                MaxTokens = (int)_rewriteMaxTokensField.Value,
                Timeout = (double)_rewriteTimeoutField.Value,
                Stream = _rewriteStreamCheck.Checked,
                AllowThinking = _rewriteAllowThinkingCheck.Checked,
            },
        };
    }

    private async Task HandleTestLlmRewrite()
    {
        if (OnTestLlmRewrite is null) return;
        var draft = BuildDraft();
        var resolved = RewriteLlmResolver.Resolve(
            draft.Llm,
            _llmApiKeyField.Text,
            draft.Rewrite,
            _rewriteApiKeyField.Text);
        if (!resolved.IsOk || resolved.Config is null)
        {
            SetMessage(_rewriteMessage, AppCoordinator.RewriteConfigIssueMessage(resolved, draft.Rewrite.LlmSourceValue), Color.Firebrick);
            return;
        }

        _rewriteTestButton.Enabled = false;
        SetMessage(_rewriteMessage, L10n.T("正在测试改写..."), Color.Gray);
        try
        {
            var result = await OnTestLlmRewrite(resolved.Config).ConfigureAwait(true);
            SetMessage(_rewriteMessage, result.Message, result.Ok ? Color.SeaGreen : Color.Firebrick);
        }
        catch (Exception ex)
        {
            SetMessage(_rewriteMessage, L10n.F("改写测试失败：{0}", ex.Message), Color.Firebrick);
        }
        finally
        {
            _rewriteTestButton.Enabled = true;
        }
    }
}
