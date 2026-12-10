using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;

namespace VideoSorter.Core.Commands;

public enum SmartSortCriterion
{
    Resolution,
    DurationBucket,
    FileDate,
    FileDateMonth,
    FileDateWeek,
    FileSize
}

// Implements spec §4.4 & §4.5: Smart-Sort Command - Bulk metadata-driven sort into computed subfolders with single-batch undo and conflict resolution
public class SmartSortCommand : IFileCommand
{
    private readonly IOperationLogRepository _logRepo;
    private readonly IVideoRepository? _videoRepo;
    private readonly List<(Video Video, string SourcePath)>? _items;
    private readonly List<(string SourcePath, string DestPath, long? VideoId)>? _mappings;
    private readonly string _targetRoot;
    private readonly SmartSortCriterion _criterion;
    private readonly Action? _onBeforeFilesystemOp;
    private readonly Func<string, Task<ConflictResolution>>? _promptUserCallback;
    private readonly Action<string, string, string, long>? _onMigrateCache;

    // Destinations the user resolved as Overwrite. When this command resolves conflicts itself the
    // set is filled during execution; when it is handed pre-resolved mappings the caller supplies it.
    private readonly HashSet<string> _overwriteApproved;

    public long? LogId { get; private set; }
    public string OperationType => "smart_sort";

