using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;

namespace VideoSorter.Media;


// Implements spec §6 & §7: Disk Cache Management and LRU Eviction Policy
public class MediaCacheManager
{
    private readonly IThumbnailCacheRepository _thumbnailCacheRepository;
    private readonly IScrubStripRepository _scrubStripRepository;
    private readonly string _cacheBaseDir;
    private readonly string _thumbnailsDir;
    private readonly string _scrubStripsDir;
    private readonly object _evictionLock = new();

    // Supplied by the composition root so the budget and usage queries can run as SQL aggregates.
    // This used to be obtained by reflecting for a private "_connectionFactory" field on the
    // thumbnail repository and invoking a method found by name: renaming that field would have
    // silently dropped the whole app onto the load-every-row fallback below, with no compile error
    // and no failing test. VideoSorter.Media does not reference VideoSorter.Data, so the factory
    // arrives as a plain BCL-typed delegate rather than as IDatabaseConnectionFactory.
    private readonly Func<System.Data.IDbConnection>? _connectionFactory;

    public const long DefaultMaxSizeBytes = 5L * 1024L * 1024L * 1024L; // 5 GB default cache limit per spec §6

    public MediaCacheManager(
        IThumbnailCacheRepository thumbnailCacheRepository,
        IScrubStripRepository scrubStripRepository,
        string? cacheBaseDir = null,
        Func<System.Data.IDbConnection>? connectionFactory = null)
    {
        _thumbnailCacheRepository = thumbnailCacheRepository ?? throw new ArgumentNullException(nameof(thumbnailCacheRepository));
        _scrubStripRepository = scrubStripRepository ?? throw new ArgumentNullException(nameof(scrubStripRepository));
        _connectionFactory = connectionFactory;

        string defaultBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoSorter", "cache");
        _cacheBaseDir = cacheBaseDir ?? defaultBase;

        _thumbnailsDir = Path.Combine(_cacheBaseDir, "thumbnails");
        _scrubStripsDir = Path.Combine(_cacheBaseDir, "scrubstrips");

        Directory.CreateDirectory(_thumbnailsDir);
        Directory.CreateDirectory(_scrubStripsDir);
    }

    public string ThumbnailsDirectory => _thumbnailsDir;
    public string ScrubStripsDirectory => _scrubStripsDir;

    // Implements spec §4.3: Generates deterministic cache key from file path, mtime, and size
    public static string GenerateCacheKey(string filePath, string dateModified, long sizeBytes)
    {
        return CacheKeyGenerator.GenerateCacheKey(filePath, dateModified, sizeBytes);
    }


    // Implements spec §7: Gets thumbnail path for cache key and touches LRU entry
    public string GetThumbnailPath(string cacheKey)
    {
        TouchCacheEntry(cacheKey);
        return ThumbnailPathFor(cacheKey);
    }

    // Implements spec §7: Resolves a thumbnail path without touching the LRU entry. The eviction,
    // clear and migrate passes delete or supersede the row and then need the path to remove the file
    // - going through GetThumbnailPath meant a read-back and re-upsert against a row that no longer
    // existed, per item. Evicting 20% of a large cache ran thousands of those.
    private string ThumbnailPathFor(string cacheKey) => Path.Combine(_thumbnailsDir, $"{cacheKey}.webp");

    // Implements spec §7: Gets scrub strip directory for cache key and touches LRU entry
    public string GetScrubStripDirectory(string cacheKey)
    {
        TouchCacheEntry(cacheKey);
        string dir = Path.Combine(_scrubStripsDir, cacheKey);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // Implements spec §7: Updates last_accessed timestamp for a cache key upon access
    public void TouchCacheEntry(string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheKey)) return;
        string now = DateTime.UtcNow.ToString("o");

