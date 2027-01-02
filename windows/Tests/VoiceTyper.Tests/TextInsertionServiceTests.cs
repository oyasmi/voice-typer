using System;
using System.Collections.Generic;
using VoiceTyper.Services;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 连续粘贴兜底时的 pending 快照继承判定（对齐 macOS
/// <c>TextInsertionServiceTests</c> 的 <c>shouldInheritPendingSnapshot</c> 系列）：
/// 避免第二次兜底把用户最初的剪贴板当成"用户内容"重新快照、进而永久覆盖掉。
/// </summary>
public class TextInsertionServiceTests
{
    /// <summary>临时恢复窗口内再次兜底，剪贴板仍是上一段听写写入的临时文本、序列号未变：
    /// 必须继承上一次备份的「用户原始快照」。</summary>
    [Fact]
    public void Inherits_WhenClipboardStillHoldsPreviousDictationText()
    {
        Assert.True(TextInsertionService.ShouldInheritPendingSnapshot(
            currentSequence: 7, currentText: "上一段听写",
            pendingWrittenSequence: 7, pendingWrittenText: "上一段听写"));
    }

    /// <summary>用户在两次兜底之间复制了新内容（序列号变化）：不继承，重新快照当前剪贴板。</summary>
    [Fact]
    public void DoesNotInherit_WhenUserCopiedNewContent()
    {
        Assert.False(TextInsertionService.ShouldInheritPendingSnapshot(
            currentSequence: 9, currentText: "用户刚复制的新内容",
            pendingWrittenSequence: 7, pendingWrittenText: "上一段听写"));
    }

    /// <summary>序列号恰好相同但剪贴板字符串已被别处改写：同样不继承。</summary>
    [Fact]
    public void DoesNotInherit_WhenClipboardStringChangedWithoutSequenceBump()
    {
        Assert.False(TextInsertionService.ShouldInheritPendingSnapshot(
            currentSequence: 7, currentText: "别的内容",
            pendingWrittenSequence: 7, pendingWrittenText: "上一段听写"));
    }

    /// <summary>剪贴板读取失败（currentText 为 null）：不继承。</summary>
    [Fact]
    public void DoesNotInherit_WhenClipboardTextUnreadable()
    {
        Assert.False(TextInsertionService.ShouldInheritPendingSnapshot(
            currentSequence: 7, currentText: null,
            pendingWrittenSequence: 7, pendingWrittenText: "上一段听写"));
    }

    /// <summary>A 的恢复晚于 B 的插入到点：pending 已被 B 替换，A 的恢复必须放弃，
    /// 且不得清掉 B 的 pending。</summary>
    [Fact]
    public void ScheduledRestore_IsSkipped_WhenPendingWasReplacedByLaterInsert()
    {
        var pendingA = new object();
        var pendingB = new object();
        Assert.False(TextInsertionService.ShouldApplyScheduledRestore(false, pendingB, pendingA));
    }

    [Fact]
    public void ScheduledRestore_Applies_WhenStillOwnPending()
    {
        var pending = new object();
        Assert.True(TextInsertionService.ShouldApplyScheduledRestore(false, pending, pending));
    }

    [Fact]
    public void ScheduledRestore_IsSkipped_WhenCancelledOrPendingCleared()
    {
        var pending = new object();
        Assert.False(TextInsertionService.ShouldApplyScheduledRestore(true, pending, pending));
        Assert.False(TextInsertionService.ShouldApplyScheduledRestore(false, null, pending));
    }

    /// <summary>识别期间用户没碰剪贴板：提前备份的快照可直接使用，插入时不必再读一遍。</summary>
    [Fact]
    public void PrefetchedBackup_IsUsed_WhenClipboardUnchanged()
    {
        Assert.True(TextInsertionService.ShouldUsePrefetchedBackup(
            hasPendingRestore: false, currentSequence: 12, snapshotSequence: 12));
    }

    /// <summary>识别期间用户复制了新内容：旧快照不再是"用户原剪贴板"，必须重新备份。</summary>
    [Fact]
    public void PrefetchedBackup_IsDropped_WhenUserCopiedSomethingNew()
    {
        Assert.False(TextInsertionService.ShouldUsePrefetchedBackup(
            hasPendingRestore: false, currentSequence: 13, snapshotSequence: 12));
    }

