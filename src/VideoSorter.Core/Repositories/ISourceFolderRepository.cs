using VideoSorter.Core.Models;

namespace VideoSorter.Core.Repositories;

// Implements spec §3: Data Model - SourceFolder Repository Interface
public interface ISourceFolderRepository
{
    long Add(SourceFolder folder);
    SourceFolder? GetById(long id);
    SourceFolder? GetByPath(string path);
    IEnumerable<SourceFolder> GetAll();
    bool Delete(long id);
}
