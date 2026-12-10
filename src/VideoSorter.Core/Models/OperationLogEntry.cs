namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - OperationLogEntries child table entity
public class OperationLogEntry
{
    public long Id { get; set; }
    public long OperationLogId { get; set; }
    public long? VideoId { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string? DestPath { get; set; }

    public bool? HadTagBefore
    {
        get
        {
            if (DestPath == null) return null;
            if (DestPath.Contains("had_tag=True", StringComparison.OrdinalIgnoreCase)) return true;
            if (DestPath.Contains("had_tag=False", StringComparison.OrdinalIgnoreCase)) return false;
            return null;
        }
    }

    public string Status
    {
        get
        {
            if (DestPath == null) return "unknown";
            if (DestPath.Contains("outcome=committed", StringComparison.OrdinalIgnoreCase)) return "committed";
            if (DestPath.Contains("outcome=failed", StringComparison.OrdinalIgnoreCase)) return "failed";
            return "pending";
        }
    }
}