    /// <summary>仍有待恢复的临时文本：剪贴板里是我们自己写的内容，走继承原始快照的路径，不用提前备份。</summary>
    [Fact]
    public void PrefetchedBackup_IsDropped_WhileARestoreIsPending()
    {
        Assert.False(TextInsertionService.ShouldUsePrefetchedBackup(
            hasPendingRestore: true, currentSequence: 12, snapshotSequence: 12));
    }

    [Fact]
    public void PrepareForInsert_CapsConcurrentPrefetchAtOne_AcrossDiscardAndRetry()
    {
        var service = new TextInsertionService();
        int started = 0;
        var first = new TaskCompletionSource<TextInsertionService.PrefetchedBackup?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<TextInsertionService.PrefetchedBackup?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PrefetchStarterForTest = () =>
        {
            started++;
            return started == 1 ? first.Task : second.Task;
        };

        // 第一轮发起后台备份后取消/超时清空会话引用，只要前一次读操作尚未返回，第二轮不得叠加第二条读取线程。
        service.PrepareForInsert();
        Assert.Equal(1, started);
        service.DiscardPreparedBackup();
        service.PrepareForInsert();
        service.DiscardPreparedBackup();
        service.PrepareForInsert();
        Assert.Equal(1, started);

        // 前一次后台备份结束后，下一次才允许新开读取。
        first.SetResult(null);
        service.PrepareForInsert();
        Assert.Equal(2, started);
        second.SetResult(null);
    }

    private sealed class DisposableLargeStream : System.IO.MemoryStream
    {
        private readonly long _reportedLength;
        public bool WasDisposed { get; private set; }

        public DisposableLargeStream(long reportedLength) => _reportedLength = reportedLength;
        public override long Length => _reportedLength;

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

#pragma warning disable WFO1001
    private sealed class FakeClipboardDataObject : System.Windows.Forms.IDataObject
    {
        private readonly Dictionary<string, object> _entries;
        public FakeClipboardDataObject(Dictionary<string, object> entries) => _entries = entries;

        public object? GetData(string format, bool autoConvert) => _entries.TryGetValue(format, out var v) ? v : null;
        public object? GetData(string format) => GetData(format, false);
        public object? GetData(Type format) => null;
        public bool GetDataPresent(string format, bool autoConvert) => _entries.ContainsKey(format);
        public bool GetDataPresent(string format) => _entries.ContainsKey(format);
        public bool GetDataPresent(Type format) => false;
        public string[] GetFormats(bool autoConvert) => new List<string>(_entries.Keys).ToArray();
        public string[] GetFormats() => GetFormats(false);
        public void SetData(string format, bool autoConvert, object? data) { }
        public void SetData(string format, object? data) { }
        public void SetData(Type format, object? data) { }
        public void SetData(object? data) { }
    }
#pragma warning restore WFO1001

    /// <summary>16MB 硬上限不允许首项豁免，且被跳过的 IDisposable 对象必须立即释放防止 GDI/流句柄滞留。</summary>
    [Fact]
    public void SnapshotFromDataObject_EnforcesHardCapWithoutFirstItemExemption_AndDisposesSkipped()
    {
        using var oversized = new DisposableLargeStream(50L * 1024 * 1024);
        var onlyHuge = new FakeClipboardDataObject(new Dictionary<string, object> { ["BitmapBlob"] = oversized });

        var snap = TextInsertionService.SnapshotFromDataObject(onlyHuge);
        Assert.Empty(snap.Entries);
        Assert.True(oversized.WasDisposed);

        using var oversized2 = new DisposableLargeStream(20L * 1024 * 1024);
        var mixed = new FakeClipboardDataObject(new Dictionary<string, object>
        {
            [System.Windows.Forms.DataFormats.UnicodeText] = "保留纯文本",
            ["BitmapBlob"] = oversized2,
        });
        var snap2 = TextInsertionService.SnapshotFromDataObject(mixed);
        Assert.Single(snap2.Entries);
        Assert.Equal("保留纯文本", snap2.Entries[0].Data);
        Assert.True(oversized2.WasDisposed);
    }
}
