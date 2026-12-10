using System;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using VideoSorter.App.Services;
using Windows.System;

namespace VideoSorter.App.Controls;

/// <summary>
/// Arguments describing a request to detach inline playback into the separate window. Spec §4.3.
/// </summary>
public sealed class PopOutRequestedEventArgs : EventArgs
{
    /// <summary>Absolute path of the file currently open inline. Spec §4.3.</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Playback position in milliseconds to resume in the pop-out window. Spec §4.3.</summary>
    public long PositionMs { get; init; }
}

/// <summary>
/// Full-playback surface hosted inline in the browsing view, wrapping one libVLC session with
/// scrub bar, volume, speed, fullscreen, pop-out and close controls. Spec §4.3.
/// </summary>
public sealed partial class InlinePlayerControl : UserControl
{
    // Chrome hides after this long without pointer movement, matching the behaviour of a normal
    // media player: the controls get out of the way of the picture but return on the first move.
    private static readonly TimeSpan ChromeIdleTimeout = TimeSpan.FromSeconds(2.5);

    // Width below which secondary controls are dropped so the transport row never overflows. The
    // player shares the pane with the left rail, so it gets narrow long before the window does.
    private const double CompactWidthThreshold = 620;
    private const double UltraCompactWidthThreshold = 420;

    private readonly DispatcherTimer _positionTimer;
    private readonly DispatcherTimer _chromeTimer;

    private VlcPlaybackSession? _session;
    private bool _isUserDraggingSlider;
    private bool _isFullscreen;
    private double _volumeBeforeMute = 100;
    private string? _currentPath;
    private long _startPositionMs;

    // Set while the position timer writes ScrubSlider.Value. That write raises ValueChanged, the same
    // handler a user drag arrives through, so without this flag the poll writeback is indistinguishable
    // from a scrub and seeks the player to where it already is. Spec §4.3.
    private bool _isProgrammaticSliderUpdate;

    // libVLC's Time lags a seek by a few hundred milliseconds. Until it catches up the timer reads the
    // pre-seek position and snaps the thumb backwards, so polling stands down briefly after a seek
    // rather than fighting it. Spec §4.3.
    private static readonly TimeSpan PostSeekPollSuppression = TimeSpan.FromMilliseconds(500);
    private DateTime _suppressPollUntilUtc = DateTime.MinValue;

    // What the speed ComboBox is currently promising. Kept separately so the rate can be applied once
    // the player exists, and so an unchanged rate is never re-applied - re-applying resets libVLC's
    // input clock, which is what made every un-pause stutter. Spec §4.3.
    private float _desiredRate = 1.0f;

    /// <summary>Raised when the user closes the inline player. Spec §4.3.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Raised when the user asks for playback to move to the separate window. Spec §4.3.</summary>
    public event EventHandler<PopOutRequestedEventArgs>? PopOutRequested;

    /// <summary>Raised when the user toggles fullscreen; the argument is the requested state. Spec §4.3.</summary>
    public event EventHandler<bool>? FullscreenRequested;

    /// <summary>
    /// Initializes the inline player, its polling timers and input handling. Spec §4.3.
    /// </summary>
    public InlinePlayerControl()
    {
        InitializeComponent();

        _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _positionTimer.Tick += PositionTimer_Tick;

        _chromeTimer = new DispatcherTimer { Interval = ChromeIdleTimeout };
        _chromeTimer.Tick += ChromeTimer_Tick;

        RootGrid.PointerMoved += RootGrid_PointerMoved;
        RootGrid.DoubleTapped += RootGrid_DoubleTapped;
        PlayerHost.Tapped += PlayerHost_Tapped;

        // handledEventsToo on both: Slider's class handler marks its pointer events handled, and a
        // focused Button/Slider/ComboBox marks keys handled, all before ordinary instance handlers
        // run. Attached the markup way, neither of these ever fired. Spec §4.2, §4.3.
        AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(InlinePlayerControl_KeyDown), handledEventsToo: true);

        ScrubSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ScrubSlider_PointerPressed), handledEventsToo: true);
        ScrubSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(ScrubSlider_PointerReleased), handledEventsToo: true);

        // A drag released off the thumb never raises PointerReleased, which would strand the drag
        // flag and leave the position readout frozen. Spec §4.3.
        ScrubSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(ScrubSlider_PointerReleased), handledEventsToo: true);

        VolumeSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(VolumeSlider_PointerPressed), handledEventsToo: true);

        SizeChanged += InlinePlayerControl_SizeChanged;
    }

    /// <summary>True while a file is loaded in the inline surface. Spec §4.3.</summary>
    public bool IsOpen => _session != null;

    /// <summary>True while the app is presenting this player fullscreen. Spec §4.3.</summary>
    public bool IsFullscreen => _isFullscreen;

    /// <summary>
    /// Opens a video file in the inline surface, replacing anything already playing. Spec §4.3.
    /// </summary>
    /// <param name="videoPath">Absolute path of the video file to play.</param>
    /// <param name="startPositionMs">Optional millisecond position to resume playback from.</param>
    public void Open(string videoPath, long startPositionMs = 0)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return;

        _startPositionMs = startPositionMs;
        _currentPath = videoPath;
        TitleText.Text = Path.GetFileName(videoPath);
        AudioOnlyText.Text = Path.GetFileName(videoPath);

        if (!File.Exists(videoPath))
        {
            ShowError("This file no longer exists at its indexed location.");
            return;
        }

        ErrorPanel.Visibility = Visibility.Collapsed;
        AudioOnlyPanel.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Visible;

        ResetTransportState();

        // A live session is reused across files. It owns one VideoView and one engine bound to that
        // view's swapchain; neither depends on which file is playing, so tearing them down per video
        // paid libVLC's full native start-up on every double-click and dropped the user's volume and
        // rate back to stock. Open() releases the outgoing file's handle before loading the next, so
        // a video that was just watched can still be moved. Spec §4.3, §6.
        if (_session == null)
        {
            _session = new VlcPlaybackSession(PlayerHost);
            _session.Playing += Session_Playing;
            _session.Paused += Session_Paused;
            _session.Stopped += Session_Stopped;
            _session.EndReached += Session_EndReached;
            _session.Failed += Session_Failed;
            _session.AttachView();
        }

        _session.Open(videoPath);

        _positionTimer.Start();
        ShowChrome();
        Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Stops playback and releases every libVLC object held by the inline surface. Spec §4.3, §6.
    /// </summary>
    public void ClosePlayer()
    {
        _positionTimer.Stop();
        _chromeTimer.Stop();
        TeardownSession();
        _currentPath = null;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        AudioOnlyPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Records the fullscreen state applied by the host so the glyph stays in sync. Spec §4.3.
    /// </summary>
    /// <param name="isFullscreen">True when the host is presenting this player fullscreen.</param>
    public void SetFullscreenState(bool isFullscreen)
    {
        _isFullscreen = isFullscreen;
        FullscreenIcon.Glyph = isFullscreen ? "\uE73F" : "\uE740";
        ShowChrome();

        // The host has just swapped the AppWindow presenter, which re-activates the XAML island and
        // does not restore focus. With focus unset, KeyDown starts at the root visual and only
        // bubbles upward, so it can never reach this control - which is why no shortcut worked in
        // fullscreen, Escape included, leaving no way back out. Spec \u00A74.2, \u00A74.3.
        ReclaimFocus();
    }

    /// <summary>
    /// Takes XAML focus back onto the player surface so the transport shortcuts stay reachable.
    /// Called after anything that can strand or drop focus: a presenter change, the chrome fading
    /// out from under a focused button, or a resize collapsing one. Spec §4.2, §4.3.
    /// </summary>
    public void ReclaimFocus()
    {
        if (_session == null) return;
        Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Pulls focus back if it is sitting on a chrome control that has just been hidden or collapsed.
    /// A collapsed or non-hit-testable element drops focus to null, which silently kills every
    /// keyboard shortcut. Spec \u00A74.2, \u00A74.3.
    /// </summary>
    private void ReclaimFocusIfLostToHiddenChrome()
    {
        if (_session == null) return;

        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused == null)
        {
            ReclaimFocus();
            return;
        }

        for (var node = focused; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, TopStrip) || ReferenceEquals(node, BottomStrip))
            {
                ReclaimFocus();
                return;
            }
        }
    }

    /// <summary>
    /// Unsubscribes and disposes the current playback session. Spec §4.3, §6.
    /// </summary>
    private void TeardownSession()
    {
        if (_session == null) return;

        _session.Playing -= Session_Playing;
        _session.Paused -= Session_Paused;
        _session.Stopped -= Session_Stopped;
        _session.EndReached -= Session_EndReached;
        _session.Failed -= Session_Failed;
        _session.Dispose();
        _session = null;
    }

    /// <summary>
    /// Returns transport controls to their neutral state before a new file opens. Spec §4.3.
    /// </summary>
    private void ResetTransportState()
    {
        _isUserDraggingSlider = false;
        ScrubSlider.Value = 0;
        CurrentTimeText.Text = "00:00";
        TotalTimeText.Text = "00:00";
        PlayPauseIcon.Glyph = "\uE102"; // Play glyph until libVLC reports the first frame
    }

    // ---- libVLC session events. All arrive on a libVLC thread and must hop to the UI thread. ----

    /// <summary>Updates transport UI when playback starts. Spec §4.3.</summary>
    private void Session_Playing(object? sender, EventArgs e) => RunOnUi(() =>
    {
        PlayPauseIcon.Glyph = "\uE103";
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;

        if (_startPositionMs > 0 && _session?.Player != null)
        {
            _session.Player.Time = _startPositionMs;
            _startPositionMs = 0;
        }

        // The player now survives across files, so volume and rate carry over on their own. This
        // still runs because the very first play happens against a player created at libVLC's
        // defaults, and because rate is not guaranteed to be retained across a Stop/Play. Spec §4.3.
        ApplyTransportSettingsToPlayer();

        // libVLC only knows the track layout once decoding has started, so audio-only files can
        // only be detected here rather than at open time. Spec §4.3.
        bool hasVideo = _session?.HasVideoTrack() ?? true;
        AudioOnlyPanel.Visibility = hasVideo ? Visibility.Collapsed : Visibility.Visible;
    });

    /// <summary>
    /// Pushes the control's current volume and playback rate onto a freshly created player. Spec §4.3.
    /// </summary>
    private void ApplyTransportSettingsToPlayer()
    {
        var player = _session?.Player;
        if (player == null) return;

        player.Volume = (int)Math.Clamp(VolumeSlider.Value, 0, 100);
        ApplyRate();
    }

    /// <summary>
    /// Pushes the selected playback rate onto libVLC, guarding the three cases that made speed
    /// changes glitch: re-applying a rate that is already active resets the input clock for nothing
    /// (this runs on every Playing event, so every un-pause did it), a rate set while paused
    /// reprograms the clock without producing a new picture and leaves the vout on a stale frame,
    /// and a rejected SetRate used to leave the ComboBox advertising a speed that was never applied.
    /// Spec §4.3, §4.12.
    /// </summary>
    private void ApplyRate()
    {
        var player = _session?.Player;
        if (player == null) return;
        if (Math.Abs(player.Rate - _desiredRate) < 0.001f) return;

        // libvlc_media_player_set_rate returns -1 on rejection, 0 on acceptance.
        if (player.SetRate(_desiredRate) != 0)
        {
            Serilog.Log.Warning("libVLC rejected playback rate {Rate} for {Path}", _desiredRate, _currentPath);
            SyncSpeedComboToPlayer();
            return;
        }

        // Paused: nudge the clock so the vout presents one frame at the new rate rather than holding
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
        var player = _session?.Player;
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

    /// <summary>Updates transport UI when playback pauses. Spec §4.3.</summary>
    private void Session_Paused(object? sender, EventArgs e) => RunOnUi(() =>
    {
        PlayPauseIcon.Glyph = "\uE102";
        ShowChrome();
    });

    /// <summary>Updates transport UI when playback stops. Spec §4.3.</summary>
    private void Session_Stopped(object? sender, EventArgs e) => RunOnUi(() =>
    {
        PlayPauseIcon.Glyph = "\uE102";
        ShowChrome();
    });

    /// <summary>Parks the transport at the end of the file. Spec §4.3.</summary>
    private void Session_EndReached(object? sender, EventArgs e) => RunOnUi(() =>
    {
        PlayPauseIcon.Glyph = "\uE102";
        ScrubSlider.Value = ScrubSlider.Maximum;
        ShowChrome();
    });

    /// <summary>Shows the unplayable-file state instead of a silent black frame. Spec §4.3, §4.12.</summary>
    private void Session_Failed(object? sender, string message) => RunOnUi(() => ShowError(message));

    /// <summary>
    /// Marshals a libVLC callback onto the UI thread, dropping it if the control has gone away. Spec §4.3, §6.
    /// </summary>
    private void RunOnUi(Action action)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_session == null) return;
            action();
        });
    }

    /// <summary>
    /// Presents an error state with retry, and stops position polling. Spec §4.3, §4.12.
    /// </summary>
    private void ShowError(string message)
    {
        _positionTimer.Stop();
        LoadingPanel.Visibility = Visibility.Collapsed;
        AudioOnlyPanel.Visibility = Visibility.Collapsed;
        ErrorText.Text = string.IsNullOrWhiteSpace(message) ? "This file could not be played." : message;
        ErrorPanel.Visibility = Visibility.Visible;
        ShowChrome();
    }

    // ---- Transport ----

    /// <summary>
    /// Polls libVLC for position and length, which it does not push as properties. Spec §4.3.
    /// </summary>
    private void PositionTimer_Tick(object? sender, object e)
    {
        var player = _session?.Player;
        if (player == null || _isUserDraggingSlider) return;

        // Hold off until libVLC's clock catches up with the last seek, or the thumb rubber-bands
        // back to the position the user just left. Spec §4.3.
        if (DateTime.UtcNow < _suppressPollUntilUtc) return;

        long totalMs = player.Length;
        if (totalMs <= 0) return;

        long currentMs = player.Time;

        _isProgrammaticSliderUpdate = true;
        try
        {
            ScrubSlider.Value = Math.Clamp((double)currentMs / totalMs * ScrubSlider.Maximum, 0, ScrubSlider.Maximum);
        }
        finally
        {
            _isProgrammaticSliderUpdate = false;
        }

        CurrentTimeText.Text = FormatTime(currentMs);
        TotalTimeText.Text = FormatTime(totalMs);
    }

    /// <summary>
    /// Formats a millisecond duration, widening to hours only when the file needs it. Spec §4.3.
    /// </summary>
    private static string FormatTime(long milliseconds)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"mm\:ss");
    }

    /// <summary>Toggles play/pause. Spec §4.3.</summary>
    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePlayPause();
        ReclaimFocus();
    }

    /// <summary>
    /// Plays or pauses the current media. Spec §4.3.
    /// </summary>
    private void TogglePlayPause()
    {
        var player = _session?.Player;
        if (player == null) return;

        if (player.IsPlaying)
        {
            player.Pause();
        }
        else
        {
            player.Play();
        }
    }

    /// <summary>Stops playback and rewinds the transport. Spec §4.3.</summary>
    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        // Through the session rather than the player directly: libVLC's Stop blocks until the
        // decoder threads join, which on the UI thread showed up as the window hanging on the Stop
        // button. Spec §4.3, §6.
        _session?.Stop();
        ScrubSlider.Value = 0;
        CurrentTimeText.Text = "00:00";
        ReclaimFocus();
    }

    /// <summary>Flags the start of a scrub drag so polling does not fight the thumb. Spec §4.3.</summary>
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
        ShowChrome();
        ReclaimFocus();
    }

    /// <summary>Commits the scrub position when the drag ends. Spec §4.3.</summary>
    private void ScrubSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isUserDraggingSlider) return;

        _isUserDraggingSlider = false;
        SeekToSliderPosition();
    }

    /// <summary>Seeks while the thumb is dragged, clicked or nudged with the keyboard. Spec §4.3.</summary>
    private void ScrubSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // The position timer's writeback arrives here too; only user-driven changes may seek.
        if (_isProgrammaticSliderUpdate) return;

        var player = _session?.Player;
        if (player == null || player.Length <= 0) return;

        SeekToSliderPosition();
        CurrentTimeText.Text = FormatTime((long)(player.Length * (e.NewValue / ScrubSlider.Maximum)));
    }

    /// <summary>
    /// Applies the slider position to the player as a relative seek. Spec §4.3.
    /// </summary>
    private void SeekToSliderPosition()
    {
        var player = _session?.Player;
        if (player == null || player.Length <= 0) return;

        player.Position = (float)Math.Clamp(ScrubSlider.Value / ScrubSlider.Maximum, 0d, 1d);
        _suppressPollUntilUtc = DateTime.UtcNow + PostSeekPollSuppression;
    }

    /// <summary>
    /// Seeks by a relative number of seconds for keyboard navigation. Spec §4.3.
    /// </summary>
    private void SeekRelative(int seconds)
    {
        var player = _session?.Player;
        if (player == null || player.Length <= 0) return;

        long target = Math.Clamp(player.Time + (seconds * 1000L), 0, player.Length);
        player.Time = target;
        _suppressPollUntilUtc = DateTime.UtcNow + PostSeekPollSuppression;

        // This call is already the seek; letting the slider write re-enter ValueChanged would seek a
        // second time, to a position rounded through the slider's step. Spec §4.3.
        _isProgrammaticSliderUpdate = true;
        try
        {
            ScrubSlider.Value = (double)target / player.Length * ScrubSlider.Maximum;
        }
        finally
        {
            _isProgrammaticSliderUpdate = false;
        }

        CurrentTimeText.Text = FormatTime(target);
    }

    private void VolumeSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (VolumeSlider.ActualWidth > 0)
        {
            double posX = e.GetCurrentPoint(VolumeSlider).Position.X;
            double ratio = Math.Clamp(posX / VolumeSlider.ActualWidth, 0.0, 1.0);
            VolumeSlider.Value = ratio * VolumeSlider.Maximum;
        }
        ReclaimFocus();
    }

    /// <summary>Applies the volume slider to the player. Spec §4.3.</summary>
    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        int volume = (int)Math.Clamp(e.NewValue, 0, 100);
        var player = _session?.Player;
        if (player != null)
        {
            player.Volume = volume;
        }

        UpdateVolumeIcon(volume);
    }

    /// <summary>Toggles mute, restoring the previous level. Spec §4.3.</summary>
    private void MuteButton_Click(object sender, RoutedEventArgs e) => ToggleMute();

    /// <summary>
    /// Mutes or restores audio. Spec §4.3.
    /// </summary>
    private void ToggleMute()
    {
        if (VolumeSlider.Value > 0)
        {
            _volumeBeforeMute = VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else
        {
            VolumeSlider.Value = _volumeBeforeMute > 0 ? _volumeBeforeMute : 50;
        }
    }

    /// <summary>
    /// Picks the speaker glyph matching the current level. Spec §4.3.
    /// </summary>
    private void UpdateVolumeIcon(int volume)
    {
        VolumeIcon.Glyph = volume == 0 ? "\uE74F" : volume < 50 ? "\uE993" : "\uE767";
    }

    /// <summary>Applies the selected playback rate. Spec §4.3.</summary>
    private void SpeedComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedComboBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            float.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float rate))
        {
            // Recorded even with no player yet, so a rate chosen before libVLC finishes opening is
            // applied on the first Playing event instead of being dropped. Spec §4.3.
            _desiredRate = rate;
            ApplyRate();
            ReclaimFocus();
        }
    }

    /// <summary>Asks the host to enter or leave fullscreen. Spec §4.3.</summary>
    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>Toggles fullscreen presentation on or off.</summary>
    public void ToggleFullscreen() => RequestFullscreen(!_isFullscreen);

    /// <summary>
    /// Raises the fullscreen request; the host owns the presenter and the surrounding chrome. Spec §4.3.
    /// </summary>
    public void RequestFullscreen(bool fullscreen)
    {
        FullscreenRequested?.Invoke(this, fullscreen);
    }

    /// <summary>Detaches playback into the separate window. Spec §4.3.</summary>
    private void PopOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentPath)) return;
        long currentMs = _session?.Player?.Time ?? 0;
        PopOutRequested?.Invoke(this, new PopOutRequestedEventArgs { Path = _currentPath, PositionMs = currentMs });
    }

    /// <summary>Closes the inline player. Spec §4.3.</summary>
    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Re-opens the current file after a failure. Spec §4.3, §4.12.</summary>
    private void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_currentPath))
        {
            Open(_currentPath);
        }
    }

    // ---- Chrome auto-hide ----

    /// <summary>Brings the chrome back on pointer movement. Spec §4.3.</summary>
    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e) => ShowChrome();

    /// <summary>Double-tapping the picture toggles fullscreen, as in a normal player. Spec §4.3.</summary>
    private void RootGrid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        RequestFullscreen(!_isFullscreen);
        e.Handled = true;
    }

    /// <summary>Single-tapping the video picture toggles Play/Pause and reclaims keyboard focus. Spec §4.3.</summary>
    private void PlayerHost_Tapped(object sender, TappedRoutedEventArgs e)
    {
        TogglePlayPause();
        ReclaimFocus();
        ShowChrome();
    }

    /// <summary>Brings focus to player on pointer interaction. Spec §4.3.</summary>
    private void ShowChrome()
    {
        _chromeTimer.Stop();
        _chromeTimer.Start();
    }

    /// <summary>Idle timer tick handler. Spec §4.3.</summary>
    private void ChromeTimer_Tick(object? sender, object e)
    {
        _chromeTimer.Stop();
    }

    // ---- Responsive layout ----

    /// <summary>
    /// Drops secondary controls as the pane narrows so the transport row never clips. Spec §4.3.
    /// </summary>
    private void InlinePlayerControl_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;

        SpeedPanel.Visibility = width >= CompactWidthThreshold ? Visibility.Visible : Visibility.Collapsed;
        VolumeSlider.Visibility = width >= CompactWidthThreshold ? Visibility.Visible : Visibility.Collapsed;

        bool ultraCompact = width < UltraCompactWidthThreshold;
        CurrentTimeText.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;
        TotalTimeText.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;
        PopOutButton.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;

        // Entering fullscreen resizes the pane, and collapsing whichever control had focus drops
        // focus to null - which is one of the ways shortcuts died on the way into fullscreen.
        ReclaimFocusIfLostToHiddenChrome();
    }

    // ---- Keyboard ----

    /// <summary>
    /// Handles the transport keyboard shortcuts while the player has focus. Spec §4.2, §4.3.
    /// </summary>
    private void InlinePlayerControl_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Attached handledEventsToo, so this also sees keys the focused Button, Slider or ComboBox
        // has already acted on. Acting again would double-apply them. Spec §4.2, §4.3.
        if (PlayerShortcutInput.ShouldDeferToFocusedControl(e.Key, FocusManager.GetFocusedElement(XamlRoot))) return;

        switch (e.Key)
        {
            case VirtualKey.Space:
            case VirtualKey.K:
                TogglePlayPause();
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
                ToggleMute();
                break;
            case VirtualKey.F:
            case VirtualKey.F11:
                RequestFullscreen(!_isFullscreen);
                break;
            case VirtualKey.Escape:
                // Escape steps out of fullscreen first, then closes — the same order a user expects
                // from any player, so one key never skips a level of nesting. Spec §4.3.
                if (_isFullscreen)
                {
                    RequestFullscreen(false);
                }
                else
                {
                    CloseRequested?.Invoke(this, EventArgs.Empty);
                }
                break;
            default:
                return;
        }

        ShowChrome();
        e.Handled = true;
    }
}
