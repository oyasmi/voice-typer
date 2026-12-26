using System;
using System.Globalization;
using System.IO;
using System.Linq;
using VoiceTyper.Support;
using YamlDotNet.Serialization;

namespace VoiceTyper.Core;

internal sealed class ConfigStore
{
    /// <summary>
    /// 反序列化中间 DTO：使用可空 <c>Assist</c> 与 <c>Rewrite</c> 精确区分四态：
    /// ① 仅 <c>assist:</c>；② 仅 <c>rewrite:</c>（向前迁移并标记回写）；
    /// ③ 两段共存（以 <c>assist:</c> 为准、标记回写清理旧段）；④ 两者均无（使用新默认值，含 <c>stream: true</c>）。
    /// </summary>
    private sealed class ConfigDocument
    {
        [YamlMember(Alias = "asr")]
        public AsrConfig? Asr { get; set; }

        [YamlMember(Alias = "llm")]
        public LlmConfig? Llm { get; set; }

        [YamlMember(Alias = "assist")]
        public AssistConfig? Assist { get; set; }

        [YamlMember(Alias = "rewrite")]
        public LegacyRewriteConfig? Rewrite { get; set; }

        [YamlMember(Alias = "hotkey")]
        public HotkeyConfig? Hotkey { get; set; }

        [YamlMember(Alias = "audio")]
        public AudioConfig? Audio { get; set; }

        [YamlMember(Alias = "ui")]
        public UIConfig? UI { get; set; }

        [YamlMember(Alias = "vocabulary")]
        public VocabularyConfig? Vocabulary { get; set; }
    }

    private static readonly IDeserializer _deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .WithTypeConverter(new VocabularyEntryYamlConverter())
        .Build();

    /// <summary>与 <see cref="LoadOrCreate"/> 同一套反序列化规则（含词条的容错读取），供测试复用。</summary>
    internal static IDeserializer Deserializer => _deserializer;

    private readonly string _configDirectory;
    private readonly string _configPath;
    private readonly AppLanguage _defaultInterfaceLanguage;

    public ConfigStore(AppLanguage defaultInterfaceLanguage = AppLanguage.Zh)
        : this(AppConstants.ConfigDirectory, AppConstants.ConfigFilePath, defaultInterfaceLanguage) { }

    /// <summary>仅供单元测试指定临时目录，跳过真实 <c>%APPDATA%\VoiceTyper</c>。</summary>
    internal ConfigStore(string configDirectory, string configPath, AppLanguage defaultInterfaceLanguage = AppLanguage.Zh)
    {
        _configDirectory = configDirectory;
        _configPath = configPath;
        _defaultInterfaceLanguage = defaultInterfaceLanguage;
    }

    public string ConfigDirectory => _configDirectory;
    public string ConfigPath => _configPath;

    /// <summary>
    /// 四态反序列化：存在 <c>assist:</c> 时以它为准；仅存在旧 <c>rewrite:</c> 时迁移为
    /// <see cref="AssistConfig"/>（保留原 <c>stream</c> 值）并置 <paramref name="needsMigrationRewrite"/> 为 true；
    /// 两者并存时忽略 <c>rewrite:</c> 并标记回写以清理旧段。
    /// </summary>
    internal static AppConfig DeserializeWithMigration(string content, out bool needsMigrationRewrite)
    {
        needsMigrationRewrite = false;
        var doc = _deserializer.Deserialize<ConfigDocument>(content);
        if (doc is null)
        {
            return new AppConfig().Validated();
        }

        AssistConfig assist;
        if (doc.Assist is not null)
        {
            assist = doc.Assist;
            if (doc.Rewrite is not null)
            {
                needsMigrationRewrite = true;
            }
        }
        else if (doc.Rewrite is not null)
        {
            assist = doc.Rewrite.ToAssistConfig();
            needsMigrationRewrite = true;
        }
        else
        {
            assist = new AssistConfig();
        }

        var cfg = new AppConfig
        {
            Asr = doc.Asr ?? new AsrConfig(),
            Llm = doc.Llm ?? new LlmConfig(),
            Assist = assist,
            Hotkey = doc.Hotkey ?? new HotkeyConfig(),
            Audio = doc.Audio ?? new AudioConfig(),
            UI = doc.UI ?? new UIConfig(),
            Vocabulary = doc.Vocabulary ?? new VocabularyConfig(),
        };
        return cfg.Validated();
    }

