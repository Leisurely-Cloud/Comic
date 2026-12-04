using Comic.WinUI.Services.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class DownloadBatchTrackerTests
{
    [TestMethod]
    public void TakeReady_WaitsForAllWorkersAndGroupsFastSequentialTasks()
    {
        var time = new TestClock();
        var tracker = new DownloadBatchTracker(time);
        tracker.Start("complete");
        tracker.Finish("complete", "completed");
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.IsNull(tracker.TakeReady());

        tracker.Start("retry");
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.IsNull(tracker.TakeReady());
        tracker.Finish("retry", "partial");
        tracker.Start("failed");
        tracker.Finish("failed", "failed");
        time.Advance(DownloadBatchTracker.QuietPeriod);

        var batch = tracker.TakeReady()!;
        Assert.AreEqual(1, batch.Completed);
        Assert.AreEqual(2, batch.NeedsAttention);
        Assert.AreEqual(0, batch.Stopped);
        CollectionAssert.AreEqual(new[] { "retry", "failed" }, batch.AttentionTaskIds.ToArray());
        Assert.IsNull(tracker.TakeReady());
    }

    [TestMethod]
    public void TakeReady_ReplacesRetriedResultAndDoesNotNotifyStoppedOnlyBatch()
    {
        var time = new TestClock();
        var tracker = new DownloadBatchTracker(time);
        tracker.Start("retry");
        tracker.Finish("retry", "failed");
        tracker.Start("retry");
        tracker.Finish("retry", "completed");
        tracker.Start("cancel");
        tracker.Finish("cancel", "stopped");
        time.Advance(DownloadBatchTracker.QuietPeriod);

        var batch = tracker.TakeReady()!;
        Assert.AreEqual(1, batch.Completed);
        Assert.AreEqual(1, batch.Stopped);
        Assert.AreEqual(0, batch.AttentionTaskIds.Count);

        tracker.Start("another");
        tracker.Finish("another", "stopped");
        time.Advance(DownloadBatchTracker.QuietPeriod);
        Assert.IsNull(tracker.TakeReady());
    }

    [TestMethod]
    public void ClearFinished_DropsPreviousResultsButKeepsActiveWorkers()
    {
        var time = new TestClock();
        var tracker = new DownloadBatchTracker(time);
        tracker.Start("old");
        tracker.Finish("old", "completed");
        tracker.Start("active");
        tracker.ClearFinished();
        tracker.Finish("active", "failed");
        time.Advance(DownloadBatchTracker.QuietPeriod);

        var batch = tracker.TakeReady()!;
        Assert.AreEqual(0, batch.Completed);
        Assert.AreEqual(1, batch.NeedsAttention);
        CollectionAssert.AreEqual(new[] { "active" }, batch.AttentionTaskIds.ToArray());
    }

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }
}
