using System;
using System.Linq;
using VoiceTyper.Core;
using VoiceTyper.Support;
using VoiceTyper.UI;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>HUD 预览文本排版、滚动检测、宽度档位、插入点方向锁定与文案格式化（纯逻辑，可脱离 GDI+ 单测）。</summary>
public class HudTextLayoutTests
{
    private static float Measure(string s) => s.Length * 10f;

    [Fact]
    public void ShortText_FitsOnOneLine_Untouched_AndDoesNotScroll()
    {
        var (lines, didScroll) = HudTextLayout.LastLinesWithScroll("你好世界", 2, 100, Measure);
        Assert.Equal(new[] { "你好世界" }, lines);
        Assert.False(didScroll);
    }

    [Fact]
    public void TextThatNeedsTwoLines_IsWrapped_WithoutEllipsis()
    {
        var (lines, didScroll) = HudTextLayout.LastLinesWithScroll("一二三四五六七八九十甲乙", 2, 100, Measure);
        Assert.Equal(new[] { "一二三四五六七八九十", "甲乙" }, lines);
        Assert.False(didScroll);
    }

    /// <summary>超过行数上限时只显示最后几行：最新说的话一定在，显示的是从某一行行首开始的原文后缀，并标记 DidScroll。</summary>
    [Fact]
    public void Overflow_KeepsTheLastWholeLines_AndMarksDidScroll()
    {
        var text = new string('字', 5) + "0123456789" + "abcdefghij"; // 全文排成三行：字×5 / 数字 / 字母
        var (lines, didScroll) = HudTextLayout.LastLinesWithScroll(text, 2, 100, Measure);
        Assert.Equal(new[] { "0123456789", "abcdefghij" }, lines);
        Assert.True(didScroll);
    }

    /// <summary>按整行滚动：逐字增长时，显示窗口的起点只会落在行首（这里每行 10 个字），
    /// 第四行出现的同时第一行整行消失，而不是每来一个字所有行都往前挪一格。</summary>
    [Fact]
    public void Overflow_ScrollsByWholeLines()
    {
        var source = "";
        for (var i = 0; i < 50; i++) source += (char)('一' + i);
        for (var n = 1; n <= source.Length; n++)
        {
            var prefix = source[..n];
            var lines = HudTextLayout.LastLines(prefix, 3, 100, Measure);
            var shown = string.Concat(lines);
            Assert.EndsWith(shown, prefix);
            Assert.Equal(0, (prefix.Length - shown.Length) % 10);
        }
        Assert.Equal(new[] { source[10..20], source[20..30], source[30..31] }, HudTextLayout.LastLines(source[..31], 3, 100, Measure));
    }

    [Fact]
    public void NewlinesAreFlattened()
    {
        Assert.Equal(new[] { "你好 世界" }, HudTextLayout.LastLines("你好\n世界", 2, 200, Measure));
    }

    /// <summary>中英混排时英文单词整体换到下一行，而不是 "rev" / "iew" 各占一行；行首不留空格。</summary>
    [Fact]
    public void EnglishWordsAreNotSplit_AndLinesConcatenateToOriginal()
    {
        const string text = "今天我们 review 一下代码";
        var lines = HudTextLayout.LastLines(text, 3, 100, Measure);
        Assert.Equal(new[] { "今天我们 ", "review 一下代", "码" }, lines);
        Assert.Equal(text, string.Concat(lines));
        Assert.All(lines, l => Assert.False(l.StartsWith(' ')));
        Assert.All(lines, l => Assert.True(Measure(l.TrimEnd()) <= 100));
    }

    [Fact]
    public void PunctuationDoesNotStartALine()
    {
        var lines = HudTextLayout.LastLines("一二三四五六七八九十，好", 2, 100, Measure);
        Assert.Equal(new[] { "一二三四五六七八九", "十，好" }, lines);
    }

    /// <summary>一个词比整行还宽（长网址、长串数字）时只能逐字符断，不能卡死或溢出。</summary>
    [Fact]
    public void WordWiderThanLine_FallsBackToCharacterBreaks()
    {
        var lines = HudTextLayout.LastLines("abcdefghijklmnopqrstuvwxyz", 3, 100, Measure);
        Assert.Equal(new[] { "abcdefghij", "klmnopqrst", "uvwxyz" }, lines);
    }

    // ─── 宽度档位与单行确认收束 ────────────────────────────────────

    [Theory]
    [InlineData(160f, 0f, 0, nameof(HudPlacement.BottomCenter), 196)]   // 状态行很短：起步小胶囊
    [InlineData(230f, 0f, 0, nameof(HudPlacement.BottomCenter), 230)]   // 状态行带键帽：按实测放宽
    [InlineData(340f, 0f, 0, nameof(HudPlacement.BottomCenter), 280)]   // 再长也不超出紧凑上限
    [InlineData(200f, 260f, 0, nameof(HudPlacement.BottomCenter), 380)] // 短预览：展到短句舒适宽 380
    [InlineData(200f, 381f, 0, nameof(HudPlacement.BottomCenter), 540)] // 长预览：跳到常规最宽 540
    [InlineData(200f, 381f, 0, nameof(HudPlacement.NearCursor), 420)]   // 跟随光标长预览：限缩到 420
    [InlineData(200f, 0f, 540, nameof(HudPlacement.BottomCenter), 540)] // 只增不减：预览变短或清空也不回缩
    public void ChooseWidth_FollowsContent_AndRespectsPlacementCap(
        float status, float preview, int floor, string placementName, int expected)
    {
        var placement = Enum.Parse<HudPlacement>(placementName);
        Assert.Equal(expected, HudTextLayout.ChooseWidth(status, preview, floor, placement));
    }

