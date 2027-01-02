using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.Services;

internal enum TextInsertionResult
{
    Inserted,
    /// <summary>录音开始到插入之间前台窗口已切换，只把结果复制到剪贴板。</summary>
    FocusChanged,
    SelectionChanged,
    /// <summary>插入前检测到 Alt/Shift/Win 仍被按住——会改变 Ctrl+V 的语义，
    /// 放弃自动粘贴改为复制到剪贴板。</summary>
    ModifiersHeld,
    Failed,
    /// <summary>
    /// 用户原剪贴板的备份还没读完（后台线程在读，来源应用做延迟渲染时可能要数百毫秒）。
    /// 没有改动剪贴板，调用方应稍后重试 <see cref="TextInsertionService.Insert(string, ForegroundTarget)"/>，
    /// 而不是在 UI 线程上阻塞等待——浮窗与其他界面会一起卡住。
    /// </summary>
    BackupPending,
}

/// <summary>前台窗口相对本进程的提权关系。无法判定时为 <see cref="Unknown"/>，避免误判为未提权。</summary>
internal enum ForegroundElevation { NotElevated, Elevated, Unknown }

/// <summary>
/// 文本插入服务：剪贴板 + SendInput Ctrl+V。
/// 必须在 UI 线程调用（剪贴板 API 是 STA-affined）。
/// </summary>
internal sealed class TextInsertionService : ITextInserting
{
    /// <summary>恢复原剪贴板内容前的等待时长；延长至 2s 缓解极慢目标应用读取剪贴板的竞态（双端同步）。</summary>
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromSeconds(2);
    /// <summary>结果卡片内容在剪贴板中的默认暂存时长（关窗后开始倒计时）：方便用户切窗粘贴，到期自动无损恢复原剪贴板。</summary>
    internal static readonly TimeSpan ReadOnlyClipboardRestoreDelay = TimeSpan.FromSeconds(30);

    private CancellationTokenSource? _pendingRestoreCts;

    /// <summary>
    /// 上一次粘贴兜底尚未完成的恢复：记录当时备份的「用户原始剪贴板」快照，以及我们写进
    /// 剪贴板的临时文本和写入后的剪贴板序列号。在临时恢复窗口内再次走粘贴兜底时，若剪贴板
    /// 仍是这次的临时文本（用户没有复制新内容），下一次必须**继承**这份原始快照，而不是把
    /// 当前这段听写临时文本当成「用户原始内容」快照下来——否则连续两次兜底会把用户最初的
    /// 剪贴板永久覆盖掉（对齐 macOS <c>TextInsertionService.PendingRestore</c>）。
    /// </summary>
    private sealed record PendingRestore(ClipboardSnapshot Snapshot, string WrittenText, uint WrittenSequence);
    private PendingRestore? _pendingRestore;
    internal bool HasPendingRestore => _pendingRestore is not null;
    /// <summary>
    /// 最近一次由本进程写入带排除标记的剪贴板序列号（含临时粘贴、30s 结果卡片暂存、兜底复制与 L2 恢复）。
    /// 供 <see cref="SelectionCaptureService"/> 区分「本进程自己打上的排除标记」与「第三方密码管理器敏感剪贴板」，
    /// 避免 L2 恢复剪贴板后把后续 L2 全部误拦截（自锁）。仅在 UI/STA 线程读写。
    /// </summary>
    private uint _lastSelfExcludedSequence;

    internal void MarkSelfExcludedClipboardSequence(uint sequence)
    {
        if (sequence != 0) _lastSelfExcludedSequence = sequence;
    }

    internal bool IsSelfExcludedClipboardSequence(uint currentSequence) =>
        _lastSelfExcludedSequence != 0 && currentSequence == _lastSelfExcludedSequence;

    /// <summary>
    /// 纯函数：连续粘贴兜底时，判断本次是否应继承上一次 pending 的原始快照。
    /// true = 剪贴板仍是上一段听写写入的临时文本且用户未复制新内容，应继承；
    /// false = 剪贴板已变化（用户复制了新内容，或已被别处改写），应重新快照当前内容。
    /// </summary>
    internal static bool ShouldInheritPendingSnapshot(
        uint currentSequence, string? currentText,
        uint pendingWrittenSequence, string pendingWrittenText)
        => currentSequence == pendingWrittenSequence && currentText == pendingWrittenText;

