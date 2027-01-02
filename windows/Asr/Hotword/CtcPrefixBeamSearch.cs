using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using VoiceTyper.Core;

namespace VoiceTyper.Asr.Hotword;

/// <summary>一次解码的统计，只含数字与枚举，可进入度量日志。</summary>
internal readonly record struct DecodeStats(DecodeStats.DecodeMode Mode, int HotwordHits, long DecodeTicks)
{
    internal enum DecodeMode { Greedy, Beam }

    public static readonly DecodeStats Greedy = new(DecodeMode.Greedy, 0, 0);
}

/// <summary>
/// 带热词偏置的 CTC 前缀束搜索。C# 直译自 <c>macos/Sources/VoiceTyper/ASR/Hotword/CTCPrefixBeamSearch.swift</c>，
/// 两边读同一份 <c>ctc_hotword_cases.json</c>。
///
/// 不做 log-softmax：每个假设每帧恰好消费一个 token 或 blank，对整帧减同一个常数不改变任何假设之间的排名，
/// 因此只减去帧最大值（<c>ℓ_t[k] = x_t[k] − max_k x_t[k]</c>）。偏置 b 与门限 G 都是同一帧内的分差。累加器用 double。
///
/// 迭代顺序（假设按排名、候选按 token id 升序、新前缀按首次出现）全部固定，不依赖哈希表的遍历顺序。
/// 同一平台上结果可复现；跨平台 exp/log 的末位差异只影响分数完全相等的极端情况，共享夹具的分差都远大于它。
/// </summary>
internal static class CtcPrefixBeamSearch
{
    internal sealed record Parameters(double PerTokenBias, double AcousticGate, int BeamWidth = 8, int TopK = 10, int MaxScoredDepth = 4)
    {
        /// <summary>三档保守预设：降低累计奖励并收紧候选门限，保留近分纠错（待真实录音进一步校准）。</summary>
        public static Parameters? Preset(VocabularyBias bias) => bias switch
        {
            VocabularyBias.Light => new Parameters(0.75, 2.0),
            VocabularyBias.Standard => new Parameters(1.25, 2.0),
            VocabularyBias.Strong => new Parameters(1.75, 4.0),
            _ => null,
        };
    }

    /// <summary>词表里哪些 token 可以出现在候选里。与具体热词无关，一个引擎算一次。</summary>
    internal sealed class TokenClasses
    {
        /// <summary>普通 token：不是 blank / <c>&lt;s&gt;</c> / <c>&lt;/s&gt;</c>，也不是 <c>&lt;|…|&gt;</c>。</summary>
        public bool[] IsRegular { get; }
        /// <summary><c>&lt;|…|&gt;</c> 特殊 token（开头的语言 / 情感 / 事件 / ITN 标签）。</summary>
        public bool[] IsSpecial { get; }

        public TokenClasses(IReadOnlyList<string> tokens)
        {
            IsRegular = new bool[tokens.Count];
            IsSpecial = new bool[tokens.Count];
            for (int i = 0; i < tokens.Count; i++)
            {
                IsSpecial[i] = TokenTrie.IsSpecial(tokens[i]);
                IsRegular[i] = !TokenTrie.IsExcluded(i, tokens[i]);
            }
        }
    }

    internal sealed class DecodeException : Exception
    {
        public DecodeException(string message) : base(message) { }
    }

    internal sealed record Result(int[] Tokens, int HotwordHits);

    /// <summary>附带每帧非 blank 最大值快照的解码结果，供零命中回落路径复用。</summary>
    internal sealed record DetailedResult(int[] Tokens, int HotwordHits, float[]? NonBlankMaxima);

    private const int ScanBlock = 256;

    /// <param name="logits"><c>[numFrames * vocabSize]</c> 行主序展平数据（与 <see cref="CtcDecoder"/> 相同的零拷贝入口）。</param>
    public static Result Decode(ReadOnlySpan<float> logits, int numFrames, int vocabSize, ContextGraph graph,
        TokenClasses classes, Parameters parameters)
    {
        var detailed = DecodeDetailed(logits, numFrames, vocabSize, graph, classes, parameters);
        return new Result(detailed.Tokens, detailed.HotwordHits);
    }