    [Fact]
    public void ChooseTransientCompactWidth_ContractsToSleekPill()
    {
        Assert.Equal(HudTextLayout.TransientCompactMinWidth, HudTextLayout.ChooseTransientCompactWidth(90f));
        Assert.Equal(168, HudTextLayout.ChooseTransientCompactWidth(167.2f));
        Assert.Equal(HudTextLayout.TransientCompactMaxWidth, HudTextLayout.ChooseTransientCompactWidth(500f));
    }

    // ─── 插入点方向锁定 ────────────────────────────────────────────

    [Fact]
    public void CaretPlacement_LocksAboveWhenBelowCannotFitThreeLines()
    {
        // 工作区 0..800，插入点在 y=700..718：下方仅剩 58px 装不下 104px 三行预留高，上方充裕 → 锁定 Above。
        var placement = HudTextLayout.ChooseCaretPlacement(
            caretTop: 700, caretBottom: 718, reservedHeight: 104,
            workTop: 0, workBottom: 800, gap: 8, margin: 16);
        Assert.Equal(HudCaretPlacement.Above, placement);

        // 锁定 Above 时，无论高 40 还是 104，底边都钉死在 caretTop - gap = 692。
        var compactTop = HudTextLayout.ResolveNearCaretTop(700, 718, 40, placement, 8);
        var tallTop = HudTextLayout.ResolveNearCaretTop(700, 718, 104, placement, 8);
        Assert.Equal(692, compactTop + 40);
        Assert.Equal(692, tallTop + 104);
    }

    [Fact]
    public void CaretPlacement_LocksBelowWhenBelowHasEnoughRoom()
    {
        var placement = HudTextLayout.ChooseCaretPlacement(
            caretTop: 300, caretBottom: 318, reservedHeight: 104,
            workTop: 0, workBottom: 800, gap: 8, margin: 16);
        Assert.Equal(HudCaretPlacement.Below, placement);

        // 锁定 Below 时，无论高 40 还是 104，顶边都钉死在 caretBottom + gap = 326。
        var compactTop = HudTextLayout.ResolveNearCaretTop(300, 318, 40, placement, 8);
        var tallTop = HudTextLayout.ResolveNearCaretTop(300, 318, 104, placement, 8);
        Assert.Equal(326, compactTop);
        Assert.Equal(326, tallTop);
    }

    // ─── 按需设备名格式化 ──────────────────────────────────────────

    [Fact]
    public void DeviceNameShownOnlyOnAutoSwitchOrWarning()
    {
        Assert.Equal(L10n.T("录音中"), HudTextLayout.FormatRecordingStatus("Realtek Microphone", switchedByAuto: false));

        var autoSwitched = HudTextLayout.FormatRecordingStatus("Realtek Microphone", switchedByAuto: true);
        Assert.Contains("Realtek Micr…", autoSwitched);

        var warning = HudTextLayout.FormatWarningStatus("没有检测到声音", "USB Audio Device Pro");
        Assert.Contains("没有检测到声音", warning);
        Assert.Contains("USB Audio De…", warning);
    }
}

public class HudTextLayoutPerformanceTests
{

    [Fact]
    public void RepeatedPrefixesMeasureEachDistinctCharacterOnceAndRespectDpiReset()
    {
        int calls = 0;
        float Measure(string _) { calls++; return 10; }
        var cache = new PreviewMeasurements();
        string input = new string(Enumerable.Range(0x4E00, 1000).Select(n => (char)n).ToArray());
        for (int i = 20; i <= input.Length; i += 20)
        {
            var actual = HudTextLayout.LastLinesWithScroll(input[..i], 3, 300, Measure, cache);
            Assert.Equal(HudTextLayout.LastLines(input[..i], 3, 300, _ => 10), actual.Lines);
            Assert.Equal(i > 90, actual.DidScroll);
        }
        Assert.Equal(1000, calls);
        cache.Clear();
        Assert.Equal(new[] { "改写", "完成" }, HudTextLayout.LastLinesWithScroll("改写完成", 3, 40, _ => 20, cache).Lines);
        for (int i = 0; i < 5000; i++) cache.Width((char)i, Measure);
        Assert.InRange(cache.Count, 1, 2048);
    }

    [Fact]
    public void VeryNarrowLinesKeepSurrogatePairsIntact()
    {
        Assert.Equal(new[] { "😀", "字" }, HudTextLayout.LastLines("😀字", 2, 4, _ => 10));
    }
}