    public SmartSortCommand(
        IOperationLogRepository logRepo,
        IEnumerable<(Video Video, string SourcePath)> items,
        string targetRoot,
        SmartSortCriterion criterion,
        IVideoRepository? videoRepo = null,
        Action? onBeforeFilesystemOp = null,
        Func<string, Task<ConflictResolution>>? promptUserCallback = null,
        Action<string, string, string, long>? onMigrateCache = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _items = items?.ToList() ?? throw new ArgumentNullException(nameof(items));
        _targetRoot = targetRoot ?? throw new ArgumentNullException(nameof(targetRoot));
        _criterion = criterion;
        _videoRepo = videoRepo;
        _onBeforeFilesystemOp = onBeforeFilesystemOp;
        _promptUserCallback = promptUserCallback;
        _onMigrateCache = onMigrateCache;
        _overwriteApproved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_items.Count == 0)
        {
            throw new ArgumentException("SmartSort command requires at least one video item.", nameof(items));
        }
    }

    /// <param name="overwriteApprovedDestinations">
    /// Destinations the user explicitly resolved as Overwrite (spec §4.4). This overload receives
    /// mappings whose conflicts were resolved by the caller, so without the approvals it has no way
    /// to tell an authorised replacement from a collision that appeared afterwards - which matters
    /// most on redo, where the resolution happened against a filesystem that has since moved on.
    /// </param>
    public SmartSortCommand(
        IOperationLogRepository logRepo,
        IEnumerable<(string SourcePath, string DestPath, long? VideoId)> mappings,
        string targetRoot,
        IVideoRepository? videoRepo = null,
        Action? onBeforeFilesystemOp = null,
        Action<string, string, string, long>? onMigrateCache = null,
        IEnumerable<string>? overwriteApprovedDestinations = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _mappings = mappings?.ToList() ?? throw new ArgumentNullException(nameof(mappings));
        _targetRoot = targetRoot ?? throw new ArgumentNullException(nameof(targetRoot));
        _videoRepo = videoRepo;
        _onBeforeFilesystemOp = onBeforeFilesystemOp;
        _onMigrateCache = onMigrateCache;
        _overwriteApproved = MoveCommand.BuildApprovalSet(overwriteApprovedDestinations);

        if (_mappings.Count == 0)
        {
            throw new ArgumentException("SmartSort command requires at least one mapping.", nameof(mappings));
        }
    }

    // Implements spec §4.5: Smart-Sort - Computes subfolder destination based on criterion
    public static string ComputeSubfolderName(Video video, SmartSortCriterion criterion, string sourcePath)
    {
        return criterion switch
        {
            SmartSortCriterion.Resolution => (video.ResolutionWidth.HasValue && video.ResolutionHeight.HasValue)
                ? $"{video.ResolutionWidth}x{video.ResolutionHeight}"
                : "Unknown Resolution",

            SmartSortCriterion.DurationBucket => GetDurationBucketLabel(video.DurationSeconds),

            SmartSortCriterion.FileDate or SmartSortCriterion.FileDateMonth => GetFileDateLabel(video, sourcePath, byWeek: false),

            SmartSortCriterion.FileDateWeek => GetFileDateLabel(video, sourcePath, byWeek: true),

            SmartSortCriterion.FileSize => GetFileSizeLabel(video.SizeBytes),

            _ => "Sorted"
        };
    }

    private static string GetDurationBucketLabel(double? durationSeconds)
    {
        if (!durationSeconds.HasValue || durationSeconds.Value <= 0) return "Unknown Duration";
        double mins = durationSeconds.Value / 60.0;

        if (mins < 0.5) return "Under 30 sec";
        if (mins < 1) return "30 sec – 1 min";
        if (mins < 2) return "1–2 min";
        if (mins < 5) return "2–5 min";
        if (mins < 10) return "5–10 min";
        if (mins < 20) return "10–20 min";
        if (mins < 30) return "20–30 min";
        if (mins < 60) return "30 min – 1 hour";
        if (mins < 120) return "1–2 hours";
        if (mins < 180) return "2–3 hours";
        if (mins < 300) return "3–5 hours";
        if (mins < 600) return "5–10 hours";
        if (mins < 900) return "10–15 hours";
        if (mins < 1200) return "15–20 hours";
        return "20+ hours";
    }

    // Implements spec §9.3: Smart-Sort - Uses file modification date (labeled 'File date', month or week)
    private static string GetFileDateLabel(Video video, string sourcePath, bool byWeek = false)
    {
        DateTime dt = DateTime.MinValue;

        // RoundtripKind, so the stored ISO-8601 UTC string stays UTC. A bare TryParse converts it to
        // local time while the File.Exists fallback below reads LastWriteTimeUtc, so the same file
        // could land in a different month or ISO week depending on which branch ran - visible on any
        // file recorded within the machine's UTC offset of a boundary. Spec §4.5, §9.3.
        if (!string.IsNullOrEmpty(video.DateModified)
            && DateTime.TryParse(
                video.DateModified,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var dtMod))
        {
            dt = dtMod.Kind == DateTimeKind.Local ? dtMod.ToUniversalTime() : dtMod;
        }
        else if (File.Exists(sourcePath))
        {
            dt = new FileInfo(sourcePath).LastWriteTimeUtc;
        }

        if (dt != DateTime.MinValue)
        {
            if (byWeek)
            {
                int year = System.Globalization.ISOWeek.GetYear(dt);
                int week = System.Globalization.ISOWeek.GetWeekOfYear(dt);
                return $"{year}-W{week:D2}";
            }
            return dt.ToString("yyyy-MM");
        }

        return "Unknown Date";
    }

    private static string GetFileSizeLabel(long sizeBytes)
    {
        double mb = sizeBytes / (1024.0 * 1024.0);
        if (mb < 100) return "Under 100MB";
        if (mb < 1024) return "100MB–1GB";
        if (mb < 5120) return "1GB–5GB";
        return "5GB+";
    }

    // Implements spec §4.4: Sorting - Synchronous execute overload
    public CommandResult Execute()
    {
        return ExecuteAsync().GetAwaiter().GetResult();
    }

    // Implements spec §4.4 & §4.5: Smart-Sort - Pre-journals batch smart sort, performs moves, updates DB
    public async Task<CommandResult> ExecuteAsync(
        IProgress<TransferProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        List<(string SourcePath, string DestPath, long? VideoId)> resolvedMappings;

        if (_mappings != null)
        {
            resolvedMappings = _mappings;
        }
        else if (_items != null)
        {
            resolvedMappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
            var itemsBySubfolder = _items
                .GroupBy(item => Path.Combine(_targetRoot, ComputeSubfolderName(item.Video, _criterion, item.SourcePath)));

            foreach (var group in itemsBySubfolder)
            {
                string subfolderPath = group.Key;
                var subfolderItems = group.Select(i => (i.SourcePath, (long?)i.Video.Id)).ToList();
                var plan = await ConflictResolver.ResolvePlanAsync(subfolderItems, subfolderPath, _promptUserCallback).ConfigureAwait(false);
                resolvedMappings.AddRange(plan.Mappings);

                // Carried forward so the move loop below can tell an authorised overwrite from a
                // destination that was free when conflicts were resolved and is not any more.
                foreach (var approved in plan.OverwriteApprovedDestinations)
                {
                    _overwriteApproved.Add(approved);
                }
            }
        }
        else
        {
            resolvedMappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
        }

        var validatedMappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
        foreach (var mapping in resolvedMappings)
        {
            var validDest = PathSafetyValidator.ValidateDestinationPath(mapping.DestPath, _targetRoot);
            validatedMappings.Add((mapping.SourcePath, validDest, mapping.VideoId));
        }

        if (validatedMappings.Count == 0)
        {
            return CommandResult.Success(0);
        }

        var record = new OperationLogRecord
        {
            Header = new OperationLogHeader
            {
                OperationType = OperationType,
                Timestamp = DateTime.UtcNow.ToString("o"),
                Status = "pending"
            },
            Entries = validatedMappings.Select(m => new OperationLogEntry
            {
                VideoId = m.VideoId,
                SourcePath = m.SourcePath,
                DestPath = m.DestPath
            }).ToList()
        };

        LogId = _logRepo.CreateLog(record);

        _onBeforeFilesystemOp?.Invoke();

        long overallTotalBytes = 0;
        foreach (var mapping in validatedMappings)
        {
            if (File.Exists(mapping.SourcePath))
            {
                overallTotalBytes += new FileInfo(mapping.SourcePath).Length;
            }
        }

        var report = new TransferProgressReport
        {
            TotalItemsCount = validatedMappings.Count,
            OverallTotalBytes = overallTotalBytes
        };

        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();
        bool wasCancelled = false;

        for (int i = 0; i < validatedMappings.Count; i++)
        {
            var mapping = validatedMappings[i];

            report.CurrentItemIndex = i + 1;
            report.CurrentFileName = Path.GetFileName(mapping.SourcePath);
            report.SourcePath = mapping.SourcePath;
            report.DestPath = mapping.DestPath;
            report.IsCrossVolume = PathSafetyValidator.IsCrossVolumeMove(mapping.SourcePath, mapping.DestPath);
            report.CurrentFileBytesTransferred = 0;
            report.CurrentFileTotalBytes = File.Exists(mapping.SourcePath) ? new FileInfo(mapping.SourcePath).Length : 0;
            progress?.Report(report);

            if (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                report.IsCancelled = true;
                progress?.Report(report);
                break;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                InFlightOperationTracker.TrackPath(mapping.SourcePath);
                InFlightOperationTracker.TrackPath(mapping.DestPath);

                if (!File.Exists(mapping.SourcePath))
                {
                    failed++;
                    errors.Add($"Source file not found: '{mapping.SourcePath}'");
                    continue;
                }

                var destDir = Path.GetDirectoryName(mapping.DestPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                // See MoveCommand: only a destination the user resolved as Overwrite may be replaced.
                // Smart-sort computes its own subfolders, so an unapproved collision here is usually
                // two source files that reduce to the same bucket and name - previously the second
                // one silently destroyed the first. Spec §4.4, §4.5.
                bool allowOverwrite = _overwriteApproved.Contains(mapping.DestPath);
                if (!allowOverwrite && File.Exists(mapping.DestPath))
                {
                    failed++;
                    errors.Add(
                        $"Skipped '{mapping.SourcePath}': a file already exists at '{mapping.DestPath}' "
                        + "and overwriting it was not authorised. Re-run and choose Overwrite or Auto-Rename.");
                    continue;
                }

                if (report.IsCrossVolume)
                {
                    await TransferQueueService.CopyFileSafelyAsync(
                        mapping.SourcePath,
                        mapping.DestPath,
                        progress,
                        report,
                        cancellationToken,
                        allowOverwrite).ConfigureAwait(false);

                    File.Delete(mapping.SourcePath);
                }
                else
                {
                    File.Move(mapping.SourcePath, mapping.DestPath, overwrite: allowOverwrite);

                    long fileLength = new FileInfo(mapping.DestPath).Length;
                    report.CurrentFileBytesTransferred = fileLength;
                    report.CurrentFileTotalBytes = fileLength;
                    report.OverallBytesTransferred += fileLength;
                    progress?.Report(report);
                }

                if (_videoRepo != null && mapping.VideoId.HasValue)
                {
                    var video = _videoRepo.GetById(mapping.VideoId.Value);
                    if (video != null)
                    {
                        string oldPath = video.Path;
                        string dateMod = video.DateModified;
                        long size = video.SizeBytes;

                        video.Path = mapping.DestPath;
                        video.Filename = Path.GetFileName(mapping.DestPath);
                        _videoRepo.Update(video);

                        _onMigrateCache?.Invoke(oldPath, mapping.DestPath, dateMod, size);
                    }
                }

                succeeded++;
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                report.IsCancelled = true;
                progress?.Report(report);
                break;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Failed smart sort move for '{mapping.SourcePath}': {ex.Message}");
            }
        }

        report.IsCompleted = !wasCancelled && failed == 0;
        progress?.Report(report);

        // See MoveCommand: an all-failures run is "failed", not a user abort.
        string finalStatus = wasCancelled || failed > 0
            ? (succeeded > 0 ? "partially_committed" : (wasCancelled ? "cancelled" : "failed"))
            : "committed";

        _logRepo.UpdateStatus(LogId.Value, finalStatus);

        if (wasCancelled)
        {
            return CommandResult.PartialSuccess(succeeded, failed + (validatedMappings.Count - succeeded - failed), errors);
        }

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }

    // Implements spec §4.4 & §4.5: Undo - Reverses smart sort moves in a single atomic undo step
    public CommandResult Undo()
    {
        if (!LogId.HasValue)
        {
            return CommandResult.Failure("Cannot undo command that has not been executed or logged.");
        }

        var logRecord = _logRepo.GetRecordById(LogId.Value);
        if (logRecord == null)
        {
            return CommandResult.Failure($"Operation log entry #{LogId.Value} not found.");
        }

        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        foreach (var entry in logRecord.Entries)
        {
            if (string.IsNullOrEmpty(entry.DestPath)) continue;

            try
            {
                // Journal-sourced path about to be removed from disk, so it gets the same containment
                // check a user-initiated delete would. Every DestPath was validated against the target
                // root when the sort executed. Spec §4.4, §4.6.
                PathSafetyValidator.ValidateDestinationPath(entry.DestPath, _targetRoot);

                InFlightOperationTracker.TrackPath(entry.SourcePath);
                InFlightOperationTracker.TrackPath(entry.DestPath);

                if (File.Exists(entry.DestPath))
                {
                    var sourceDir = Path.GetDirectoryName(entry.SourcePath);
                    if (!string.IsNullOrEmpty(sourceDir) && !Directory.Exists(sourceDir))
                    {
                        Directory.CreateDirectory(sourceDir);
                    }

                    if (PathSafetyValidator.IsCrossVolumeMove(entry.DestPath, entry.SourcePath))
                    {
                        File.Copy(entry.DestPath, entry.SourcePath, overwrite: false);
                        File.Delete(entry.DestPath);
                    }
                    else
                    {
                        File.Move(entry.DestPath, entry.SourcePath);
                    }

                    if (_videoRepo != null && entry.VideoId.HasValue)
                    {
                        var video = _videoRepo.GetById(entry.VideoId.Value);
                        if (video != null)
                        {
                            string oldDest = video.Path;
                            string dateMod = video.DateModified;
                            long size = video.SizeBytes;

                            video.Path = entry.SourcePath;
                            video.Filename = Path.GetFileName(entry.SourcePath);
                            _videoRepo.Update(video);

                            _onMigrateCache?.Invoke(oldDest, entry.SourcePath, dateMod, size);
                        }
                    }

                    succeeded++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Failed to undo smart sort move for '{entry.DestPath}': {ex.Message}");
            }
        }

        string undoStatus = failed == 0 ? "reverted" : "partially_reverted";
        _logRepo.UpdateStatus(LogId.Value, undoStatus);

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }
}
