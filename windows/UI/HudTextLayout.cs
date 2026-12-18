using System;
using System.Collections.Generic;
using VoiceTyper.Core;
using VoiceTyper.Support;

namespace VoiceTyper.UI;

/// <summary>同一浮窗、字体与 DPI 内复用测宽结果。只缓存单个字符的宽度，不留整句。</summary>
internal sealed class PreviewMeasurements
{
    private const int Capacity = 2048;
    private readonly Dictionary<char, float> _widths = new();

    public float Width(char ch, Func<string, float> measure)
    {
        if (_widths.TryGetValue(ch, out float value)) return value;
        value = measure(ch.ToString());
        if (_widths.Count < Capacity) _widths.Add(ch, value);
        return value;
    }

    public void Clear() => _widths.Clear();
    internal int Count => _widths.Count;
}

/// <summary>HUD 顶部行右侧的 Fluent 键帽提示，例如 <c>[Right Ctrl] 跳过</c>、<c>[Right Ctrl] 结束</c>。</summary>
internal readonly record struct HudShortcutBadge(string Key, string Action);

/// <summary>跟随插入点时锁定的展开方向。</summary>
internal enum HudCaretPlacement
{
    Below,
    Above,
}

/// <summary>
/// HUD 预览文本的排版、宽度档位、插入点方向锁定与文案格式化（纯逻辑，测量函数由调用方注入，可脱离 GDI+ 单测）。
/// 对应 macOS 的 <c>RecordingHUDLayout.swift</c>。
/// </summary>
internal static class HudTextLayout
{
    /// <summary>录音 / 识别紧凑态宽度（@96DPI）：起步轻巧 Fluent 圆角条，带键帽、选区摘要或英文复合状态时放宽至多 340。</summary>
    public const int CompactMinWidth = 196;
    public const int CompactMaxWidth = 340;
    /// <summary>单行确认提示（「已输入」「已取消」等）紧凑宽度范围（@96DPI）。</summary>
    public const int TransientCompactMinWidth = 128;
    public const int TransientCompactMaxWidth = 340;
    /// <summary>展开态短句档位：首段短预览平滑展到舒适阅读宽，不一步拉满。</summary>
    public const int ExpandedShortWidth = 380;
    /// <summary>展开态最宽档（约 36 个汉字一行，中文舒适行长），之后按整行滚动换行。</summary>
    public const int MaxWidth = 540;
    /// <summary>跟随光标 / 插入点模式下的最大宽度：收窄宽度减少对光标下方正文/代码的遮挡。</summary>
    public const int NearCursorMaxWidth = 420;

    /// <summary>按落点返回允许的最大逻辑宽度（@96DPI）。</summary>
    public static int MaxWidthForPlacement(HudPlacement placement) =>
        placement == HudPlacement.NearCursor ? NearCursorMaxWidth : MaxWidth;

    /// <summary>
    /// 选浮窗宽度（@96DPI，未做屏幕夹逼）：
    /// - 无预览：取紧凑范围（196…280）；
    /// - 有短预览（单行放得进 <see cref="ExpandedShortWidth"/>）：展到 380；
    /// - 有长预览：跳到上限（常规 540 / NearCursor 420），之后换行。
    /// 结果不小于 <paramref name="floor"/>——单次听写期间宽度只增不减。
    /// </summary>
    public static int ChooseWidth(
        float statusRowWidth,
        float previewLineWidth,
        int floor,
        HudPlacement placement = HudPlacement.BottomCenter)
    {
        var compact = Math.Clamp((int)Math.Ceiling(statusRowWidth), CompactMinWidth, CompactMaxWidth);
        int target;
        if (previewLineWidth <= 0f)
        {
            target = compact;
        }
        else
        {
            var maxW = MaxWidthForPlacement(placement);
            var shortTarget = Math.Min(Math.Max(ExpandedShortWidth, compact), maxW);
            target = previewLineWidth <= shortTarget ? shortTarget : maxW;
        }
        return Math.Max(target, floor);
    }

    /// <summary>单行一次性确认提示（「已输入」「已取消」等）的紧凑宽度（@96DPI），不继承展开态宽度。</summary>
    public static int ChooseTransientCompactWidth(float statusRowWidth) =>
        Math.Clamp((int)Math.Ceiling(statusRowWidth), TransientCompactMinWidth, TransientCompactMaxWidth);

    /// <summary>
    /// 浮窗出现时按三行预留高度决定落在插入点下方还是上方：
    /// 优先下方（不挡住正在输入的行）；下方装不下预留高度且上方装得下则翻到上方；
    /// 两侧都装不下完整三行时选剩余空间更大的一侧。
    /// </summary>
    public static HudCaretPlacement ChooseCaretPlacement(
        int caretTop,
        int caretBottom,
        int reservedHeight,
        int workTop,
        int workBottom,
        int gap,
        int margin)
    {
        var roomBelow = (workBottom - margin) - (caretBottom + gap);
        if (roomBelow >= reservedHeight) return HudCaretPlacement.Below;
        var roomAbove = (caretTop - gap) - (workTop + margin);
        if (roomAbove >= reservedHeight) return HudCaretPlacement.Above;
        return roomBelow >= roomAbove ? HudCaretPlacement.Below : HudCaretPlacement.Above;
    }

    /// <summary>按已锁定的 <paramref name="placement"/> 计算窗口上边 Y（屏幕坐标系，Y 向下）。</summary>
    public static int ResolveNearCaretTop(int caretTop, int caretBottom, int height, HudCaretPlacement placement, int gap) =>
        placement == HudCaretPlacement.Below
            ? caretBottom + gap
            : caretTop - gap - height;

