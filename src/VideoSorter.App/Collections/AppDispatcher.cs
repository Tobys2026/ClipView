using System;
using Microsoft.UI.Dispatching;

namespace VideoSorter.App;

// Implements spec §4.2 & §6: Helper to marshal callbacks to UI thread
public static class AppDispatcher
{
    public static DispatcherQueue? DispatcherQueue { get; set; }

    // Implements spec §6: Runs the action on the UI thread. Callers are background workers - the tile
    // queue, the probe pass, the folder watcher - whose callbacks touch XAML objects, so getting this
    // wrong is a wrong-thread COM failure rather than a visible bug.
    public static void Enqueue(Action action)
    {
        if (action == null) return;

        var queue = DispatcherQueue;

        if (queue == null)
        {
            // No UI thread exists at all. In the app this property is assigned in the MainPage
            // constructor before any background work can start, so reaching here means a headless
            // unit-test host - where running inline is the only way the callback ever runs, and is
            // safe because nothing it touches is a UI object. A caller that gets here in the app has
            // moved ahead of startup, which is a bug, so it is recorded rather than passed over
            // silently as it used to be.
            Serilog.Log.Debug("AppDispatcher.Enqueue ran inline: no dispatcher queue is registered.");
            action();
            return;
        }

        if (queue.HasThreadAccess)
        {
            action();
            return;
        }

        // TryEnqueue returns false once the queue is shutting down. Dropping that silently turned a
        // closing window into a lost callback with no explanation in the log.
        if (!queue.TryEnqueue(() => action()))
        {
            Serilog.Log.Debug("AppDispatcher.Enqueue dropped a callback: the dispatcher queue is shutting down.");
        }
    }
}
