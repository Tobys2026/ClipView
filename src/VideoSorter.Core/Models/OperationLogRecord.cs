namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - Composite aggregate for OperationLog and child entries
public class OperationLogRecord
{
    public OperationLogHeader Header { get; set; } = new();
    public List<OperationLogEntry> Entries { get; set; } = new();
}
