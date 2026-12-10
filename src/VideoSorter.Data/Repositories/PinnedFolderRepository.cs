using System.Data;
using Dapper;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §4.2: Browsing - PinnedFolder Repository using Dapper
public class PinnedFolderRepository : IPinnedFolderRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    // Implements spec §4.2: Browsing - Initializes PinnedFolderRepository with database factory
    public PinnedFolderRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §4.2: Browsing - Retrieves all pinned target folders ordered by sort_order
    public IEnumerable<PinnedFolder> GetAll()
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT id AS Id, path AS Path, display_name AS DisplayName, sort_order AS SortOrder, added_date AS AddedDate 
            FROM PinnedFolders 
            ORDER BY sort_order ASC, id ASC;";
        return connection.Query<PinnedFolder>(sql);
    }

    // Implements spec §4.2: Browsing - Retrieves a pinned folder by ID
    public PinnedFolder? GetById(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT id AS Id, path AS Path, display_name AS DisplayName, sort_order AS SortOrder, added_date AS AddedDate 
            FROM PinnedFolders 
            WHERE id = @Id;";
        return connection.QuerySingleOrDefault<PinnedFolder>(sql, new { Id = id });
    }

    // Implements spec §4.2: Browsing - Retrieves a pinned folder by path
    public PinnedFolder? GetByPath(string path)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT id AS Id, path AS Path, display_name AS DisplayName, sort_order AS SortOrder, added_date AS AddedDate 
            FROM PinnedFolders 
            WHERE path = @Path;";
        return connection.QuerySingleOrDefault<PinnedFolder>(sql, new { Path = path });
    }

    // Implements spec §4.2: Browsing - Adds a new pinned target folder to SQLite persistence
    public long Add(PinnedFolder folder)
    {
        using var connection = _connectionFactory.CreateConnection();
        
        if (folder.SortOrder == 0)
        {
            const string maxOrderSql = "SELECT COALESCE(MAX(sort_order), -1) + 1 FROM PinnedFolders;";
            folder.SortOrder = connection.ExecuteScalar<int>(maxOrderSql);
        }

        const string sql = @"
            INSERT INTO PinnedFolders (path, display_name, sort_order, added_date)
            VALUES (@Path, @DisplayName, @SortOrder, @AddedDate);
            SELECT last_insert_rowid();";

        folder.Id = connection.ExecuteScalar<long>(sql, new
        {
            folder.Path,
            folder.DisplayName,
            folder.SortOrder,
            folder.AddedDate
        });
        return folder.Id;
    }

    // Implements spec §4.2: Browsing - Removes a pinned folder by ID
    public bool Delete(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "DELETE FROM PinnedFolders WHERE id = @Id;";
        return connection.Execute(sql, new { Id = id }) > 0;
    }

    // Implements spec §4.2: Browsing - Updates sort order sequence of pinned folders
    public void UpdateOrder(IEnumerable<PinnedFolder> folders)
    {
        using var connection = _connectionFactory.CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            const string sql = "UPDATE PinnedFolders SET sort_order = @SortOrder WHERE id = @Id;";
            foreach (var folder in folders)
            {
                connection.Execute(sql, new { folder.SortOrder, folder.Id }, transaction: transaction);
            }
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }
}
