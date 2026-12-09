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

    [Fact]
    public void ThirdPartySensitiveClipboard_ExemptsSelfWrittenSequenceToPreventSelfLock()
    {
        // 本进程刚恢复/暂存带排除标记的剪贴板（isSelfWrittenSequence=true）→ 不应自锁 L2
        Assert.False(SelectionCaptureService.IsThirdPartySensitiveClipboard(
            isSelfWrittenSequence: true,
            hasMonitorExcludeFormat: true,
            canIncludeInHistoryDword: 0,
            canUploadToCloudDword: 0));

        // 第三方密码管理器写入的敏感剪贴板（isSelfWrittenSequence=false）→ 严格拦截
        Assert.True(SelectionCaptureService.IsThirdPartySensitiveClipboard(
            isSelfWrittenSequence: false,
            hasMonitorExcludeFormat: true,
            canIncludeInHistoryDword: null,
            canUploadToCloudDword: null));
        Assert.True(SelectionCaptureService.IsThirdPartySensitiveClipboard(
            isSelfWrittenSequence: false,
            hasMonitorExcludeFormat: false,
            canIncludeInHistoryDword: 0,
            canUploadToCloudDword: null));
    }

    [Fact]
    public void TextInsertionService_TracksSelfExcludedClipboardSequence()
    {
        var svc = new TextInsertionService();
        Assert.False(svc.IsSelfExcludedClipboardSequence(0));
        Assert.False(svc.IsSelfExcludedClipboardSequence(42));

        svc.MarkSelfExcludedClipboardSequence(42);
        Assert.True(svc.IsSelfExcludedClipboardSequence(42));
        Assert.False(svc.IsSelfExcludedClipboardSequence(43));
    }

    [Fact]
    public void SafeCopyKeySteps_HandlesRightCtrlAndRightAltWithExtendedFlagsAndMenuMask()
    {
        // 默认右 Ctrl 按住热键：不释放也不重复按 Ctrl，仅发送 C Down/Up
        var rCtrlSteps = SelectionCaptureService.BuildSafeCopyKeySteps(
            lCtrlDown: false, rCtrlDown: true,
            lAltDown: false, rAltDown: false,
            lShiftDown: false, rShiftDown: false,
            lWinDown: false, rWinDown: false);
        Assert.Equal(new (ushort, bool, bool)[]
        {
            ((ushort)NativeMethods.VK_C, false, false),
            ((ushort)NativeMethods.VK_C, true, false),
        }, rCtrlSteps);

        // 右 Alt 按住：先注入 VK_NOOP_MASK 掩码防激活菜单栏，再用 Extended 释放 VK_RMENU，再发 Left Ctrl + C
        var rAltSteps = SelectionCaptureService.BuildSafeCopyKeySteps(
            lCtrlDown: false, rCtrlDown: false,
            lAltDown: false, rAltDown: true,
            lShiftDown: false, rShiftDown: false,
            lWinDown: false, rWinDown: false);
        Assert.Equal(new (ushort, bool, bool)[]
        {
            (NativeMethods.VK_NOOP_MASK, false, false),
            (NativeMethods.VK_NOOP_MASK, true, false),
            ((ushort)NativeMethods.VK_RMENU, true, true),
            ((ushort)NativeMethods.VK_LCONTROL, false, false),
            ((ushort)NativeMethods.VK_C, false, false),
            ((ushort)NativeMethods.VK_C, true, false),
            ((ushort)NativeMethods.VK_LCONTROL, true, false),
        }, rAltSteps);
    }

    [Theory]
    [InlineData("weixin")]
    [InlineData("WeChat.exe")]
    [InlineData("QQ.exe")]
    [InlineData("DingTalk")]
    [InlineData("msedge.exe")]
    [InlineData("chrome")]
    [InlineData("wps")]
    public void SharedModeClipboardFallback_AllowsWeChatBrowsersAndSelfDrawnAppsOnL1Miss(string procName)
    {
        Assert.True(SelectionCaptureService.ShouldAttemptSharedModeClipboardFallback(
            procName,
            SelectionCaptureResult.Unavailable,
            confirmedEmptyByUia: false,
            ForegroundElevation.NotElevated));
    }

    [Theory]
    [InlineData("WindowsTerminal")]
    [InlineData("powershell")]
    [InlineData("1Password")]
    [InlineData("code")]
    [InlineData("cursor")]
    [InlineData("idea64")]
    [InlineData("devenv")]
    [InlineData("notepad++")]
    [InlineData("obsidian")]
    [InlineData("notepad")]
    public void SharedModeClipboardFallback_BlocksTerminalsPasswordManagersCopyLineIdesAndRegularApps(string procName)
    {
        Assert.False(SelectionCaptureService.ShouldAttemptSharedModeClipboardFallback(
            procName,
            SelectionCaptureResult.Unavailable,
            confirmedEmptyByUia: false,
            ForegroundElevation.NotElevated));
    }

    [Fact]
    public void SharedModeClipboardFallback_SkipsWhenConfirmedEmptyElevatedOrL1AlreadyDecided()
    {
        Assert.False(SelectionCaptureService.ShouldAttemptSharedModeClipboardFallback(
            "msedge", SelectionCaptureResult.None, confirmedEmptyByUia: true, ForegroundElevation.NotElevated));
        Assert.False(SelectionCaptureService.ShouldAttemptSharedModeClipboardFallback(
            "weixin", SelectionCaptureResult.Unavailable, confirmedEmptyByUia: false, ForegroundElevation.Elevated));
        Assert.False(SelectionCaptureService.ShouldAttemptSharedModeClipboardFallback(
            "weixin", SelectionCaptureResult.Oversized(9000), confirmedEmptyByUia: false, ForegroundElevation.NotElevated));
    }

    [Fact]
    public void ReadOnlyResolution_DistinguishesWebpageProseContentEditableAndWeChatPanels()
    {
        // 不支持 ValuePattern 时显式属性返回 null → 不再误判为 ReadOnly
        Assert.Equal(
            ReadOnlySignal.Indeterminate,
            SelectionCaptureService.ClassifyElementReadOnlySignal(valueIsReadOnlyExplicit: null, controlTypeId: SelectionCaptureService.UIA_DocumentControlTypeId));

        // 1) Edge 只读网页正文（Document 容器 + 包裹节点为 Text 或无编辑证据）→ 只读（解读）
        Assert.True(SelectionCaptureService.ResolveReadOnly(
            rangeIsReadOnly: null,
            enclosingSignal: ReadOnlySignal.ReadOnly,
            enclosingAncestorEditable: false,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: true));
        Assert.True(SelectionCaptureService.ResolveReadOnly(
            rangeIsReadOnly: null,
            enclosingSignal: ReadOnlySignal.Indeterminate,
            enclosingAncestorEditable: false,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: true));

        // 2) Edge 网页内 contenteditable 富文本（Document 容器，但包裹节点祖先存在 textbox/Edit）→ 可写（改写）
        Assert.False(SelectionCaptureService.ResolveReadOnly(
            rangeIsReadOnly: null,
            enclosingSignal: ReadOnlySignal.ReadOnly,
            enclosingAncestorEditable: true,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: true));
        Assert.False(SelectionCaptureService.ResolveReadOnly(
            rangeIsReadOnly: false,
            enclosingSignal: ReadOnlySignal.ReadOnly,
            enclosingAncestorEditable: false,
            focusedSignal: ReadOnlySignal.ReadOnly,
            focusedAncestorEditable: false,
            fromDocumentContainer: true));

        // 3) 微信聊天记录气泡（ListItem/Text）→ 只读（解读）vs 微信输入框（Edit）→ 可写（改写）
        var chatMsgSig = SelectionCaptureService.ClassifyElementReadOnlySignal(null, SelectionCaptureService.UIA_ListItemControlTypeId);
        Assert.Equal(ReadOnlySignal.ReadOnly, chatMsgSig);
        Assert.True(SelectionCaptureService.ResolveReadOnly(
            null, ReadOnlySignal.Indeterminate, false, chatMsgSig, false, fromDocumentContainer: false));

        var chatInputSig = SelectionCaptureService.ClassifyElementReadOnlySignal(null, SelectionCaptureService.UIA_EditControlTypeId);
        Assert.Equal(ReadOnlySignal.Editable, chatInputSig);
        Assert.False(SelectionCaptureService.ResolveReadOnly(
            null, ReadOnlySignal.Indeterminate, false, chatInputSig, false, fromDocumentContainer: false));

        // 4) ARIA textbox / Win32 ES_READONLY 分类
        Assert.Equal(ReadOnlySignal.Editable, SelectionCaptureService.ClassifyElementReadOnlySignal(null, null, ariaRole: "textbox"));
        Assert.Equal(ReadOnlySignal.ReadOnly, SelectionCaptureService.ClassifyElementReadOnlySignal(null, SelectionCaptureService.UIA_EditControlTypeId, win32EditReadOnly: true));
        Assert.Equal(ReadOnlySignal.Editable, SelectionCaptureService.ClassifyElementReadOnlySignal(null, null, win32EditReadOnly: false));

        // 5) Win32 Edit 类名识别
        Assert.True(SelectionCaptureService.IsWin32EditClassName("Edit"));
        Assert.True(SelectionCaptureService.IsWin32EditClassName("RICHEDIT50W"));
        Assert.False(SelectionCaptureService.IsWin32EditClassName("Chrome_WidgetWin_1"));
    }
}
