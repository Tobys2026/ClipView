using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using VideoSorter.App.Services;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.2, §4.3 & §6: Tile work queue lane ordering. The queue is shared between
// per-tile thumbnail loading and speculative SQL page prefetch, and before the priority lane existed
// the two competed on a single newest-first stack. Prefetch kept pushing whole pages onto the front,
// so the tiles actually on screen were serviced last and their thumbnails did not appear until the
// hover path - which bypasses this queue entirely - forced an image onto the tile.
public class TileWorkQueueTests
{
    // The shared singleton would leak ordering between tests, so each test drives its own instance
    // through the same public surface via reflection on the private constructor.
    private static TileWorkQueue NewQueue()
    {
        var ctor = typeof(TileWorkQueue).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);

        Assert.NotNull(ctor);
        return (TileWorkQueue)ctor!.Invoke(null);
    }

    // Clamp(ProcessorCount / 2, 2, 4) - so 2 on a 4-core machine, 4 on a 16-core one. The tests need
    // exactly this many blockers to occupy every worker; hard-coding 4 hangs on a small machine.
    private static int WorkerCount(TileWorkQueue queue)
    {
        var field = typeof(TileWorkQueue).GetField(
            "_maxConcurrency",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(field);
        return (int)field!.GetValue(queue)!;
    }

    /// <summary>
    /// Occupies every worker so a backlog builds up behind them, which is the condition the priority
    /// lane exists for. Returns the latch that frees them again.
    /// </summary>
    private static ManualResetEventSlim BlockAllWorkers(TileWorkQueue queue)
    {
        int workers = WorkerCount(queue);
        var release = new ManualResetEventSlim(false);
        var allBlocked = new CountdownEvent(workers);

        for (int i = 0; i < workers; i++)
        {
            queue.Enqueue(() =>
            {
                allBlocked.Signal();
                release.Wait(TimeSpan.FromSeconds(10));
                return Task.CompletedTask;
            });
        }

        Assert.True(allBlocked.Wait(TimeSpan.FromSeconds(10)), $"only some of the {workers} workers started");
        return release;
    }

    [Fact]
    public async Task PriorityWork_RunsBeforeAlreadyQueuedNormalWork()
    {
        var queue = NewQueue();
        var order = new ConcurrentQueue<string>();

        // Reproduces the real condition: a page of prefetch already sitting in the queue when the
        // viewport asks for a tile.
        var release = BlockAllWorkers(queue);

        // A page's worth of speculative work lands first...
        for (int i = 0; i < 50; i++)
        {
            queue.Enqueue(() =>
            {
                order.Enqueue("prefetch");
                return Task.CompletedTask;
            });
        }

        // ...then the viewport realizes a container and asks for its thumbnail.
        var viewportDone = new CountdownEvent(20);
        for (int i = 0; i < 20; i++)
        {
            queue.Enqueue(() =>
            {
                order.Enqueue("viewport");
                viewportDone.Signal();
                return Task.CompletedTask;
            }, priority: true);
        }

        release.Set();

        Assert.True(viewportDone.Wait(TimeSpan.FromSeconds(10)), "viewport work never ran");

        // Every viewport item must be drained before any prefetch item, however deep the backlog.
        var seen = order.ToArray();
        int firstPrefetch = Array.IndexOf(seen, "prefetch");
        int lastViewport = Array.LastIndexOf(seen, "viewport");

        Assert.True(lastViewport >= 0, "no viewport work was recorded");
        if (firstPrefetch >= 0)
        {
            Assert.True(
                lastViewport < firstPrefetch,
                $"prefetch work ran before viewport work (viewport last at {lastViewport}, prefetch first at {firstPrefetch})");
        }
    }

    [Fact]
    public async Task Backlog_DropsSpeculativeWorkRatherThanViewportWork()
    {
        var queue = NewQueue();
        var ranViewport = new CountdownEvent(20);
        var release = BlockAllWorkers(queue);

        // Overflow the 512-item cap several times over with speculative work.
        for (int i = 0; i < 2000; i++)
        {
            queue.Enqueue(() => Task.CompletedTask);
        }

        // Viewport requests made while the backlog is over the cap must survive it - dropping these
        // is precisely what made scrolled-to tiles stay blank.
        for (int i = 0; i < 20; i++)
        {
            queue.Enqueue(() =>
            {
                ranViewport.Signal();
                return Task.CompletedTask;
            }, priority: true);
        }

        release.Set();

        Assert.True(
            ranViewport.Wait(TimeSpan.FromSeconds(15)),
            $"viewport work was dropped under backlog pressure ({ranViewport.CurrentCount} of 20 never ran)");

        await Task.CompletedTask;
    }
}
