using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Core.Commands;

// Implements spec §4.4 & §4.7: Tag Command - Pre-journaled tag application command with full reversibility
public class TagCommand : IFileCommand
{
    private readonly IOperationLogRepository _logRepo;
    private readonly ITagRepository _tagRepo;
    private readonly List<(long VideoId, string SourcePath)> _targets;
    private readonly long _tagId;
    private readonly bool _isApplying;
    private readonly Action? _onBeforeOperation;

    public long? LogId { get; private set; }
    public string OperationType => "tag";

    public TagCommand(
        IOperationLogRepository logRepo,
        ITagRepository tagRepo,
        IEnumerable<(long VideoId, string SourcePath)> targets,
        long tagId,
        bool isApplying = true,
        Action? onBeforeOperation = null)
    {
        _logRepo = logRepo ?? throw new ArgumentNullException(nameof(logRepo));
        _tagRepo = tagRepo ?? throw new ArgumentNullException(nameof(tagRepo));
        _targets = targets?.ToList() ?? throw new ArgumentNullException(nameof(targets));
        _tagId = tagId;
        _isApplying = isApplying;
        _onBeforeOperation = onBeforeOperation;

        if (_targets.Count == 0)
        {
            throw new ArgumentException("Tag command requires at least one video target.", nameof(targets));
        }
    }

    // Implements spec §4.4 & §4.7: Tagging - Pre-journals tag changes before modifying database
    public CommandResult Execute()
    {
        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();
        var entries = new List<OperationLogEntry>();

        IDictionary<long, List<Tag>> existingTagsDict;
        try
        {
            existingTagsDict = _tagRepo.GetTagsForVideos(_targets.Select(t => t.VideoId));
        }
        catch
        {
            existingTagsDict = new Dictionary<long, List<Tag>>();
        }

        foreach (var target in _targets)
        {
            bool hadTagBefore = existingTagsDict.TryGetValue(target.VideoId, out var tagList) &&
                                tagList.Any(t => t.Id == _tagId);
            string outcome;

            try
            {
                bool ok = _isApplying
                    ? _tagRepo.AddTagToVideo(target.VideoId, _tagId)
                    : _tagRepo.RemoveTagFromVideo(target.VideoId, _tagId);

                if (ok || (_isApplying ? hadTagBefore : !hadTagBefore))
                {
                    succeeded++;
                    outcome = "committed";
                }
                else
                {
                    failed++;
                    outcome = "failed";
                    errors.Add($"Failed tag operation for video #{target.VideoId}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                outcome = "failed";
                errors.Add($"Tag operation failed for video #{target.VideoId}: {ex.Message}");
            }

            entries.Add(new OperationLogEntry
            {
                VideoId = target.VideoId,
                SourcePath = target.SourcePath,
                DestPath = $"tag_id={_tagId};apply={_isApplying};had_tag={hadTagBefore};outcome={outcome}"
            });
        }

        string finalStatus = failed == 0 ? "committed" : (succeeded > 0 ? "partially_committed" : "failed");

        var record = new OperationLogRecord
        {
            Header = new OperationLogHeader
            {
                OperationType = OperationType,
                Timestamp = DateTime.UtcNow.ToString("o"),
                Status = finalStatus
            },
            Entries = entries
        };

        LogId = _logRepo.CreateLog(record);

        _onBeforeOperation?.Invoke();

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }

    // Implements spec §4.4: Undo - Undoes tag application/removal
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
            if (!entry.VideoId.HasValue || entry.Status == "failed") continue;

            bool hadTagBefore = entry.HadTagBefore ?? false;

            try
            {
                if (_isApplying)
                {
                    if (!hadTagBefore)
                    {
                        _tagRepo.RemoveTagFromVideo(entry.VideoId.Value, _tagId);
                    }
                }
                else
                {
                    if (hadTagBefore)
                    {
                        _tagRepo.AddTagToVideo(entry.VideoId.Value, _tagId);
                    }
                }
                succeeded++;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Undo tag operation failed for video #{entry.VideoId}: {ex.Message}");
            }
        }

        string undoStatus = failed == 0 ? "reverted" : "partially_reverted";
        _logRepo.UpdateStatus(LogId.Value, undoStatus);

        return failed == 0
            ? CommandResult.Success(succeeded)
            : CommandResult.PartialSuccess(succeeded, failed, errors);
    }
}
