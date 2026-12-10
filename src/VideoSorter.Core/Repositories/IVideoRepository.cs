using VideoSorter.Core.Models;

namespace VideoSorter.Core.Repositories;

// Implements spec §3: Data Model - Video Repository Interface
public interface IVideoRepository
{
    long Add(Video video);
    void AddRange(IEnumerable<Video> videos);
    Video? GetById(long id);
    Video? GetByPath(string path);
    IEnumerable<Video> GetBySourceFolderId(long sourceFolderId);
    IEnumerable<Video> GetByStatus(string status);
    IEnumerable<Video> GetAll();
    // Implements spec §4.2: Browsing - Gets paged & sorted video records from index with total count
    (IEnumerable<Video> Items, int TotalCount) GetPagedSorted(VideoSortField sortField, SortDirection sortDirection, int offset, int limit, long? sourceFolderId = null);
    // Implements spec §4.2: Browsing - Gets paged, filtered & sorted video records from index with total count
    (IEnumerable<Video> Items, int TotalCount) GetPagedSorted(VideoQueryFilter filter, VideoSortField sortField, SortDirection sortDirection, int offset, int limit);
    bool Update(Video video);
    // Implements spec §4.1: Scanning & Indexing - Writes back only the columns a media probe
    // produces. The probe pass holds a Video snapshot for the whole decode, so a full-row Update
    // would overwrite any path, filename or size changed by a rename or watcher event meanwhile.
    bool UpdateProbeResults(long id, string status, double? durationSeconds, int? resolutionWidth, int? resolutionHeight, string? codec);
    // Implements spec §4.8: Duplicate Detection - Updates only hash columns to avoid full row rewrites
    bool UpdatePartialHash(long id, string partialHash);
    bool UpdateFullHash(long id, string fullHash);
    bool Delete(long id);
    // Implements spec §4.2: Browsing - Deletes every video row beneath a directory prefix in one
    // statement, so a directory-delete event does not have to load the whole index to find them.
    int DeleteByPathPrefix(string directoryPrefix);
    // Implements spec §4.2: Browsing - Deletes videos belonging to a source folder and returns the deleted records for cache cleanup
    List<Video> DeleteBySourceFolder(long sourceFolderId);
    // Implements spec §4.9: Library Stats - Retrieves aggregate statistics over the existing index
    LibraryStats GetLibraryStats();
    IEnumerable<ResolutionFilter> GetAvailableResolutions(long? sourceFolderId, string? folderPathPrefix);
}
