using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 中英双语的覆盖率与文案质量闸门（与 macOS <c>LocalizationTests</c> 同构）。
///
/// 1. 扫描全部源码里的 <c>L10n.T(...)</c> / <c>L10n.F(...)</c> / <c>L10n.P(...)</c>，
///    要求每条都能在对应英文表里查到、无冗余旧键且占位符集合一致；
/// 2. 守住英文表的标点、拼写与核心术语一致性（禁止全角标点、ASCII <c>...</c>、<c>cancelled</c>、<c>deep thinking</c>、<c>HUD</c> 等）；
/// 3. 扫描 <c>UI/</c> 目录，防止新增未包裹 <c>L10n</c> 的裸中文界面文案。
/// 其中几项会临时切换进程级的界面语言，必须与断言中文文案的其他测试错开，所以关闭并行。
/// </summary>
[CollectionDefinition("UI language", DisableParallelization = true)]
public class UiLanguageCollection { }

[Collection("UI language")]
public class LocalizationTests
{
    /// <summary>从测试输出目录向上找到 windows/ 源码根（含 Support/Localization）。</summary>
    private static string? FindSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Support", "Localization"))
                && File.Exists(Path.Combine(dir.FullName, "VoiceTyper.csproj")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static readonly Regex CallPattern = new(@"\bL10n\.[TF]\(\s*""((?:[^""\\]|\\.)*)""");
    private static readonly Regex PluralCallPattern = new(@"\bL10n\.P\(\s*""((?:[^""\\]|\\.)*)""");

    private static HashSet<string> CollectKeysFromSources(string root, Regex pattern)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            // 构建中间产物与测试自身不参与扫描；文案表本身就是被检查的对象。
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (relative.StartsWith("bin/") || relative.StartsWith("obj/")
                || relative.Contains("/bin/") || relative.Contains("/obj/")
                || relative.StartsWith("Tests/")
                || relative.EndsWith("Strings.en.cs", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match match in pattern.Matches(File.ReadAllText(path)))
            {
                keys.Add(Unescape(match.Groups[1].Value));
            }
        }
        return keys;
    }

    /// <summary>把源码字面量里的转义还原成运行期真正的字符串。</summary>
    private static string Unescape(string literal) => literal
        .Replace("\\n", "\n")
        .Replace("\\t", "\t")
        .Replace("\\\"", "\"")
        .Replace("\\\\", "\\");

    /// <summary>提取格式占位符并排序：允许英文按自然语序重排 <c>{0}</c>/<c>{1}</c>，同时强制占位符集合严格一致。</summary>
    private static List<string> NormalizedPlaceholders(string text) =>
        Regex.Matches(text, @"\{\d+(?::[^}]*)?\}")
            .Select(m => m.Value)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToList();

    [Fact]
    public void EveryLocalizedKeyHasEnglishTranslation()
    {
        var root = FindSourceRoot();
        if (root is null) return; // 源码树不可达（例如只拿到编译产物）时跳过，不误报失败。

        var keys = CollectKeysFromSources(root, CallPattern);
        Assert.True(keys.Count > 100, "没有扫描到足够的文案调用，正则或路径可能失效");

        var missing = keys.Where(k => !L10n.Table.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "以下文案缺少英文翻译：\n" + string.Join("\n", missing));
    }

    [Fact]
    public void EveryPluralLocalizedKeyHasEnglishTranslation()
    {
        var root = FindSourceRoot();
        if (root is null) return;

        var keys = CollectKeysFromSources(root, PluralCallPattern);
        Assert.NotEmpty(keys);

        var missing = keys.Where(k => !L10n.PluralTable.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "以下单复数文案缺少英文翻译：\n" + string.Join("\n", missing));

        var stale = L10n.PluralTable.Keys.Where(k => !keys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0, "英文单复数表里有源码已不再使用的条目：\n" + string.Join("\n", stale));
    }

    [Fact]
    public void EnglishTableHasNoStaleEntries()
    {
        var root = FindSourceRoot();
        if (root is null) return;

        var keys = CollectKeysFromSources(root, CallPattern);
        var stale = L10n.Table.Keys.Where(k => !keys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0, "英文表里有源码已不再使用的条目：\n" + string.Join("\n", stale));
    }

