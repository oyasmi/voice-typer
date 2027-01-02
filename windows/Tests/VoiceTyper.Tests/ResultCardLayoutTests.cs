using System.Linq;
using VoiceTyper.Core;
using VoiceTyper.UI;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 只读解读结果浮卡纯逻辑排版与 Fluent 覆盖式胶囊滚动条数学模型测试（零 WinForms/STA 依赖）。
/// </summary>
public class ResultCardLayoutTests
{
    [Fact]
    public void PreferredWidth_ThreeTiersAndNearCursorAllowance()
    {
        Assert.Equal(
            ResultCardLayout.ShortWidthDip,
            ResultCardLayout.PreferredWidthDip("请求触发频率限制，请等待 30 秒重试。", HudPlacement.BottomCenter));

        string medium = string.Concat(Enumerable.Repeat("这是一段中等长度的解读说明，", 6));
        Assert.Equal(
            ResultCardLayout.MediumWidthDip,
            ResultCardLayout.PreferredWidthDip(medium, HudPlacement.BottomCenter));

        Assert.Equal(
            ResultCardLayout.MediumWidthDip,
            ResultCardLayout.PreferredWidthDip("第一行说明\n第二行说明", HudPlacement.BottomCenter));

        string longText = string.Concat(Enumerable.Repeat("这是一段较长的结构化解读结果内容，", 16));
        Assert.Equal(
            ResultCardLayout.MaxWidthDip,
            ResultCardLayout.PreferredWidthDip(longText, HudPlacement.BottomCenter));
        Assert.Equal(
            ResultCardLayout.NearCursorMaxWidthDip,
            ResultCardLayout.PreferredWidthDip(longText, HudPlacement.NearCursor));
    }

    [Fact]
    public void ClampCardWidth_RespectsScreenRatioAndCap()
    {
        Assert.Equal(640, ResultCardLayout.ClampCardWidthDip(640, HudPlacement.BottomCenter, 1920));
        Assert.Equal(560, ResultCardLayout.ClampCardWidthDip(640, HudPlacement.NearCursor, 1920));
        // 窄屏按 56% 夹逼
        Assert.Equal(448, ResultCardLayout.ClampCardWidthDip(640, HudPlacement.BottomCenter, 800));
        // 屏幕宽度未知时按档位封顶
        Assert.Equal(640, ResultCardLayout.ClampCardWidthDip(700, HudPlacement.BottomCenter, 0));
    }

    [Fact]
    public void MaxBodyHeight_ScalesWithScreenAndProtectsTinyScreen()
    {
        Assert.Equal(ResultCardLayout.DefaultMaxBodyHeightDip, ResultCardLayout.MaxBodyHeightDip(0));

        // 1080p @ 100%（工作区高 1032 DIP）远高于旧 228 DIP 上限
        int h1080 = ResultCardLayout.MaxBodyHeightDip(1032);
        Assert.True(h1080 > 400 && h1080 <= ResultCardLayout.MaxBodyHeightCapDip);

        // 1440p 封顶 560 DIP
        Assert.Equal(ResultCardLayout.MaxBodyHeightCapDip, ResultCardLayout.MaxBodyHeightDip(1392));

        // 1080p @ 150%（工作区逻辑高 688 DIP）保底 280 DIP
        Assert.Equal(ResultCardLayout.MinMaxBodyHeightCapDip, ResultCardLayout.MaxBodyHeightDip(688));

        // 极端矮屏不得越出屏幕上下安全边距
        int tiny = ResultCardLayout.MaxBodyHeightDip(300);
        Assert.True(tiny + ResultCardLayout.ChromeHeightDip <= 300 - ResultCardLayout.ScreenMarginDip * 2);
    }

    [Fact]
    public void ResolveBodyHeight_DetectsOverflowCleanly()
    {
        var (shortH, shortOver) = ResultCardLayout.ResolveBodyHeight(30, 52, 440);
        Assert.Equal(52, shortH);
        Assert.False(shortOver);

        var (exactH, exactOver) = ResultCardLayout.ResolveBodyHeight(440, 52, 440);
        Assert.Equal(440, exactH);
        Assert.False(exactOver);

        var (longH, longOver) = ResultCardLayout.ResolveBodyHeight(680, 52, 440);
        Assert.Equal(440, longH);
        Assert.True(longOver);
    }

