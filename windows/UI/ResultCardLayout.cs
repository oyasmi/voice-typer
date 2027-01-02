using System;
using VoiceTyper.Core;

namespace VoiceTyper.UI;

/// <summary>
/// 改写与回复结果卡片的纯逻辑排版计算（与 macOS <c>ResultCardController</c> 保持规则一致）：
/// - 三档自适应宽度（460 / 560 / 640 DIP，NearCursor 放宽至 560 DIP 不被过程态 420 DIP 砍窄）；
/// - 按目标屏幕工作区高度动态计算正文上限（约 52% 屏高，夹逼在 280…560 DIP，并受极端矮屏安全区约束）；
/// - NearCursor 模式下按卡片总高自动判定落在光标下方还是上方，避免高卡片被顶回盖住原文。
/// 纯函数无 GDI+/WinForms 依赖，可在非 STA 环境全量单测。
/// </summary>
internal static class ResultCardLayout
{
    // 先保留主要操作，再保留关闭提示，最后才显示字数。
    public static (bool ShowClose, bool ShowCount) FitFooter(
        float available, float primary, float close, float count, float gap)
    {
        bool showClose = primary + close <= available;
        return (showClose, primary + (showClose ? close : 0) + gap + count <= available);
    }

    public const int MinWidthDip = 440;
    public const int ShortWidthDip = 460;
    public const int MediumWidthDip = 560;
    public const int MaxWidthDip = 640;
    public const int NearCursorMaxWidthDip = 560;
    public const double MaxScreenWidthRatio = 0.56;

    public const int MinBodyHeightDip = 52;
    public const int DefaultMaxBodyHeightDip = 440;
    public const int MinMaxBodyHeightCapDip = 280;
    public const int MaxBodyHeightCapDip = 560;
    public const double MaxScreenHeightRatio = 0.52;

    public const int PaddingHorizontalDip = 16;
    public const int PaddingVerticalDip = 14;
    public const int HeaderHeightDip = 28;
    public const int FooterHeightDip = 24;
    public const int SectionGapDip = 10;
    public const int BottomInsetDip = 20;
    public const int ScreenMarginDip = 16;
    public const int CursorGapDip = 20;

    /// <summary>除正文阅读容器外的垂直装饰总高（上下内边距 + 头栏 + 底栏 + 两处段间距）。</summary>
    public const int ChromeHeightDip =
        PaddingVerticalDip * 2 + HeaderHeightDip + SectionGapDip * 2 + FooterHeightDip;

    public static int MaxWidthForPlacement(HudPlacement placement) =>
        placement == HudPlacement.NearCursor ? NearCursorMaxWidthDip : MaxWidthDip;

    /// <summary>三档自适应逻辑宽度（DIP，未做屏幕宽度夹逼）。</summary>
    public static int PreferredWidthDip(string text, HudPlacement placement)
    {
        int cap = MaxWidthForPlacement(placement);
        if (string.IsNullOrEmpty(text))
        {
            return Math.Min(Math.Max(MinWidthDip, ShortWidthDip), cap);
        }

        int newlineCount = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') newlineCount++;
        }

