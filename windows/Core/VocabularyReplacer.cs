using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using VoiceTyper.Asr;
using VoiceTyper.Asr.Hotword;

namespace VoiceTyper.Core;

/// <summary>
/// 自定义词汇的确定性替换：把识别结果里的 alias 换成 term，并把 term 的大小写、空格、连字符变体
/// 统一成 term 的写法（<c>voice typer</c> → <c>VoiceTyper</c>）。由 <see cref="VocabularyConfig"/> 编译出的不可变对象，
/// <see cref="Apply"/> 是纯函数。C# 直译自 <c>macos/Sources/VoiceTyper/Text/VocabularyReplacer.swift</c>，
/// 两边读同一份 <c>vocabulary_cases.json</c>；按 Unicode 标量匹配，与 Swift 一致。
/// <list type="bullet">
/// <item>汉字 / 假名 / 谚文等非 ASCII 字符逐字匹配；与 ASCII 段交界处允许 0–1 个空白。</item>
/// <item>ASCII 字母不区分大小写；写法首尾若是 ASCII 字母数字，要求原文对应位置外侧不是 [A-Za-z0-9]（词边界）。</item>
/// <item>ASCII 段内「小写→大写」「字母↔数字」处、写法里 ASCII 段之间的空格或连字符处，允许 0–1 个空白或连字符。</item>
/// </list>
/// 一轮内按起点升序、同起点取最长、不重叠贪心选取，替换产物不参与本轮匹配；同起点同长度时 term 自身的模式优先于
/// alias。替换会产生新的相邻关系，所以整轮重复到结果不再变化（最多 <see cref="MaxRounds"/> 轮），保证幂等。
/// </summary>
internal sealed class VocabularyReplacer
{
    public static readonly VocabularyReplacer Empty = new(new VocabularyConfig());
    public const int MaxRounds = 4;

    /// <summary>全部 term，按词汇表顺序；供 LLM 词表使用。</summary>
    public IReadOnlyList<string> Terms { get; }
    private readonly List<Pattern> _patterns = new();
    /// <summary>模式首字符（ASCII 已转小写）→ 以它开头的模式下标，按优先级排列。</summary>
    private readonly Dictionary<int, List<int>> _patternsByFirstScalar = new();
    /// <summary><c>(aliasLower, term)</c> 列表，用于 <see cref="ReconcileHints"/> 识别因邻字 alias 替换断裂的单字上下文锚点。</summary>
    private readonly List<(string AliasLower, string Term)> _aliasTermPairs = new();

    public bool IsEmpty => _patterns.Count == 0;

    public VocabularyReplacer(VocabularyConfig vocabulary)
    {
        foreach (var entry in vocabulary.Entries)
        {
            var target = HotwordCompiler.Scalars(entry.Term);
            if (target.Length == 0) continue;
            var surfaces = new[] { entry.Term }.Concat(entry.Aliases).ToList();
            for (int index = 0; index < surfaces.Count; index++)
            {
                if (Pattern.Create(surfaces[index], target, isTerm: index == 0) is { } pattern) _patterns.Add(pattern);
                if (index > 0 && !string.IsNullOrEmpty(surfaces[index]))
                {
                    _aliasTermPairs.Add((surfaces[index].ToLowerInvariant(), entry.Term));
                }
            }
        }
        for (int index = 0; index < _patterns.Count; index++)
        {
            if (_patterns[index].Units[0] is not { IsSeparator: false } first) continue;
            if (!_patternsByFirstScalar.TryGetValue(first.Scalar, out var list))
            {
                list = new List<int>();
                _patternsByFirstScalar[first.Scalar] = list;
            }
            list.Add(index);
        }
        Terms = vocabulary.Entries.Select(e => e.Term).Where(t => t.Length > 0).ToList();
    }

