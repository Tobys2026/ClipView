using System.Data;
using Dapper;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §3: Data Model - SourceFolder Repository using Dapper
public class SourceFolderRepository : ISourceFolderRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public SourceFolderRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §3: Data Model - Inserts a new source folder
    public long Add(SourceFolder folder)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            INSERT INTO SourceFolders (path, added_date)
            VALUES (@Path, @AddedDate);
            SELECT last_insert_rowid();";
        
        folder.Id = connection.ExecuteScalar<long>(sql, new { folder.Path, folder.AddedDate });
        return folder.Id;
    }

    // Implements spec §3: Data Model - Retrieves a source folder by ID
    public SourceFolder? GetById(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "SELECT id AS Id, path AS Path, added_date AS AddedDate FROM SourceFolders WHERE id = @Id;";
        return connection.QuerySingleOrDefault<SourceFolder>(sql, new { Id = id });
    }

    // Implements spec §3: Data Model - Retrieves a source folder by path
    public SourceFolder? GetByPath(string path)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "SELECT id AS Id, path AS Path, added_date AS AddedDate FROM SourceFolders WHERE path = @Path;";
        return connection.QuerySingleOrDefault<SourceFolder>(sql, new { Path = path });
    }

    // Implements spec §3: Data Model - Retrieves all source folders
    public IEnumerable<SourceFolder> GetAll()
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "SELECT id AS Id, path AS Path, added_date AS AddedDate FROM SourceFolders ORDER BY id;";
        return connection.Query<SourceFolder>(sql);
    }

    // Implements spec §3: Data Model - Deletes a source folder by ID
    public bool Delete(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "DELETE FROM SourceFolders WHERE id = @Id;";
        return connection.Execute(sql, new { Id = id }) > 0;
    }
}
