using System.Data;
using Dapper;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §3: Data Model - Scrub Strip Cache Repository using Dapper
public class ScrubStripRepository : IScrubStripRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public ScrubStripRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §3: Data Model - Upserts a scrub strip cache entry
    public bool Upsert(ScrubStripEntry entry)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            INSERT INTO ScrubStrips (cache_key, file_path, frame_count, last_accessed, size_bytes)
            VALUES (@CacheKey, @FilePath, @FrameCount, @LastAccessed, @SizeBytes)
            ON CONFLICT(cache_key) DO UPDATE SET
                file_path = excluded.file_path,
                frame_count = excluded.frame_count,
                last_accessed = excluded.last_accessed,
                size_bytes = excluded.size_bytes;";
        return connection.Execute(sql, entry) > 0;
    }

    // Implements spec §3: Data Model - Gets a scrub strip entry by key
    public ScrubStripEntry? GetByKey(string cacheKey)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT cache_key AS CacheKey, file_path AS FilePath, frame_count AS FrameCount, last_accessed AS LastAccessed, size_bytes AS SizeBytes
            FROM ScrubStrips WHERE cache_key = @CacheKey;";
        return connection.QuerySingleOrDefault<ScrubStripEntry>(sql, new { CacheKey = cacheKey });
    }

    // Implements spec §3: Data Model - Retrieves all scrub strip entries
    public IEnumerable<ScrubStripEntry> GetAll()
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT cache_key AS CacheKey, file_path AS FilePath, frame_count AS FrameCount, last_accessed AS LastAccessed, size_bytes AS SizeBytes
            FROM ScrubStrips;";
        return connection.Query<ScrubStripEntry>(sql);
    }

    // Implements spec §3: Data Model - Deletes a scrub strip entry by key
    public bool Delete(string cacheKey)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "DELETE FROM ScrubStrips WHERE cache_key = @CacheKey;";
        return connection.Execute(sql, new { CacheKey = cacheKey }) > 0;
    }

    // Implements spec §3: Data Model - Clears all scrub strip cache entries in one statement
    public void DeleteAll()
    {
        using var connection = _connectionFactory.CreateConnection();
        connection.Execute("DELETE FROM ScrubStrips;");
    }
}
