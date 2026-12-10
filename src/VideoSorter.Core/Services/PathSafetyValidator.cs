using System.Security;

namespace VideoSorter.Core.Services;

// Implements spec §4.4: Path Safety - Resolves and validates destination paths against target folders
public static class PathSafetyValidator
{
    // Implements spec §4.4: Path Safety - Verifies destination is strictly contained inside intended target folder
    public static string ValidateDestinationPath(string destPath, string targetFolder)
    {
        if (string.IsNullOrWhiteSpace(destPath))
            throw new ArgumentException("Destination path cannot be null or empty.", nameof(destPath));

        if (string.IsNullOrWhiteSpace(targetFolder))
            throw new ArgumentException("Target folder cannot be null or empty.", nameof(targetFolder));

        var fullTargetFolder = Path.GetFullPath(targetFolder);
        if (!fullTargetFolder.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            fullTargetFolder += Path.DirectorySeparatorChar;
        }

        var fullDestPath = Path.GetFullPath(destPath);

        if (!fullDestPath.StartsWith(fullTargetFolder, StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityException($"Path traversal attempt rejected: '{destPath}' resolves outside target folder '{targetFolder}'.");
        }

        return fullDestPath;
    }

    // Implements spec §4.4: Checks if a candidate path is inside or identical to a parent folder
    public static bool IsSubpathOf(string candidatePath, string parentFolder)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(parentFolder))
            return false;

        var fullParent = Path.GetFullPath(parentFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidatePath);

        return fullCandidate.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fullCandidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullParent.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }

    // Implements spec §4.6: Path Safety - Verifies a deletion target resolves inside one of the folders
    // the user actually manages. Deletion is the one operation with no destination folder to validate
    // against, so the containment check is made against the whole set of managed roots instead.
    // Returns the resolved full path; throws SecurityException when the target is outside all of them.
    public static string ValidateDeletionPath(string targetPath, IEnumerable<string> allowedRoots)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("Deletion target path cannot be null or empty.", nameof(targetPath));

        if (allowedRoots == null)
            throw new ArgumentNullException(nameof(allowedRoots));

        // A relative path would resolve against the process working directory, which has nothing to do
        // with the library. Reject before GetFullPath silently anchors it somewhere unintended.
        if (!Path.IsPathFullyQualified(targetPath))
        {
            throw new SecurityException($"Deletion rejected: '{targetPath}' is not a fully qualified path.");
        }

        var fullTargetPath = Path.GetFullPath(targetPath);

        // Spec §5 lists network/NAS drives as a non-goal, so a UNC target is never something this app
        // put in the library and never something it should be deleting.
        if (fullTargetPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new SecurityException($"Deletion rejected: '{targetPath}' is a network path, which is outside this app's scope.");
        }

        foreach (var root in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            var fullRoot = Path.GetFullPath(root);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                fullRoot += Path.DirectorySeparatorChar;
            }

            if (fullTargetPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                return fullTargetPath;
            }
        }

        throw new SecurityException(
            $"Deletion rejected: '{targetPath}' is outside every added source folder and pinned destination.");
    }

    // Implements spec §4.6: Path Safety - Non-throwing containment test. Callers use this to find the
    // few deletion targets that fall outside the managed roots and therefore need their recorded
    // database row consulted, without paying an exception per file for the common case.
    public static bool IsContainedInAny(string path, IEnumerable<string> roots)
    {
        if (string.IsNullOrWhiteSpace(path) || roots == null) return false;

        try
        {
            ValidateDeletionPath(path, roots);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Implements spec §4.4: Path Safety - Detects if a move operation crosses drive volumes
    public static bool IsCrossVolumeMove(string sourcePath, string destPath)
    {
        var sourceRoot = Path.GetPathRoot(Path.GetFullPath(sourcePath));
        var destRoot = Path.GetPathRoot(Path.GetFullPath(destPath));

        return !string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase);
    }
}
