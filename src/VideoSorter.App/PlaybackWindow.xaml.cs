using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using LibVLCSharp.Shared;
using LibVLC = LibVLCSharp.Shared.LibVLC;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using Media = LibVLCSharp.Shared.Media;
using FromType = LibVLCSharp.Shared.FromType;
using WinRT.Interop;
using Microsoft.UI.Windowing;
using Microsoft.UI;

namespace VideoSorter.App;

/// <summary>
/// Dedicated playback window hosting libVLC hardware-accelerated video rendering and full media controls. Spec §4.3, §7.
/// </summary>
public sealed partial class PlaybackWindow : Window
{
    // The WinUI VideoView owns its own D3D11 device and swapchain, and libVLC can only be pointed at
    // them through arguments supplied to the LibVLC constructor. An engine therefore cannot be shared
    // between windows that each own a swapchain, and cannot exist before its view does; VlcPlaybackSession
    // encapsulates that ordering and is shared with the inline player surface. Spec §4.3, §6, §7.
    private VideoSorter.App.Services.VlcPlaybackSession? _session;

    /// <summary>Live MediaPlayer owned by the playback session, or null before it opens. Spec §4.3.</summary>
    private LibVLCSharp.Shared.MediaPlayer? ActivePlayer => _session?.Player;

    private readonly string _videoPath;
    private readonly DispatcherTimer _positionTimer;
    private bool _isUserDraggingSlider;
    private AppWindow? _appWindow;
    private bool _isDisposed;
    private int _previousVolume = 100;
    private long _startPositionMs;

    // Set while the position timer writes ScrubSlider.Value. That write raises ValueChanged, which is
    // the same handler the user's drag goes through, so without this flag the poll writeback would be
    // indistinguishable from a scrub and would seek the player back to where it already was. Spec §4.3.
    private bool _isProgrammaticSliderUpdate;

    // libVLC's Time lags a seek by a few hundred milliseconds. Until it catches up the timer would
    // read the pre-seek position and snap the thumb backwards, so polling pauses briefly after a
    // seek rather than fighting it. Spec §4.3.
    private static readonly TimeSpan PostSeekPollSuppression = TimeSpan.FromMilliseconds(500);
    private DateTime _suppressPollUntilUtc = DateTime.MinValue;

    // The speed ComboBox raises SelectionChanged during InitializeComponent (it has SelectedIndex="3"),
    // long before the player exists, so the chosen rate is remembered here and applied once libVLC is
    // ready. It is also the record of what the UI is promising, used to avoid re-applying a rate that
    // is already active. Spec §4.3.
    private float _desiredRate = 1.0f;

    /// <summary>
    /// Initializes playback window with a video file path and configures libVLC player lifecycle. Spec §4.3, §7.
    /// </summary>
    /// <param name="videoPath">Absolute path of the video file to play.</param>
    /// <param name="startPositionMs">Optional millisecond position to resume playback from.</param>
    public PlaybackWindow(string videoPath, long startPositionMs = 0)
    {
        InitializeComponent();

        _videoPath = videoPath;
        _startPositionMs = startPositionMs;

        TitleTextBlock.Text = Path.GetFileName(videoPath);
        Title = $"Playback - {Path.GetFileName(videoPath)}";

        InitializeAppWindow();

        // Configure position polling timer
        _positionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _positionTimer.Tick += PositionTimer_Tick;

        WireInputHandlers();

        Closed += PlaybackWindow_Closed;

        InitializeLibVlcPlayer(videoPath);
    }

    /// <summary>
    /// Attaches keyboard and scrub-bar input with handledEventsToo, which is the only way either one
    /// can work. Slider marks its pointer events handled in a class handler, and Button/Slider/ComboBox
    /// mark keys handled, both of which run before ordinary instance handlers - so the markup-attached
    /// versions of these handlers never fired at all. Spec §4.2, §4.3.
    /// </summary>
    private void WireInputHandlers()
    {
        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(PlaybackWindow_KeyDown), handledEventsToo: true);

        ScrubSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ScrubSlider_PointerPressed), handledEventsToo: true);
        ScrubSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(ScrubSlider_PointerReleased), handledEventsToo: true);

        // A drag that ends off the thumb - or is interrupted by the window losing activation - never
        // raises PointerReleased, which would otherwise strand the drag flag and freeze the readout.
        ScrubSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(ScrubSlider_PointerReleased), handledEventsToo: true);

        VolumeSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(VolumeSlider_PointerPressed), handledEventsToo: true);

        RootGrid.Loaded += (_, _) => FocusPlayerRoot();
    }

    /// <summary>
    /// Puts XAML focus back on the player root. AppWindow.SetPresenter re-activates the XAML island
    /// without restoring focus, and a null-focus tree routes KeyDown from the root visual downward -
    /// which can never reach a handler on a descendant. Every shortcut died in fullscreen for exactly
    /// this reason, including Escape, which left no way out. Spec §4.2, §4.3.
    /// </summary>
    private void FocusPlayerRoot()
    {
        if (_isDisposed) return;
        RootGrid.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Configures WinUI AppWindow handle for fullscreen toggling. Spec §4.3.
    /// </summary>
    private void InitializeAppWindow()
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
    }

    /// <summary>
    /// Creates the playback session, which builds the engine once its VideoView swapchain exists. Spec §4.3, §7.
    /// </summary>
    private void InitializeLibVlcPlayer(string videoPath)
    {
        try
        {
            _session = new VideoSorter.App.Services.VlcPlaybackSession(PlayerContainer);
            _session.EndReached += MediaPlayer_EndReached;
            _session.Playing += MediaPlayer_Playing;
            _session.Paused += MediaPlayer_Paused;
            _session.Stopped += MediaPlayer_Stopped;

            // The view is created here but its swapchain, and therefore the engine, only exist once
            // the view has loaded; the session queues the open request until then. Spec §4.3.
            _session.AttachView();
            if (_session.View != null)
            {
                _session.View.DoubleTapped += VideoViewControl_DoubleTapped;
            }

            _session.Open(videoPath);
            _positionTimer.Start();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to initialize LibVLC playback for file: {Path}", videoPath);
        }
    }

    /// <summary>
    /// Handles MediaPlayer Playing event to update Play/Pause UI state. Spec §4.3.
    /// </summary>
    private void MediaPlayer_Playing(object? sender, EventArgs e)
    {
        // Raised on libVLC's native thread. The window can close between the enqueue and the
        // callback running, so the disposed state is checked on both sides before touching XAML.
        if (_isDisposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            PlayPauseIcon.Glyph = "\uE103"; // Pause icon
            ToolTipService.SetToolTip(PlayPauseButton, "Pause (Space)");

            if (_startPositionMs > 0 && ActivePlayer != null)
            {
                ActivePlayer.Time = _startPositionMs;
                _startPositionMs = 0;
            }

            // First chance to apply a rate chosen before libVLC existed. ApplyRate no-ops when the
            // engine already holds that rate, so resuming from pause no longer resets the input
            // clock on every single Playing event. Spec §4.3.
            ApplyRate();
        });
    }

    /// <summary>
    /// Handles MediaPlayer Paused event to update Play/Pause UI state. Spec §4.3.
    /// </summary>
    private void MediaPlayer_Paused(object? sender, EventArgs e)
    {
        if (_isDisposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            PlayPauseIcon.Glyph = "\uE102"; // Play icon
            ToolTipService.SetToolTip(PlayPauseButton, "Play (Space)");
        });
    }

    /// <summary>
    /// Handles MediaPlayer Stopped event to update Play/Pause UI state. Spec §4.3.
    /// </summary>
    private void MediaPlayer_Stopped(object? sender, EventArgs e)
    {
        if (_isDisposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            PlayPauseIcon.Glyph = "\uE102"; // Play icon
            ToolTipService.SetToolTip(PlayPauseButton, "Play (Space)");
        });
    }

    /// <summary>
    /// Handles video completion and resets play state. Spec §4.3.
    /// </summary>
    private void MediaPlayer_EndReached(object? sender, EventArgs e)
    {
        if (_isDisposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            PlayPauseIcon.Glyph = "\uE102"; // Play icon
            ScrubSlider.Value = 100;
        });
    }

    /// <summary>
    /// Updates position slider and formatted time display during video playback. Spec §4.3.
    /// </summary>
    private void PositionTimer_Tick(object? sender, object e)
    {
        if (ActivePlayer == null || _isUserDraggingSlider || _isDisposed) return;

        // Hold off until libVLC's clock has caught up with the last seek, or the thumb visibly
        // rubber-bands back to the old position. Spec §4.3.
        if (DateTime.UtcNow < _suppressPollUntilUtc) return;

        long currentMs = ActivePlayer.Time;
        long totalMs = ActivePlayer.Length;

        if (totalMs > 0)
        {
            double progress = (double)currentMs / totalMs * 100.0;

            _isProgrammaticSliderUpdate = true;
            try
            {
                ScrubSlider.Value = Math.Clamp(progress, 0, 100);
            }
            finally
            {
                _isProgrammaticSliderUpdate = false;
            }

            TimeSpan currentSpan = TimeSpan.FromMilliseconds(currentMs);
            TimeSpan totalSpan = TimeSpan.FromMilliseconds(totalMs);

            CurrentTimeTextBlock.Text = currentSpan.Hours > 0
                ? currentSpan.ToString(@"hh\:mm\:ss")
                : currentSpan.ToString(@"mm\:ss");

            TotalTimeTextBlock.Text = totalSpan.Hours > 0
                ? totalSpan.ToString(@"hh\:mm\:ss")
                : totalSpan.ToString(@"mm\:ss");
        }
    }

    /// <summary>
    /// Handles play/pause toggle button click. Spec §4.3.
    /// </summary>
    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActivePlayer == null) return;

        if (ActivePlayer.IsPlaying)
        {
            ActivePlayer.Pause();
        }
        else
        {
            ActivePlayer.Play();
        }
    }

    /// <summary>
    /// Handles stop playback button click. Spec §4.3.
    /// </summary>
    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        // Through the session rather than the player directly: libVLC's Stop blocks until the
        // decoder threads join, which on the UI thread hung the window. Spec §4.3, §6.
        _session?.Stop();
        ScrubSlider.Value = 0;
        CurrentTimeTextBlock.Text = "00:00";
    }

    /// <summary>
    /// Flags user slider interaction start to prevent position jitter. Spec §4.3.
    /// </summary>
    private void ScrubSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isUserDraggingSlider = true;

        if (ScrubSlider.ActualWidth > 0)
        {
            double posX = e.GetCurrentPoint(ScrubSlider).Position.X;
            double ratio = Math.Clamp(posX / ScrubSlider.ActualWidth, 0.0, 1.0);
            ScrubSlider.Value = ratio * ScrubSlider.Maximum;
        }

        SeekToSliderPosition();
        FocusPlayerRoot();
    }

    /// <summary>
    /// Finalizes slider scrub interaction and seeks video position. Spec §4.3.
    /// </summary>
    private void ScrubSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isUserDraggingSlider) return;

        _isUserDraggingSlider = false;
        SeekToSliderPosition();
    }

    /// <summary>
    /// Handles scrub slider value changes during drag, tap or keyboard nudge. Spec §4.3.
    /// </summary>
    private void ScrubSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // The position timer's own writeback comes through here too; only user-driven changes seek.
        if (_isProgrammaticSliderUpdate) return;
        if (ActivePlayer == null || ActivePlayer.Length <= 0) return;

        SeekToSliderPosition();

        TimeSpan target = TimeSpan.FromMilliseconds(ActivePlayer.Length * (e.NewValue / 100.0));
        CurrentTimeTextBlock.Text = target.Hours > 0
            ? target.ToString(@"hh\:mm\:ss")
            : target.ToString(@"mm\:ss");
    }

    /// <summary>
    /// Seeks MediaPlayer to relative slider percentage position. Spec §4.3.
    /// </summary>
    private void SeekToSliderPosition()
    {
        if (ActivePlayer == null || ActivePlayer.Length <= 0) return;
        float targetPosition = (float)(ScrubSlider.Value / 100.0);
        ActivePlayer.Position = Math.Clamp(targetPosition, 0f, 1f);
        _suppressPollUntilUtc = DateTime.UtcNow + PostSeekPollSuppression;
    }

    private void VolumeSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (VolumeSlider.ActualWidth > 0)
        {
            double posX = e.GetCurrentPoint(VolumeSlider).Position.X;
            double ratio = Math.Clamp(posX / VolumeSlider.ActualWidth, 0.0, 1.0);
            VolumeSlider.Value = ratio * VolumeSlider.Maximum;
        }
        FocusPlayerRoot();
    }

    /// <summary>
    /// Handles volume slider value change and updates MediaPlayer volume. Spec §4.3.
    /// </summary>
    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        int newVolume = (int)Math.Clamp(e.NewValue, 0, 100);
        if (ActivePlayer != null)
        {
            ActivePlayer.Volume = newVolume;
        }

        UpdateVolumeIcon(newVolume);
    }

    /// <summary>
    /// Toggles audio mute state. Spec §4.3.
    /// </summary>
    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActivePlayer == null) return;

        if (VolumeSlider.Value > 0)
        {
            _previousVolume = (int)VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else
        {
            VolumeSlider.Value = _previousVolume > 0 ? _previousVolume : 50;
        }
    }

    /// <summary>
    /// Updates volume glyph based on current percentage. Spec §4.3.
    /// </summary>
    private void UpdateVolumeIcon(int volume)
    {
        if (volume == 0)
        {
            VolumeIcon.Glyph = "\uE74F"; // Mute icon
        }
        else if (volume < 50)
        {
            VolumeIcon.Glyph = "\uE993"; // Low volume icon
        }
        else
        {
            VolumeIcon.Glyph = "\uE767"; // High volume icon
        }
    }

    /// <summary>
    /// Handles playback rate selection change. Spec §4.3.
    /// </summary>
    private void SpeedComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedComboBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tagStr &&
            float.TryParse(tagStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float rate))
        {
            // Recorded even when there is no player yet: this fires once during InitializeComponent
            // because the ComboBox carries SelectedIndex="3", and that selection used to be dropped
            // on the floor and never re-applied. Spec §4.3.
            _desiredRate = rate;
            ApplyRate();
            FocusPlayerRoot();
        }
    }

    /// <summary>
    /// Pushes the selected playback rate onto libVLC, guarding the cases that made speed changes
    /// glitch: re-applying a rate that is already active resets the input clock for nothing, and a
    /// rate set while paused reprograms the clock without producing a new picture, which leaves the
    /// vout parked on a stale frame. Spec §4.3.
    /// </summary>
    private void ApplyRate()
    {
        var player = ActivePlayer;
        if (player == null || _isDisposed) return;
        if (Math.Abs(player.Rate - _desiredRate) < 0.001f) return;

        // libvlc_media_player_set_rate returns -1 on rejection, 0 on acceptance. Discarding that
        // return value left the combo advertising a speed the engine was never playing at.
        if (player.SetRate(_desiredRate) != 0)
        {
            Serilog.Log.Warning("libVLC rejected playback rate {Rate} for {Path}", _desiredRate, _videoPath);
            SyncSpeedComboToPlayer();
            return;
        }

        // Paused: nudge the clock so the vout renders one frame at the new rate instead of holding
        // the previous frame until something else forces a redraw. Spec §4.3.
        if (!player.IsPlaying && player.Length > 0)
        {
            player.Time = player.Time;
        }
    }

    /// <summary>
    /// Snaps the speed ComboBox back to the rate libVLC is actually running at. Spec §4.3, §4.12.
    /// </summary>
    private void SyncSpeedComboToPlayer()
    {
        var player = ActivePlayer;
        if (player == null) return;

        float actual = player.Rate;
        _desiredRate = actual;

        foreach (var candidate in SpeedComboBox.Items)
        {
            if (candidate is ComboBoxItem cbi &&
                cbi.Tag is string t &&
                float.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) &&
                Math.Abs(v - actual) < 0.001f)
            {
                SpeedComboBox.SelectedItem = cbi;
                return;
            }
        }
    }

    /// <summary>
    /// Toggles fullscreen presentation mode for playback window. Spec §4.3.
    /// </summary>
    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    /// <summary>
    /// Toggles video player double-tap to fullscreen mode. Spec §4.3.
    /// </summary>
    private void VideoViewControl_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ToggleFullscreen();
        e.Handled = true;
    }

    /// <summary>
    /// Toggles between FullScreen and Overlapped presenter mode. Spec §4.3.
    /// </summary>
    private void ToggleFullscreen()
    {
        if (_appWindow == null) return;

        if (_appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            _appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            FullscreenIcon.Glyph = "\uE740"; // Enter Fullscreen icon
        }
        else
        {
            _appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            FullscreenIcon.Glyph = "\uE73F"; // Exit Fullscreen icon
        }

        // The presenter swap drops focus, and the button the user just clicked may no longer be
        // reachable. Without this the shortcut handler is unreachable and fullscreen becomes a
        // dead end - Escape included. Spec \u00A74.2, \u00A74.3.
        FocusPlayerRoot();
    }

    /// <summary>
    /// Seeks by a relative number of seconds for keyboard navigation. Spec §4.3.
    /// </summary>
    private void SeekRelative(int seconds)
    {
        if (ActivePlayer == null || ActivePlayer.Length <= 0) return;
        long target = Math.Clamp(ActivePlayer.Time + (seconds * 1000L), 0, ActivePlayer.Length);
        ActivePlayer.Time = target;
        _suppressPollUntilUtc = DateTime.UtcNow + PostSeekPollSuppression;

        // This is already the seek; letting the slider write re-enter ValueChanged would seek a
        // second time to a position rounded through the slider's StepFrequency. Spec §4.3.
        _isProgrammaticSliderUpdate = true;
        try
        {
            ScrubSlider.Value = Math.Clamp((double)target / ActivePlayer.Length * 100.0, 0, 100);
        }
        finally
        {
            _isProgrammaticSliderUpdate = false;
        }

        TimeSpan currentSpan = TimeSpan.FromMilliseconds(target);
        CurrentTimeTextBlock.Text = currentSpan.Hours > 0
            ? currentSpan.ToString(@"hh\:mm\:ss")
            : currentSpan.ToString(@"mm\:ss");
    }

    /// <summary>
    /// Handles keyboard shortcuts for PlaybackWindow. Spec §4.3.
    /// </summary>
    private void PlaybackWindow_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // This handler is attached handledEventsToo, so it also sees keys a focused Button, Slider or
        // ComboBox has already acted on. Acting again would apply the input twice - an arrow key would
        // both nudge the slider and seek. Spec §4.2, §4.3.
        if (VideoSorter.App.Services.PlayerShortcutInput.ShouldDeferToFocusedControl(
                e.Key, FocusManager.GetFocusedElement(RootGrid.XamlRoot)))
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Space:
            case VirtualKey.K:
                PlayPauseButton_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.Left:
                SeekRelative(-5);
                break;
            case VirtualKey.Right:
                SeekRelative(5);
                break;
            case VirtualKey.J:
                SeekRelative(-10);
                break;
            case VirtualKey.L:
                SeekRelative(10);
                break;
            case VirtualKey.Up:
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 5);
                break;
            case VirtualKey.Down:
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 5);
                break;
            case VirtualKey.M:
                MuteButton_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.F:
            case VirtualKey.F11:
                ToggleFullscreen();
                break;
            case VirtualKey.Escape:
                if (_appWindow != null && _appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
                {
                    ToggleFullscreen();
                }
                else
                {
                    Close();
                }
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Closes pop-out playback window and resumes inline playback in the main application. Spec §4.3.
    /// </summary>
    private void ReturnToAppButton_Click(object sender, RoutedEventArgs e)
    {
        long currentMs = ActivePlayer?.Time ?? 0;
        string videoPath = _videoPath;

        DisposePlayer();
        Close();

        MainPage.ReturnFromPopOut(videoPath, currentMs);
    }

    /// <summary>
    /// Deterministically cleans up and disposes all libVLC native instances upon window close. Spec §4.3, §6.
    /// </summary>
    private void PlaybackWindow_Closed(object sender, WindowEventArgs args)
    {
        DisposePlayer();
    }

    /// <summary>
    /// Disposes MediaPlayer, Media, and LibVLC objects deterministically. Spec §4.3, §6.
    /// </summary>
    public void DisposePlayer()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        VideoSorter.App.Services.PlaybackSessionManager.UnregisterWindow(this);
        _positionTimer.Stop();
        _positionTimer.Tick -= PositionTimer_Tick;

        if (_session != null)
        {
            if (_session.View != null)
            {
                _session.View.DoubleTapped -= VideoViewControl_DoubleTapped;
            }

            _session.EndReached -= MediaPlayer_EndReached;
            _session.Playing -= MediaPlayer_Playing;
            _session.Paused -= MediaPlayer_Paused;
            _session.Stopped -= MediaPlayer_Stopped;

            // The session disposes MediaPlayer, Media, the engine and the view in that order. The
            // forced GC.Collect/WaitForPendingFinalizers that used to sit here stalled every window
            // close for hundreds of milliseconds, and disposal is already deterministic without it.
            _session.Dispose();
            _session = null;
        }
    }
}
