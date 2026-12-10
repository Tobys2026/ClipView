using System.Data;
using System.Linq;
using Microsoft.Data.Sqlite;
using Dapper;
using VideoSorter.Data;

namespace VideoSorter.Tests;

// Implements spec §3: Data Model - Migration Runner Unit Tests
public class MigrationRunnerTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;

    public MigrationRunnerTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_migration_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    [Fact]
    // Implements spec §3: Data Model - Tests that migration runner creates initial schema and all tables
    public void EnsureMigrated_CreatesSchemaVersionTableAndAllSpecTables()
    {
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();

        using var conn = _connectionFactory.CreateConnection();
        var tables = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='table';").ToList();

        Assert.Contains("schema_version", tables);
        Assert.Contains("SourceFolders", tables);
        Assert.Contains("Videos", tables);
        Assert.Contains("Tags", tables);
        Assert.Contains("VideoTags", tables);
        Assert.Contains("ThumbnailCache", tables);
        Assert.Contains("ScrubStrips", tables);
        Assert.Contains("OperationLog", tables);
        Assert.Contains("OperationLogEntries", tables);
        Assert.Contains("PinnedFolders", tables);
        Assert.Contains("Settings", tables);

        var version = conn.QuerySingle<int>("SELECT MAX(version) FROM schema_version;");
        Assert.Equal(7, version);

        // Migration 007's index is what makes DeleteByPathPrefix a range seek rather than a full
        // table scan; without it the query still returns correct rows, so only this asserts it.
        var indexes = conn.Query<string>("SELECT name FROM sqlite_master WHERE type = 'index';").ToList();
        Assert.Contains("idx_videos_path_nocase", indexes);
    }

    [Fact]
    // Implements spec §3: Data Model - Tests that migration runner is idempotent
    public void EnsureMigrated_IsIdempotent()
    {
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();
        runner.EnsureMigrated();

        using var conn = _connectionFactory.CreateConnection();
        var versionCount = conn.QuerySingle<int>("SELECT COUNT(*) FROM schema_version;");
        Assert.Equal(7, versionCount);
    }
}
