using System;
using VoiceTyper.Core;
using VoiceTyper.Services;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>验证 Windows <see cref="SelectionCaptureService"/> 的安全边界（RW-5 / INV-3 / INV-5）。</summary>
public class SelectionCaptureTests
{
    [Theory]
    [InlineData("WindowsTerminal")]
    [InlineData("wt.exe")]
    [InlineData("cmd")]
    [InlineData("powershell.exe")]
    [InlineData("pwsh")]
    [InlineData("mintty")]
    [InlineData("alacritty")]
    [InlineData("wezterm-gui")]
    [InlineData("conemu64")]
    public void TerminalBlacklist_BlocksAllKnownTerminals(string procName)
    {
        Assert.True(SelectionCaptureService.IsTerminalProcess(procName));
    }

    [Theory]
    [InlineData("notepad")]
    [InlineData("code.exe")]
    [InlineData("chrome")]
    public void TerminalBlacklist_AllowsRegularEditorsAndBrowsers(string procName)
    {
        Assert.False(SelectionCaptureService.IsTerminalProcess(procName));
    }

    [Theory]
    [InlineData("1Password.exe")]
    [InlineData("Bitwarden")]
    [InlineData("KeePassXC")]
    [InlineData("keepass")]
    public void PasswordManagerBlacklist_BlocksKnownManagers(string procName)
    {
        Assert.True(SelectionCaptureService.IsPasswordManagerProcess(procName));
    }

    [Fact]
    public void SensitiveClipboardFlags_BlockMonitorExcludedOrZeroDword()
    {
        Assert.True(SelectionCaptureService.IsSensitiveClipboard(true, null, null));
        Assert.True(SelectionCaptureService.IsSensitiveClipboard(false, 0, null));
        Assert.True(SelectionCaptureService.IsSensitiveClipboard(false, 1, 0));
        Assert.False(SelectionCaptureService.IsSensitiveClipboard(false, 1, 1));
        Assert.False(SelectionCaptureService.IsSensitiveClipboard(false, null, null));
    }

    [Fact]
    public void ClassifyCapturedText_NeverTruncatesOversized()
    {
        var target = new ForegroundTarget(new IntPtr(100), 42);
        var ok = SelectionCaptureService.ClassifyCapturedText("  hello  ", 100, SelectionSource.UiAutomation, target);
        Assert.Equal(SelectionProbeKind.Valid, ok.ProbeOutcome.Kind);
        Assert.Equal("  hello  ", ok.Context!.Text);

        var oversized = SelectionCaptureService.ClassifyCapturedText(new string('x', 8001), 8000, SelectionSource.UiAutomation, target);
        Assert.Equal(SelectionProbeKind.Oversized, oversized.ProbeOutcome.Kind);
        Assert.Equal(8001, oversized.ProbeOutcome.CharCount);
        Assert.Null(oversized.Context);

        Assert.Equal(
            SelectionProbeKind.WhitespaceOnly,
            SelectionCaptureService.ClassifyCapturedText(" \r\n\t ", 8000, SelectionSource.Clipboard, target).ProbeOutcome.Kind);
    }

    [Fact]
    public void SafeCopySequence_ClearsHeldAltBeforeSendingCtrlC()
    {
        // 模拟按住 Ctrl+Alt+Space 触发 L2 复制：必须先发 Alt KEYUP 再发 C Down/Up（Ctrl 已按住无需重复按下）
        var seq = SelectionCaptureService.BuildSafeCopySequence(
            ctrlDown: true, altDown: true, shiftDown: false, lWinDown: false, rWinDown: false);
        Assert.Equal(new (ushort, bool)[]
        {
            ((ushort)NativeMethods.VK_MENU, true),
            ((ushort)NativeMethods.VK_C, false),
            ((ushort)NativeMethods.VK_C, true),
        }, seq);

        // 无修饰键按住时：完整 Ctrl Down + C Down + C Up + Ctrl Up
        var cleanSeq = SelectionCaptureService.BuildSafeCopySequence(false, false, false, false, false);
        Assert.Equal(new (ushort, bool)[]
        {
            ((ushort)NativeMethods.VK_CONTROL, false),
            ((ushort)NativeMethods.VK_C, false),
            ((ushort)NativeMethods.VK_C, true),
            ((ushort)NativeMethods.VK_CONTROL, true),
        }, cleanSeq);
    }

    [Fact]
    public void ClassifyReadOnly_IsConservativeAndDetectsExplicitReadOnly()
    {
        // 明确可编辑优先
        Assert.False(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: false, valueIsReadOnly: true, controlTypeId: SelectionCaptureService.UIA_TextControlTypeId));
        Assert.False(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: null, valueIsReadOnly: false, controlTypeId: SelectionCaptureService.UIA_TextControlTypeId));

        // 明确只读
        Assert.True(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: true, valueIsReadOnly: null, controlTypeId: null));
        Assert.True(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: null, valueIsReadOnly: true, controlTypeId: null));
        Assert.True(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: null, valueIsReadOnly: null, controlTypeId: SelectionCaptureService.UIA_TextControlTypeId));

        // 属性缺失或普通文档/编辑框默认保守判可编辑
        Assert.False(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: null, valueIsReadOnly: null, controlTypeId: 50004)); // Edit
        Assert.False(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: null, valueIsReadOnly: null, controlTypeId: 50030)); // Document
        Assert.False(SelectionCaptureService.ClassifyReadOnly(rangeIsReadOnly: null, valueIsReadOnly: null, controlTypeId: null));
    }
}
