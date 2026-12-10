using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace VideoSorter.App.Services;

/// <summary>
/// Owns one live libVLC engine, MediaPlayer and Media bound to a single WinUI VideoView swapchain,
/// so full playback can be hosted by any XAML surface (inline pane or pop-out window). Spec §4.3, §6, §7.
/// </summary>
/// <remarks>
/// The WinUI VideoView creates its own D3D11 device and swapchain when it loads, then hands back the
/// <c>--winrt-d3ddevice=</c> / <c>--winrt-swapchain=</c> arguments that libVLC needs in order to render
/// into it. Those arguments are only accepted by the <c>LibVLC</c> constructor, so the engine cannot be
/// created before the view exists and cannot be shared between two views that own different swapchains.
/// The engine is therefore created per view, from the view's own options, and disposed with it.
/// </remarks>
public sealed class VlcPlaybackSession : IDisposable
{
    // Core.Initialize() probes disk for libvlc.dll and performs COM registration. It is process-wide,
    // idempotent-by-guard, and kept off the cold-start path by running on first playback. Spec §4.3, §7.
    private static readonly object CoreInitLock = new();
    private static bool _coreInitialized;

    /// <summary>
    /// Optional delegate for looking up settings (key, defaultValue). Provided by MainViewModel.
    /// </summary>
    public static Func<string, string, string>? SettingsProvider { get; set; }

    /// <summary>
    /// Dynamically constructs engine options reading GPU hardware acceleration preferences.
    /// </summary>
    private static string[] GetAppEngineOptions()
    {
        string hwMode = "any";
        if (SettingsProvider != null)
        {
            bool enabled = !string.Equals(
                SettingsProvider("gpu_acceleration_enabled", "true"),
                "false", StringComparison.OrdinalIgnoreCase);

            hwMode = enabled
                ? SettingsProvider("gpu_decoding_mode", "any")
                : "none";
        }

        return new[]
        {
            $"--avcodec-hw={hwMode}",
            "--avcodec-threads=0",
            "--no-osd",
            "--no-stats",
            "--no-video-title-show"
        };
    }

    private readonly Panel _host;
    private LibVLCSharp.Platforms.Windows.VideoView? _videoView;
    private LibVLCSharp.Shared.LibVLC? _libVlc;
    private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
    private LibVLCSharp.Shared.Media? _media;
    private string[]? _swapChainOptions;
    private string? _pendingPath;
    private bool _isDisposed;
    private Task? _engineTask;

    // Every blocking libVLC call is posted here instead of run on the message pump. Engine
    // construction probes the plugin cache, Stop blocks until the decoder threads join, and Dispose
    // unwinds both - all of them routinely hundreds of milliseconds and reachable straight from a
    // click handler, which is what made opening, switching and closing a video freeze the window.
    // A single chain rather than loose Task.Run calls because the engine is not thread-safe against
    // an overlapping Stop and Play: closing one file and opening the next must stay ordered.
    // Assigned only from the UI thread, so it needs no lock of its own. Spec §4.3, §6.
    private Task _nativeChain = Task.CompletedTask;

    /// <summary>
    /// Blocking libVLC work still queued behind this session, so a shutdown path can wait for the
    /// teardown it started. Spec §6.
    /// </summary>
    public Task PendingNativeWork => _nativeChain;