    public static DetailedResult DecodeDetailed(ReadOnlySpan<float> logits, int numFrames, int vocabSize,
        ContextGraph graph, TokenClasses classes, Parameters parameters)
    {
        var search = new Search(vocabSize, graph, classes, parameters);
        int frame = 0;

        // 开头的标签帧：只要 argmax 是 <|…|> 就按贪心取值、不展开，标签 token 作为初始前缀。
        int prefix = 0;
        int lastTag = -1;
        while (frame < numFrames)
        {
            int argmax = CtcDecoder.RowArgmax(logits.Slice(frame * vocabSize, vocabSize));
            if (!classes.IsSpecial[argmax]) break;
            if (argmax != lastTag)
            {
                prefix = search.Child(prefix, argmax);
                lastTag = argmax;
            }
            frame++;
        }
        search.CurrentBeam.Add(
            lastTag >= 0 ? new Hypothesis(prefix, double.NegativeInfinity, 0) : new Hypothesis(prefix, 0, double.NegativeInfinity));

        var nonBlankMaxima = new float[numFrames];
        // 开头标签帧未求非 blank 峰值。用 +∞ 标记，回退时照常走完整 argmax。
        nonBlankMaxima.AsSpan(0, frame).Fill(float.PositiveInfinity);
        for (; frame < numFrames; frame++)
        {
            var row = logits.Slice(frame * vocabSize, vocabSize);
            float maxNonBlank = search.ScanNonBlankBlocks(row);
            nonBlankMaxima[frame] = maxNonBlank;
            search.Advance(row, maxNonBlank);
        }
        if (search.HasRegularPeak)
        {
            var result = search.Best();
            if (result.HotwordHits > 0) return new DetailedResult(result.Tokens, result.HotwordHits, null);
        }
        // 部分热词的暂存分可能已改变束里的路径。未采用完整热词时，保留原始贪心结果并带出 nonBlankMaxima 供 hints 对齐复用。
        return new DetailedResult(CtcDecoder.GreedyTokens(logits, numFrames, vocabSize, nonBlankMaxima), 0, nonBlankMaxima);
    }

    private readonly record struct Hypothesis(int Prefix, double Pb, double Pnb)
    {
        public double Total => LogAddExp(Pb, Pnb);
    }

    /// <summary>前缀以「节点表 + (父节点, token) → 子节点」表示，扩展时不复制 token 数组。</summary>
    private sealed class Search
    {
        private readonly int _vocabSize;
        private readonly ContextGraph _graph;
        private readonly TokenClasses _classes;
        private readonly Parameters _parameters;

        private readonly List<int> _parent = new() { -1 };
        private readonly List<int> _token = new() { -1 };
        private readonly List<ContextGraph.State> _state = new() { ContextGraph.Root };
        private readonly Dictionary<long, int> _childIndex = new();

        // 每帧复用的缓冲（双缓冲束与排序区，消除每帧 List 堆分配与 GC 压力）。
        public List<Hypothesis> CurrentBeam { get; private set; }
        private List<Hypothesis> _nextBeam;
        private readonly List<(double Rank, Hypothesis Hypothesis)> _ranked = new(64);
        private readonly Dictionary<int, int> _slotByPrefix = new(64);
        private readonly List<Hypothesis> _slots = new(64);
        private readonly List<int> _frameCandidates = new(32);
        private readonly List<int> _hypothesisCandidates = new(40);
        private readonly List<(int Token, float Score)> _topCandidates = new(16);
        /// <summary>本帧按 <see cref="ScanBlock"/> 分块预计算的各块非 blank 最大值，供帧入口与候选收集单遍复用。</summary>
        private readonly float[] _blockMaxima;

