using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSorter.App.Services;

// Implements spec §4.2, §4.3 & §6: Bounded background queue for per-tile cache probing and thumbnail
// decoding. Tiles used to fire one unbounded Task each from InitializeCachePaths, so a fast scroll
// launched hundreds of concurrent file reads and bitmap decodes - the exact "one task per visible
// tile" pattern the project rules forbid. Everything tile-related now funnels through here.
public sealed class TileWorkQueue
{
    public static TileWorkQueue Shared { get; } = new();

    // 2-4 workers tied to core count, matching the scanner and probe pass.
    private readonly int _maxConcurrency = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    // Newest request first: the tiles a user just scrolled to matter more than the ones they
    // scrolled past. Older entries are dropped once the backlog exceeds the cap, because by then
    // they are far off screen and their page has probably been evicted anyway.
    private const int MaxPendingItems = 512;

    private readonly object _gate = new();

    // Two lanes, because newest-first alone does not mean on-screen-first. Both per-tile thumbnail
    // work and SQL page prefetch funnel through here, and prefetch keeps pushing whole pages onto
    // the front: 100 more entries per page, each burying the tiles the user is actually looking at
    // deeper in the stack. The visible tiles were reliably serviced last, which presented as
    // thumbnails that only ever appeared once the pointer forced the hover path - the one path that
    // bypasses this queue entirely. Anything the viewport asks for goes in _priority and is drained
    // first. Spec §4.2, §4.3.
    private readonly LinkedList<Func<Task>> _priority = new();
    private readonly LinkedList<Func<Task>> _pending = new();
    private int _activeWorkers;

    // Implements spec §4.2: Queues one unit of tile work, dropping the coldest request if the
    // backlog is already full.
    /// <param name="work">The unit of tile work to run on a queue worker.</param>
    /// <param name="priority">
    /// True when the request came from a container that is currently realized in the viewport, which
    /// puts it ahead of all speculative prefetch work.
    /// </param>
    public void Enqueue(Func<Task> work, bool priority = false)
    {
        if (work == null) return;

        bool startWorker = false;

        lock (_gate)
        {
            var lane = priority ? _priority : _pending;
            lane.AddFirst(work);

            // The cap is shared across both lanes so the total backlog stays bounded, and it is
            // always the speculative lane that gives up entries - dropping a request the viewport
            // made is what caused the original symptom.
            while (_priority.Count + _pending.Count > MaxPendingItems)
            {
                if (_pending.Count > 0)
                {
                    _pending.RemoveLast();
                }
                else
                {
                    _priority.RemoveLast();
                }
            }

            if (_activeWorkers < _maxConcurrency)
            {
                _activeWorkers++;
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _ = Task.Run(RunWorkerAsync);
        }
    }

    // Implements spec §4.2: Drains queued tile work until empty, then retires the worker.
    private async Task RunWorkerAsync()
    {
        while (true)
        {
            Func<Task>? next;

            lock (_gate)
            {
                // Viewport work first, always. Prefetch only runs when nothing on screen is waiting.
                var lane = _priority.First != null ? _priority : _pending;

                if (lane.First == null)
                {
                    _activeWorkers--;
                    return;
                }

                next = lane.First.Value;
                lane.RemoveFirst();
            }

            try
            {
                await next().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A single tile failing to load must not take the worker - or the process - down.
                Serilog.Log.Warning(ex, "Tile background work failed");
            }
        }
    }
}
