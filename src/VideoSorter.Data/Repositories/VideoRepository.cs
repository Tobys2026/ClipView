using System.Data;
using Dapper;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §3: Data Model - Video Repository using Dapper
public class VideoRepository : IVideoRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public VideoRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §3: Data Model - Inserts a new video entry, or returns the existing row's id
    // if the path is already indexed. Videos.path is UNIQUE and the folder watcher, reconciliation
    // scan and library scanner can all race to insert the same file, so a plain INSERT throws.
    // last_insert_rowid() is unusable here (on a suppressed conflict it reports the *previous*
    // insert), so the id is read back by path instead.
    public long Add(Video video)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            INSERT OR IGNORE INTO Videos (
                path, filename, size_bytes, date_modified, date_created,
                duration_seconds, resolution_width, resolution_height, codec,
                hash_partial, hash_full, status, source_folder_id
            ) VALUES (
                @Path, @Filename, @SizeBytes, @DateModified, @DateCreated,
                @DurationSeconds, @ResolutionWidth, @ResolutionHeight, @Codec,
                @HashPartial, @HashFull, @Status, @SourceFolderId
            );
            SELECT id FROM Videos WHERE path = @Path;";

        video.Id = connection.ExecuteScalar<long>(sql, video);
        return video.Id;
    }

    // Implements spec §4.1: Scanning & Indexing - Batch inserts video entries inside a single transaction.
    // OR IGNORE keeps a re-scan of an already-indexed folder from aborting the whole batch on the
    // UNIQUE path constraint; already-known files keep their existing probe results instead of being
    // reset to pending_probe.
    public void AddRange(IEnumerable<Video> videos)
    {
        var list = videos.ToList();
        if (list.Count == 0) return;

        using var connection = _connectionFactory.CreateConnection();
        using var transaction = connection.BeginTransaction();

        const string sql = @"
            INSERT OR IGNORE INTO Videos (
                path, filename, size_bytes, date_modified, date_created,
                duration_seconds, resolution_width, resolution_height, codec,
                hash_partial, hash_full, status, source_folder_id
            ) VALUES (
                @Path, @Filename, @SizeBytes, @DateModified, @DateCreated,
                @DurationSeconds, @ResolutionWidth, @ResolutionHeight, @Codec,
                @HashPartial, @HashFull, @Status, @SourceFolderId
            );";

        connection.Execute(sql, list, transaction: transaction);
        transaction.Commit();
    }

    // Implements spec §3: Data Model - Retrieves a video by ID
    public Video? GetById(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT 
                id AS Id, path AS Path, filename AS Filename, size_bytes AS SizeBytes,
                date_modified AS DateModified, date_created AS DateCreated,
                duration_seconds AS DurationSeconds, resolution_width AS ResolutionWidth,
                resolution_height AS ResolutionHeight, codec AS Codec,
                hash_partial AS HashPartial, hash_full AS HashFull,
                status AS Status, source_folder_id AS SourceFolderId
            FROM Videos WHERE id = @Id;";
        return connection.QuerySingleOrDefault<Video>(sql, new { Id = id });
    }

    // Implements spec §3: Data Model - Retrieves a video by Path
    public Video? GetByPath(string path)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT 
                id AS Id, path AS Path, filename AS Filename, size_bytes AS SizeBytes,
                date_modified AS DateModified, date_created AS DateCreated,
                duration_seconds AS DurationSeconds, resolution_width AS ResolutionWidth,
                resolution_height AS ResolutionHeight, codec AS Codec,
                hash_partial AS HashPartial, hash_full AS HashFull,
                status AS Status, source_folder_id AS SourceFolderId
            FROM Videos WHERE path = @Path;";
        return connection.QuerySingleOrDefault<Video>(sql, new { Path = path });
    }

    // Implements spec §3: Data Model - Retrieves videos by source folder ID
    public IEnumerable<Video> GetBySourceFolderId(long sourceFolderId)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT 
                id AS Id, path AS Path, filename AS Filename, size_bytes AS SizeBytes,
                date_modified AS DateModified, date_created AS DateCreated,
                duration_seconds AS DurationSeconds, resolution_width AS ResolutionWidth,
                resolution_height AS ResolutionHeight, codec AS Codec,
                hash_partial AS HashPartial, hash_full AS HashFull,
                status AS Status, source_folder_id AS SourceFolderId
            FROM Videos WHERE source_folder_id = @SourceFolderId ORDER BY id;";
        return connection.Query<Video>(sql, new { SourceFolderId = sourceFolderId });
    }

    // Implements spec §3: Data Model - Retrieves videos by status
    public IEnumerable<Video> GetByStatus(string status)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT 
                id AS Id, path AS Path, filename AS Filename, size_bytes AS SizeBytes,
                date_modified AS DateModified, date_created AS DateCreated,
                duration_seconds AS DurationSeconds, resolution_width AS ResolutionWidth,
                resolution_height AS ResolutionHeight, codec AS Codec,
                hash_partial AS HashPartial, hash_full AS HashFull,
                status AS Status, source_folder_id AS SourceFolderId
            FROM Videos WHERE status = @Status ORDER BY id;";
        return connection.Query<Video>(sql, new { Status = status });
    }

    // Implements spec §3: Data Model - Retrieves all videos
    public IEnumerable<Video> GetAll()
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            SELECT 
                id AS Id, path AS Path, filename AS Filename, size_bytes AS SizeBytes,
                date_modified AS DateModified, date_created AS DateCreated,
                duration_seconds AS DurationSeconds, resolution_width AS ResolutionWidth,
                resolution_height AS ResolutionHeight, codec AS Codec,
                hash_partial AS HashPartial, hash_full AS HashFull,
                status AS Status, source_folder_id AS SourceFolderId
            FROM Videos ORDER BY id;";
        return connection.Query<Video>(sql);
    }

    // Implements spec §4.2: Browsing - Gets paged & sorted video records using SQL ORDER BY and LIMIT/OFFSET
    public (IEnumerable<Video> Items, int TotalCount) GetPagedSorted(
        VideoSortField sortField,
        SortDirection sortDirection,
        int offset,
        int limit,
        long? sourceFolderId = null)
    {
        return GetPagedSorted(new VideoQueryFilter { SourceFolderId = sourceFolderId }, sortField, sortDirection, offset, limit, true);
    }

    public (IEnumerable<Video> Items, int TotalCount) GetPagedSorted(
        VideoSortField sortField,
        SortDirection sortDirection,
        int offset,
        int limit,
        long? sourceFolderId,
        bool includeCount)
    {
        return GetPagedSorted(new VideoQueryFilter { SourceFolderId = sourceFolderId }, sortField, sortDirection, offset, limit, includeCount);
    }

    // Implements spec §4.2: Browsing - Gets paged, filtered & sorted video records using SQL WHERE, ORDER BY, and LIMIT/OFFSET
    public (IEnumerable<Video> Items, int TotalCount) GetPagedSorted(
        VideoQueryFilter filter,
        VideoSortField sortField,
        SortDirection sortDirection,
        int offset,
        int limit)
    {
        return GetPagedSorted(filter, sortField, sortDirection, offset, limit, true);
    }

    public (IEnumerable<Video> Items, int TotalCount) GetPagedSorted(
        VideoQueryFilter filter,
        VideoSortField sortField,
        SortDirection sortDirection,
        int offset,
        int limit,
        bool includeCount)
    {
        filter ??= new VideoQueryFilter();
        using var connection = _connectionFactory.CreateConnection();

        var whereConditions = new List<string>();
        var parameters = new DynamicParameters();

        // 0. permission_denied rows are directories the scanner could not read, recorded so the
        //    Problem Files panel can explain them (spec §4.12). They are not videos and must never
        //    reach the browsing surface, where they appeared as selectable, draggable, deletable
        //    tiles with no duration. Corrupt rows stay visible on purpose: those are real files the
        //    user still needs to find and act on. Spec §4.2, §4.12.
        whereConditions.Add("status <> @ExcludedStatus");
        parameters.Add("ExcludedStatus", VideoStatus.PermissionDenied);

        // 1. Search Query (Filename LIKE).
        // % and _ are LIKE wildcards, so an unescaped search term made '_' match any character and
        // '%' match anything at all. ESCAPE makes the term a literal substring match.
        if (!string.IsNullOrWhiteSpace(filter.SearchQuery))
        {
            string escapedSearch = filter.SearchQuery.Trim()
                .Replace("~", "~~")
                .Replace("%", "~%")
                .Replace("_", "~_");

            whereConditions.Add("filename LIKE @SearchPattern ESCAPE '~'");
            parameters.Add("SearchPattern", $"%{escapedSearch}%");
        }

        // 2. Source Folder Filter
        if (filter.SourceFolderId.HasValue)
        {
            whereConditions.Add("source_folder_id = @SourceFolderId");
            parameters.Add("SourceFolderId", filter.SourceFolderId.Value);
        }

        // 3. Duration Bucket Filter (spec §3 fixed buckets replaced by configurable lengths)
        switch (filter.DurationBucket)
        {
            case DurationBucketFilter.Under30Sec:
                whereConditions.Add("duration_seconds < 30");
                break;
            case DurationBucketFilter.Sec30To60:
                whereConditions.Add("duration_seconds >= 30 AND duration_seconds < 60");
                break;
            case DurationBucketFilter.Min1To2:
                whereConditions.Add("duration_seconds >= 60 AND duration_seconds < 120");
                break;
            case DurationBucketFilter.Min2To5:
                whereConditions.Add("duration_seconds >= 120 AND duration_seconds < 300");
                break;
            case DurationBucketFilter.Min5To10:
                whereConditions.Add("duration_seconds >= 300 AND duration_seconds < 600");
                break;
            case DurationBucketFilter.Min10To20:
                whereConditions.Add("duration_seconds >= 600 AND duration_seconds < 1200");
                break;
            case DurationBucketFilter.Min20To30:
                whereConditions.Add("duration_seconds >= 1200 AND duration_seconds < 1800");
                break;
            case DurationBucketFilter.Min30To60:
                whereConditions.Add("duration_seconds >= 1800 AND duration_seconds < 3600");
                break;
            case DurationBucketFilter.Hr1To2:
                whereConditions.Add("duration_seconds >= 3600 AND duration_seconds < 7200");
                break;
            case DurationBucketFilter.Hr2To3:
                whereConditions.Add("duration_seconds >= 7200 AND duration_seconds < 10800");
                break;
            case DurationBucketFilter.Hr3To5:
                whereConditions.Add("duration_seconds >= 10800 AND duration_seconds < 18000");
                break;
            case DurationBucketFilter.Hr5To10:
                whereConditions.Add("duration_seconds >= 18000 AND duration_seconds < 36000");
                break;
            case DurationBucketFilter.Hr10To15:
                whereConditions.Add("duration_seconds >= 36000 AND duration_seconds < 54000");
                break;
            case DurationBucketFilter.Hr15To20:
                whereConditions.Add("duration_seconds >= 54000 AND duration_seconds < 72000");
                break;
            case DurationBucketFilter.Over20Hr:
                whereConditions.Add("duration_seconds >= 72000");
                break;
        }

        // 4. Resolution Filter (spec §4.2)
        switch (filter.Resolution)
        {
            case ResolutionFilter.Res480p:
                whereConditions.Add("(resolution_height <= 480 OR resolution_width <= 854)");
                break;
            case ResolutionFilter.Res720p:
                whereConditions.Add("(resolution_height > 480 AND resolution_height <= 720)");
                break;
            case ResolutionFilter.Res1080p:
                whereConditions.Add("(resolution_height > 720 AND resolution_height <= 1080)");
                break;
            case ResolutionFilter.Res4K:
                whereConditions.Add("(resolution_height > 1080 OR resolution_width >= 3840)");
                break;
        }

        // 5. Date Filter (spec §4.2)
        if (filter.Date != DateFilter.All)
        {
            var now = DateTime.UtcNow;
            DateTime? cutoffDate = filter.Date switch
            {
                DateFilter.Today => now.Date,
                DateFilter.Past7Days => now.AddDays(-7),
                DateFilter.Past30Days => now.AddDays(-30),
                DateFilter.PastYear => now.AddYears(-1),
                _ => null
            };

            if (cutoffDate.HasValue)
            {
                whereConditions.Add("date_modified >= @CutoffDate");
                parameters.Add("CutoffDate", cutoffDate.Value.ToString("o"));
            }
        }

        // 6. Tag Filter (spec §4.7)
        if (filter.TagId.HasValue && filter.TagId.Value > 0)
        {
            whereConditions.Add("id IN (SELECT video_id FROM VideoTags WHERE tag_id = @TagId)");
            parameters.Add("TagId", filter.TagId.Value);
        }

        // 7. Folder Path Prefix Filter (spec §4.2: Filter videos by selected folder and subfolders)
        if (!string.IsNullOrWhiteSpace(filter.FolderPathPrefix))
        {
            string cleanPrefix = filter.FolderPathPrefix.TrimEnd('\\', '/');
            whereConditions.Add("(path LIKE @PathPrefixWin OR path LIKE @PathPrefixUnix OR path = @ExactFolderPath)");
            parameters.Add("PathPrefixWin", cleanPrefix + "\\%");
            parameters.Add("PathPrefixUnix", cleanPrefix + "/%");
            parameters.Add("ExactFolderPath", cleanPrefix);
        }

        string whereClause = whereConditions.Count > 0 ? "WHERE " + string.Join(" AND ", whereConditions) : "";

        // Execute Count Query if requested or limit is 0
        int totalCount = 0;
        if (includeCount || limit == 0)
        {
            string countSql = $"SELECT COUNT(*) FROM Videos {whereClause};";
            totalCount = connection.ExecuteScalar<int>(countSql, parameters);
        }

        if (limit == 0)
        {
            return (Enumerable.Empty<Video>(), totalCount);
        }

        // 6. SQL Sorting Clause
        string orderColumn = sortField switch
        {
            VideoSortField.None => "id",
            VideoSortField.Name => "filename",
            VideoSortField.Date => "date_modified",
            VideoSortField.Size => "size_bytes",
            VideoSortField.Duration => "duration_seconds",
            VideoSortField.Resolution => "(resolution_width * resolution_height)",
            _ => "id"
        };

        string orderDir = sortDirection == SortDirection.Descending ? "DESC" : "ASC";
        string orderByClause = $"{orderColumn} {orderDir}, id {orderDir}";

        // Add Limit & Offset Parameters
        parameters.Add("Limit", limit);
        parameters.Add("Offset", offset);

        // Execute Items Query
        string itemsSql = $@"
            SELECT 
                id AS Id, path AS Path, filename AS Filename, size_bytes AS SizeBytes,
                date_modified AS DateModified, date_created AS DateCreated,
                duration_seconds AS DurationSeconds, resolution_width AS ResolutionWidth,
                resolution_height AS ResolutionHeight, codec AS Codec,
                hash_partial AS HashPartial, hash_full AS HashFull,
                status AS Status, source_folder_id AS SourceFolderId
            FROM Videos
            {whereClause}
            ORDER BY {orderByClause}
            LIMIT @Limit OFFSET @Offset;";

        var items = connection.Query<Video>(itemsSql, parameters);

        return (items, totalCount);
    }

    // Implements spec §3: Data Model - Updates an existing video record
    public bool Update(Video video)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            UPDATE Videos SET
                path = @Path,
                filename = @Filename,
                size_bytes = @SizeBytes,
                date_modified = @DateModified,
                date_created = @DateCreated,
                duration_seconds = @DurationSeconds,
                resolution_width = @ResolutionWidth,
                resolution_height = @ResolutionHeight,
                codec = @Codec,
                hash_partial = @HashPartial,
                hash_full = @HashFull,
                status = @Status,
                source_folder_id = @SourceFolderId
            WHERE id = @Id;";
        return connection.Execute(sql, video) > 0;
    }

    // Implements spec §4.1: Scanning & Indexing - Writes back only the probe-produced columns.
    // Deliberately does not touch path/filename/size/source_folder_id: the probe pass hands us a
    // Video read before a decode that may run for minutes, and a full-row UPDATE from that snapshot
    // silently reverted any rename or watcher update that landed in the meantime.
    public bool UpdateProbeResults(long id, string status, double? durationSeconds, int? resolutionWidth, int? resolutionHeight, string? codec)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            UPDATE Videos SET
                status = @Status,
                duration_seconds = @DurationSeconds,
                resolution_width = @ResolutionWidth,
                resolution_height = @ResolutionHeight,
                codec = @Codec
            WHERE id = @Id;";
        return connection.Execute(sql, new
        {
            Id = id,
            Status = status,
            DurationSeconds = durationSeconds,
            ResolutionWidth = resolutionWidth,
            ResolutionHeight = resolutionHeight,
            Codec = codec
        }) > 0;
    }

    // Implements spec §4.8: Duplicate Detection - Updates only the partial hash column
    public bool UpdatePartialHash(long id, string partialHash)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "UPDATE Videos SET hash_partial = @PartialHash WHERE id = @Id;";
        return connection.Execute(sql, new { Id = id, PartialHash = partialHash }) > 0;
    }

    // Implements spec §4.8: Duplicate Detection - Updates only the full hash column
    public bool UpdateFullHash(long id, string fullHash)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "UPDATE Videos SET hash_full = @FullHash WHERE id = @Id;";
        return connection.Execute(sql, new { Id = id, FullHash = fullHash }) > 0;
    }

    // Implements spec §3: Data Model - Deletes a video record by ID
    public bool Delete(long id)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string sql = "DELETE FROM Videos WHERE id = @Id;";
        return connection.Execute(sql, new { Id = id }) > 0;
    }

    // Implements spec §4.2: Browsing - Deletes every video row beneath a directory prefix. The folder
    // watcher raises one delete event per file in a removed directory, and answering each of those by
    // loading the whole Videos table meant deleting a 500-file folder read the table 500 times.
    public int DeleteByPathPrefix(string directoryPrefix)
    {
        if (string.IsNullOrWhiteSpace(directoryPrefix)) return 0;

        // A half-open range rather than LIKE 'prefix%', which could not use an index and therefore
        // scanned the whole table - once per deleted non-video path, per migration 007. NOCASE keeps
        // the case-insensitive matching the LIKE form had, and idx_videos_path_nocase makes that
        // comparison a range seek.
        //
        // U+FFFF sorts above every character that can appear in a Windows path, so
        // [prefix, prefix + U+FFFF) is exactly the set of paths beginning with the prefix.
        using var connection = _connectionFactory.CreateConnection();
        const string sql = @"
            DELETE FROM Videos
            WHERE path COLLATE NOCASE >= @Prefix
              AND path COLLATE NOCASE < @PrefixUpper;";
        return connection.Execute(sql, new
        {
            Prefix = directoryPrefix,
            PrefixUpper = directoryPrefix + "￿"
        });
    }


    // Implements spec §4.2: Browsing - Deletes all video rows for a given source folder and returns the deleted records for cache cleanup
    public List<Video> DeleteBySourceFolder(long sourceFolderId)
    {
        using var connection = _connectionFactory.CreateConnection();
        const string selectSql = @"
            SELECT id AS Id, path AS Path, date_modified AS DateModified, size_bytes AS SizeBytes
            FROM Videos WHERE source_folder_id = @Id;";
        var videos = connection.Query<Video>(selectSql, new { Id = sourceFolderId }).ToList();

        const string deleteSql = @"DELETE FROM Videos WHERE source_folder_id = @Id;";
        connection.Execute(deleteSql, new { Id = sourceFolderId });

        return videos;
    }


    // Implements spec §4.9: Library Stats - Aggregate SQL queries over existing index (COUNT, SUM, GROUP BY)
    public LibraryStats GetLibraryStats()
    {
        using var connection = _connectionFactory.CreateConnection();

        // Total video count and total size bytes
        const string totalSql = @"
            SELECT 
                COUNT(*) AS TotalVideoCount,
                COALESCE(SUM(size_bytes), 0) AS TotalSizeBytes
            FROM Videos;";

        var stats = connection.QuerySingle<LibraryStats>(totalSql);

        // Resolution breakdown GROUP BY resolution_width, resolution_height
        const string resSql = @"
            SELECT 
                resolution_width AS Width,
                resolution_height AS Height,
                COUNT(*) AS VideoCount,
                COALESCE(SUM(size_bytes), 0) AS TotalSizeBytes
            FROM Videos
            GROUP BY resolution_width, resolution_height
            ORDER BY VideoCount DESC, Width DESC, Height DESC;";

        stats.ResolutionBreakdown = connection.Query<ResolutionStat>(resSql).ToList();

        // Codec breakdown GROUP BY codec
        const string codecSql = @"
            SELECT 
                codec AS Codec,
                COUNT(*) AS VideoCount,
                COALESCE(SUM(size_bytes), 0) AS TotalSizeBytes
            FROM Videos
            GROUP BY codec
            ORDER BY VideoCount DESC, Codec ASC;";

        stats.CodecBreakdown = connection.Query<CodecStat>(codecSql).ToList();

        return stats;
    }

    public IEnumerable<ResolutionFilter> GetAvailableResolutions(long? sourceFolderId, string? folderPathPrefix)
    {
        var sql = "SELECT DISTINCT resolution_width, resolution_height FROM Videos WHERE status <> @ExcludedStatus";
        var parameters = new DynamicParameters();
        parameters.Add("ExcludedStatus", VideoStatus.PermissionDenied);

        if (sourceFolderId.HasValue)
        {
            sql += " AND source_folder_id = @SourceFolderId";
            parameters.Add("SourceFolderId", sourceFolderId.Value);
        }

        if (!string.IsNullOrEmpty(folderPathPrefix))
        {
            // Use LIKE with escape for path prefix filtering
            string escapedPrefix = folderPathPrefix
                .Replace("~", "~~")
                .Replace("%", "~%")
                .Replace("_", "~_") + "%";

            sql += " AND path LIKE @Prefix ESCAPE '~'";
            parameters.Add("Prefix", escapedPrefix);
        }

        using var connection = _connectionFactory.CreateConnection();
        var results = connection.Query(sql, parameters);
        var resolutions = new HashSet<ResolutionFilter>();

        foreach (var row in results)
        {
            if (row.resolution_width == null || row.resolution_height == null)
            {
                continue;
            }

            int w = (int)row.resolution_width;
            int h = (int)row.resolution_height;

            if (h <= 480 || w <= 854)
                resolutions.Add(ResolutionFilter.Res480p);
            else if (h > 480 && h <= 720)
                resolutions.Add(ResolutionFilter.Res720p);
            else if (h > 720 && h <= 1080)
                resolutions.Add(ResolutionFilter.Res1080p);
            else if (h > 1080 || w >= 3840)
                resolutions.Add(ResolutionFilter.Res4K);
        }

        return resolutions;
    }
}
