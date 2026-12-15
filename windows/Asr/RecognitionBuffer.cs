using System;

namespace VoiceTyper.Asr;

/// <summary>
/// 单次录音会话的音频累积与滑窗预览。与 macOS <c>RecognitionBuffer.swift</c> 保持相同语义：
///
/// SenseVoice 本身非流式，预览靠"对未固化音频重跑"实现。为避免成本随录音时长平方增长、
/// 同时避免长窗口导致后半段越来越迟滞：
/// 1. 正常多句口述在句间自然停顿处由 <see cref="CommitCachedPreview"/> 复用停口收尾预览的结果零推理固化进
///    <see cref="_committedText"/>，下一句从轻窗口重新起算；
/// 2. 句前或句间的长段纯静音经 <c>trimSilenceStart/trimSilenceEnd</c> 安全跳过（仅当已固化游标不落后于静音起点）；
/// 3. 连续说话不停顿超过 <see cref="_previewWindowSamples"/>（默认 9s，可按自校准或配置调整）时触发兜底硬滚切，
///    在切点 ±500ms 找能量最低处下刀并仅保留最多 3s 尾段，滚切后立刻回到轻窗口。
///
/// 每次新建、用完即弃；<c>_committedText</c>/<c>_committedN</c>/缓存预览只应在 <see cref="AsrPump"/> 线程上
/// 访问；<see cref="Append"/> 允许从任意线程调用（内部用 <c>lock</c> 保护）。
///
/// 单条持续增长的扁平缓冲：<see cref="Append"/> 为均摊 O(chunk 大小)；读取只需在锁内快照
/// <c>(_buffer 引用, _count)</c> 这一对值——扩容只会替换 <c>_buffer</c> 字段指向新数组，
/// 从不就地修改旧数组的已提交内容，因此读者无需额外拷贝。
/// </summary>
internal sealed class RecognitionBuffer
{
    /// <summary>默认兜底预览窗口（9s @ 16kHz）。正常带句间停顿的口述会提前固化，活跃窗口通常保持在 1~5s。</summary>
    public const int DefaultPreviewWindowSamples = 9 * 16000;
    /// <summary>兜底滚切后最多保留在活跃窗口内的尾段长度（3s），避免滚切后窗口仍长时间维持在高位。</summary>
    public const int FallbackRetainSamples = 3 * 16000;
    /// <summary>句间停顿固化所需的最小未固化音频长度（2s）：避免把极短的语气词碎片化固化。</summary>
    public const int PauseCommitMinimumSamples = 2 * 16000;
    /// <summary>兜底窗口滚动时，在目标切点 ±500ms 内挑能量最低的 10ms 处下刀，尽量落在词间微停顿上。</summary>
    private const int SeamSearchRadius = 8000;
    private const int SeamStep = 160;

    /// <summary>单次预览的输出与覆盖到的样本终点（供停顿确认后零推理固化）。</summary>
    public readonly record struct PreviewOutcome(string Text, int CoveredSampleCount);

    private readonly ISenseVoiceRecognizing _engine;
    private readonly int _previewWindowSamples;
    private readonly object _lock = new();
    private float[] _buffer = Array.Empty<float>();
    private int _count;

    /// <summary>窗口左侧已固化的预览文本与样本游标；只在 AsrPump 线程上读写。</summary>
    private string _committedText = "";
    private int _committedN;
    /// <summary>最近一次成功 <see cref="PreviewWithMetadata"/> 的完整结果与样本终点；只在 AsrPump 线程上读写。</summary>
    private string _lastPreviewFullText = "";
    private int _lastPreviewEndSample;

    /// <param name="previewWindowSamples">
    /// 兜底预览窗口（采样点，16kHz）。默认 9 秒（对齐 macOS）；
    /// Windows 侧允许按本机实测 RTF 自校准（6–9s）或由配置覆写。
    /// </param>
    /// <param name="reservedSampleCapacity">
    /// 预留容量（采样点）。0 表示按需增长。
    /// </param>
    public RecognitionBuffer(ISenseVoiceRecognizing engine, int previewWindowSamples = DefaultPreviewWindowSamples, int reservedSampleCapacity = 0)
    {
        _engine = engine;
        _previewWindowSamples = previewWindowSamples;
        if (reservedSampleCapacity > 0) _buffer = new float[reservedSampleCapacity];
    }

