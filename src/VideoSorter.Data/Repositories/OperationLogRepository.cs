using System.Data;
using Dapper;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §3: Data Model - Operation Log Repository using Dapper
public class OperationLogRepository : IOperationLogRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public OperationLogRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §3: Data Model - Creates an operation log entry with child items in a transaction
    public long CreateLog(OperationLogRecord record)
    {
        if (record == null || record.Header == null)
            throw new ArgumentNullException(nameof(record));

        using var connection = _connectionFactory.CreateConnection();
        using var transaction = connection.BeginTransaction();

        try
        {
            const string sqlHeader = @"
                INSERT INTO OperationLog (operation_type, timestamp, status)
                VALUES (@OperationType, @Timestamp, @Status);
                SELECT last_insert_rowid();";

            var pHeader = new DynamicParameters();
            pHeader.Add("OperationType", record.Header.OperationType);
            pHeader.Add("Timestamp", record.Header.Timestamp);
            pHeader.Add("Status", record.Header.Status);

            var logId = connection.ExecuteScalar<long>(sqlHeader, pHeader, transaction: transaction);

            record.Header.Id = logId;

            if (record.Entries != null && record.Entries.Count > 0)
            {
                const string sqlEntry = @"
                    INSERT INTO OperationLogEntries (operation_log_id, video_id, source_path, dest_path)
                    VALUES (@OperationLogId, @VideoId, @SourcePath, @DestPath);";

                foreach (var entry in record.Entries)
                {
                    entry.OperationLogId = logId;
                    var pEntry = new DynamicParameters();
                    pEntry.Add("OperationLogId", logId);
                    pEntry.Add("VideoId", entry.VideoId);
                    pEntry.Add("SourcePath", entry.SourcePath);
                    pEntry.Add("DestPath", entry.DestPath);

                    connection.Execute(sqlEntry, pEntry, transaction: transaction);
                }
            }

            transaction.Commit();
            return logId;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Implements spec §3: Data Model - Retrieves an operation log header by ID
    public OperationLogHeader? GetHeaderById(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT id AS Id, operation_type AS OperationType, timestamp AS Timestamp, status AS Status
            FROM OperationLog WHERE id = @Id;";
        var p = new DynamicParameters();
        p.Add("Id", id);
        return connection.QuerySingleOrDefault<OperationLogHeader>(sql, p);
    }

    // Implements spec §3: Data Model - Retrieves a full operation log record (header + entries) by ID
    public OperationLogRecord? GetRecordById(long id)
    {
        var header = GetHeaderById(id);
        if (header == null) return null;

        using var connection = _connectionFactory.CreateConnection();
        const string sqlEntries = @"
            SELECT id AS Id, operation_log_id AS OperationLogId, video_id AS VideoId, source_path AS SourcePath, dest_path AS DestPath
            FROM OperationLogEntries WHERE operation_log_id = @OperationLogId ORDER BY id;";
        
        var p = new DynamicParameters();
        p.Add("OperationLogId", id);
        var entries = connection.Query<OperationLogEntry>(sqlEntries, p).ToList();

        return new OperationLogRecord
        {
            Header = header,
            Entries = entries
        };
    }

    // Implements spec §3: Data Model - Retrieves all operation log headers
    public IEnumerable<OperationLogHeader> GetAllHeaders()
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT id AS Id, operation_type AS OperationType, timestamp AS Timestamp, status AS Status
            FROM OperationLog ORDER BY id DESC;";
        return connection.Query<OperationLogHeader>(sql);
    }

    // Implements spec §3: Data Model - Updates the status of an operation log
    public bool UpdateStatus(long id, string status)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "UPDATE OperationLog SET status = @Status WHERE id = @Id;";
        var p = new DynamicParameters();
        p.Add("Id", id);
        p.Add("Status", status);
        return connection.Execute(sql, p) > 0;
    }
}
