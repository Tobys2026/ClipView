using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace VideoSorter.App;

/// <summary>
/// Main application window hosting root frame and system theme integration. Spec §2, §4.2.
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>
    /// Initializes main window and sets root frame theme to ElementTheme.Default for automatic system light/dark theme matching. Spec §4.2.
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        string iconPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (!System.IO.File.Exists(iconPath))
        {
            iconPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "AppIcon.ico");
        }
        if (System.IO.File.Exists(iconPath))
        {
            try
            {
                AppWindow.SetIcon(iconPath);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Failed to set AppWindow icon.");
            }
        }

        AppWindow.Changed += (s, args) =>
        {
            if (args.DidPresenterChange)
            {
                bool isFullScreen = AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen;
                SetTitleBarVisible(!isFullScreen);
            }
        };

        if (Content is FrameworkElement rootElement)
        {
            rootElement.RequestedTheme = ElementTheme.Default;
        }

        RootFrame.RequestedTheme = ElementTheme.Default;
        RootFrame.Navigate(typeof(MainPage));
    }

    /// <summary>Gets the current MainPage instance hosted in RootFrame.</summary>
    public MainPage? MainPage => RootFrame.Content as MainPage;

    private void OnF11AcceleratorInvoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
        if (focused is TextBox or AutoSuggestBox or RichEditBox or PasswordBox) return;

        args.Handled = true;
        if (MainPage?.IsInlinePlayerOpen == true && MainPage.IsInlinePlayerVisible)
        {
            MainPage.ToggleInlinePlayerFullscreen();
        }
        else
        {
            ToggleFullScreen();
        }
    }

    private void OnEscapeAcceleratorInvoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (MainPage?.IsInlinePlayerFullscreen == true)
        {
            MainPage.ToggleInlinePlayerFullscreen();
            args.Handled = true;
            return;
        }

        if (AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
        {
            ToggleFullScreen();
            args.Handled = true;
        }
    }

    /// <summary>
    /// Toggles the application window between FullScreen and Overlapped presenter modes.
    /// </summary>
    public void ToggleFullScreen()
    {
        if (AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
        {
            AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
            SetTitleBarVisible(true);
        }
        else
        {
            SetTitleBarVisible(false);
            AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
        }
    }

    /// <summary>
    /// Shows or hides the custom title bar strip when the app or inline player goes fullscreen. Because
    /// ExtendsContentIntoTitleBar is on, this 32px band is the system drag region and sits above the
    /// page content - so in fullscreen it covered the top of the content and swallowed pointer input
    /// there. Spec §4.3.
    /// </summary>
    /// <param name="visible">False while presenting fullscreen.</param>
    public void SetTitleBarVisible(bool visible)
    {
        AppTitleBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        // The drag region has to be surrendered too, not just hidden: a collapsed element still
        // leaves its registered drag rectangle claiming those pixels.
        SetTitleBar(visible ? AppTitleBar : null);
    }
}
