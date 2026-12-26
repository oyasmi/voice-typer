using System.Collections.Generic;
using VoiceTyper.App;
using VoiceTyper.Core;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>验证配置差异策略：最小影响子域、听写阻塞判断与热键重启判断。</summary>
public class ConfigUpdatePolicyTests
{
    [Fact]
    public void UiOnlyChange_DoesNotBlockDuringDictationOrRestartHotkey()
    {
        var oldCfg = new AppConfig();
        var newCfg = oldCfg.Clone();
        newCfg.UI.Opacity = 0.65;

        var scope = ConfigUpdatePolicy.Diff(oldCfg, newCfg, llmApiKeyChanged: false);
        Assert.Equal(ConfigChangeScope.Ui, scope);
        Assert.False(scope.BlocksDuringDictation());
        Assert.False(scope.RequiresHotkeyRestart());
        Assert.False(scope.RequiresControllerHotUpdate());
    }

    [Fact]
    public void HotkeyChange_RequiresHotkeyRestartAndBlocksDictation()
    {
        var oldCfg = new AppConfig();
        var newCfg = oldCfg.Clone();
        newCfg.Hotkey.Key = "F9";
        newCfg.Hotkey.Modifiers = new List<string> { "ctrl" };

        var scope = ConfigUpdatePolicy.Diff(oldCfg, newCfg, llmApiKeyChanged: false);
        Assert.True(scope.BlocksDuringDictation());
        Assert.True(scope.RequiresHotkeyRestart());
        Assert.True(scope.RequiresControllerHotUpdate());
    }

    [Fact]
    public void SharedLlmProviderChange_TriggersAssistDomain()
    {
        var oldCfg = new AppConfig();
        oldCfg.Assist.Enabled = true;
        oldCfg.Assist.LlmSourceValue = AssistLlmSource.ReuseCorrection;
        oldCfg.Llm.BaseUrl = "https://api.openai.com/v1";
        oldCfg.Llm.Model = "gpt-4o-mini";

        var newCfg = oldCfg.Clone();
        newCfg.Llm.Model = "gpt-4.1";

        var scope = ConfigUpdatePolicy.Diff(oldCfg, newCfg, llmApiKeyChanged: false);
        Assert.True((scope & ConfigChangeScope.Llm) != 0);
        Assert.True((scope & ConfigChangeScope.Assist) != 0);
        Assert.False(scope.RequiresHotkeyRestart());
    }

    [Fact]
    public void AssistCustomKeyChange_OnlyTouchesAssistWhenEnabled()
    {
        var cfg = new AppConfig();
        cfg.Assist.Enabled = true;
        cfg.Assist.LlmSourceValue = AssistLlmSource.Custom;

        var scope = ConfigUpdatePolicy.Diff(cfg, cfg.Clone(), llmApiKeyChanged: false, assistApiKeyChanged: true);
        Assert.Equal(ConfigChangeScope.Assist, scope);
        Assert.True(scope.BlocksDuringDictation());
        Assert.False(scope.RequiresHotkeyRestart());
    }
}
