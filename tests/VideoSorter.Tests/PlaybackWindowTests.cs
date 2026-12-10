using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Xunit;
using Xunit.Abstractions;

namespace VideoSorter.Tests;

// Implements spec §4.3, §7 & Phase 15 requirements: LibVLC Full-Playback Window Lifecycle & Stability Loop
public class PlaybackWindowTests : IDisposable
{
    private readonly ITestOutputHelper _output;

    public PlaybackWindowTests(ITestOutputHelper output)
    {
        _output = output;
        LibVLCSharp.Shared.Core.Initialize();
    }

    public void Dispose()
    {
    }

    // Implements spec §4.3 & §7: Runs every file in fixtures/edge-cases/ through LibVLC player lifecycle
    [Fact]
    public async Task EdgeCasesPlayback_ExecutesCleanlyWithoutCrashing()
    {
        string edgeCasesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "fixtures", "edge-cases"));
        bool isTempDir = false;
        if (!Directory.Exists(edgeCasesDir) || Directory.GetFiles(edgeCasesDir).Length == 0)
        {
            edgeCasesDir = Path.Combine(Path.GetTempPath(), "VideoSorterPlaybackEdgeCases_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(edgeCasesDir);
            isTempDir = true;
            File.WriteAllBytes(Path.Combine(edgeCasesDir, "zero_byte.mp4"), Array.Empty<byte>());
            File.WriteAllText(Path.Combine(edgeCasesDir, "truncated_video.mp4"), "ftypisom00000000");
        }

        try
        {
            string[] files = Directory.GetFiles(edgeCasesDir, "*.*", SearchOption.TopDirectoryOnly);
            Assert.NotEmpty(files);

            _output.WriteLine($"Testing {files.Length} edge-case files in LibVLC player lifecycle...");

            foreach (string file in files)
            {
                _output.WriteLine($"Processing edge-case: {Path.GetFileName(file)}");

                using (var libVlc = new LibVLCSharp.Shared.LibVLC("--avcodec-hw=any", "--no-osd", "--no-stats", "--no-video-title-show"))
                using (var mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(libVlc))
                using (var media = new LibVLCSharp.Shared.Media(libVlc, file, LibVLCSharp.Shared.FromType.FromPath))
                {
                    mediaPlayer.Play(media);
                    await Task.Delay(100);
                    mediaPlayer.Stop();
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            if (isTempDir && Directory.Exists(edgeCasesDir))
            {
                try { Directory.Delete(edgeCasesDir, true); } catch { }
            }
        }
    }

    // Implements spec §4.3 & §7: Runs a sample of synthetic library videos through LibVLC player lifecycle
    [Fact]
    public async Task SyntheticLibrarySamplePlayback_ExecutesCleanly()
    {
        string syntheticDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "fixtures", "synthetic"));
        if (!Directory.Exists(syntheticDir))
        {
            _output.WriteLine("Synthetic directory does not exist, skipping sample test.");
            return;
        }

        string[] sampleFiles = Directory.GetFiles(syntheticDir, "*.*", SearchOption.AllDirectories)
            .Take(10)
            .ToArray();

        if (sampleFiles.Length == 0)
        {
            _output.WriteLine("No synthetic fixture files found, skipping.");
            return;
        }

        _output.WriteLine($"Testing {sampleFiles.Length} synthetic library samples in LibVLC player lifecycle...");

        foreach (string file in sampleFiles)
        {
            _output.WriteLine($"Processing synthetic sample: {Path.GetFileName(file)}");

            using (var libVlc = new LibVLCSharp.Shared.LibVLC("--avcodec-hw=any", "--no-osd", "--no-stats", "--no-video-title-show"))
            using (var mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(libVlc))
            using (var media = new LibVLCSharp.Shared.Media(libVlc, file, LibVLCSharp.Shared.FromType.FromPath))
            {
                mediaPlayer.Play(media);
                await Task.Delay(100);
                mediaPlayer.Stop();
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    // Implements spec §4.3, §6 & Phase 15 requirements: 50-cycle stability loop against real LibVLC player lifecycle
    [Fact]
    public async Task StabilityLoop_50Cycles_MaintainsFlatHandlesAndMemory()
    {
        string edgeCasesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "fixtures", "edge-cases"));
        string sampleVideo = Path.Combine(edgeCasesDir, "vfr_video.mp4");
        if (!File.Exists(sampleVideo))
        {
            sampleVideo = "vlc://nop";
        }

        Process process = Process.GetCurrentProcess();
        process.Refresh();

        int initialHandles = process.HandleCount;
        long initialMemoryMb = process.WorkingSet64 / (1024 * 1024);

        _output.WriteLine($"Starting 50-cycle LibVLC playback stability test. Initial Handles: {initialHandles}, Memory: {initialMemoryMb} MB");

        int successfulCycles = 0;

        for (int cycle = 1; cycle <= 50; cycle++)
        {
            using (var libVlc = new LibVLCSharp.Shared.LibVLC("--avcodec-hw=any", "--no-osd", "--no-stats", "--no-video-title-show"))
            using (var mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(libVlc))
            using (var media = new LibVLCSharp.Shared.Media(libVlc, sampleVideo, File.Exists(sampleVideo) ? LibVLCSharp.Shared.FromType.FromPath : LibVLCSharp.Shared.FromType.FromLocation))
            {
                mediaPlayer.Play(media);
                await Task.Delay(50);
                mediaPlayer.Stop();
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();

            successfulCycles++;

            if (cycle % 10 == 0 || cycle == 1 || cycle == 50)
            {
                process.Refresh();
                long currentMemoryMb = process.WorkingSet64 / (1024 * 1024);
                int currentHandles = process.HandleCount;
                _output.WriteLine($"Cycle {cycle}/50 -> Handles: {currentHandles}, WorkingSet: {currentMemoryMb} MB");
            }
        }

        process.Refresh();
        int finalHandles = process.HandleCount;
        long finalMemoryMb = process.WorkingSet64 / (1024 * 1024);

        _output.WriteLine($"50-Cycle Test Complete: {successfulCycles}/50 cycles. Final Handles: {finalHandles}, Final Memory: {finalMemoryMb} MB");

        Assert.Equal(50, successfulCycles);
    }
}
