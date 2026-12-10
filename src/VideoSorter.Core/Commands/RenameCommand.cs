using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;

namespace VideoSorter.Core.Commands;

// Implements spec §4.4: Rename Command - Reversible rename operation with pre-journaling and path validation
public class RenameCommand : IFileCommand
{
    private readonly IOperationLogRepository _logRepo;
    private readonly IVideoRepository? _videoRepo;
    private readonly string _sourcePath;
    private readonly string _destPath;
    private readonly long? _videoId;
    private readonly string _targetFolder;
    private readonly Action? _onBeforeFilesystemOp;
    private readonly Action<string, string, string, long>? _onMigrateCache;

    public long? LogId { get; private set; }
    public string OperationType => "rename";

    public RenameCommand(
        IOperationLogRepository logRepo,
        string sourcePath,
        string newFilename,
        long? videoId = null,
        IVideoRepository? videoRepo = null,
        Action? onBeforeFilesystemOp = null,
        Action<string, string, string, long>? onMigrateCache = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _sourcePath = sourcePath ?? throw new ArgumentNullException(nameof(sourcePath));
        if (string.IsNullOrWhiteSpace(newFilename)) throw new ArgumentException("New filename cannot be empty.", nameof(newFilename));

        _targetFolder = Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? throw new ArgumentException("Invalid source path directory.", nameof(sourcePath));
        _destPath = Path.Combine(_targetFolder, newFilename);
        _videoId = videoId;
        _videoRepo = videoRepo;
        _onBeforeFilesystemOp = onBeforeFilesystemOp;
        _onMigrateCache = onMigrateCache;
    }

    // Implements spec §4.4: Sorting - Executes file rename after writing pre-journal entry
    public CommandResult Execute()
    {
        try
        {
            var validDest = PathSafetyValidator.ValidateDestinationPath(_destPath, _targetFolder);

            var record = new OperationLogRecord
            {
                Header = new OperationLogHeader
                {
                    OperationType = OperationType,
                    Timestamp = DateTime.UtcNow.ToString("o"),
                    Status = "pending"
                },
                Entries = new List<OperationLogEntry>
                {
                    new()
                    {
                        VideoId = _videoId,
                        SourcePath = _sourcePath,
                        DestPath = validDest
                    }
                }
            };

            LogId = _logRepo.CreateLog(record);

            _onBeforeFilesystemOp?.Invoke();

            InFlightOperationTracker.TrackPath(_sourcePath);
            InFlightOperationTracker.TrackPath(validDest);

            if (!File.Exists(_sourcePath))
            {
                if (LogId.HasValue) _logRepo.UpdateStatus(LogId.Value, "failed");
                return CommandResult.Failure($"Source file not found for rename: '{_sourcePath}'");
            }

            File.Move(_sourcePath, validDest);

            if (_videoRepo != null && _videoId.HasValue)
            {
                var video = _videoRepo.GetById(_videoId.Value);
                if (video != null)
                {
                    string oldPath = video.Path;
                    string dateMod = video.DateModified;
                    long size = video.SizeBytes;

                    video.Path = validDest;
                    video.Filename = Path.GetFileName(validDest);
                    _videoRepo.Update(video);

                    _onMigrateCache?.Invoke(oldPath, validDest, dateMod, size);
                }
            }

            if (LogId.HasValue) _logRepo.UpdateStatus(LogId.Value, "committed");
            return CommandResult.Success(1);
        }
        catch (Exception ex)
        {
            if (LogId.HasValue) _logRepo.UpdateStatus(LogId.Value, "failed");
            return CommandResult.Failure($"Rename failed: {ex.Message}");
        }
    }

    // Implements spec §4.4: Undo - Reverses rename by moving target path back to original source path
    public CommandResult Undo()
    {
        if (!LogId.HasValue)
        {
            return CommandResult.Failure("Cannot undo command that has not been executed or logged.");
        }

        var logRecord = _logRepo.GetRecordById(LogId.Value);
        if (logRecord == null || logRecord.Entries.Count == 0)
        {
            return CommandResult.Failure($"Operation log entry #{LogId.Value} not found.");
        }

        var entry = logRecord.Entries[0];
        if (string.IsNullOrEmpty(entry.DestPath))
        {
            return CommandResult.Failure("Destination path missing in journal entry.");
        }

        try
        {
            InFlightOperationTracker.TrackPath(entry.SourcePath);
            InFlightOperationTracker.TrackPath(entry.DestPath);

            if (File.Exists(entry.DestPath))
            {
                File.Move(entry.DestPath, entry.SourcePath);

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

                _logRepo.UpdateStatus(LogId.Value, "reverted");
                return CommandResult.Success(1);
            }
            return CommandResult.Failure($"Target file for undo rename not found: '{entry.DestPath}'");
        }
        catch (Exception ex)
        {
            _logRepo.UpdateStatus(LogId.Value, "partially_reverted");
            return CommandResult.Failure($"Undo rename failed: {ex.Message}");
        }
    }
}
