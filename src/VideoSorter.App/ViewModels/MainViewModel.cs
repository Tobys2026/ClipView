using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dapper;
using Microsoft.UI.Xaml.Controls;
using VideoSorter.App.Collections;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using VideoSorter.Media;

namespace VideoSorter.App.ViewModels;

// Implements spec §4.2: Browsing - Main ViewModel for browsing surface, search, filtering, scanner integration & folder management
public partial class MainViewModel : ObservableObject, IDisposable
{
    private bool _isDisposed;
    private readonly IDatabaseConnectionFactory _connectionFactory;
    private readonly IVideoRepository _videoRepository;
    private readonly ITagRepository _tagRepository;
    private readonly ISourceFolderRepository _sourceFolderRepository;
    private readonly IPinnedFolderRepository _pinnedFolderRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IOperationLogRepository _logRepo;
    private readonly CrashRecoveryService _crashRecoveryService;
    private readonly MigrationRunner _migrationRunner;
    private readonly ILibraryScanner _libraryScanner;
    private readonly IFolderWatcherService _folderWatcherService;
    private readonly Timer _searchDebounceTimer;
    private CancellationTokenSource? _scanCts;

    public static Func<List<OperationLogRecord>, Task<CrashRecoveryUserChoice>>? CrashRecoveryHandler { get; set; }

    // Closes the notification bar on its own. Nothing ever set IsInfoBarOpen back to false, so every
    // message - including "Renamed 'a' to 'b'" - sat on screen until the user clicked the X, and a
    // later message silently overwrote whatever was still showing. Errors and anything carrying an
    // Undo/Redo/Resume button are exempt: those have to stay until acted on (spec §4.4). Spec §4.2.
    private static readonly TimeSpan InfoBarAutoDismiss = TimeSpan.FromSeconds(5);
    private readonly Timer _infoBarDismissTimer;

    // Routine confirmations now go to the bottom status bar instead of the notification bar. That
    // line is otherwise recomputed by UpdateStatusText on every refresh, which would wipe the
    // message immediately, so a transient overrides the computed text until it expires. Spec §4.2.
    private static readonly TimeSpan TransientStatusDuration = TimeSpan.FromSeconds(6);
    private readonly Timer _transientStatusTimer;
    private string? _transientStatus;



    private string _searchText = string.Empty;
    private DurationBucketFilter _selectedDurationBucket = DurationBucketFilter.All;
    private ResolutionFilter _selectedResolution = ResolutionFilter.All;
    private DateFilter _selectedDateFilter = DateFilter.All;
    private SourceFolder? _selectedSourceFolder;
    private Tag? _selectedTagFilter;