    /// <summary>累计接收的样本数，供调用方做会话时长上限判断。可从任意线程调用。</summary>
    public int SampleCount
    {
        get { lock (_lock) return _count; }
    }

    /// <summary>累积音频。必须足够便宜——可能跑在音频采集的回调路径上。均摊 O(chunk 大小)。</summary>
    public void Append(float[] chunk) => Append(chunk.AsSpan());

    /// <summary>直接从只读样本视图拷贝到会话缓冲，避免调用方为每块音频分配临时数组。</summary>
    public void Append(ReadOnlySpan<float> chunk)
    {
        if (chunk.IsEmpty) return;
        lock (_lock)
        {
            EnsureCapacityLocked(_count + chunk.Length);
            chunk.CopyTo(_buffer.AsSpan(_count));
            _count += chunk.Length;
        }
    }

    /// <summary>最近 <paramref name="samples"/> 个样本的副本（不足则全部），供判断松键前是否还有语音。</summary>
    public float[] CopyTail(int samples)
    {
        var (buffer, count) = Snapshot();
        var n = Math.Min(samples, count);
        return n <= 0 ? Array.Empty<float>() : buffer.AsSpan(count - n, n).ToArray();
    }

    /// <summary>当前已固化的样本游标。只应在 AsrPump 线程上读取。</summary>
    internal int CommittedSampleCount => _committedN;

    /// <summary>返回全量预览文本 = 已固化前缀 + 当前窗口的识别结果。只应在 AsrPump 线程上调用。</summary>
    public string Preview() => PreviewWithMetadata().Text;

    /// <summary>
    /// 带覆盖终点与前导静音裁剪的预览入口。只应在 AsrPump 线程上调用。
    /// <paramref name="trimSilenceStart"/>..<paramref name="trimSilenceEnd"/> 是调用方已证实全段静音的样本区间；
    /// 仅当 <c>trimSilenceStart &lt;= _committedN</c>（说明 <c>_committedN</c> 之前均已固化，且
    /// <c>_committedN..trimSilenceEnd</c> 严格位于纯静音段内）时才前移 <c>_committedN</c>，绝不会跳过任何未固化的语音。
    /// </summary>
    public PreviewOutcome PreviewWithMetadata(int? trimSilenceStart = null, int? trimSilenceEnd = null)
    {
        // 先失效缓存：本次推理若中途抛错或被中止，后续 CommitCachedPreview 不会误用陈旧结果。
        _lastPreviewFullText = "";
        _lastPreviewEndSample = 0;

        var (buffer, count) = Snapshot();
        if (trimSilenceStart is { } trimStart && trimSilenceEnd is { } trimEnd
            && trimStart <= _committedN && trimEnd > _committedN)
        {
            _committedN = Math.Min(trimEnd, count);
        }

        // 用 while 而不是 if：静音跳过或慢机积压可能使两次预览之间超过一个窗口。
        // 每轮切点严格大于 _committedN 且保留不超过 1/3 窗口（上限 3s）的尾段，循环必然终止。
        while (count - _committedN > _previewWindowSamples)
        {
            Roll(buffer, count);
        }
        var tail = buffer.AsSpan(_committedN, count - _committedN);
        var fullText = JoinSegmentTexts(_committedText, _engine.Recognize(tail));
        _lastPreviewFullText = fullText;
        _lastPreviewEndSample = count;
        return new PreviewOutcome(fullText, count);
    }

    /// <summary>
    /// 停顿持续达到句间固化阈值后调用：直接复用上一次停口收尾预览的结果，零推理成本把当前段
    /// 固化进 <see cref="_committedText"/> 并将 <see cref="_committedN"/> 推进到 <paramref name="expectedEndSample"/>。
    /// 只应在 AsrPump 线程上调用。
    /// </summary>
    public bool CommitCachedPreview(int expectedEndSample)
    {
        if (expectedEndSample <= _committedN
            || _lastPreviewEndSample != expectedEndSample
            || expectedEndSample - _committedN < PauseCommitMinimumSamples)
        {
            return false;
        }
        _committedText = _lastPreviewFullText;
        _committedN = expectedEndSample;
        _lastPreviewFullText = "";
        _lastPreviewEndSample = 0;
        return true;
    }

