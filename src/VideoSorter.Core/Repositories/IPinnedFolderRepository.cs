using VideoSorter.Core.Models;

namespace VideoSorter.Core.Repositories;

// Implements spec §4.2: Browsing - Repository interface for user-managed pinned target folders
public interface IPinnedFolderRepository
{
    // Implements spec §4.2: Browsing - Retrieves all pinned folders ordered by sort_order
    IEnumerable<PinnedFolder> GetAll();

    // Implements spec §4.2: Browsing - Retrieves a pinned folder by ID
    PinnedFolder? GetById(long id);

    // Implements spec §4.2: Browsing - Retrieves a pinned folder by path
    PinnedFolder? GetByPath(string path);

    // Implements spec §4.2: Browsing - Adds a new pinned target folder to SQLite persistence
    long Add(PinnedFolder folder);

    // Implements spec §4.2: Browsing - Removes a pinned folder by ID
    bool Delete(long id);

    // Implements spec §4.2: Browsing - Updates sort order sequence of pinned folders
    void UpdateOrder(IEnumerable<PinnedFolder> folders);
}