    /// <summary>纯函数：到点的剪贴板恢复是否仍应执行——未被取消，且 pending 仍是它自己登记的那一份。</summary>
    internal static bool ShouldApplyScheduledRestore(bool cancellationRequested, object? currentPending, object scheduledPending)
        => !cancellationRequested && ReferenceEquals(currentPending, scheduledPending);

    /// <summary>识别阶段提前备份好的剪贴板：快照，以及读取完成时的剪贴板序列号。</summary>
    internal sealed record PrefetchedBackup(ClipboardSnapshot Snapshot, uint Sequence);

    /// <summary>
    /// 本轮会话可用的后台备份句柄；只在 UI 线程读写。备份要逐个格式取走剪贴板数据，
    /// 来源应用做延迟渲染（Excel / Word 的大块选区）时可能要数百毫秒，不能放在 UI 线程上做。
    /// 所以在识别阶段（本来就要等推理）先在后台线程备份好，插入时只做一次序列号核对；取消或收尾时清空。
    /// </summary>
    private Task<PrefetchedBackup?>? _prefetch;
    /// <summary>仍在执行中的后台 STA 备份任务；独立于 <see cref="_prefetch"/>，防止取消或超时后叠起多条 STA 读取线程。</summary>
    private Task<PrefetchedBackup?>? _inFlightPrefetch;
    internal Func<Task<PrefetchedBackup?>>? PrefetchStarterForTest;

    /// <summary>
    /// 纯函数：提前备份的快照是否仍可作为"用户原剪贴板"使用。
    /// 剪贴板序列号变了说明用户在识别期间复制了新内容；仍有待恢复的临时文本则说明剪贴板里现在是我们自己写的，
    /// 这两种情况都必须丢弃，走同步重新备份 / 继承上一份原始快照的路径。
    /// </summary>
    internal static bool ShouldUsePrefetchedBackup(bool hasPendingRestore, uint currentSequence, uint snapshotSequence)
        => !hasPendingRestore && currentSequence == snapshotSequence;

    /// <summary>
    /// 立即完成尚在等待中的剪贴板恢复（应用退出前调用）：避免刚听写完就退出，
    /// 用户剪贴板里留着识别文本。只在剪贴板仍是我们写入的内容时才恢复。必须在 UI 线程调用。
    /// </summary>
    public void FlushPendingRestore()
    {
        if (_pendingRestore is not { } pending) return;
        _pendingRestoreCts?.Cancel();
        _pendingRestoreCts = null;
        _pendingRestore = null;
        RestoreClipboardSnapshotIfUnchanged(pending.Snapshot, pending.WrittenText, pending.WrittenSequence);
    }

    /// <summary>
    /// 一份剪贴板内容的真实快照：备份时立即遍历原剪贴板的每个格式并取走数据，
    /// 而不是持有对原剪贴板所有者的 COM 引用——原所有者进程若在恢复前退出，
    /// 持有引用的恢复会静默失败，用户原剪贴板内容永久丢失。
    /// </summary>
    internal sealed class ClipboardSnapshot
    {
        public List<(string Format, object Data)> Entries { get; } = new();
        /// <summary>true = 读取原剪贴板本身失败（区别于"原剪贴板为空"）。恢复阶段绝不
        /// <see cref="Clipboard.Clear"/>，优先保留识别结果、让用户自行复制。</summary>
        public bool ReadFailed { get; set; }
        /// <summary>true = 原剪贴板带有第三方密码管理器的敏感/排除标记，严禁明文写回破坏自动清空契约；
        /// 恢复阶段仅清空本应用写入的临时听写文本。</summary>
        public bool SkipRestore { get; set; }
    }

    /// <summary>单次剪贴板快照总字节预算（16 MB，对齐 macOS），避免超大图片/表格快照耗尽内存或卡顿。</summary>
    internal const long MaxSnapshotTotalBytes = 16L * 1024 * 1024;
    private static readonly Lazy<bool> CachedSelfElevated = new(QuerySelfElevated);

    /// <inheritdoc/>
    public void PrepareForInsert()
    {
        // 上一次插入的临时文本还在剪贴板里：这时备份到的是我们自己写的内容，由 Insert 的继承逻辑处理。
        if (_pendingRestore is not null) return;
        _prefetch = StartOrReuseInFlightPrefetch();
    }

