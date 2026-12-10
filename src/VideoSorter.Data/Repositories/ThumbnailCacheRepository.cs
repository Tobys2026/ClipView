using System.Data;
using Dapper;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §3: Data Model - Thumbnail Cache Repository using Dapper
public class ThumbnailCacheRepository : IThumbnailCacheRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public ThumbnailCacheRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §3: Data Model - Upserts a thumbnail cache entry
    public bool Upsert(ThumbnailCacheEntry entry)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            INSERT INTO ThumbnailCache (cache_key, file_path, last_accessed, size_bytes)
            VALUES (@CacheKey, @FilePath, @LastAccessed, @SizeBytes)
            ON CONFLICT(cache_key) DO UPDATE SET
                file_path = excluded.file_path,
                last_accessed = excluded.last_accessed,
                size_bytes = excluded.size_bytes;";
        return connection.Execute(sql, entry) > 0;
    }

    // Implements spec §3: Data Model - Gets a thumbnail cache entry by cache key
    public ThumbnailCacheEntry? GetByKey(string cacheKey)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT cache_key AS CacheKey, file_path AS FilePath, last_accessed AS LastAccessed, size_bytes AS SizeBytes
            FROM ThumbnailCache WHERE cache_key = @CacheKey;";
        return connection.QuerySingleOrDefault<ThumbnailCacheEntry>(sql, new { CacheKey = cacheKey });
    }

    // Implements spec §3: Data Model - Retrieves all thumbnail cache entries
    public IEnumerable<ThumbnailCacheEntry> GetAll()
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT cache_key AS CacheKey, file_path AS FilePath, last_accessed AS LastAccessed, size_bytes AS SizeBytes
            FROM ThumbnailCache;";
        return connection.Query<ThumbnailCacheEntry>(sql);
    }

    // Implements spec §3: Data Model - Deletes a thumbnail cache entry by key
    public bool Delete(string cacheKey)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "DELETE FROM ThumbnailCache WHERE cache_key = @CacheKey;";
        return connection.Execute(sql, new { CacheKey = cacheKey }) > 0;
    }

    // Implements spec §3: Data Model - Clears all thumbnail cache entries in one statement
    public void DeleteAll()
    {
        using var connection = _connectionFactory.CreateConnection();
        connection.Execute("DELETE FROM ThumbnailCache;");
    }
}
