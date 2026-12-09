using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.Services;

/// <summary>选区捕获来源（RW-5 / §10.1 度量 <c>sel_src</c>）。</summary>
internal enum SelectionSource
{
    UiAutomation,
    Clipboard,
}

internal static class SelectionSourceExtensions
{
    public static string ToMetricsTag(this SelectionSource source) => source switch
    {
        SelectionSource.UiAutomation => "uia",
        SelectionSource.Clipboard => "clip",
        _ => "-",
    };
}

/// <summary>捕获到的前台选区上下文（RW-1 §3.1 / RW-D15）。</summary>
internal sealed record SelectionContext(
    string Text,
    int CharCount,
    SelectionSource Source,
    ForegroundTarget Target,
    bool IsReadOnly = false);

/// <summary>选区捕获结果（含 L1/L2 安全拦截与超限判定）。</summary>
internal sealed record SelectionCaptureResult(
    SelectionProbeOutcome ProbeOutcome,
    SelectionContext? Context = null,
    SelectionSource? Source = null)
{
    public static SelectionCaptureResult Captured(SelectionContext ctx) =>
        new(SelectionProbeOutcome.Valid(ctx.CharCount), ctx, ctx.Source);
    public static SelectionCaptureResult None => new(SelectionProbeOutcome.None);
    public static SelectionCaptureResult Unavailable => new(SelectionProbeOutcome.Unavailable);
    public static SelectionCaptureResult WhitespaceOnly => new(SelectionProbeOutcome.WhitespaceOnly);
    public static SelectionCaptureResult Oversized(int count) => new(SelectionProbeOutcome.Oversized(count));
    public static SelectionCaptureResult BlockedSensitiveClipboard => new(SelectionProbeOutcome.BlockedSensitiveClipboard);
    public static SelectionCaptureResult BlockedTerminal => new(SelectionProbeOutcome.BlockedTerminal);
}

/// <summary>
/// Windows L1/L2 分级选区安全捕获服务（RW-5 / INV-1 / INV-3 / INV-5）：
/// <list type="bullet">
/// <item>L1：在专用长寿命 MTA 后台线程上以 80ms 硬超时通过轻量原生 COM 调用 <c>UIAutomationCore.dll</c>（不引入 WPF）；</item>
/// <item>L2：仅 <c>dedicated_hotkey</c> 且 L1 落空时触发安全 <c>Ctrl+C</c> 兜底（终端/密码管理器黑名单、剪贴板排除标记检查、修饰键清场 + <c>VTCP</c> 魔数、≤120ms 轮询与立即恢复）。</item>
/// </list>
/// 严格遵守 <c>windows/DESIGN.md §35</c>：不恢复输入框/密码框类型检测。
/// </summary>
internal sealed class SelectionCaptureService : ISelectionCapturing, IDisposable
{
    private const int L1TimeoutMs = 80;
    private const int L2PollIntervalMs = 10;
    private const int L2MaxPollIterations = 12;
    private const int UIA_TextPatternId = 10014;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_ValueIsReadOnlyPropertyId = 30046;
    private const int UIA_IsReadOnlyAttributeId = 40015;
    internal const int UIA_TextControlTypeId = 50020;