    /// <summary>
    /// 松手后调用：对完整音频重新整段识别。刻意不复用 Preview 的拼接结果——窗口边界处的固化
    /// 文本可能有接缝瑕疵，Finalize 产出的是要上屏的最终文本，必须整段重跑。只应在 AsrPump 线程上调用。
    /// </summary>
    public string Finalize()
    {
        var (buffer, count) = Snapshot();
        return _engine.Recognize(buffer.AsSpan(0, count));
    }

    /// <summary>终稿且启用 LLM 校对时调用：返回 1-best 文本与局部声学备选。</summary>
    public RecognitionResult FinalizeWithHints()
    {
        var (buffer, count) = Snapshot();
        return _engine.RecognizeWithHints(buffer.AsSpan(0, count));
    }

    /// <summary>把窗口前半段识别成文本固化，仅保留最近不超过 3s（或窗口 1/3）尾段，之后的预览不再重复识别已固化部分。</summary>
    private void Roll(float[] buffer, int count)
    {
        int retain = Math.Min(FallbackRetainSamples, _previewWindowSamples / 3);
        int advance = Math.Max(SeamStep, _previewWindowSamples - retain);
        int target = _committedN + advance;
        int radius = Math.Min(SeamSearchRadius, Math.Max(SeamStep, advance / 2));
        int cut = FindSeam(buffer, count, target, radius);
        if (cut <= _committedN) cut = Math.Min(count, target);
        var segment = buffer.AsSpan(_committedN, cut - _committedN);
        _committedText = JoinSegmentTexts(_committedText, _engine.Recognize(segment));
        _committedN = cut;
    }

    /// <summary>
    /// 拼接跨滚切或句间停顿固化的两段预览文本（对齐 macOS）：
    /// <see cref="TextPostprocessor"/> 会裁剪首尾空白，若前段末尾与后段开头均为 ASCII 词元
    /// （或英文句末标点后接 ASCII 词元），自动补一个半角空格避免英文单词粘连成 <c>helloworld</c>；
    /// 中文段落保持紧邻拼接。
    /// </summary>
    internal static string JoinSegmentTexts(string lhs, string rhs)
    {
        if (string.IsNullOrEmpty(lhs)) return rhs;
        if (string.IsNullOrEmpty(rhs)) return lhs;
        char last = lhs[^1];
        char first = rhs[0];
        bool needsSpace = (IsAsciiWordChar(last) && IsAsciiWordChar(first))
            || (IsAsciiPunctuationNeedingTrailingSpace(last) && IsAsciiWordChar(first));
        return needsSpace ? $"{lhs} {rhs}" : lhs + rhs;
    }

    private static bool IsAsciiWordChar(char c) =>
        (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    private static bool IsAsciiPunctuationNeedingTrailingSpace(char c) =>
        c is ',' or '.' or ';' or ':' or '!' or '?';

    /// <summary>在 target ± radius 内找能量（RMS）最低的一小段作为切点，尽量避免把一个字切在正中间。</summary>
    private static int FindSeam(float[] buffer, int count, int target, int radius)
    {
        int lo = Math.Max(0, target - radius);
        int hi = Math.Min(count, target + radius);
        int span = (hi - lo) / SeamStep * SeamStep;
        if (span <= 0) return target;

        float bestEnergy = float.MaxValue;
        int bestOffset = 0;
        for (int offset = 0; offset < span; offset += SeamStep)
        {
            float sum = 0;
            for (int i = 0; i < SeamStep; i++)
            {
                float sample = buffer[lo + offset + i];
                sum += sample * sample;
            }
            float energy = sum / SeamStep;
            if (energy < bestEnergy)
            {
                bestEnergy = energy;
                bestOffset = offset;
            }
        }
        return lo + bestOffset;
    }

    /// <summary>必须在持有 <see cref="_lock"/> 时调用。按需把 <see cref="_buffer"/> 换成一个更大的
    /// 新数组（旧数组内容原样拷贝到新数组前缀，旧数组本身不再被 <see cref="_buffer"/> 引用，
    /// 但仍可能被并发读者的快照持有——绝不就地修改旧数组，见类文档）。</summary>
    private void EnsureCapacityLocked(int minCapacity)
    {
        if (_buffer.Length >= minCapacity) return;
        int newCapacity = Math.Max(minCapacity, Math.Max(_buffer.Length * 2, 16384));
        var grown = new float[newCapacity];
        Array.Copy(_buffer, grown, _count);
        _buffer = grown;
    }

    private (float[] Buffer, int Count) Snapshot()
    {
        lock (_lock) return (_buffer, _count);
    }
}
