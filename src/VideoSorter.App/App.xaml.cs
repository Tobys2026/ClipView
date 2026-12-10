using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Serilog;

namespace VideoSorter.App;

/// <summary>
/// Main application class implementing entry point and lifecycle. Spec §2, §4.2.
/// </summary>
public partial class App : Application
{
    private Window? _window;
    public static Window? CurrentWindow => ((App)Current)._window;

    /// <summary>
    /// Initializes singleton application object and configures rolling file log under %LocalAppData%\VideoSorter\logs. Spec §2, §4.13.
    /// </summary>
    public App()
    {
        string logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoSorter", "logs");
        Directory.CreateDirectory(logFolder);
        string logPath = Path.Combine(logFolder, "log-.txt");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(logPath, rollingInterval: RollingInterval.Day, shared: true)
            .CreateLogger();

        Log.Information("VideoSorter application starting up.");
        LogEnvironment();
        RegisterCrashLogging();

        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "InitializeComponent failed in App constructor.");
            Log.CloseAndFlush();
            throw;
        }
    }

    /// <summary>
    /// Records the machine conditions that change how the app behaves, so a support log from any
    /// deployed machine explains itself without a round trip. Spec §4.13.
    /// </summary>
    private static void LogEnvironment()
    {
        var assemblyVersion = typeof(App).Assembly.GetName().Version;
        Log.Information(
            "Version {Version}, {ProcessArch} process on {OSArch} {OSVersion}.",
            assemblyVersion,
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture,
            System.Runtime.InteropServices.RuntimeInformation.OSArchitecture,
            Environment.OSVersion.VersionString);

        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            != System.Runtime.InteropServices.RuntimeInformation.OSArchitecture)
        {
            Log.Warning(
                "Running under architecture emulation. Video decoding will be noticeably slower "
                + "than on a native build.");
        }

        // The app manifest opts into long paths, but that only takes effect where the machine
        // policy agrees - and it is off by default on Windows 11. Without it, files nested past
        // 260 characters fail in the FFmpeg and libVLC native calls rather than in managed code,
        // which makes them look like corrupt files rather than a configuration problem.
        if (!AreLongPathsEnabled())
        {
            Log.Warning(
                "Win32 long paths are disabled (HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem"
                + "\\LongPathsEnabled). Files nested deeper than 260 characters may fail to probe or play.");
        }
    }

    /// <summary>
    /// Reports whether the machine-wide long-path policy is enabled. Spec §4.13.
    /// </summary>
    private static bool AreLongPathsEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\FileSystem");
            return Convert.ToInt32(key?.GetValue("LongPathsEnabled", 0) ?? 0) == 1;
        }
        catch
        {
            // Reading the policy is best effort; failing to read it is not itself a problem.
            return true;
        }
    }

    /// <summary>
    /// Records otherwise-silent fatal crashes to the rolling log before the process dies. Spec §4.13.
    /// </summary>
    private void RegisterCrashLogging()
    {
        // WinUI surfaces XAML/binding failures here. They are fail-fast on the native side, so the
        // log must be flushed synchronously — the process will not survive to flush on exit.
        UnhandledException += (_, e) =>
        {
            Log.Fatal(e.Exception, "Unhandled XAML exception: {Message}", e.Message);
            Log.CloseAndFlush();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception on background thread.");
            Log.CloseAndFlush();
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Unobserved task exception.");
            e.SetObserved();
        };
    }

    /// <summary>
    /// Invoked when the application is launched. Spec §4.2.
    /// </summary>
    /// <param name="args">Details about launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        try
        {
            Log.Information("OnLaunched starting...");
            Log.Information("Step 1: Creating MainWindow...");
            _window = new MainWindow();

            Log.Information("Step 2: Activating MainWindow...");
            _window.Activate();
            Log.Information("MainWindow activated successfully.");
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Exception in OnLaunched while creating/activating MainWindow.");
            Log.CloseAndFlush();
            throw;
        }
    }
}