    [Fact]
    public void PlaceholdersMatchBetweenLanguages()
    {
        foreach (var (zh, en) in L10n.Table)
        {
            Assert.Equal(NormalizedPlaceholders(zh), NormalizedPlaceholders(en));
        }
        foreach (var (zh, pair) in L10n.PluralTable)
        {
            var expected = NormalizedPlaceholders(zh);
            Assert.Equal(expected, NormalizedPlaceholders(pair.Singular));
            Assert.Equal(expected, NormalizedPlaceholders(pair.Plural));
        }
    }

    [Fact]
    public void EnglishCopyStyleAndTerminologyLint()
    {
        const string fullWidthPunct = "（）「」：、，。！？【】《》";
        var forbidden = new (string Label, Regex Pattern)[]
        {
            ("ASCII 省略号 '...'", new Regex(@"\.\.\.")),
            ("英式拼写 'cancelled'", new Regex(@"\bcancelled\b", RegexOptions.IgnoreCase)),
            ("直译词 'deep thinking'", new Regex(@"deep thinking", RegexOptions.IgnoreCase)),
            ("旧术语 'raw recognition'", new Regex(@"raw recognition", RegexOptions.IgnoreCase)),
            ("旧术语 'AI correction'", new Regex(@"\bAI correction\b", RegexOptions.IgnoreCase)),
            ("旧术语 'Text correction'", new Regex(@"\bText correction\b", RegexOptions.IgnoreCase)),
            ("按钮名不一致 'Save and Apply'", new Regex(@"Save and Apply")),
            ("内部术语 'HUD'", new Regex(@"\bHUD\b")),
        };

        var allEntries = new List<(string Key, string En)>(L10n.Table.Count + L10n.PluralTable.Count * 2);
        foreach (var (k, v) in L10n.Table) allEntries.Add((k, v));
        foreach (var (k, pair) in L10n.PluralTable)
        {
            allEntries.Add((k + " [singular]", pair.Singular));
            allEntries.Add((k + " [plural]", pair.Plural));
        }

        var violations = new List<string>();
        foreach (var (key, en) in allEntries)
        {
            if (en.IndexOfAny(fullWidthPunct.ToCharArray()) >= 0)
            {
                violations.Add($"含全角标点: {key} -> {en}");
            }
            if (en.Contains('"'))
            {
                violations.Add($"含直引号 '\"'（请改用弯引号 “”）: {key} -> {en}");
            }
            foreach (var (label, regex) in forbidden)
            {
                if (regex.IsMatch(en))
                {
                    violations.Add($"命中禁用写法 [{label}]: {key} -> {en}");
                }
            }
        }

        Assert.True(violations.Count == 0, "英文文案规范检查未通过：\n" + string.Join("\n", violations));
    }

