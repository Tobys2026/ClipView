using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Models;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using VideoSorter.Media;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.11: Settings Panel Unit & Integration Tests
public class SettingsTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _cacheDir;
    private readonly DatabaseConnectionFactory _connectionFactory;

    public SettingsTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_settings_{Guid.NewGuid()}.db");
        _cacheDir = Path.Combine(Path.GetTempPath(), $"videosorter_test_cache_{Guid.NewGuid()}");

        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
        if (Directory.Exists(_cacheDir))
        {
            try { Directory.Delete(_cacheDir, true); } catch { }
        }
    }

    [Fact]
    // Implements spec §4.11: Tests DefaultFileOperation persistence in SQLite
    public void Settings_DefaultFileOperation_PersistsInSqlite()
    {
        var settingsRepo = new SettingsRepository(_connectionFactory);

        // Default when key does not exist
        Assert.Equal("move", settingsRepo.GetSetting("DefaultFileOperation", "move"));

        // Save new setting
        settingsRepo.SetSetting("DefaultFileOperation", "copy");
        Assert.Equal("copy", settingsRepo.GetSetting("DefaultFileOperation", "move"));

        settingsRepo.SetSetting("DefaultFileOperation", "move");
        Assert.Equal("move", settingsRepo.GetSetting("DefaultFileOperation", "move"));
    }

    [Fact]
    // Implements spec §4.11: Tests permanent_delete setting persistence in SQLite
    public void Settings_PermanentDelete_PersistsInSqlite()
    {
        var settingsRepo = new SettingsRepository(_connectionFactory);

        // Default when key does not exist
        Assert.Equal("false", settingsRepo.GetSetting("permanent_delete", "false"));

        // Save true
        settingsRepo.SetSetting("permanent_delete", "true");
        Assert.Equal("true", settingsRepo.GetSetting("permanent_delete", "false"));
    }

    [Fact]
    // Implements spec §4.11: Lowering cache limit triggers immediate LRU eviction
    public void Settings_LoweringCacheLimit_TriggersImmediateEviction()
    {
        var thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        var scrubRepo = new ScrubStripRepository(_connectionFactory);
        var cacheManager = new MediaCacheManager(thumbRepo, scrubRepo, _cacheDir);

        // Insert 3 thumbnails (100 MB each = 300 MB total)
        long thumbSizeBytes = 100L * 1024L * 1024L;
        for (int i = 1; i <= 3; i++)
        {
            string key = $"key{i}";
            string path = cacheManager.GetThumbnailPath(key);
            File.WriteAllBytes(path, new byte[1024]); // Write small dummy file

            cacheManager.SaveThumbnailMetadata(key, path, thumbSizeBytes, maxCacheSizeBytes: 1L * 1024L * 1024L * 1024L);
        }

        Assert.Equal(300L * 1024L * 1024L, cacheManager.GetCurrentCacheSizeBytes());

        // Lower limit to 150 MB -> must trigger immediate eviction down to <= 150 MB
        long lowerLimitBytes = 150L * 1024L * 1024L;
        cacheManager.EnsureCacheBudget(lowerLimitBytes);

        long newSize = cacheManager.GetCurrentCacheSizeBytes();
        Assert.True(newSize <= lowerLimitBytes);
    }

    [Fact]
    // Implements spec §4.11: Manual clear cache removes all cached disk assets and DB records
    public void Settings_ClearCache_RemovesCachedFilesAndDbRecords()
    {
        var thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        var scrubRepo = new ScrubStripRepository(_connectionFactory);
        var cacheManager = new MediaCacheManager(thumbRepo, scrubRepo, _cacheDir);

        string key = "clear_test_key";
        string path = cacheManager.GetThumbnailPath(key);
        File.WriteAllBytes(path, new byte[1024]);

        cacheManager.SaveThumbnailMetadata(key, path, 1024);
        Assert.True(cacheManager.GetCurrentCacheSizeBytes() > 0);

        cacheManager.ClearAllCache();

        Assert.Equal(0, cacheManager.GetCurrentCacheSizeBytes());
        Assert.False(File.Exists(path));
    }

    [Fact]
    // Implements spec §4.11 & §4.7: Tests managing preset and custom tag palette
    public void Settings_TagPalette_AddEditDelete_PersistsInSqlite()
    {
        var tagRepo = new TagRepository(_connectionFactory);

        // Add tag
        var newTag = new Tag { Name = "Favorites", Color = "Yellow", IsPreset = true };
        long tagId = tagRepo.AddTag(newTag);
        Assert.True(tagId > 0);

        // Update tag
        var saved = tagRepo.GetTagById(tagId);
        Assert.NotNull(saved);
        saved.Name = "Super Favorites";
        saved.Color = "#FFD700";
        tagRepo.UpdateTag(saved);

        var updated = tagRepo.GetTagById(tagId);
        Assert.NotNull(updated);
        Assert.Equal("Super Favorites", updated.Name);
        Assert.Equal("#FFD700", updated.Color);

        // Delete tag
        tagRepo.DeleteTag(tagId);
        Assert.Null(tagRepo.GetTagById(tagId));
    }

    [Fact]
    // Implements spec §6 & §4.11: Path traversal validation prevents eviction from deleting files outside cache directory
    public void Settings_EnsureCacheBudget_RejectsPathTraversalKeys_WithoutDeletingOutsideFiles()
    {
        var thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        var scrubRepo = new ScrubStripRepository(_connectionFactory);
        var cacheManager = new MediaCacheManager(thumbRepo, scrubRepo, _cacheDir);

        string outsideFile = Path.Combine(_cacheDir, "..", "outside_secret.txt");
        File.WriteAllText(outsideFile, "secret_data");

        try
        {
            // Insert malformed key with traversal tokens resolving to outsideFile
            string malformedKey = "../../outside_secret";
            thumbRepo.Upsert(new VideoSorter.Core.Models.ThumbnailCacheEntry
            {
                CacheKey = malformedKey,
                FilePath = outsideFile,
                LastAccessed = DateTime.UtcNow.AddHours(-1).ToString("o"),
                SizeBytes = 200L * 1024L * 1024L
            });

            // Trigger budget eviction down to 50 MB (must attempt eviction of malformed entry)
            cacheManager.EnsureCacheBudget(50L * 1024L * 1024L);

            // Deletion outside cache directory must be rejected and outside file must remain intact
            Assert.True(File.Exists(outsideFile), "Outside file must not be deleted by path-traversal cache key eviction");
        }
        finally
        {
            if (File.Exists(outsideFile)) File.Delete(outsideFile);
        }
    }

    [Fact]
    // Implements spec §4.11: Path traversal validation prevents ClearAllCache from deleting directories outside scrub strips cache
    public void Settings_ClearAllCache_RejectsPathTraversalKeys_WithoutDeletingOutsideFiles()
    {
        var thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        var scrubRepo = new ScrubStripRepository(_connectionFactory);
        var cacheManager = new MediaCacheManager(thumbRepo, scrubRepo, _cacheDir);

        string outsideDir = Path.Combine(_cacheDir, "..", "outside_folder");
        Directory.CreateDirectory(outsideDir);
        string outsideFile = Path.Combine(outsideDir, "data.txt");
        File.WriteAllText(outsideFile, "important_data");

        try
        {
            // Insert malformed scrub strip key with traversal tokens
            string malformedKey = "../../outside_folder";
            scrubRepo.Upsert(new VideoSorter.Core.Models.ScrubStripEntry
            {
                CacheKey = malformedKey,
                FilePath = outsideDir,
                FrameCount = 5,
                LastAccessed = DateTime.UtcNow.AddHours(-1).ToString("o"),
                SizeBytes = 1024
            });

            cacheManager.ClearAllCache();

            // Directory and file outside cache must remain untouched
            Assert.True(Directory.Exists(outsideDir), "Outside directory must not be deleted by path-traversal cache key clear");
            Assert.True(File.Exists(outsideFile), "Outside file must not be deleted by path-traversal cache key clear");
        }
        finally
        {
            if (Directory.Exists(outsideDir)) Directory.Delete(outsideDir, true);
        }
    }

    [Fact]
    // Implements spec §4.11: Tests GPU acceleration default and persistence in SQLite
    public void Settings_GpuAcceleration_DefaultsToEnabled_AndPersists()
    {
        var settingsRepo = new SettingsRepository(_connectionFactory);

        // Default value when key does not exist should be "true" (enabled)
        Assert.Equal("true", settingsRepo.GetSetting("gpu_acceleration_enabled", "true"));

        // Persist disabled
        settingsRepo.SetSetting("gpu_acceleration_enabled", "false");
        Assert.Equal("false", settingsRepo.GetSetting("gpu_acceleration_enabled", "true"));

        // Re-enable
        settingsRepo.SetSetting("gpu_acceleration_enabled", "true");
        Assert.Equal("true", settingsRepo.GetSetting("gpu_acceleration_enabled", "true"));
    }

    [Fact]
    // Implements spec §4.11: Tests GPU decoding mode default and persistence in SQLite
    public void Settings_GpuDecodingMode_DefaultsToAny_AndPersists()
    {
        var settingsRepo = new SettingsRepository(_connectionFactory);

        // Default value when key does not exist should be "any"
        Assert.Equal("any", settingsRepo.GetSetting("gpu_decoding_mode", "any"));

        // Persist specific decoder mode
        settingsRepo.SetSetting("gpu_decoding_mode", "d3d11va");
        Assert.Equal("d3d11va", settingsRepo.GetSetting("gpu_decoding_mode", "any"));

        settingsRepo.SetSetting("gpu_decoding_mode", "dxva2");
        Assert.Equal("dxva2", settingsRepo.GetSetting("gpu_decoding_mode", "any"));
    }
}
