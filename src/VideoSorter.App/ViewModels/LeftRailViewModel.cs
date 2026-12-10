using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.App.ViewModels;

// Implements spec §4.2: Browsing - View model for Left Rail pinned target folders and filesystem tree browser
public partial class LeftRailViewModel : ObservableObject
{
    private readonly IPinnedFolderRepository _pinnedFolderRepository;
    private readonly ISourceFolderRepository? _sourceFolderRepository;

    // Optional picker override for unit testing or custom platforms
    public static Func<Task<string?>>? FolderPickerHandler { get; set; }

    [ObservableProperty]
    public partial PinnedFolderViewModel? SelectedPinnedFolder { get; set; }

    [ObservableProperty]
    public partial FileSystemTreeNodeViewModel? SelectedTreeNode { get; set; }

    [ObservableProperty]
    public partial bool IsTreeExpanded { get; set; } = true;

    // 0 = Sources tab (Left), 1 = Destinations tab (Right)
    [ObservableProperty]
    public partial int SelectedTabIndex { get; set; } = 0;

    // Implements spec §4.2: Browsing - Names what the rail's Add button will do on the active tab.
    // The one button adds to whichever list is showing, so a fixed label ("Add Folder") would be
    // wrong half the time; this is what its tooltip and accessible name read.
    public string AddFolderActionLabel => SelectedTabIndex == 0 ? "Add source folder" : "Add destination folder";

    // Implements spec §4.2: Browsing - Keeps the Add button's label in step with the active tab.
    partial void OnSelectedTabIndexChanged(int value) => OnPropertyChanged(nameof(AddFolderActionLabel));

    // Implements spec §4.2: Browsing - Observable collection of user-managed pinned target folders
    public ObservableCollection<PinnedFolderViewModel> PinnedFolders { get; } = new();

    // Implements spec §4.2: Browsing - Observable collection of root source folder tree nodes
    public ObservableCollection<FileSystemTreeNodeViewModel> RootTreeNodes { get; } = new();

    // Event raised when a new source folder is added (to trigger scanner/watcher in MainViewModel)
    public event EventHandler<string>? SourceFolderAdded;

    // Event raised when a source folder is removed (to trigger cleanup/refresh in MainViewModel)
    public event EventHandler<string>? SourceFolderRemoved;

    // Implements spec §4.2: Event raised when a folder node or pinned destination folder is selected
    public event EventHandler<string?>? SelectedFolderChanged;

    partial void OnSelectedTreeNodeChanged(FileSystemTreeNodeViewModel? value)
    {
        if (value != null && SelectedPinnedFolder != null)
        {
            SelectedPinnedFolder = null;
        }
        SelectedFolderChanged?.Invoke(this, value?.Path);
    }

    partial void OnSelectedPinnedFolderChanged(PinnedFolderViewModel? value)
    {
        if (value != null && SelectedTreeNode != null)
        {
            SelectedTreeNode = null;
        }
        SelectedFolderChanged?.Invoke(this, value?.TargetPath ?? value?.Path);
    }

    // Implements spec §4.2: Browsing - Constructs LeftRailViewModel with IPinnedFolderRepository and optional ISourceFolderRepository.
    public LeftRailViewModel(IPinnedFolderRepository pinnedFolderRepository, ISourceFolderRepository? sourceFolderRepository = null, bool deferInitialLoad = false)
    {
        _pinnedFolderRepository = pinnedFolderRepository ?? throw new ArgumentNullException(nameof(pinnedFolderRepository));
        _sourceFolderRepository = sourceFolderRepository;

        if (!deferInitialLoad)
        {
            LoadPinnedFolders();
            _ = InitializeTreeAsync();
        }
    }

    // Overload constructor for backwards compatibility with existing callers/tests
    public LeftRailViewModel(IPinnedFolderRepository pinnedFolderRepository, bool deferInitialLoad)
        : this(pinnedFolderRepository, null, deferInitialLoad)
    {
    }

    // Implements spec §4.2: Browsing - Populates the pinned list from rows already fetched on a worker thread
    public void SetPinnedFolders(IEnumerable<PinnedFolder> folders)
    {
        PinnedFolders.Clear();
        if (folders == null) return;

        foreach (var folder in folders)
        {
            PinnedFolders.Add(new PinnedFolderViewModel(folder));
        }
    }

