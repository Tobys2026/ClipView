using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;

namespace VideoSorter.Core.Commands;

// Implements spec §4.4: Move Command - Pre-journaled, atomic bulk move with path safety, transfer queue progress, and cancellation support
public class MoveCommand : IFileCommand
{
    private readonly IOperationLogRepository _logRepo;
    private readonly IVideoRepository? _videoRepo;
    private readonly ISourceFolderRepository? _sourceFolderRepo;
    private readonly List<(string SourcePath, string DestPath, long? VideoId)> _mappings;
    private readonly string _targetFolder;
    private readonly Action? _onBeforeFilesystemOp;
    private readonly Action<string, string, string, long>? _onMigrateCache;
    private readonly HashSet<string> _overwriteApproved;

    public long? LogId { get; private set; }
    public string OperationType => "move";

    /// <param name="overwriteApprovedDestinations">
    /// Destinations the user explicitly resolved as Overwrite (spec §4.4). Any other destination that
    /// turns out to be occupied fails that one item instead of being clobbered.
    /// </param>
    public MoveCommand(
        IOperationLogRepository logRepo,
        IEnumerable<(string SourcePath, string DestPath, long? VideoId)> mappings,
        string targetFolder,
        IVideoRepository? videoRepo = null,
        Action? onBeforeFilesystemOp = null,
        Action<string, string, string, long>? onMigrateCache = null,
        ISourceFolderRepository? sourceFolderRepo = null,
        IEnumerable<string>? overwriteApprovedDestinations = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _mappings = mappings?.ToList() ?? throw new ArgumentNullException(nameof(mappings));
        _targetFolder = targetFolder ?? throw new ArgumentNullException(nameof(targetFolder));
        _videoRepo = videoRepo;
        _onBeforeFilesystemOp = onBeforeFilesystemOp;
        _onMigrateCache = onMigrateCache;
        _sourceFolderRepo = sourceFolderRepo;
        _overwriteApproved = BuildApprovalSet(overwriteApprovedDestinations);

        if (_mappings.Count == 0)
        {
            throw new ArgumentException("Move command requires at least one source->dest mapping.", nameof(mappings));
        }
    }

    // Implements spec §4.4: Filename conflicts - Normalises the approved-overwrite destinations so
    // they compare equal to the validated destination paths used during execution.
    internal static HashSet<string> BuildApprovalSet(IEnumerable<string>? approvedDestinations)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (approvedDestinations == null) return set;

        foreach (var dest in approvedDestinations)
        {
            if (string.IsNullOrWhiteSpace(dest)) continue;
            set.Add(ConflictResolver.NormalizeForApproval(dest));
        }

