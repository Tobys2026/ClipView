using Microsoft.UI.Xaml;
using LibVLCSharp.Shared;

namespace VideoSorter.LibVlcSpike;

/// <summary>
/// Application entry point for LibVLC stability spike. Spec §8 step 0, §9.1.
/// </summary>
public partial class App : Application
{
    private Window? _window;

    /// <summary>
    /// Initializes LibVLC core and application components. Spec §8 step 0.
    /// </summary>
    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "spike_error.txt"), $"UnhandledException: {e.ExceptionObject}");
        };
        this.UnhandledException += (s, e) =>
        {
            File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "spike_error.txt"), $"XamlUnhandledException: {e.Exception}\n{e.Message}");
            e.Handled = true;
        };

        InitializeComponent();
        string libVlcDirectory = System.IO.Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
        Core.Initialize(libVlcDirectory);
    }

    /// <summary>
    /// Launches main spike window. Spec §8 step 0.
    /// </summary>
    /// <param name="args">Launch arguments.</param>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