    /// <summary>
    /// 把 <paramref name="text"/> 从头按词换行，超过 <paramref name="maxLines"/> 行时只返回最后 <paramref name="maxLines"/> 行，
    /// 并报告是否发生了顶部滚出（<c>DidScroll</c>，用于启用顶部渐隐）。
    /// </summary>
    public static (string[] Lines, bool DidScroll) LastLinesWithScroll(
        string text, int maxLines, float maxWidth, Func<string, float> measure, PreviewMeasurements? measurements = null)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLines < 1 || maxWidth <= 0)
        {
            return (Array.Empty<string>(), false);
        }

        text = text.Trim().Replace('\r', ' ').Replace('\n', ' ');

        var cache = measurements ?? new PreviewMeasurements();
        return Wrap(text, maxWidth, Math.Min(maxLines, text.Length), ch => cache.Width(ch, measure));
    }

    /// <summary>兼容既有调用与测试：只返回最后 <paramref name="maxLines"/> 行。</summary>
    public static string[] LastLines(string text, int maxLines, float maxWidth, Func<string, float> measure) =>
        LastLinesWithScroll(text, maxLines, maxWidth, measure).Lines;

    /// <summary>
    /// 贪心折行，与 macOS 标签的按词换行一致：英文单词、数字、网址这类连续的非中日韩字符不从中间断开，
    /// 只在空格之后或中日韩字符两侧断；一个词比整行还宽时才退回逐字符断。
    /// </summary>
    private static (string[] Lines, bool DidScroll) Wrap(string text, float maxWidth, int maxLines, Func<char, float> charWidth)
    {
        // 仅物化可见行，保留从段首确定的换行边界。预览回改时重新分行。
        var ranges = new Queue<Range>(maxLines);
        bool didScroll = false;
        void Push(Range range)
        {
            if (ranges.Count == maxLines)
            {
                ranges.Dequeue();
                didScroll = true;
            }
            ranges.Enqueue(range);
        }
        int start = 0;
        int lastBreak = -1;
        float lineWidth = 0;
        int i = 0;
        while (i < text.Length)
        {
            if (i > start && CanBreakBefore(text, i)) lastBreak = i;
            lineWidth += charWidth(text[i]);
            if (i > start && lineWidth > maxWidth)
            {
                int cut = lastBreak > start ? lastBreak : i;
                if (cut == i && char.IsLowSurrogate(text[i]))
                    cut = i - 1 > start ? i - 1 : i + 1;
                Push(start..cut);
                while (cut < text.Length && text[cut] == ' ') cut++;
                start = cut;
                lastBreak = -1;
                lineWidth = 0;
                i = start;
                continue;
            }
            i++;
        }
        if (start < text.Length) Push(start..text.Length);
        var lines = new string[ranges.Count];
        for (int n = 0; n < lines.Length; n++) lines[n] = text[ranges.Dequeue()];
        return (lines, didScroll);
    }

    /// <summary>不出现在行首的句读：中文与英文的点号、闭括号。</summary>
    private const string NoLineStartChars = "，。、；：？！）」』》】〉…,.;:!?)]}%";

    /// <summary>能否在 <c>text[i - 1]</c> 与 <c>text[i]</c> 之间换行。</summary>
    private static bool CanBreakBefore(string text, int i)
    {
        char prev = text[i - 1], cur = text[i];
        if (char.IsLowSurrogate(cur)) return false;
        if (cur == ' ' || NoLineStartChars.Contains(cur)) return false;
        return prev == ' ' || IsCjk(prev) || IsCjk(cur);
    }

    /// <summary>中日韩文字与全角符号（U+2E80 起，含假名、谚文与全角标点）：字与字之间都能断行。</summary>
    private static bool IsCjk(char c) => c >= '⺀' && !char.IsSurrogate(c);

    /// <summary>设备名的显示上限，超出截断。</summary>
    public const int InputDeviceNameLimit = 12;

    public static string TruncateDeviceName(string name)
    {
        var trimmed = (name ?? "").Trim();
        return trimmed.Length <= InputDeviceNameLimit ? trimmed : trimmed[..InputDeviceNameLimit].TrimEnd() + "…";
    }

    /// <summary>录音状态行文案：常规默认输入不常驻设备名，仅蓝牙自动切换内置麦时开头短暂展示。</summary>
    public static string FormatRecordingStatus(string? inputDeviceName, bool switchedByAuto)
    {
        if (!switchedByAuto || string.IsNullOrWhiteSpace(inputDeviceName))
        {
            return L10n.T("录音中");
        }
        return L10n.T("录音中") + " · " + TruncateDeviceName(inputDeviceName);
    }

    /// <summary>录音期警告闪现附加当前实际设备名线索，便于第一时间排查静音麦克风。</summary>
    public static string FormatWarningStatus(string? message, string? inputDeviceName)
    {
        var baseText = string.IsNullOrWhiteSpace(message) ? L10n.T("识别提示") : message!;
        if (string.IsNullOrWhiteSpace(inputDeviceName)) return baseText;
        var shortened = TruncateDeviceName(inputDeviceName!);
        return baseText.Contains(shortened, StringComparison.Ordinal) ? baseText : baseText + " · " + shortened;
    }

    /// <summary>把音量（线性 RMS）映射到 0…1 的条高：−50 dBFS 以下为 0，0 dBFS 为 1。
    /// 与 <see cref="MicTestPanel"/> 共用标尺，保持行为不变。</summary>
    public static float LevelToBarHeight(float rms)
    {
        if (!(rms > 1e-5f)) return 0;
        var db = 20 * MathF.Log10(rms);
        return Math.Clamp((db + 50f) / 50f, 0f, 1f);
    }
}