        /// <summary>至少一帧的普通 token 达到帧最高分并超过 blank。</summary>
        public bool HasRegularPeak { get; private set; }

        public Search(int vocabSize, ContextGraph graph, TokenClasses classes, Parameters parameters)
        {
            _vocabSize = vocabSize;
            _graph = graph;
            _classes = classes;
            _parameters = parameters;
            int blockCount = vocabSize > 1 ? (vocabSize - 1 + ScanBlock - 1) / ScanBlock : 0;
            _blockMaxima = new float[blockCount];
            CurrentBeam = new List<Hypothesis>(parameters.BeamWidth);
            _nextBeam = new List<Hypothesis>(parameters.BeamWidth);
        }

        public int Child(int prefix, int k)
        {
            long key = (long)prefix * _vocabSize + k;
            if (_childIndex.TryGetValue(key, out var existing)) return existing;
            int index = _parent.Count;
            _parent.Add(prefix);
            _token.Add(k);
            _state.Add(_graph.Step(_state[prefix], k));
            _childIndex[key] = index;
            return index;
        }

        private double Rank(Hypothesis hypothesis) => hypothesis.Total + _graph.Bias(_state[hypothesis.Prefix]);

        private bool Admits(ReadOnlySpan<float> row, int k, double peak) =>
            _classes.IsRegular[k] && (double)row[k] - peak >= -_parameters.AcousticGate;

        /// <summary>
        /// 单遍按 <see cref="ScanBlock"/> 向量化计算各分块非 blank 最大值并返回全局最大值；
        /// 若本帧未跳过，<see cref="CollectFrameCandidates"/> 直接复用 <see cref="_blockMaxima"/> 免去二次全词表扫描。
        /// </summary>
        public float ScanNonBlankBlocks(ReadOnlySpan<float> row)
        {
            float maxNonBlank = float.NegativeInfinity;
            int blockIndex = 0;
            for (int blockStart = 1; blockStart < _vocabSize; blockStart += ScanBlock)
            {
                int blockEnd = Math.Min(blockStart + ScanBlock, _vocabSize);
                float blockMax = RowMax(row[blockStart..blockEnd]);
                _blockMaxima[blockIndex++] = blockMax;
                if (blockMax > maxNonBlank) maxNonBlank = blockMax;
            }
            return maxNonBlank;
        }

