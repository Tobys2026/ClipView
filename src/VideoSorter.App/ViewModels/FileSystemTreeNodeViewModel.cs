using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace VideoSorter.App.ViewModels;



// Implements spec §4.2: Browsing - View model for filesystem tree browser nodes (acts as drop target in Phase 12)
public partial class FileSystemTreeNodeViewModel : ObservableObject
{
    private bool _isLoaded;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    // Implements spec §4.2: Browsing - Display name of tree node
    public string Name { get; }

    // Implements spec §4.2: Browsing - Full filesystem path of tree node
    public string Path { get; }

    // Implements Phase 12 readiness: Target path for drag-and-drop sorting operations
    public string TargetPath => Path;

    // Implements spec §4.2: Browsing - Child directory nodes
    public ObservableCollection<FileSystemTreeNodeViewModel> Children { get; } = new();

    // Implements spec §4.2: Browsing - Constructs FileSystemTreeNodeViewModel with lazy-loading support
    public FileSystemTreeNodeViewModel(string path, string name, bool hasDummyChild = true)
    {
        Path = path ?? string.Empty;
        Name = name ?? string.Empty;

        if (hasDummyChild)
        {
            // Placeholder node to display expand arrow prior to lazy expansion
            Children.Add(new FileSystemTreeNodeViewModel(string.Empty, "Loading...", hasDummyChild: false));
        }
    }

    // Implements spec §4.2: Browsing - Asynchronously loads child subdirectories on a background thread
    public async Task EnsureChildrenLoadedAsync()
    {
        if (_isLoaded || IsLoading || string.IsNullOrEmpty(Path))
        {
            return;
        }

        IsLoading = true;

        var subDirs = await Task.Run(() =>
        {
            var results = new List<(string path, string name, bool hasSubDirs)>();
            try
            {
                var dirInfo = new DirectoryInfo(Path);
                if (!dirInfo.Exists)
                {
                    return results;
                }

                foreach (var subDir in dirInfo.GetDirectories())
                {
                    try
                    {
                        // Skip hidden or system folders to prevent noise and access violations
                        if ((subDir.Attributes & FileAttributes.Hidden) != 0 ||
                            (subDir.Attributes & FileAttributes.System) != 0)
                        {
                            continue;
                        }

                        bool hasSub = false;
                        try
                        {
                            hasSub = subDir.EnumerateDirectories().FirstOrDefault() != null;
                        }
                        catch
                        {
                            // Access denied or IO error reading subdirs
                        }

                        results.Add((subDir.FullName, subDir.Name, hasSub));
                    }
                    catch
                    {
                        // Ignore unreadable individual subdirectories
                    }
                }
            }
            catch
            {
                // Ignore top-level permission denied or missing directory errors
            }

            return results;
        });

        Action applyResults = () =>
        {
            Children.Clear();
            foreach (var (dirPath, dirName, hasSubDirs) in subDirs)
            {
                Children.Add(new FileSystemTreeNodeViewModel(dirPath, dirName, hasDummyChild: hasSubDirs));
            }

            _isLoaded = true;
            IsLoading = false;
        };

        AppDispatcher.Enqueue(applyResults);
    }
}
