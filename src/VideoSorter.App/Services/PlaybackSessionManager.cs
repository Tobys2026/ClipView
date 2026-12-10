using System;

namespace VideoSorter.App.Services;

/// <summary>
/// Enforces single active LibVLC engine constraint across inline and windowed playback. Spec §4.3.
/// </summary>
public static class PlaybackSessionManager
{
    private static readonly object SessionLock = new();
    private static Action? _activeCloseAction;
    private static PlaybackWindow? _activePlaybackWindow;

    /// <summary>
    /// Registers an active inline or window close callback, closing any previously active playback session first.
    /// </summary>
    public static void RegisterActiveSession(Action closeAction, PlaybackWindow? playbackWindow = null)
    {
        Action? previousCloseAction = null;
        PlaybackWindow? previousWindow = null;

        lock (SessionLock)
        {
            previousCloseAction = _activeCloseAction;
            previousWindow = _activePlaybackWindow;

            _activeCloseAction = closeAction;
            _activePlaybackWindow = playbackWindow;
        }

        if (previousWindow != null && previousWindow != playbackWindow)
        {
            try
            {
                previousWindow.Close();
            }
            catch { }
        }
        else if (previousCloseAction != null && previousCloseAction != closeAction)
        {
            try
            {
                previousCloseAction();
            }
            catch { }
        }
    }

    /// <summary>
    /// Closes any currently active playback session (inline player or playback window).
    /// </summary>
    public static void CloseActiveSession()
    {
        Action? closeAction = null;
        PlaybackWindow? window = null;

        lock (SessionLock)
        {
            closeAction = _activeCloseAction;
            window = _activePlaybackWindow;

            _activeCloseAction = null;
            _activePlaybackWindow = null;
        }

        if (window != null)
        {
            try
            {
                window.Close();
            }
            catch { }
        }
        else if (closeAction != null)
        {
            try
            {
                closeAction();
            }
            catch { }
        }
    }

    /// <summary>
    /// Unregisters a session when it closes cleanly.
    /// </summary>
    public static void UnregisterSession(Action closeAction)
    {
        lock (SessionLock)
        {
            if (_activeCloseAction == closeAction)
            {
                _activeCloseAction = null;
            }
        }
    }

    /// <summary>
    /// Unregisters a window session when closed.
    /// </summary>
    public static void UnregisterWindow(PlaybackWindow window)
    {
        lock (SessionLock)
        {
            if (_activePlaybackWindow == window)
            {
                _activePlaybackWindow = null;
            }
        }
    }
}