        public void Advance(ReadOnlySpan<float> row, float maxNonBlank)
        {
            double gate = _parameters.AcousticGate;
            float blankScore = row[0];
            float frameMax = Math.Max(blankScore, maxNonBlank);

            // 跳帧：没有任何非 blank token 落在门限内，所有假设就地做 blank 扩展（零分配）。
            if ((double)blankScore - maxNonBlank > gate)
            {
                for (int i = 0; i < CurrentBeam.Count; i++)
                {
                    var h = CurrentBeam[i];
                    CurrentBeam[i] = new Hypothesis(h.Prefix, h.Total, double.NegativeInfinity);
                }
                return;
            }

            double peak = frameMax;
            CollectFrameCandidates(row, peak);
            if (!HasRegularPeak && maxNonBlank > blankScore && _topCandidates.Count > 0
                && _topCandidates[0].Score == maxNonBlank)
            {
                HasRegularPeak = true;
            }

            _slotByPrefix.Clear();
            _slots.Clear();
            double blankDelta = blankScore - peak;

            foreach (var hypothesis in CurrentBeam)
            {
                double total = hypothesis.Total;
                Accumulate(hypothesis.Prefix, total + blankDelta, double.NegativeInfinity);

                // 候选 = 本帧公共候选 ∪ 正在匹配的热词的下一个 token ∪ 前缀末 token（停留），都受门限约束。
                _hypothesisCandidates.Clear();
                _hypothesisCandidates.AddRange(_frameCandidates);
                var graphState = _state[hypothesis.Prefix];
                // 停在根上的假设，「下一个 token」就是全部热词首 token，本帧公共候选里已经有了。
                if (graphState.Node != ContextGraph.Root.Node)
                {
                    foreach (var next in _graph.ChildrenOf(graphState))
                    {
                        if (Admits(row, next, peak)) _hypothesisCandidates.Add(next);
                    }
                }
                int last = _token[hypothesis.Prefix];
                if (last >= 0 && Admits(row, last, peak)) _hypothesisCandidates.Add(last);
                _hypothesisCandidates.Sort();

                int previous = -1;
                foreach (var k in _hypothesisCandidates)
                {
                    if (k == previous) continue;
                    previous = k;
                    double delta = row[k] - peak;
                    if (k == last)
                    {
                        // 停留在同一个 token；重复 token 之间必须隔 blank 才算新发射。
                        if (hypothesis.Pnb > double.NegativeInfinity)
                        {
                            Accumulate(hypothesis.Prefix, double.NegativeInfinity, hypothesis.Pnb + delta);
                        }
                        if (hypothesis.Pb > double.NegativeInfinity)
                        {
                            Accumulate(Child(hypothesis.Prefix, k), double.NegativeInfinity, hypothesis.Pb + delta);
                        }
                    }
                    else
                    {
                        Accumulate(Child(hypothesis.Prefix, k), double.NegativeInfinity, total + delta);
                    }
                }
            }

            _ranked.Clear();
            foreach (var slot in _slots)
            {
                if (slot.Total > double.NegativeInfinity) _ranked.Add((Rank(slot), slot));
            }
            if (_ranked.Count == 0) throw new DecodeException("某一帧之后束为空（logits 含 NaN 等）");
            _ranked.Sort((a, b) =>
            {
                if (a.Rank != b.Rank) return b.Rank.CompareTo(a.Rank);
                return CompareLexicographically(a.Hypothesis.Prefix, b.Hypothesis.Prefix);
            });
            _nextBeam.Clear();
            int keep = Math.Min(_parameters.BeamWidth, _ranked.Count);
            for (int i = 0; i < keep; i++) _nextBeam.Add(_ranked[i].Hypothesis);
            (CurrentBeam, _nextBeam) = (_nextBeam, CurrentBeam);
        }

        /// <summary>本帧与假设无关的候选：门限内分数最高的 K 个普通 token ∪ 门限内的热词首 token。升序、去重。</summary>
        private void CollectFrameCandidates(ReadOnlySpan<float> row, double peak)
        {
            int limit = _parameters.TopK;
            // 先用单精度粗筛（向下取整保证不漏），再交给 Admits 按双精度精确判定。
            float floor = MathF.BitDecrement((float)(peak - _parameters.AcousticGate));
            _topCandidates.Clear();
            // 复用帧入口已算好的各块最大值：整块都在门限外时直接跳过，避免二次全词表 SIMD 扫描。
            int blockIndex = 0;
            for (int blockStart = 1; blockStart < _vocabSize; blockStart += ScanBlock)
            {
                int blockEnd = Math.Min(blockStart + ScanBlock, _vocabSize);
                if (_blockMaxima[blockIndex++] < floor) continue;
                for (int k = blockStart; k < blockEnd; k++)
                {
                    float score = row[k];
                    if (score < floor || !Admits(row, k, peak)) continue;
                    if (_topCandidates.Count == limit)
                    {
                        // 同分时保留 id 较小者，与「按分数降序、稳定」的选取一致。
                        if (!(score > _topCandidates[limit - 1].Score)) continue;
                        _topCandidates.RemoveAt(limit - 1);
                    }
                    int position = _topCandidates.Count;
                    while (position > 0 && _topCandidates[position - 1].Score < score) position--;
                    _topCandidates.Insert(position, (k, score));
                }
            }

            _frameCandidates.Clear();
            foreach (var candidate in _topCandidates) _frameCandidates.Add(candidate.Token);
            foreach (var first in _graph.RootTokens)
            {
                if (Admits(row, first, peak)) _frameCandidates.Add(first);
            }
            _frameCandidates.Sort();
            int unique = 0;
            for (int i = 0; i < _frameCandidates.Count; i++)
            {
                if (i == 0 || _frameCandidates[i] != _frameCandidates[i - 1]) _frameCandidates[unique++] = _frameCandidates[i];
            }
            _frameCandidates.RemoveRange(unique, _frameCandidates.Count - unique);
        }