        if (text.Length > 180 || newlineCount >= 4)
        {
            return cap;
        }
        if (text.Length > 50 || newlineCount >= 1)
        {
            return Math.Min(MediumWidthDip, cap);
        }
        return Math.Min(Math.Max(MinWidthDip, ShortWidthDip), cap);
    }

    /// <summary>将期望逻辑宽度夹逼在目标屏幕工作区安全范围内（DIP）。</summary>
    public static int ClampCardWidthDip(int requestedWidthDip, HudPlacement placement, int screenWorkWidthDip)
    {
        int cap = MaxWidthForPlacement(placement);
        if (screenWorkWidthDip <= 0)
        {
            return Math.Min(requestedWidthDip, cap);
        }
        int available = Math.Max(240, screenWorkWidthDip - ScreenMarginDip * 2);
        int maxAllowed = Math.Min(cap, Math.Min((int)Math.Floor(screenWorkWidthDip * MaxScreenWidthRatio), available));
        return Math.Min(requestedWidthDip, Math.Max(240, maxAllowed));
    }

    /// <summary>按屏幕工作区高度动态计算正文阅读容器最大高度（DIP）。</summary>
    public static int MaxBodyHeightDip(int screenWorkHeightDip)
    {
        if (screenWorkHeightDip <= 0)
        {
            return DefaultMaxBodyHeightDip;
        }
        int ratioBudget = (int)Math.Floor(screenWorkHeightDip * MaxScreenHeightRatio) - ChromeHeightDip;
        int preferredCap = Math.Clamp(ratioBudget, MinMaxBodyHeightCapDip, MaxBodyHeightCapDip);
        int screenSafetyCap = Math.Max(
            MinBodyHeightDip,
            screenWorkHeightDip - ScreenMarginDip * 2 - ChromeHeightDip);
        return Math.Min(preferredCap, screenSafetyCap);
    }

    /// <summary>根据期望正文高度与动态上限，计算最终正文高度与是否溢出需要滚动。</summary>
    public static (int HeightPx, bool DidOverflow) ResolveBodyHeight(int neededHeightPx, int minHeightPx, int maxHeightPx)
    {
        int clampedMax = Math.Max(minHeightPx, maxHeightPx);
        bool didOverflow = neededHeightPx > clampedMax;
        int height = Math.Clamp(neededHeightPx, minHeightPx, clampedMax);
        return (height, didOverflow);
    }

    /// <summary>
    /// NearCursor 模式下计算卡片左上角 Y（屏幕像素，Y 向下）：
    /// 优先落光标下方；下方装不下且上方剩余空间更大时自动翻转至光标上方，最后夹逼到工作区安全区。
    /// </summary>
    public static int ResolveNearCursorTop(
        int cursorY,
        int cardHeight,
        int workTop,
        int workBottom,
        int cursorGap,
        int screenMargin)
    {
        var placement = HudTextLayout.ChooseCaretPlacement(
            cursorY,
            cursorY,
            cardHeight,
            workTop,
            workBottom,
            cursorGap,
            screenMargin);
        int desiredTop = HudTextLayout.ResolveNearCaretTop(cursorY, cursorY, cardHeight, placement, cursorGap);
        int minTop = workTop + screenMargin;
        int maxTop = Math.Max(minTop, workBottom - cardHeight - screenMargin);
        return Math.Clamp(desiredTop, minTop, maxTop);
    }

    /// <summary>
    /// 多屏 NearCursor 回退判定：取不到文本插入点而回退鼠标坐标时，仅当鼠标与前台焦点窗口位于同一显示器
    /// （或无法取得前台窗口所在显示器）时才跟随鼠标；否则回退前台焦点窗口所在屏工作区底部居中，防止跨屏漂移。
    /// </summary>
    public static bool ShouldFollowMouseFallback(string? foregroundScreenDeviceName, string? cursorScreenDeviceName)
    {
        if (string.IsNullOrEmpty(foregroundScreenDeviceName)) return true;
        return string.Equals(foregroundScreenDeviceName, cursorScreenDeviceName, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Windows Fluent 覆盖式胶囊滚动条的纯逻辑几何与拖拽映射模型（零 GDI+/WinForms 依赖，可全量单测）。
/// </summary>
internal readonly record struct FluentScrollBarMetrics(
    bool IsVisible,
    int MaxScroll,
    int ThumbTop,
    int ThumbHeight);

internal static class FluentScrollBarMath
{
    /// <summary>计算滚动胶囊可见性、滑块高度与顶部偏移（像素）。</summary>
    public static FluentScrollBarMetrics Compute(
        int trackHeight,
        int viewportHeight,
        int contentHeight,
        int scrollPos,
        int minThumbHeight,
        int trackInset)
    {
        int maxScroll = Math.Max(0, contentHeight - viewportHeight);
        if (maxScroll <= 0 || trackHeight <= 0 || viewportHeight <= 0 || contentHeight <= 0)
        {
            return new FluentScrollBarMetrics(false, 0, trackInset, 0);
        }

        int usableTrack = Math.Max(1, trackHeight - trackInset * 2);
        int clampedMinThumb = Math.Min(Math.Max(8, minThumbHeight), usableTrack);
        double ratio = Math.Clamp(viewportHeight / (double)contentHeight, 0.0, 1.0);
        int thumbHeight = Math.Clamp((int)Math.Round(usableTrack * ratio), clampedMinThumb, usableTrack);
        int travel = Math.Max(0, usableTrack - thumbHeight);
        int clampedPos = Math.Clamp(scrollPos, 0, maxScroll);
        int thumbTop = trackInset + (travel > 0
            ? (int)Math.Round(travel * (clampedPos / (double)maxScroll))
            : 0);

        return new FluentScrollBarMetrics(true, maxScroll, thumbTop, thumbHeight);
    }

    /// <summary>将拖拽滑块产生的像素位移换算为目标文档滚动位置（像素）。</summary>
    public static int ScrollPosFromDragDelta(
        int dragStartScrollPos,
        int deltaY,
        int trackHeight,
        int thumbHeight,
        int maxScroll,
        int trackInset)
    {
        if (maxScroll <= 0) return 0;
        int usableTrack = Math.Max(1, trackHeight - trackInset * 2);
        int travel = Math.Max(0, usableTrack - thumbHeight);
        if (travel <= 0) return 0;
        int next = dragStartScrollPos + (int)Math.Round(deltaY * (maxScroll / (double)travel));
        return Math.Clamp(next, 0, maxScroll);
    }

    /// <summary>点击滑块之外轨道区域时，将点击位置映射到对应的文档滚动位置（使滑块中心对准点击处）。</summary>
    public static int ScrollPosFromTrackClick(
        int clickY,
        int trackHeight,
        int thumbHeight,
        int maxScroll,
        int trackInset)
    {
        if (maxScroll <= 0) return 0;
        int usableTrack = Math.Max(1, trackHeight - trackInset * 2);
        int travel = Math.Max(0, usableTrack - thumbHeight);
        if (travel <= 0) return 0;
        double desiredThumbOffset = clickY - trackInset - thumbHeight / 2.0;
        double fraction = Math.Clamp(desiredThumbOffset / travel, 0.0, 1.0);
        return Math.Clamp((int)Math.Round(fraction * maxScroll), 0, maxScroll);
    }
}
