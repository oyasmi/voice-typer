using System;
using System.IO;
using System.Reflection;
using VoiceTyper.Core;
using Xunit;
using YamlDotNet.Serialization;

namespace VoiceTyper.Tests;

/// <summary>
/// 只测配置模型与序列化的纯逻辑；不接触真实 <c>%APPDATA%</c>（<see cref="ConfigStore"/>/
/// <see cref="ConfigMigrator"/> 的文件路径来自固定的 <c>AppConstants</c>，在开发机上跑测试
/// 时读写真实用户配置目录是不可接受的副作用）。文件系统层面的读写/迁移行为需要在真实
/// Windows 环境下手工验证。
/// </summary>
public class ConfigStoreTests
{
    [Fact]
    public void Clone_IsDeepCopy_MutatingCloneDoesNotAffectOriginal()
    {
        var original = new AppConfig();

        var clone = original.Clone();
        clone.Hotkey.Modifiers.Add("alt");
        clone.Asr.Language = "zh";
        clone.UI.Opacity = 0.5;

        Assert.Empty(original.Hotkey.Modifiers);
        Assert.Equal("auto", original.Asr.Language);
        Assert.Equal(0.85, original.UI.Opacity);
    }

    [Theory]
    [InlineData("zh", "Zh")]
    [InlineData("EN", "En")]
    [InlineData("", "Auto")]
    [InlineData("bogus", "Auto")]
    public void AsrLanguageParse_FallsBackToAutoOnUnknown(string raw, string expected)
    {
        // 不在公开测试签名里出现 internal 枚举 AsrLanguage（否则 CS0051）；用名称字符串比对。
        Assert.Equal(expected, AsrLanguageExtensions.Parse(raw).ToString());
    }

    [Fact]
    public void SerializeYaml_RoundTripsThroughDeserializer()
    {
        var config = new AppConfig();
        config.Asr.LanguageValue = AsrLanguage.Zh;
        config.Asr.Threads = 4;
        config.Asr.IdleUnloadMinutes = 7;
        config.Llm.Enabled = true;
        config.Llm.BaseUrl = "https://example.com/v1";
        config.Hotkey = new HotkeyConfig { Modifiers = new() { "ctrl", "alt" }, Key = "f9" };
        config.UI.Opacity = 0.77;

        // SerializeYaml 是 ConfigStore 的私有静态方法（手写 YAML 拼接，保持字段顺序/格式），
        // 用反射调用以验证它产出的文本能被同一套 Deserializer 正确解析回去。
        var method = typeof(ConfigStore).GetMethod("SerializeYaml", BindingFlags.NonPublic | BindingFlags.Static)!;
        var yaml = (string)method.Invoke(null, new object[] { config })!;

        var deserializer = new DeserializerBuilder().IgnoreUnmatchedProperties().Build();
        var roundTripped = deserializer.Deserialize<AppConfig>(yaml);

        Assert.Equal("zh", roundTripped.Asr.Language);
        Assert.Equal(4, roundTripped.Asr.Threads);
        Assert.Equal(7, roundTripped.Asr.IdleUnloadMinutes);
        Assert.True(roundTripped.Llm.Enabled);
        Assert.Equal("https://example.com/v1", roundTripped.Llm.BaseUrl);
        Assert.Equal(new[] { "ctrl", "alt" }, roundTripped.Hotkey.Modifiers);
        Assert.Equal("f9", roundTripped.Hotkey.Key);
        Assert.Equal(0.77, roundTripped.UI.Opacity, 3);
    }