    public MainViewModel()
    {
        // 0. Seed non-default property values (partial properties cannot carry an initializer).
        // SelectedSortField/SelectedSortDirection intentionally keep their CLR defaults of
        // Name/Ascending so no change notification fires before VirtualCollection exists.
        IsGridView = true;
        IsListView = false;
        StatusMessage = "Ready";
        InfoBarTitle = string.Empty;
        InfoBarMessage = string.Empty;
        SelectedCountText = "0 items selected";

        // 1. Initialize SQLite Database & Repositories
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dbDir = Path.Combine(localAppData, "VideoSorter");
        Directory.CreateDirectory(dbDir);
        string dbPath = Path.Combine(dbDir, "library.db");

        _connectionFactory = new DatabaseConnectionFactory(dbPath);

        // EnsureMigrated opens a connection and may run schema DDL. It runs inside InitializeAsync
        // on a worker thread. Nothing below queries the database during construction, so there is no
        // ordering hazard.
        _migrationRunner = new MigrationRunner(_connectionFactory);

        _videoRepository = new VideoRepository(_connectionFactory);
        _tagRepository = new TagRepository(_connectionFactory);
        _sourceFolderRepository = new SourceFolderRepository(_connectionFactory);
        _pinnedFolderRepository = new PinnedFolderRepository(_connectionFactory);
        _settingsRepository = new SettingsRepository(_connectionFactory);
        _logRepo = new OperationLogRepository(_connectionFactory);
        _crashRecoveryService = new CrashRecoveryService(_logRepo, _videoRepository, BuildManagedRoots);

        // Configure LibVLC & FFmpeg Hardware Acceleration Settings
        VideoSorter.App.Services.VlcPlaybackSession.SettingsProvider = (key, defVal) => _settingsRepository.GetSetting(key, defVal);
        FFmpegMediaProbe.UseHardwareAcceleration = EnableGpuAcceleration;



        LeftRail = new LeftRailViewModel(_pinnedFolderRepository, _sourceFolderRepository, deferInitialLoad: true);
        LeftRail.SourceFolderAdded += async (s, folderPath) =>
        {
            try
            {
                await ScanFolderAsync(folderPath);
            }
            catch { }
        };
        LeftRail.SourceFolderRemoved += (s, folderPath) =>
        {
            RemoveFolderByPath(folderPath);
        };
        LeftRail.SelectedFolderChanged += (s, folderPath) =>
        {
            SelectedFolderPath = folderPath;
            ApplyFilter();
            UpdateAvailableResolutions();
        };

        var thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        var scrubRepo = new ScrubStripRepository(_connectionFactory);

        // The connection factory is handed over explicitly so the cache manager's budget and usage
        // queries can be SQL aggregates. It used to reflect one out of a private field on thumbRepo.
        CacheManager = new MediaCacheManager(
            thumbRepo,
            scrubRepo,
            cacheBaseDir: null,
            connectionFactory: () => _connectionFactory.CreateConnection());
        var mediaProbe = new FFmpegMediaProbe(CacheManager);
        ExtendedMediaProbe = mediaProbe;

        // Gives tiles a way to rebuild a cache entry that has been cleared or LRU-evicted. The
        // scanner's probe pass only ever looks at pending_probe rows, so without this an already
        // scanned video whose .webp is gone shows a placeholder forever. Spec §4.3.
        VideoSorter.App.Services.ThumbnailRegenerationService.Initialize(mediaProbe);

        _libraryScanner = new LibraryScanner(_sourceFolderRepository, _videoRepository, mediaProbe);

        _folderWatcherService = new FolderWatcherService(_sourceFolderRepository, _videoRepository);
        _folderWatcherService.LibraryChanged += (s, e) =>
        {
            AppDispatcher.Enqueue(() =>
            {
                VirtualCollection?.Refresh();
                UpdateStatusText();
            });
        };

        // 2. Initialize DuplicateViewModel
        DuplicateViewModel = new DuplicateViewModel(
            _videoRepository,
            deleteHandler: async (items) => await ExecuteDeleteAsync(items),
            moveHandler: async (items) =>
            {
                var picker = new Windows.Storage.Pickers.FolderPicker();
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
                picker.FileTypeFilter.Add("*");
                if (App.CurrentWindow != null)
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.CurrentWindow);
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                }
                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    await ExecuteSortOperationAsync(items, folder.Path);
                }
            });

        // 3. Initialize Debounce Timer (300ms) for Search Box
        _searchDebounceTimer = new Timer(_ =>
        {
            // Marshal back to UI thread for collection update
            AppDispatcher.Enqueue(ApplyFilter);
        }, null, Timeout.Infinite, Timeout.Infinite);

        // 3b. Notification auto-dismiss and transient status expiry. Both fire on a pool thread and
        // marshal their property writes to the UI thread, matching the debounce timer above.
        _infoBarDismissTimer = new Timer(_ =>
        {
            AppDispatcher.Enqueue(() =>
            {
                if (_isDisposed) return;
                IsInfoBarOpen = false;
            });
        }, null, Timeout.Infinite, Timeout.Infinite);

        _transientStatusTimer = new Timer(_ =>
        {
            AppDispatcher.Enqueue(() =>
            {
                if (_isDisposed) return;
                _transientStatus = null;
                UpdateStatusText();
            });
        }, null, Timeout.Infinite, Timeout.Infinite);

        // 3. Initialize Paged Virtualized Collection.
        // deferInitialLoad keeps the opening COUNT(*) off the constructor; InitializeAsync issues it
        // on a worker thread once the window is up.
        VirtualCollection = new PagedVideoCollection(_videoRepository, _tagRepository, deferInitialLoad: true);

        // The COUNT(*) behind Refresh now completes on a worker, so the status line cannot be
        // computed by the caller that asked for the refresh - it would read the previous length.
        // Recomputing it when the count actually lands keeps every existing Refresh call site
        // correct without each one having to await. Spec §4.2, §6.
        VirtualCollection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PagedVideoCollection.Count))
            {
                UpdateStatusText();
            }
        };

        // The source-folder, tag and pinned-folder reads, the schema migration and the
        // FileSystemWatcher setup all moved to InitializeAsync (spec §6). Everything above this point
        // is object construction only - no database or filesystem I/O - so the view-model graph the
        // x:Bind bindings need exists immediately without the window waiting on disk.

        if (App.CurrentWindow != null)
        {
            // Held so Dispose can unsubscribe: without it this view-model stays reachable from the
            // window's event list after teardown, and with it every object it owns. Spec §6.
            _windowClosedHandler = (s, e) => Dispose();
            App.CurrentWindow.Closed += _windowClosedHandler;
        }
    }

    private Windows.Foundation.TypedEventHandler<object, Microsoft.UI.Xaml.WindowEventArgs>? _windowClosedHandler;

    // Guards the query paths against running before InitializeAsync has migrated the schema. A filter
    // or sort change cannot happen before the window is up in practice, but on a first-ever launch the
    // tables would not exist yet and the query would throw inside a XAML callback.
    private bool _isInitialized;
    private bool _initializeStarted;

    // Implements spec §4.2 & §6: Performs the startup database and filesystem work off the UI thread.
    // Constructing the view-model graph is cheap; the schema migration, the initial reads and the
    // watcher setup are not. Running them in the constructor put all of them on the window's critical
    // path, where a disconnected source-folder drive letter could stall the first frame for the OS
    // timeout. Called once from MainPage.Loaded.
    public async Task InitializeAsync()
    {
        if (_initializeStarted) return;
        _initializeStarted = true;

        try
        {
            // 1. Schema migration plus the three opening reads. None of this touches XAML, so it all
            //    runs on one worker hop rather than three.
            var startup = await Task.Run(() =>
            {
                _migrationRunner.EnsureMigrated();

                var folders = _sourceFolderRepository.GetAll().ToList();
                var tags = _tagRepository.GetAllTags().ToList();
                var pinned = _pinnedFolderRepository.GetAll().ToList();

                return (Folders: folders, Tags: tags, Pinned: pinned);
            }).ConfigureAwait(true);

            // 2. Publish into the bound collections. UI thread, but pure in-memory work.
            SourceFolders.Clear();
            foreach (var folder in startup.Folders)
            {
                SourceFolders.Add(folder);
            }
            OnPropertyChanged(nameof(HasSourceFolders));

            AvailableTags.Clear();
            foreach (var tag in startup.Tags)
            {
                AvailableTags.Add(tag);
            }

            LeftRail.SetPinnedFolders(startup.Pinned);
            _ = LeftRail.InitializeTreeAsync();

            // 3. The schema now exists, so queries are safe.
            _isInitialized = true;

            await VirtualCollection.RefreshAsync().ConfigureAwait(true);
            UpdateStatusText();

            // Refresh dynamic filter options once schema and initial queries are ready
            AppDispatcher.Enqueue(() =>
            {
                RefreshAvailableDurations();
                UpdateAvailableResolutions();
            });

            var watchPaths = startup.Folders.Select(f => f.Path).ToList();
            await Task.Run(() => _folderWatcherService.StartWatching(watchPaths)).ConfigureAwait(true);

            LoadProblemFiles();
            await CheckPendingCrashRecoveryAsync().ConfigureAwait(true);

            // Pre-warm LibVLC native engine on background thread so first video playback does not stall UI thread
            _ = Task.Run(() => VideoSorter.App.Services.VlcPlaybackSession.EnsureCoreInitialized());


        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Deferred startup initialization failed");
            ShowInfoBar(
                "Startup",
                $"Could not finish loading the library: {ex.Message}",
                InfoBarSeverity.Error);
        }
    }

    public LeftRailViewModel LeftRail { get; }
    public TransferQueueViewModel TransferQueue { get; } = new();
    public PagedVideoCollection VirtualCollection { get; }
    public DuplicateViewModel DuplicateViewModel { get; }
    public UndoService UndoService { get; } = new();
    public MediaCacheManager CacheManager { get; }

    // Implements spec §4.2: Exposes the probe's extended-metadata capability for the video info
    // dialog, which reads bitrate, frame rate, container and embedded capture date on demand rather
    // than storing them. Null only if the probe implementation does not support it.
    public IExtendedMediaProbe? ExtendedMediaProbe { get; }

    [ObservableProperty]
    public partial bool IsDuplicatesView { get; set; }

    [ObservableProperty]
    public partial bool IsProblemFilesView { get; set; }

    // Implements spec §4.2: Browsing - True when the main browsing surface is the active view.
    // The browse surface and the filter bar used to key off IsDuplicatesView alone, so entering the
    // Problem Files view left the whole browsing grid live and hit-testable underneath it, and left
    // a filter bar on screen whose controls filtered a list that was no longer showing.
    public bool IsBrowseView => !IsDuplicatesView && !IsProblemFilesView;

    // Implements spec §4.2: Browsing - Keeps IsBrowseView in step with the two mode flags.
    partial void OnIsDuplicatesViewChanged(bool value) => OnPropertyChanged(nameof(IsBrowseView));

    // Implements spec §4.2: Browsing - Keeps IsBrowseView in step with the two mode flags.
    partial void OnIsProblemFilesViewChanged(bool value) => OnPropertyChanged(nameof(IsBrowseView));

    // Implements spec §4.2: Browsing - True when the library has folders but the current
    // search/filter combination matches nothing, so the empty grid can explain itself.
    [ObservableProperty]
    public partial bool HasNoResults { get; set; }

    public bool CanUndo => UndoService.CanUndo;
    public bool CanRedo => UndoService.CanRedo;

    public ObservableCollection<SourceFolder> SourceFolders { get; } = new();
    public bool HasSourceFolders => SourceFolders.Count > 0;
    public ObservableCollection<Tag> AvailableTags { get; } = new();
    
    public ObservableCollection<ResolutionFilter> AvailableResolutions { get; } = new();
    public ObservableCollection<DurationBucketFilter> AvailableDurations { get; } = new();
    
    public ObservableCollection<ProblemFileItem> ProblemFiles { get; } = new();
    private const int MaxSkippedConflicts = 200;
    private readonly List<ProblemFileItem> _skippedConflicts = new();


    private void AddSkippedConflict(ProblemFileItem item)
    {
        lock (_skippedConflicts)
        {
            if (_skippedConflicts.Count >= MaxSkippedConflicts)
            {
                _skippedConflicts.RemoveAt(0);
            }
            _skippedConflicts.Add(item);
        }
    }


    public bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchText) ||
        SelectedDurationBucket != DurationBucketFilter.All ||
        SelectedResolution != ResolutionFilter.All ||
        SelectedDateFilter != DateFilter.All ||
        SelectedSourceFolder != null ||
        SelectedTagFilter != null ||
        !string.IsNullOrEmpty(SelectedFolderPath) ||
        SelectedSortField != VideoSortField.None ||
        SelectedSortDirection != SortDirection.Ascending;

    public Tag? SelectedTagFilter
    {
        get => _selectedTagFilter;
        set
        {
            if (SetProperty(ref _selectedTagFilter, value))
            {
                OnPropertyChanged(nameof(HasActiveFilters));
                ApplyFilter();
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                OnPropertyChanged(nameof(HasActiveFilters));
                // Debounce search query changes by 300ms
                _searchDebounceTimer.Change(300, Timeout.Infinite);
            }
        }
    }

    public DurationBucketFilter SelectedDurationBucket
    {
        get => _selectedDurationBucket;
        set
        {
            if (SetProperty(ref _selectedDurationBucket, value))
            {
                OnPropertyChanged(nameof(HasActiveFilters));
                ApplyFilter();
            }
        }
    }

    public ResolutionFilter SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (SetProperty(ref _selectedResolution, value))
            {
                OnPropertyChanged(nameof(HasActiveFilters));
                ApplyFilter();
            }
        }
    }

    public DateFilter SelectedDateFilter
    {
        get => _selectedDateFilter;
        set
        {
            if (SetProperty(ref _selectedDateFilter, value))
            {
                OnPropertyChanged(nameof(HasActiveFilters));
                ApplyFilter();
            }
        }
    }

    public SourceFolder? SelectedSourceFolder
    {
        get => _selectedSourceFolder;
        set
        {
            if (SetProperty(ref _selectedSourceFolder, value))
            {
                SelectedFolderPath = value?.Path;
                OnPropertyChanged(nameof(HasActiveFilters));
                ApplyFilter();
                UpdateAvailableResolutions();
            }
        }
    }

    // Declared as partial properties rather than fields so the CsWinRT source generators can emit the
    // WinRT marshalling code that x:Bind needs (see MVVMTK0045). Defaults that differ from the CLR
    // default are assigned in the constructor, since partial properties cannot carry an initializer.
    [ObservableProperty]
    public partial VideoSortField SelectedSortField { get; set; }

    [ObservableProperty]
    public partial SortDirection SelectedSortDirection { get; set; }

    [ObservableProperty]
    public partial bool IsGridView { get; set; }

    [ObservableProperty]
    public partial bool IsListView { get; set; }

    [ObservableProperty]
    public partial bool IsSingleView { get; set; }

    /// <summary>
    /// Current zoom size for the thumbnail grid view in pixels. Spec §4.2.
    /// </summary>
    [ObservableProperty]
    public partial double GridZoomSize { get; set; } = 260;

    [ObservableProperty]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    public partial string InfoBarTitle { get; set; }

    [ObservableProperty]
    public partial string InfoBarMessage { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity InfoBarSeverity { get; set; }

    [ObservableProperty]
    public partial bool IsInfoBarOpen { get; set; }

    [ObservableProperty]
    public partial string InfoBarActionButtonContent { get; set; }

    [ObservableProperty]
    public partial System.Windows.Input.ICommand? InfoBarActionCommand { get; set; }

    [ObservableProperty]
    public partial Microsoft.UI.Xaml.Visibility InfoBarActionButtonVisibility { get; set; }

    [ObservableProperty]
    public partial int SelectedItemsCount { get; set; }

    [ObservableProperty]
    public partial string SelectedCountText { get; set; }

    [ObservableProperty]
    public partial string? SelectedFolderPath { get; set; }

    // Suspends ApplyFilter while several filter properties are being changed together. Resetting the
    // filter bar raises one SelectionChanged per combo box, and each of those used to run a full
    // COUNT(*) and raise a collection reset - six round trips and six re-layouts to reach a state the
    // last one alone would have produced. Nested via a counter so callers can compose. Spec §4.2.
    private int _filterUpdateDepth;

    // Implements spec §4.2: Browsing - Begins a batch of filter changes; pair with EndFilterUpdate.
    public void BeginFilterUpdate() => _filterUpdateDepth++;

    // Implements spec §4.2: Browsing - Ends a batch of filter changes and applies the composed result once.
    public void EndFilterUpdate()
    {
        if (_filterUpdateDepth > 0) _filterUpdateDepth--;
        if (_filterUpdateDepth == 0) ApplyFilter();
    }

    // Implements spec §4.2: Browsing - Applies composed VideoQueryFilter to virtual collection via SQL
    public void ApplyFilter()
    {
        // Before InitializeAsync has migrated the schema there is nothing to query, and on a
        // first-ever launch the tables do not exist yet. The refresh in InitializeAsync applies
        // whatever filter state has accumulated by then.
        if (!_isInitialized) return;

        // Mid-batch: the closing EndFilterUpdate applies the composed filter once.
        if (_filterUpdateDepth > 0) return;

        var filter = new VideoQueryFilter
        {
            SearchQuery = SearchText,
            SourceFolderId = SelectedSourceFolder?.Id,
            FolderPathPrefix = SelectedFolderPath,
            DurationBucket = SelectedDurationBucket,
            Resolution = SelectedResolution,
            Date = SelectedDateFilter,
            TagId = SelectedTagFilter?.Id
        };
        VirtualCollection.SetFilter(filter);
        UpdateStatusText();
    }

    public void SaveDurationFilters(string commaSeparatedFilters)
    {
        _settingsRepository.SetSetting("enabled_duration_filters", commaSeparatedFilters);
        RefreshAvailableDurations();
    }

    public void RefreshAvailableDurations()
    {
        AvailableDurations.Clear();
        AvailableDurations.Add(DurationBucketFilter.All);
        
        string saved = _settingsRepository.GetSetting("enabled_duration_filters", "");
        if (string.IsNullOrEmpty(saved))
        {
            AvailableDurations.Add(DurationBucketFilter.Under30Sec);
            AvailableDurations.Add(DurationBucketFilter.Sec30To60);
            AvailableDurations.Add(DurationBucketFilter.Min1To2);
            AvailableDurations.Add(DurationBucketFilter.Min2To5);
            AvailableDurations.Add(DurationBucketFilter.Min5To10);
            AvailableDurations.Add(DurationBucketFilter.Min10To20);
            AvailableDurations.Add(DurationBucketFilter.Min20To30);
            AvailableDurations.Add(DurationBucketFilter.Min30To60);
            AvailableDurations.Add(DurationBucketFilter.Hr1To2);
            AvailableDurations.Add(DurationBucketFilter.Hr2To3);
            AvailableDurations.Add(DurationBucketFilter.Hr3To5);
            AvailableDurations.Add(DurationBucketFilter.Hr5To10);
            AvailableDurations.Add(DurationBucketFilter.Hr10To15);
            AvailableDurations.Add(DurationBucketFilter.Hr15To20);
            AvailableDurations.Add(DurationBucketFilter.Over20Hr);
        }
        else
        {
            var parts = saved.Split(',', StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts)
            {
                if (Enum.TryParse<DurationBucketFilter>(p, out var val))
                {
                    AvailableDurations.Add(val);
                }
            }
        }

        if (!AvailableDurations.Contains(SelectedDurationBucket))
        {
            SelectedDurationBucket = DurationBucketFilter.All;
        }
    }

    private async void UpdateAvailableResolutions()
    {
        if (!_isInitialized) return;
        long? sourceFolderId = SelectedSourceFolder?.Id;
        string? folderPath = SelectedFolderPath;

        var resolutions = await Task.Run(() =>
            _videoRepository.GetAvailableResolutions(sourceFolderId, folderPath).OrderBy(x => x).ToList());

        AvailableResolutions.Clear();
        AvailableResolutions.Add(ResolutionFilter.All);
        foreach (var r in resolutions)
        {
            AvailableResolutions.Add(r);
        }

        if (!AvailableResolutions.Contains(SelectedResolution))
        {
            SelectedResolution = ResolutionFilter.All;
        }
    }

    // Implements spec §4.2: Browsing - Resets all search and filter fields
    [RelayCommand]
    private void ClearFilters()
    {
        BeginFilterUpdate();
        try
        {
            ClearFilterState();
        }
        finally
        {
            EndFilterUpdate();
        }
    }

    // Implements spec §4.2: Browsing - Resets every filter field without querying. Callers wrap this
    // in Begin/EndFilterUpdate so the reset costs a single query.
    private void ClearFilterState()
    {
        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));

        _selectedDurationBucket = DurationBucketFilter.All;
        OnPropertyChanged(nameof(SelectedDurationBucket));

        _selectedResolution = ResolutionFilter.All;
        OnPropertyChanged(nameof(SelectedResolution));

        _selectedDateFilter = DateFilter.All;
        OnPropertyChanged(nameof(SelectedDateFilter));

        _selectedSourceFolder = null;
        OnPropertyChanged(nameof(SelectedSourceFolder));

        _selectedTagFilter = null;
        OnPropertyChanged(nameof(SelectedTagFilter));

        SelectedFolderPath = null;
        if (LeftRail != null)
        {
            LeftRail.SelectedTreeNode = null;
            LeftRail.SelectedPinnedFolder = null;
        }

        SelectedSortField = VideoSortField.None;
        SelectedSortDirection = SortDirection.Ascending;
        OnPropertyChanged(nameof(HasActiveFilters));
    }

    // Implements spec §4.7: Loads all available preset and custom tags from SQLite database
    public void LoadAvailableTags()
    {
        AvailableTags.Clear();
        var tags = _tagRepository.GetAllTags();
        foreach (var t in tags)
        {
            AvailableTags.Add(t);
        }
    }

    // Implements spec §4.7 & §4.4: Executes bulk tag application or removal as a single journaled operation
    public async Task ExecuteTagOperationAsync(
        IEnumerable<(long VideoId, string SourcePath)> targets,
        long tagId,
        bool isApplying = true)
    {
        var targetList = targets?.ToList();
        if (targetList == null || targetList.Count == 0) return;

        var command = new TagCommand(_logRepo, _tagRepository, targetList, tagId, isApplying);

        // Command.Execute is synchronous and writes the journal plus one row per target. This method
        // is declared async but had no await, so the whole batch ran on the UI thread.
        var result = await Task.Run(command.Execute);

        if (result.IsSuccess || result.SucceededCount > 0)
        {
            UndoService.PushCommand(command);
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));

            VirtualCollection.Refresh();
            UpdateStatusText();

            var tagObj = _tagRepository.GetTagById(tagId);
            string tagName = tagObj?.Name ?? "tag";
            string actionText = isApplying ? "Applied" : "Removed";
            string msg = $"{actionText} '{tagName}' tag on {result.SucceededCount} video(s).";

            ShowInfoBar("Tagging", msg, InfoBarSeverity.Success, "Undo", UndoCommand);
        }
        else
        {
            string err = string.Join("; ", result.Errors);
            ShowInfoBar("Tagging Failed", $"Tag operation failed: {err}", InfoBarSeverity.Error);
        }
    }

    // Implements spec §4.7: Creates a new custom free-text tag (is_preset = 0) in SQLite database
    public Tag CreateCustomTag(string name, string colorHex = "#007AFF")
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Tag name cannot be empty.", nameof(name));

        var existing = _tagRepository.GetTagByName(name.Trim());
        if (existing != null) return existing;

        var newTag = new Tag
        {
            Name = name.Trim(),
            Color = string.IsNullOrWhiteSpace(colorHex) ? "#007AFF" : colorHex.Trim(),
            IsPreset = false
        };

        _tagRepository.AddTag(newTag);
        LoadAvailableTags();
        return newTag;
    }

    // Implements spec §4.2: Browsing - Loads source folders from database and syncs watcher
    public void LoadSourceFolders()
    {
        SourceFolders.Clear();
        var folders = _sourceFolderRepository.GetAll();
        foreach (var f in folders)
        {
            SourceFolders.Add(f);
        }
        _folderWatcherService?.StartWatching(SourceFolders.Select(f => f.Path));
        OnPropertyChanged(nameof(HasSourceFolders));
        if (LeftRail != null)
        {
            _ = LeftRail.InitializeTreeAsync();
        }
    }

    // Implements spec §4.1, §4.12, §4.13: Problem Files Panel - Queries corrupt, permission_denied & skipped conflicts into one unified collection
    public async Task LoadProblemFilesAsync()
    {
        var items = await Task.Run(() =>
        {
            var list = new List<ProblemFileItem>();

            // 1. Corrupt files from SQLite
            var corruptVideos = _videoRepository.GetByStatus(VideoStatus.Corrupt);
            foreach (var v in corruptVideos)
            {
                list.Add(new ProblemFileItem
                {
                    Path = v.Path,
                    Filename = v.Filename,
                    ProblemType = ProblemType.Corrupt,
                    Details = "File metadata or stream decoding failed. The media file is truncated, damaged, or unreadable by FFmpeg.",
                    ActionableOptions = new List<string>
                    {
                        "Verify the file plays in external media players (such as VLC).",
                        "Ensure the file was not partially downloaded or corrupted during transfer.",
                        "Try re-probing the file after replacing or repairing it."
                    },
                    Timestamp = DateTime.Now
                });
            }

            // 2. Permission-denied files/directories from SQLite
            var permDeniedVideos = _videoRepository.GetByStatus(VideoStatus.PermissionDenied);
            foreach (var v in permDeniedVideos)
            {
                list.Add(new ProblemFileItem
                {
                    Path = v.Path,
                    Filename = v.Filename,
                    ProblemType = ProblemType.PermissionDenied,
                    Details = "Windows file security permissions blocked ClipView from reading or accessing this file or folder.",
                    ActionableOptions = new List<string>
                    {
                        "Open Windows File Explorer, right-click the folder, select Properties -> Security tab, and grant your account Read/Write permissions.",
                        "Ensure the file or directory is not locked exclusively by another program or owned by another user.",
                        "Run ClipView with access privileges to this directory or relocate the folder to a user-accessible location.",
                        "Remove and re-add the source folder once permissions have been resolved."
                    },
                    Timestamp = DateTime.Now
                });
            }

            // 3. Skipped conflict items
            lock (_skippedConflicts)
            {
                list.AddRange(_skippedConflicts);
            }

            return list;
        });

        AppDispatcher.Enqueue(() =>
        {
            ProblemFiles.Clear();
            foreach (var item in items)
            {
                ProblemFiles.Add(item);
            }
        });
    }

    public void LoadProblemFiles()
    {
        _ = LoadProblemFilesAsync();
    }

    // Implements spec §4.4: Crash Recovery - Checks for pending or partially committed operations from unclean shutdown
    public async Task CheckPendingCrashRecoveryAsync()
    {
        // A cross-volume transfer copies to a temp file and renames it into place. The in-process
        // cleanup only runs when the copy's own catch block does, so a hard crash mid-transfer
        // strands the partial file next to the user's videos, where nothing would ever remove it.
        // Swept on the same startup pass that handles the interrupted operation itself. Spec §4.4.
        // Snapshotted here rather than inside the worker: BuildManagedRoots reads the observable
        // collections backing the left rail, which belong to the UI thread.
        var sweepRoots = BuildManagedRoots();

        await Task.Run(() =>
        {
            try
            {
                int removed = TransferQueueService.CleanUpAbandonedTempFiles(sweepRoots);
                if (removed > 0)
                {
                    Serilog.Log.Information("Removed {Count} abandoned transfer temp file(s) from a previous session.", removed);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Abandoned transfer temp-file sweep failed.");
            }
        });

        var pending = _crashRecoveryService.GetPendingOperations();
        if (pending.Count > 0)
        {
            if (CrashRecoveryHandler != null)
            {
                var choice = await CrashRecoveryHandler(pending);
                switch (choice)
                {
                    case CrashRecoveryUserChoice.Resume:
                        await ResumePendingOperationsAsync();
                        break;
                    case CrashRecoveryUserChoice.Rollback:
                        await RollbackPendingOperationsAsync();
                        break;
                    case CrashRecoveryUserChoice.Discard:
                        await DiscardPendingOperationsAsync();
                        break;
                }
            }
            else
            {
                var firstRecord = pending[0];
                string opType = firstRecord.Header.OperationType;
                ShowInfoBar(
                    "Interrupted Operation",
                    $"Found {pending.Count} unfinished '{opType}' operation(s) from a previous session.",
                    InfoBarSeverity.Warning,
                    "Resume",
                    ResumePendingOperationsCommand);
            }
        }
    }

    public void CheckPendingCrashRecovery()
    {
        _ = CheckPendingCrashRecoveryAsync();
    }

    // Implements spec §4.4: Crash Recovery - Resumes all pending operations
    [RelayCommand]
    public async Task ResumePendingOperationsAsync()
    {
        var pending = _crashRecoveryService.GetPendingOperations();
        int resumed = 0;
        foreach (var record in pending)
        {
            var result = await Task.Run(() => _crashRecoveryService.ResumeOperation(record.Header.Id));
            if (result.IsSuccess || result.SucceededCount > 0) resumed++;
        }
        VirtualCollection.Refresh();
        UpdateStatusText();
        ShowTransientStatus($"Resumed {resumed} interrupted operation(s).");
    }

    // Implements spec §4.4: Crash Recovery - Rolls back all pending operations
    [RelayCommand]
    public async Task RollbackPendingOperationsAsync()
    {
        var pending = _crashRecoveryService.GetPendingOperations();
        int rolledBack = 0;
        foreach (var record in pending)
        {
            var result = await Task.Run(() => _crashRecoveryService.RollbackOperation(record.Header.Id));
            if (result.IsSuccess || result.SucceededCount > 0) rolledBack++;
        }
        VirtualCollection.Refresh();
        UpdateStatusText();
        ShowTransientStatus($"Rolled back {rolledBack} interrupted operation(s).");
    }

    // Implements spec §4.4: Crash Recovery - Discards all pending operations without modifying files
    [RelayCommand]
    public async Task DiscardPendingOperationsAsync()
    {
        var pending = _crashRecoveryService.GetPendingOperations();
        int discarded = 0;
        foreach (var record in pending)
        {
            if (_logRepo.UpdateStatus(record.Header.Id, "discarded"))
            {
                discarded++;
            }
        }
        UpdateStatusText();
        ShowTransientStatus($"Discarded {discarded} interrupted operation log(s).");
        await Task.CompletedTask;
    }


    // Implements spec §4.2: Browsing - Adds a new source folder and scans it
    public async Task AddFolderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string normalized = Path.GetFullPath(path);

        await ScanFolderAsync(normalized);
        LoadSourceFolders();
        if (LeftRail != null)
        {
            await LeftRail.InitializeTreeAsync();
        }
        _folderWatcherService.AddFolder(normalized);
        SelectedSourceFolder = SourceFolders.FirstOrDefault(f => string.Equals(f.Path, normalized, StringComparison.OrdinalIgnoreCase));
    }

    // Implements spec §4.2: Browsing - Removes a source folder by its directory path
    public void RemoveFolderByPath(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string normalized = Path.GetFullPath(folderPath);

        var existing = _sourceFolderRepository.GetByPath(normalized);
        if (existing != null)
        {
            RemoveFolder(existing);
        }
        else
        {
            _folderWatcherService.RemoveFolder(normalized);
            _videoRepository.DeleteByPathPrefix(normalized);
            LoadSourceFolders();
            if (LeftRail != null)
            {
                _ = LeftRail.InitializeTreeAsync();
            }
            VirtualCollection.Refresh();
            ApplyFilter();
            UpdateAvailableResolutions();
            RefreshAvailableDurations();
            UpdateStatusText();
            ShowTransientStatus($"Removed source folder '{normalized}' and its indexed records.");
        }
    }

    // Implements spec §4.2: Browsing - Removes a source folder and its indexed records
    public void RemoveFolder(SourceFolder folder)
    {
        if (folder == null) return;
        _folderWatcherService.RemoveFolder(folder.Path);
        _sourceFolderRepository.Delete(folder.Id);

        var videosInFolder = _videoRepository.DeleteBySourceFolder(folder.Id);
        _videoRepository.DeleteByPathPrefix(folder.Path);
        using var connection = _connectionFactory.CreateConnection();
        foreach (var v in videosInFolder)
        {
            DeleteCacheForVideo(v, connection);
        }

        LoadSourceFolders();

        bool wasSelected = SelectedSourceFolder?.Id == folder.Id ||
                           (!string.IsNullOrEmpty(SelectedFolderPath) && SelectedFolderPath.StartsWith(folder.Path, StringComparison.OrdinalIgnoreCase));

        if (wasSelected)
        {
            _selectedSourceFolder = null;
            OnPropertyChanged(nameof(SelectedSourceFolder));
            SelectedFolderPath = null;
            if (LeftRail != null)
            {
                LeftRail.SelectedTreeNode = null;
            }
        }

        if (LeftRail != null)
        {
            _ = LeftRail.InitializeTreeAsync();
        }

        VirtualCollection.Refresh();
        ApplyFilter();
        UpdateAvailableResolutions();
        RefreshAvailableDurations();
        UpdateStatusText();
        ShowTransientStatus($"Removed source folder '{folder.Path}' and its indexed records.");
    }

    public void DeleteCacheForVideo(Video video)
    {
        if (video == null) return;

        using var connection = _connectionFactory.CreateConnection();
        DeleteCacheForVideo(video, connection);
    }

    // Implements spec §4.11: Removes a video's cached thumbnail and scrub strip using a caller-owned
    // connection, so bulk removals pay for one connection rather than one per video.
    private void DeleteCacheForVideo(Video video, System.Data.IDbConnection connection)
    {
        if (video == null) return;
        string cacheKey = MediaCacheManager.GenerateCacheKey(video.Path, video.DateModified, video.SizeBytes);

        connection.Execute("DELETE FROM ThumbnailCache WHERE cache_key = @CacheKey OR file_path = @Path;", new { CacheKey = cacheKey, Path = video.Path });
        connection.Execute("DELETE FROM ScrubStrips WHERE cache_key = @CacheKey OR file_path = @Path;", new { CacheKey = cacheKey, Path = video.Path });

        string thumbPath = CacheManager.GetThumbnailPath(cacheKey);
        if (File.Exists(thumbPath))
        {
            try { File.Delete(thumbPath); } catch { }
        }

        string scrubDir = System.IO.Path.Combine(CacheManager.ScrubStripsDirectory, cacheKey);
        if (Directory.Exists(scrubDir))
        {
            try { Directory.Delete(scrubDir, true); } catch { }
        }
    }

    partial void OnSelectedFolderPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
    }

    // Implements spec §4.2: Browsing - Handles sort field changes via SQL index query
    partial void OnSelectedSortFieldChanged(VideoSortField value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        if (!_isInitialized) return;
        VirtualCollection.SetSort(value, SelectedSortDirection);
        UpdateStatusText();
    }

    // Implements spec §4.2: Browsing - Handles sort direction changes via SQL index query
    partial void OnSelectedSortDirectionChanged(SortDirection value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        if (!_isInitialized) return;
        VirtualCollection.SetSort(SelectedSortField, value);
        UpdateStatusText();
    }

    // Implements spec §4.2: Browsing - Sets specific view mode (Grid, List, Single)
    public void SetViewMode(string mode)
    {
        switch (mode.ToLowerInvariant())
        {
            case "grid":
                IsGridView = true;
                IsListView = false;
                IsSingleView = false;
                break;
            case "list":
                IsGridView = false;
                IsListView = true;
                IsSingleView = false;
                break;
            case "single":
                IsGridView = false;
                IsListView = false;
                IsSingleView = true;
                break;
        }
    }

    // Implements spec §4.2: Browsing - Toggles view mode between thumbnail grid, metadata list, and single view
    [RelayCommand]
    private void ToggleViewMode()
    {
        if (IsGridView) SetViewMode("list");
        else if (IsListView) SetViewMode("single");
        else SetViewMode("grid");
    }

    [RelayCommand]
    private void SelectGridView() => SetViewMode("grid");

    [RelayCommand]
    private void SelectListView() => SetViewMode("list");

    [RelayCommand]
    private void SelectSingleView() => SetViewMode("single");

    // Implements spec §4.2: Browsing - Toggles ascending / descending sort direction
    [RelayCommand]
    private void ToggleSortDirection()
    {
        SelectedSortDirection = SelectedSortDirection == SortDirection.Ascending
            ? SortDirection.Descending
            : SortDirection.Ascending;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        if (_windowClosedHandler != null && App.CurrentWindow != null)
        {
            App.CurrentWindow.Closed -= _windowClosedHandler;
            _windowClosedHandler = null;
        }

        _searchDebounceTimer?.Dispose();
        _infoBarDismissTimer?.Dispose();
        _transientStatusTimer?.Dispose();

        if (_scanCts != null)
        {
            try
            {
                _scanCts.Cancel();
            }
            catch (ObjectDisposedException) { }
            _scanCts.Dispose();
            _scanCts = null;
        }

        // Stops the watchers and, more importantly, the reconciliation timer: a pass started after
        // this point would keep walking the library and writing to the database on the way out.
        _folderWatcherService?.Dispose();
    }

    // Implements spec §4.2: Browsing - Sets specific sort field
    [RelayCommand]
    private void SetSortField(string fieldName)
    {
        if (Enum.TryParse<VideoSortField>(fieldName, true, out var result))
        {
            SelectedSortField = result;
        }
    }

    // Implements spec §4.1 & §4.2: Scanning & Indexing - Runs Phase 1 fast scan and Phase 2 incremental background probe
    public async Task ScanFolderAsync(string folderPath)
    {
        if (IsScanning) return;

        IsScanning = true;

        // The previous scan's source was leaked here on every scan; a CancellationTokenSource owns a
        // timer registration and must be disposed. Spec §6.
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        StatusMessage = "Starting Phase 1 filesystem scan...";

        DateTime lastRefreshTime = DateTime.MinValue;

        var progress = new Progress<ScanProgressReport>(report =>
        {
            if (report.Phase == ScanPhase.Phase1_FilesystemScan)
            {
                StatusMessage = $"Phase 1 Scan: {report.FilesProcessed} files discovered...";
                if ((DateTime.UtcNow - lastRefreshTime).TotalMilliseconds >= 500)
                {
                    lastRefreshTime = DateTime.UtcNow;
                    VirtualCollection.Refresh();
                    UpdateStatusText();
                }
            }
            else if (report.Phase == ScanPhase.Phase2_MediaProbe)
            {
                StatusMessage = $"Phase 2 Media Probe: {report.FilesProcessed} / {report.TotalFilesDiscovered} probed...";
                if (report.ProbedVideos.Count > 0)
                {
                    foreach (var probed in report.ProbedVideos)
                    {
                        VirtualCollection.UpdateVideo(probed);
                    }
                }
                else if ((DateTime.UtcNow - lastRefreshTime).TotalMilliseconds >= 500)
                {
                    lastRefreshTime = DateTime.UtcNow;
                    VirtualCollection.Refresh();
                    UpdateStatusText();
                }
            }
        });

        try
        {
            var result = await _libraryScanner.ScanAsync(new[] { folderPath }, progress, _scanCts.Token);
            LoadSourceFolders();
            VirtualCollection.Refresh();
            UpdateStatusText();
            // Was a full-width notification quoting two phase timings in milliseconds. The timings
            // are diagnostics, not something the user asked for, and the bar reflowed the grid the
            // moment a scan finished. Spec §4.2.
            ShowTransientStatus($"Scan complete — discovered {result.DiscoveredCount} videos.");
            Serilog.Log.Information(
                "Scan complete: {Count} videos, phase 1 {Phase1}ms, phase 2 {Phase2}s",
                result.DiscoveredCount,
                result.Phase1Duration.TotalMilliseconds,
                result.Phase2Duration.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            ShowTransientStatus("Scan cancelled.");
        }
        catch (Exception ex)
        {
            ShowInfoBar("Scan Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            IsScanning = false;
        }
    }

    // Implements spec §4.2: Browsing - Updates selection count text
    public void UpdateSelectionCount(int selectedCount)
    {
        SelectedItemsCount = selectedCount;
        SelectedCountText = selectedCount == 1 ? "1 item selected" : $"{selectedCount} items selected";
    }

    private void UpdateStatusText()
    {
        HasNoResults = HasSourceFolders && VirtualCollection.Count == 0;

        // A transient confirmation outranks the computed summary until it expires. Most callers that
        // report an outcome also refresh the collection, which lands here microseconds later and
        // would otherwise erase the message before it was ever read. Spec §4.2.
        if (_transientStatus != null)
        {
            StatusMessage = _transientStatus;
            return;
        }

        string filterInfo = string.IsNullOrWhiteSpace(SearchText) ? "" : $" matching '{SearchText}'";
        string folderInfo = string.IsNullOrWhiteSpace(SelectedFolderPath) ? "" : $" in '{System.IO.Path.GetFileName(SelectedFolderPath.TrimEnd('\\', '/'))}'";
        string sortInfo = SelectedSortField == VideoSortField.None ? "" : $" sorted by {SelectedSortField} ({SelectedSortDirection})";
        StatusMessage = $"Showing {VirtualCollection.Count} videos{folderInfo}{filterInfo}{sortInfo}";
    }

    /// <summary>
    /// Reports a routine outcome on the bottom status bar rather than the notification bar. Used for
    /// the confirmations and no-op notices that do not need acknowledging - they were the bulk of the
    /// interruptions, and each one reflowed the whole grid on the way in and out. Spec §4.2.
    /// </summary>
    /// <param name="message">Short past-tense summary of what happened.</param>
    private void ShowTransientStatus(string message)
    {
        _transientStatus = message;
        StatusMessage = message;
        _transientStatusTimer.Change(TransientStatusDuration, Timeout.InfiniteTimeSpan);
    }

    private void ShowInfoBar(
        string title,
        string message,
        InfoBarSeverity severity,
        string? actionButtonContent = null,
        System.Windows.Input.ICommand? actionCommand = null)
    {
        bool hasAction = !string.IsNullOrEmpty(actionButtonContent) && actionCommand != null;

        InfoBarTitle = title;
        InfoBarMessage = message;
        InfoBarSeverity = severity;
        InfoBarActionButtonContent = actionButtonContent ?? string.Empty;
        InfoBarActionCommand = actionCommand;
        InfoBarActionButtonVisibility = hasAction
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
        IsInfoBarOpen = true;

        // Auto-dismiss all notifications (including success/undo notifications) after 5 seconds
        _infoBarDismissTimer.Change(InfoBarAutoDismiss, Timeout.InfiniteTimeSpan);
    }

    // Implements spec §4.10: Undo/Redo - Undoes the most recent file operation in current session
    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync()
    {
        var lastCmd = UndoService.PeekUndo();
        if (lastCmd == null) return;

        string opType = lastCmd.OperationType;
        var result = await UndoService.UndoAsync();

        VirtualCollection.Refresh();
        UpdateStatusText();
        NotifyUndoStateChanged();

        if (result.IsSuccess || result.SucceededCount > 0)
        {
            ShowInfoBar(
                "Undone",
                $"Undid {opType} operation ({result.SucceededCount} item(s)).",
                InfoBarSeverity.Informational,
                "Redo",
                RedoCommand);
        }
        else
        {
            ShowInfoBar(
                "Undo Failed",
                result.ErrorMessage ?? "Could not undo operation.",
                InfoBarSeverity.Error);
        }
    }

    // Implements spec §4.10: Undo/Redo - Redoes the most recently undone operation in current session
    [RelayCommand(CanExecute = nameof(CanRedo))]
    private async Task RedoAsync()
    {
        var lastCmd = UndoService.PeekRedo();
        if (lastCmd == null) return;

        string opType = lastCmd.OperationType;
        var cancellationToken = TransferQueue.StartNewTransfer();
        var result = await UndoService.RedoAsync(TransferQueue.Progress, cancellationToken);

        VirtualCollection.Refresh();
        UpdateStatusText();
        NotifyUndoStateChanged();

        if (result.IsSuccess || result.SucceededCount > 0)
        {
            ShowInfoBar(
                "Redone",
                $"Redid {opType} operation ({result.SucceededCount} item(s)).",
                InfoBarSeverity.Success,
                "Undo",
                UndoCommand);
        }
        else
        {
            ShowInfoBar(
                "Redo Failed",
                result.ErrorMessage ?? "Could not redo operation.",
                InfoBarSeverity.Error);
        }
    }

    private void NotifyUndoStateChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    // Implements spec §4.4 & Phase 12: Executes bulk sort operation (Move or Copy) through Phase 9 command layer
    public async Task ExecuteSortOperationAsync(
        IEnumerable<(string SourcePath, long? VideoId)> items,
        string targetFolder,
        Func<string, Task<ConflictResolution>>? promptCallback = null,
        string? forcedOperation = null)
    {
        var itemList = items.Where(x => !string.IsNullOrWhiteSpace(x.SourcePath)).ToList();
        if (itemList.Count == 0 || string.IsNullOrWhiteSpace(targetFolder))
        {
            return;
        }

        if (!Directory.Exists(targetFolder))
        {
            try
            {
                Directory.CreateDirectory(targetFolder);
            }
            catch (Exception ex)
            {
                ShowInfoBar("Error", $"Could not create target directory '{targetFolder}': {ex.Message}", InfoBarSeverity.Error);
                return;
            }
        }

        // Fill missing video IDs from repository where available
        for (int i = 0; i < itemList.Count; i++)
        {
            if (!itemList[i].VideoId.HasValue)
            {
                var v = _videoRepository.GetByPath(itemList[i].SourcePath);
                if (v != null)
                {
                    itemList[i] = (itemList[i].SourcePath, v.Id);
                }
            }
        }

        // 1. Determine operation type (Move vs Copy)
        string opType = forcedOperation ?? _settingsRepository.GetSetting("DefaultFileOperation", "move");
        bool isCopy = string.Equals(opType, "copy", StringComparison.OrdinalIgnoreCase);

        // 2. Resolve conflicts. The plan carries the destinations the user chose to overwrite, which
        // the command needs in order to refuse to clobber anything else (spec §4.4).
        var conflictPlan = await ConflictResolver.ResolvePlanAsync(itemList, targetFolder, promptCallback);
        var mappings = conflictPlan.Mappings;

        // Record skipped conflicts for Problem Files panel per spec §4.12
        var mappedSources = new HashSet<string>(mappings.Select(m => m.SourcePath), StringComparer.OrdinalIgnoreCase);
        foreach (var item in itemList)
        {
            if (!mappedSources.Contains(item.SourcePath))
            {
                string filename = Path.GetFileName(item.SourcePath);
                AddSkippedConflict(new ProblemFileItem
                {
                    Path = item.SourcePath,
                    Filename = filename,
                    ProblemType = ProblemType.SkippedConflict,
                    Details = $"File operation skipped: a file named '{filename}' already exists in target folder '{targetFolder}'.",
                    ActionableOptions = new List<string>
                    {
                        "Manually rename either the source file or destination file in Explorer.",
                        "Perform the move/copy operation again and select Overwrite or Auto-Rename."
                    },
                    Timestamp = DateTime.Now
                });

            }
        }
        LoadProblemFiles();

        if (mappings.Count == 0)
        {
            ShowTransientStatus("No files were moved or copied.");
            return;
        }

        // 3. Start Transfer Queue
        var cancellationToken = TransferQueue.StartNewTransfer();

        // 4. Create Command object
        IFileCommand command = isCopy
            ? new CopyCommand(_logRepo, mappings, targetFolder, _videoRepository, overwriteApprovedDestinations: conflictPlan.OverwriteApprovedDestinations)
            : new MoveCommand(_logRepo, mappings, targetFolder, _videoRepository, onMigrateCache: (src, dest, dateMod, size) => CacheManager.MigrateCache(src, dest, dateMod, size), sourceFolderRepo: _sourceFolderRepository, overwriteApprovedDestinations: conflictPlan.OverwriteApprovedDestinations);

        // 5. Execute Command
        try
        {
            var result = await command.ExecuteAsync(TransferQueue.Progress, cancellationToken);

            VirtualCollection.Refresh();
            UpdateStatusText();
            UpdateAvailableResolutions();

            if (result.IsSuccess || result.SucceededCount > 0)
            {
                UndoService.PushCommand(command);
                NotifyUndoStateChanged();
            }

            string actionVerb = isCopy ? "Copied" : "Moved";
            if (result.IsSuccess)
            {
                ShowInfoBar("Success", $"{actionVerb} {result.SucceededCount} video(s) to '{targetFolder}'.", InfoBarSeverity.Success, "Undo", UndoCommand);
            }
            else
            {
                ShowInfoBar("Partial Success", $"{actionVerb} {result.SucceededCount} video(s) to '{targetFolder}'. Failed: {result.FailedCount}.", InfoBarSeverity.Warning, "Undo", UndoCommand);
            }
        }
        catch (OperationCanceledException)
        {
            VirtualCollection.Refresh();
            UpdateStatusText();
            ShowTransientStatus("Transfer cancelled.");
        }
        catch (Exception ex)
        {
            VirtualCollection.Refresh();
            UpdateStatusText();
            ShowInfoBar("Error", $"Sort operation failed: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    // Implements spec §4.6: Executes rename command with DB row update and cache migration
    public async Task ExecuteRenameAsync(string sourcePath, long? videoId, string newFilename)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(newFilename)) return;

        var command = new RenameCommand(
            _logRepo,
            sourcePath,
            newFilename,
            videoId,
            _videoRepository,
            onMigrateCache: (src, dest, dateMod, size) => CacheManager.MigrateCache(src, dest, dateMod, size));

        // Journal write, File.Move and cache migration, none of which belong on the UI thread.
        var result = await Task.Run(command.Execute);
        if (result.IsSuccess)
        {
            UndoService.PushCommand(command);
            NotifyUndoStateChanged();
            VirtualCollection.Refresh();
            UpdateStatusText();
            ShowInfoBar("Renamed", $"Renamed '{Path.GetFileName(sourcePath)}' to '{newFilename}'.", InfoBarSeverity.Success, "Undo", UndoCommand);
        }
        else
        {
            ShowInfoBar("Rename Failed", result.ErrorMessage ?? "Could not rename file.", InfoBarSeverity.Error);
        }
    }

    // Implements spec §4.6: Path Safety - The folders this app manages: every added source folder plus
    // every pinned destination. This is the containment root set every deletion is validated against.
    private IReadOnlyCollection<string> BuildManagedRoots()
    {
        var roots = new List<string>();

        foreach (var folder in SourceFolders.ToArray())
        {
            if (!string.IsNullOrWhiteSpace(folder?.Path)) roots.Add(folder.Path);
        }

        foreach (var pinned in LeftRail.PinnedFolders.ToArray())
        {
            if (!string.IsNullOrWhiteSpace(pinned?.Path)) roots.Add(pinned.Path);
        }

        return roots;
    }

    // Implements spec §4.6: Executes delete operation (Recycle Bin by default, permanent delete if enabled in settings)
    public async Task ExecuteDeleteAsync(IEnumerable<(string Path, long? VideoId)> items, bool? overridePermanent = null)
    {
        var itemList = items.Where(x => !string.IsNullOrWhiteSpace(x.Path)).ToList();
        if (itemList.Count == 0) return;

        try
        {
            var allowedRoots = new List<string>(BuildManagedRoots());

            // One GetByPath round-trip per unresolved item; on a large selection that is thousands of
            // queries, and it all ran before this method's first await, so on the UI thread.
            await Task.Run(() =>
            {
                for (int i = 0; i < itemList.Count; i++)
                {
                    if (!itemList[i].VideoId.HasValue)
                    {
                        var v = _videoRepository.GetByPath(itemList[i].Path);
                        if (v != null)
                        {
                            itemList[i] = (itemList[i].Path, v.Id);
                        }
                    }
                }

                // A file the app itself moved to a one-off "Browse..." destination sits under no source
                // folder and no pinned folder, and would otherwise become undeletable from inside the
                // app. Such a target is accepted only when the database independently confirms that
                // exact path, so the extra row read happens for those outliers and not for every file.
                foreach (var item in itemList)
                {
                    if (PathSafetyValidator.IsContainedInAny(item.Path, allowedRoots)) continue;

                    var recorded = item.VideoId.HasValue
                        ? _videoRepository.GetById(item.VideoId.Value)
                        : _videoRepository.GetByPath(item.Path);

                    if (recorded != null &&
                        string.Equals(recorded.Path, item.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        var folder = Path.GetDirectoryName(recorded.Path);
                        if (!string.IsNullOrWhiteSpace(folder) && !allowedRoots.Contains(folder, StringComparer.OrdinalIgnoreCase))
                        {
                            allowedRoots.Add(folder);
                        }
                    }
                }
            });

            bool isPermanent = overridePermanent ?? (bool.TryParse(_settingsRepository.GetSetting("permanent_delete", "false"), out var pd) && pd);

            // One connection for the whole batch. The callback used to reach the public
            // DeleteCacheForVideo overload, which opens and closes its own connection per video - the
            // exact per-row cost the connection-taking overload below exists to avoid.
            using var cacheConnection = _connectionFactory.CreateConnection();

            var command = new DeleteCommand(
                _logRepo,
                itemList,
                isPermanent: isPermanent,
                videoRepo: _videoRepository,
                onDeleteVideoCache: v => DeleteCacheForVideo(v, cacheConnection),
                cacheBaseDir: CacheManager.ThumbnailsDirectory != null ? Path.GetDirectoryName(CacheManager.ThumbnailsDirectory) : null,
                allowedRoots: allowedRoots);

            // Deliberately NOT moved to a worker: the Recycle Bin path goes through SHFileOperation,
            // which the shell documents as wanting an STA caller. Program.Main is [STAThread]; the
            // thread pool is not. The expensive part of this method was the id resolution above.
            var result = command.Execute();

            VirtualCollection.Refresh();
            UpdateStatusText();

            if (result.IsSuccess || result.SucceededCount > 0)
            {
                // Note: Recycle Bin and permanent deletes are excluded from UndoService per spec §4.6
                string typeStr = isPermanent ? "Permanently deleted" : "Sent to Recycle Bin";
                ShowTransientStatus($"{typeStr} {result.SucceededCount} item(s).");
            }
            else
            {
                // The per-file reason - a path outside every managed folder, or one too long for the
                // shell delete API - is the actionable part. The rolled-up "N item(s) failed" is not.
                string detail = result.Errors.Count > 0
                    ? result.Errors[0]
                    : result.ErrorMessage ?? "Could not delete selected item(s).";
                ShowInfoBar("Delete Failed", detail, InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            // Reached from an async void click handler, so an escaping exception here would take the
            // process down rather than report a failed delete.
            Serilog.Log.Error(ex, "Delete operation failed");
            ShowInfoBar("Delete Failed", $"Could not delete selected item(s): {ex.Message}", InfoBarSeverity.Error);
        }
    }

    // Implements spec §4.6: Creates a new directory on disk
    public async Task<bool> CreateNewFolderAsync(string parentFolderPath, string newFolderName)
    {
        if (string.IsNullOrWhiteSpace(parentFolderPath) || string.IsNullOrWhiteSpace(newFolderName)) return false;

        try
        {
            string targetPath = Path.Combine(parentFolderPath, newFolderName);
            string validPath = PathSafetyValidator.ValidateDestinationPath(targetPath, parentFolderPath);

            if (Directory.Exists(validPath))
            {
                ShowInfoBar("Folder Exists", $"Folder '{newFolderName}' already exists.", InfoBarSeverity.Warning);
                return false;
            }

            Directory.CreateDirectory(validPath);
            ShowTransientStatus($"Created folder '{newFolderName}'.");
            return true;
        }
        catch (SecurityException ex)
        {
            ShowInfoBar("Invalid Folder Name", ex.Message, InfoBarSeverity.Error);
            return false;
        }
        catch (Exception ex)
        {
            ShowInfoBar("Error", $"Could not create folder '{newFolderName}': {ex.Message}", InfoBarSeverity.Error);
            return false;
        }
    }

    // Implements spec §4.5 & §9.3: Smart-Sort by Metadata - Executes bulk move into computed subfolders with single-batch journaled undo
    public async Task ExecuteSmartSortAsync(
        SmartSortCriterion criterion,
        IEnumerable<VideoDisplayModel>? explicitSelection = null,
        Func<string, Task<ConflictResolution>>? promptCallback = null)
    {
        List<(Video Video, string SourcePath)> videoItems;

        if (explicitSelection != null && explicitSelection.Any())
        {
            var targets = explicitSelection.ToList();
            videoItems = new List<(Video Video, string SourcePath)>(targets.Count);

            foreach (var displayModel in targets)
            {
                if (string.IsNullOrEmpty(displayModel.Path)) continue;
                var video = _videoRepository.GetById(displayModel.Id) ?? _videoRepository.GetByPath(displayModel.Path);
                if (video != null)
                {
                    videoItems.Add((video, displayModel.Path));
                }
            }

            if (videoItems.Count == 0)
            {
                ShowTransientStatus("Smart-sort: no valid video records found to sort.");
                return;
            }
        }
        else
        {
            // Sorting the whole filtered library used to ask for int.MaxValue rows in one query,
            // wrap every row in a VideoDisplayModel (a WinUI observable object, built on the UI
            // thread), then make two more repository round-trips per item to get the same row back.
            // Page the rows on a worker thread and use them directly instead.
            var filter = VirtualCollection.Filter;
            var sortField = VirtualCollection.SortField;
            var sortDirection = VirtualCollection.SortDirection;

            videoItems = await Task.Run(() =>
            {
                const int pageSize = 1000;
                var collected = new List<(Video Video, string SourcePath)>();

                for (int offset = 0; ; offset += pageSize)
                {
                    var (page, _) = _videoRepository.GetPagedSorted(filter, sortField, sortDirection, offset, pageSize);
                    var pageList = page.ToList();
                    if (pageList.Count == 0) break;

                    foreach (var video in pageList)
                    {
                        if (!string.IsNullOrEmpty(video.Path))
                        {
                            collected.Add((video, video.Path));
                        }
                    }

                    if (pageList.Count < pageSize) break;
                }

                return collected;
            });

            if (videoItems.Count == 0)
            {
                ShowTransientStatus("Smart-sort: no videos available to sort.");
                return;
            }
        }

        // Determine target root folder
        string? targetRoot = SelectedSourceFolder?.Path;
        if (string.IsNullOrEmpty(targetRoot))
        {
            var firstDir = Path.GetDirectoryName(videoItems[0].SourcePath);
            if (!string.IsNullOrEmpty(firstDir) && videoItems.All(i => string.Equals(Path.GetDirectoryName(i.SourcePath), firstDir, StringComparison.OrdinalIgnoreCase)))
            {
                targetRoot = firstDir;
            }
            else if (SourceFolders.Count > 0)
            {
                targetRoot = SourceFolders[0].Path;
            }
        }

        if (string.IsNullOrEmpty(targetRoot) || !Directory.Exists(targetRoot))
        {
            ShowInfoBar("Smart-Sort", "No target root folder available. Please select or add a source folder.", InfoBarSeverity.Warning);
            return;
        }

        // 1. Compute destination mappings and resolve conflicts using ConflictResolver.ResolvePlanAsync,
        // keeping the approved-overwrite destinations so the command can refuse every other collision.
        var allMappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
        var overwriteApproved = new List<string>();
        var itemsByFolder = videoItems
            .GroupBy(item => Path.Combine(targetRoot, SmartSortCommand.ComputeSubfolderName(item.Video, criterion, item.SourcePath)));

        foreach (var group in itemsByFolder)
        {
            string subfolderPath = group.Key;
            var subfolderItems = group.Select(i => (i.SourcePath, (long?)i.Video.Id)).ToList();
            var plan = await ConflictResolver.ResolvePlanAsync(subfolderItems, subfolderPath, promptCallback);
            allMappings.AddRange(plan.Mappings);
            overwriteApproved.AddRange(plan.OverwriteApprovedDestinations);
        }

        // 2. Record skipped conflicts for Problem Files panel per spec §4.12
        var mappedSources = new HashSet<string>(allMappings.Select(m => m.SourcePath), StringComparer.OrdinalIgnoreCase);
        foreach (var item in videoItems)
        {
            if (!mappedSources.Contains(item.SourcePath))
            {
                string filename = Path.GetFileName(item.SourcePath);
                string subfolder = SmartSortCommand.ComputeSubfolderName(item.Video, criterion, item.SourcePath);
                string subfolderPath = Path.Combine(targetRoot, subfolder);
                AddSkippedConflict(new ProblemFileItem
                {
                    Path = item.SourcePath,
                    Filename = filename,
                    ProblemType = ProblemType.SkippedConflict,
                    Details = $"Smart-sort skipped: a file named '{filename}' already exists in target folder '{subfolderPath}'.",
                    ActionableOptions = new List<string>
                    {
                        "Manually rename either the source file or destination file in Explorer.",
                        "Perform the smart-sort operation again and select Overwrite or Auto-Rename."
                    },
                    Timestamp = DateTime.Now
                });

            }
        }
        LoadProblemFiles();

        if (allMappings.Count == 0)
        {
            ShowTransientStatus("Smart-sort: no files were moved.");
            return;
        }

        // Calculate distinct destination folder count (M)
        int folderCount = allMappings
            .Select(m => Path.GetDirectoryName(m.DestPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var cancellationToken = TransferQueue.StartNewTransfer();

        IFileCommand command = new SmartSortCommand(
            _logRepo,
            allMappings,
            targetRoot,
            _videoRepository,
            onMigrateCache: (src, dest, dateMod, size) => CacheManager.MigrateCache(src, dest, dateMod, size),
            overwriteApprovedDestinations: overwriteApproved);

        try
        {
            var result = await command.ExecuteAsync(TransferQueue.Progress, cancellationToken);

            VirtualCollection.Refresh();
            UpdateStatusText();

            if (result.IsSuccess || result.SucceededCount > 0)
            {
                UndoService.PushCommand(command);
                NotifyUndoStateChanged();
            }

            int sortedCount = result.SucceededCount;
            if (result.IsSuccess)
            {
                ShowInfoBar("Smart-Sort", $"Sorted {sortedCount} videos into {folderCount} folders", InfoBarSeverity.Success, "Undo", UndoCommand);
            }
            else
            {
                ShowInfoBar("Smart-Sort Partial", $"Sorted {sortedCount} videos into {folderCount} folders. Failed: {result.FailedCount}.", InfoBarSeverity.Warning, "Undo", UndoCommand);
            }
        }
        catch (OperationCanceledException)
        {
            VirtualCollection.Refresh();
            UpdateStatusText();
            ShowTransientStatus("Smart-sort cancelled.");
        }
        catch (Exception ex)
        {
            VirtualCollection.Refresh();
            UpdateStatusText();
            ShowInfoBar("Smart-Sort Error", $"Smart-sort operation failed: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    // Implements spec §4.4 & §4.11: Gets configuration setting value from repository
    public string GetSetting(string key, string defaultValue) => _settingsRepository.GetSetting(key, defaultValue);

    // Implements spec §4.4 & §4.11: Sets configuration setting value in repository
    public void SetSetting(string key, string value) => _settingsRepository.SetSetting(key, value);

    // Implements spec §4.11: Gets or sets default file operation ("move" vs "copy")
    public string DefaultFileOperation
    {
        get => GetSetting("DefaultFileOperation", "move");
        set
        {
            SetSetting("DefaultFileOperation", value);
            OnPropertyChanged(nameof(DefaultFileOperation));
        }
    }

    // Implements spec §4.11: Gets or sets permanent deletion setting (true = permanent, false = Recycle Bin)
    public bool IsPermanentDelete
    {
        get => bool.TryParse(GetSetting("permanent_delete", "false"), out var pd) && pd;
        set
        {
            SetSetting("permanent_delete", value.ToString().ToLowerInvariant());
            OnPropertyChanged(nameof(IsPermanentDelete));
        }
    }

    // Gets or sets whether GPU hardware acceleration is enabled for video playback and probing. Default: true.
    public bool EnableGpuAcceleration
    {
        get => !string.Equals(GetSetting("gpu_acceleration_enabled", "true"), "false", StringComparison.OrdinalIgnoreCase);
        set
        {
            SetSetting("gpu_acceleration_enabled", value.ToString().ToLowerInvariant());
            OnPropertyChanged(nameof(EnableGpuAcceleration));
            FFmpegMediaProbe.UseHardwareAcceleration = value;
        }
    }

    // Gets or sets the hardware decoding API for LibVLC playback ("any", "d3d11va", "dxva2", "none"). Default: "any".
    public string GpuDecodingMode
    {
        get => GetSetting("gpu_decoding_mode", "any");
        set
        {
            SetSetting("gpu_decoding_mode", value);
            OnPropertyChanged(nameof(GpuDecodingMode));
        }
    }

    // Implements spec §4.11: Gets or sets cache limit in GB (default 5GB). Triggers eviction if lowered.
    public int CacheLimitGb
    {
        get => int.TryParse(GetSetting("cache_limit_gb", "5"), out var limit) ? limit : 5;
        set
        {
            SetSetting("cache_limit_gb", value.ToString());
            OnPropertyChanged(nameof(CacheLimitGb));
            long maxBytes = (long)value * 1024L * 1024L * 1024L;
            Task.Run(() => CacheManager.EnsureCacheBudget(maxBytes));
        }
    }

    // Implements spec §4.11: Gets formatted current cache usage string
    public string GetCacheUsageFormatted()
    {
        long bytes = CacheManager.GetCurrentCacheSizeBytes();
        return LibraryStats.FormatSizeBytes(bytes);
    }

    // Implements spec §4.11: Manually clears thumbnail and scrub-strip caches
    public async Task ClearCacheAsync()
    {
        await Task.Run(() => CacheManager.ClearAllCache());
        VirtualCollection.Refresh();
    }

    public void ClearCache()
    {
        _ = ClearCacheAsync();
    }

    // Implements spec §4.11 & §4.7: Manages tag preset palette
    public List<Tag> GetAllTags() => _tagRepository.GetAllTags().ToList();

    public void SaveTag(Tag tag)
    {
        if (tag.Id > 0)
        {
            _tagRepository.UpdateTag(tag);
        }
        else
        {
            _tagRepository.AddTag(tag);
        }
    }

    public void DeleteTag(long tagId)
    {
        _tagRepository.DeleteTag(tagId);
    }

    // Implements spec §4.9: Library Stats - Retrieves aggregate statistics from video repository
    public Task<LibraryStats> GetLibraryStatsAsync() => Task.Run(() => _videoRepository.GetLibraryStats());
    public LibraryStats GetLibraryStats() => _videoRepository.GetLibraryStats();
}


