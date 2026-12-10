using VideoSorter.Core.Models;

namespace VideoSorter.Core.Repositories;

// Implements spec §3: Data Model - Scrub Strip Cache Repository Interface
public interface IScrubStripRepository
{
    bool Upsert(ScrubStripEntry entry);
    ScrubStripEntry? GetByKey(string cacheKey);
    IEnumerable<ScrubStripEntry> GetAll();
    bool Delete(string cacheKey);
    void DeleteAll();
}
