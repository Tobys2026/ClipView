using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using VideoSorter.App.ViewModels;
using VideoSorter.Media;

namespace VideoSorter.App.Services;

// Implements spec §4.3: Pure image-swapping hover scrub preview controller with 150-300ms debounce, zero video file handles & RAM-flat active tile caching
public class HoverPreviewController
{
    private readonly DispatcherTimer _debounceTimer;
    private VideoDisplayModel? _activeTile;
    private VideoDisplayModel? _prefetchedTile;

    // Cancels both the active tile's frame load and the adjacent prefetch when the pointer moves on.
    // Previously only the prefetch had a token, it was checked once before the call, and the load it
    // guarded accepted no token at all - so cancelling cancelled nothing and a fast sweep across a
    // row of tiles left every one of their strips decoding.
    private CancellationTokenSource? _hoverCts;
    private const int DebounceMs = 200; // 150-300ms debounce window per spec §4.3

    public VideoDisplayModel? ActiveTile => _activeTile;
    public DispatcherTimer DebounceTimer => _debounceTimer;

    public HoverPreviewController()
    {
        _debounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(DebounceMs)
        };
        _debounceTimer.Tick += OnTimerTick;
    }

    private async void OnTimerTick(object? sender, object e)
    {
        _debounceTimer.Stop();

        // async void: nothing can observe a fault here, so an escaping exception is an unhandled
        // crash on the UI thread. ActivateHoverAsync enumerates the scrub-strip directory, which
        // throws whenever cache eviction removes it between hover and tick.
        try
        {
            if (_activeTile != null)
            {
                await ActivateHoverAsync(_activeTile, _prefetchedTile);
            }
        }
        catch (OperationCanceledException)
        {
            // The pointer moved on before the frames finished loading.
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Hover preview activation failed for tile '{Path}'", _activeTile?.Path);
        }
    }

    // Implements spec §4.3: Cancels any in-flight frame loading for the tile being left behind.
    private void CancelInFlightLoads()
    {
        if (_hoverCts == null) return;

        try
        {
            _hoverCts.Cancel();
        }
        catch (ObjectDisposedException) { }

        _hoverCts.Dispose();
        _hoverCts = null;
    }

    // Implements spec §4.3: Handles pointer entering tile container — starts 200ms debounce timer
    public void OnPointerEntered(VideoDisplayModel tile, VideoDisplayModel? nextAdjacentTile = null)
    {
        if (tile == null) return;

        CancelInFlightLoads();

        if (_activeTile != null && _activeTile != tile)
        {
            ResetActiveHover(preserveTile: tile);
        }

        _activeTile = tile;
        _prefetchedTile = nextAdjacentTile;

        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    // Implements spec §4.3: Activates hover preview after debounce timer fires, loads scrub frames into RAM
    private async Task ActivateHoverAsync(VideoDisplayModel tile, VideoDisplayModel? prefetchTile)
    {
        if (tile.IsPendingProbe || !tile.HasScrubStrip) return;

        CancelInFlightLoads();
        _hoverCts = new CancellationTokenSource();
        var token = _hoverCts.Token;

        tile.IsHovered = true;
        await tile.LoadScrubStripFramesAsync(token);

        if (token.IsCancellationRequested) return;

        // Small prefetch for adjacent tile in memory, sharing the hover token so leaving the tile
        // abandons it too.
        if (prefetchTile != null && prefetchTile.HasScrubStrip && !prefetchTile.IsHovered)
        {
            _ = ExecutePrefetchAsync(prefetchTile, token);
        }
    }

    private static async Task ExecutePrefetchAsync(VideoDisplayModel prefetchTile, CancellationToken token)
    {
        try
        {
            await prefetchTile.LoadScrubStripFramesAsync(token);
        }
        catch (OperationCanceledException)
        {
            // Prefetch cancelled due to new hover or reset
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Hover preview prefetch failed for tile '{Path}'", prefetchTile.Path);
        }
    }

    // Implements spec §4.3: Cycles scrub-strip frames as cursor moves horizontally across tile container
    public void OnPointerMoved(VideoDisplayModel tile, double positionX, double actualWidth)
    {
        if (_activeTile != tile || !tile.IsHovered || tile.LoadedFrameCount == 0 || actualWidth <= 0)
            return;

        int frameIndex = HoverScrubHelper.CalculateFrameIndex(positionX, actualWidth, tile.LoadedFrameCount);
        tile.SetHoverFrameIndex(frameIndex);
    }

    // Implements spec §4.3: Handles pointer exit — stops timer, evicts loaded scrub frames from RAM
    public void OnPointerExited(VideoDisplayModel tile)
    {
        if (_activeTile == tile)
        {
            ResetActiveHover();
        }
    }

    // Implements spec §4.3: Resets active hover state and evicts frames to maintain flat RAM usage
    public void ResetActiveHover(VideoDisplayModel? preserveTile = null)
    {
        CancelInFlightLoads();
        _debounceTimer.Stop();

        if (_activeTile != null && _activeTile != preserveTile)
        {
            _activeTile.ClearHoverFrames();
            _activeTile = null;
        }

        if (_prefetchedTile != null && _prefetchedTile != preserveTile)
        {
            _prefetchedTile.ClearHoverFrames();
            _prefetchedTile = null;
        }
    }
}
