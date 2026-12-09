using VoiceTyper.Core;
using VoiceTyper.Services;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// W-14（F-13 / R2-12 / R4-05）：手改 YAML 或历史脏数据里越界的值必须在 <see cref="AppConfig.Validated"/>
/// 里被夹逼回合法范围，不能未经校验就进入运行态。C# 直译自 macos/Tests/VoiceTyperTests/AppConfigTests.swift
/// 中与本项对应的用例。
/// </summary>
public class AppConfigValidationTests
{
    [Fact]
    public void ResetsNonFiniteTemperature_ToLowerBound()
    {
        var config = new AppConfig();
        config.Llm.Temperature = double.NaN;
        Assert.Equal(0, config.Validated().Llm.Temperature);

        config.Llm.Temperature = double.PositiveInfinity;
        Assert.Equal(0, config.Validated().Llm.Temperature);
    }

    [Fact]
    public void ResetsNonFiniteOpacity_ToLowerBound()
    {
        var config = new AppConfig();
        config.UI.Opacity = double.NaN;
        Assert.Equal(0.1, config.Validated().UI.Opacity);
    }

    [Fact]
    public void DefaultHotkey_IsRightCtrl_AndSurvivesValidation()
    {
        var validated = new AppConfig().Validated().Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, validated.Key);
        Assert.Empty(validated.Modifiers);
        Assert.True(validated.IsModifierOnly);
    }

    /// <summary>R4-05：不支持的主键必须回落默认热键，而不是原样进入运行态。</summary>
    [Fact]
    public void FallsBackToDefaultHotkey_WhenKeyUnsupported()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "ctrl" }, Key = "not-a-real-key" };

        var validated = config.Validated().Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, validated.Key);
        Assert.Empty(validated.Modifiers);
    }

    /// <summary>
    /// R4-05 核心场景：主键受支持但不带任何修饰键——手改配置文件可达
    /// （HotkeyService 只检查键名是否支持，不要求修饰键非空），会导致正常打字敲这个字母
    /// 都触发一次录音。必须回落默认热键，不能静默接受。
    /// </summary>
    [Fact]
    public void FallsBackToDefaultHotkey_WhenNoModifiers()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new(), Key = "d" };

        var validated = config.Validated().Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, validated.Key);
        Assert.Empty(validated.Modifiers);
    }

    [Fact]
    public void KeepsValidHotkey_Unchanged()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "ctrl", "shift" }, Key = "d" };

        var validated = config.Validated().Hotkey;
        Assert.Equal("d", validated.Key);
        Assert.Equal(new[] { "ctrl", "shift" }, validated.Modifiers);
    }

    // ─── 修饰键规范化 ──────────────────────────────────────────

    [Fact]
    public void NormalizesModifierAliases_AndDeduplicates()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "Control", "CTRL", "option", "cmd", "Shift" }, Key = "d" };

        Assert.Equal(new[] { "ctrl", "alt", "win", "shift" }, config.Validated().Hotkey.Modifiers);
    }

    /// <summary>全是未知修饰键时，HotkeyService 会忽略它们而退化成裸主键全局热键——必须回落默认热键。</summary>
    [Fact]
    public void FallsBackToDefaultHotkey_WhenAllModifiersUnknown()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "foo" }, Key = "d" };

        var validated = config.Validated().Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, validated.Key);
        Assert.Empty(validated.Modifiers);
    }

    // ─── ConfigLimits 与 Validated() 一致 ──────────────────────

    [Fact]
    public void ConfigLimits_MatchValidatedClamping()
    {
        var low = new AppConfig();
        low.Asr.Threads = -1; low.Asr.IdleUnloadMinutes = -1; low.Asr.PreviewWindowSeconds = -1;
        low.Llm.Temperature = -1; low.Llm.MaxTokens = -1; low.Llm.Timeout = -1; low.UI.Opacity = -1;
        var lo = low.Validated();
        Assert.Equal(ConfigLimits.ThreadsMin, lo.Asr.Threads);
        Assert.Equal(ConfigLimits.IdleUnloadMinutesMin, lo.Asr.IdleUnloadMinutes);
        Assert.Equal(ConfigLimits.PreviewWindowSecondsMin, lo.Asr.PreviewWindowSeconds);
        Assert.Equal(ConfigLimits.TemperatureMin, lo.Llm.Temperature);
        Assert.Equal(ConfigLimits.MaxTokensMin, lo.Llm.MaxTokens);
        Assert.Equal(ConfigLimits.TimeoutSecondsMin, lo.Llm.Timeout);
        Assert.Equal(ConfigLimits.OpacityMin, lo.UI.Opacity);

        var high = new AppConfig();
        high.Asr.Threads = 1_000_000; high.Asr.IdleUnloadMinutes = 1_000_000; high.Asr.PreviewWindowSeconds = 1_000_000;
        high.Llm.Temperature = 1_000; high.Llm.MaxTokens = 1_000_000; high.Llm.Timeout = 1_000_000; high.UI.Opacity = 1_000;
        var hi = high.Validated();
        Assert.Equal(ConfigLimits.ThreadsMax, hi.Asr.Threads);
        Assert.Equal(ConfigLimits.IdleUnloadMinutesMax, hi.Asr.IdleUnloadMinutes);
        Assert.Equal(ConfigLimits.PreviewWindowSecondsMax, hi.Asr.PreviewWindowSeconds);
        Assert.Equal(ConfigLimits.TemperatureMax, hi.Llm.Temperature);
        Assert.Equal(ConfigLimits.MaxTokensMax, hi.Llm.MaxTokens);
        Assert.Equal(ConfigLimits.TimeoutSecondsMax, hi.Llm.Timeout);
        Assert.Equal(ConfigLimits.OpacityMax, hi.UI.Opacity);
    }

    // ─── RW-2：改写配置边界夹逼与双热键冲突兜底 ──────────────────

    [Fact]
    public void RewriteConfig_ClampsBoundsAndResolvesHotkeyConflict()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "ctrl", "shift" }, Key = "d", ModeValue = HotkeyMode.Hold };
        config.Rewrite.Enabled = true;
        config.Rewrite.TriggerValue = RewriteTriggerMode.DedicatedHotkey;
        config.Rewrite.MaxSelectionChars = 50;
        config.Rewrite.Llm.Temperature = double.NaN;
        config.Rewrite.Llm.MaxTokens = 99_999;
        config.Rewrite.Llm.Timeout = 0.5;
        config.Rewrite.Hotkey = new HotkeyConfig { Modifiers = new() { "control", "shift" }, Key = "D", ModeValue = HotkeyMode.Toggle };

        var validated = config.Validated();
        Assert.Equal(ConfigLimits.RewriteMaxSelectionCharsMin, validated.Rewrite.MaxSelectionChars);
        Assert.Equal(0.3, validated.Rewrite.Llm.Temperature, 4);
        Assert.Equal(ConfigLimits.RewriteMaxTokensMax, validated.Rewrite.Llm.MaxTokens);
        Assert.Equal(ConfigLimits.RewriteTimeoutSecondsMin, validated.Rewrite.Llm.Timeout, 4);
        Assert.Equal("space", validated.Rewrite.Hotkey.Key);
        Assert.Equal(new[] { "ctrl", "alt" }, validated.Rewrite.Hotkey.Modifiers);
        Assert.Equal(HotkeyMode.Toggle, validated.Rewrite.Hotkey.ModeValue);
        Assert.Equal(RewriteTriggerMode.DedicatedHotkey, validated.Rewrite.TriggerValue);

        // 若主热键本身就是 Ctrl+Alt+Space，再冲突则退回 shared_hotkey
        var doubleConflict = new AppConfig();
        doubleConflict.Hotkey = new HotkeyConfig { Modifiers = new() { "ctrl", "alt" }, Key = "space" };
        doubleConflict.Rewrite.Enabled = true;
        doubleConflict.Rewrite.TriggerValue = RewriteTriggerMode.DedicatedHotkey;
        doubleConflict.Rewrite.Hotkey = new HotkeyConfig { Modifiers = new() { "control", "option" }, Key = "space" };
        Assert.Equal(RewriteTriggerMode.SharedHotkey, doubleConflict.Validated().Rewrite.TriggerValue);
    }
}
