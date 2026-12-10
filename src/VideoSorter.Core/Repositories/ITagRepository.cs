using VideoSorter.Core.Models;

namespace VideoSorter.Core.Repositories;

// Implements spec §3: Data Model - Tag Repository Interface
public interface ITagRepository
{
    long AddTag(Tag tag);
    Tag? GetTagById(long id);
    Tag? GetTagByName(string name);
    IEnumerable<Tag> GetAllTags();
    bool UpdateTag(Tag tag);
    bool DeleteTag(long id);

    bool AddTagToVideo(long videoId, long tagId);
    bool RemoveTagFromVideo(long videoId, long tagId);
    void AddTagsToVideos(IEnumerable<long> videoIds, long tagId);
    void RemoveTagsFromVideos(IEnumerable<long> videoIds, long tagId);
    IEnumerable<Tag> GetTagsForVideo(long videoId);
    IDictionary<long, List<Tag>> GetTagsForVideos(IEnumerable<long> videoIds);
    IEnumerable<long> GetVideoIdsForTag(long tagId);
}
