using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace VideoSorter.Media;

// Implements spec §2 & §7: FFmpeg Native Library Initialization
public static class FFmpegInitializer
{
    private static bool _isInitialized;
    private static readonly object _lock = new();

    // Implements spec §7: Dynamically registers native FFmpeg library directory for in-process FFmpeg.AutoGen
    public static void Initialize()
    {
        if (_isInitialized) return;

        lock (_lock)
        {
            if (_isInitialized) return;

            string baseDir = AppContext.BaseDirectory;

            // The RID folder is derived from the running process rather than hardcoded to win-x64.
            // The app itself ships x64-only, but the test host and any future ARM64 build resolve
            // their natives from a differently named folder, and a literal "win-x64" silently fell
            // through to baseDir there instead of failing loudly.
            string rid = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "win-x64",
                Architecture.X86 => "win-x86",
                Architecture.Arm64 => "win-arm64",
                _ => "win-x64",
            };
            string runtimesDir = Path.Combine(baseDir, "runtimes", rid, "native");

            // Probe for any avcodec-*.dll instead of a pinned major version. The previous check
            // looked for avcodec-61.dll / avcodec-60.dll, but FFmpeg.AutoGen 8.1 with FFmpeg.LGPL
            // ships avcodec-63.dll, so neither branch ever matched and RootPath always fell through
            // to baseDir. In the app that is where the natives land, so it worked by accident; under
            // the test host they sit in runtimes\win-x64\native and were never found, which is why
            // every probed fixture came back "corrupt".
            ffmpeg.RootPath = ContainsFFmpegNatives(runtimesDir) ? runtimesDir : baseDir;

            _isInitialized = true;
        }
    }

    // Implements spec §7: Reports whether a directory holds the FFmpeg native libraries, without
    // assuming a particular FFmpeg major version in the file name.
    private static bool ContainsFFmpegNatives(string directory)
    {
        return Directory.Exists(directory)
            && Directory.EnumerateFiles(directory, "avcodec-*.dll").Any();
    }
}
