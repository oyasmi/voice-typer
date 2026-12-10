using VoiceTyper.Core;
using Xunit;

namespace VoiceTyper.Tests;

public class RecognitionHistoryTests
{
    [Fact]
    public void PartialAndCancelledResults_KeepStatus_ButCopyOnlyText_AndCanBeCleared()
    {
        var history = new RecognitionHistory();
        history.Add(DateTime.Now, "取消内容", RecognitionHistory.ResultKind.Cancelled);
        history.Add(DateTime.Now, "部分内容", RecognitionHistory.ResultKind.Partial);
        Assert.Equal(RecognitionHistory.ResultKind.Partial, history.NewestFirst()[0].Kind);
        Assert.Equal("取消内容\r\n部分内容", history.AllText());
        history.Clear();
        Assert.Null(history.LatestText);
        Assert.Empty(history.NewestFirst());
        Assert.Empty(history.AllText());
    }
    [Fact]
    public void EmptyHistory_HasNoCopyableText()
    {
        var history = new RecognitionHistory();
        Assert.Null(history.LatestText);
        Assert.Empty(history.NewestFirst());
        Assert.Equal("", history.AllText());
    }

    [Fact]
    public void Overflow_KeepsLastTwenty_NewestFirst_ButCopiesChronologically()
    {
        var history = new RecognitionHistory();
        for (var i = 1; i <= 25; i++) history.Add(DateTime.Today.AddSeconds(i), $"第{i}段");
        Assert.Equal("第25段", history.LatestText);
        Assert.Equal(Enumerable.Range(6, 20).Reverse().Select(i => $"第{i}段"), history.NewestFirst().Select(e => e.Text));
        Assert.Equal(string.Join("\r\n", Enumerable.Range(6, 20).Select(i => $"第{i}段")), history.AllText());
    }

    [Fact]
    public void EmptyResults_DoNotEvictExistingEntries_AndRepeatedSpeechIsKept()
    {
        var history = new RecognitionHistory();
        history.Add(DateTime.Now, "重复");
        history.Add(DateTime.Now, "重复");
        for (var i = 0; i < 30; i++) history.Add(DateTime.Now, i % 2 == 0 ? "" : " \r\n\t");
        Assert.Equal(2, history.NewestFirst().Count);
        Assert.Equal("重复\r\n重复", history.AllText());
    }

    [Fact]
    public void CopiesExactText_IncludingMultilineContent_WithoutTimestamps()
    {
        var history = new RecognitionHistory();
        history.Add(DateTime.Now, "  第一行\r\n第二行。  ");
        Assert.Equal("  第一行\r\n第二行。  ", history.AllText());
        Assert.Equal(history.LatestText, history.AllText());
        history.Add(DateTime.Now, "中文与 Python，🙂");
        Assert.Equal("  第一行\r\n第二行。  \r\n中文与 Python，🙂", history.AllText());
    }

    [Fact]
    public void SnapshotIsStable_AndClockChangesDoNotReorderSpeech()
    {
        var history = new RecognitionHistory();
        history.Add(DateTime.Today.AddHours(1), "先说");
        var snapshot = history.NewestFirst();
        history.Add(DateTime.Today, "后说");
        Assert.Single(snapshot);
        Assert.Equal(new[] { "后说", "先说" }, history.NewestFirst().Select(e => e.Text));
        Assert.Equal("先说\r\n后说", history.AllText());
    }

    [Fact]
    public void OrthogonalSourceAndDeliveryKind_ArePreservedPerEntry()
    {
        var history = new RecognitionHistory();
        history.Add(DateTime.Now, "听写内容", RecognitionHistory.ResultKind.Final, RecognitionHistory.ResultSource.Dictate);
        history.Add(DateTime.Now, "改写内容", RecognitionHistory.ResultKind.CopiedFallback, RecognitionHistory.ResultSource.Rewrite);
        history.Add(DateTime.Now, "回复内容", RecognitionHistory.ResultKind.ResultCard, RecognitionHistory.ResultSource.Reply);
        history.Add(DateTime.Now, "生成内容", RecognitionHistory.ResultKind.Final, RecognitionHistory.ResultSource.Generate);

        var items = history.NewestFirst();
        Assert.Equal(4, items.Count);
        Assert.Equal((RecognitionHistory.ResultSource.Generate, RecognitionHistory.ResultKind.Final), (items[0].Source, items[0].Kind));
        Assert.Equal((RecognitionHistory.ResultSource.Reply, RecognitionHistory.ResultKind.ResultCard), (items[1].Source, items[1].Kind));
        Assert.Equal((RecognitionHistory.ResultSource.Rewrite, RecognitionHistory.ResultKind.CopiedFallback), (items[2].Source, items[2].Kind));
        Assert.Equal((RecognitionHistory.ResultSource.Dictate, RecognitionHistory.ResultKind.Final), (items[3].Source, items[3].Kind));
    }
}
