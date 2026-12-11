using System.Drawing;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.UI;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>不依赖真实窗口/键盘的小块逻辑：窗口适配、粘贴按键序列、托盘状态点。</summary>
public class UiFitAndInputTests
{
    [Fact]
    public void WindowFit_ShrinksToWorkingArea_AndKeepsMinimumNotAboveSize()
    {
        // 1920×1080 @125%：设计尺寸 1350×1000 物理像素，可用高度约 1040。
        var (size, min) = WindowFit.Fit(new Size(1350, 1000), new Size(1075, 800), new Rectangle(0, 0, 1920, 1040));
        Assert.Equal(new Size(1350, (int)(1040 * WindowFit.MaxFraction)), size);
        Assert.True(min.Width <= size.Width && min.Height <= size.Height);
    }

    [Fact]
    public void WindowFit_CenterRespectsWorkingAreaOrigin()
    {
        var p = WindowFit.Center(new Size(1000, 600), new Rectangle(1920, 0, 1920, 1040));
        Assert.Equal(new Point(1920 + 460, 220), p);
    }

    [Theory]
    [InlineData(-3000, 100, -1920, 100)]
    [InlineData(-100, 900, -1000, 440)]
    [InlineData(-1800, 200, -1800, 200)]
    public void WindowFit_ClampsToNegativeOriginMonitor_WithoutRecentering(int x, int y, int expectedX, int expectedY)
    {
        var location = WindowFit.ClampLocation(new Rectangle(x, y, 1000, 600), new Rectangle(-1920, 0, 1920, 1040));
        Assert.Equal(new Point(expectedX, expectedY), location);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void WindowFit_LargeScaledWindow_FitsSmallWorkingArea(int dpi)
    {
        var area = new Rectangle(1366, -100, 1366, 728);
        var (size, minimum) = WindowFit.Fit(new Size(1000 * dpi / 96, 700 * dpi / 96),
            new Size(720 * dpi / 96, 480 * dpi / 96), area);
        var location = WindowFit.ClampLocation(new Rectangle(2500, 500, size.Width, size.Height), area);
        Assert.True(area.Contains(new Rectangle(location, size)));
        Assert.True(minimum.Width <= size.Width && minimum.Height <= size.Height);
    }

    [Fact]
    public void PasteSequence_OmitsCtrlWhenAlreadyHeld()
    {
        var plain = TextInsertionService.BuildPasteSequence(ctrlAlreadyDown: false);
        Assert.Equal(new[] { (0x11, false), (0x56, false), (0x56, true), (0x11, true) },
            plain.Select(i => ((int)i.Vk, i.KeyUp)).ToArray());

        var held = TextInsertionService.BuildPasteSequence(ctrlAlreadyDown: true);
        Assert.Equal(new[] { (0x56, false), (0x56, true) }, held.Select(i => ((int)i.Vk, i.KeyUp)).ToArray());
    }

    [Theory]
    [InlineData(144, 1920, 1032)] // 1080p @ 150%
    [InlineData(192, 2560, 1392)] // 1440p @ 200%
    [InlineData(240, 2880, 1680)] // 2.8K @ 250%
    [InlineData(240, 3840, 2040)] // 4K @ 250%
    public void SettingsWindowDefaultSize_FitsMainstreamHighDpiScreensWithoutAggressiveClamping(int dpi, int workW, int workH)
    {
        // 外框约 +16×39 DIP（Win11 标题栏 + 边框）
        var outerW = (SetupForm.DefaultClientWidthDip + 16) * dpi / 96;
        var outerH = (SetupForm.DefaultClientHeightDip + 39) * dpi / 96;
        var minW = SetupForm.MinimumWidthDip * dpi / 96;
        var minH = SetupForm.MinimumHeightDip * dpi / 96;
        var area = new Rectangle(0, 0, workW, workH);

        var (size, min) = WindowFit.Fit(new Size(outerW, outerH), new Size(minW, minH), area);
        Assert.True(size.Width <= area.Width && size.Height <= area.Height);
        Assert.True(min.Width <= size.Width && min.Height <= size.Height);
        // 默认宽在所有主流高 DPI 屏均不应被裁切
        Assert.Equal(outerW, size.Width);
    }

    [Theory]
    [InlineData(96, 1920, 1040)]  // 1080p @ 100%
    [InlineData(144, 1920, 1032)] // 1080p @ 150%
    [InlineData(192, 2560, 1392)] // 1440p @ 200%
    [InlineData(240, 2880, 1680)] // 2.8K @ 250%
    public void OnboardingWindowDefaultSize_FitsMainstreamHighDpiScreens(int dpi, int workW, int workH)
    {
        var outerW = (OnboardingForm.LogicalDefaultWidth + 16) * dpi / 96;
        var outerH = (OnboardingForm.LogicalDefaultHeight + 39) * dpi / 96;
        var minW = (OnboardingForm.LogicalMinWidth + 16) * dpi / 96;
        var minH = (OnboardingForm.LogicalMinHeight + 39) * dpi / 96;
        var area = new Rectangle(0, 0, workW, workH);

        var (size, min) = WindowFit.Fit(new Size(outerW, outerH), new Size(minW, minH), area);
        Assert.True(size.Width <= area.Width && size.Height <= area.Height);
        Assert.True(min.Width <= size.Width && min.Height <= size.Height);
        Assert.Equal(outerW, size.Width);
        Assert.Equal(outerH, size.Height);
    }

    [Fact]
    public void LlmProviderPresets_CoverAllFiveStandardProvidersWithValidUrls()
    {
        Assert.Equal(5, LlmProviderPreset.All.Count);
        foreach (var preset in LlmProviderPreset.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(preset.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(preset.RecommendedModel));
            Assert.True(Uri.TryCreate(preset.BaseUrl, UriKind.Absolute, out var uri));
            Assert.True(uri.Scheme is "http" or "https");
        }
    }

    [Fact]
    public void FluentSettingsTheme_LightDarkHighContrast_HaveDistinctReadableSurfaces()
    {
        var light = FluentSettingsTheme.Resolve(isDark: false, isHighContrast: false);
        var dark = FluentSettingsTheme.Resolve(isDark: true, isHighContrast: false);
        var hc = FluentSettingsTheme.Resolve(isDark: false, isHighContrast: true);

        Assert.False(light.IsDark);
        Assert.True(dark.IsDark);
        Assert.True(hc.IsHighContrast);
        Assert.True(light.WindowBack.GetBrightness() > 0.85f);
        Assert.True(light.TextPrimary.GetBrightness() < 0.25f);
        Assert.True(dark.WindowBack.GetBrightness() < 0.25f);
        Assert.True(dark.TextPrimary.GetBrightness() > 0.85f);
        Assert.NotEqual(light.CardBack, light.WindowBack);
        Assert.NotEqual(dark.CardBack, dark.WindowBack);
    }

    [Theory]
    [InlineData("", true, 2048, 128, 16384, 0, 2048)]
    [InlineData("4", true, 2048, 128, 16384, 0, 128)]
    [InlineData("40", true, 2048, 128, 16384, 0, 128)]
    [InlineData("409", true, 2048, 128, 16384, 0, 409)]
    [InlineData("4096", true, 2048, 128, 16384, 0, 4096)]
    [InlineData("99999", true, 2048, 128, 16384, 0, 16384)]
    [InlineData("abc", true, 2048, 128, 16384, 0, 2048)]
    [InlineData("4", false, 2048, 128, 16384, 0, 2048)]
    public void NumericEditHelper_ParsesUncommittedInputWithoutMutatingControl(
        string raw, bool userEdit, int committed, int min, int max, int decimals, int expected)
    {
        var actual = NumericEditHelper.ParseUncommitted(
            raw, userEdit, committed, min, max, decimals, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal((decimal)expected, actual);
    }

    [Fact]
    public void MicChoice_Build_PreservesOfflineSelectionAndAvoidsDuplicatePlaceholder()
    {
        var devices = new (string Id, string Name)[]
        {
            ("dev-1", "USB Mic"),
            ("dev-2", "Built-in Mic"),
        };

        var online = MicChoice.Build("dev-1", devices);
        Assert.Equal(4, online.Count);
        Assert.Equal(AudioConfig.Auto, online[0].Value);
        Assert.Equal(AudioConfig.System, online[1].Value);
        Assert.Contains(online, c => c.Value == "dev-1" && c.Label == "USB Mic");

        var offline = MicChoice.Build("dev-missing", devices);
        Assert.Equal(5, offline.Count);
        Assert.Equal("dev-missing", offline[^1].Value);
    }

}
