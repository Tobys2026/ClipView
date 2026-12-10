using CommunityToolkit.Mvvm.ComponentModel;
using VideoSorter.Core.Models;

namespace VideoSorter.App.ViewModels;

// Implements spec §4.2: Browsing - View model for pinned target folder items (acts as drop target in Phase 12)
public partial class PinnedFolderViewModel : ObservableObject
{
    // Implements spec §4.2: Browsing - Gets the database ID
    public long Id { get; }

    [ObservableProperty]
    public partial string Path { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SortOrder { get; set; }

    // Implements Phase 12 readiness: Target path for drag-and-drop sorting operations
    public string TargetPath => Path;

    // Implements spec §4.2: Browsing - Constructs PinnedFolderViewModel from domain model
    public PinnedFolderViewModel(PinnedFolder model)
    {
        Id = model.Id;
        Path = model.Path;
        DisplayName = string.IsNullOrWhiteSpace(model.DisplayName) 
            ? (System.IO.Path.GetFileName(model.Path.TrimEnd('\\', '/')) is string fn && !string.IsNullOrEmpty(fn) ? fn : model.Path) 
            : model.DisplayName;
        SortOrder = model.SortOrder;
    }
}
