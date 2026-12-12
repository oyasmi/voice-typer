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
        Assert.True(config.Audio.KeepWarm);
        Assert.Equal(HudPlacement.BottomCenter, config.UI.HudPositionValue);
        Assert.Equal("zh", config.UI.InterfaceLanguage);
        Assert.False(config.UI.ReadySound);
        Assert.False(config.Llm.Stream);
    }

    [Fact]
    public void NewFields_RoundTripThroughYaml()
    {
        var config = new AppConfig();
        config.Asr.PreloadOnLaunch = false;
        config.Hotkey.ModeValue = HotkeyMode.Toggle;
        config.Audio.InputDevice = "{0.0.1.00000000}.{abc}";
        config.Audio.KeepWarm = false;
        config.UI.HudPositionValue = HudPlacement.NearCursor;
        config.UI.ReadySound = true;
        config.Llm.Stream = true;

        var back = Parse(Serialize(config));

        Assert.False(back.Asr.PreloadOnLaunch);
        Assert.Equal(HotkeyMode.Toggle, back.Hotkey.ModeValue);
        Assert.Equal("{0.0.1.00000000}.{abc}", back.Audio.InputDevice);
        Assert.False(back.Audio.KeepWarm);
        Assert.Equal(HudPlacement.NearCursor, back.UI.HudPositionValue);
        Assert.True(back.UI.ReadySound);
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
        Assert.True(config.Audio.KeepWarm);
        Assert.Equal(HudPlacement.BottomCenter, config.UI.HudPositionValue);
        Assert.False(config.UI.ReadySound);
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
        Assert.False(defaults.Assist.Enabled);
        Assert.Equal(AssistTrigger.SharedHotkey, defaults.Assist.TriggerValue);
        Assert.False(defaults.Assist.GenerateWithoutSelection);
        Assert.Equal(8000, defaults.Assist.MaxSelectionChars);
        Assert.Equal(AssistLlmSource.ReuseCorrection, defaults.Assist.LlmSourceValue);
        Assert.Equal(0.3, defaults.Assist.Llm.Temperature, 4);
        Assert.Equal(2048, defaults.Assist.Llm.MaxTokens);
        Assert.Equal(20.0, defaults.Assist.Llm.Timeout, 4);
        Assert.True(defaults.Assist.Llm.Stream);
        Assert.False(defaults.Assist.Llm.AllowThinking);

        defaults.Assist.Enabled = true;
        defaults.Assist.TriggerValue = AssistTrigger.DedicatedHotkey;
        defaults.Assist.GenerateWithoutSelection = true;
        defaults.Assist.MaxSelectionChars = 12000;
        defaults.Assist.LlmSourceValue = AssistLlmSource.Custom;
        defaults.Assist.Llm.BaseUrl = "https://rw.example.com/v1";
        defaults.Assist.Llm.Model = "gpt-4.1";
        defaults.Assist.Llm.Stream = true;
        defaults.Assist.Llm.AllowThinking = true;

        var back = Parse(Serialize(defaults));
        Assert.True(back.Assist.Enabled);
        Assert.Equal(AssistTrigger.DedicatedHotkey, back.Assist.TriggerValue);
        Assert.True(back.Assist.GenerateWithoutSelection);
        Assert.Equal(12000, back.Assist.MaxSelectionChars);
        Assert.Equal(AssistLlmSource.Custom, back.Assist.LlmSourceValue);
        Assert.Equal("https://rw.example.com/v1", back.Assist.Llm.BaseUrl);
        Assert.Equal("gpt-4.1", back.Assist.Llm.Model);
        Assert.True(back.Assist.Llm.Stream);
        Assert.True(back.Assist.Llm.AllowThinking);
    }

}
