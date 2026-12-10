using VideoSorter.Core.Models;

namespace VideoSorter.Core.Repositories;

// Implements spec §3: Data Model - Thumbnail Cache Repository Interface
public interface IThumbnailCacheRepository
{
    bool Upsert(ThumbnailCacheEntry entry);
    ThumbnailCacheEntry? GetByKey(string cacheKey);
    IEnumerable<ThumbnailCacheEntry> GetAll();
    bool Delete(string cacheKey);
    void DeleteAll();
}
