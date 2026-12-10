using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using VideoSorter.App.Services;
using VideoSorter.App.ViewModels;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Data.Repositories;

namespace VideoSorter.App.Collections;

// Implements spec §4.2: Browsing - Virtualized paged collection backed by SQLite index SQL queries
public class PagedVideoCollection : IList<VideoDisplayModel>, IList, INotifyCollectionChanged, INotifyPropertyChanged
{
    // Cold pages are evicted so the decoded thumbnails they hold do not accumulate library-wide.
    // Six pages of 100 keeps well over a screenful resident while capping retained bitmaps at ~600
    // instead of one per item ever scrolled past (spec §6: thumbnails live on disk, not in RAM).
    private const int MaxCachedPages = 6;

    private readonly IVideoRepository _videoRepository;
    private readonly ITagRepository? _tagRepository;
    private readonly int _pageSize;
    private readonly Dictionary<int, VideoDisplayModel[]> _pageCache = new();

    // Most-recently-touched page at the front. Paired with _lruNodes for O(1) touch and eviction.
    private readonly LinkedList<int> _pageLru = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruNodes = new();

    // Survives page eviction on purpose: item identity must stay stable across scroll-away and
    // scroll-back or ListView selection is lost and IndexOf below starts missing live items. These
    // entries are cheap once ReleaseImages has dropped the bitmaps.
    private readonly Dictionary<long, VideoDisplayModel> _itemByIdCache = new();

    // Absolute index of every realized item, so IndexOf does not have to page the whole
    // library in from SQLite on the UI thread (hover preview calls it per pointer-enter).
    private readonly Dictionary<VideoDisplayModel, int> _indexByItemCache = new();
    private readonly object _itemCacheLock = new();

    // Absolute index -> video id for every row loaded under the current generation. A page that is
    // scrolled back into view rebuilds its placeholders from the instances it held last time rather
    // than from fresh objects, which is what keeps ListView selection alive across eviction: handing
    // the list a different object for a row it has selected drops that row from SelectedItems.
    private readonly Dictionary<int, long> _idByIndex = new();

    // Pages whose query is in flight, so the same page is not queried twice. Covers both viewport
    // loads and speculative prefetch since neither may run concurrently for one page.
    private readonly HashSet<int> _loadingPages = new();
    private readonly object _prefetchLock = new();

    // Bumped by every cache-clearing reset. A background prefetch captures the value it started
    // under and its completion callback discards the page if the value has moved on. Without this,
    // a prefetch already in flight when the filter or sort changed would install the *previous*
    // query's rows into the new result set, and they would be displayed as if they matched.
    private int _generation;

    private VideoQueryFilter _filter = new();
    private VideoSortField _sortField = VideoSortField.None;
    private SortDirection _sortDirection = SortDirection.Ascending;
    private int _totalCount;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    // Implements spec §4.2 & §6: Constructs the virtualized collection. Pass deferInitialLoad to skip
    // the opening COUNT(*) so the collection can be built on the window's critical path while the
    // query itself runs later, off the UI thread (see MainViewModel.InitializeAsync). The default is
    // false so existing callers keep their original eager behaviour.
    public PagedVideoCollection(
        IVideoRepository videoRepository,
        ITagRepository? tagRepository = null,
        int pageSize = 100,
        bool deferInitialLoad = false)
    {
        _videoRepository = videoRepository ?? throw new ArgumentNullException(nameof(videoRepository));
        _tagRepository = tagRepository;
        _pageSize = pageSize > 0 ? pageSize : 100;

        if (!deferInitialLoad)
        {
            Refresh();
        }
    }

    public VideoQueryFilter Filter => _filter;
    public VideoSortField SortField => _sortField;
    public SortDirection SortDirection => _sortDirection;
    public long? SourceFolderId => _filter.SourceFolderId;

    // Implements spec §4.2: Browsing - Total count retrieved directly via SQL COUNT(*)
    public int Count => _totalCount;

    public bool IsReadOnly => true;
    public bool IsFixedSize => false;
    public bool IsSynchronized => false;
    public object SyncRoot => this;

