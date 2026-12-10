using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VideoSorter.App.ViewModels;
using VideoSorter.Core.Services;

namespace VideoSorter.App.Controls;

/// <summary>
/// Read-only properties view for a single video: what the library already indexed, plus container
/// details read on demand. Spec §4.2.
/// </summary>
/// <remarks>
/// Bitrate, frame rate, container and embedded capture date are not stored in the Videos table. They
/// are read live through <see cref="IExtendedMediaProbe"/> when the dialog opens, which avoids a
/// schema migration and a full re-probe of an existing library to backfill rows that only ever get
/// read one at a time.
/// </remarks>
public sealed partial class VideoInfoControl : UserControl
{
    private CancellationTokenSource? _probeCts;

    /// <summary>Initializes the properties view. Spec §4.2.</summary>
    public VideoInfoControl()
    {
        InitializeComponent();
        Unloaded += (_, _) => CancelProbe();
    }

    /// <summary>
    /// Fills the view from the display model, then kicks off the on-demand metadata read. Spec §4.2.
    /// </summary>
    /// <param name="video">The single selected video whose properties are shown.</param>
    /// <param name="extendedProbe">Probe used to read container metadata, or null when unavailable.</param>
    public void Populate(VideoDisplayModel video, IExtendedMediaProbe? extendedProbe)
    {
        if (video == null) return;

        // Held so the async extended read can rebuild the video grid against the same model.
        DataContext = video;

        FilenameText.Text = video.Filename;
        PreviewImage.Source = video.CurrentImageSource;

        HeadlineText.Text = string.Join("  ·  ", new[]
        {
            video.FormattedResolution,
            video.FormattedDuration,
            video.FormattedSize,
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        PopulateFileSection(video);
        PopulateVideoSection(video);
        PopulateTags(video);

        if (extendedProbe == null)
        {
            SetProbeStatus("Extended media details are unavailable.", busy: false);
            return;
        }

        _ = LoadExtendedInfoAsync(video.Path, extendedProbe);
    }

    /// <summary>
    /// Stops an in-flight metadata read. Spec §4.2, §6.
    /// </summary>
    public void CancelProbe()
    {
        try
        {
            _probeCts?.Cancel();
            _probeCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down by a previous close; nothing to cancel.
        }

        _probeCts = null;
    }

    private void PopulateFileSection(VideoDisplayModel video)
    {
        var rows = new List<(string Label, string Value)>
        {
            ("Name", video.Filename),
            ("Location", SafeDirectoryName(video.Path)),
            ("Full path", video.Path),
            ("Size", $"{video.FormattedSize} ({video.SizeBytes:N0} bytes)"),
            ("Date modified", video.FormattedDate),
            ("Date created", FormatIsoDate(video.Model?.DateCreated)),
            ("Status", DescribeStatus(video.Status)),
        };

        FillGrid(FileGrid, rows);
    }

    private void PopulateVideoSection(VideoDisplayModel video)
    {
        // Seeded with what the database already holds. LoadExtendedInfoAsync rebuilds this grid with
        // the probed fields appended once the read returns.
        FillGrid(VideoGrid, BuildVideoRows(video, extended: null));
    }

    private static List<(string Label, string Value)> BuildVideoRows(VideoDisplayModel video, ExtendedMediaInfo? extended)
    {
        var rows = new List<(string, string)>
        {
            ("Duration", video.FormattedDuration),
            ("Resolution", video.FormattedResolution),
            ("Video codec", string.IsNullOrWhiteSpace(video.Codec) ? "Unknown" : video.Codec),
        };

        if (extended != null)
        {
            rows.Add(("Frame rate", extended.FrameRate is > 0 ? $"{extended.FrameRate:0.##} fps" : "Unknown"));
            rows.Add(("Bitrate", FormatBitrate(extended.BitrateBitsPerSecond)));
            rows.Add(("Container", string.IsNullOrWhiteSpace(extended.ContainerFormat) ? "Unknown" : extended.ContainerFormat));
            rows.Add(("Pixel format", string.IsNullOrWhiteSpace(extended.PixelFormat) ? "Unknown" : extended.PixelFormat));
            rows.Add(("Date captured", FormatCaptureDate(extended.CreationTimeUtc)));
        }

        return rows;
    }

    private void PopulateTags(VideoDisplayModel video)
    {
        var names = video.Tags?
            .Select(t => t.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList();

        if (names == null || names.Count == 0)
        {
            TagsSection.Visibility = Visibility.Collapsed;
            return;
        }

        TagsText.Text = string.Join(", ", names);
        TagsSection.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Reads container metadata off the UI thread and folds it into the view. Spec §4.2, §6.
    /// </summary>
    private async Task LoadExtendedInfoAsync(string path, IExtendedMediaProbe probe)
    {
        CancelProbe();
        _probeCts = new CancellationTokenSource();
        var userToken = _probeCts.Token;

        // Linked in before the probe starts, not after. These used to be created further down and
        // never passed to anything: the probe was launched on userToken alone, so the three-second
        // timeout applied to nothing and an unreadable container left the panel spinning forever.
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(userToken, timeoutCts.Token);

        var immediateTask = probe.GetExtendedInfoAsync(path, linkedCts.Token);
        if (immediateTask.IsCompletedSuccessfully)
        {
            var cachedInfo = immediateTask.Result;
            if (string.IsNullOrEmpty(cachedInfo.ErrorMessage))
            {
                if (DataContextVideo != null)
                {
                    FillGrid(VideoGrid, BuildVideoRows(DataContextVideo, cachedInfo));
                }
                PopulateAudioSection(cachedInfo);
                ProbeStatusPanel.Visibility = Visibility.Collapsed;
                ProbeProgressRing.IsActive = false;
                return;
            }
        }

        SetProbeStatus("Reading media details…", busy: true);

        try
        {
            var extended = await immediateTask.ConfigureAwait(true);

            if (userToken.IsCancellationRequested) return;

            if (!string.IsNullOrEmpty(extended.ErrorMessage))
            {
                SetProbeStatus(extended.ErrorMessage, busy: false);
                return;
            }

            if (DataContextVideo != null)
            {
                FillGrid(VideoGrid, BuildVideoRows(DataContextVideo, extended));
            }

            PopulateAudioSection(extended);
            ProbeStatusPanel.Visibility = Visibility.Collapsed;
            ProbeProgressRing.IsActive = false;
        }
        catch (OperationCanceledException)
        {
            if (!userToken.IsCancellationRequested)
            {
                SetProbeStatus("Media details read timed out.", busy: false);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Extended media probe failed for {Path}", path);
            SetProbeStatus("Could not read extended media details.", busy: false);
        }
    }

    private void PopulateAudioSection(ExtendedMediaInfo extended)
    {
        if (string.IsNullOrWhiteSpace(extended.AudioCodec))
        {
            AudioSection.Visibility = Visibility.Collapsed;
            return;
        }

        FillGrid(AudioGrid, new List<(string, string)>
        {
            ("Codec", extended.AudioCodec!),
            ("Channels", extended.AudioChannels is > 0 ? DescribeChannels(extended.AudioChannels.Value) : "Unknown"),
            ("Sample rate", extended.AudioSampleRateHz is > 0 ? $"{extended.AudioSampleRateHz:N0} Hz" : "Unknown"),
        });

        AudioSection.Visibility = Visibility.Visible;
    }

    // Held so the extended read can rebuild the video grid with the same display model it started from.
    private VideoDisplayModel? DataContextVideo => DataContext as VideoDisplayModel;

    private void SetProbeStatus(string message, bool busy)
    {
        ProbeStatusPanel.Visibility = Visibility.Visible;
        ProbeProgressRing.IsActive = busy;
        ProbeProgressRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ProbeStatusText.Text = message;
    }

    /// <summary>
    /// Rebuilds a two-column label/value grid from scratch. Spec §4.2.
    /// </summary>
    private static void FillGrid(Grid grid, IReadOnlyList<(string Label, string Value)> rows)
    {
        grid.Children.Clear();
        grid.RowDefinitions.Clear();

        for (int i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var label = new TextBlock
            {
                Text = rows[i].Label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Top,
            };
            label.SetValue(Grid.RowProperty, i);
            label.SetValue(Grid.ColumnProperty, 0);
            label.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemControlForegroundBaseMediumBrush"];

            var value = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rows[i].Value) ? "—" : rows[i].Value,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
            value.SetValue(Grid.RowProperty, i);
            value.SetValue(Grid.ColumnProperty, 1);

            grid.Children.Add(label);
            grid.Children.Add(value);
        }
    }

    private static string SafeDirectoryName(string path)
    {
        try
        {
            return Path.GetDirectoryName(path) ?? path;
        }
        catch (ArgumentException)
        {
            // Path characters the runtime rejects; showing the raw string is more useful than failing.
            return path;
        }
    }

    private static string FormatBitrate(long? bitsPerSecond)
    {
        if (bitsPerSecond is not > 0) return "Unknown";

        double mbps = bitsPerSecond.Value / 1_000_000d;
        return mbps >= 1
            ? $"{mbps:0.##} Mbps ({bitsPerSecond.Value / 1000:N0} kbps)"
            : $"{bitsPerSecond.Value / 1000d:0.##} kbps";
    }

    private static string FormatCaptureDate(DateTime? utc)
    {
        // Absent for anything re-encoded or exported by a tool that strips container metadata, which
        // is common enough that "not recorded" needs saying rather than showing a blank.
        return utc.HasValue
            ? $"{utc.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss} (local)"
            : "Not recorded in this file";
    }

    private static string FormatIsoDate(string? isoDate)
    {
        if (string.IsNullOrWhiteSpace(isoDate)) return "Unknown";

        return DateTime.TryParse(isoDate, out var parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : isoDate;
    }

    private static string DescribeChannels(int channels) => channels switch
    {
        1 => "1 (mono)",
        2 => "2 (stereo)",
        6 => "6 (5.1)",
        8 => "8 (7.1)",
        _ => channels.ToString(),
    };

    private static string DescribeStatus(string? status) => status switch
    {
        VideoSorter.Core.Models.VideoStatus.Ok => "Indexed",
        VideoSorter.Core.Models.VideoStatus.PendingProbe => "Waiting to be probed",
        VideoSorter.Core.Models.VideoStatus.Corrupt => "Unreadable / corrupt",
        VideoSorter.Core.Models.VideoStatus.PermissionDenied => "Access denied",
        _ => string.IsNullOrWhiteSpace(status) ? "Unknown" : status,
    };
}
