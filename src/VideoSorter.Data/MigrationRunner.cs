using System.Data;
using System.Reflection;
using Dapper;

namespace VideoSorter.Data;

// Implements spec §3: Data Model - Custom Schema Migration Runner
public class MigrationRunner
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public MigrationRunner(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §3: Data Model - Ensures all pending migrations are applied
    public void EnsureMigrated()
    {
        using var connection = _connectionFactory.CreateConnection();
        
        // Ensure schema_version table exists
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS schema_version (
                version INTEGER PRIMARY KEY,
                applied_at TEXT NOT NULL
            );
        ");

        var currentVersion = connection.QuerySingleOrDefault<int>("SELECT COALESCE(MAX(version), 0) FROM schema_version;");

        var migrations = GetEmbeddedMigrations();

        // A migration that throws leaves the app crashing at startup, and every subsequent launch
        // retries the same failing migration - an install with no way back. Snapshot the library
        // first so a bad upgrade is recoverable by hand.
        //
        // currentVersion == 0 means no migration has ever been recorded, so this is a first run and
        // there is no user data to protect. Opening the connection has already created an empty
        // file on disk by that point, so the File.Exists check inside the backup is not enough on
        // its own - without this guard every fresh install left a pointless library.db.v0.bak.
        if (currentVersion > 0 && migrations.Any(m => m.Version > currentVersion))
        {
            BackupBeforeMigrating(connection, currentVersion);
        }

        foreach (var (version, name, sql) in migrations.OrderBy(m => m.Version))
        {
            if (version > currentVersion)
            {
                using var transaction = connection.BeginTransaction();
                try
                {
                    connection.Execute(sql, transaction: transaction);
                    connection.Execute(
                        "INSERT INTO schema_version (version, applied_at) VALUES (@Version, @AppliedAt);",
                        new { Version = version, AppliedAt = DateTime.UtcNow.ToString("o") },
                        transaction: transaction
                    );
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }
    }

    // Implements spec §3: Data Model - Snapshots the library file before pending migrations run.
    // Uses VACUUM INTO rather than a file copy: under WAL the .db file on its own is not a
    // consistent snapshot, because recent commits still live in the -wal sidecar.
    private void BackupBeforeMigrating(IDbConnection connection, int currentVersion)
    {
        string? dbPath = TryGetDatabaseFilePath();
        if (dbPath == null || !File.Exists(dbPath))
        {
            // In-memory or brand-new database: there is nothing to lose yet.
            return;
        }

        // One backup per schema version rather than per launch, so this cannot grow without bound.
        string backupPath = $"{dbPath}.v{currentVersion}.bak";

        try
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }

            using var cmd = connection.CreateCommand();
            // VACUUM INTO takes a literal, not a bound parameter, so the path is escaped by
            // doubling single quotes rather than concatenated raw.
            cmd.CommandText = $"VACUUM INTO '{backupPath.Replace("'", "''")}';";
            cmd.ExecuteNonQuery();

            Serilog.Log.Information(
                "Backed up library at schema v{Version} to {BackupPath} before migrating.",
                currentVersion, backupPath);
        }
        catch (Exception ex)
        {
            // Deliberately not fatal: the user's data is still intact at this point, and refusing
            // to start because a backup failed is a worse outcome than migrating without one.
            Serilog.Log.Warning(ex,
                "Could not back up the library to {BackupPath} before migrating; continuing.",
                backupPath);
        }
    }

    // Implements spec §3: Data Model - Extracts the on-disk file path from the connection string,
    // or null when the database is in-memory.
    private string? TryGetDatabaseFilePath()
    {
        try
        {
            var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(_connectionFactory.ConnectionString);
            string source = builder.DataSource;
            if (string.IsNullOrWhiteSpace(source)
                || source.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
                || builder.Mode == Microsoft.Data.Sqlite.SqliteOpenMode.Memory)
            {
                return null;
            }
            return Path.GetFullPath(source);
        }
        catch
        {
            return null;
        }
    }

    private static List<(int Version, string Name, string Sql)> GetEmbeddedMigrations()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        var resourceNames = assembly.GetManifestResourceNames()
            .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));

        var list = new List<(int Version, string Name, string Sql)>();

        foreach (var resourceName in resourceNames)
        {
            var fileName = resourceName.Split('.').Reverse().Skip(1).First(); // e.g. "001_InitialSchema"
            var parts = fileName.Split('_');
            if (parts.Length > 0 && int.TryParse(parts[0], out var version))
            {
                using var stream = assembly.GetManifestResourceStream(resourceName);
                if (stream != null)
                {
                    using var reader = new StreamReader(stream);
                    var sql = reader.ReadToEnd();
                    list.Add((version, fileName, sql));
                }
            }
        }

        return list;
    }
}