    [Fact]
    public void UiSourcesHaveNoUnlocalizedChinese()
    {
        var root = FindSourceRoot();
        if (root is null) return;

        var uiDir = Path.Combine(root, "UI");
        if (!Directory.Exists(uiDir)) return;

        var cjk = new Regex(@"[\u4e00-\u9fff]");
        var l10nPrefix = new Regex(@"\bL10n\.[TFP]\(\s*$");
        var allowedLiterals = new HashSet<string>(StringComparer.Ordinal) { "中文" };
        var violations = new List<string>();

        foreach (var path in Directory.EnumerateFiles(uiDir, "*.cs", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(path);
            for (var idx = 0; idx < lines.Length; idx++)
            {
                var line = lines[idx];
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal)
                    || trimmed.StartsWith("/*", StringComparison.Ordinal)
                    || trimmed.StartsWith("*", StringComparison.Ordinal))
                {
                    continue;
                }
                if (line.Contains("AppLog.", StringComparison.Ordinal)
                    || line.Contains("Console.", StringComparison.Ordinal)
                    || line.Contains("Debug.Write", StringComparison.Ordinal))
                {
                    continue;
                }

                var inStr = false;
                var escaped = false;
                var start = -1;
                for (var i = 0; i < line.Length; i++)
                {
                    var ch = line[i];
                    if (!inStr)
                    {
                        if (ch == '/' && i + 1 < line.Length && line[i + 1] == '/') break;
                        if (ch == '"')
                        {
                            inStr = true;
                            start = i;
                        }
                    }
                    else if (escaped)
                    {
                        escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        escaped = true;
                    }
                    else if (ch == '"')
                    {
                        var literal = line.Substring(start + 1, i - start - 1);
                        inStr = false;
                        if (!allowedLiterals.Contains(literal) && cjk.IsMatch(literal))
                        {
                            var before = line[..start].TrimEnd();
                            var prev = idx > 0 ? lines[idx - 1].TrimEnd() : "";
                            var context = before.Length > 0 ? before : prev;
                            if (!l10nPrefix.IsMatch(context))
                            {
                                violations.Add($"{Path.GetFileName(path)}:{idx + 1}: \"{literal}\"");
                            }
                        }
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, "UI 层存在未接入本地化的裸中文文案：\n" + string.Join("\n", violations));
    }

    [Fact]
    public void LookupFallsBackToChineseWhenUntranslated()
    {
        using (L10n.UseLanguageForTest(AppLanguage.En))
        {
            Assert.Equal("这条文案不存在于英文表", L10n.T("这条文案不存在于英文表"));
            Assert.Equal("Ready", L10n.T("就绪"));
            Assert.Equal("Downloading model 42%", L10n.F("下载模型 {0}%", 42));
            Assert.Equal("1 char", L10n.P("{0} 字", 1, 1));
            Assert.Equal("5 chars", L10n.P("{0} 字", 5, 5));
            Assert.Equal("Exported 1 vocabulary entry.", L10n.P("已导出 {0} 条词汇。", 1, 1));
            Assert.Equal("Exported 3 vocabulary entries.", L10n.P("已导出 {0} 条词汇。", 3, 3));
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task UseLanguageForTest_IsolatesConcurrentAsyncFlows()
    {
        var ready = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

        var enTask = System.Threading.Tasks.Task.Run(async () =>
        {
            using (L10n.UseLanguageForTest(AppLanguage.En))
            {
                ready.SetResult();
                await release.Task;
                Assert.Equal(AppLanguage.En, L10n.Current);
                Assert.Equal("Ready", L10n.T("就绪"));
            }
        });

        await ready.Task;
        using (L10n.UseLanguageForTest(AppLanguage.Zh))
        {
            Assert.Equal(AppLanguage.Zh, L10n.Current);
            Assert.Equal("就绪", L10n.T("就绪"));
            release.SetResult();
            await enTask;
            Assert.Equal(AppLanguage.Zh, L10n.Current);
        }
    }

    [Fact]
    public void BootstrapReadsInterfaceLanguageFromConfigFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"voicetyper-l10n-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, "ui:\n  opacity: 0.85\n  interface_language: \"en\"\n");
        try
        {
            L10n.SetLanguage(AppLanguage.Zh);
            L10n.Bootstrap(path);
            Assert.Equal(AppLanguage.En, L10n.Current);
        }
        finally
        {
            L10n.SetLanguage(AppLanguage.Zh);
            File.Delete(path);
        }
    }

    [Fact]
    public void BootstrapSeedsFromSystemLanguageWhenConfigMissing()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"voicetyper-missing-{Guid.NewGuid():N}.yaml");
        try
        {
            L10n.SetLanguage(AppLanguage.Zh);
            L10n.Bootstrap(missingPath, new System.Globalization.CultureInfo("en-US"));
            Assert.Equal(AppLanguage.En, L10n.Current);

            L10n.SetLanguage(AppLanguage.En);
            L10n.Bootstrap(missingPath, new System.Globalization.CultureInfo("zh-CN"));
            Assert.Equal(AppLanguage.Zh, L10n.Current);

            L10n.SetLanguage(AppLanguage.En);
            L10n.Bootstrap(missingPath, System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(AppLanguage.Zh, L10n.Current);
        }
        finally
        {
            L10n.SetLanguage(AppLanguage.Zh);
        }
    }
}
