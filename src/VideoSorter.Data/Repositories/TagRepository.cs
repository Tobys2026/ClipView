using System.Data;
using Dapper;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §3: Data Model - Tag Repository using Dapper
public class TagRepository : ITagRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public TagRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §3: Data Model - Inserts a new tag
    public long AddTag(Tag tag)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            INSERT INTO Tags (name, color, is_preset)
            VALUES (@Name, @Color, @IsPreset);
            SELECT last_insert_rowid();";
        
        tag.Id = connection.ExecuteScalar<long>(sql, new { tag.Name, tag.Color, IsPreset = tag.IsPreset ? 1 : 0 });
        return tag.Id;
    }

    // Implements spec §3: Data Model - Gets tag by ID
    public Tag? GetTagById(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "SELECT id AS Id, name AS Name, color AS Color, is_preset AS IsPreset FROM Tags WHERE id = @Id;";
        return connection.QuerySingleOrDefault<Tag>(sql, new { Id = id });
    }

    // Implements spec §3: Data Model - Gets tag by Name
    public Tag? GetTagByName(string name)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "SELECT id AS Id, name AS Name, color AS Color, is_preset AS IsPreset FROM Tags WHERE name = @Name;";
        return connection.QuerySingleOrDefault<Tag>(sql, new { Name = name });
    }

    // Implements spec §3: Data Model - Gets all tags
    public IEnumerable<Tag> GetAllTags()
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "SELECT id AS Id, name AS Name, color AS Color, is_preset AS IsPreset FROM Tags ORDER BY id;";
        return connection.Query<Tag>(sql);
    }

    // Implements spec §3: Data Model - Updates an existing tag
    public bool UpdateTag(Tag tag)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "UPDATE Tags SET name = @Name, color = @Color, is_preset = @IsPreset WHERE id = @Id;";
        return connection.Execute(sql, new { tag.Id, tag.Name, tag.Color, IsPreset = tag.IsPreset ? 1 : 0 }) > 0;
    }

    // Implements spec §3: Data Model - Deletes a tag by ID
    public bool DeleteTag(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "DELETE FROM Tags WHERE id = @Id;";
        return connection.Execute(sql, new { Id = id }) > 0;
    }

    // Implements spec §3: Data Model - Links a tag to a video
    public bool AddTagToVideo(long videoId, long tagId)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "INSERT OR IGNORE INTO VideoTags (video_id, tag_id) VALUES (@VideoId, @TagId);";
        return connection.Execute(sql, new { VideoId = videoId, TagId = tagId }) > 0;
    }

    // Implements spec §3: Data Model - Unlinks a tag from a video
    public bool RemoveTagFromVideo(long videoId, long tagId)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "DELETE FROM VideoTags WHERE video_id = @VideoId AND tag_id = @TagId;";
        return connection.Execute(sql, new { VideoId = videoId, TagId = tagId }) > 0;
    }

    // Implements spec §3: Data Model - Links a tag to multiple videos in a single transaction
    public void AddTagsToVideos(IEnumerable<long> videoIds, long tagId)
    {
        var idList = videoIds?.ToList();
        if (idList == null || idList.Count == 0) return;

        using var connection = _connectionFactory.CreateConnection();
        using var transaction = connection.BeginTransaction();
        const string sql = "INSERT OR IGNORE INTO VideoTags (video_id, tag_id) VALUES (@VideoId, @TagId);";
        foreach (var vid in idList)
        {
            connection.Execute(sql, new { VideoId = vid, TagId = tagId }, transaction: transaction);
        }
        transaction.Commit();
    }

    // Implements spec §3: Data Model - Unlinks a tag from multiple videos in a single transaction
    public void RemoveTagsFromVideos(IEnumerable<long> videoIds, long tagId)
    {
        var idList = videoIds?.ToList();
        if (idList == null || idList.Count == 0) return;

        using var connection = _connectionFactory.CreateConnection();
        using var transaction = connection.BeginTransaction();
        const string sql = "DELETE FROM VideoTags WHERE video_id = @VideoId AND tag_id = @TagId;";
        foreach (var vid in idList)
        {
            connection.Execute(sql, new { VideoId = vid, TagId = tagId }, transaction: transaction);
        }
        transaction.Commit();
    }

    // Implements spec §3: Data Model - Gets all tags for a specific video
    public IEnumerable<Tag> GetTagsForVideo(long videoId)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT t.id AS Id, t.name AS Name, t.color AS Color, t.is_preset AS IsPreset
            FROM Tags t
            INNER JOIN VideoTags vt ON t.id = vt.tag_id
            WHERE vt.video_id = @VideoId
            ORDER BY t.id;";
        return connection.Query<Tag>(sql, new { VideoId = videoId });
    }

    // Implements spec §3: Data Model - Gets all tags for a collection of video IDs in a single query
    public IDictionary<long, List<Tag>> GetTagsForVideos(IEnumerable<long> videoIds)
    {
        var ids = videoIds?.ToList();
        var result = new Dictionary<long, List<Tag>>();
        if (ids == null || ids.Count == 0) return result;

        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT vt.video_id AS VideoId, t.id AS Id, t.name AS Name, t.color AS Color, t.is_preset AS IsPreset
            FROM Tags t
            INNER JOIN VideoTags vt ON t.id = vt.tag_id
            WHERE vt.video_id IN @Ids
            ORDER BY t.id;";

        var rows = connection.Query(sql, new { Ids = ids });
        foreach (var row in rows)
        {
            long vid = (long)row.VideoId;
            if (!result.TryGetValue(vid, out var list))
            {
                list = new List<Tag>();
                result[vid] = list;
            }
            list.Add(new Tag
            {
                Id = (long)row.Id,
                Name = (string)row.Name,
                Color = (string)row.Color,
                IsPreset = Convert.ToInt32(row.IsPreset) != 0
            });
        }
        return result;
    }

    // Implements spec §3: Data Model - Gets all video IDs linked to a tag
    public IEnumerable<long> GetVideoIdsForTag(long tagId)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "SELECT video_id FROM VideoTags WHERE tag_id = @TagId ORDER BY video_id;";
        return connection.Query<long>(sql, new { TagId = tagId });
    }
}
