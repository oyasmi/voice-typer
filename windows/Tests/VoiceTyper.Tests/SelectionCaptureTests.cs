using System;
using VoiceTyper.Core;
using VoiceTyper.Services;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>验证 Windows <see cref="SelectionCaptureService"/> 的安全边界。</summary>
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

        // 5) Win32 Edit 类名识别与 Chromium 通用窗口类名识别
        Assert.True(SelectionCaptureService.IsWin32EditClassName("Edit"));
        Assert.True(SelectionCaptureService.IsWin32EditClassName("RICHEDIT50W"));
        Assert.False(SelectionCaptureService.IsWin32EditClassName("Chrome_WidgetWin_1"));
        Assert.True(SelectionCaptureService.IsChromiumWindowClassName("Chrome_WidgetWin_1"));
        Assert.True(SelectionCaptureService.IsChromiumWindowClassName("chrome_widgetwin_0"));
        Assert.False(SelectionCaptureService.IsChromiumWindowClassName("Notepad"));
    }

    [Fact]
    public void ThreeTierEditability_ScopesDocumentRuleToBrowsersAndMarksUnknownAsUncertain()
    {
        // 非浏览器进程（如 WPS / Word / Win11 记事本）的 Document 控件无只读证据时不得误判为 ReadOnly，应落入 Uncertain
        var (wpsConf, _) = SelectionCaptureService.ResolveEditabilityConfidence(
            rangeIsReadOnly: null,
            enclosingSignal: ReadOnlySignal.Indeterminate,
            enclosingAncestorEditable: false,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: true,
            focusedControlTypeId: SelectionCaptureService.UIA_DocumentControlTypeId,
            isBrowserProcess: false);
        Assert.Equal(EditabilityConfidence.Uncertain, wpsConf);

        // 浏览器进程的 Document 控件无编辑证据时判 ReadOnly
        var (edgeConf, edgeBasis) = SelectionCaptureService.ResolveEditabilityConfidence(
            rangeIsReadOnly: null,
            enclosingSignal: ReadOnlySignal.Indeterminate,
            enclosingAncestorEditable: false,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: true,
            focusedControlTypeId: SelectionCaptureService.UIA_DocumentControlTypeId,
            isBrowserProcess: true);
        Assert.Equal(EditabilityConfidence.ReadOnly, edgeConf);
        Assert.Equal(EditabilityBasis.BrowserDoc, edgeBasis);

        // 微信 4.x 自绘应用走 L2 且无 UIA 信号、无系统光标 → Uncertain（不再盲目空粘贴）；
        // 焦点在输入框（系统光标存活）时由 ResolveClipboardFallbackEditability 升为可编辑，见下方用例。
        var (wxConf, _) = SelectionCaptureService.ResolveEditabilityConfidence(
            rangeIsReadOnly: null,
            enclosingSignal: ReadOnlySignal.Indeterminate,
            enclosingAncestorEditable: false,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: false,
            focusedControlTypeId: null,
            isBrowserProcess: false);
        Assert.Equal(EditabilityConfidence.Uncertain, wxConf);

        // 明确可编辑信号 → Editable
        var (editConf, _) = SelectionCaptureService.ResolveEditabilityConfidence(
            rangeIsReadOnly: false,
            enclosingSignal: ReadOnlySignal.Indeterminate,
            enclosingAncestorEditable: false,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: true,
            focusedControlTypeId: SelectionCaptureService.UIA_DocumentControlTypeId,
            isBrowserProcess: true);
        Assert.Equal(EditabilityConfidence.Editable, editConf);
    }

    [Theory]
    [InlineData("weixin")]
    [InlineData("Weixin.exe")]
    [InlineData(" WEIXIN ")]
    public void CaretConfirmedProcessList_MatchesOnlyWeChat4(string procName)
    {
        Assert.True(SelectionCaptureService.IsCaretConfirmedEditableProcess(procName));
    }

    [Theory]
    [InlineData("warp")]
    [InlineData("rio")]
    [InlineData("windowsterminal")]
    public void TerminalBlacklist_IncludesWarpAndRio(string procName)
    {
        Assert.Contains(procName, SelectionCaptureService.TerminalProcessNames);
    }

    [Theory]
    [InlineData("wechat")]     // 微信 3.x 经 UIA 暴露输入框，不走光标确认
    [InlineData("wxwork")]
    [InlineData("qq")]
    [InlineData("dingtalk")]
    [InlineData("feishu")]
    [InlineData("telegram")]
    [InlineData("msedge")]
    [InlineData("notepad")]
    [InlineData("")]
    [InlineData(null)]
    public void CaretConfirmedProcessList_DoesNotMatchOtherSelfDrawnOrRegularApps(string? procName)
    {
        Assert.False(SelectionCaptureService.IsCaretConfirmedEditableProcess(procName));
    }

    [Fact]
    public void CaretFocusEvidence_RequiresLiveVisibleCaretInsideForegroundWindow()
    {
        // 显示中且归属前台窗口：唯一的正面证据
        var visible = SelectionCaptureService.ClassifyCaretState(
            hasCaretHandle: true, caretVisible: true, caretWithinForeground: true);
        Assert.Equal(ForegroundCaretState.Visible, visible);

        // HideCaret 之后句柄仍在，仅凭句柄会把「焦点已离开」误判成可编辑
        Assert.Equal(ForegroundCaretState.Hidden, SelectionCaptureService.ClassifyCaretState(
            hasCaretHandle: true, caretVisible: false, caretWithinForeground: true));
        // DestroyCaret（切到聊天消息等无文本输入的区域）
        Assert.Equal(ForegroundCaretState.None, SelectionCaptureService.ClassifyCaretState(
            hasCaretHandle: false, caretVisible: true, caretWithinForeground: true));
        // 光标可见但属于别的窗口，不能证明前台窗口持有输入焦点
        Assert.Equal(ForegroundCaretState.OtherWindow, SelectionCaptureService.ClassifyCaretState(
            hasCaretHandle: true, caretVisible: true, caretWithinForeground: false));
        Assert.Equal(ForegroundCaretState.OtherWindow, SelectionCaptureService.ClassifyCaretState(
            hasCaretHandle: true, caretVisible: false, caretWithinForeground: false));

        foreach (var state in new[]
                 {
                     ForegroundCaretState.NotAvailable, ForegroundCaretState.None,
                     ForegroundCaretState.Hidden, ForegroundCaretState.OtherWindow,
                 })
        {
            Assert.False(SelectionCaptureService.IsCaretFocusEvidence(state));
        }
        Assert.True(SelectionCaptureService.IsCaretFocusEvidence(ForegroundCaretState.Visible));

        // 零文本日志标签互不相同，便于从 app.log 直接区分四种状态
        var tags = new[]
        {
            ForegroundCaretState.NotAvailable, ForegroundCaretState.None, ForegroundCaretState.Hidden,
            ForegroundCaretState.Visible, ForegroundCaretState.OtherWindow,
        }.Select(s => s.ToLogTag()).ToArray();
        Assert.Equal(5, tags.Distinct().Count());
    }

    [Fact]
    public void CaretConfirmedEditability_PromotesOnlyUncertainClipboardSelections()
    {
        // 微信 4.x 输入框：无 UIA 信号 + 系统光标存活 → 可编辑，依据记 caret
        var (conf, basis) = SelectionCaptureService.ResolveClipboardFallbackEditability(
            sameTarget: true,
            focusedSignal: ReadOnlySignal.Indeterminate,
            focusedAncestorEditable: false,
            fromDocumentContainer: false,
            focusedControlTypeId: SelectionCaptureService.UIA_WindowControlTypeId,
            isBrowserProcess: false,
            caretFocusConfirmed: true);
        Assert.Equal(EditabilityConfidence.Editable, conf);
        Assert.Equal(EditabilityBasis.Caret, basis);

        // 焦点不在文本输入（选中聊天消息）→ 维持无法确认，继续走结果卡片
        (conf, basis) = SelectionCaptureService.ResolveClipboardFallbackEditability(
            true, ReadOnlySignal.Indeterminate, false, false, SelectionCaptureService.UIA_WindowControlTypeId, false, caretFocusConfirmed: false);
        Assert.Equal(EditabilityConfidence.Uncertain, conf);
        Assert.Equal(EditabilityBasis.Unknown, basis);

        // 探测期间前台目标已切换 → 不采信光标证据
        (conf, basis) = SelectionCaptureService.ResolveClipboardFallbackEditability(
            false, ReadOnlySignal.Indeterminate, false, false, null, false, caretFocusConfirmed: true);
        Assert.Equal(EditabilityConfidence.Uncertain, conf);
        Assert.Equal(EditabilityBasis.Unknown, basis);

        // 既有正面证据保留原依据，不被光标证据改写
        (conf, basis) = SelectionCaptureService.ResolveClipboardFallbackEditability(
            true, ReadOnlySignal.Editable, false, false, null, false, caretFocusConfirmed: true);
        Assert.Equal(EditabilityConfidence.Editable, conf);
        Assert.Equal(EditabilityBasis.Focused, basis);

        // 明确只读优先：光标不能把只读选区升为可编辑
        (conf, basis) = SelectionCaptureService.ResolveClipboardFallbackEditability(
            true, ReadOnlySignal.ReadOnly, false, false, null, false, caretFocusConfirmed: true);
        Assert.Equal(EditabilityConfidence.ReadOnly, conf);
        Assert.Equal(EditabilityBasis.Focused, basis);
    }

    [Fact]
    public void CaretConfirmedSelection_CarriesBasisAndStopsWriteBackWhenCaretGone()
    {
        // 写回前复核：光标仍在 → 内容读不到，按未知放行；光标已消失 → 焦点离开输入框，视为选区变化
        Assert.Equal(SelectionVerification.Unknown, SelectionCaptureService.VerifyCaretConfirmedSelection(caretStillVisible: true));
        Assert.Equal(SelectionVerification.Changed, SelectionCaptureService.VerifyCaretConfirmedSelection(caretStillVisible: false));

        // 裁决依据随 L2 捕获结果传递，其余来源保持 null（沿用读不到即放行的兼容策略）
        var target = new ForegroundTarget(new IntPtr(100), 42);
        var caretCaptured = SelectionCaptureService.ClassifyCapturedText(
            "微信输入框", 100, SelectionSource.Clipboard, target,
            editability: EditabilityConfidence.Editable, editabilityBasis: EditabilityBasis.Caret);
        Assert.Equal(EditabilityConfidence.Editable, caretCaptured.Context!.Editability);
        Assert.Equal(EditabilityBasis.Caret, caretCaptured.Context.EditabilityBasis);
        var plainCaptured = SelectionCaptureService.ClassifyCapturedText(
            "普通剪贴板选区", 100, SelectionSource.Clipboard, target, editability: EditabilityConfidence.Uncertain);
        Assert.Null(plainCaptured.Context!.EditabilityBasis);
        Assert.Equal("caret", EditabilityBasis.Caret.ToLogTag());
    }

    private static void RunOnStaThread(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception caught) { error = caught; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw error;
    }

    /// <summary>
    /// 在测试进程自己的隐藏窗口上验证真实 Win32 光标语义，与微信 4.x 输入框依赖的判定条件一致：
    /// 显示中的光标稳定判 <see cref="ForegroundCaretState.Visible"/>（不随闪烁相位翻转，可单次采样），
    /// <c>HideCaret</c> 后判 <see cref="ForegroundCaretState.Hidden"/>，<c>DestroyCaret</c> 后判
    /// <see cref="ForegroundCaretState.None"/>。不显示窗口、不抢焦点。
    /// </summary>
    [Fact]
    public void ForegroundCaretProbe_ReflectsRealWin32CaretLifecycle() => RunOnStaThread(() =>
    {
        using var form = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
        };
        var hwnd = form.Handle;
        try
        {
            Assert.True(NativeCaret.CreateCaret(hwnd, IntPtr.Zero, 2, 16));
            NativeCaret.SetCaretPos(4, 4);

            // 已创建但未显示：不得被当作正面证据
            var unshown = SelectionCaptureService.ProbeForegroundCaret(hwnd);
            Assert.NotEqual(ForegroundCaretState.Visible, unshown);

            Assert.True(NativeCaret.ShowCaret(hwnd));
            Assert.Equal(ForegroundCaretState.Visible, SelectionCaptureService.ProbeForegroundCaret(hwnd));
            Assert.True(SelectionCaptureService.IsCaretFocusEvidence(SelectionCaptureService.ProbeForegroundCaret(hwnd)));
            // 连续采样跨越至少一个闪烁周期，标志位必须始终置位，否则单次采样会出现假阴性
            for (int i = 0; i < 24; i++)
            {
                Application.DoEvents();
                Assert.Equal(ForegroundCaretState.Visible, SelectionCaptureService.ProbeForegroundCaret(hwnd));
                Thread.Sleep(25);
            }

            Assert.True(NativeCaret.HideCaret(hwnd));
            Assert.Equal(ForegroundCaretState.Hidden, SelectionCaptureService.ProbeForegroundCaret(hwnd));
            Assert.False(SelectionCaptureService.IsCaretFocusEvidence(SelectionCaptureService.ProbeForegroundCaret(hwnd)));

            Assert.True(NativeCaret.ShowCaret(hwnd));
            Assert.Equal(ForegroundCaretState.Visible, SelectionCaptureService.ProbeForegroundCaret(hwnd));
        }
        finally
        {
            NativeCaret.DestroyCaret();
        }
        Assert.Equal(ForegroundCaretState.None, SelectionCaptureService.ProbeForegroundCaret(hwnd));
        Assert.False(SelectionCaptureService.IsCaretFocusEvidence(SelectionCaptureService.ProbeForegroundCaret(hwnd)));
    });

    private static class NativeCaret
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool CreateCaret(IntPtr hWnd, IntPtr hBitmap, int nWidth, int nHeight);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool SetCaretPos(int x, int y);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool ShowCaret(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool HideCaret(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool DestroyCaret();
    }

    [Fact]
    public void SelectionVerificationMultiRangeJoinAndHudSnippet()
    {
        // 写回前选区复核：UIA 不可读保守放行，读到一致放行，读到空或不同内容拦截
        Assert.True(SelectionCaptureService.IsVerifiedSelectionMatch("hello", probeOk: false, currentText: null));
        Assert.True(SelectionCaptureService.IsVerifiedSelectionMatch("hello", probeOk: true, currentText: "hello"));
        Assert.False(SelectionCaptureService.IsVerifiedSelectionMatch("hello", probeOk: true, currentText: ""));
        Assert.False(SelectionCaptureService.IsVerifiedSelectionMatch("hello", probeOk: true, currentText: "world"));

        // 多段 UIA range 拼接插 \n 且不产生双换行
        var sb = new System.Text.StringBuilder();
        int remaining = 100;
        SelectionCaptureService.AppendRangePart(sb, "第一段", ref remaining);
        SelectionCaptureService.AppendRangePart(sb, "第二段", ref remaining);
        SelectionCaptureService.AppendRangePart(sb, "\n第三段", ref remaining);
        Assert.Equal("第一段\n第二段\n第三段", sb.ToString());

        // HUD 选区摘要折叠空白并截断
        Assert.Equal("你好， 世界", SelectionContext.HudSnippet("  你好，\r\n  世界  "));
        Assert.Equal("不好意思，这个需求因为接…", SelectionContext.HudSnippet("不好意思，这个需求因为接口联调卡住了"));
        Assert.Null(SelectionContext.HudSnippet("   \r\n\t  "));
    }

    [Fact]
    public void VerificationSeparatesUnavailableFromEmptyAndModified()
    {
        Assert.Equal(SelectionVerification.Unknown, SelectionCaptureService.VerifyText("旧文", false, null));
        Assert.Equal(SelectionVerification.Changed, SelectionCaptureService.VerifyText("旧文", true, ""));
        Assert.Equal(SelectionVerification.Changed, SelectionCaptureService.VerifyText("旧文", true, "新文"));
        Assert.Equal(SelectionVerification.Match, SelectionCaptureService.VerifyText("旧文", true, "旧文"));
        Assert.Equal(SelectionVerification.Changed,
            SelectionCaptureService.VerifyText("旧文", true, "旧文", EditabilityConfidence.ReadOnly));
        Assert.Equal("文字…", SelectionContext.HudSnippet("文字😀摘要", 3));
    }

    [Fact]
    public void ClipboardCopyAndFocusEvidenceMustBelongToOriginalTarget()
    {
        Assert.True(SelectionCaptureService.IsCopyCurrent(5, 5, 10, 10, true));
        Assert.False(SelectionCaptureService.IsCopyCurrent(5, 6, 10, 10, true));
        Assert.False(SelectionCaptureService.IsCopyCurrent(5, 5, 10, 11, true));
        Assert.False(SelectionCaptureService.IsCopyCurrent(5, 5, 10, 10, false));
        var context = new SelectionContext("文本", 2, SelectionSource.Clipboard, default,
            EditabilityBasis: EditabilityBasis.Caret) { FocusWindow = 1, CaretWindow = 2 };
        Assert.Equal(SelectionVerification.Unknown,
            SelectionCaptureService.VerifyClipboardFocus(context, 1, 2, ForegroundCaretState.Visible));
        Assert.Equal(SelectionVerification.Changed,
            SelectionCaptureService.VerifyClipboardFocus(context, 3, 2, ForegroundCaretState.Visible));
        Assert.Equal(SelectionVerification.Changed,
            SelectionCaptureService.VerifyClipboardFocus(context, 1, 3, ForegroundCaretState.Visible));
    }

    [Fact]
    public void DisjointRangesAndDetachedDocumentsCannotAuthorizeReplacement()
    {
        var editable = EditabilityConfidence.Editable;
        Assert.Equal(editable, SelectionCaptureService.LimitRangeEditability(editable, 1, false));
        Assert.Equal(EditabilityConfidence.Uncertain, SelectionCaptureService.LimitRangeEditability(editable, 2, false));
        Assert.Equal(EditabilityConfidence.Uncertain, SelectionCaptureService.LimitRangeEditability(editable, 1, true));
        Assert.Equal(EditabilityConfidence.ReadOnly,
            SelectionCaptureService.LimitRangeEditability(EditabilityConfidence.ReadOnly, 2, true));
    }

    [Fact]
    public void OfficeSharedFallback_DedicatedIdeSkip_AndIntegratedTerminalBlocking()
    {
        foreach (var office in new[] { "winword", "excel", "powerpnt", "outlook", "olk", "onenote" })
        {
            Assert.True(SelectionCaptureService.IsSharedModeClipboardFallbackProcess(office), office);
        }

        // 独立热键在 IDE 确证空选区时跳过 L2 Ctrl+C
        Assert.True(SelectionCaptureService.ShouldSkipDedicatedClipboardFallback("code", confirmedEmptyByUia: true));
        Assert.True(SelectionCaptureService.ShouldSkipDedicatedClipboardFallback("idea64", confirmedEmptyByUia: true));
        Assert.False(SelectionCaptureService.ShouldSkipDedicatedClipboardFallback("code", confirmedEmptyByUia: false));
        Assert.False(SelectionCaptureService.ShouldSkipDedicatedClipboardFallback("winword", confirmedEmptyByUia: true));

        // IDE 内置集成终端必须按 BlockedTerminal 拦截，但不得误杀名为 TerminalService.cs 的代码编辑器
        Assert.True(SelectionCaptureService.IsIntegratedTerminalFocus("code", "textbox", "xterm-helper-textarea", "Terminal 1, pwsh"));
        Assert.True(SelectionCaptureService.IsIntegratedTerminalFocus("cursor", null, null, "终端 1"));
        Assert.True(SelectionCaptureService.IsIntegratedTerminalFocus("idea64", null, "JediTerm", "Local"));
        Assert.False(SelectionCaptureService.IsIntegratedTerminalFocus("code", "textbox", "monaco-editor", "TerminalService.cs"));
        Assert.False(SelectionCaptureService.IsIntegratedTerminalFocus("winword", "textbox", null, "Terminal notes"));

        // 迟到复制恢复守卫
        Assert.True(SelectionCaptureService.ShouldRestoreLateCopy(10, 11, sameTarget: true, isSensitive: false, hasPendingRestore: false));
        Assert.False(SelectionCaptureService.ShouldRestoreLateCopy(10, 10, sameTarget: true, isSensitive: false, hasPendingRestore: false));
        Assert.False(SelectionCaptureService.ShouldRestoreLateCopy(10, 11, sameTarget: false, isSensitive: false, hasPendingRestore: false));
        Assert.False(SelectionCaptureService.ShouldRestoreLateCopy(10, 11, sameTarget: true, isSensitive: true, hasPendingRestore: false));
        Assert.False(SelectionCaptureService.ShouldRestoreLateCopy(10, 11, sameTarget: true, isSensitive: false, hasPendingRestore: true));
    }
}
