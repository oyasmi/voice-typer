using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.Services;

internal sealed partial class SelectionCaptureService
{
    // ─── 单一长寿命 MTA COM 工作线程（优先 CUIAutomation8，零 WPF，硬超时隔离） ──

    private sealed class UiaMtaWorker : IDisposable
    {
        private sealed record WorkItem(
            IntPtr ForegroundHwnd,
            string ProcessName,
            int MaxChars,
            int BudgetMs,
            long DeadlineTicks,
            int ActivationRetries,
            bool? Win32EditReadOnly,
            TaskCompletionSource<UiaProbeResult> Completion,
            CancellationToken CancellationToken);

        private readonly BlockingCollection<WorkItem> _queue = new(boundedCapacity: 2);
        private Thread? _thread;
        private readonly object _initLock = new();
        private bool _disposed;

        private static UiaProbeResult FailureResult(string failureTag) =>
            new(false, null, EditabilityConfidence.Uncertain, EditabilityBasis.Unknown, false, ReadOnlySignal.Indeterminate, false, null, null, false, "uia", failureTag);

        public void Warmup()
        {
            if (_disposed) return;
            EnsureThreadStarted();
        }

        public async Task<UiaProbeResult> ReadSelectionAsync(
            IntPtr foregroundHwnd,
            string processName,
            int maxChars,
            int timeoutMs,
            int activationRetries,
            bool? win32EditReadOnly,
            CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return FailureResult("disposed");
            }
            EnsureThreadStarted();
            var done = new TaskCompletionSource<UiaProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            long deadlineTicks = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
            var item = new WorkItem(foregroundHwnd, processName, maxChars, timeoutMs, deadlineTicks, activationRetries, win32EditReadOnly, done, cancellationToken);
            if (!_queue.TryAdd(item))
            {
                return FailureResult("busy");
            }
            try
            {
                // 写回前的短预算同步复核也复用此方法，完成时不能依赖 UI 消息泵。
                return await done.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return FailureResult("timeout");
            }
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
            IUIAutomationTreeWalker? walker = null;
            IUIAutomationCondition? documentCondition = null;
            try
            {
                uia = CreateUiaInstance();
                if (uia is not null)
                {
                    try { walker = uia.ControlViewWalker; } catch { }
                    try { documentCondition = uia.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_DocumentControlTypeId); } catch { }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("selection", $"初始化原生 COM UIAutomation 失败: {ex.Message}");
            }

            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    if (item.CancellationToken.IsCancellationRequested)
                    {
                        item.Completion.TrySetCanceled(item.CancellationToken);
                        continue;
                    }
                    UiaProbeResult result;
                    try
                    {
                        if (Stopwatch.GetTimestamp() >= item.DeadlineTicks)
                        {
                            result = FailureResult("expired");
                        }
                        else if (uia is null)
                        {
                            result = FailureResult("init_null");
                        }
                        else
                        {
                            result = ReadSelectionWithRetry(uia, walker, documentCondition, item);
                        }
                    }
                    catch (Exception ex)
                    {
                        result = FailureResult(ex.GetType().Name);
                    }
                    item.Completion.TrySetResult(result);
                }
            }
            finally
            {
                SafeRelease(documentCondition);
                SafeRelease(walker);
                SafeRelease(uia);
            }
        }

        private static IUIAutomation? CreateUiaInstance()
        {
            try
            {
                var uia8 = (IUIAutomation)new CUIAutomation8();
                if (uia8 is IUIAutomation2 uia2)
                {
                    try
                    {
                        uia2.SetConnectionTimeout(L1UiaTransactionTimeoutMs);
                        uia2.SetTransactionTimeout(L1UiaTransactionTimeoutMs);
                    }
                    catch
                    {
                        // 忽略不支持超时设置的旧环境
                    }
                }
                return uia8;
            }
            catch
            {
                return (IUIAutomation)new CUIAutomation();
            }
        }

        private static UiaProbeResult ReadSelectionWithRetry(
            IUIAutomation uia,
            IUIAutomationTreeWalker? walker,
            IUIAutomationCondition? documentCondition,
            WorkItem item)
        {
            var deadlineTicks = item.DeadlineTicks;
            if (GetForegroundWindow() != item.ForegroundHwnd)
                return FailureResult("focus_changed") with { Conflict = true };
            var result = ReadSelectionOnce(uia, walker, documentCondition, item.ForegroundHwnd, item.ProcessName, item.MaxChars, item.Win32EditReadOnly, deadlineTicks);

            if (item.ActivationRetries <= 0 || result.HasSelectionEvidence || result.ConfirmedEmpty)
            {
                return result;
            }

            // Chromium/Electron 首次接触 UIA 会触发渲染器异步构建 AX 树：做至多 2 次短间隔重试。
            for (int attempt = 0; attempt < item.ActivationRetries; attempt++)
            {
                var remainingMs = (deadlineTicks - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                if (remainingMs <= L1ActivationRetryDelayMs + 10) break;

                // 取消时尽早让出唯一的 UIA 工作线程，不在超时或切窗后重新读取。
                if (item.CancellationToken.IsCancellationRequested
                    || item.CancellationToken.WaitHandle.WaitOne(L1ActivationRetryDelayMs)
                    || Stopwatch.GetTimestamp() >= deadlineTicks) break;
                if (GetForegroundWindow() != item.ForegroundHwnd)
                    return FailureResult("focus_changed") with { Conflict = true };
                var retry = ReadSelectionOnce(uia, walker, documentCondition, item.ForegroundHwnd, item.ProcessName, item.MaxChars, item.Win32EditReadOnly, deadlineTicks);
                result = retry;
                if (retry.HasSelectionEvidence || retry.ConfirmedEmpty)
                {
                    return retry with { PathTag = $"{retry.PathTag}+act{attempt + 1}" };
                }
            }

            return result;
        }

        private static UiaProbeResult ReadSelectionOnce(
            IUIAutomation uia,
            IUIAutomationTreeWalker? walker,
            IUIAutomationCondition? documentCondition,
            IntPtr foregroundHwnd,
            string processName,
            int maxChars,
            bool? win32EditReadOnly,
            long deadlineTicks)
        {
            IUIAutomationElement? focused = null;
            try
            {
                focused = uia.GetFocusedElement();
                bool isBrowser = IsBrowserProcess(processName);
                bool? valueIsReadOnly = focused is not null ? TryReadExplicitBoolProperty(focused, UIA_ValueIsReadOnlyPropertyId) : null;
                int? focusedCtrlType = focused is not null ? TryReadIntProperty(focused, UIA_ControlTypePropertyId) : null;
                string? focusedAriaRole = focused is not null ? TryReadStringProperty(focused, UIA_AriaRolePropertyId) : null;
                string? focusedClassName = focused is not null ? TryReadStringProperty(focused, UIA_ClassNamePropertyId) : null;
                string? focusedName = focused is not null ? TryReadStringProperty(focused, UIA_NamePropertyId) : null;
                string? focusedAutomationId = focused is not null ? TryReadStringProperty(focused, UIA_AutomationIdPropertyId) : null;
                var focusedSignal = ClassifyElementReadOnlySignal(valueIsReadOnly, focusedCtrlType, focusedAriaRole, win32EditReadOnly);
                UiaProbeResult WithFocusMeta(UiaProbeResult r) => r with
                {
                    FocusedClassName = focusedClassName,
                    FocusedName = focusedName,
                    FocusedAutomationId = focusedAutomationId,
                };

                // 1) 直接查焦点元素自身的 TextPattern
                UiaProbeResult? directEmptyHit = null;
                if (focused is not null)
                {
                    var directHit = TryExtractSelectionFromElement(
                        focused,
                        walker,
                        maxChars,
                        focusedSignal,
                        focusedAncestorEditable: false,
                        focusedCtrlType,
                        focusedAriaRole,
                        fromDocumentContainer: focusedCtrlType == UIA_DocumentControlTypeId,
                        isBrowserProcess: isBrowser,
                        pathTag: "focused",
                        deadlineTicks);

                    if (directHit is not null)
                    {
                        if (directHit.HasSelectionEvidence) return WithFocusMeta(directHit);
                        if (directHit.ConfirmedEmpty && focusedSignal == ReadOnlySignal.Editable)
                        {
                            return WithFocusMeta(directHit);
                        }
                        // 焦点自身实现 TextPattern 且明确空选区：先记录，待祖先与 Document 均无选区后再确证空选区。
                        directEmptyHit = WithFocusMeta(directHit);
                    }

                    // 2) TextChildPattern.TextContainer（网页/富文本内嵌子节点指向其 TextPattern 容器）
                    if (Stopwatch.GetTimestamp() < deadlineTicks)
                    {
                        var childHit = TryExtractViaTextChildContainer(
                            focused,
                            walker,
                            maxChars,
                            focusedSignal,
                            focusedCtrlType,
                            focusedAriaRole,
                            isBrowser,
                            deadlineTicks);
                        if (childHit is not null && childHit.HasSelectionEvidence)
                        {
                            return WithFocusMeta(childHit);
                        }
                    }

                    // 3) 沿 ControlViewWalker 向上爬树（停在 Window）寻找实现 TextPattern 的祖先（如 Edge/Chrome Document）
                    if (walker is not null && Stopwatch.GetTimestamp() < deadlineTicks)
                    {
                        var (ancestorHit, focusedAncestorEditable) = TryExtractViaAncestors(
                            focused,
                            walker,
                            maxChars,
                            focusedSignal,
                            focusedCtrlType,
                            focusedAriaRole,
                            isBrowser,
                            deadlineTicks);
                        if (ancestorHit is not null && ancestorHit.HasSelectionEvidence)
                        {
                            return WithFocusMeta(ancestorHit);
                        }

                        // 若祖先未命中，继续看第 4 步前先保留已采到的祖先可编辑信号
                        if (isBrowser
                            && documentCondition is not null
                            && foregroundHwnd != IntPtr.Zero
                            && Stopwatch.GetTimestamp() < deadlineTicks)
                        {
                            var docHit = TryExtractFromWindowDocument(
                                uia,
                                walker,
                                documentCondition,
                                foregroundHwnd,
                                maxChars,
                                focusedSignal,
                                focusedAncestorEditable,
                                focusedCtrlType,
                                focusedAriaRole,
                                deadlineTicks);
                            if (docHit is not null && docHit.HasSelectionEvidence)
                            {
                                return WithFocusMeta(docHit);
                            }
                        }

                        if (directEmptyHit is not null)
                        {
                            return WithFocusMeta(directEmptyHit);
                        }

                        if (ancestorHit is not null)
                        {
                            return WithFocusMeta(ancestorHit);
                        }

                        var (fallbackConf, fallbackBasis) = ResolveEditabilityConfidence(
                            null, ReadOnlySignal.Indeterminate, false, focusedSignal, focusedAncestorEditable,
                            focusedCtrlType == UIA_DocumentControlTypeId, focusedCtrlType, isBrowser);
                        return WithFocusMeta(new UiaProbeResult(
                            Ok: false,
                            Text: null,
                            Editability: fallbackConf,
                            Basis: fallbackBasis,
                            ConfirmedEmpty: false,
                            FocusedSignal: focusedSignal,
                            FocusedAncestorEditable: focusedAncestorEditable,
                            FocusedControlTypeId: focusedCtrlType,
                            FocusedAriaRole: focusedAriaRole,
                            FromDocumentContainer: focusedCtrlType == UIA_DocumentControlTypeId,
                            PathTag: "focused",
                            FailureTag: "no_text_pattern"));
                    }
                }

                // 4) 焦点元素为空（或无 walker）时，对浏览器从前台窗口找 Document
                if (isBrowser
                    && documentCondition is not null
                    && foregroundHwnd != IntPtr.Zero
                    && Stopwatch.GetTimestamp() < deadlineTicks)
                {
                    var docHit = TryExtractFromWindowDocument(
                        uia,
                        walker,
                        documentCondition,
                        foregroundHwnd,
                        maxChars,
                        focusedSignal,
                        focusedAncestorEditable: false,
                        focusedCtrlType,
                        focusedAriaRole,
                        deadlineTicks);
                    if (docHit is not null && docHit.HasSelectionEvidence)
                    {
                        return WithFocusMeta(docHit);
                    }
                }

                if (directEmptyHit is not null)
                {
                    return WithFocusMeta(directEmptyHit);
                }

                var (endConf, endBasis) = ResolveEditabilityConfidence(
                    null, ReadOnlySignal.Indeterminate, false, focusedSignal, false,
                    focusedCtrlType == UIA_DocumentControlTypeId, focusedCtrlType, isBrowser);
                return WithFocusMeta(new UiaProbeResult(
                    Ok: false,
                    Text: null,
                    Editability: endConf,
                    Basis: endBasis,
                    ConfirmedEmpty: false,
                    FocusedSignal: focusedSignal,
                    FocusedAncestorEditable: false,
                    FocusedControlTypeId: focusedCtrlType,
                    FocusedAriaRole: focusedAriaRole,
                    FromDocumentContainer: focusedCtrlType == UIA_DocumentControlTypeId,
                    PathTag: focused is null ? "no_focus" : "focused",
                    FailureTag: focused is null ? "focused_null" : "no_text_pattern"));
            }
            catch (COMException ex)
            {
                return FailureResult($"com_0x{ex.HResult:X8}");
            }
            finally
            {
                SafeRelease(focused);
            }
        }

        private static UiaProbeResult? TryExtractViaTextChildContainer(
            IUIAutomationElement focused,
            IUIAutomationTreeWalker? walker,
            int maxChars,
            ReadOnlySignal focusedSignal,
            int? focusedCtrlType,
            string? focusedAriaRole,
            bool isBrowserProcess,
            long deadlineTicks)
        {
            object? rawChildPattern = null;
            IUIAutomationElement? container = null;
            try
            {
                rawChildPattern = focused.GetCurrentPattern(UIA_TextChildPatternId);
                if (rawChildPattern is not IUIAutomationTextChildPattern textChild) return null;

                container = textChild.TextContainer;
                if (container is null || ReferenceEquals(container, focused)) return null;

                int? containerType = TryReadIntProperty(container, UIA_ControlTypePropertyId);
                return TryExtractSelectionFromElement(
                    container,
                    walker,
                    maxChars,
                    focusedSignal,
                    focusedAncestorEditable: false,
                    focusedCtrlType,
                    focusedAriaRole,
                    fromDocumentContainer: containerType == UIA_DocumentControlTypeId,
                    isBrowserProcess: isBrowserProcess,
                    pathTag: "text_child",
                    deadlineTicks);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (container is not null && !ReferenceEquals(container, focused)) SafeRelease(container);
                SafeRelease(rawChildPattern);
            }
        }

        private static (UiaProbeResult? Hit, bool FocusedAncestorEditable) TryExtractViaAncestors(
            IUIAutomationElement focused,
            IUIAutomationTreeWalker walker,
            int maxChars,
            ReadOnlySignal focusedSignal,
            int? focusedCtrlType,
            string? focusedAriaRole,
            bool isBrowserProcess,
            long deadlineTicks)
        {
            bool ancestorEditable = false;
            bool passedDocument = focusedCtrlType == UIA_DocumentControlTypeId;
            IUIAutomationElement current = focused;
            UiaProbeResult? emptyResult = null;

            for (int hop = 0; hop < L1MaxAncestorHops && Stopwatch.GetTimestamp() < deadlineTicks; hop++)
            {
                IUIAutomationElement? parent = null;
                try
                {
                    parent = walker.GetParentElement(current);
                }
                catch
                {
                    break;
                }

                if (!ReferenceEquals(current, focused)) SafeRelease(current);
                if (parent is null) return (emptyResult, ancestorEditable);
                current = parent;

                int? ct = TryReadIntProperty(current, UIA_ControlTypePropertyId);
                if (ct == UIA_WindowControlTypeId)
                {
                    SafeRelease(current);
                    return (emptyResult, ancestorEditable);
                }

                if (!passedDocument && ct != UIA_DocumentControlTypeId)
                {
                    bool? valRo = TryReadExplicitBoolProperty(current, UIA_ValueIsReadOnlyPropertyId);
                    string? aria = TryReadStringProperty(current, UIA_AriaRolePropertyId);
                    if (ClassifyElementReadOnlySignal(valRo, ct, aria) == ReadOnlySignal.Editable)
                    {
                        ancestorEditable = true;
                    }
                }

                bool isDoc = ct == UIA_DocumentControlTypeId;
                var hit = TryExtractSelectionFromElement(
                    current,
                    walker,
                    maxChars,
                    focusedSignal,
                    ancestorEditable,
                    focusedCtrlType,
                    focusedAriaRole,
                    fromDocumentContainer: isDoc,
                    isBrowserProcess: isBrowserProcess,
                    pathTag: isDoc ? "ancestor_doc" : "ancestor",
                    deadlineTicks);

                if (hit is not null)
                {
                    if (hit.HasSelectionEvidence)
                    {
                        SafeRelease(current);
                        return (hit, ancestorEditable);
                    }
                    emptyResult ??= hit;
                }

                if (isDoc) passedDocument = true;
            }

            if (!ReferenceEquals(current, focused)) SafeRelease(current);
            return (emptyResult, ancestorEditable);
        }

        private static UiaProbeResult? TryExtractFromWindowDocument(
            IUIAutomation uia,
            IUIAutomationTreeWalker? walker,
            IUIAutomationCondition documentCondition,
            IntPtr foregroundHwnd,
            int maxChars,
            ReadOnlySignal focusedSignal,
            bool focusedAncestorEditable,
            int? focusedCtrlType,
            string? focusedAriaRole,
            long deadlineTicks)
        {
            IUIAutomationElement? windowEl = null;
            IUIAutomationElement? docEl = null;
            try
            {
                windowEl = uia.ElementFromHandle(foregroundHwnd);
                if (windowEl is null || Stopwatch.GetTimestamp() >= deadlineTicks) return null;

                docEl = windowEl.FindFirst(TreeScope_Descendants, documentCondition);
                if (docEl is null || Stopwatch.GetTimestamp() >= deadlineTicks) return null;

                var result = TryExtractSelectionFromElement(
                    docEl,
                    walker,
                    maxChars,
                    focusedSignal,
                    focusedAncestorEditable,
                    focusedCtrlType,
                    focusedAriaRole,
                    fromDocumentContainer: true,
                    isBrowserProcess: true,
                    pathTag: "win_doc",
                    deadlineTicks);
                // 焦点输入框与窗口内首个文档没有可证明的归属关系。
                if (result is { HasSelectionEvidence: true }
                    && (focusedSignal == ReadOnlySignal.Editable || focusedAncestorEditable))
                    return result with { Text = null, Conflict = true };
                return result;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (docEl is not null && !ReferenceEquals(docEl, windowEl)) SafeRelease(docEl);
                SafeRelease(windowEl);
            }
        }

        private static UiaProbeResult? TryExtractSelectionFromElement(
            IUIAutomationElement providerElement,
            IUIAutomationTreeWalker? walker,
            int maxChars,
            ReadOnlySignal focusedSignal,
            bool focusedAncestorEditable,
            int? focusedCtrlType,
            string? focusedAriaRole,
            bool fromDocumentContainer,
            bool isBrowserProcess,
            string pathTag,
            long deadlineTicks)
        {
            object? rawPattern = null;
            IUIAutomationTextRangeArray? ranges = null;
            try
            {
                rawPattern = providerElement.GetCurrentPattern(UIA_TextPatternId);
                if (rawPattern is not IUIAutomationTextPattern textPattern) return null;

                ranges = textPattern.GetSelection();
                // 空集合没有插入点证据。只有同一范围首尾重合才可确认空选区。
                if (ranges is null || ranges.Length <= 0) return null;
                int count = ranges.Length;
                bool missingText = false;
                bool degenerate = false;

                var sb = new StringBuilder();
                int remaining = maxChars;
                bool? rangeIsReadOnly = null;
                ReadOnlySignal enclosingSignal = ReadOnlySignal.Indeterminate;
                bool enclosingAncestorEditable = false;
                bool inspectedEnclosing = false;

                for (int i = 0; i < count && remaining > 0; i++)
                {
                    IUIAutomationTextRange? range = null;
                    try
                    {
                        range = ranges.GetElement(i);
                        if (range is null) return null;

                        var part = range.GetText(remaining);
                        if (string.IsNullOrEmpty(part))
                        {
                            // UIA 的 Start 和 End 端点分别为 0、1。
                            if (range.CompareEndpoints(0, range, 1) == 0) degenerate = true;
                            else missingText = true;
                            continue;
                        }

                        AppendRangePart(sb, part, ref remaining);

                        if (rangeIsReadOnly is null)
                        {
                            rangeIsReadOnly = TryReadBoolTextAttribute(range, UIA_IsReadOnlyAttributeId);
                        }
                        if (rangeIsReadOnly is null && !inspectedEnclosing && Stopwatch.GetTimestamp() < deadlineTicks)
                        {
                            inspectedEnclosing = true;
                            (enclosingSignal, enclosingAncestorEditable) = InspectRangeEnclosingReadOnly(range, walker, deadlineTicks);
                        }
                    }
                    finally
                    {
                        SafeRelease(range);
                    }
                }

                var text = sb.ToString();
                var (editability, basis) = text.Length > 0
                    ? ResolveEditabilityConfidence(
                        rangeIsReadOnly,
                        enclosingSignal,
                        enclosingAncestorEditable,
                        focusedSignal,
                        focusedAncestorEditable,
                        fromDocumentContainer,
                        focusedCtrlType,
                        isBrowserProcess)
                    : (EditabilityConfidence.Uncertain, EditabilityBasis.Unknown);

                return new UiaProbeResult(
                    Ok: true,
                    Text: text,
                    Editability: LimitRangeEditability(editability, count, pathTag == "win_doc"),
                    Basis: basis,
                    ConfirmedEmpty: degenerate && text.Length == 0 && !missingText,
                    FocusedSignal: focusedSignal,
                    FocusedAncestorEditable: focusedAncestorEditable,
                    FocusedControlTypeId: focusedCtrlType,
                    FocusedAriaRole: focusedAriaRole,
                    FromDocumentContainer: fromDocumentContainer,
                    PathTag: pathTag,
                    Conflict: missingText,
                    Multiple: count > 1);
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(ranges);
                SafeRelease(rawPattern);
            }
        }

        /// <summary>
        /// 定位选区最内层包裹元素并向上检查至 <c>Document</c>/<c>Window</c>（严禁越界爬入浏览器外壳），
        /// 对齐 macOS <c>resolveWebSelectionReadOnlyContext</c> 与 <c>hasEditableAncestor(stopAtWebArea: true)</c>。
        /// </summary>
        private static (ReadOnlySignal EnclosingSignal, bool AncestorEditable) InspectRangeEnclosingReadOnly(
            IUIAutomationTextRange range,
            IUIAutomationTreeWalker? walker,
            long deadlineTicks)
        {
            IUIAutomationElement? enclosing = null;
            try
            {
                enclosing = range.GetEnclosingElement();
                if (enclosing is null) return (ReadOnlySignal.Indeterminate, false);

                bool? valRo = TryReadExplicitBoolProperty(enclosing, UIA_ValueIsReadOnlyPropertyId);
                int? ct = TryReadIntProperty(enclosing, UIA_ControlTypePropertyId);
                string? aria = TryReadStringProperty(enclosing, UIA_AriaRolePropertyId);
                var signal = ClassifyElementReadOnlySignal(valRo, ct, aria);

                if (signal == ReadOnlySignal.Editable) return (signal, false);
                if (walker is null || ct is UIA_DocumentControlTypeId or UIA_WindowControlTypeId)
                {
                    return (signal, false);
                }

                IUIAutomationElement current = enclosing;
                for (int hop = 0; hop < L1MaxEnclosingAncestorHops && Stopwatch.GetTimestamp() < deadlineTicks; hop++)
                {
                    IUIAutomationElement? parent = null;
                    try { parent = walker.GetParentElement(current); }
                    catch { break; }

                    if (!ReferenceEquals(current, enclosing)) SafeRelease(current);
                    if (parent is null) return (signal, false);
                    current = parent;

                    int? pct = TryReadIntProperty(current, UIA_ControlTypePropertyId);
                    if (pct is UIA_DocumentControlTypeId or UIA_WindowControlTypeId)
                    {
                        SafeRelease(current);
                        return (signal, false);
                    }

                    bool? pValRo = TryReadExplicitBoolProperty(current, UIA_ValueIsReadOnlyPropertyId);
                    string? pAria = TryReadStringProperty(current, UIA_AriaRolePropertyId);
                    if (ClassifyElementReadOnlySignal(pValRo, pct, pAria) == ReadOnlySignal.Editable)
                    {
                        SafeRelease(current);
                        return (signal, true);
                    }
                }
                if (!ReferenceEquals(current, enclosing)) SafeRelease(current);
                return (signal, false);
            }
            catch
            {
                return (ReadOnlySignal.Indeterminate, false);
            }
            finally
            {
                SafeRelease(enclosing);
            }
        }

        /// <summary>
        /// 使用 <c>GetCurrentPropertyValueEx(..., ignoreDefaultValue: 1)</c> 读取显式布尔属性：
        /// 控件不支持该属性时 UIA 返回 <c>ReservedNotSupportedValue</c>（COM 对象，非 bool），从而安全映射为 <c>null</c>，
        /// 彻底避免 <c>UIA_ValueIsReadOnlyPropertyId</c> 在无 ValuePattern 时默认返回 <c>true</c> 的陷阱。
        /// </summary>
        private static bool? TryReadExplicitBoolProperty(IUIAutomationElement element, int propertyId)
        {
            object? value = null;
            try
            {
                value = element.GetCurrentPropertyValueEx(propertyId, ignoreDefaultValue: 1);
                return value is bool b ? b : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(value);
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
                SafeRelease(value);
            }
        }

        private static string? TryReadStringProperty(IUIAutomationElement element, int propertyId)
        {
            object? value = null;
            try
            {
                value = element.GetCurrentPropertyValueEx(propertyId, ignoreDefaultValue: 1);
                return value is string s && !string.IsNullOrWhiteSpace(s) ? s : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(value);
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
                SafeRelease(value);
            }
        }

        private static void SafeRelease(object? comObject)
        {
            if (comObject is not null && Marshal.IsComObject(comObject))
            {
                try { Marshal.ReleaseComObject(comObject); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
        }
    }
}
