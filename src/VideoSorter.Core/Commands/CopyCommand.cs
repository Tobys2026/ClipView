using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;

namespace VideoSorter.Core.Commands;

// Implements spec §4.4: Copy Command - Pre-journaled copy command with path safety, progress reporting, and cancellation support
public class CopyCommand : IFileCommand
{
    private readonly IOperationLogRepository _logRepo;
    private readonly IVideoRepository? _videoRepo;
    private readonly List<(string SourcePath, string DestPath, long? VideoId)> _mappings;
    private readonly string _targetFolder;
    private readonly Action? _onBeforeFilesystemOp;
    private readonly HashSet<string> _overwriteApproved;

    public long? LogId { get; private set; }
    public string OperationType => "copy";

    /// <param name="overwriteApprovedDestinations">
    /// Destinations the user explicitly resolved as Overwrite (spec §4.4). Any other occupied
    /// destination fails that one item rather than replacing a file nobody agreed to lose.
    /// </param>
    public CopyCommand(
        IOperationLogRepository logRepo,
        IEnumerable<(string SourcePath, string DestPath, long? VideoId)> mappings,
        string targetFolder,
        IVideoRepository? videoRepo = null,
        Action? onBeforeFilesystemOp = null,
        IEnumerable<string>? overwriteApprovedDestinations = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _mappings = mappings?.ToList() ?? throw new ArgumentNullException(nameof(mappings));
        _targetFolder = targetFolder ?? throw new ArgumentNullException(nameof(targetFolder));
        _videoRepo = videoRepo;
        _onBeforeFilesystemOp = onBeforeFilesystemOp;
        _overwriteApproved = MoveCommand.BuildApprovalSet(overwriteApprovedDestinations);

        if (_mappings.Count == 0)
        {
            throw new ArgumentException("Copy command requires at least one source->dest mapping.", nameof(mappings));
        }
    }

    // Implements spec §4.4: Sorting - Synchronous execute overload
    public CommandResult Execute()
    {
        return ExecuteAsync().GetAwaiter().GetResult();
    }

    // Implements spec §4.4: Transfer Queue - Executes copy with per-file progress reporting and cancellation support
    public async Task<CommandResult> ExecuteAsync(
        IProgress<TransferProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var validatedMappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
        foreach (var mapping in _mappings)
        {
            var validDest = PathSafetyValidator.ValidateDestinationPath(mapping.DestPath, _targetFolder);
            validatedMappings.Add((mapping.SourcePath, validDest, mapping.VideoId));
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

            if (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                report.IsCancelled = true;
                progress?.Report(report);
                break;
            }

            try
            {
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

                // See MoveCommand: an occupied destination is only replaced when the user resolved
                // this exact conflict as Overwrite. Spec §4.4.
                bool allowOverwrite = _overwriteApproved.Contains(mapping.DestPath);
                if (!allowOverwrite && File.Exists(mapping.DestPath))
                {
                    failed++;
                    errors.Add(
                        $"Skipped '{mapping.SourcePath}': a file already exists at '{mapping.DestPath}' "
                        + "and overwriting it was not authorised. Re-run and choose Overwrite or Auto-Rename.");
                    continue;
                }

                await TransferQueueService.CopyFileSafelyAsync(
                    mapping.SourcePath,
                    mapping.DestPath,
                    progress,
                    report,
                    cancellationToken,
                    allowOverwrite).ConfigureAwait(false);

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
                errors.Add($"Failed to copy '{mapping.SourcePath}' to '{mapping.DestPath}': {ex.Message}");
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

    // Implements spec §4.4: Undo - Undoes copy operation by deleting the created target copies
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
                // Undoing a copy deletes the file this command created, at a path read back out of
                // the journal - so it gets the same containment check a user-initiated delete would.
                // Spec §4.4, §4.6.
                PathSafetyValidator.ValidateDestinationPath(entry.DestPath, _targetFolder);

                InFlightOperationTracker.TrackPath(entry.DestPath);

                if (File.Exists(entry.DestPath))
                {
                    File.Delete(entry.DestPath);
                    succeeded++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Failed to delete copied file '{entry.DestPath}': {ex.Message}");
            }
        }

        string undoStatus = failed == 0 ? "reverted" : "partially_reverted";
        _logRepo.UpdateStatus(LogId.Value, undoStatus);

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }
}