    [Fact]
    public void BackupBrokenConfig_CopiesOriginal_AndReplacesPreviousBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "voicetyper-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.yaml");
            File.WriteAllText(path, "asr: [broken");
            File.WriteAllText(path + ".broken", "older broken copy");

            var backup = ConfigStore.BackupBrokenConfig(path);

            Assert.Equal(path + ".broken", backup);
            Assert.Equal("asr: [broken", File.ReadAllText(backup!));
            Assert.Equal("asr: [broken", File.ReadAllText(path)); // 原文件保持不动
            Assert.Null(ConfigStore.BackupBrokenConfig(Path.Combine(dir, "missing.yaml")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Deserializer_IgnoresUnknownLegacyServerSection()
    {
        // 老客户端配置带 server 段；新 schema 没有对应字段，IgnoreUnmatchedProperties
        // 必须能容忍它，这是 ConfigMigrator 读取老配置文件时依赖的前提。
        var yaml = "hotkey:\n  modifiers:\n    - \"ctrl\"\n  key: \"f2\"\nui:\n  opacity: 0.6\nserver:\n  host: \"127.0.0.1\"\n";
        var deserializer = new DeserializerBuilder().IgnoreUnmatchedProperties().Build();
        var legacy = deserializer.Deserialize<AppConfig>(yaml);

        Assert.Contains("ctrl", legacy.Hotkey.Modifiers);
        Assert.Equal("f2", legacy.Hotkey.Key);
        Assert.Equal(0.6, legacy.UI.Opacity, 3);
    }

    [Fact]
    public void ConfigMigration_FourStates_PreservesLegacyStreamAndRewritesAtomically()
    {
        var dir = Path.Combine(Path.GetTempPath(), "voicetyper-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.yaml");
            var store = new ConfigStore(dir, path);

            // 状态 1：旧版仅含 rewrite:（含 allow_without_selection 与 stream: false）
            File.WriteAllText(path,
                "rewrite:\n" +
                "  enabled: true\n" +
                "  trigger: dedicated_hotkey\n" +
                "  allow_without_selection: true\n" +
                "  max_selection_chars: 12000\n" +
                "  llm_source: custom\n" +
                "  llm:\n" +
                "    base_url: \"https://legacy.example.com/v1\"\n" +
                "    model: \"gpt-4.1\"\n" +
                "    stream: false\n" +
                "    allow_thinking: true\n");

            var migrated = store.LoadOrCreate(out var backup);
            Assert.Null(backup);
            Assert.True(migrated.Assist.Enabled);
            Assert.Equal(AssistTrigger.DedicatedHotkey, migrated.Assist.TriggerValue);
            Assert.True(migrated.Assist.GenerateWithoutSelection);
            Assert.Equal(12000, migrated.Assist.MaxSelectionChars);
            Assert.Equal(AssistLlmSource.Custom, migrated.Assist.LlmSourceValue);
            Assert.Equal("https://legacy.example.com/v1", migrated.Assist.Llm.BaseUrl);
            Assert.Equal("gpt-4.1", migrated.Assist.Llm.Model);
            Assert.False(migrated.Assist.Llm.Stream); // 保留旧值 false
            Assert.True(migrated.Assist.Llm.AllowThinking);

            var rewrittenYaml = File.ReadAllText(path);
            Assert.Contains("assist:", rewrittenYaml);
            Assert.Contains("generate_without_selection: true", rewrittenYaml);
            Assert.DoesNotContain("\nrewrite:", rewrittenYaml);
            Assert.False(rewrittenYaml.StartsWith("rewrite:", StringComparison.Ordinal));

            // 状态 2：两段并存 → 以 assist: 为准并清理 rewrite:
            File.WriteAllText(path,
                "assist:\n" +
                "  enabled: false\n" +
                "  max_selection_chars: 6000\n" +
                "rewrite:\n" +
                "  enabled: true\n" +
                "  max_selection_chars: 15000\n");
            var both = store.LoadOrCreate(out _);
            Assert.False(both.Assist.Enabled);
            Assert.Equal(6000, both.Assist.MaxSelectionChars);
            Assert.True(both.Assist.Llm.Stream); // 新段未写 stream 时按新默认 true
            Assert.DoesNotContain("rewrite:", File.ReadAllText(path));

            // 状态 3：全新配置无 assist/rewrite → 默认 enabled: true、stream: true
            var fresh = ConfigStore.DeserializeWithMigration("asr:\n  language: zh\n", out var freshRewrite);
            Assert.False(freshRewrite);
            Assert.True(fresh.Assist.Enabled);
            Assert.True(fresh.Assist.Llm.Stream);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SecretStore_MigrateSecretCore_IdempotentAndSafeOnFailure()
    {
        // 1. 正常迁移：新槽缺失、旧槽有值 → 写入新槽并回读一致 → 删旧槽
        string? newSlot = null;
        string? legacySlot = "sk-legacy-123";
        bool deletedLegacy = false;
        var res1 = SecretStore.MigrateSecretCore(
            readNew: () => newSlot is null ? (SecretReadStatus.NotSaved, "") : (SecretReadStatus.Ok, newSlot),
            readLegacy: () => legacySlot is null ? (SecretReadStatus.NotSaved, "") : (SecretReadStatus.Ok, legacySlot),
            writeNew: v => { newSlot = v; return true; },
            deleteLegacy: () => { deletedLegacy = true; legacySlot = null; });
        Assert.Equal((SecretReadStatus.Ok, "sk-legacy-123"), res1);
        Assert.Equal("sk-legacy-123", newSlot);
        Assert.True(deletedLegacy);
        Assert.Null(legacySlot);

        // 2. 写入新槽失败 → 不删旧槽，仍返回旧密钥供本次运行
        bool deletedOnWriteFail = false;
        var res2 = SecretStore.MigrateSecretCore(
            readNew: () => (SecretReadStatus.NotSaved, ""),
            readLegacy: () => (SecretReadStatus.Ok, "sk-keep"),
            writeNew: _ => false,
            deleteLegacy: () => deletedOnWriteFail = true);
        Assert.Equal((SecretReadStatus.Ok, "sk-keep"), res2);
        Assert.False(deletedOnWriteFail);

        // 3. 新槽已有值 → 直接用新槽，不读旧槽
        bool deletedOnExisting = false;
        var res3 = SecretStore.MigrateSecretCore(
            readNew: () => (SecretReadStatus.Ok, "sk-new"),
            readLegacy: () => (SecretReadStatus.Ok, "sk-old"),
            writeNew: _ => true,
            deleteLegacy: () => deletedOnExisting = true);
        Assert.Equal((SecretReadStatus.Ok, "sk-new"), res3);
        Assert.False(deletedOnExisting);

        // 4. 回读不一致 → 不删旧槽，仍返回旧密钥
        bool deletedOnVerifyFail = false;
        int readCount = 0;
        var res4 = SecretStore.MigrateSecretCore(
            readNew: () => ++readCount == 1 ? (SecretReadStatus.NotSaved, "") : (SecretReadStatus.Ok, "sk-wrong"),
            readLegacy: () => (SecretReadStatus.Ok, "sk-keep"),
            writeNew: _ => true,
            deleteLegacy: () => deletedOnVerifyFail = true);
        Assert.Equal((SecretReadStatus.Ok, "sk-keep"), res4);
        Assert.False(deletedOnVerifyFail);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsControlCharsAndNewlinesInStrings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vt-cfg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(dir, Path.Combine(dir, "config.yaml"));
            var cfg = new AppConfig();
            cfg.Llm.Model = "model-\t\"quoted\"\nline2";
            store.Save(cfg);

            var loaded = store.LoadOrCreate(out var broken);
            Assert.Null(broken);
            Assert.Equal("model-\t\"quoted\"\nline2", loaded.Llm.Model);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
