using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;

namespace VideoSorter.Core.Commands;

// Implements spec §4.4 & §4.6: Delete Command - Shell API Recycle Bin deletion & Permanent Delete with pre-journaling
public class DeleteCommand : IFileCommand
{
    private readonly IOperationLogRepository _logRepo;
    private readonly IVideoRepository? _videoRepo;
    private readonly List<(string SourcePath, long? VideoId)> _targets;
    private readonly bool _isPermanent;
    private readonly Action? _onBeforeFilesystemOp;
    private readonly Action<Video>? _onDeleteVideoCache;
    private readonly string? _cacheBaseDir;
    private readonly IReadOnlyCollection<string>? _allowedRoots;

    // SHFileOperation is MAX_PATH-limited and does not honour the longPathAware manifest entry, so a
    // Recycle Bin delete of a longer path fails inside the shell with no usable diagnostic. Caught up
    // front instead, to report why. Permanent delete goes through File.Delete, which has no such limit.
    private const int ShellMaxPath = 260;

    public long? LogId { get; private set; }
    public string OperationType => _isPermanent ? "permanent_delete" : "delete";
    public bool IsPermanent => _isPermanent;

    public DeleteCommand(
        IOperationLogRepository logRepo,
        IEnumerable<(string SourcePath, long? VideoId)> targets,
        bool isPermanent = false,
        IVideoRepository? videoRepo = null,
        Action? onBeforeFilesystemOp = null,
        Action<Video>? onDeleteVideoCache = null,
        string? cacheBaseDir = null,
        IEnumerable<string>? allowedRoots = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _targets = targets?.ToList() ?? throw new ArgumentNullException(nameof(targets));
        _isPermanent = isPermanent;
        _videoRepo = videoRepo;
        _onBeforeFilesystemOp = onBeforeFilesystemOp;
        _onDeleteVideoCache = onDeleteVideoCache;
        _cacheBaseDir = cacheBaseDir;
        _allowedRoots = allowedRoots?.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();

        if (_targets.Count == 0)
        {
            throw new ArgumentException("Delete command requires at least one target file.", nameof(targets));
        }
    }

    // Overload for legacy staging-directory tests if any
    public DeleteCommand(
        IOperationLogRepository logRepo,
        IEnumerable<(string SourcePath, long? VideoId)> targets,
        string? stagingDirectory,
        IVideoRepository? videoRepo = null,
        Action? onBeforeFilesystemOp = null)
        : this(logRepo, targets, isPermanent: false, videoRepo, onBeforeFilesystemOp)
    {
    }

    private void DeleteVideoAndCache((string SourcePath, long? VideoId) target)
    {
        if (_videoRepo == null) return;

        Video? video = null;
        if (target.VideoId.HasValue)
        {
            video = _videoRepo.GetById(target.VideoId.Value);
        }
        if (video == null && !string.IsNullOrEmpty(target.SourcePath))
        {
            video = _videoRepo.GetByPath(target.SourcePath);
        }

        if (video != null)
        {
            _onDeleteVideoCache?.Invoke(video);

            string cacheKey = CacheKeyGenerator.GenerateCacheKey(video.Path, video.DateModified, video.SizeBytes);

            string baseDir = _cacheBaseDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoSorter", "cache");
            string thumbPath = Path.Combine(baseDir, "thumbnails", $"{cacheKey}.webp");
            if (File.Exists(thumbPath))
            {
                try { File.Delete(thumbPath); } catch { }
            }
            string scrubDir = Path.Combine(baseDir, "scrubstrips", cacheKey);
            if (Directory.Exists(scrubDir))
            {
                try { Directory.Delete(scrubDir, true); } catch { }
            }
        }

        if (target.VideoId.HasValue)
        {
            _videoRepo.Delete(target.VideoId.Value);
        }
        else if (video != null)
        {
            _videoRepo.Delete(video.Id);
        }
    }

    // Implements spec §4.6: Path Safety - Screens one deletion target. Returns null when it may be
    // deleted, or the reason it may not. Containment is skipped when no root set was supplied, which
    // keeps the command usable from unit tests that operate on temp directories.
    private string? RejectionReasonFor(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return "Delete rejected: empty path.";
        }

        if (!_isPermanent && sourcePath.Length >= ShellMaxPath)
        {
            return $"Cannot send '{sourcePath}' to the Recycle Bin: the path is {sourcePath.Length} characters, "
                 + $"over the {ShellMaxPath}-character limit of the Windows shell delete API. "
                 + "Shorten the containing folder name, or delete it from File Explorer instead.";
        }

