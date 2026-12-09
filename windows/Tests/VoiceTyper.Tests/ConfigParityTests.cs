using System.Reflection;
using VoiceTyper.Core;
using VoiceTyper.Services;
using Xunit;
using YamlDotNet.Serialization;

namespace VoiceTyper.Tests;

/// <summary>3.5 对齐 macOS 新增的配置项：<c>asr.preload_on_launch</c>、<c>hotkey.mode</c>、
/// <c>audio.input_device</c>、<c>ui.hud_position</c>，以及单独修饰键热键。</summary>
public class ConfigParityTests
{
    private static string Serialize(AppConfig config)
    {
        var method = typeof(ConfigStore).GetMethod("SerializeYaml", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (string)method.Invoke(null, new object[] { config })!;
    }

    private static AppConfig Parse(string yaml) =>
        new DeserializerBuilder().IgnoreUnmatchedProperties().Build().Deserialize<AppConfig>(yaml).Validated();

    [Fact]
    public void Defaults_MatchMacOS()
    {
        var config = new AppConfig();
        Assert.True(config.Asr.PreloadOnLaunch);
        Assert.Equal(0, config.Asr.IdleUnloadMinutes);
        Assert.Equal(HotkeyMode.Hold, config.Hotkey.ModeValue);
        Assert.Equal("auto", config.Audio.InputDevice);
        Assert.Equal(HudPlacement.BottomCenter, config.UI.HudPositionValue);
        Assert.Equal("zh", config.UI.InterfaceLanguage);
        Assert.False(config.Llm.Stream);
    }

    [Fact]
    public void NewFields_RoundTripThroughYaml()
    {
        var config = new AppConfig();
        config.Asr.PreloadOnLaunch = false;
        config.Hotkey.ModeValue = HotkeyMode.Toggle;
        config.Audio.InputDevice = "{0.0.1.00000000}.{abc}";
        config.UI.HudPositionValue = HudPlacement.NearCursor;
        config.Llm.Stream = true;

        var back = Parse(Serialize(config));

        Assert.False(back.Asr.PreloadOnLaunch);
        Assert.Equal(HotkeyMode.Toggle, back.Hotkey.ModeValue);
        Assert.Equal("{0.0.1.00000000}.{abc}", back.Audio.InputDevice);
        Assert.Equal(HudPlacement.NearCursor, back.UI.HudPositionValue);
        Assert.True(back.Llm.Stream);
    }

    /// <summary>此前序列化根本没写 <c>interface_language</c>：用户在设置里切到英文，保存后重启又变回中文。</summary>
    [Fact]
    public void InterfaceLanguage_SurvivesSaveAndLoad()
    {
        var config = new AppConfig();
        config.UI.InterfaceLanguageValue = VoiceTyper.Support.AppLanguage.En;
        Assert.Equal("en", Parse(Serialize(config)).UI.InterfaceLanguage);
    }

    [Fact]
    public void OlderConfigWithoutNewFields_GetsDefaults()
    {
        var yaml = "asr:\n  language: \"zh\"\nhotkey:\n  modifiers:\n    - \"ctrl\"\n  key: \"f2\"\nui:\n  opacity: 0.6\n";
        var config = Parse(yaml);
        Assert.True(config.Asr.PreloadOnLaunch);
        Assert.Equal(HotkeyMode.Hold, config.Hotkey.ModeValue);
        Assert.Equal("auto", config.Audio.InputDevice);
        Assert.Equal(HudPlacement.BottomCenter, config.UI.HudPositionValue);
    }

    [Theory]
    [InlineData("hold", "Hold")]
    [InlineData("toggle", "Toggle")]
    [InlineData("garbage", "Hold")]
    [InlineData(null, "Hold")]
    public void HotkeyMode_ParsesLeniently(string? raw, string expected)
    {
        // 不在公开测试签名里出现 internal 枚举（否则 CS0051）；用名称字符串比对。
        Assert.Equal(expected, HotkeyModeExtensions.Parse(raw).ToString());
    }

    [Fact]
    public void HudPosition_UnknownFallsBackToBottomCenter()
    {
        var config = new AppConfig();
        config.UI.HudPosition = "sideways";
        Assert.Equal("bottom_center", config.Validated().UI.HudPosition);
        config.UI.HudPosition = "hidden";
        Assert.Equal("hidden", config.Validated().UI.HudPosition);
    }

    [Fact]
    public void InvalidKey_FallsBackToDefaultKey_ButKeepsMode()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "ctrl" }, Key = "nonsense", ModeValue = HotkeyMode.Toggle };
        var validated = config.Validated().Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, validated.Key);
        Assert.Equal(HotkeyMode.Toggle, validated.ModeValue); // 模式是独立的用户选择，不被非法键名连坐
    }

    [Fact]
    public void ModifierOnlyKey_IsValidWithoutModifiers_AndIgnoresStrayOnes()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "ctrl", "shift" }, Key = "Right_Ctrl" };
        var validated = config.Validated().Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, validated.Key);
        Assert.Empty(validated.Modifiers);
        Assert.True(validated.IsModifierOnly);
        Assert.Equal("右 Ctrl", validated.DisplayString);
    }

    [Fact]
    public void ModifierOnlyKey_SurvivesYamlRoundTrip()
    {
        var config = new AppConfig();
        config.Hotkey = new HotkeyConfig { Modifiers = new(), Key = ModifierHotkeys.RightCtrl, ModeValue = HotkeyMode.Toggle };
        var back = Parse(Serialize(config)).Hotkey;
        Assert.Equal(ModifierHotkeys.RightCtrl, back.Key);
        Assert.Empty(back.Modifiers);
        Assert.Equal(HotkeyMode.Toggle, back.ModeValue);
    }

    [Fact]
    public void RewriteSection_DefaultsAndRoundTripsThroughYaml()
    {
        var defaults = new AppConfig();
        Assert.False(defaults.Rewrite.Enabled);
        Assert.Equal(RewriteTriggerMode.SharedHotkey, defaults.Rewrite.TriggerValue);
        Assert.False(defaults.Rewrite.AllowWithoutSelection);
        Assert.Equal(8000, defaults.Rewrite.MaxSelectionChars);
        Assert.Equal(RewriteLlmSource.ReuseCorrection, defaults.Rewrite.LlmSourceValue);
        Assert.Equal(0.3, defaults.Rewrite.Llm.Temperature, 4);
        Assert.Equal(2048, defaults.Rewrite.Llm.MaxTokens);
        Assert.Equal(20.0, defaults.Rewrite.Llm.Timeout, 4);
        Assert.False(defaults.Rewrite.Llm.Stream);
        Assert.False(defaults.Rewrite.Llm.AllowThinking);

        defaults.Rewrite.Enabled = true;
        defaults.Rewrite.TriggerValue = RewriteTriggerMode.DedicatedHotkey;
        defaults.Rewrite.AllowWithoutSelection = true;
        defaults.Rewrite.MaxSelectionChars = 12000;
        defaults.Rewrite.LlmSourceValue = RewriteLlmSource.Custom;
        defaults.Rewrite.Llm.BaseUrl = "https://rw.example.com/v1";
        defaults.Rewrite.Llm.Model = "gpt-4.1";
        defaults.Rewrite.Llm.Stream = true;
        defaults.Rewrite.Llm.AllowThinking = true;

        var back = Parse(Serialize(defaults));
        Assert.True(back.Rewrite.Enabled);
        Assert.Equal(RewriteTriggerMode.DedicatedHotkey, back.Rewrite.TriggerValue);
        Assert.True(back.Rewrite.AllowWithoutSelection);
        Assert.Equal(12000, back.Rewrite.MaxSelectionChars);
        Assert.Equal(RewriteLlmSource.Custom, back.Rewrite.LlmSourceValue);
        Assert.Equal("https://rw.example.com/v1", back.Rewrite.Llm.BaseUrl);
        Assert.Equal("gpt-4.1", back.Rewrite.Llm.Model);
        Assert.True(back.Rewrite.Llm.Stream);
        Assert.True(back.Rewrite.Llm.AllowThinking);
    }

}
