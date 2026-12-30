using System.Diagnostics.Metrics;
using ControllerRuntime.Metrics;
using ControllerRuntime.WorkQueue;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class WorkQueueTests
{
    [Fact]
    public async Task Queue_DeduplicatesQueuedItems_AndRequeuesDirtyItemOnDone()
    {
        using var queue = new RateLimitingQueue<string>(name: "dedup-test");

        queue.Add("item-a");
        queue.Add("item-a");
        queue.Add("item-b");
        Assert.Equal(2, queue.Len);

        var (first, shutdown1) = await queue.GetAsync();
        Assert.False(shutdown1);
        Assert.Equal("item-a", first);
        Assert.Equal(1, queue.Len);

        // Add while "item-a" is being processed -> marked dirty, NOT queued yet
        queue.Add("item-a");
        Assert.Equal(1, queue.Len);

        // Completing "item-a" re-enqueues it because it became dirty during processing
        queue.Done("item-a");
        Assert.Equal(2, queue.Len);

        var (second, _) = await queue.GetAsync();
        var (third, _) = await queue.GetAsync();
        Assert.Equal("item-b", second);
        Assert.Equal("item-a", third);

        queue.Done("item-b");
        queue.Done("item-a");
        Assert.Equal(0, queue.Len);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queue_MetricsIncludeDirtyTimeBeforeDone(bool handOff)
    {
        var name = Guid.NewGuid().ToString("N");
        long depth = 0;
        double duration = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument == ControllerMetrics.WorkQueueDepth || instrument == ControllerMetrics.WorkQueueQueueDurationSeconds)
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, delta, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "name" && Equals(tag.Value, name)) depth += delta;
        });
        listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "name" && Equals(tag.Value, name)) duration = seconds;
        });
        listener.Start();
        using var queue = new RateLimitingQueue<string>(name: name);
        queue.Add("item");
        await queue.GetAsync();
        queue.Add("item");
        queue.Add("item");
        Assert.Equal(1, depth);
        Assert.Equal(0, queue.Len);
        var waiting = handOff ? queue.GetAsync().AsTask() : null;
        await Task.Delay(150);
        queue.Done("item");
        await (waiting ?? queue.GetAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, depth);
        Assert.True(duration >= 0.1);

        queue.Add("item");
        queue.Add("another");
        Assert.Equal(2, depth);
        queue.Shutdown();
        Assert.Equal(0, depth);
    }

    [Fact]
    public async Task Queue_AddAfter_DeliversItemAfterDelay()
    {
        using var queue = new RateLimitingQueue<string>(name: "delay-test");

        queue.AddAfter("delayed", TimeSpan.FromMilliseconds(40));
        Assert.Equal(0, queue.Len);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var (item, shutdown) = await queue.GetAsync(cts.Token);
        Assert.False(shutdown);
        Assert.Equal("delayed", item);
        queue.Done(item);
    }

    [Fact]
    public async Task Queue_AddRateLimited_TracksRequeuesAndForgets()
    {
        var limiter = new ExponentialFailureRateLimiter<string>(
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromMilliseconds(80));
        using var queue = new RateLimitingQueue<string>(limiter, name: "rl-test");

        queue.AddRateLimited("k1");
        Assert.Equal(1, queue.NumRequeues("k1"));

        var (item1, _) = await queue.GetAsync();
        Assert.Equal("k1", item1);
        queue.Done(item1);

        queue.AddRateLimited("k1");
        Assert.Equal(2, queue.NumRequeues("k1"));

        queue.Forget("k1");
        Assert.Equal(0, queue.NumRequeues("k1"));
    }

    [Fact]
    public async Task Queue_Shutdown_ReleasesWaitingConsumers()
    {
        using var queue = new RateLimitingQueue<string>(name: "shutdown-test");

        var waiter = queue.GetAsync().AsTask();
        Assert.False(waiter.IsCompleted);

        queue.Shutdown();
        Assert.True(queue.ShuttingDown);

        var (_, shutdown) = await waiter;
        Assert.True(shutdown);

        // Further adds are ignored after shutdown
        queue.Add("ignored");
        Assert.Equal(0, queue.Len);
    }

    [Fact]
    public void RateLimiters_ExponentialBucketAndMaxOf_WorkCorrectly()
    {
        var exp = new ExponentialFailureRateLimiter<string>(
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromMilliseconds(35));

        Assert.Equal(TimeSpan.FromMilliseconds(10), exp.When("a"));
        Assert.Equal(TimeSpan.FromMilliseconds(20), exp.When("a"));
        Assert.Equal(TimeSpan.FromMilliseconds(35), exp.When("a")); // capped
        Assert.Equal(3, exp.NumRequeues("a"));
        exp.Forget("a");
        Assert.Equal(0, exp.NumRequeues("a"));
        Assert.Equal(TimeSpan.FromMilliseconds(10), exp.When("a"));

        var bucket = new BucketRateLimiter<string>(qps: 10.0, burst: 2);
        Assert.Equal(TimeSpan.Zero, bucket.When("x"));
        Assert.Equal(TimeSpan.Zero, bucket.When("y"));
        Assert.True(bucket.When("z") > TimeSpan.Zero);

        var maxOf = new MaxOfRateLimiter<string>(
            new ExponentialFailureRateLimiter<string>(TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(1)),
            new ExponentialFailureRateLimiter<string>(TimeSpan.FromMilliseconds(25), TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromMilliseconds(25), maxOf.When("m"));

        var defaultLimiter = new DefaultControllerRateLimiter<string>();
        Assert.Equal(TimeSpan.FromMilliseconds(5), defaultLimiter.When("d"));
        defaultLimiter.Forget("d");
        Assert.Equal(0, defaultLimiter.NumRequeues("d"));
    }

    [Fact]
    public async Task Queue_CancellationRaceInAddAndDone_NeverStrandsItemInProcessing()
    {
        using var queue = new RateLimitingQueue<string>(name: "cancel-race-test");

        for (var i = 0; i < 200; i++)
        {
            var item = $"item-{i}";
            using var cts = new CancellationTokenSource();
            var waiterTask = queue.GetAsync(cts.Token).AsTask();

            // Race cancellation against Add(item)
            var cancelTask = Task.Run(() => cts.Cancel());
            var addTask = Task.Run(() => queue.Add(item));
            await Task.WhenAll(cancelTask, addTask);

            var received = false;
            try
            {
                var (got, shutdown) = await waiterTask;
                Assert.False(shutdown);
                Assert.Equal(item, got);
                received = true;
            }
            catch (OperationCanceledException)
            {
            }

            if (!received)
            {
                // Item MUST NOT be stranded in _processing; a fresh GetAsync MUST retrieve it!
                using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var (recovered, shutdown) = await queue.GetAsync(verifyCts.Token);
                Assert.False(shutdown);
                Assert.Equal(item, recovered);
            }

            // Now race cancellation against Done(item) when item is dirty
            queue.Add(item);
            using var doneCts = new CancellationTokenSource();
            var waiter2 = queue.GetAsync(doneCts.Token).AsTask();
            var cancelTask2 = Task.Run(() => doneCts.Cancel());
            var doneTask = Task.Run(() => queue.Done(item));
            await Task.WhenAll(cancelTask2, doneTask);

            var received2 = false;
            try
            {
                var (got2, _) = await waiter2;
                Assert.Equal(item, got2);
                received2 = true;
            }
            catch (OperationCanceledException)
            {
            }

            if (!received2)
            {
                using var verifyCts2 = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var (recovered2, _) = await queue.GetAsync(verifyCts2.Token);
                Assert.Equal(item, recovered2);
            }

            queue.Done(item);
        }

        Assert.Equal(0, queue.Len);
    }

    [Fact]
    public void Queue_Shutdown_SubtractsRemainingQueuedItemsFromWorkQueueDepthMetric()
    {
        var queueName = $"shutdown-depth-{Guid.NewGuid():N}";
        using var registry = new ControllerRuntime.Metrics.MetricsRegistry(ControllerRuntime.Metrics.ControllerMetrics.MeterName);
        using var queue = new RateLimitingQueue<string>(name: queueName);

        queue.Add("a");
        queue.Add("b");
        queue.Add("c");
        Assert.Equal(3, queue.Len);

        var before = registry.ScrapePrometheusText();
        Assert.Contains($"workqueue_depth{{controller=\"{queueName}\",name=\"{queueName}\",priority=\"\"}} 3", before);

        queue.Shutdown();
        Assert.Equal(0, queue.Len);

        var after = registry.ScrapePrometheusText();
        Assert.Contains($"workqueue_depth{{controller=\"{queueName}\",name=\"{queueName}\",priority=\"\"}} 0", after);
    }
}