    [Fact]
    public void ResolveNearCursorTop_FlipsAboveCursorNearBottomOfScreen()
    {
        // 光标在屏幕上半区：优先放光标下方
        int below = ResultCardLayout.ResolveNearCursorTop(
            cursorY: 200,
            cardHeight: 360,
            workTop: 0,
            workBottom: 1032,
            cursorGap: 20,
            screenMargin: 16);
        Assert.Equal(220, below);

        // 光标在屏幕下半区：下方放不下 400px 高卡，自动翻转到光标上方不遮挡原文
        int above = ResultCardLayout.ResolveNearCursorTop(
            cursorY: 880,
            cardHeight: 400,
            workTop: 0,
            workBottom: 1032,
            cursorGap: 20,
            screenMargin: 16);
        Assert.Equal(880 - 20 - 400, above);
    }

    [Fact]
    public void ScrollBarMath_HidesWhenNoOverflowAndComputesProportion()
    {
        var hidden = FluentScrollBarMath.Compute(
            trackHeight: 300,
            viewportHeight: 300,
            contentHeight: 280,
            scrollPos: 0,
            minThumbHeight: 28,
            trackInset: 2);
        Assert.False(hidden.IsVisible);
        Assert.Equal(0, hidden.MaxScroll);

        // 内容高为视口 2 倍：滑块高约可用轨道一半；顶部/中点/底部严格对齐
        var top = FluentScrollBarMath.Compute(304, 200, 400, scrollPos: 0, minThumbHeight: 28, trackInset: 2);
        Assert.True(top.IsVisible);
        Assert.Equal(200, top.MaxScroll);
        Assert.Equal(150, top.ThumbHeight);
        Assert.Equal(2, top.ThumbTop);

        var bottom = FluentScrollBarMath.Compute(304, 200, 400, scrollPos: 200, minThumbHeight: 28, trackInset: 2);
        Assert.Equal(2 + 150, bottom.ThumbTop);

        // 极长文本下保底最小滑块高度
        var veryLong = FluentScrollBarMath.Compute(304, 200, 20_000, scrollPos: 0, minThumbHeight: 28, trackInset: 2);
        Assert.Equal(28, veryLong.ThumbHeight);
    }

    [Fact]
    public void ScrollBarMath_DragAndTrackClickMapAccuratelyAndClamp()
    {
        // usableTrack = 300, thumbHeight = 150 -> travel = 150, maxScroll = 300 (2px 文档 / 1px 拖拽)
        int dragged = FluentScrollBarMath.ScrollPosFromDragDelta(
            dragStartScrollPos: 40,
            deltaY: 50,
            trackHeight: 304,
            thumbHeight: 150,
            maxScroll: 300,
            trackInset: 2);
        Assert.Equal(140, dragged);

        // 拖超边界必须夹逼到 [0, maxScroll]
        Assert.Equal(0, FluentScrollBarMath.ScrollPosFromDragDelta(20, -200, 304, 150, 300, 2));
        Assert.Equal(300, FluentScrollBarMath.ScrollPosFromDragDelta(200, 500, 304, 150, 300, 2));

        // 点击轨道中心应定位到 50% 滚动位置
        int midClick = FluentScrollBarMath.ScrollPosFromTrackClick(
            clickY: 152,
            trackHeight: 304,
            thumbHeight: 150,
            maxScroll: 300,
            trackInset: 2);
        Assert.Equal(150, midClick);
    }

    [Theory]
    [InlineData(1.0f)]
    [InlineData(1.5f)]
    [InlineData(2.5f)]
    public void FooterPreservesPrimaryBeforeSecondaryAndCount(float scale)
    {
        (bool, bool) Fit(float width) => ResultCardLayout.FitFooter(
            width * scale, 120 * scale, 102 * scale, 55 * scale, 8 * scale);
        Assert.Equal((true, true), Fit(285));
        Assert.Equal((true, false), Fit(270));
        Assert.Equal((false, false), Fit(160));
    }

    [Fact]
    public void ShouldFollowMouseFallback_RejectsSecondaryScreenMouseDrift()
    {
        // 同屏允许跟随鼠标
        Assert.True(ResultCardLayout.ShouldFollowMouseFallback(@"\\.\DISPLAY1", @"\\.\DISPLAY1"));
        Assert.True(ResultCardLayout.ShouldFollowMouseFallback(@"\\.\display1", @"\\.\DISPLAY1"));
        // 无法取得前台窗口屏幕时兜底允许
        Assert.True(ResultCardLayout.ShouldFollowMouseFallback(null, @"\\.\DISPLAY2"));
        Assert.True(ResultCardLayout.ShouldFollowMouseFallback("", @"\\.\DISPLAY2"));
        // 鼠标位于非焦点副屏时禁止跨屏漂移
        Assert.False(ResultCardLayout.ShouldFollowMouseFallback(@"\\.\DISPLAY1", @"\\.\DISPLAY2"));
    }
}