    // Implements spec §4.3 & §6: Queues one blocking libVLC operation on the session's native chain.
    private Task RunNative(Action work)
    {
        _nativeChain = _nativeChain.ContinueWith(
            _ =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    // One failed native call must not poison the chain for every later operation.
                    Serilog.Log.Warning(ex, "libVLC operation failed.");
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

        return _nativeChain;
    }

    /// <summary>Raised on a libVLC thread when the media begins playing. Spec §4.3.</summary>
    public event EventHandler? Playing;

    /// <summary>Raised on a libVLC thread when the media is paused. Spec §4.3.</summary>
    public event EventHandler? Paused;

    /// <summary>Raised on a libVLC thread when playback stops. Spec §4.3.</summary>
    public event EventHandler? Stopped;

    /// <summary>Raised on a libVLC thread when the media plays to completion. Spec §4.3.</summary>
    public event EventHandler? EndReached;

    /// <summary>Raised on a libVLC thread when libVLC cannot open or decode the media. Spec §4.3, §4.12.</summary>
    public event EventHandler<string>? Failed;

    /// <summary>Raised when the view has produced its swapchain and the engine is usable. Spec §4.3.</summary>
    public event EventHandler? Ready;

    /// <summary>
    /// Creates a session that renders into a VideoView hosted by the supplied panel. Spec §4.3.
    /// </summary>
    /// <param name="host">Panel that the VideoView is added to; the session owns that child.</param>
    public VlcPlaybackSession(Panel host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>Live MediaPlayer, or null before the view is initialized or after disposal. Spec §4.3.</summary>
    public LibVLCSharp.Shared.MediaPlayer? Player => _mediaPlayer;

    /// <summary>True once the swapchain exists and media can be opened. Spec §4.3.</summary>
    public bool IsReady => _swapChainOptions != null && !_isDisposed;

    /// <summary>Absolute path of the media currently loaded, or null. Spec §4.3.</summary>
    public string? CurrentPath { get; private set; }

    /// <summary>
    /// Creates the VideoView and starts swapchain initialization. Safe to call once per session. Spec §4.3.
    /// </summary>
    public void AttachView()
    {
        if (_isDisposed || _videoView != null) return;

        EnsureCoreInitialized();

        _videoView = new LibVLCSharp.Platforms.Windows.VideoView
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        // Initialized fires once the view is loaded and its D3D device/swapchain exist. The engine is
        // built from the options it supplies — building it any earlier renders to nothing. Spec §4.3.
        _videoView.Initialized += VideoView_Initialized;
        _host.Children.Add(_videoView);
    }

    /// <summary>
    /// Exposes the hosted VideoView so the owning surface can attach input handlers. Spec §4.3.
    /// </summary>
    public FrameworkElement? View => _videoView;

    /// <summary>
    /// Captures the view's swapchain options, builds the engine, and plays any queued request. Spec §4.3.
    /// </summary>
    private void VideoView_Initialized(object? sender, LibVLCSharp.Platforms.Windows.InitializedEventArgs e)
    {
        if (_isDisposed) return;

        _swapChainOptions = e.SwapChainOptions;
        Ready?.Invoke(this, EventArgs.Empty);

        if (_pendingPath != null)
        {
            string path = _pendingPath;
            _pendingPath = null;
            Open(path);
        }
    }

    /// <summary>
    /// Opens and starts a media file, replacing whatever was playing. Spec §4.3.
    /// </summary>
    /// <param name="videoPath">Absolute path of the video file to play.</param>
    public void Open(string videoPath)
    {
        if (_isDisposed || string.IsNullOrWhiteSpace(videoPath)) return;

        // The view may not have produced its swapchain yet; queue and replay from Initialized.
        if (_swapChainOptions == null)
        {
            _pendingPath = videoPath;
            return;
        }

        // Set before the hop so a second Open arriving while this one is still building the engine
        // or stopping the outgoing file supersedes it rather than racing it.
        CurrentPath = videoPath;
        _ = OpenAsync(videoPath);
    }

    /// <summary>
    /// Builds the engine if needed, releases the outgoing file and starts the new one, with every
    /// blocking native call on the session's background chain. Spec §4.3, §6.
    /// </summary>
    /// <param name="videoPath">Absolute path of the video file to play.</param>
    private async Task OpenAsync(string videoPath)
    {
        try
        {
            await EnsureEngineAsync().ConfigureAwait(true);

            if (_isDisposed || _libVlc == null || _mediaPlayer == null) return;

            // A later Open won the race while the engine was being built.
            if (!string.Equals(CurrentPath, videoPath, StringComparison.Ordinal)) return;

            var libVlc = _libVlc;
            var player = _mediaPlayer;
            var outgoing = _media;
            _media = null;

            LibVLCSharp.Shared.Media? incoming = null;

            // The outgoing Media holds the previous file's handle; stop the decoder and dispose it
            // before opening the next, so a file that was just watched can still be moved or
            // deleted. The engine and player themselves are reused. Stop blocks until libVLC's
            // decoder threads unwind, so it runs on the chain rather than on the pump. Spec §4.3, §6.
            await RunNative(() =>
            {
                if (outgoing != null)
                {
                    player.Stop();
                    outgoing.Dispose();
                }

                incoming = new LibVLCSharp.Shared.Media(libVlc, videoPath, LibVLCSharp.Shared.FromType.FromPath);
            }).ConfigureAwait(true);

            if (incoming == null) return;

            if (_isDisposed || !string.Equals(CurrentPath, videoPath, StringComparison.Ordinal))
            {
                // Superseded or torn down while the outgoing file was being released.
                var orphan = incoming;
                _ = RunNative(() => orphan.Dispose());
                return;
            }

            _media = incoming;
            player.Play(incoming);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to open media for playback: {Path}", videoPath);
            Failed?.Invoke(this, ex.Message);
        }
    }

    /// <summary>
    /// Builds the libVLC engine and MediaPlayer from the view's swapchain options, once per session.
    /// Spec §4.3, §7.
    /// </summary>
    private Task EnsureEngineAsync()
    {
        if (_mediaPlayer != null || _swapChainOptions == null) return Task.CompletedTask;
        return _engineTask ??= BuildEngineAsync();
    }

    /// <summary>
    /// Constructs the engine off the UI thread and binds it to the view. Spec §4.3, §6, §7.
    /// </summary>
    /// <remarks>
    /// The LibVLC constructor loads and probes the bundled plugin cache, which is close to a second
    /// on a cold start and ran on the UI thread from the first double-click. Only the VideoView
    /// assignment genuinely needs the UI thread, and the engine is still built from this surface's
    /// own swapchain options, as §4.3 requires.
    /// </remarks>
    private async Task BuildEngineAsync()
    {
        string[] options = _swapChainOptions!.Concat(GetAppEngineOptions()).ToArray();

        LibVLCSharp.Shared.LibVLC? libVlc = null;
        LibVLCSharp.Shared.MediaPlayer? player = null;

        await RunNative(() =>
        {
            libVlc = new LibVLCSharp.Shared.LibVLC(options);
            player = new LibVLCSharp.Shared.MediaPlayer(libVlc);
        }).ConfigureAwait(true);

        if (libVlc == null || player == null) return;

        if (_isDisposed)
        {
            // Disposed while the engine was being built, so nothing will ever render from it.
            var orphanPlayer = player;
            var orphanEngine = libVlc;
            _ = RunNative(() =>
            {
                orphanPlayer.Dispose();
                orphanEngine.Dispose();
            });
            return;
        }

        _libVlc = libVlc;
        _mediaPlayer = player;

        player.Playing += MediaPlayer_Playing;
        player.Paused += MediaPlayer_Paused;
        player.Stopped += MediaPlayer_Stopped;
        player.EndReached += MediaPlayer_EndReached;
        player.EncounteredError += MediaPlayer_EncounteredError;

        if (_videoView != null)
        {
            _videoView.MediaPlayer = player;
        }

        Serilog.Log.Information("LibVLC engine created for playback surface.");
    }

    /// <summary>
    /// Stops playback without blocking the caller. Spec §4.3, §6.
    /// </summary>
    public void Stop()
    {
        var player = _mediaPlayer;
        if (player == null) return;

        RunNative(player.Stop);
    }

    /// <summary>Forwards libVLC's Playing notification. Spec §4.3.</summary>
    private void MediaPlayer_Playing(object? sender, EventArgs e) => Playing?.Invoke(this, EventArgs.Empty);

    /// <summary>Forwards libVLC's Paused notification. Spec §4.3.</summary>
    private void MediaPlayer_Paused(object? sender, EventArgs e) => Paused?.Invoke(this, EventArgs.Empty);

    /// <summary>Forwards libVLC's Stopped notification. Spec §4.3.</summary>
    private void MediaPlayer_Stopped(object? sender, EventArgs e) => Stopped?.Invoke(this, EventArgs.Empty);

    /// <summary>Forwards libVLC's EndReached notification. Spec §4.3.</summary>
    private void MediaPlayer_EndReached(object? sender, EventArgs e) => EndReached?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Surfaces an unplayable file rather than leaving a silent black frame. Spec §4.3, §4.12.
    /// </summary>
    private void MediaPlayer_EncounteredError(object? sender, EventArgs e)
    {
        Serilog.Log.Error("LibVLC playback error encountered for file: {Path}", CurrentPath);
        Failed?.Invoke(this, "This file could not be played.");
    }

    /// <summary>
    /// Reports whether the open media actually carries a video track (false for audio-only files). Spec §4.3.
    /// </summary>
    public bool HasVideoTrack()
    {
        try
        {
            return _mediaPlayer != null && _mediaPlayer.VideoTrackCount > 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Stops playback and releases the current file's handle, keeping the engine and view for reuse. Spec §4.3, §6.
    /// </summary>
    /// <remarks>
    /// The engine deliberately survives. It is bound to the view's swapchain, which outlives any one
    /// file, so tearing it down per video meant paying libVLC's full native start-up - plugin cache
    /// scan included - on every double-click, and returned a MediaPlayer at stock defaults that the
    /// surface then had to re-apply the user's volume and rate to. Only Dispose releases the engine.
    /// </remarks>
    public void CloseMedia()
    {
        _pendingPath = null;
        CurrentPath = null;

        var player = _mediaPlayer;
        var media = _media;
        _media = null;

        if (player == null && media == null) return;

        // Stop before releasing the media: the player must not be decoding from a Media that is
        // about to be disposed. Both go on the native chain, so closing the pane returns
        // immediately instead of holding the pump for the length of the decoder unwind. Spec §6.
        RunNative(() =>
        {
            player?.Stop();
            media?.Dispose();
        });
    }

    /// <summary>
    /// Stops playback and tears down the engine and player, keeping only the view. Spec §4.3, §6.
    /// </summary>
    private void ReleaseEngine()
    {
        var player = _mediaPlayer;
        var media = _media;
        var libVlc = _libVlc;
        _mediaPlayer = null;
        _media = null;
        _libVlc = null;
        _engineTask = null;

        if (player != null)
        {
            player.Playing -= MediaPlayer_Playing;
            player.Paused -= MediaPlayer_Paused;
            player.Stopped -= MediaPlayer_Stopped;
            player.EndReached -= MediaPlayer_EndReached;
            player.EncounteredError -= MediaPlayer_EncounteredError;

            // Detach from the view before stopping: the view must not render from a player that is
            // being torn down on another thread. This half is UI-thread work and stays here. Spec §6.
            if (_videoView != null)
            {
                _videoView.MediaPlayer = null;
            }
        }

        if (player == null && media == null && libVlc == null) return;

        // The blocking half. Stop joins the decoder threads and the two Disposes unwind the engine
        // and its plugin handles; done inline this was a multi-hundred-millisecond stall on every
        // player close. Ordering is guaranteed by the chain, so the player is always stopped before
        // its media and engine are released. Spec §6.
        RunNative(() =>
        {
            player?.Stop();
            player?.Dispose();
            media?.Dispose();
            libVlc?.Dispose();
        });
    }

    /// <summary>
    /// Deterministically disposes every unmanaged libVLC object and the view itself. Spec §4.3, §6.
    /// </summary>
    /// <remarks>
    /// Returns as soon as the UI-thread half is done; the native teardown it queues is observable
    /// through <see cref="PendingNativeWork"/>. Disposal is still explicit and ordered - nothing is
    /// left to a finalizer - it simply does not hold the message pump while libVLC unwinds.
    /// </remarks>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        ReleaseEngine();

        if (_videoView != null)
        {
            _videoView.Initialized -= VideoView_Initialized;
            _host.Children.Remove(_videoView);
            _videoView = null;
        }

        _swapChainOptions = null;
    }

    /// <summary>
    /// Runs libVLC's one-time native initialization, guarded so repeated opens do not re-probe. Spec §4.3, §7.
    /// </summary>
    public static void EnsureCoreInitialized()
    {
        lock (CoreInitLock)
        {
            if (_coreInitialized) return;

            try
            {
                LibVLCSharp.Shared.Core.Initialize();
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "LibVLCSharp Core.Initialize failed or warned.");
            }

            _coreInitialized = true;
        }
    }
}
