using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Core.Services;

public enum CrashRecoveryUserChoice
{
    Resume,
    Rollback,
    Discard
}

// Implements spec §4.4: Crash Recovery - Detects unclean shutdown journal entries and offers resume / rollback / leave as-is
public class CrashRecoveryService
{
    private readonly IOperationLogRepository _logRepo;
    private readonly IVideoRepository? _videoRepo;
    private readonly Func<IReadOnlyCollection<string>>? _allowedRootsProvider;

    // The roots are supplied as a callback rather than a list because this service is constructed
    // during start-up, before the source and pinned folders have been read out of the database.
    // Evaluating it lazily means recovery validates against the real root set, not an empty one.
    public CrashRecoveryService(
        IOperationLogRepository logRepo,
        IVideoRepository? videoRepo = null,
        Func<IReadOnlyCollection<string>>? allowedRootsProvider = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _videoRepo = videoRepo;
        _allowedRootsProvider = allowedRootsProvider;
    }

    // Implements spec §4.6: Path Safety - Guards the copy-then-delete half of a cross-volume replay.
    // Recovery deletes paths read straight back out of the journal, so they get the same containment
    // check as a user-initiated delete before anything is removed from disk.
    private void EnsureDeletable(string path)
    {
        var roots = _allowedRootsProvider?.Invoke();
        if (roots == null || roots.Count == 0) return;

        PathSafetyValidator.ValidateDeletionPath(path, roots);
    }

    // Implements spec §4.4: Crash Recovery - Queries journal for pending or partially committed operations from unclean shutdown
    public List<OperationLogRecord> GetPendingOperations()
    {
        var headers = _logRepo.GetAllHeaders()
            .Where(h => h.Status == "pending" || h.Status == "partially_committed")
            .ToList();

        var pendingRecords = new List<OperationLogRecord>();
        foreach (var header in headers)
        {
            var record = _logRepo.GetRecordById(header.Id);
            if (record != null)
            {
                pendingRecords.Add(record);
            }
        }

        return pendingRecords;
    }

    // Implements spec §4.4: Crash Recovery - Resumes uncompleted operations from an unclean shutdown
    public CommandResult ResumeOperation(long logId)
    {
        var record = _logRepo.GetRecordById(logId);
        if (record == null)
        {
            return CommandResult.Failure($"Operation log record #{logId} not found.");
        }

        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        foreach (var entry in record.Entries)
        {
            if (string.IsNullOrEmpty(entry.DestPath)) continue;

            try
            {
                // If destination already exists, file operation completed before crash
                if (File.Exists(entry.DestPath))
                {
                    succeeded++;
                    continue;
                }

                // If source exists, execute the move to destination
                if (File.Exists(entry.SourcePath))
                {
                    var destDir = Path.GetDirectoryName(entry.DestPath);
                    if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    {
                        Directory.CreateDirectory(destDir);
                    }

                    if (PathSafetyValidator.IsCrossVolumeMove(entry.SourcePath, entry.DestPath))
                    {
                        EnsureDeletable(entry.SourcePath);

                        // Temp-file copy, not a plain File.Copy: a crash *during recovery* left a
                        // partial destination behind, and the "destination exists" test at the top
                        // of this loop reads that as proof the operation completed - so the next
                        // resume committed a truncated file and deleted the intact source.
                        TransferQueueService.CopyFileAtomically(entry.SourcePath, entry.DestPath);
                        File.Delete(entry.SourcePath);
                    }
                    else
                    {
                        File.Move(entry.SourcePath, entry.DestPath);
                    }

                    if (_videoRepo != null && entry.VideoId.HasValue)
                    {
                        var video = _videoRepo.GetById(entry.VideoId.Value);
                        if (video != null)
                        {
                            video.Path = entry.DestPath;
                            video.Filename = Path.GetFileName(entry.DestPath);
                            _videoRepo.Update(video);
                        }
                    }

                    succeeded++;
                }
                else
                {
                    failed++;
                    errors.Add($"Neither source '{entry.SourcePath}' nor destination '{entry.DestPath}' found for resume.");
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Resume error for entry #{entry.Id}: {ex.Message}");
            }
        }

        string finalStatus = failed == 0 ? "committed" : (succeeded > 0 ? "partially_committed" : "failed");
        _logRepo.UpdateStatus(logId, finalStatus);

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }

    // Implements spec §4.4: Crash Recovery - Rolls back completed portions of a pending operation
    public CommandResult RollbackOperation(long logId)
    {
        var record = _logRepo.GetRecordById(logId);
        if (record == null)
        {
            return CommandResult.Failure($"Operation log record #{logId} not found.");
        }

        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        foreach (var entry in record.Entries)
        {
            if (string.IsNullOrEmpty(entry.DestPath)) continue;

            try
            {
                // If destination exists, move it back to source
                if (File.Exists(entry.DestPath))
                {
                    var sourceDir = Path.GetDirectoryName(entry.SourcePath);
                    if (!string.IsNullOrEmpty(sourceDir) && !Directory.Exists(sourceDir))
                    {
                        Directory.CreateDirectory(sourceDir);
                    }

                    if (PathSafetyValidator.IsCrossVolumeMove(entry.DestPath, entry.SourcePath))
                    {
                        EnsureDeletable(entry.DestPath);

                        // Same reasoning as ResumeOperation: the restored source must never be
                        // observable in a half-written state, because the rollback below treats an
                        // existing source as a completed rollback.
                        TransferQueueService.CopyFileAtomically(entry.DestPath, entry.SourcePath);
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
                            video.Path = entry.SourcePath;
                            video.Filename = Path.GetFileName(entry.SourcePath);
                            _videoRepo.Update(video);
                        }
                    }

                    succeeded++;
                }
                else if (File.Exists(entry.SourcePath))
                {
                    // Source already intact, rollback for this entry is complete
                    succeeded++;
                }
                else
                {
                    failed++;
                    errors.Add($"Neither source '{entry.SourcePath}' nor destination '{entry.DestPath}' found for rollback.");
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Rollback error for entry #{entry.Id}: {ex.Message}");
            }
        }

        string undoStatus = failed == 0 ? "reverted" : "partially_reverted";
        _logRepo.UpdateStatus(logId, undoStatus);

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }

    // Implements spec §4.4: Crash Recovery - Leaves unclean journal record as-is without changing file state
    public bool LeaveAsIs(long logId)
    {
        return _logRepo.GetHeaderById(logId) != null;
    }
}