    // Implements spec §4.2: Browsing - Indexed accessor fetching pages on demand from SQLite index
    public VideoDisplayModel this[int index]
    {
        get
        {
            if (index < 0 || index >= _totalCount)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            int pageIndex = index / _pageSize;
            int itemOffsetInPage = index % _pageSize;

            // This indexer runs inside the WinUI layout pass, so nothing here may touch the
            // database. A page that is not resident is stood up as placeholders immediately and
            // its query runs on a tile-queue worker; the rows are folded in when they arrive.
            // Spec §4.2, §6.
            var page = EnsurePageRequested(pageIndex, priority: true);

            // Proactively queue background read-ahead for adjacent pages
            ScheduleAdjacentPagePrefetch(pageIndex);

            if (itemOffsetInPage >= page.Length)
            {
                // Rows were deleted between the COUNT(*) that set _totalCount and this fetch — the
                // folder watcher and reconciliation scan both delete on background threads. This
                // indexer runs inside WinUI layout, where a throw is an unhandled crash, so serve a
                // stand-in and queue a resync instead.
                ScheduleCountResync();
                return page.Length > 0 ? page[page.Length - 1] : PlaceholderItem;
            }

            return page[itemOffsetInPage];
        }
        set => throw new NotSupportedException("Paged collection is read-only.");
    }

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException("Paged collection is read-only.");
    }

    // Implements spec §4.2: Browsing - Schedules background prefetching for adjacent pages (N+1, N-1)
    private void ScheduleAdjacentPagePrefetch(int pageIndex)
    {
        if (_pageSize <= 0 || _totalCount <= 0) return;
        int maxPages = (_totalCount + _pageSize - 1) / _pageSize;

        int nextPage = pageIndex + 1;
        if (nextPage < maxPages)
        {
            TryQueuePagePrefetch(nextPage);
        }

        int prevPage = pageIndex - 1;
        if (prevPage >= 0)
        {
            TryQueuePagePrefetch(prevPage);
        }
    }

    private void TryQueuePagePrefetch(int pageIndex)
    {
        if (_pageCache.ContainsKey(pageIndex)) return;
        EnsurePageRequested(pageIndex, priority: false);
    }

    // Implements spec §4.2 & §6: Browsing - Makes a page resident without querying on this thread.
    // The page is installed as placeholder rows straight away so the caller - which may be a layout
    // pass - always gets something to render, and the SQL behind it is queued on the tile worker.
    /// <param name="pageIndex">Zero-based page to make resident.</param>
    /// <param name="priority">
    /// True when the viewport is waiting on this page, which puts its query ahead of speculative
    /// read-ahead in the tile queue.
    /// </param>
    private VideoDisplayModel[] EnsurePageRequested(int pageIndex, bool priority)
    {
        if (_pageCache.TryGetValue(pageIndex, out var resident))
        {
            TouchPage(pageIndex);
            return resident;
        }

        var page = CreatePlaceholderPage(pageIndex);
        _pageCache[pageIndex] = page;
        TouchPage(pageIndex);
        EvictColdPages();
        QueuePageLoad(pageIndex, priority);
        return page;
    }

    // Implements spec §4.1 & §4.2: Browsing - Builds the stand-in rows a page shows while its query
    // is in flight. They carry status pending_probe, which the tile template already renders as a
    // placeholder thumbnail and "Pending..." metadata, so an unloaded page reads as an unprobed one
    // rather than as a gap.
    private VideoDisplayModel[] CreatePlaceholderPage(int pageIndex)
    {
        int offset = pageIndex * _pageSize;
        int length = Math.Clamp(_totalCount - offset, 0, _pageSize);
        var slots = new VideoDisplayModel[length];

        lock (_itemCacheLock)
        {
            for (int i = 0; i < length; i++)
            {
                // Reuse the instance this row had on a previous visit when it is still cached, so
                // scrolling away and back does not hand the ListView a new object for a row it may
                // still have selected (see _idByIndex).
                if (_idByIndex.TryGetValue(offset + i, out long knownId)
                    && _itemByIdCache.TryGetValue(knownId, out var existing))
                {
                    slots[i] = existing;
                }
                else
                {
                    slots[i] = new VideoDisplayModel(new Video());
                }

                _indexByItemCache[slots[i]] = offset + i;
            }
        }

        return slots;
    }

    // Implements spec §4.2 & §6: Browsing - Runs one page's query on a tile-queue worker and folds
    // the rows into the placeholders already on screen.
    private void QueuePageLoad(int pageIndex, bool priority)
    {
        lock (_prefetchLock)
        {
            if (!_loadingPages.Add(pageIndex)) return;
        }

        // Captured before the hop, compared after it: the filter, sort and page cache can all be
        // replaced while this work sits in the queue.
        int requestedGeneration = _generation;

        TileWorkQueue.Shared.Enqueue(() =>
        {
            try
            {
                // Query on the worker; fold the rows in on the UI thread below, since the models
                // may already be bound (see FillPage).
                var pageData = FetchPageData(pageIndex);

                AppDispatcher.Enqueue(() =>
                {
                    try
                    {
                        // The result belongs to a query that has since been replaced. Installing it
                        // would show rows that do not match the live filter.
                        if (requestedGeneration != _generation) return;

                        // The page was evicted while its query ran; the rows have nowhere to go and
                        // a later visit will ask again.
                        if (_pageCache.TryGetValue(pageIndex, out var slots))
                        {
                            FillPage(slots, pageData);
                        }
                    }
                    finally
                    {
                        lock (_prefetchLock)
                        {
                            _loadingPages.Remove(pageIndex);
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                lock (_prefetchLock)
                {
                    _loadingPages.Remove(pageIndex);
                }
                Serilog.Log.Warning(ex, "Page {PageIndex} failed to load", pageIndex);
            }

            return Task.CompletedTask;
        }, priority);
    }

    // Implements spec §4.2: Browsing - Returns an item only when its page is already resident, never
    // fetching. The hover prefetch calls this from PointerEntered on the UI thread, where reaching
    // for the tile after the last one on a page would otherwise block on a SQL query plus a hundred
    // model constructions before the pointer even settled.
    public bool TryGetRealized(int index, out VideoDisplayModel? item)
    {
        item = null;
        if (index < 0 || index >= _totalCount) return false;

        int pageIndex = index / _pageSize;
        int itemOffsetInPage = index % _pageSize;

        if (!_pageCache.TryGetValue(pageIndex, out var page) || itemOffsetInPage >= page.Length)
        {
            return false;
        }

        item = page[itemOffsetInPage];
        return true;
    }

    // Implements spec §4.2: Browsing - Configures SQL sort field & direction and resets virtualized collection
    public void SetSort(VideoSortField sortField, SortDirection sortDirection)
    {
        if (_sortField == sortField && _sortDirection == sortDirection) return;

        _sortField = sortField;
        _sortDirection = sortDirection;
        Refresh();
    }

    // Implements spec §4.2: Browsing - Configures query filter and resets virtualized collection.
    // No-ops when the incoming filter is equivalent to the live one, mirroring SetSort above.
    public void SetFilter(VideoQueryFilter filter)
    {
        var incoming = filter ?? new VideoQueryFilter();
        if (_filter.IsEquivalentTo(incoming)) return;

        _filter = incoming;
        Refresh();
    }

    // Implements spec §4.2 & §6: Browsing - Drops cached pages while preserving realized item models and loaded thumbnails.
    // Shared by the synchronous Refresh and the worker-backed RefreshAsync.
    private void ClearCaches(bool keepItemCache = true)
    {
        // Invalidates every prefetch already in flight (see _generation).
        _generation++;

        lock (_prefetchLock)
        {
            _loadingPages.Clear();
        }

        _pageCache.Clear();
        _pageLru.Clear();
        _lruNodes.Clear();

        lock (_itemCacheLock)
        {
            // Row order belongs to the query that just went away, so the index->id map cannot be
            // carried across. Keeping it would rebuild placeholder pages from whichever items used
            // to occupy those positions under the previous filter or sort.
            _idByIndex.Clear();

            if (!keepItemCache)
            {
                _itemByIdCache.Clear();
            }
            else if (_itemByIdCache.Count > 2000)
            {
                // Prune cold models that don't hold loaded thumbnails to keep cache bounded
                var keysToRemove = _itemByIdCache
                    .Where(kvp => !kvp.Value.HasLoadedThumbnail)
                    .Select(kvp => kvp.Key)
                    .Take(_itemByIdCache.Count - 1000)
                    .ToList();
                foreach (var k in keysToRemove)
                {
                    _itemByIdCache.Remove(k);
                }
            }
            _indexByItemCache.Clear();
        }
    }

    // Guards against a pile-up of overlapping refreshes. Both are touched only on the UI thread:
    // Refresh is called from click handlers, the folder watcher callback and the scan progress tick,
    // and the continuation below returns to the same context.
    private bool _refreshInFlight;
    private bool _refreshQueued;

    // Implements spec §4.2 & §6: Browsing - Requests a reset without blocking the caller. The
    // COUNT(*) behind it runs on a worker: every caller is on the UI thread, and under WAL a
    // concurrent writer - the scan's batch inserts, the probe pass, the folder watcher - can hold
    // that query for up to the 5s busy_timeout in DatabaseConnectionFactory. Overlapping requests
    // collapse into a single trailing refresh, so the scan's twice-a-second tick cannot queue a
    // hundred identical counts.
    public void Refresh()
    {
        // Drop the resident pages now, and say so now: nothing may keep serving rows from the
        // previous filter while the count is in flight. The grid re-realizes against placeholder
        // rows, which already query under the new filter, and the count lands underneath it.
        ClearCaches(keepItemCache: true);
        OnCollectionReset();
        RequestRecount();
    }

    // Implements spec §4.2 & §6: Browsing - Re-runs the COUNT(*) on a worker without disturbing the
    // resident pages. Used both by Refresh, which has already cleared them, and by the stale-count
    // resync, which must not tear the grid down a second time to correct a length.
    private void RequestRecount()
    {
        if (_refreshInFlight)
        {
            _refreshQueued = true;
            return;
        }

        _refreshInFlight = true;
        _ = RunQueuedRefreshAsync();
    }

    // Implements spec §4.2: Browsing - Drains the coalesced refresh requests raised while a count
    // was already running.
    private async Task RunQueuedRefreshAsync()
    {
        try
        {
            do
            {
                _refreshQueued = false;
                await RecountAsync().ConfigureAwait(true);
            }
            while (_refreshQueued);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Collection refresh failed");
        }
        finally
        {
            _refreshInFlight = false;
        }
    }

    // Implements spec §4.2 & §6: Browsing - Same reset as Refresh, but awaitable and with the
    // COUNT(*) on a worker thread. Used on the startup path, where doing that query inline would
    // block the first frame. The cache clear happens first so nothing serves rows from the previous
    // filter while the count is in flight; _totalCount is 0 at startup, so no page is requested
    // until the reset fires.
    public async Task RefreshAsync()
    {
        ClearCaches(keepItemCache: true);
        await RecountAsync().ConfigureAwait(true);
    }

    // Implements spec §4.2 & §6: Browsing - Re-reads the total row count on a worker thread and
    // republishes the length. Deliberately leaves the page cache alone: the stale-count resync needs
    // the length corrected without the grid being torn down underneath the user.
    private async Task RecountAsync()
    {
        var filter = _filter;
        var sortField = _sortField;
        var sortDirection = _sortDirection;

        int count = await Task.Run(() =>
        {
            var (_, total) = _videoRepository.GetPagedSorted(filter, sortField, sortDirection, 0, 0);
            return total;
        }).ConfigureAwait(true);

        // A reset is a full container teardown and drops the selection, so it is raised only when
        // the length actually moved. The watcher and the scan tick both refresh far more often than
        // the row count changes.
        bool countChanged = _totalCount != count;
        _totalCount = count;

        if (countChanged)
        {
            // Placeholder pages are sized from _totalCount, so the tail page is now the wrong
            // width - and a page array that is too short can never serve the indices past its end,
            // which would leave the rows the scan just discovered permanently unreachable.
            DropResidentPages();
            OnPropertyChanged(nameof(Count));
            OnCollectionReset();
        }
    }

    // Implements spec §4.2: Browsing - Live incremental update when background probe updates a video row
    public void UpdateVideo(Video video)
    {
        lock (_itemCacheLock)
        {
            if (_itemByIdCache.TryGetValue(video.Id, out var displayModel))
            {
                displayModel.UpdateFrom(video);
            }
        }
    }

    // Implements spec §4.2 & §6: Browsing - Releases the page arrays without touching item identity.
    // Used when the row count moves and the resident pages are the wrong shape for it. Deliberately
    // not ReleaseImages: these rows are about to be asked for again, and _idByIndex will hand back
    // the very same models, so dropping their bitmaps here would only make every tile flash back to
    // a placeholder. EvictColdPages releases them once the rebuilt pages go cold.
    private void DropResidentPages()
    {
        _pageCache.Clear();
        _pageLru.Clear();
        _lruNodes.Clear();

        // A load already in flight will find its page gone and abandon its rows, so the index must
        // not stay marked as loading or the page would never be requested again. Worst case a page
        // is queried twice, which is a wasted read rather than a wrong result.
        lock (_prefetchLock)
        {
            _loadingPages.Clear();
        }
    }

    // Implements spec §4.2: Browsing - Marks a page as most recently used for LRU eviction
    private void TouchPage(int pageIndex)
    {
        if (_lruNodes.TryGetValue(pageIndex, out var node))
        {
            _pageLru.Remove(node);
            _pageLru.AddFirst(node);
            return;
        }

        _lruNodes[pageIndex] = _pageLru.AddFirst(pageIndex);
    }

    // Implements spec §4.2 & §6: Browsing - Drops the decoded bitmaps held by pages that have fallen
    // out of the resident window. Item identity is deliberately preserved (see _itemByIdCache).
    private void EvictColdPages()
    {
        while (_pageCache.Count > MaxCachedPages && _pageLru.Last != null)
        {
            int coldestPage = _pageLru.Last.Value;
            _pageLru.RemoveLast();
            _lruNodes.Remove(coldestPage);

            if (_pageCache.TryGetValue(coldestPage, out var evicted))
            {
                _pageCache.Remove(coldestPage);
                foreach (var model in evicted)
                {
                    model.ReleaseImages();
                }
            }
        }
    }

    // Stand-in handed out when the backing rows shrink mid-layout. Never rendered for long: the
    // queued resync raises a Reset that rebuilds the containers.
    private VideoDisplayModel? _placeholderItem;
    private VideoDisplayModel PlaceholderItem => _placeholderItem ??= new VideoDisplayModel(new Video());

    private bool _resyncPending;

    // Implements spec §4.2: Browsing - Queues a deferred Refresh after a stale-count read. Posting
    // rather than calling directly keeps Refresh out of the layout pass that detected the shortfall.
    private void ScheduleCountResync()
    {
        if (_resyncPending) return;
        _resyncPending = true;

        var dispatcher = AppDispatcher.DispatcherQueue;
        if (dispatcher == null)
        {
            _resyncPending = false;
            return;
        }

        dispatcher.TryEnqueue(() =>
        {
            _resyncPending = false;
            RequestRecount();
        });
    }

    // The rows and tags behind one page, before any view-model has been touched. Producing this is
    // pure data access and is safe on any thread; turning it into display models is not.
    private readonly record struct PageData(List<Video> Videos, IDictionary<long, List<Tag>>? TagsByVideo, int Offset);

    // Implements spec §4.2: Browsing - Runs the page query. Thread-agnostic on purpose: the prefetch
    // path calls this from a TileWorkQueue worker so the SQL stays off the UI thread.
    private PageData FetchPageData(int pageIndex)
    {
        int offset = pageIndex * _pageSize;
        var (videos, _) = _videoRepository is VideoRepository vr
            ? vr.GetPagedSorted(_filter, _sortField, _sortDirection, offset, _pageSize, includeCount: false)
            : _videoRepository.GetPagedSorted(_filter, _sortField, _sortDirection, offset, _pageSize);

        var videoList = videos.ToList();
        var videoIds = videoList.Select(v => v.Id).ToList();
        var tagsByVideo = _tagRepository?.GetTagsForVideos(videoIds);

        return new PageData(videoList, tagsByVideo, offset);
    }

    // Implements spec §4.2 & §6: Browsing - Folds queried rows into a page's live view models. UI
    // thread only. Item identity is shared through _itemByIdCache, so a model reached here may
    // already be bound to a realized container; UpdateFrom and SetTags then raise PropertyChanged
    // and CollectionChanged straight into live x:Bind targets, which do not marshal. Running this on
    // a worker was a wrong-thread touch of XAML state whenever an evicted page was re-fetched while
    // its containers were still realized - reachable on a fast scroll.
    private void FillPage(VideoDisplayModel[] slots, PageData data)
    {
        var videoList = data.Videos;
        var tagsByVideo = data.TagsByVideo;
        int offset = data.Offset;

        // Rows moved under this query between the COUNT(*) that sized the placeholders and this
        // fetch. Fill what lines up; the resync below rebuilds the containers for the rest.
        int fillCount = Math.Min(slots.Length, videoList.Count);

        // A placeholder that has to be swapped for the row's canonical model, reported after the
        // lock is released. Empty on a scroll-back, since CreatePlaceholderPage will already have
        // handed back the very instances this page held before.
        List<(int Index, VideoDisplayModel Old, VideoDisplayModel New)>? replacements = null;

        lock (_itemCacheLock)
        {
            for (int i = 0; i < fillCount; i++)
            {
                var v = videoList[i];

                if (!_itemByIdCache.TryGetValue(v.Id, out var displayModel))
                {
                    displayModel = new VideoDisplayModel(v);
                    _itemByIdCache[v.Id] = displayModel;
                }
                else
                {
                    displayModel.UpdateFrom(v);
                }

                if (tagsByVideo != null && tagsByVideo.TryGetValue(v.Id, out var tagList))
                {
                    displayModel.SetTags(tagList);
                }
                else if (tagsByVideo != null)
                {
                    displayModel.SetTags(Enumerable.Empty<Tag>());
                }

                if (!ReferenceEquals(slots[i], displayModel))
                {
                    (replacements ??= new()).Add((offset + i, slots[i], displayModel));
                    _indexByItemCache.Remove(slots[i]);
                    slots[i] = displayModel;
                }

                _indexByItemCache[displayModel] = offset + i;
                _idByIndex[offset + i] = v.Id;
            }
        }

        if (replacements != null)
        {
            foreach (var (index, oldItem, newItem) in replacements)
            {
                OnItemReplaced(index, oldItem, newItem);
            }
        }

        // Drift in either direction means _totalCount no longer matches the query: too few rows and
        // the tail of the page is empty, too many and rows past the placeholder run are unreachable.
        if (videoList.Count != slots.Length)
        {
            ScheduleCountResync();
        }
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void OnCollectionReset()
    {
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    // Implements spec §4.2: Browsing - Announces that one row's placeholder has been superseded by
    // its loaded model. A targeted Replace rather than a Reset, because a Reset would tear down and
    // rebuild every realized container - and drop the selection - each time a page finished loading.
    private void OnItemReplaced(int index, VideoDisplayModel oldItem, VideoDisplayModel newItem)
    {
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Replace, newItem, oldItem, index));
    }

    public IEnumerator<VideoDisplayModel> GetEnumerator()
    {
        for (int i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Implements spec §4.2: Browsing - O(1) index lookup over realized items only. Every instance this
    // collection hands out is recorded on fetch, so a miss means the item is not from this collection;
    // scanning instead would page the entire library in from SQLite on the UI thread.
    public int IndexOf(VideoDisplayModel item)
    {
        if (item != null)
        {
            lock (_itemCacheLock)
            {
                if (_indexByItemCache.TryGetValue(item, out int index))
                {
                    return index;
                }
            }
        }
        return -1;
    }

    public int IndexOf(object? value)
    {
        if (value is VideoDisplayModel item) return IndexOf(item);
        return -1;
    }

    public bool Contains(VideoDisplayModel item) => IndexOf(item) >= 0;
    public bool Contains(object? value) => IndexOf(value) >= 0;

    public void Add(VideoDisplayModel item) => throw new NotSupportedException();
    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, VideoDisplayModel item) => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public bool Remove(VideoDisplayModel item) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
    public void CopyTo(VideoDisplayModel[] array, int arrayIndex) => throw new NotSupportedException();
    public void CopyTo(Array array, int index) => throw new NotSupportedException();
}
