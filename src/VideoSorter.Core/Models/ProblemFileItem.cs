using System;
using System.Collections.Generic;

namespace VideoSorter.Core.Models;

// Implements spec §4.1, §4.12, §4.13: Problem File Item Category Enum
public enum ProblemType
{
    Corrupt,
    PermissionDenied,
    SkippedConflict
}

// Implements spec §4.1, §4.12, §4.13: Unified Data Model for Problem Files (Corrupt, Permission-Denied, Skipped Conflicts)
public class ProblemFileItem
{
    public required string Path { get; set; }
    public required string Filename { get; set; }
    public ProblemType ProblemType { get; set; }
    public required string Details { get; set; }
    public List<string> ActionableOptions { get; set; } = new();
    public DateTime Timestamp { get; set; } = DateTime.Now;
}
