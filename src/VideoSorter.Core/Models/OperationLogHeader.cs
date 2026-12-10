namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - OperationLog table header entity
public class OperationLogHeader
{
    public long Id { get; set; }
    public string OperationType { get; set; } = string.Empty; // move | copy | rename | delete | tag | smart_sort
    public string Timestamp { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty; // pending | committed | reverted
}
