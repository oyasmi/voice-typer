using System;
using System.Linq;
using VoiceTyper.Core;

namespace VoiceTyper.App;

/// <summary>
/// 配置变更影响的运行时子域集合（与 macOS <c>ConfigChangeScope</c> 同构）：
/// 按细粒度差异驱动原地热更新，仅热键 / 改写触发方式 / 15s 热保持变更需要重建控制器与全局钩子。
/// </summary>
[Flags]
internal enum ConfigChangeScope : uint
{
    None = 0,
    Ui = 1 << 0,
    Audio = 1 << 1,
    Asr = 1 << 2,
    Vocabulary = 1 << 3,
    Llm = 1 << 4,
    Hotkey = 1 << 5,
    Assist = 1 << 6,
}

internal static class ConfigUpdatePolicy
{
    /// <summary>除纯界面设置外，其余任一子域变更都不允许在听写进行中保存。</summary>
    public static bool BlocksDuringDictation(this ConfigChangeScope scope) =>
        (scope & ~ConfigChangeScope.Ui) != ConfigChangeScope.None;

    /// <summary>只有热键或改写专属触发方式改变时才需要重启全局键盘钩子。</summary>
    public static bool RequiresHotkeyRestart(this ConfigChangeScope scope) =>
        (scope & ConfigChangeScope.Hotkey) != ConfigChangeScope.None;

    /// <summary>是否需要更新控制器持有的运行时配置快照。</summary>
    public static bool RequiresControllerHotUpdate(this ConfigChangeScope scope) =>
        (scope & (ConfigChangeScope.Audio | ConfigChangeScope.Asr | ConfigChangeScope.Vocabulary
            | ConfigChangeScope.Llm | ConfigChangeScope.Assist | ConfigChangeScope.Hotkey)) != ConfigChangeScope.None;

    /// <summary>纯函数：比对新旧配置与密钥变化，返回最小影响子域集合。</summary>
    public static ConfigChangeScope Diff(
        AppConfig oldConfig,
        AppConfig newConfig,
        bool llmApiKeyChanged,
        bool assistApiKeyChanged = false)
    {
        var scope = ConfigChangeScope.None;

        if (!UiEquals(oldConfig.UI, newConfig.UI)) scope |= ConfigChangeScope.Ui;
        if (!AudioEquals(oldConfig.Audio, newConfig.Audio)) scope |= ConfigChangeScope.Audio;
        if (!AsrEquals(oldConfig.Asr, newConfig.Asr)) scope |= ConfigChangeScope.Asr;
        if (!oldConfig.Vocabulary.ContentEquals(newConfig.Vocabulary)) scope |= ConfigChangeScope.Vocabulary;
        if (!LlmEquals(oldConfig.Llm, newConfig.Llm) || (newConfig.Llm.Enabled && llmApiKeyChanged))
        {
            scope |= ConfigChangeScope.Llm;
        }

        bool assistHotkeyChanged = oldConfig.Assist.Enabled != newConfig.Assist.Enabled
            || oldConfig.Assist.TriggerValue != newConfig.Assist.TriggerValue
            || (newConfig.Assist.TriggerValue == AssistTrigger.DedicatedHotkey
                && !HotkeyEquals(oldConfig.Assist.Hotkey, newConfig.Assist.Hotkey));
        if (!HotkeyEquals(oldConfig.Hotkey, newConfig.Hotkey) || assistHotkeyChanged)
        {
            scope |= ConfigChangeScope.Hotkey;
        }

        bool assistSharedProviderChanged = newConfig.Assist.Enabled
            && newConfig.Assist.LlmSourceValue != AssistLlmSource.Custom
            && (!string.Equals(oldConfig.Llm.BaseUrl, newConfig.Llm.BaseUrl, StringComparison.Ordinal)
                || !string.Equals(oldConfig.Llm.Model, newConfig.Llm.Model, StringComparison.Ordinal)
                || llmApiKeyChanged);
        bool assistOwnKeyChanged = newConfig.Assist.Enabled
            && newConfig.Assist.LlmSourceValue == AssistLlmSource.Custom
            && assistApiKeyChanged;
        if (!oldConfig.Assist.ValueEquals(newConfig.Assist) || assistSharedProviderChanged || assistOwnKeyChanged)
        {
            scope |= ConfigChangeScope.Assist;
        }

        return scope;
    }

    internal static bool UiEquals(UIConfig a, UIConfig b) =>
        a.Opacity.Equals(b.Opacity)
        && string.Equals(a.HudPosition, b.HudPosition, StringComparison.Ordinal)
        && string.Equals(a.InterfaceLanguage, b.InterfaceLanguage, StringComparison.Ordinal)
        && a.ReadySound == b.ReadySound;

    internal static bool AudioEquals(AudioConfig a, AudioConfig b) =>
        string.Equals(a.InputDevice, b.InputDevice, StringComparison.Ordinal)
        && a.KeepWarm == b.KeepWarm;

    internal static bool AsrEquals(AsrConfig a, AsrConfig b) =>
        string.Equals(a.Language, b.Language, StringComparison.Ordinal)
        && a.Threads == b.Threads
        && string.Equals(a.ModelDir, b.ModelDir, StringComparison.Ordinal)
        && a.PreviewWindowSeconds == b.PreviewWindowSeconds
        && a.IdleUnloadMinutes == b.IdleUnloadMinutes
        && a.PreloadOnLaunch == b.PreloadOnLaunch;

    internal static bool LlmEquals(LlmConfig a, LlmConfig b) =>
        a.Enabled == b.Enabled
        && string.Equals(a.BaseUrl, b.BaseUrl, StringComparison.Ordinal)
        && string.Equals(a.Model, b.Model, StringComparison.Ordinal)
        && a.Temperature.Equals(b.Temperature)
        && a.MaxTokens == b.MaxTokens
        && a.Timeout.Equals(b.Timeout)
        && a.Stream == b.Stream
        && a.TraceLog == b.TraceLog
        && string.Equals(a.TraceLogPath, b.TraceLogPath, StringComparison.Ordinal);

    internal static bool HotkeyEquals(HotkeyConfig a, HotkeyConfig b) =>
        string.Equals(a.Key, b.Key, StringComparison.Ordinal)
        && a.Modifiers.SequenceEqual(b.Modifiers)
        && a.ModeValue == b.ModeValue;
}
