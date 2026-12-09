using System;
using System.Globalization;
using System.IO;
using System.Linq;
using VoiceTyper.Support;
using YamlDotNet.Serialization;

namespace VoiceTyper.Core;

internal sealed class ConfigStore
{
    private static readonly IDeserializer _deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .WithTypeConverter(new VocabularyEntryYamlConverter())
        .Build();

    /// <summary>与 <see cref="LoadOrCreate"/> 同一套反序列化规则（含词条的容错读取），供测试复用。</summary>
    internal static IDeserializer Deserializer => _deserializer;

    public string ConfigDirectory => AppConstants.ConfigDirectory;
    public string ConfigPath => AppConstants.ConfigFilePath;

    /// <summary>
    /// 不存在时：若能从老客户端（voice_typer）迁移热键/透明度则据此生成，否则写入默认配置。
    /// 存在时按现状解析。
    /// </summary>
    /// <param name="brokenBackupPath">配置文件无法解析、已回落默认值时，原文件另存的路径；否则为 null。
    /// 回落后的下一次保存会覆盖原文件，调用方应据此告知用户。</param>
    public AppConfig LoadOrCreate(out string? brokenBackupPath)
    {
        brokenBackupPath = null;
        Directory.CreateDirectory(ConfigDirectory);

        if (!File.Exists(ConfigPath))
        {
            var migrated = (ConfigMigrator.MigrateFromLegacyClientConfig() ?? new AppConfig()).Validated();
            WriteAtomically(ConfigPath, SerializeYaml(migrated));
            return migrated;
        }

        var content = File.ReadAllText(ConfigPath);
        try
        {
            var cfg = _deserializer.Deserialize<AppConfig>(content) ?? new AppConfig();
            cfg.Asr ??= new AsrConfig();
            cfg.Llm ??= new LlmConfig();
            cfg.Rewrite ??= new RewriteConfig();
            cfg.Hotkey ??= new HotkeyConfig();
            cfg.Audio ??= new AudioConfig();
            cfg.UI ??= new UIConfig();
            cfg.Vocabulary ??= new VocabularyConfig();
            return cfg.Validated();
        }
        catch (Exception ex)
        {
            AppLog.Error("config", "配置解析失败，回落为默认值", ex);
            brokenBackupPath = BackupBrokenConfig(ConfigPath);
            return new AppConfig();
        }
    }

    /// <summary>把无法解析的配置文件另存为 <c>&lt;原名&gt;.broken</c>（覆盖上一份），原文件保持不动。
    /// 返回备份路径；另存失败时返回 null。</summary>
    internal static string? BackupBrokenConfig(string path)
    {
        var backup = path + ".broken";
        try
        {
            File.Copy(path, backup, overwrite: true);
            return backup;
        }
        catch (Exception ex)
        {
            AppLog.Error("config", "另存无法解析的配置文件失败", ex);
            return null;
        }
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(ConfigDirectory);
        WriteAtomically(ConfigPath, SerializeYaml(config.Validated()));
    }

    private static void WriteAtomically(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new System.Text.UTF8Encoding(false));

        if (File.Exists(path))
        {
            File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, path);
        }
    }

    private static string SerializeYaml(AppConfig config)
    {
        var modifiersBlock = config.Hotkey.Modifiers.Count == 0
            ? "  modifiers: []"
            : "  modifiers:\n" + string.Join("\n", config.Hotkey.Modifiers.Select(m => $"    - {YamlString(m)}"));
        var entriesBlock = config.Vocabulary.Entries.Count == 0
            ? "  entries: []"
            : "  entries:\n" + string.Join("\n", config.Vocabulary.Entries.Select(e =>
                $"    - term: {YamlString(e.Term)}\n      aliases: [{string.Join(", ", e.Aliases.Select(YamlString))}]"));

        var rewrite = config.Rewrite ?? new RewriteConfig();
        var rewriteHotkey = rewrite.Hotkey ?? RewriteConfig.CreateDefaultHotkey();
        var rewriteLlm = rewrite.Llm ?? new RewriteLlmConfig();
        var rewriteModifiersBlock = rewriteHotkey.Modifiers.Count == 0
            ? "    modifiers: []"
            : "    modifiers:\n" + string.Join("\n", rewriteHotkey.Modifiers.Select(m => $"      - {YamlString(m)}"));

        return string.Join("\n",
            "asr:",
            $"  language: {YamlString(config.Asr.Language)}",
            $"  threads: {config.Asr.Threads}",
            $"  model_dir: {YamlString(config.Asr.ModelDir)}",
            $"  preview_window: {config.Asr.PreviewWindowSeconds}",
            $"  idle_unload_minutes: {config.Asr.IdleUnloadMinutes}",
            $"  preload_on_launch: {YamlBool(config.Asr.PreloadOnLaunch)}",
            "llm:",
            $"  enabled: {YamlBool(config.Llm.Enabled)}",
            $"  base_url: {YamlString(config.Llm.BaseUrl)}",
            $"  model: {YamlString(config.Llm.Model)}",
            $"  temperature: {YamlNumber(config.Llm.Temperature)}",
            $"  max_tokens: {config.Llm.MaxTokens}",
            $"  timeout: {YamlNumber(config.Llm.Timeout)}",
            $"  stream: {YamlBool(config.Llm.Stream)}",
            $"  trace_log: {YamlBool(config.Llm.TraceLog)}",
            $"  trace_log_path: {YamlString(config.Llm.TraceLogPath)}",
            "rewrite:",
            $"  enabled: {YamlBool(rewrite.Enabled)}",
            $"  trigger: {YamlString(rewrite.Trigger)}",
            $"  allow_without_selection: {YamlBool(rewrite.AllowWithoutSelection)}",
            $"  max_selection_chars: {rewrite.MaxSelectionChars}",
            "  hotkey:",
            rewriteModifiersBlock,
            $"    key: {YamlString(rewriteHotkey.Key)}",
            $"    mode: {YamlString(rewriteHotkey.Mode)}",
            $"  llm_source: {YamlString(rewrite.LlmSource)}",
            "  llm:",
            $"    base_url: {YamlString(rewriteLlm.BaseUrl)}",
            $"    model: {YamlString(rewriteLlm.Model)}",
            $"    temperature: {YamlNumber(rewriteLlm.Temperature)}",
            $"    max_tokens: {rewriteLlm.MaxTokens}",
            $"    timeout: {YamlNumber(rewriteLlm.Timeout)}",
            $"    stream: {YamlBool(rewriteLlm.Stream)}",
            $"    allow_thinking: {YamlBool(rewriteLlm.AllowThinking)}",
            "hotkey:",
            modifiersBlock,
            $"  key: {YamlString(config.Hotkey.Key)}",
            $"  mode: {YamlString(config.Hotkey.Mode)}",
            "audio:",
            $"  input_device: {YamlString(config.Audio.InputDevice)}",
            "ui:",
            $"  opacity: {YamlNumber(config.UI.Opacity)}",
            $"  hud_position: {YamlString(config.UI.HudPosition)}",
            $"  interface_language: {YamlString(config.UI.InterfaceLanguage)}",
            "vocabulary:",
            $"  bias: {YamlString(config.Vocabulary.Bias)}",
            entriesBlock,
            ""
        );
    }

    private static string YamlString(string value)
    {
        var escaped = (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"\"{escaped}\"";
    }

    private static string YamlBool(bool value) => value ? "true" : "false";

    private static string YamlNumber(double value)
    {
        if (Math.Abs(value - Math.Round(value)) < 1e-7)
        {
            return ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        }
        return value.ToString("G", CultureInfo.InvariantCulture);
    }
}