    /// <summary>
    /// 不存在时：若能从老客户端（voice_typer）迁移热键/透明度则据此生成，否则写入默认配置。
    /// 存在时按四态迁移规则解析；需要回写时就地原子写回一次，写回失败仅记 warning 不阻断启动。
    /// </summary>
    public AppConfig LoadOrCreate(out string? brokenBackupPath)
    {
        brokenBackupPath = null;
        Directory.CreateDirectory(ConfigDirectory);

        if (!File.Exists(ConfigPath))
        {
            var initial = ConfigMigrator.MigrateFromLegacyClientConfig();
            if (initial is null)
            {
                initial = new AppConfig();
                initial.UI.InterfaceLanguageValue = _defaultInterfaceLanguage;
            }
            var migrated = initial.Validated();
            WriteAtomically(ConfigPath, SerializeYaml(migrated));
            return migrated;
        }

        try
        {
            var content = File.ReadAllText(ConfigPath);
            var validated = DeserializeWithMigration(content, out var needsMigrationRewrite);
            if (needsMigrationRewrite)
            {
                try
                {
                    WriteAtomically(ConfigPath, SerializeYaml(validated));
                    AppLog.Info("config", "已将旧 rewrite: 配置段迁移并写回为 assist:");
                }
                catch (Exception writeEx)
                {
                    AppLog.Warn("config", $"迁移后的 config.yaml 回写失败，本次继续使用内存迁移值: {writeEx.Message}");
                }
            }
            return validated;
        }
        catch (Exception ex)
        {
            // YamlException 可能携带配置原文片段（含私有地址或自定义词汇），仅记录异常类型。
            AppLog.Error("config", $"配置解析失败（{ex.GetType().Name}），回落为默认值");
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

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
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
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 清理失败忽略 */ }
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

        var assist = config.Assist ?? new AssistConfig();
        var assistHotkey = assist.Hotkey ?? AssistConfig.CreateDefaultHotkey();
        var assistLlm = assist.Llm ?? new AssistLlmConfig();
        var assistModifiersBlock = assistHotkey.Modifiers.Count == 0
            ? "    modifiers: []"
            : "    modifiers:\n" + string.Join("\n", assistHotkey.Modifiers.Select(m => $"      - {YamlString(m)}"));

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
            "assist:",
            $"  enabled: {YamlBool(assist.Enabled)}",
            $"  trigger: {YamlString(assist.Trigger)}",
            $"  generate_without_selection: {YamlBool(assist.GenerateWithoutSelection)}",
            $"  max_selection_chars: {assist.MaxSelectionChars}",
            "  hotkey:",
            assistModifiersBlock,
            $"    key: {YamlString(assistHotkey.Key)}",
            $"    mode: {YamlString(assistHotkey.Mode)}",
            $"  llm_source: {YamlString(assist.LlmSource)}",
            "  llm:",
            $"    base_url: {YamlString(assistLlm.BaseUrl)}",
            $"    model: {YamlString(assistLlm.Model)}",
            $"    temperature: {YamlNumber(assistLlm.Temperature)}",
            $"    max_tokens: {assistLlm.MaxTokens}",
            $"    timeout: {YamlNumber(assistLlm.Timeout)}",
            $"    stream: {YamlBool(assistLlm.Stream)}",
            $"    allow_thinking: {YamlBool(assistLlm.AllowThinking)}",
            "hotkey:",
            modifiersBlock,
            $"  key: {YamlString(config.Hotkey.Key)}",
            $"  mode: {YamlString(config.Hotkey.Mode)}",
            "audio:",
            $"  input_device: {YamlString(config.Audio.InputDevice)}",
            $"  keep_warm: {YamlBool(config.Audio.KeepWarm)}",
            "ui:",
            $"  opacity: {YamlNumber(config.UI.Opacity)}",
            $"  hud_position: {YamlString(config.UI.HudPosition)}",
            $"  interface_language: {YamlString(config.UI.InterfaceLanguage)}",
            $"  ready_sound: {YamlBool(config.UI.ReadySound)}",
            "vocabulary:",
            $"  bias: {YamlString(config.Vocabulary.Bias)}",
            entriesBlock,
            ""
        );
    }

    private static string YamlString(string value)
    {
        var raw = value ?? "";
        var sb = new System.Text.StringBuilder(raw.Length + 2);
        sb.Append('"');
        foreach (var ch in raw)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (ch < 0x20 || ch == 0x7F || ch == 0x85 || ch == '\u2028' || ch == '\u2029')
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string YamlBool(bool value) => value ? "true" : "false";

    private static string YamlNumber(double value) => value.ToString("G", CultureInfo.InvariantCulture);
}
