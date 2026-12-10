using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace VideoSorter.Core.Services;

// Implements spec §4.4: Filename conflict decision enumeration
public enum ConflictDecision
{
    Overwrite,
    Skip,
    Rename
}

// Implements spec §4.4: Filename conflict resolution choice with apply-to-all option
public record ConflictResolution(ConflictDecision Decision, bool ApplyToAll);

// Implements spec §4.4: Filename conflict resolution outcome - the mappings a command should execute,
// paired with the destinations the user explicitly chose to overwrite. The two travel together
// because a command may only clobber an existing file that appears in this set: every other mapping
// was resolved on the understanding that its destination was free.
public sealed record ConflictResolutionPlan(
    List<(string SourcePath, string DestPath, long? VideoId)> Mappings,
    IReadOnlyCollection<string> OverwriteApprovedDestinations);

// Implements spec §4.4: Service for resolving destination filename conflicts prior to bulk command execution
public class ConflictResolver
{
    // Implements spec §4.4: Resolves destination path conflicts across a batch of source items.
    // Retained for callers that do not act on the overwrite approvals; prefer ResolvePlanAsync, which
    // also reports which destinations the user authorised clobbering.
    public static async Task<List<(string SourcePath, string DestPath, long? VideoId)>> ResolveConflictsAsync(
        IEnumerable<(string SourcePath, long? VideoId)> items,
        string targetFolder,
        Func<string, Task<ConflictResolution>>? promptUserCallback = null)
    {
        var plan = await ResolvePlanAsync(items, targetFolder, promptUserCallback).ConfigureAwait(false);
        return plan.Mappings;
    }

    // Implements spec §4.4: Resolves destination path conflicts and reports the destinations the user
    // explicitly approved overwriting, so the executing command can refuse to clobber anything else.
    public static async Task<ConflictResolutionPlan> ResolvePlanAsync(
        IEnumerable<(string SourcePath, long? VideoId)> items,
        string targetFolder,
        Func<string, Task<ConflictResolution>>? promptUserCallback = null)
    {
        var overwriteApproved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolvedMappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
        var claimedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ConflictResolution? applyToAllResolution = null;

        foreach (var (sourcePath, videoId) in items)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                continue;
            }

            string filename = Path.GetFileName(sourcePath);
            string proposedDestPath = Path.Combine(targetFolder, filename);

            // If source and dest are identical, skip (moving file into its current folder)
            if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(proposedDestPath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Check if destination file already exists on disk OR was claimed by an earlier item in this batch
            if (File.Exists(proposedDestPath) || claimedPaths.Contains(proposedDestPath))
            {
                ConflictResolution resolution;
                if (applyToAllResolution != null)
                {
                    resolution = applyToAllResolution;
                }
                else if (promptUserCallback != null)
                {
                    resolution = await promptUserCallback(filename);
                    if (resolution.ApplyToAll)
                    {
                        applyToAllResolution = resolution;
                    }
                }
                else
                {
                    // Default fallback if no UI prompt provided: Skip
                    resolution = new ConflictResolution(ConflictDecision.Skip, false);
                }

                switch (resolution.Decision)
                {
                    case ConflictDecision.Overwrite:
                        resolvedMappings.Add((sourcePath, proposedDestPath, videoId));
                        claimedPaths.Add(proposedDestPath);
                        // Recorded in resolved form: the command compares against a destination that
                        // has been through Path.GetFullPath, so the two must normalise the same way.
                        overwriteApproved.Add(NormalizeForApproval(proposedDestPath));
                        break;

                    case ConflictDecision.Skip:
                        // Skip item - do not add to batch
                        break;

                    case ConflictDecision.Rename:
                        string renamedDestPath = GenerateUniqueFilePath(targetFolder, filename, claimedPaths);
                        resolvedMappings.Add((sourcePath, renamedDestPath, videoId));
                        claimedPaths.Add(renamedDestPath);
                        break;
                }
            }
            else
            {
                // No conflict
                resolvedMappings.Add((sourcePath, proposedDestPath, videoId));
                claimedPaths.Add(proposedDestPath);
            }
        }

        return new ConflictResolutionPlan(resolvedMappings, overwriteApproved);
    }

    // Implements spec §4.4: Normalises a destination path for overwrite-approval matching. Approvals
    // are recorded here from the proposed path and checked in the command against the validated one,
    // so both sides have to resolve relative segments and casing identically.
    public static string NormalizeForApproval(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;

        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            // An unparseable path can never match a validated destination, which is the safe answer.
            return path;
        }
    }

    // Implements spec §4.4: Generates a non-conflicting unique file path (e.g. video (1).mp4)
    public static string GenerateUniqueFilePath(string folder, string filename, IReadOnlySet<string>? claimedPaths = null)
    {
        string nameWithoutExt = Path.GetFileNameWithoutExtension(filename);
        string ext = Path.GetExtension(filename);
        string candidate = Path.Combine(folder, filename);
        int counter = 1;

        while (File.Exists(candidate) || (claimedPaths != null && claimedPaths.Contains(candidate)))
        {
            candidate = Path.Combine(folder, $"{nameWithoutExt} ({counter}){ext}");
            counter++;
        }

        return candidate;
    }
}