        return set;
    }

    // Implements spec §4.4: Sorting - Synchronous execute overload
    public CommandResult Execute()
    {
        return ExecuteAsync().GetAwaiter().GetResult();
    }

    // Implements spec §4.4: Transfer Queue - Executes move with per-file progress reporting and cancellation support
    public async Task<CommandResult> ExecuteAsync(
        IProgress<TransferProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // 1. Path safety check for all destination paths
        var validatedMappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
        foreach (var mapping in _mappings)
        {
            var validDest = PathSafetyValidator.ValidateDestinationPath(mapping.DestPath, _targetFolder);
            validatedMappings.Add((mapping.SourcePath, validDest, mapping.VideoId));
        }

        // 2a. Write intended source->dest mappings to OperationLog with status = pending BEFORE touching filesystem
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

        // Simulation hook for mid-operation crash unit test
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

        // Read once for the whole batch. This used to be re-queried inside the loop for every file,
        // so a 5,000-file move ran 5,000 identical queries to answer a question whose result cannot
        // change mid-operation.
        var sourceFolders = _sourceFolderRepo?.GetAll().ToList();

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

                // Only a destination the user resolved as Overwrite may be replaced. This used to
                // pass overwrite: true unconditionally, so any file that appeared at the destination
                // after conflict resolution - dropped there by another application, or by an earlier
                // item of this same batch - was destroyed silently and with no journal record of
                // what it had been. Spec §4.4.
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

                        long? destSourceFolderId = null;
                        if (sourceFolders != null)
                        {
                            foreach (var sf in sourceFolders)
                            {
                                if (PathSafetyValidator.IsSubpathOf(mapping.DestPath, sf.Path))
                                {
                                    destSourceFolderId = sf.Id;
                                    break;
                                }
                            }
                        }

                        if (_sourceFolderRepo != null && !destSourceFolderId.HasValue)
                        {
                            // Video was moved outside library source folders: delete from active DB index so it leaves view
                            _videoRepo.Delete(video.Id);
                        }
                        else
                        {
                            if (destSourceFolderId.HasValue)
                            {
                                video.SourceFolderId = destSourceFolderId.Value;
                            }
                            video.Path = mapping.DestPath;
                            video.Filename = Path.GetFileName(mapping.DestPath);
                            _videoRepo.Update(video);
                        }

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
                errors.Add($"Failed to move '{mapping.SourcePath}' to '{mapping.DestPath}': {ex.Message}");
            }
        }

        report.IsCompleted = !wasCancelled && failed == 0;
        progress?.Report(report);

        // A run in which every item failed is "failed", not "cancelled" - the old expression labelled
        // both the same way, which made the journal claim a user abort for what was actually an error.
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

    // Implements spec §4.4: Undo - Reverses move operations using journal record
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

        // Hoisted for the same reason as in ExecuteAsync: this was re-read per entry, twice.
        var sourceFolders = _sourceFolderRepo?.GetAll().ToList();

        foreach (var entry in logRecord.Entries)
        {
            if (string.IsNullOrEmpty(entry.DestPath)) continue;

            try
            {
                // The path being removed from disk here comes straight back out of the journal
                // table, so it gets the same containment check a user-initiated delete would.
                // Every DestPath was validated against the target folder when the move executed,
                // so anything that no longer resolves inside it has been tampered with or
                // corrupted, and must not drive a delete. Spec §4.4, §4.6.
                PathSafetyValidator.ValidateDestinationPath(entry.DestPath, _targetFolder);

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

                            // Restore source folder ID if returning to a source folder
                            if (sourceFolders != null)
                            {
                                foreach (var sf in sourceFolders)
                                {
                                    if (PathSafetyValidator.IsSubpathOf(entry.SourcePath, sf.Path))
                                    {
                                        video.SourceFolderId = sf.Id;
                                        break;
                                    }
                                }
                            }

                            video.Path = entry.SourcePath;
                            video.Filename = Path.GetFileName(entry.SourcePath);
                            _videoRepo.Update(video);

                            _onMigrateCache?.Invoke(oldDest, entry.SourcePath, dateMod, size);
                        }
                        else
                        {
                            // Restore video record if it was previously removed from the library index
                            long sourceFolderId = 0;
                            if (sourceFolders != null)
                            {
                                foreach (var sf in sourceFolders)
                                {
                                    if (PathSafetyValidator.IsSubpathOf(entry.SourcePath, sf.Path))
                                    {
                                        sourceFolderId = sf.Id;
                                        break;
                                    }
                                }
                            }

                            var restored = new Video
                            {
                                Id = entry.VideoId.Value,
                                Path = entry.SourcePath,
                                Filename = Path.GetFileName(entry.SourcePath),
                                SizeBytes = File.Exists(entry.SourcePath) ? new FileInfo(entry.SourcePath).Length : 0,
                                DateModified = DateTime.UtcNow.ToString("o"),
                                DateCreated = DateTime.UtcNow.ToString("o"),
                                Status = VideoStatus.Ok,
                                SourceFolderId = sourceFolderId
                            };
                            try
                            {
                                _videoRepo.Add(restored);
                            }
                            catch { }
                            _onMigrateCache?.Invoke(entry.DestPath, entry.SourcePath, restored.DateModified, restored.SizeBytes);
                        }
                    }

                    succeeded++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Failed to undo move for '{entry.DestPath}': {ex.Message}");
            }
        }

        string undoStatus = failed == 0 ? "reverted" : "partially_reverted";
        _logRepo.UpdateStatus(LogId.Value, undoStatus);

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }
}
