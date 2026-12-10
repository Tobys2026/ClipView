namespace VideoSorter.Core.Commands;

// Implements spec §4.4: Sorting - Standard result object for command execution and undo
public class CommandResult
{
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public List<string> Errors { get; set; } = new();

    public static CommandResult Success(int count = 1) => new()
    {
        IsSuccess = true,
        SucceededCount = count
    };

    public static CommandResult PartialSuccess(int succeededCount, int failedCount, List<string> errors) => new()
    {
        IsSuccess = succeededCount > 0,
        SucceededCount = succeededCount,
        FailedCount = failedCount,
        Errors = errors,
        ErrorMessage = $"{failedCount} item(s) failed during execution."
    };

    public static CommandResult Failure(string message) => new()
    {
        IsSuccess = false,
        ErrorMessage = message,
        FailedCount = 1
    };
}