    // Implements spec §4.2: Browsing - Loads pinned target folders from SQLite persistence
    public void LoadPinnedFolders()
    {
        PinnedFolders.Clear();
        var folders = _pinnedFolderRepository.GetAll();
        foreach (var folder in folders)
        {
            PinnedFolders.Add(new PinnedFolderViewModel(folder));
        }
    }

    // Implements spec §4.2: Browsing - Asks the host page to show a folder picker.
    // A picker must be created on the UI thread and initialised with the window's HWND, so the page
    // supplies it via FolderPickerHandler (assigned in the MainPage constructor). The previous
    // implementation reached for the WinRT type by assembly-qualified name, built it with
    // Activator/dynamic, and blocked on PickSingleFolderAsync from a thread-pool thread - all inside
    // a catch that returned null. Under CsWinRT the type name never resolved, so pinning a folder
    // from the rail silently did nothing and left no trace.
    private static async Task<string?> ShowPlatformFolderPickerAsync()
    {
        if (FolderPickerHandler == null)
        {
            Serilog.Log.Warning("Folder pin requested with no folder picker handler registered; ignoring.");
            return null;
        }

        return await FolderPickerHandler();
    }

    // Implements spec §4.2: Browsing - Adds a new pinned target folder to SQLite persistence
    [RelayCommand]
    public async Task AddPinnedFolderAsync(string? folderPath = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            folderPath = await ShowPlatformFolderPickerAsync();
        }

        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        var existing = _pinnedFolderRepository.GetByPath(folderPath);
        if (existing != null)
        {
            return;
        }

        var pinned = new PinnedFolder
        {
            Path = folderPath,
            DisplayName = System.IO.Path.GetFileName(folderPath.TrimEnd('\\', '/')),
            AddedDate = DateTime.UtcNow.ToString("o")
        };
        if (string.IsNullOrWhiteSpace(pinned.DisplayName))
        {
            pinned.DisplayName = folderPath;
        }

