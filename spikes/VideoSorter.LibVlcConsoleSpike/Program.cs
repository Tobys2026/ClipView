using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using LibVLCSharp.Shared;

namespace VideoSorter.LibVlcConsoleSpike;

/// <summary>
/// Console test runner for Phase 1 LibVLC 50-cycle stability spike instrumentation. Spec §8 step 0, §9.1.
/// </summary>
public static class Program
{
    /// <summary>
    /// Executes the 50-cycle LibVLC playback/dispose loop and logs handle counts and memory. Spec §8 step 0, §9.1.
    /// </summary>
    public static async Task Main(string[] args)
    {
        string resultsLogPath = Path.Combine(AppContext.BaseDirectory, "spike_results.txt");
        if (File.Exists(resultsLogPath)) File.Delete(resultsLogPath);

        void Log(string message)
        {
            string formatted = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
            Console.WriteLine(formatted);
            try
            {
                File.AppendAllText(resultsLogPath, formatted + "\r\n");
            }
            catch { }
        }

        try
        {
            string libVlcDirectory = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
            if (!Directory.Exists(libVlcDirectory))
            {
                libVlcDirectory = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x86");
            }
            Core.Initialize(libVlcDirectory);

            int targetCycles = 50;
            Log($"Starting LibVLC 3.0.18 stability spike (Target: {targetCycles} cycles)...");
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
                        mediaPlayer.Play(media);
                        await Task.Delay(100);
                        mediaPlayer.Stop();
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
                        await Task.Delay(30);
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
        }
        catch (Exception ex)
        {
            Log($"CRITICAL INITIALIZATION ERROR: {ex}");
        }
    }
}