    public string Apply(string text)
    {
        if (IsEmpty || string.IsNullOrEmpty(text)) return text ?? "";
        var current = HotwordCompiler.Scalars(text);
        for (int round = 0; round < MaxRounds; round++)
        {
            var next = ApplyOnce(current);
            if (next.AsSpan().SequenceEqual(current)) break;
            current = next;
        }
        var builder = new StringBuilder(text.Length);
        Span<char> utf16 = stackalloc char[2];
        foreach (var scalar in current)
        {
            int written = new Rune(scalar).EncodeToUtf16(utf16);
            builder.Append(utf16[..written]);
        }
        return builder.ToString();
    }

    /// <summary>
    /// 词汇替换后的一致性过滤：
    /// 1. <c>Surface</c> 精确等于词汇表中任一 <c>term</c>（不区分大小写）→ 丢弃并计入 <c>DroppedByVocab</c>；
    /// 2. <c>Surface</c> 不再出现在替换后的文本中时：
    ///    - 若 <see cref="Apply"/> 命中完整替换且结果非 <c>term</c> 并存在于替换后正文，沿用替换后的锚点；
    ///    - 若不含完整 alias，检查是否因单字备选吸收了右侧/左侧 alias 首尾字作上下文锚点，可安全重锚定则保留；
    ///    - 否则说明该片段本身已被确定性替换，丢弃并计入 <c>DroppedByVocab</c>；
    /// 3. 备选逐项过一遍 <see cref="Apply"/> 规整 alias，去重并剔除与最终 <c>Surface</c> 相同项；
    /// 4. 防御性过滤含 <c>&lt;</c>、<c>&gt;</c>、<c>\n</c>、<c>\r</c> 的异常字符串。
    /// </summary>
    public (IReadOnlyList<AcousticHint> Active, int DroppedByVocab) ReconcileHints(
        IReadOnlyList<AcousticHint>? hints,
        string replacedText)
    {
        if (hints is null || hints.Count == 0) return (Array.Empty<AcousticHint>(), 0);
        var loweredTerms = new HashSet<string>(Terms, StringComparer.OrdinalIgnoreCase);
        var active = new List<AcousticHint>(hints.Count);
        int droppedByVocab = 0;

        foreach (var hint in hints)
        {
            if (ContainsUnsafeTagChars(hint.Surface)) continue;
            if (loweredTerms.Contains(hint.Surface))
            {
                droppedByVocab++;
                continue;
            }

            string effectiveSurface;
            IReadOnlyList<string> candidateAlts;
            if (replacedText.Contains(hint.Surface, StringComparison.Ordinal))
            {
                effectiveSurface = hint.Surface;
                candidateAlts = hint.Alternatives;
            }
            else
            {
                var replacedSurface = Apply(hint.Surface);
                if (!string.Equals(replacedSurface, hint.Surface, StringComparison.Ordinal))
                {
                    if (loweredTerms.Contains(replacedSurface)
                        || ContainsUnsafeTagChars(replacedSurface)
                        || !replacedText.Contains(replacedSurface, StringComparison.Ordinal))
                    {
                        droppedByVocab++;
                        continue;
                    }
                    effectiveSurface = replacedSurface;
                    candidateAlts = hint.Alternatives;
                }
                else if (TryReanchorSplitAliasHint(hint, replacedText, loweredTerms, out var reanchoredSurface, out var reanchoredAlts))
                {
                    effectiveSurface = reanchoredSurface;
                    candidateAlts = reanchoredAlts;
                }
                else
                {
                    droppedByVocab++;
                    continue;
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var cleanedAlts = new List<string>(candidateAlts.Count);
            foreach (var alt in candidateAlts)
            {
                var normalized = Apply(alt);
                if (string.IsNullOrEmpty(normalized)
                    || ContainsUnsafeTagChars(normalized)
                    || string.Equals(normalized, effectiveSurface, StringComparison.Ordinal)
                    || !seen.Add(normalized))
                {
                    continue;
                }
                cleanedAlts.Add(normalized);
            }
            if (cleanedAlts.Count == 0) continue;
            active.Add(new AcousticHint(effectiveSurface, cleanedAlts, hint.BestMargin));
        }
        return (active, droppedByVocab);
    }

    private bool TryReanchorSplitAliasHint(
        AcousticHint hint,
        string replacedText,
        HashSet<string> loweredTerms,
        out string newSurface,
        out List<string> newAlts)
    {
        newSurface = "";
        newAlts = new List<string>();
        if (_aliasTermPairs.Count == 0 || hint.Alternatives.Count == 0) return false;

        var surfScalars = HotwordCompiler.Scalars(hint.Surface);
        var altScalarsList = new List<int[]>(hint.Alternatives.Count);
        int minAltLen = int.MaxValue;
        foreach (var alt in hint.Alternatives)
        {
            var s = HotwordCompiler.Scalars(alt);
            altScalarsList.Add(s);
            if (s.Length < minAltLen) minAltLen = s.Length;
        }
        int maxAnchorLen = Math.Min(surfScalars.Length, minAltLen) - 1;
        if (maxAnchorLen < 1) return false;

        // 1. 右侧上下文锚点：公共非空后缀是某条 alias 的真前缀（如 "在克"/"再克" + "克劳德"→"Claude"）。
        int commonSuffixLen = 0;
        while (commonSuffixLen < maxAnchorLen)
        {
            int expected = surfScalars[surfScalars.Length - 1 - commonSuffixLen];
            bool allMatch = true;
            foreach (var altScalars in altScalarsList)
            {
                if (altScalars[altScalars.Length - 1 - commonSuffixLen] != expected)
                {
                    allMatch = false;
                    break;
                }
            }
            if (!allMatch) break;
            commonSuffixLen++;
        }
        if (commonSuffixLen > 0)
        {
            for (int len = commonSuffixLen; len >= 1; len--)
            {
                var anchorLower = FromScalars(surfScalars.AsSpan(surfScalars.Length - len)).ToLowerInvariant();
                var coreSurface = FromScalars(surfScalars.AsSpan(0, surfScalars.Length - len));
                foreach (var pair in _aliasTermPairs)
                {
                    if (pair.AliasLower.Length <= anchorLower.Length
                        || !pair.AliasLower.StartsWith(anchorLower, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    foreach (var sep in ReanchorSeparators)
                    {
                        var candidate = coreSurface + sep + pair.Term;
                        if (ContainsUnsafeTagChars(candidate)
                            || loweredTerms.Contains(candidate)
                            || !replacedText.Contains(candidate, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        newSurface = candidate;
                        newAlts = new List<string>(altScalarsList.Count);
                        foreach (var altScalars in altScalarsList)
                        {
                            newAlts.Add(FromScalars(altScalars.AsSpan(0, altScalars.Length - len)) + sep + pair.Term);
                        }
                        return true;
                    }
                }
            }
        }

        // 2. 左侧上下文锚点：公共非空前缀是某条 alias 的真后缀（如 "德在"/"德再" + "克劳德"→"Claude"）。
        int commonPrefixLen = 0;
        while (commonPrefixLen < maxAnchorLen)
        {
            int expected = surfScalars[commonPrefixLen];
            bool allMatch = true;
            foreach (var altScalars in altScalarsList)
            {
                if (altScalars[commonPrefixLen] != expected)
                {
                    allMatch = false;
                    break;
                }
            }
            if (!allMatch) break;
            commonPrefixLen++;
        }
        if (commonPrefixLen > 0)
        {
            for (int len = commonPrefixLen; len >= 1; len--)
            {
                var anchorLower = FromScalars(surfScalars.AsSpan(0, len)).ToLowerInvariant();
                var coreSurface = FromScalars(surfScalars.AsSpan(len));
                foreach (var pair in _aliasTermPairs)
                {
                    if (pair.AliasLower.Length <= anchorLower.Length
                        || !pair.AliasLower.EndsWith(anchorLower, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    foreach (var sep in ReanchorSeparators)
                    {
                        var candidate = pair.Term + sep + coreSurface;
                        if (ContainsUnsafeTagChars(candidate)
                            || loweredTerms.Contains(candidate)
                            || !replacedText.Contains(candidate, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        newSurface = candidate;
                        newAlts = new List<string>(altScalarsList.Count);
                        foreach (var altScalars in altScalarsList)
                        {
                            newAlts.Add(pair.Term + sep + FromScalars(altScalars.AsSpan(len)));
                        }
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static readonly string[] ReanchorSeparators = { "", " " };

    private static string FromScalars(ReadOnlySpan<int> scalars)
    {
        var builder = new StringBuilder(scalars.Length);
        Span<char> utf16 = stackalloc char[2];
        foreach (var scalar in scalars)
        {
            int written = new Rune(scalar).EncodeToUtf16(utf16);
            builder.Append(utf16[..written]);
        }
        return builder.ToString();
    }

    private static readonly char[] UnsafeTagChars = { '<', '>', '\n', '\r' };

    private static bool ContainsUnsafeTagChars(string value) =>
        value.IndexOfAny(UnsafeTagChars) >= 0;

    private int[] ApplyOnce(int[] text)
    {
        var output = new List<int>(text.Length);
        int index = 0;
        while (index < text.Length)
        {
            if (LongestMatch(text, index) is not { } match)
            {
                output.Add(text[index]);
                index++;
                continue;
            }
            var target = _patterns[match.Pattern].Target;
            // CJK 写法换成英文 term 时不能和相邻的英文粘在一起（克劳德code → Claude code）。
            if (output.Count > 0 && HotwordCompiler.IsAsciiAlphanumeric(output[^1]) && HotwordCompiler.IsAsciiAlphanumeric(target[0]))
            {
                output.Add(' ');
            }
            output.AddRange(target);
            if (match.End < text.Length && HotwordCompiler.IsAsciiAlphanumeric(text[match.End])
                && HotwordCompiler.IsAsciiAlphanumeric(target[^1]))
            {
                output.Add(' ');
            }
            index = match.End;
        }
        return output.ToArray();
    }

    /// <summary>同起点取最长；同长度时 term 模式优先于 alias 模式，其余按词汇表顺序。</summary>
    private (int Pattern, int End)? LongestMatch(int[] text, int start)
    {
        if (!_patternsByFirstScalar.TryGetValue(HotwordCompiler.AsciiLower(text[start]), out var candidates)) return null;
        (int Pattern, int End)? best = null;
        foreach (var index in candidates)
        {
            if (_patterns[index].Match(text, start) is not { } end) continue;
            if (best is not { } current)
            {
                best = (index, end);
                continue;
            }
            if (end > current.End || (end == current.End && _patterns[index].IsTerm && !_patterns[current.Pattern].IsTerm))
            {
                best = (index, end);
            }
        }
        return best;
    }

    /// <summary>模式单元：一个字符（ASCII 字母已转小写），或 0–1 个空白（<c>AllowsHyphen</c> 时也可以是连字符）。</summary>
    private readonly record struct Unit(bool IsSeparator, int Scalar, bool AllowsHyphen)
    {
        public static Unit Literal(int scalar) => new(false, scalar, false);
        public static Unit Separator(bool allowsHyphen) => new(true, 0, allowsHyphen);
    }

    private sealed class Pattern
    {
        public required Unit[] Units { get; init; }
        public required int[] Target { get; init; }
        public required bool IsTerm { get; init; }
        private bool NeedsLeadingBoundary { get; init; }
        private bool NeedsTrailingBoundary { get; init; }

        public static Pattern? Create(string surface, int[] target, bool isTerm)
        {
            var scalars = HotwordCompiler.Scalars(surface);
            var units = new List<Unit>();
            // 上一个非空白字符（原样，未转小写），用来决定两字符之间允许什么分隔。
            int? previous = null;
            bool pendingSpace = false;
            for (int index = 0; index < scalars.Length; index++)
            {
                int scalar = scalars[index];
                if (HotwordCompiler.IsWhitespace(scalar))
                {
                    pendingSpace = true;
                    continue;
                }
                bool isAscii = scalar <= 0x7F;
                if (previous is { } prev && units.Count > 0 && !units[^1].IsSeparator)
                {
                    bool previousWasAscii = prev <= 0x7F;
                    if (scalar == '-' && index + 1 < scalars.Length
                        && HotwordCompiler.IsAsciiAlphanumeric(prev) && HotwordCompiler.IsAsciiAlphanumeric(scalars[index + 1]))
                    {
                        // 两个 ASCII 字母数字之间的连字符是分隔符，不是字面量：GPT-4o 也匹配 GPT 4o、GPT4o。
                        units.Add(Unit.Separator(allowsHyphen: true));
                        pendingSpace = false;
                        continue;
                    }
                    if (pendingSpace)
                    {
                        units.Add(Unit.Separator(allowsHyphen: previousWasAscii && isAscii));
                    }
                    else if (previousWasAscii != isAscii)
                    {
                        units.Add(Unit.Separator(allowsHyphen: false));
                    }
                    else if (HotwordCompiler.SplitPoints(new[] { prev, scalar }).Count == 1)
                    {
                        units.Add(Unit.Separator(allowsHyphen: true));
                    }
                }
                pendingSpace = false;
                units.Add(Unit.Literal(HotwordCompiler.AsciiLower(scalar)));
                previous = scalar;
            }
            if (units.Count == 0 || units[0].IsSeparator || units[^1].IsSeparator) return null;
            return new Pattern
            {
                Units = units.ToArray(),
                Target = target,
                IsTerm = isTerm,
                NeedsLeadingBoundary = HotwordCompiler.IsAsciiAlphanumeric(units[0].Scalar),
                NeedsTrailingBoundary = HotwordCompiler.IsAsciiAlphanumeric(units[^1].Scalar),
            };
        }

        /// <summary>
        /// 在 <paramref name="start"/> 处尝试匹配，返回匹配终点（不含）；多种走法时取最长。
        /// 使用确定性 NFA 位置集合按 unit 逐步推进：每步只可能保持原位或前进 1 格，
        /// 候选终点严格递增且自然去重，避免可选分隔符与字面连字符交错时产生指数级回溯，
        /// 最坏复杂度 O(|units| × |match|)。
        /// </summary>
        public int? Match(int[] text, int start)
        {
            if (NeedsLeadingBoundary && start > 0 && HotwordCompiler.IsAsciiAlphanumeric(text[start - 1])) return null;
            var positions = new List<int>(4) { start };
            var nextPositions = new List<int>(4);
            foreach (var unit in Units)
            {
                nextPositions.Clear();
                if (!unit.IsSeparator)
                {
                    foreach (var pos in positions)
                    {
                        if (pos < text.Length && HotwordCompiler.AsciiLower(text[pos]) == unit.Scalar)
                        {
                            nextPositions.Add(pos + 1);
                        }
                    }
                }
                else
                {
                    foreach (var pos in positions)
                    {
                        if (nextPositions.Count == 0 || nextPositions[^1] != pos)
                        {
                            nextPositions.Add(pos);
                        }
                        if (pos < text.Length
                            && (HotwordCompiler.IsWhitespace(text[pos]) || (unit.AllowsHyphen && text[pos] == '-')))
                        {
                            nextPositions.Add(pos + 1);
                        }
                    }
                }
                if (nextPositions.Count == 0) return null;
                (positions, nextPositions) = (nextPositions, positions);
            }
            for (int i = positions.Count - 1; i >= 0; i--)
            {
                var pos = positions[i];
                if (NeedsTrailingBoundary && pos < text.Length && HotwordCompiler.IsAsciiAlphanumeric(text[pos]))
                {
                    continue;
                }
                return pos;
            }
            return null;
        }
    }
}