        _pinnedFolderRepository.Add(pinned);
        LoadPinnedFolders();
    }

    // Smart + button command: adds Source folder when Sources tab is active (0), or Destination folder when Destinations tab is active (1)
    [RelayCommand]
    public async Task AddActiveFolderAsync(string? folderPath = null)
    {
        if (SelectedTabIndex == 0)
        {
            await AddSourceFolderAsync(folderPath);
        }
        else
        {
            await AddPinnedFolderAsync(folderPath);
        }
    }

    // Adds a new Source Folder (where videos originate from) to persistence
    [RelayCommand]
    public async Task AddSourceFolderAsync(string? folderPath = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            folderPath = await ShowPlatformFolderPickerAsync();
        }

        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        if (_sourceFolderRepository != null)
        {
            var existing = _sourceFolderRepository.GetByPath(folderPath);
            if (existing == null)
            {
                var srcFolder = new SourceFolder
                {
                    Path = folderPath,
                    AddedDate = DateTime.UtcNow.ToString("o")
                };
                _sourceFolderRepository.Add(srcFolder);
            }
        }

        SourceFolderAdded?.Invoke(this, folderPath);
        await InitializeTreeAsync();
    }

    // Removes a pinned folder from SQLite persistence
    [RelayCommand]
    public void RemovePinnedFolder(PinnedFolderViewModel? folder)
    {
        folder ??= SelectedPinnedFolder;
        if (folder == null) return;

        _pinnedFolderRepository.Delete(folder.Id);
        PinnedFolders.Remove(folder);
    }

    // Moves a pinned folder up in order
    [RelayCommand]
    public void MovePinnedFolderUp(PinnedFolderViewModel? folder)
    {
        folder ??= SelectedPinnedFolder;
        if (folder == null) return;

        int index = PinnedFolders.IndexOf(folder);
        if (index <= 0) return;

        PinnedFolders.Move(index, index - 1);
        PersistSortOrders();
    }

    // Moves a pinned folder down in order
    [RelayCommand]
    public void MovePinnedFolderDown(PinnedFolderViewModel? folder)
    {
        folder ??= SelectedPinnedFolder;
        if (folder == null) return;

        int index = PinnedFolders.IndexOf(folder);
        if (index < 0 || index >= PinnedFolders.Count - 1) return;

        PinnedFolders.Move(index, index + 1);
        PersistSortOrders();
    }

    // Pin selected filesystem tree node to destination/pinned list
    [RelayCommand]
    public void PinTreeNode(FileSystemTreeNodeViewModel? node)
    {
        node ??= SelectedTreeNode;
        if (node == null || string.IsNullOrWhiteSpace(node.Path) || !Directory.Exists(node.Path))
        {
            return;
        }

        _ = AddPinnedFolderAsync(node.Path);
    }

    // Removes a source folder from persistence and refreshes the tree
    [RelayCommand]
    public async Task RemoveSourceFolderAsync(FileSystemTreeNodeViewModel? node)
    {
        node ??= SelectedTreeNode;
        if (node == null || string.IsNullOrWhiteSpace(node.Path)) return;

        if (_sourceFolderRepository != null)
        {
            var existing = _sourceFolderRepository.GetByPath(node.Path);
            if (existing != null)
            {
                _sourceFolderRepository.Delete(existing.Id);
            }
        }

        SourceFolderRemoved?.Invoke(this, node.Path);
        await InitializeTreeAsync();
    }

    // Moves a root source folder up in order
    [RelayCommand]
    public void MoveSourceFolderUp(FileSystemTreeNodeViewModel? node)
    {
        node ??= SelectedTreeNode;
        if (node == null) return;

        int index = RootTreeNodes.IndexOf(node);
        if (index <= 0) return;

        RootTreeNodes.Move(index, index - 1);
    }

    // Moves a root source folder down in order
    [RelayCommand]
    public void MoveSourceFolderDown(FileSystemTreeNodeViewModel? node)
    {
        node ??= SelectedTreeNode;
        if (node == null) return;

        int index = RootTreeNodes.IndexOf(node);
        if (index < 0 || index >= RootTreeNodes.Count - 1) return;

        RootTreeNodes.Move(index, index + 1);
    }


    private void PersistSortOrders()
    {
        var domainList = new List<PinnedFolder>();
        for (int i = 0; i < PinnedFolders.Count; i++)
        {
            PinnedFolders[i].SortOrder = i;
            domainList.Add(new PinnedFolder
            {
                Id = PinnedFolders[i].Id,
                Path = PinnedFolders[i].Path,
                DisplayName = PinnedFolders[i].DisplayName,
                SortOrder = i
            });
        }

        _pinnedFolderRepository.UpdateOrder(domainList);
    }

    // Populates root tree nodes from configured Source Folders (or system drives if no SourceFolderRepo)
    public async Task InitializeTreeAsync()
    {
        var nodes = await Task.Run(() =>
        {
            var list = new List<(string path, string name, bool hasSubDirs)>();
            try
            {
                if (_sourceFolderRepository != null)
                {
                    var sourceFolders = _sourceFolderRepository.GetAll();
                    foreach (var sf in sourceFolders)
                    {
                        if (string.IsNullOrWhiteSpace(sf.Path) || !Directory.Exists(sf.Path)) continue;

                        string name = System.IO.Path.GetFileName(sf.Path.TrimEnd('\\', '/'));
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            name = sf.Path;
                        }

                        bool hasSubDirs = false;
                        try
                        {
                            hasSubDirs = Directory.EnumerateDirectories(sf.Path).Any();
                        }
                        catch { }

                        list.Add((sf.Path, name, hasSubDirs));
                    }
                }
                else
                {
                    // Fallback to system drives if source folder repository isn't available
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (!drive.IsReady) continue;

                        string name = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                            ? $"{drive.Name.TrimEnd('\\')} Drive"
                            : $"{drive.VolumeLabel} ({drive.Name.TrimEnd('\\')})";

                        bool hasSubDirs = false;
                        try
                        {
                            hasSubDirs = Directory.EnumerateDirectories(drive.RootDirectory.FullName).Any();
                        }
                        catch { }

                        list.Add((drive.RootDirectory.FullName, name, hasSubDirs));
                    }
                }
            }
            catch { }
            return list;
        });

        RootTreeNodes.Clear();
        foreach (var (folderPath, folderName, hasSubDirs) in nodes)
        {
            RootTreeNodes.Add(new FileSystemTreeNodeViewModel(folderPath, folderName, hasDummyChild: hasSubDirs));
        }
    }
}
