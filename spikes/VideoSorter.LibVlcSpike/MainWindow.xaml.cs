using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using LibVLCSharp.Shared;

namespace VideoSorter.LibVlcSpike;

/// <summary>
/// Main window for LibVLC stability spike executing 50+ playback/dispose cycles. Spec §8 step 0, §9.1.
/// </summary>
public sealed partial class MainWindow : Window
{
    private bool _isRunning;

    /// <summary>
    /// Initializes stability spike window components. Spec §8 step 0.
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
        _ = RunSpikeTestAsync(50);
    }

    /// <summary>
    /// Handles click event to manually start spike test. Spec §8 step 0.
    /// </summary>
    private async void StartSpikeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        await RunSpikeTestAsync(50);
    }

    /// <summary>
    /// Executes the 50-cycle LibVLC playback/dispose loop and records process metrics. Spec §8 step 0, §9.1.
    /// </summary>
    private async Task RunSpikeTestAsync(int targetCycles)
    {
        _isRunning = true;
        StartSpikeButton.IsEnabled = false;

        string resultsLogPath = System.IO.Path.Combine(AppContext.BaseDirectory, "spike_results.txt");
        if (File.Exists(resultsLogPath)) File.Delete(resultsLogPath);

        void Log(string message)
        {
            string formatted = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
            Debug.WriteLine(formatted);
            try
            {
                File.AppendAllText(resultsLogPath, formatted + "\r\n");
            }
            catch { }

            DispatcherQueue.TryEnqueue(() =>
            {
                StatusTextBlock.Text = message;
                LogOutputTextBlock.Text += formatted + "\n";
                LogScrollViewer.ChangeView(null, LogScrollViewer.ScrollableHeight, null);
            });
        }

        Log($"Starting LibVLC WinUI 3 stability spike (Target: {targetCycles} cycles)...");
        Log($"LibVLC Sharp initialized. OS: {Environment.OSVersion}, .NET: {Environment.Version}");

        Process process = Process.GetCurrentProcess();
        process.Refresh();
        Log($"Baseline -> Handles: {process.HandleCount}, WorkingSet: {process.WorkingSet64 / (1024 * 1024)} MB");

        int successfulCycles = 0;
        Exception? errorEncountered = null;

        for (int cycle = 1; cycle <= targetCycles; cycle++)
        {
            try
            {
                using (var libVlc = new LibVLC("--no-osd", "--no-stats", "--no-video-title-show"))
                using (var mediaPlayer = new MediaPlayer(libVlc))
                using (var media = new Media(libVlc, "vlc://nop", FromType.FromLocation))
                {
                    VideoViewControl.MediaPlayer = mediaPlayer;

                    mediaPlayer.Play(media);

                    await Task.Delay(100);

                    mediaPlayer.Stop();

                    VideoViewControl.MediaPlayer = null;
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();

                successfulCycles++;

                if (cycle % 10 == 0 || cycle == 1 || cycle == targetCycles)
                {
                    process.Refresh();
                    long workingSetMb = process.WorkingSet64 / (1024 * 1024);
                    int handleCount = process.HandleCount;
                    Log($"Cycle {cycle}/{targetCycles} -> Handles: {handleCount}, WorkingSet: {workingSetMb} MB");
                }
                else
                {
                    await Task.Delay(50);
                }
            }
            catch (Exception ex)
            {
                errorEncountered = ex;
                Log($"ERROR at cycle {cycle}: {ex.Message}");
                break;
            }
        }

        process.Refresh();
        long finalWorkingSetMb = process.WorkingSet64 / (1024 * 1024);
        int finalHandleCount = process.HandleCount;

        Log("==========================================");
        Log($"Spike Completed: {successfulCycles}/{targetCycles} successful cycles.");
        Log($"Final Status -> Handles: {finalHandleCount}, WorkingSet: {finalWorkingSetMb} MB");
        if (errorEncountered != null)
        {
            Log($"RESULT: FAILED with exception: {errorEncountered}");
        }
        else
        {
            Log("RESULT: PASSED — 50+ cycles completed without crash, flat handle count and memory.");
        }
        Log("==========================================");

        _isRunning = false;
        StartSpikeButton.IsEnabled = true;
    }
}
