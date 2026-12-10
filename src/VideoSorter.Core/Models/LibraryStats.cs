using System;
using System.Collections.Generic;

namespace VideoSorter.Core.Models;

// Implements spec §4.9: Library Stats - Aggregate statistics data models
public class ResolutionStat
{
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int VideoCount { get; set; }
    public long TotalSizeBytes { get; set; }

    public string ResolutionLabel
    {
        get
        {
            if (!Width.HasValue || !Height.HasValue || Width.Value == 0 || Height.Value == 0)
                return "Unknown / Unprobed";

            int w = Width.Value;
            int h = Height.Value;

            if (w >= 3840 || h >= 2160)
                return $"4K ({w}x{h})";
            if (h >= 1080 || w >= 1920)
                return $"1080p ({w}x{h})";
            if (h >= 720 || w >= 1280)
                return $"720p ({w}x{h})";
            if (h >= 480)
                return $"480p ({w}x{h})";

            return $"{w}x{h}";
        }
    }

    public string FormattedSize => LibraryStats.FormatSizeBytes(TotalSizeBytes);
}

// Implements spec §4.9: Library Stats - Codec breakdown statistic
public class CodecStat
{
    public string? Codec { get; set; }
    public int VideoCount { get; set; }
    public long TotalSizeBytes { get; set; }

    public string CodecLabel => string.IsNullOrWhiteSpace(Codec) ? "Unknown / Unprobed" : Codec.ToUpperInvariant();
    public string FormattedSize => LibraryStats.FormatSizeBytes(TotalSizeBytes);
}

// Implements spec §4.9: Library Stats - Aggregate library statistics container
public class LibraryStats
{
    public int TotalVideoCount { get; set; }
    public long TotalSizeBytes { get; set; }
    public List<ResolutionStat> ResolutionBreakdown { get; set; } = new();
    public List<CodecStat> CodecBreakdown { get; set; } = new();

    public string FormattedTotalSize => FormatSizeBytes(TotalSizeBytes);

    public static string FormatSizeBytes(long bytes)
    {
        const double KB = 1024;
        const double MB = KB * 1024;
        const double GB = MB * 1024;
        const double TB = GB * 1024;

        if (bytes >= TB)
            return $"{bytes / TB:F2} TB";
        if (bytes >= GB)
            return $"{bytes / GB:F2} GB";
        if (bytes >= MB)
            return $"{bytes / MB:F1} MB";
        if (bytes >= KB)
            return $"{bytes / KB:F0} KB";
        return $"{bytes} B";
    }
}
