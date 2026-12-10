namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - Video Status Values
public static class VideoStatus
{
    public const string Ok = "ok";
    public const string Corrupt = "corrupt";
    public const string PermissionDenied = "permission_denied";
    public const string PendingProbe = "pending_probe";
}
