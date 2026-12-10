namespace VideoSorter.Core.Services;

// Implements spec §4.4: Transfer Queue - Service handling chunked stream copies, temp-file safety, cancellation, and progress reporting
public class TransferQueueService
{
    private const int BufferSize = 65536; // 64KB chunk buffer

    // Minimum gap between in-flight progress reports. At 64KB a chunk, a 10GB file is 160,000
    // chunks; reporting each one marshals 160,000 callbacks onto the UI thread to move a progress
    // bar that cannot show more than a few dozen updates a second. Start and end are always sent.
    private const int ProgressIntervalMs = 100;

    // Implements spec §4.4: Transfer Queue - Safely copies file via temporary file, renaming on completion.
    /// <param name="allowOverwrite">
    /// True only when the user explicitly resolved a conflict at this destination as Overwrite
    /// (spec §4.4). Left false, an occupied destination fails the item rather than clobbering a file
    /// the user was never asked about - the destination may have been claimed after conflicts were
    /// resolved, by another application or by an earlier item in the same batch.
    /// </param>
    public static async Task CopyFileSafelyAsync(
        string sourcePath,
        string destPath,
        IProgress<TransferProgressReport>? progress = null,
        TransferProgressReport? currentReport = null,
        CancellationToken cancellationToken = default,
        bool allowOverwrite = false)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"Source file not found: '{sourcePath}'", sourcePath);

        if (!allowOverwrite && File.Exists(destPath))
        {
            throw new IOException(
                $"A file already exists at '{destPath}' and overwriting it was not authorised. "
                + "Re-run the operation and choose Overwrite or Auto-Rename for this file.");
        }

        var destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        var tempPath = destPath + $".tmp_{Guid.NewGuid():N}";

        try
        {
            var fileInfo = new FileInfo(sourcePath);
            long fileLength = fileInfo.Length;

            if (currentReport != null)
            {
                currentReport.CurrentFileTotalBytes = fileLength;
                currentReport.CurrentFileBytesTransferred = 0;
                progress?.Report(currentReport.Snapshot());
            }

            using (var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true))
            using (var tempStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
            {
                byte[] buffer = new byte[BufferSize];
                int bytesRead;
                long totalBytesRead = 0;
                long nextReportTicks = 0;

                while ((bytesRead = await sourceStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    await tempStream.WriteAsync(buffer, 0, bytesRead, cancellationToken).ConfigureAwait(false);
                    totalBytesRead += bytesRead;

                    if (currentReport != null)
                    {
                        // Byte counts accumulate every chunk; only the publishing is rate limited.
                        currentReport.CurrentFileBytesTransferred = totalBytesRead;
                        currentReport.OverallBytesTransferred += bytesRead;

                        long now = Environment.TickCount64;
                        if (progress != null && now >= nextReportTicks)
                        {
                            nextReportTicks = now + ProgressIntervalMs;
                            progress.Report(currentReport.Snapshot());
                        }
                    }
                }

                await tempStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            // Rename temp file to final destination name on success. One overwriting Move rather
            // than Delete-then-Move: the two-call form left a window in which the destination did
            // not exist at all, so a crash between them lost the original without producing the
            // replacement. Still refuses an unapproved destination, since overwrite stays false.
            File.Move(tempPath, destPath, overwrite: allowOverwrite);

            if (currentReport != null)
            {
                currentReport.CurrentFileBytesTransferred = fileLength;
                progress?.Report(currentReport.Snapshot());
            }
        }
        catch
        {
            // Always clean up temp file if copy failed or was cancelled
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    // Implements spec §4.4: Transfer Queue - Synchronous temp-file copy for the crash-recovery replay,
    // which runs before any progress surface exists. Carries the same guarantee as the async form: the
    // destination only ever appears complete. A plain File.Copy left a partial file behind when
    // recovery itself was interrupted, and the next resume reads a present destination as proof the
    // operation finished - so the truncated copy became the committed result. Spec §4.4, §4.6.
    public static void CopyFileAtomically(string sourcePath, string destPath, bool allowOverwrite = false)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"Source file not found: '{sourcePath}'", sourcePath);

        if (!allowOverwrite && File.Exists(destPath))
        {
            throw new IOException($"A file already exists at '{destPath}' and overwriting it was not authorised.");
        }

        var destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        var tempPath = destPath + $".tmp_{Guid.NewGuid():N}";

        try
        {
            File.Copy(sourcePath, tempPath, overwrite: false);
            File.Move(tempPath, destPath, overwrite: allowOverwrite);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    // Implements spec §4.4: Transfer Queue - Removes half-written transfer temp files left behind when
    // the process died mid-copy. The in-process cleanup above only runs when the copy's own catch
    // block does, so a hard crash strands the file until something sweeps for it. Spec §4.4, §6.
    public static int CleanUpAbandonedTempFiles(IEnumerable<string> folders)
    {
        if (folders == null) return 0;

        int removed = 0;
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;

            try
            {
                foreach (var stale in Directory.EnumerateFiles(folder, "*.tmp_*", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.Delete(stale);
                        removed++;
                    }
                    catch
                    {
                        // Still locked by a live transfer, or not ours to remove. Leave it.
                    }
                }
            }
            catch
            {
                // An unreadable folder is not worth failing start-up over.
            }
        }

        return removed;
    }
}
