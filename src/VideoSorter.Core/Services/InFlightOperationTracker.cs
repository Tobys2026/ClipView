using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

namespace VideoSorter.Core.Services;

// Implements spec §4.2: Browsing - Track in-flight operations to suppress self-initiated FileSystemWatcher events
public static class InFlightOperationTracker
{
    private static readonly ConcurrentDictionary<string, DateTime> TrackedPaths = new(StringComparer.OrdinalIgnoreCase);

    // Implements spec §4.2: Registers a file path currently undergoing an in-app file operation
    public static void TrackPath(string path, TimeSpan? retention = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string normalized = Path.GetFullPath(path);
            TimeSpan window = retention ?? TimeSpan.FromSeconds(5);
            TrackedPaths[normalized] = DateTime.UtcNow.Add(window);
        }
        catch
        {
            // Ignore invalid path syntax during tracking
        }
    }

    // Implements spec §4.2: Registers multiple file paths undergoing an in-app file operation
    public static void TrackPaths(IEnumerable<string> paths, TimeSpan? retention = null)
    {
        if (paths == null) return;
        foreach (var p in paths)
        {
            TrackPath(p, retention);
        }
    }

    // Implements spec §4.2: Checks if a given path is currently tracked as an in-flight app operation
    public static bool IsTracked(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string normalized = Path.GetFullPath(path);

            // O(1). This used to sweep the whole dictionary on every lookup, and lookups happen once
            // per filesystem event and once per file during reconciliation — so processing n events
            // against n tracked paths cost O(n^2). Only the entry actually being asked about needs
            // its expiry honoured here; the rest is handled by the periodic sweep below.
            bool tracked = TrackedPaths.TryGetValue(normalized, out var expiry);
            if (tracked && expiry <= DateTime.UtcNow)
            {
                TrackedPaths.TryRemove(normalized, out _);
                tracked = false;
            }

            SweepIfDue();
            return tracked;
        }
        catch
        {
            return false;
        }
    }

    // Implements spec §4.2: Runs the expiry sweep at most once per interval so the tracked set still
    // cannot grow without bound, without paying for a full scan on every lookup.
    private static readonly long SweepIntervalTicks = TimeSpan.FromSeconds(30).Ticks;
    private static long _nextSweepTicks;

    private static void SweepIfDue()
    {
        long now = DateTime.UtcNow.Ticks;
        long next = System.Threading.Interlocked.Read(ref _nextSweepTicks);
        if (now < next) return;

        // Whichever thread wins the exchange does the sweep; the others move on.
        if (System.Threading.Interlocked.CompareExchange(ref _nextSweepTicks, now + SweepIntervalTicks, next) != next) return;

        CleanupExpired();
    }

    // Implements spec §4.2: Removes expired tracking entries
    public static void CleanupExpired()
    {
        DateTime now = DateTime.UtcNow;
        foreach (var kvp in TrackedPaths)
        {
            if (kvp.Value <= now)
            {
                TrackedPaths.TryRemove(kvp.Key, out _);
            }
        }
    }

    // Implements spec §4.2: Clears all tracked paths (primarily for testing cleanup)
    public static void Reset()
    {
        TrackedPaths.Clear();
    }
}