    /// <summary>终端进程黑名单（小写无 .exe）：向其发送 Ctrl+C 会触发 SIGINT 中断运行中进程，严格禁止（INV-3 / §7.3）。</summary>
    internal static readonly HashSet<string> TerminalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "wt", "cmd", "powershell", "pwsh", "conhost",
        "mintty", "alacritty", "wezterm-gui", "kitty", "hyper", "putty",
        "mobaxterm", "xshell", "tabby", "electerm", "conemu", "conemu64", "cmder",
    };

    /// <summary>密码管理器进程黑名单（小写无 .exe，INV-3 / §7.3）。</summary>
    internal static readonly HashSet<string> PasswordManagerProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "1password", "bitwarden", "keepass", "keepassxc", "enpass", "dashlane", "lastpass", "roboform",
    };

    private static readonly Lazy<uint> FormatExcludeMonitor =
        new(() => RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"));

    private readonly TextInsertionService _textInsertion;
    private readonly UiaMtaWorker _uiaWorker = new();

    public SelectionCaptureService(TextInsertionService textInsertion)
    {
        _textInsertion = textInsertion;
    }

    // ─── 纯逻辑安全边界（脱离真机可单测） ────────────────────────

    internal static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return "";
        var name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return name.ToLowerInvariant();
    }

    internal static bool IsTerminalProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && TerminalProcessNames.Contains(normalized);
    }

    internal static bool IsPasswordManagerProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && PasswordManagerProcessNames.Contains(normalized);
    }

    internal static bool IsSensitiveClipboard(
        bool hasMonitorExcludeFormat,
        int? canIncludeInHistoryDword,
        int? canUploadToCloudDword) =>
        hasMonitorExcludeFormat
        || canIncludeInHistoryDword == 0
        || canUploadToCloudDword == 0;

    /// <summary>
    /// 纯逻辑只读选区判定（P0-1 / RW-D15）：保守策略——仅在 UIA 明确报告只读时返回 true，
    /// 任一可编辑信号为 false 或属性缺失/不支持时一律返回 false（避免误拦可编辑输入框）。
    /// </summary>
    internal static bool ClassifyReadOnly(bool? rangeIsReadOnly, bool? valueIsReadOnly, int? controlTypeId)
    {
        if (rangeIsReadOnly == false || valueIsReadOnly == false) return false;
        if (rangeIsReadOnly == true || valueIsReadOnly == true) return true;
        return controlTypeId == UIA_TextControlTypeId;
    }

    internal static SelectionCaptureResult ClassifyCapturedText(
        string? rawText,
        int maxChars,
        SelectionSource source,
        ForegroundTarget target,
        bool isReadOnly = false)
    {
        if (string.IsNullOrEmpty(rawText)) return SelectionCaptureResult.None;
        if (string.IsNullOrWhiteSpace(rawText)) return SelectionCaptureResult.WhitespaceOnly;
        // INV-5：超限选区绝不截断，直接拒止。
        if (rawText.Length > maxChars) return SelectionCaptureResult.Oversized(rawText.Length);
        return SelectionCaptureResult.Captured(new SelectionContext(rawText, rawText.Length, source, target, isReadOnly));
    }

    /// <summary>
    /// 构造 L2 安全 <c>Ctrl+C</c> 的按键序列（§7.3 / Plan §2.3）：
    /// 当专属热键为 <c>Ctrl+Alt+Space</c> 等按住态组合键时，用户左手仍按着 Alt/Shift/Win，
    /// 必须先发带 <c>VTCP</c> 魔数的 KEYUP 临时清场，再发 <c>Ctrl+C</c>，避免目标窗口收到 <c>Ctrl+Alt+C</c>。
    /// </summary>
    internal static (ushort Vk, bool KeyUp)[] BuildSafeCopySequence(
        bool ctrlDown,
        bool altDown,
        bool shiftDown,
        bool lWinDown,
        bool rWinDown)
    {
        var list = new List<(ushort Vk, bool KeyUp)>(8);
        if (altDown) list.Add(((ushort)VK_MENU, true));
        if (shiftDown) list.Add(((ushort)VK_SHIFT, true));
        if (lWinDown) list.Add(((ushort)VK_LWIN, true));
        if (rWinDown) list.Add(((ushort)VK_RWIN, true));
        if (!ctrlDown) list.Add(((ushort)VK_CONTROL, false));
        list.Add(((ushort)VK_C, false));
        list.Add(((ushort)VK_C, true));
        if (!ctrlDown) list.Add(((ushort)VK_CONTROL, true));
        return list.ToArray();
    }

    // ─── L1 同步只读探测 ──────────────────────────────────────────

    public SelectionCaptureResult CaptureSyncL1(int maxChars) =>
        CaptureSyncL1WithReadOnlyHint(maxChars).Result;

    private (SelectionCaptureResult Result, ForegroundTarget Target, bool ReadOnlyHint) CaptureSyncL1WithReadOnlyHint(int maxChars)
    {
        var target = _textInsertion.CaptureForegroundTarget();
        var procName = ResolveProcessName(target.ProcessId);
        if (IsPasswordManagerProcess(procName))
        {
            return (SelectionCaptureResult.BlockedSensitiveClipboard, target, false);
        }

        var (ok, text, isReadOnly) = _uiaWorker.TryReadFocusedSelection(maxChars + 1, L1TimeoutMs);
        if (!ok)
        {
            return (SelectionCaptureResult.Unavailable, target, isReadOnly);
        }
        return (ClassifyCapturedText(text, maxChars, SelectionSource.UiAutomation, target, isReadOnly), target, isReadOnly);
    }

    // ─── L1 → L2 分级捕获（须在 UI/STA 线程调用） ──────────────────

    public async Task<SelectionCaptureResult> CaptureAsync(
        bool allowClipboardFallback,
        int maxChars,
        CancellationToken cancellationToken = default)
    {
        var (l1, l1Target, l1ReadOnlyHint) = CaptureSyncL1WithReadOnlyHint(maxChars);
        if (!allowClipboardFallback) return l1;

        if (l1.ProbeOutcome.Kind is SelectionProbeKind.Valid
            or SelectionProbeKind.Oversized
            or SelectionProbeKind.BlockedSensitiveClipboard)
        {
            return l1;
        }

        return await CaptureUsingClipboardFallbackAsync(maxChars, l1Target, l1ReadOnlyHint, cancellationToken).ConfigureAwait(true);
    }

    private async Task<SelectionCaptureResult> CaptureUsingClipboardFallbackAsync(
        int maxChars,
        ForegroundTarget l1Target,
        bool l1ReadOnlyHint,
        CancellationToken cancellationToken)
    {
        var target = _textInsertion.CaptureForegroundTarget();
        var procName = ResolveProcessName(target.ProcessId);
        if (IsTerminalProcess(procName))
        {
            return SelectionCaptureResult.BlockedTerminal;
        }
        if (IsPasswordManagerProcess(procName))
        {
            return SelectionCaptureResult.BlockedSensitiveClipboard;
        }

        // 先刷新挂起的剪贴板延迟恢复，避免新旧快照交错。
        _textInsertion.FlushPendingRestore();

        if (CheckCurrentClipboardIsSensitive())
        {
            return SelectionCaptureResult.BlockedSensitiveClipboard;
        }

        var snapshot = TextInsertionService.SnapshotClipboard();
        var baselineSeq = GetClipboardSequenceNumber();

        if (!SendSafeCtrlC())
        {
            return SelectionCaptureResult.Unavailable;
        }

        string? copiedText = null;
        for (int i = 0; i < L2MaxPollIterations; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (GetClipboardSequenceNumber() != baselineSeq)
                {
                    TextInsertionService.RestoreClipboardSnapshotUnconditionally(snapshot, applyExclusionFormats: true);
                }
                return SelectionCaptureResult.None;
            }
            if (GetClipboardSequenceNumber() != baselineSeq)
            {
                copiedText = TryReadClipboardText();
                break;
            }
            try
            {
                await Task.Delay(L2PollIntervalMs, cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                if (GetClipboardSequenceNumber() != baselineSeq)
                {
                    TextInsertionService.RestoreClipboardSnapshotUnconditionally(snapshot, applyExclusionFormats: true);
                }
                return SelectionCaptureResult.None;
            }
        }
        if (copiedText is null && GetClipboardSequenceNumber() != baselineSeq)
        {
            copiedText = TryReadClipboardText();
        }

        if (GetClipboardSequenceNumber() != baselineSeq)
        {
            TextInsertionService.RestoreClipboardSnapshotUnconditionally(snapshot, applyExclusionFormats: true);
        }

        bool isReadOnly = l1ReadOnlyHint
            && l1Target.ProcessId != 0
            && l1Target.ProcessId == target.ProcessId
            && l1Target.Window == target.Window;
        return ClassifyCapturedText(copiedText, maxChars, SelectionSource.Clipboard, target, isReadOnly);
    }

    private static string? TryReadClipboardText()
    {
        try
        {
            return Clipboard.ContainsText(TextDataFormat.UnicodeText)
                ? Clipboard.GetText(TextDataFormat.UnicodeText)
                : (Clipboard.ContainsText() ? Clipboard.GetText() : null);
        }
        catch
        {
            return null;
        }
    }

    private static bool CheckCurrentClipboardIsSensitive()
    {
        try
        {
            bool hasMonitorExclude = FormatExcludeMonitor.Value != 0
                && IsClipboardFormatAvailable(FormatExcludeMonitor.Value);
            int? historyFlag = TryReadClipboardDword("CanIncludeInClipboardHistory");
            int? cloudFlag = TryReadClipboardDword("CanUploadToCloudClipboard");
            return IsSensitiveClipboard(hasMonitorExclude, historyFlag, cloudFlag);
        }
        catch
        {
            return false;
        }
    }

    private static int? TryReadClipboardDword(string formatName)
    {
        try
        {
            var dataObj = Clipboard.GetDataObject();
            if (dataObj is null || !dataObj.GetDataPresent(formatName, false)) return null;
            var raw = dataObj.GetData(formatName, false);
            if (raw is MemoryStream ms && ms.Length >= 4)
            {
                var buf = new byte[4];
                ms.Position = 0;
                if (ms.Read(buf, 0, 4) == 4) return BitConverter.ToInt32(buf, 0);
            }
            else if (raw is byte[] bytes && bytes.Length >= 4)
            {
                return BitConverter.ToInt32(bytes, 0);
            }
        }
        catch
        {
            // 忽略读取异常
        }
        return null;
    }

    private static bool SendSafeCtrlC()
    {
        var sequence = BuildSafeCopySequence(
            ctrlDown: (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0,
            altDown: (GetAsyncKeyState(VK_MENU) & 0x8000) != 0,
            shiftDown: (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0,
            lWinDown: (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0,
            rWinDown: (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0);

        var inputs = new INPUT[sequence.Length];
        for (int i = 0; i < sequence.Length; i++)
        {
            var (vk, keyUp) = sequence[i];
            inputs[i] = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = (ushort)MapVirtualKeyW(vk, 0),
                        dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                        time = 0,
                        dwExtraInfo = SyntheticCopyMagic,
                    },
                },
            };
        }
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    private static string? ResolveProcessName(uint processId)
    {
        if (processId == 0) return null;
        try
        {
            using var proc = Process.GetProcessById((int)processId);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _uiaWorker.Dispose();
    }

    // ─── 单一长寿命 MTA COM 工作线程（不引入 WPF，80ms 硬超时隔离） ──────

    private sealed class UiaMtaWorker : IDisposable
    {
        private sealed record WorkItem(int MaxChars, ManualResetEventSlim Done)
        {
            public bool Succeeded { get; set; }
            public string? Text { get; set; }
            public bool IsReadOnly { get; set; }
        }

        private readonly BlockingCollection<WorkItem> _queue = new(boundedCapacity: 2);
        private Thread? _thread;
        private readonly object _initLock = new();
        private bool _disposed;

        public (bool Ok, string? Text, bool IsReadOnly) TryReadFocusedSelection(int maxChars, int timeoutMs)
        {
            if (_disposed) return (false, null, false);
            EnsureThreadStarted();
            using var done = new ManualResetEventSlim(false);
            var item = new WorkItem(maxChars, done);
            if (!_queue.TryAdd(item))
            {
                // 上一次超时调用仍在后台收尾，直接回落不阻塞热键。
                return (false, null, false);
            }
            if (!done.Wait(timeoutMs))
            {
                return (false, null, false);
            }
            return (item.Succeeded, item.Text, item.IsReadOnly);
        }

        private void EnsureThreadStarted()
        {
            if (_thread is not null) return;
            lock (_initLock)
            {
                if (_thread is not null || _disposed) return;
                _thread = new Thread(RunLoop)
                {
                    IsBackground = true,
                    Name = "VoiceTyper.UiaSelectionWorker",
                };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
            }
        }

        private void RunLoop()
        {
            IUIAutomation? uia = null;
            try
            {
                uia = (IUIAutomation)new CUIAutomation();
            }
            catch (Exception ex)
            {
                AppLog.Warn("selection", $"初始化原生 COM UIAutomation 失败: {ex.Message}");
            }

            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        if (uia is null)
                        {
                            item.Succeeded = false;
                        }
                        else
                        {
                            (item.Succeeded, item.Text, item.IsReadOnly) = ReadSelectionOnce(uia, item.MaxChars);
                        }
                    }
                    catch
                    {
                        item.Succeeded = false;
                        item.Text = null;
                        item.IsReadOnly = false;
                    }
                    finally
                    {
                        try { item.Done.Set(); } catch (ObjectDisposedException) { }
                    }
                }
            }
            finally
            {
                if (uia is not null)
                {
                    try { Marshal.FinalReleaseComObject(uia); } catch { }
                }
            }
        }

        private static (bool Ok, string? Text, bool IsReadOnly) ReadSelectionOnce(IUIAutomation uia, int maxChars)
        {
            IUIAutomationElement? element = null;
            object? rawPattern = null;
            IUIAutomationTextRangeArray? ranges = null;
            try
            {
                element = uia.GetFocusedElement();
                if (element is null) return (false, null, false);

                bool? valueIsReadOnly = TryReadBoolProperty(element, UIA_ValueIsReadOnlyPropertyId);
                int? controlTypeId = TryReadIntProperty(element, UIA_ControlTypePropertyId);
                bool elementReadOnly = ClassifyReadOnly(null, valueIsReadOnly, controlTypeId);

                rawPattern = element.GetCurrentPattern(UIA_TextPatternId);
                if (rawPattern is not IUIAutomationTextPattern textPattern)
                {
                    return (false, null, elementReadOnly);
                }

                ranges = textPattern.GetSelection();
                if (ranges is null) return (true, "", elementReadOnly);

                int count = ranges.Length;
                if (count <= 0) return (true, "", elementReadOnly);

                var sb = new StringBuilder();
                int remaining = maxChars;
                bool? rangeIsReadOnly = null;
                for (int i = 0; i < count && remaining > 0; i++)
                {
                    IUIAutomationTextRange? range = null;
                    try
                    {
                        range = ranges.GetElement(i);
                        if (range is null) continue;
                        if (rangeIsReadOnly is null)
                        {
                            rangeIsReadOnly = TryReadBoolTextAttribute(range, UIA_IsReadOnlyAttributeId);
                        }
                        var part = range.GetText(remaining);
                        if (!string.IsNullOrEmpty(part))
                        {
                            sb.Append(part);
                            remaining -= part.Length;
                        }
                    }
                    finally
                    {
                        if (range is not null) Marshal.FinalReleaseComObject(range);
                    }
                }
                bool isReadOnly = ClassifyReadOnly(rangeIsReadOnly, valueIsReadOnly, controlTypeId);
                return (true, sb.ToString(), isReadOnly);
            }
            catch (COMException)
            {
                return (false, null, false);
            }
            finally
            {
                if (ranges is not null) Marshal.FinalReleaseComObject(ranges);
                if (rawPattern is not null && Marshal.IsComObject(rawPattern)) Marshal.FinalReleaseComObject(rawPattern);
                if (element is not null) Marshal.FinalReleaseComObject(element);
            }
        }

        private static bool? TryReadBoolProperty(IUIAutomationElement element, int propertyId)
        {
            object? value = null;
            try
            {
                value = element.GetCurrentPropertyValue(propertyId);
                return value is bool b ? b : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (value is not null && Marshal.IsComObject(value))
                {
                    try { Marshal.FinalReleaseComObject(value); } catch { }
                }
            }
        }

        private static int? TryReadIntProperty(IUIAutomationElement element, int propertyId)
        {
            object? value = null;
            try
            {
                value = element.GetCurrentPropertyValue(propertyId);
                return value is int i ? i : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (value is not null && Marshal.IsComObject(value))
                {
                    try { Marshal.FinalReleaseComObject(value); } catch { }
                }
            }
        }

        private static bool? TryReadBoolTextAttribute(IUIAutomationTextRange range, int attributeId)
        {
            object? value = null;
            try
            {
                value = range.GetAttributeValue(attributeId);
                return value is bool b ? b : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (value is not null && Marshal.IsComObject(value))
                {
                    try { Marshal.FinalReleaseComObject(value); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
        }
    }

    // ─── 最小原生 COM UIAutomation 声明（严格对齐 UIAutomationClient.h vtable 顺序） ──

    [ComImport, Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
    private class CUIAutomation { }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void _Slot0_CompareElements();
        void _Slot1_CompareRuntimeIds();
        void _Slot2_GetRootElement();
        void _Slot3_ElementFromHandle();
        void _Slot4_ElementFromPoint();
        IUIAutomationElement? GetFocusedElement();
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void _Slot0_SetFocus();
        void _Slot1_GetRuntimeId();
        void _Slot2_FindFirst();
        void _Slot3_FindAll();
        void _Slot4_FindFirstBuildCache();
        void _Slot5_FindAllBuildCache();
        void _Slot6_BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValue(int propertyId);
        void _Slot8_GetCurrentPropertyValueEx();
        void _Slot9_GetCachedPropertyValue();
        void _Slot10_GetCachedPropertyValueEx();
        void _Slot11_GetCurrentPatternAs();
        void _Slot12_GetCachedPatternAs();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object? GetCurrentPattern(int patternId);
    }

    [ComImport, Guid("32EBA289-3583-42C9-9C59-3B6D9A1E9B6A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextPattern
    {
        void _Slot0_RangeFromPoint();
        void _Slot1_RangeFromChild();
        IUIAutomationTextRangeArray? GetSelection();
    }

    [ComImport, Guid("CE4AE76A-E717-4C98-81EA-47371D028EB6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextRangeArray
    {
        int Length { get; }
        IUIAutomationTextRange? GetElement(int index);
    }

    [ComImport, Guid("A543CC6A-F4AE-494B-8239-C814481187A8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextRange
    {
        void _Slot0_Clone();
        void _Slot1_Compare();
        void _Slot2_CompareEndpoints();
        void _Slot3_ExpandToEnclosingUnit();
        void _Slot4_FindAttribute();
        void _Slot5_FindText();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetAttributeValue(int attributeId);
        void _Slot7_GetBoundingRectangles();
        void _Slot8_GetEnclosingElement();
        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetText(int maxLength);
    }
}
