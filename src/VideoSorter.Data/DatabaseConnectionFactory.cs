using System.Data;
using Microsoft.Data.Sqlite;

namespace VideoSorter.Data;

// Implements spec §3: Data Model - Database Connection Factory
public interface IDatabaseConnectionFactory
{
    IDbConnection CreateConnection();
    string ConnectionString { get; }
}

// Implements spec §3: Data Model - SQLite Database Connection Factory
public class DatabaseConnectionFactory : IDatabaseConnectionFactory
{
    public string ConnectionString { get; }

    public DatabaseConnectionFactory(string? dbPath = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var folder = Path.Combine(localAppData, "VideoSorter");
            Directory.CreateDirectory(folder);
            dbPath = Path.Combine(folder, "library.db");
        }
        else if (dbPath != ":memory:" && !dbPath.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            var folder = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }
        }

        ConnectionString = dbPath.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase) || dbPath == ":memory:"
            ? dbPath
            : $"Data Source={dbPath}";
    }

    // journal_mode is a persistent property of the database file, so it only needs setting once
    // per factory rather than on every connection open.
    private bool _journalModeConfigured;
    private readonly object _journalModeLock = new();

    public IDbConnection CreateConnection()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        lock (_journalModeLock)
        {
            if (!_journalModeConfigured)
            {
                if (!ConnectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
                {
                    // WAL lets the UI thread keep reading while the probe pass, folder watcher and
                    // reconciliation scan write concurrently. Under the default rollback journal those
                    // writers take a whole-database lock and the UI stalls until they finish.
                    using var walCmd = connection.CreateCommand();
                    walCmd.CommandText = "PRAGMA journal_mode = WAL;";
                    walCmd.ExecuteNonQuery();
                }
                _journalModeConfigured = true;
            }
        }

        // Per-connection settings, batched into one round trip:
        //  - foreign_keys: SQLite defaults this off and it is not persisted.
        //  - busy_timeout: wait out a concurrent writer instead of throwing SQLITE_BUSY immediately.
        //  - synchronous=NORMAL: the safe pairing with WAL; full fsync per commit is not needed.
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
        cmd.ExecuteNonQuery();

        return connection;
    }
}
