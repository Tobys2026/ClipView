using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.System;

namespace VideoSorter.App.Services;

/// <summary>
/// Shared arbitration between the player transport shortcuts and whichever control currently holds
/// focus. Both playback surfaces attach their KeyDown handler with handledEventsToo, because the
/// focused Button/Slider/ComboBox marks keys handled in a class handler that runs first - without
/// handledEventsToo the shortcuts never fire at all. The cost of that is seeing keys the focused
/// control has already acted on, which this resolves. Spec §4.2, §4.3.
/// </summary>
public static class PlayerShortcutInput
{
    /// <summary>
    /// True when the focused element has already consumed this key and the transport shortcut must
    /// stand down, so one keypress never applies twice. Spec §4.2, §4.3.
    /// </summary>
    /// <param name="key">The key reported by the KeyDown event.</param>
    /// <param name="focused">The element returned by FocusManager, or null when focus is unset.</param>
    public static bool ShouldDeferToFocusedControl(VirtualKey key, object? focused)
    {
        // Typing always wins over transport shortcuts; otherwise a filename containing "k" would
        // pause the video mid-rename. Spec §4.2.
        if (focused is TextBox or AutoSuggestBox or RichEditBox or PasswordBox) return true;

        // Sliders and pickers handle the navigation keys natively. Note this deliberately still lets
        // the scrub slider's own arrow-key nudge through to its ValueChanged, which now seeks - so
        // arrow keys on a focused scrub bar remain useful, they just are not double-applied.
        if (focused is RangeBase or Selector)
        {
            return key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
                or VirtualKey.Space or VirtualKey.Enter or VirtualKey.Home or VirtualKey.End
                or VirtualKey.PageUp or VirtualKey.PageDown;
        }

        // Buttons activate on Enter. Allow Space to be handled as the global play/pause shortcut
        // even when focus sits on a transport button. Spec §4.3.
        if (focused is ButtonBase) return key is VirtualKey.Enter;

        return false;
    }
}