        private void Accumulate(int prefix, double pb, double pnb)
        {
            if (_slotByPrefix.TryGetValue(prefix, out var slot))
            {
                var existing = _slots[slot];
                _slots[slot] = new Hypothesis(prefix, LogAddExp(existing.Pb, pb), LogAddExp(existing.Pnb, pnb));
            }
            else
            {
                _slotByPrefix[prefix] = _slots.Count;
                _slots.Add(new Hypothesis(prefix, pb, pnb));
            }
        }

        private int[] TokensOf(int prefix)
        {
            var result = new List<int>();
            int node = prefix;
            while (node > 0)
            {
                if (result.Count >= _parent.Count) throw new DecodeException("前缀回溯不到根");
                result.Add(_token[node]);
                node = _parent[node];
            }
            if (node != 0) throw new DecodeException("前缀回溯不到根");
            result.Reverse();
            return result.ToArray();
        }

        /// <summary>同分时按前缀 token id 字典序（短前缀在前），保证可复现。只在分数完全相等时调用。</summary>
        private int CompareLexicographically(int a, int b)
        {
            if (a == b) return 0;
            var lhs = TokensOf(a);
            var rhs = TokensOf(b);
            for (int i = 0; i < Math.Min(lhs.Length, rhs.Length); i++)
            {
                if (lhs[i] != rhs[i]) return lhs[i].CompareTo(rhs[i]);
            }
            return lhs.Length.CompareTo(rhs.Length);
        }

        /// <summary>结束时撤回暂存分：<c>final = 声学分 + committed</c>。</summary>
        public Result Best()
        {
            Hypothesis? best = null;
            double bestScore = double.NegativeInfinity;
            foreach (var hypothesis in CurrentBeam)
            {
                double score = hypothesis.Total + _state[hypothesis.Prefix].Committed;
                if (best is null || score > bestScore
                    || (score == bestScore && CompareLexicographically(hypothesis.Prefix, best.Value.Prefix) < 0))
                {
                    best = hypothesis;
                    bestScore = score;
                }
            }
            if (best is not { } winner) throw new DecodeException("束为空");
            return new Result(TokensOf(winner.Prefix), _state[winner.Prefix].Hits);
        }
    }

    /// <summary>向量化求最大值（相当于 macOS 的 <c>vDSP_maxv</c>）。</summary>
    private static float RowMax(ReadOnlySpan<float> span)
    {
        float max = float.NegativeInfinity;
        int i = 0;
        if (Vector.IsHardwareAccelerated && span.Length >= Vector<float>.Count)
        {
            var vectors = MemoryMarshal.Cast<float, Vector<float>>(span);
            var acc = new Vector<float>(float.NegativeInfinity);
            foreach (var v in vectors) acc = Vector.Max(acc, v);
            for (int lane = 0; lane < Vector<float>.Count; lane++) max = Math.Max(max, acc[lane]);
            i = vectors.Length * Vector<float>.Count;
        }
        for (; i < span.Length; i++)
        {
            if (span[i] > max) max = span[i];
        }
        return max;
    }

    /// <summary>.NET 没有精确的 log1p（<c>double.LogP1</c> 即 <c>Log(x + 1)</c>），这里的 x ≤ 1，误差远小于任何有意义的分差。</summary>
    internal static double LogAddExp(double a, double b)
    {
        if (double.IsNegativeInfinity(a)) return b;
        if (double.IsNegativeInfinity(b)) return a;
        return Math.Max(a, b) + Math.Log(1.0 + Math.Exp(-Math.Abs(a - b)));
    }
}