    /// <inheritdoc/>
    public void DiscardPreparedBackup() => _prefetch = null;

    private Task<PrefetchedBackup?> StartOrReuseInFlightPrefetch()
    {
        if (_inFlightPrefetch is { IsCompleted: false } running)
        {
            return running;
        }
        var selfExcludedSeq = _lastSelfExcludedSequence;
        var started = PrefetchStarterForTest is { } custom
            ? custom()
            : SnapshotOnStaThreadAsync(selfExcludedSeq);
        _inFlightPrefetch = started;
        return started;
    }

    /// <summary>剪贴板 API 要求 STA 线程；起一条一次性的后台 STA 线程读取。失败 / 读取期间剪贴板被改动都返回 null。</summary>
    private static Task<PrefetchedBackup?> SnapshotOnStaThreadAsync(uint selfExcludedSequence)
    {
        var done = new TaskCompletionSource<PrefetchedBackup?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var before = GetClipboardSequenceNumber();
                bool treatExclusionAsSensitive = !(selfExcludedSequence != 0 && before == selfExcludedSequence);
                var snapshot = SnapshotClipboard(treatExclusionAsSensitive);
                // 读取期间剪贴板又变了：快照是新旧内容拼出来的，不可信。
                done.SetResult(GetClipboardSequenceNumber() == before ? new PrefetchedBackup(snapshot, before) : null);
            }
            catch (Exception ex)
            {
                AppLog.Debug("input", $"后台备份剪贴板失败，插入时将重新在后台尝试读取: {ex.Message}");
                done.SetResult(null);
            }
        })
        {
            IsBackground = true,
            Name = "VoiceTyper.ClipboardPrefetch",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    public ForegroundTarget CaptureForegroundTarget()
    {
        var window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out var processId);
        return new ForegroundTarget(window, processId);
    }

    public TextInsertionResult Insert(string text, ForegroundTarget expected) =>
        Insert(text, expected.Window, expected.ProcessId);

    /// <summary>改写与回复原子替换选区写回：复用安全剪贴板 + SendInput Ctrl+V 保障一步 Ctrl+Z 撤销。</summary>
    public TextInsertionResult ReplaceSelection(string text, ForegroundTarget expected, Func<bool> verifySelection) =>
        Insert(text, expected.Window, expected.ProcessId, verifySelection);

    ForegroundElevation ITextInserting.CheckForegroundElevation() => CheckForegroundWindowElevation();

    /// <param name="expectedForegroundWindow">录音开始时记录的前台窗口句柄；插入前若与当前
    /// 前台窗口不一致，说明用户已切换焦点，直接放弃插入。</param>
    /// <param name="expectedForegroundProcessId">同一时刻的前台窗口所属进程 id，用于防止
    /// 句柄被系统复用给另一个窗口时误判为"焦点未变化"。</param>
    public TextInsertionResult Insert(string text, IntPtr expectedForegroundWindow, uint expectedForegroundProcessId, Func<bool>? verifySelection = null)
    {
        if (string.IsNullOrEmpty(text)) return TextInsertionResult.Inserted;

        var currentWindow = GetForegroundWindow();
        GetWindowThreadProcessId(currentWindow, out var currentProcessId);
        if (currentWindow != expectedForegroundWindow || currentProcessId != expectedForegroundProcessId)
        {
            return TextInsertionResult.FocusChanged;
        }

        // Alt/Shift/Win 仍按住时 Ctrl+V 会变成别的快捷键，放弃自动粘贴改为复制。
        if (AreNonPasteModifiersHeld())
        {
            return TextInsertionResult.ModifiersHeld;
        }

        // 前置拦截 UIPI 提权目标：Windows 下 SendInput 发往管理员窗口常返回成功计数却被系统静默丢弃，
        // 提前判定可避免误报"已输入"且 2s 后冲掉剪贴板，直接走复制兜底与管理员说明。
        if (CheckForegroundWindowElevation() == ForegroundElevation.Elevated)
        {
            AppLog.Warn("input", "目标窗口已以管理员身份运行，UIPI 会拦截输入注入，提前转走剪贴板兜底");
            return TextInsertionResult.Failed;
        }

        // 备份先于一切对剪贴板的改动：没读完就原样返回，调用方稍后重试。
        var sequenceBeforeCheck = GetClipboardSequenceNumber();
        var backup = TryGetBackup();
        if (backup is null) return TextInsertionResult.BackupPending;
        // 修饰键与备份都已就绪才跨进程复核，避免等待期间改选或反复轮询 UIA。
        if (verifySelection is not null)
        {
            if (!verifySelection()) return TextInsertionResult.SelectionChanged;
            // 跨进程复核可能等待宿主响应。避免在此期间切窗或重新按住修饰键后仍发送粘贴。
            if (CaptureForegroundTarget() != new ForegroundTarget(expectedForegroundWindow, expectedForegroundProcessId))
                return TextInsertionResult.FocusChanged;
            if (AreNonPasteModifiersHeld()) return TextInsertionResult.ModifiersHeld;
            if (sequenceBeforeCheck != GetClipboardSequenceNumber())
            {
                PrepareForInsert();
                return TextInsertionResult.BackupPending;
            }
        }

        // 取消上一轮的剪贴板恢复任务（如果还在等待）
        _pendingRestoreCts?.Cancel();
        _pendingRestoreCts = null;

        if (!TryWriteConcealedText(text))
        {
            AppLog.Error("input", "写入剪贴板失败");
            _pendingRestore = null;
            return TextInsertionResult.Failed;
        }

        var expectedSequence = GetClipboardSequenceNumber();
        MarkSelfExcludedClipboardSequence(expectedSequence);

        if (!SendCtrlV())
        {
            AppLog.Error("input", "SendInput 模拟 Ctrl+V 失败");
            if (RestoreClipboardSnapshotUnconditionally(backup, applyExclusionFormats: true))
            {
                MarkSelfExcludedClipboardSequence(GetClipboardSequenceNumber());
            }
            _pendingRestore = null;
            return TextInsertionResult.Failed;
        }

        ScheduleRestore(backup, text, expectedSequence, RestoreDelay);
        return TextInsertionResult.Inserted;
    }

    private void ScheduleRestore(ClipboardSnapshot backup, string text, uint expectedSequence, TimeSpan delay)
    {
        var pending = new PendingRestore(backup, text, expectedSequence);
        _pendingRestore = pending;
        var cts = new CancellationTokenSource();
        _pendingRestoreCts = cts;
        var effectiveDelay = delay < TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) : delay;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(effectiveDelay, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }

            UiDispatcher.Post(() =>
            {
                // 回到 UI 线程时，这次恢复可能已被后一次插入/兜底接管：只处理仍属于自己的 pending，
                // 否则会清掉后一次的 pending，导致再下一次把识别文本当成"用户原剪贴板"。
                if (!ShouldApplyScheduledRestore(cts.IsCancellationRequested, _pendingRestore, pending)) return;
                RestoreClipboardSnapshotIfUnchanged(pending.Snapshot, pending.WrittenText, pending.WrittenSequence);
                _pendingRestore = null;
                _pendingRestoreCts = null;
            });
        });
    }

    /// <summary>
    /// 将结果卡片内容临时暂存到剪贴板并在 <paramref name="restoreAfter"/> 后自动恢复原剪贴板：
    /// 复用既有原始快照继承与排除历史标记写入；<paramref name="deferRestoreUntilDismiss"/> 为 true 时在卡片展示期间不启动倒计时，
    /// 待关闭卡片调用 <see cref="ScheduleDeferredClipboardRestore"/> 时再开始 30s 倒计时。
    /// </summary>
    public bool CopyTemporarilyToClipboard(string text, TimeSpan restoreAfter) =>
        CopyTemporarilyToClipboard(text, restoreAfter, deferRestoreUntilDismiss: false);

    public bool CopyTemporarilyToClipboard(string text, TimeSpan restoreAfter, bool deferRestoreUntilDismiss)
    {
        var prepared = _prefetch is { IsCompletedSuccessfully: true } task ? task.Result : null;
        _prefetch = null;
        _pendingRestoreCts?.Cancel();
        _pendingRestoreCts = null;

        ClipboardSnapshot backup;
        if (_pendingRestore is { } existing)
        {
            string? current = null;
            try { current = Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch { /* 读取失败按已变化处理，重新快照 */ }
            backup = ShouldInheritPendingSnapshot(
                GetClipboardSequenceNumber(), current,
                existing.WrittenSequence, existing.WrittenText)
                ? existing.Snapshot
                : SnapshotClipboard(treatExclusionAsSensitive: !IsSelfExcludedClipboardSequence(GetClipboardSequenceNumber()));
        }
        else if (prepared is { Snapshot.ReadFailed: false } &&
                 ShouldUsePrefetchedBackup(hasPendingRestore: false, GetClipboardSequenceNumber(), prepared.Sequence))
        {
            // 识别期间的后台备份仍有效，无需再在 UI 线程展开 Excel 等宿主的延迟渲染数据。
            backup = prepared.Snapshot;
        }
        else
        {
            backup = SnapshotClipboard(treatExclusionAsSensitive: !IsSelfExcludedClipboardSequence(GetClipboardSequenceNumber()));
        }

        if (!TryWriteConcealedText(text))
        {
            AppLog.Error("input", "浮卡结果暂存剪贴板失败");
            if (RestoreClipboardSnapshotUnconditionally(backup, applyExclusionFormats: true))
            {
                MarkSelfExcludedClipboardSequence(GetClipboardSequenceNumber());
            }
            _pendingRestore = null;
            return false;
        }

        var expectedSequence = GetClipboardSequenceNumber();
        MarkSelfExcludedClipboardSequence(expectedSequence);
        if (deferRestoreUntilDismiss)
        {
            _pendingRestore = new PendingRestore(backup, text, expectedSequence);
        }
        else
        {
            ScheduleRestore(backup, text, expectedSequence, restoreAfter);
        }
        return true;
    }

    /// <summary>结果卡片关闭后启动延迟剪贴板恢复倒计时；若无待恢复快照或已启动倒计时则为空操作。</summary>
    public void ScheduleDeferredClipboardRestore(TimeSpan delay)
    {
        if (_pendingRestoreCts is not null || _pendingRestore is not { } pending) return;
        ScheduleRestore(pending.Snapshot, pending.WrittenText, pending.WrittenSequence, delay);
    }

    /// <summary>插入失败/焦点已变化或用户主动从历史复制的永久写入：不附加剪贴板历史排除标记，
    /// 让 Win+V 与第三方剪贴板工具正常收录（对齐 macOS <c>copyToClipboard</c>）。</summary>
    public bool CopyToClipboard(string text)
    {
        _prefetch = null;
        _pendingRestoreCts?.Cancel();
        _pendingRestoreCts = null;
        _pendingRestore = null;
        if (TryWritePlainText(text))
        {
            return true;
        }
        AppLog.Error("input", "兜底写入剪贴板失败");
        return false;
    }

    private static bool AreNonPasteModifiersHeld() =>
        (GetAsyncKeyState(VK_MENU) & 0x8000) != 0    // Alt
        || (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0
        || (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
        || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

    /// <summary>
    /// 取备份快照，永不阻塞：
    /// 1. 仍处于上一次粘贴兜底的临时恢复窗口内、且剪贴板未被用户改动 → 继承上一次备份的「用户原始快照」；
    /// 2. 识别阶段的后台预取已完成、且剪贴板序列号没变 → 用它；
    /// 3. 其余情况（没有预取、还在读、读失败、读完后剪贴板又变了）→ 启动一次新的后台预取并返回 null，
    ///    调用方稍后重试。
    /// 第 2 步不再考虑"是否有待恢复的临时文本"：待恢复存在且剪贴板被用户改过时，预取是在改动之后新启动的，
    /// 读到的就是用户的新内容；而预取早于待恢复存在的情形不会出现（听写一次只有一段，
    /// <see cref="PrepareForInsert"/> 在有待恢复时不启动预取）。
    /// </summary>
    private ClipboardSnapshot? TryGetBackup()
    {
        if (_pendingRestore is { } pending)
        {
            string? current = null;
            try { current = Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch { /* 读取失败按"已变化"处理，走重新快照 */ }
            if (ShouldInheritPendingSnapshot(
                    GetClipboardSequenceNumber(), current,
                    pending.WrittenSequence, pending.WrittenText))
            {
                return pending.Snapshot;
            }
        }

        var task = _prefetch;
        if (task is null)
        {
            _prefetch = StartOrReuseInFlightPrefetch();
            return null;
        }
        if (!task.IsCompleted) return null;

        _prefetch = null;
        var prefetched = task.Result; // 已完成且内部捕获了异常，不会 faulted、也不会阻塞
        if (prefetched is not null
            && ShouldUsePrefetchedBackup(hasPendingRestore: false, GetClipboardSequenceNumber(), prefetched.Sequence))
        {
            return prefetched.Snapshot;
        }
        AppLog.Debug("input", "后台备份作废（读取失败或识别期间剪贴板已变化），重新在后台备份");
        _prefetch = StartOrReuseInFlightPrefetch();
        return null;
    }

    private static bool TryWritePlainText(string text)
    {
        try
        {
            var dataObject = new DataObject();
            dataObject.SetData(DataFormats.UnicodeText, true, text);
            Clipboard.SetDataObject(dataObject, copy: true, retryTimes: 5, retryDelay: 20);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Debug("input", $"写入剪贴板失败: {ex.Message}");
            return false;
        }
    }

    private static bool TryWriteConcealedText(string text)
    {
        try
        {
            var dataObject = new DataObject();
            // autoConvert:true——大量粘贴目标仍依赖从 CF_UNICODETEXT 自动派生 CF_TEXT/CF_OEMTEXT，
            // 关掉会影响兼容性；下面的三个剪贴板排除标记是不透明的自定义格式，不涉及自动转换，
            // 各自单独用 autoConvert:false 写入即可。
            dataObject.SetData(DataFormats.UnicodeText, true, text);
            ApplyClipboardExclusionFormats(dataObject);
            Clipboard.SetDataObject(dataObject, copy: true, retryTimes: 5, retryDelay: 20);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Debug("input", $"写入剪贴板失败: {ex.Message}");
            return false;
        }
    }

    private static void ApplyClipboardExclusionFormats(DataObject dataObject)
    {
        // ExcludeClipboardContentFromMonitorProcessing 只要求格式"存在"，数据被忽略。
        dataObject.SetData("ExcludeClipboardContentFromMonitorProcessing", false, new MemoryStream(new byte[] { 0 }));
        // CanIncludeInClipboardHistory / CanUploadToCloudClipboard 的契约要求写 4 字节 DWORD = 0。
        foreach (var format in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
        {
            dataObject.SetData(format, false, new MemoryStream(BitConverter.GetBytes(0)));
        }
    }

    /// <summary>判断某格式是否属于系统剪贴板历史/监控排除标记。</summary>
    internal static bool IsExclusionMarkerFormat(string format) =>
        string.Equals(format, "ExcludeClipboardContentFromMonitorProcessing", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "CanIncludeInClipboardHistory", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "CanUploadToCloudClipboard", StringComparison.OrdinalIgnoreCase);

    internal static bool HasSensitiveExclusionMarker(IDataObject dataObject)
    {
        try
        {
            if (dataObject.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing", false)) return true;
            foreach (var fmt in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            {
                if (!dataObject.GetDataPresent(fmt, false)) continue;
                var raw = dataObject.GetData(fmt, false);
                if (IsZeroDword(raw)) return true;
            }
        }
        catch { /* 忽略探测异常 */ }
        return false;
    }

    private static bool IsZeroDword(object? data) => data switch
    {
        int i => i == 0,
        uint u => u == 0,
        byte[] b when b.Length >= 4 => BitConverter.ToInt32(b, 0) == 0,
        MemoryStream ms when ms.Length >= 4 => ReadFirstInt32(ms) == 0,
        _ => false,
    };

    private static int ReadFirstInt32(MemoryStream ms)
    {
        var pos = ms.Position;
        try
        {
            ms.Position = 0;
            Span<byte> buf = stackalloc byte[4];
            return ms.Read(buf) == 4 ? BitConverter.ToInt32(buf) : 1;
        }
        finally { ms.Position = pos; }
    }

    private static int FormatPriority(string format)
    {
        if (format == DataFormats.UnicodeText || format == DataFormats.Text || format == DataFormats.OemText) return 0;
        if (format == DataFormats.FileDrop) return 1;
        if (format == DataFormats.Rtf || format == DataFormats.Html) return 2;
        return 3;
    }

    internal static long EstimateEntryBytes(object data) => data switch
    {
        string s => (long)s.Length * 2,
        byte[] b => b.Length,
        MemoryStream ms => ms.Length,
        Stream stream when stream.CanSeek => stream.Length,
        string[] arr => arr.Sum(x => (long)(x?.Length ?? 0) * 2),
        System.Drawing.Bitmap bmp => (long)bmp.Width * bmp.Height * 4,
        _ => 4096,
    };

    /// <summary>遍历原剪贴板每个原生格式立即取走数据，构成一份不依赖原剪贴板所有者存活的快照。
    /// 单个格式读取失败会被跳过并只计数，不记内容。</summary>
    internal static ClipboardSnapshot SnapshotClipboard(bool treatExclusionAsSensitive = true)
    {
        IDataObject? original;
        try { original = Clipboard.GetDataObject(); }
        catch (Exception ex)
        {
            AppLog.Debug("input", $"读取原剪贴板失败: {ex.Message}");
            return new ClipboardSnapshot { ReadFailed = true };
        }
        if (original is null) return new ClipboardSnapshot(); // 原剪贴板确实为空（非读取失败）。
        return SnapshotFromDataObject(original, treatExclusionAsSensitive, MaxSnapshotTotalBytes);
    }

    internal static ClipboardSnapshot SnapshotFromDataObject(
        IDataObject original,
        bool treatExclusionAsSensitive = true,
        long maxTotalBytes = MaxSnapshotTotalBytes)
    {
        var snapshot = new ClipboardSnapshot();
        if (treatExclusionAsSensitive && HasSensitiveExclusionMarker(original))
        {
            snapshot.SkipRestore = true;
            return snapshot;
        }

        var formats = original.GetFormats(false);
        Array.Sort(formats, (a, b) => FormatPriority(a).CompareTo(FormatPriority(b)));

        int failedFormats = 0;
        long totalBytes = 0;
        int skippedOversized = 0;
        foreach (var format in formats)
        {
            if (IsExclusionMarkerFormat(format)) continue;
            try
            {
                var data = original.GetData(format, false);
                if (data is not null)
                {
                    var est = EstimateEntryBytes(data);
                    // 严格执行 16MB 硬上限（不设首项豁免），超出立即跳过并释放非托管/流句柄。
                    if (est > maxTotalBytes || totalBytes > maxTotalBytes - est)
                    {
                        if (data is IDisposable disposable)
                        {
                            try { disposable.Dispose(); } catch { /* 忽略释放异常 */ }
                        }
                        skippedOversized++;
                        continue;
                    }
                    totalBytes += est;
                    snapshot.Entries.Add((format, data));
                }
            }
            catch (Exception)
            {
                failedFormats++;
            }
        }
        if (failedFormats > 0 || skippedOversized > 0)
        {
            AppLog.Debug("input", $"剪贴板快照跳过 {failedFormats} 个不可读格式、{skippedOversized} 个超限格式");
        }
        if (failedFormats > 0 && snapshot.Entries.Count == 0) snapshot.ReadFailed = true;
        return snapshot;
    }

    internal static bool RestoreClipboardSnapshotUnconditionally(ClipboardSnapshot snapshot, bool applyExclusionFormats = false)
    {
        try
        {
            if (snapshot.ReadFailed)
            {
                // 读取原剪贴板失败时：不清空、不覆盖，保留识别结果让用户自行复制。
                AppLog.Debug("input", "原剪贴板此前读取失败，保留识别结果不做清空");
                return false;
            }
            if (snapshot.SkipRestore)
            {
                // 原剪贴板来自密码管理器敏感内容：仅清掉我们写入的临时听写文本，绝不把明文密码重新写回剪贴板。
                Clipboard.Clear();
                return true;
            }
            if (snapshot.Entries.Count == 0)
            {
                // 原剪贴板确实为空：不能"什么都不做"，否则我们写入的识别文本会永久留在剪贴板。
                Clipboard.Clear();
                return true;
            }

            var restored = new DataObject();
            foreach (var (format, data) in snapshot.Entries)
            {
                if (data is MemoryStream ms && ms.CanSeek) ms.Position = 0;
                restored.SetData(format, false, data);
            }
            if (applyExclusionFormats)
            {
                ApplyClipboardExclusionFormats(restored);
            }
            Clipboard.SetDataObject(restored, copy: true, retryTimes: 5, retryDelay: 20);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Debug("input", $"恢复剪贴板失败: {ex.GetType().Name}");
            return false;
        }
    }

    private void RestoreClipboardSnapshotIfUnchanged(ClipboardSnapshot snapshot, string expectedText, uint expectedSequence)
    {
        try
        {
            // 序列号 + 内容双重守卫：确保不会覆盖用户在等待期间新复制的内容。
            if (GetClipboardSequenceNumber() != expectedSequence) return;

            string? current = null;
            try { current = Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch { /* swallow */ }
            if (current != expectedText) return;

            // 恢复用户原剪贴板时带排除标记，避免 Win+V / 云剪贴板在每次听写后重复收录旧条目，
            // 并登记本进程自排除序列号以免后续 L2 或预取误判为第三方敏感剪贴板。
            if (RestoreClipboardSnapshotUnconditionally(snapshot, applyExclusionFormats: true)
                && !snapshot.SkipRestore && snapshot.Entries.Count > 0)
            {
                MarkSelfExcludedClipboardSequence(GetClipboardSequenceNumber());
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug("input", $"恢复剪贴板失败（忽略）: {ex.Message}");
        }
    }

    /// <summary>
    /// UIPI（User Interface Privilege Isolation）会阻止非提权进程向提权窗口的
    /// <c>SendInput</c> 生效——在以管理员身份运行的记事本/终端里听写会静默失败。
    /// 读取前台进程令牌的 TokenElevation 与本进程比较。无法判定时返回
    /// <see cref="ForegroundElevation.Unknown"/> 而不是一律当作未提权。
    /// </summary>
    public static ForegroundElevation CheckForegroundWindowElevation()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return ForegroundElevation.Unknown;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return ForegroundElevation.Unknown;

        var hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            // 连"受限查询"句柄都打不开：目标权限比本进程高的强信号。
            return ForegroundElevation.Elevated;
        }
        try
        {
            if (!OpenProcessToken(hProcess, TOKEN_QUERY, out var hToken))
            {
                return ForegroundElevation.Unknown;
            }
            try
            {
                if (!GetTokenInformation(hToken, TokenElevation, out var targetElevated, (uint)sizeof(uint), out uint _))
                {
                    return ForegroundElevation.Unknown;
                }
                // 目标已提权而本进程未提权 → UIPI 会拦 SendInput；其余情况不拦。
                if (targetElevated != 0 && !IsSelfElevated())
                {
                    return ForegroundElevation.Elevated;
                }
                return ForegroundElevation.NotElevated;
            }
            finally { CloseHandle(hToken); }
        }
        finally { CloseHandle(hProcess); }
    }

    private static bool IsSelfElevated() => CachedSelfElevated.Value;

    private static bool QuerySelfElevated()
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var hToken)) return false;
            try
            {
                return GetTokenInformation(hToken, TokenElevation, out var elevated, (uint)sizeof(uint), out uint _)
                    && elevated != 0;
            }
            finally { CloseHandle(hToken); }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 粘贴所需的按键序列。物理 Ctrl 已按住（热键含 Ctrl 且用户还没松手）时只发 V：
    /// 此时再注入 Ctrl 抬起，目标应用会认为 Ctrl 已松开，粘贴变成单独的 V，
    /// 之后用户真正松开 Ctrl 时又多出一次抬起事件。
    /// </summary>
    internal static (ushort Vk, bool KeyUp)[] BuildPasteSequence(bool ctrlAlreadyDown) =>
        ctrlAlreadyDown
            ? new[] { ((ushort)VK_V, false), ((ushort)VK_V, true) }
            : new[]
            {
                ((ushort)VK_CONTROL, false), ((ushort)VK_V, false), ((ushort)VK_V, true), ((ushort)VK_CONTROL, true),
            };

    private static bool SendCtrlV()
    {
        var sequence = BuildPasteSequence(ctrlAlreadyDown: (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0);
        var inputs = new INPUT[sequence.Length];
        for (int i = 0; i < sequence.Length; i++) inputs[i] = MakeKeyInput(sequence[i].Vk, sequence[i].KeyUp);

        var sent = SendInput((uint)inputs.Length, inputs, System.Runtime.InteropServices.Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    private static INPUT MakeKeyInput(ushort vk, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                // 同时带上扫描码（不加 KEYEVENTF_SCANCODE，仍按虚拟键解释）：个别应用（远程桌面、部分 Java / 游戏
                // 类窗口）读的是扫描码，只给虚拟键会被当成没有按键。
                wScan = (ushort)MapVirtualKeyW(vk, 0),
                dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                time = 0,
                dwExtraInfo = SyntheticPasteMagic,
            },
        },
    };
}