        try
        {
            // Two UPDATEs in one round trip where a real database is available. The repository path
            // below reads each entry back and re-upserts the whole row to move a single timestamp
            // column - four round trips and two object materialisations per touch, on a call that
            // sits in the thumbnail read path.
            using var connection = TryCreateDbConnection();
            if (connection != null)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    "UPDATE ThumbnailCache SET last_accessed = @Now WHERE cache_key = @Key;" +
                    "UPDATE ScrubStrips SET last_accessed = @Now WHERE cache_key = @Key;";

                var nowParam = cmd.CreateParameter();
                nowParam.ParameterName = "@Now";
                nowParam.Value = now;
                cmd.Parameters.Add(nowParam);

                var keyParam = cmd.CreateParameter();
                keyParam.ParameterName = "@Key";
                keyParam.Value = cacheKey;
                cmd.Parameters.Add(keyParam);

                cmd.ExecuteNonQuery();
                return;
            }

            // In-memory repository mocks only.
            var thumbEntry = _thumbnailCacheRepository.GetByKey(cacheKey);
            if (thumbEntry != null)
            {
                thumbEntry.LastAccessed = now;
                _thumbnailCacheRepository.Upsert(thumbEntry);
            }

            var scrubEntry = _scrubStripRepository.GetByKey(cacheKey);
            if (scrubEntry != null)
            {
                scrubEntry.LastAccessed = now;
                _scrubStripRepository.Upsert(scrubEntry);
            }
        }
        catch
        {
            // Ignore touch exceptions during cache reads
        }
    }

    // Implements spec §7: Purges thumbnail and scrub-strip files and DB entries for a cache key
    public void EvictByKey(string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheKey)) return;

        try
        {
            _thumbnailCacheRepository.Delete(cacheKey);
            _scrubStripRepository.Delete(cacheKey);

            string thumbPath = Path.Combine(_thumbnailsDir, $"{cacheKey}.webp");
            if (File.Exists(thumbPath))
            {
                try { File.Delete(thumbPath); } catch { }
            }

            string scrubDir = Path.Combine(_scrubStripsDir, cacheKey);
            if (Directory.Exists(scrubDir))
            {
                try { Directory.Delete(scrubDir, true); } catch { }
            }
        }
        catch { }
    }

    // Implements spec §7: Purges thumbnail and scrub-strip entries for a specific file path
    public void EvictByPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;

        using var connection = TryCreateDbConnection();
        if (connection != null)
        {
            try
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT cache_key FROM ThumbnailCache WHERE file_path = @Path UNION SELECT cache_key FROM ScrubStrips WHERE file_path = @Path;";
                var param = cmd.CreateParameter();
                param.ParameterName = "@Path";
                param.Value = filePath;
                cmd.Parameters.Add(param);

                var keys = new List<string>();
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) keys.Add(reader.GetString(0));
                }
                foreach (var key in keys) EvictByKey(key);
            }
            catch { }
        }
    }

    // Implements spec §4.6: Migrates cache database entries and disk assets when a video is renamed
    public void MigrateCache(string sourcePath, string destPath, string dateModified, long sizeBytes)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destPath)) return;

        string oldKey = GenerateCacheKey(sourcePath, dateModified, sizeBytes);
        string newKey = GenerateCacheKey(destPath, dateModified, sizeBytes);
        if (string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase)) return;

        // 1. Migrate Thumbnail disk file & DB record. Neither key is touched for LRU: the old row is
        //    about to be deleted and the new one is written with a fresh last_accessed below.
        string oldThumbPath = ThumbnailPathFor(oldKey);
        string newThumbPath = ThumbnailPathFor(newKey);
        if (File.Exists(oldThumbPath))
        {
            try
            {
                if (File.Exists(newThumbPath)) File.Delete(newThumbPath);
                File.Move(oldThumbPath, newThumbPath);
            }
            catch { }
        }

        var oldThumbEntry = _thumbnailCacheRepository.GetByKey(oldKey);
        _thumbnailCacheRepository.Delete(oldKey);
        if (oldThumbEntry != null)
        {
            _thumbnailCacheRepository.Upsert(new ThumbnailCacheEntry
            {
                CacheKey = newKey,
                FilePath = destPath,
                LastAccessed = DateTime.UtcNow.ToString("o"),
                SizeBytes = oldThumbEntry.SizeBytes
            });
        }

        // 2. Migrate Scrub Strip directory & DB record
        string oldScrubDir = Path.Combine(_scrubStripsDir, oldKey);
        string newScrubDir = Path.Combine(_scrubStripsDir, newKey);
        if (Directory.Exists(oldScrubDir))
        {
            try
            {
                if (Directory.Exists(newScrubDir)) Directory.Delete(newScrubDir, true);
                Directory.Move(oldScrubDir, newScrubDir);
            }
            catch { }
        }

        var oldScrubEntry = _scrubStripRepository.GetByKey(oldKey);
        _scrubStripRepository.Delete(oldKey);
        if (oldScrubEntry != null)
        {
            _scrubStripRepository.Upsert(new ScrubStripEntry
            {
                CacheKey = newKey,
                FilePath = destPath,
                FrameCount = oldScrubEntry.FrameCount,
                LastAccessed = DateTime.UtcNow.ToString("o"),
                SizeBytes = oldScrubEntry.SizeBytes
            });
        }
    }

    // Implements spec §7: Records thumbnail entry in cache repository and checks budget eviction
    public void SaveThumbnailMetadata(string cacheKey, string filePath, long sizeBytes, long maxCacheSizeBytes = DefaultMaxSizeBytes)
    {
        var entry = new ThumbnailCacheEntry
        {
            CacheKey = cacheKey,
            FilePath = filePath,
            LastAccessed = DateTime.UtcNow.ToString("o"),
            SizeBytes = sizeBytes
        };
        _thumbnailCacheRepository.Upsert(entry);
        NoteCacheWrite(sizeBytes, maxCacheSizeBytes);
    }

    // Implements spec §7: Records scrub strip entry in cache repository and checks budget eviction
    public void SaveScrubStripMetadata(string cacheKey, string filePath, int frameCount, long sizeBytes, long maxCacheSizeBytes = DefaultMaxSizeBytes)
    {
        var entry = new ScrubStripEntry
        {
            CacheKey = cacheKey,
            FilePath = filePath,
            FrameCount = frameCount,
            LastAccessed = DateTime.UtcNow.ToString("o"),
            SizeBytes = sizeBytes
        };
        _scrubStripRepository.Upsert(entry);
        NoteCacheWrite(sizeBytes, maxCacheSizeBytes);
    }

    // Implements spec §6 & §7: Accumulates newly written cache bytes and only runs the full budget
    // check once enough has been written to matter. The check is two SUM() aggregates over the whole
    // cache; running it per saved thumbnail made the probe pass pay for a full-table scan per file,
    // and no single thumbnail can take a multi-gigabyte cache from under budget to over it.
    private long _bytesSinceBudgetCheck;
    private const long BudgetCheckIntervalBytes = 64L * 1024L * 1024L;

    private void NoteCacheWrite(long sizeBytes, long maxCacheSizeBytes)
    {
        long accumulated = System.Threading.Interlocked.Add(ref _bytesSinceBudgetCheck, Math.Max(0, sizeBytes));
        if (accumulated < BudgetCheckIntervalBytes)
        {
            return;
        }

        System.Threading.Interlocked.Exchange(ref _bytesSinceBudgetCheck, 0);
        EnsureCacheBudget(maxCacheSizeBytes);
    }

    // Verifies that a target file or folder path is strictly contained within expected parent directory
    public static bool IsPathContained(string targetPath, string parentDir)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrWhiteSpace(parentDir))
            return false;

        try
        {
            string fullParent = Path.GetFullPath(parentDir);
            if (!fullParent.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) &&
                !fullParent.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                fullParent += Path.DirectorySeparatorChar;
            }

            string fullTarget = Path.GetFullPath(targetPath);
            return fullTarget.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // Implements spec §6: Opens a cache-database connection when the composition root supplied a
    // factory. Returns null for in-memory repository mocks, which drive the enumeration fallbacks.
    private System.Data.IDbConnection? TryCreateDbConnection()
    {
        if (_connectionFactory == null) return null;

        try
        {
            return _connectionFactory();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not open a cache database connection; falling back to repository enumeration.");
            return null;
        }
    }

    // Implements spec §6 & §4.11: Shared cache budget eviction — evicts least-recently-accessed 20% chunks until size fits budget
    public void EnsureCacheBudget(long maxSizeBytes = DefaultMaxSizeBytes)
    {
        lock (_evictionLock)
        {
            // EvictCandidates swallows delete failures, so a permanently locked cache file used to
            // leave this loop spinning forever while holding _evictionLock — which the UI thread
            // also takes in GetCurrentCacheSizeBytes, so the whole app hung. Bail out as soon as a
            // pass stops making progress, and cap the passes regardless.
            const int MaxEvictionPasses = 32;
            long previousTotalBytes = long.MaxValue;

            for (int pass = 0; pass < MaxEvictionPasses; pass++)
            {
                using var connection = TryCreateDbConnection();
                if (connection != null)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT (SELECT IFNULL(SUM(size_bytes), 0) FROM ThumbnailCache) + (SELECT IFNULL(SUM(size_bytes), 0) FROM ScrubStrips);";
                    long totalBytes = Convert.ToInt64(cmd.ExecuteScalar());

                    if (totalBytes <= maxSizeBytes) break;

                    if (totalBytes >= previousTotalBytes)
                    {
                        Serilog.Log.Warning("Cache eviction made no progress at {TotalBytes} bytes against a {MaxBytes} byte budget; cache files are likely locked", totalBytes, maxSizeBytes);
                        break;
                    }
                    previousTotalBytes = totalBytes;

                    cmd.CommandText = "SELECT (SELECT COUNT(*) FROM ThumbnailCache) + (SELECT COUNT(*) FROM ScrubStrips);";
                    int totalCount = Convert.ToInt32(cmd.ExecuteScalar());
                    if (totalCount == 0) break;

                    int evictCount = (int)Math.Ceiling(totalCount * 0.20);
                    if (evictCount <= 0) evictCount = 1;

                    // Parameterised rather than concatenated: evictCount is an int and so not
                    // injectable, but the project rule is that no SQL is built by concatenation.
                    cmd.CommandText = @"
                        SELECT cache_key, last_accessed, 0 AS is_scrub FROM ThumbnailCache
                        UNION ALL
                        SELECT cache_key, last_accessed, 1 AS is_scrub FROM ScrubStrips
                        ORDER BY last_accessed ASC
                        LIMIT @evictCount;";

                    var limitParam = cmd.CreateParameter();
                    limitParam.ParameterName = "@evictCount";
                    limitParam.Value = evictCount;
                    cmd.Parameters.Add(limitParam);

                    var toEvict = new List<(string Key, bool IsScrub)>();
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string key = reader.GetString(0);
                            bool isScrub = reader.GetInt32(2) == 1;
                            toEvict.Add((key, isScrub));
                        }
                    }

                    if (toEvict.Count == 0) break;
                    EvictCandidates(toEvict);
                }
                else
                {
                    // Fallback for memory mocks in unit tests
                    var thumbnails = _thumbnailCacheRepository.GetAll().ToList();
                    var scrubStrips = _scrubStripRepository.GetAll().ToList();

                    long totalThumbnailsBytes = thumbnails.Sum(t => t.SizeBytes);
                    long totalScrubBytes = scrubStrips.Sum(s => s.SizeBytes);
                    long totalBytes = totalThumbnailsBytes + totalScrubBytes;

                    if (totalBytes <= maxSizeBytes || (thumbnails.Count == 0 && scrubStrips.Count == 0)) break;

                    if (totalBytes >= previousTotalBytes) break;
                    previousTotalBytes = totalBytes;

                    var candidates = thumbnails
                        .Select(t => (
                            Key: t.CacheKey,
                            LastAccessed: DateTime.TryParse(t.LastAccessed, out var dt) ? dt : DateTime.MinValue,
                            IsScrub: false
                        ))
                        .Concat(scrubStrips.Select(s => (
                            Key: s.CacheKey,
                            LastAccessed: DateTime.TryParse(s.LastAccessed, out var dt) ? dt : DateTime.MinValue,
                            IsScrub: true
                        )))
                        .OrderBy(x => x.LastAccessed)
                        .ToList();

                    int evictCount = (int)Math.Ceiling(candidates.Count * 0.20);
                    if (evictCount <= 0) evictCount = 1;

                    var toEvict = candidates.Take(evictCount).Select(c => (Key: c.Key, IsScrub: c.IsScrub)).ToList();
                    EvictCandidates(toEvict);
                }
            }
        }
    }

    private void EvictCandidates(IEnumerable<(string Key, bool IsScrub)> toEvict)
    {
        foreach (var item in toEvict)
        {
            try
            {
                if (item.IsScrub)
                {
                    _scrubStripRepository.Delete(item.Key);
                    string scrubDir = Path.Combine(_scrubStripsDir, item.Key);
                    if (!IsPathContained(scrubDir, _scrubStripsDir))
                    {
                        Serilog.Log.Warning("Path traversal attempt rejected for scrub strip key '{Key}': resolved path '{Path}' is outside scrub strips directory '{Dir}'", item.Key, scrubDir, _scrubStripsDir);
                        continue;
                    }

                    if (Directory.Exists(scrubDir))
                    {
                        Directory.Delete(scrubDir, true);
                    }
                }
                else
                {
                    _thumbnailCacheRepository.Delete(item.Key);
                    string thumbPath = ThumbnailPathFor(item.Key);
                    if (!IsPathContained(thumbPath, _thumbnailsDir))
                    {
                        Serilog.Log.Warning("Path traversal attempt rejected for thumbnail key '{Key}': resolved path '{Path}' is outside thumbnails directory '{Dir}'", item.Key, thumbPath, _thumbnailsDir);
                        continue;
                    }

                    if (File.Exists(thumbPath))
                    {
                        File.Delete(thumbPath);
                    }
                }
            }
            catch
            {
                // Ignore transient file lock issues during eviction
            }
        }
    }

    // Implements spec §4.11: Gets total current size of thumbnail and scrub-strip caches in bytes.
    // Answered by one SUM aggregate where a real database is available. Materialising every cache
    // row to add up a single column meant the Settings dialog pulled tens of thousands of rows into
    // memory on the UI thread, while holding the lock the eviction pass needs.
    public long GetCurrentCacheSizeBytes()
    {
        lock (_evictionLock)
        {
            using var connection = TryCreateDbConnection();
            if (connection != null)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT (SELECT IFNULL(SUM(size_bytes), 0) FROM ThumbnailCache) + (SELECT IFNULL(SUM(size_bytes), 0) FROM ScrubStrips);";
                return Convert.ToInt64(cmd.ExecuteScalar());
            }

            // In-memory repository mocks only.
            long thumbBytes = _thumbnailCacheRepository.GetAll().Sum(t => t.SizeBytes);
            long scrubBytes = _scrubStripRepository.GetAll().Sum(s => s.SizeBytes);
            return thumbBytes + scrubBytes;
        }
    }

    // Implements spec §4.11: Manually clears all cached thumbnails and scrub-strip frames
    public void ClearAllCache()
    {
        lock (_evictionLock)
        {
            _thumbnailCacheRepository.DeleteAll();
            if (Directory.Exists(_thumbnailsDir))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(_thumbnailsDir))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
                catch { }
            }

            _scrubStripRepository.DeleteAll();
            if (Directory.Exists(_scrubStripsDir))
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(_scrubStripsDir))
                    {
                        try { Directory.Delete(dir, true); } catch { }
                    }
                }
                catch { }
            }
        }
    }
}