        if (_allowedRoots == null || _allowedRoots.Count == 0)
        {
            return null;
        }

        try
        {
            PathSafetyValidator.ValidateDeletionPath(sourcePath, _allowedRoots);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // Implements spec §4.4 & §4.6: Pre-journals delete operation and performs Recycle Bin or Permanent file deletion
    public CommandResult Execute()
    {
        try
        {
            return ExecuteCore();
        }
        catch (Exception ex)
        {
            // Without this the journal write or status update throwing - a locked database during a
            // scan is the realistic case - escaped into an async void click handler and killed the
            // process rather than surfacing as a failed delete.
            if (LogId.HasValue)
            {
                try { _logRepo.UpdateStatus(LogId.Value, "failed"); } catch { }
            }
            return CommandResult.Failure($"Delete failed: {ex.Message}");
        }
    }

    private CommandResult ExecuteCore()
    {
        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        // Screened before the journal is written: a target this command will refuse to touch has no
        // business being recorded as a pending operation for crash recovery to replay.
        var accepted = new List<(string SourcePath, long? VideoId)>();
        foreach (var target in _targets)
        {
            string? rejection = RejectionReasonFor(target.SourcePath);
            if (rejection != null)
            {
                failed++;
                errors.Add(rejection);
            }
            else
            {
                accepted.Add(target);
            }
        }

        if (accepted.Count == 0)
        {
            return CommandResult.PartialSuccess(0, failed, errors);
        }

        var logRecord = new OperationLogRecord
        {
            Header = new OperationLogHeader
            {
                OperationType = OperationType,
                Timestamp = DateTime.UtcNow.ToString("o"),
                Status = "pending"
            },
            Entries = accepted.Select(t => new OperationLogEntry
            {
                VideoId = t.VideoId,
                SourcePath = t.SourcePath,
                DestPath = null
            }).ToList()
        };

        LogId = _logRepo.CreateLog(logRecord);

        _onBeforeFilesystemOp?.Invoke();

        foreach (var entry in logRecord.Entries)
        {
            InFlightOperationTracker.TrackPath(entry.SourcePath);
        }

        if (!_isPermanent)
        {
            // Implements spec §4.6: Recycle Bin deletion via Shell API (FOF_ALLOWUNDO). Do NOT use File.Delete.
            var existingPaths = accepted.Select(t => t.SourcePath).Where(File.Exists).ToList();
            if (existingPaths.Count > 0)
            {
                bool shellResult = ShellFileOperations.SendToRecycleBin(existingPaths);
                if (!shellResult)
                {
                    // Fallback to per-file deletion attempt if batch shell op returned failure
                    foreach (var path in existingPaths)
                    {
                        if (File.Exists(path))
                        {
                            try
                            {
                                ShellFileOperations.SendToRecycleBin(new[] { path });
                            }
                            catch (Exception ex)
                            {
                                errors.Add($"Recycle Bin delete failed for '{path}': {ex.Message}");
                            }
                        }
                    }
                }
            }

            foreach (var target in accepted)
            {
                if (!File.Exists(target.SourcePath))
                {
                    succeeded++;
                    if (_videoRepo != null && (target.VideoId.HasValue || !string.IsNullOrEmpty(target.SourcePath)))
                    {
                        DeleteVideoAndCache(target);
                    }
                }
                else
                {
                    failed++;
                    if (!errors.Any(e => e.Contains(target.SourcePath)))
                    {
                        errors.Add($"Failed to send file to Recycle Bin: '{target.SourcePath}'");
                    }
                }
            }
        }
        else
        {
            // Opt-in Permanent Delete using File.Delete
            foreach (var target in accepted)
            {
                try
                {
                    if (File.Exists(target.SourcePath))
                    {
                        File.Delete(target.SourcePath);
                    }

                    if (_videoRepo != null && (target.VideoId.HasValue || !string.IsNullOrEmpty(target.SourcePath)))
                    {
                        DeleteVideoAndCache(target);
                    }

                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"Permanent delete failed for '{target.SourcePath}': {ex.Message}");
                }
            }
        }

        string finalStatus = failed == 0 ? "committed" : (succeeded > 0 ? "partially_committed" : "failed");
        _logRepo.UpdateStatus(LogId.Value, finalStatus);

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }

    // Implements spec §4.6: Recycle Bin deletes are excluded from the app's undo stack — Explorer's restore is the v1 recovery path
    public CommandResult Undo()
    {
        return CommandResult.Failure("Recycle Bin and permanent deletes are excluded from the app's undo stack per spec §4.6.");
    }
}
