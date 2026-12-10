using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VideoSorter.App.ViewModels;

namespace VideoSorter.App.Controls;

// Implements spec §4.4: Event args for folder drop events
public class FolderDroppedEventArgs : EventArgs
{
    public List<(string SourcePath, long? VideoId)> DroppedItems { get; }
    public string TargetFolder { get; }

    public FolderDroppedEventArgs(List<(string SourcePath, long? VideoId)> items, string targetFolder)
    {
        DroppedItems = items;
        TargetFolder = targetFolder;
    }
}

// Implements spec §4.2 & §4.4: Code-behind for LeftRailControl UI component with Drag-and-Drop target handling
public sealed partial class LeftRailControl : UserControl
{
    // Implements spec §4.4: Event raised when videos are dropped onto a pinned folder or tree node
    public event EventHandler<FolderDroppedEventArgs>? ItemsDroppedOnFolder;

    // Static holder for active in-app drag payload
    public static List<(string SourcePath, long? VideoId)>? ActiveDragPayload { get; set; }

    // Implements spec §4.2: Browsing - Dependency property for LeftRailViewModel
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(LeftRailViewModel),
            typeof(LeftRailControl),
            new PropertyMetadata(null));

    // Implements spec §4.2: Browsing - Gets or sets LeftRailViewModel
    public LeftRailViewModel? ViewModel
    {
        get => (LeftRailViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public LeftRailControl()
    {
        InitializeComponent();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Drag-and-drop
    // ─────────────────────────────────────────────────────────────────────

    // Implements spec §4.4: Drag-and-drop - Highlights folder row and sets caption on drag enter
    private void Folder_DragEnter(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = true;

        if (sender is FrameworkElement elem)
        {
            var grid = elem as Grid ?? FindChildGrid(elem);
            if (grid != null)
            {
                grid.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemControlHighlightListAccentLowBrush"]
                    ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(90, 0, 120, 215));
                grid.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemControlHighlightAccentBrush"]
                    ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 215));
            }

            string folderName = GetFolderNameFromElement(elem);
            e.DragUIOverride.Caption = !string.IsNullOrWhiteSpace(folderName)
                ? $"Move to {folderName}"
                : "Sort into folder";
        }
    }

    // Implements spec §4.4: Drag-and-drop - Removes highlight when dragging leaves the folder row
    private void Folder_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement elem)
        {
            var grid = elem as Grid ?? FindChildGrid(elem);
            if (grid != null)
            {
                grid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
                grid.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
        }
    }

    // Implements spec §4.4: Drag-and-drop - Handles DragOver on pinned target folder or tree node
    private void TargetFolder_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = true;

        if (sender is FrameworkElement elem)
        {
            string folderName = GetFolderNameFromElement(elem);
            e.DragUIOverride.Caption = !string.IsNullOrWhiteSpace(folderName)
                ? $"Move to {folderName}"
                : "Sort into folder";
        }
    }

    private static Grid? FindChildGrid(FrameworkElement elem)
    {
        if (elem is TreeViewItem tvi && tvi.Content is Grid g)
            return g;

        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(elem);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(elem, i);
            if (child is Grid childGrid)
                return childGrid;
        }
        return null;
    }

    private static string GetFolderNameFromElement(FrameworkElement elem)
    {
        if (elem.DataContext is FileSystemTreeNodeViewModel node)
            return node.Name;
        if (elem.DataContext is PinnedFolderViewModel pinned)
            return pinned.DisplayName;
        return string.Empty;
    }

    // Implements spec §4.4: Drag-and-drop - Handles Drop on a pinned target folder item
    private async void PinnedFolder_Drop(object sender, DragEventArgs e)
    {
        Folder_DragLeave(sender, e);

        var targetVM = (sender as FrameworkElement)?.DataContext as PinnedFolderViewModel;
        if (targetVM == null || string.IsNullOrWhiteSpace(targetVM.Path)) return;

        var items = await ExtractDroppedItemsAsync(e);
        if (items.Count > 0)
        {
            ItemsDroppedOnFolder?.Invoke(this, new FolderDroppedEventArgs(items, targetVM.Path));
        }
    }

    // Implements spec §4.4: Drag-and-drop - Handles Drop on a filesystem tree node item
    private async void TreeNode_Drop(object sender, DragEventArgs e)
    {
        Folder_DragLeave(sender, e);

        var targetVM = (sender as FrameworkElement)?.DataContext as FileSystemTreeNodeViewModel;
        if (targetVM == null || string.IsNullOrWhiteSpace(targetVM.Path)) return;

        var items = await ExtractDroppedItemsAsync(e);
        if (items.Count > 0)
        {
            ItemsDroppedOnFolder?.Invoke(this, new FolderDroppedEventArgs(items, targetVM.Path));
        }
    }

    // Implements spec §4.4: Drag-and-drop - Extracts dropped file paths from active drag payload or DataView
    private async Task<List<(string SourcePath, long? VideoId)>> ExtractDroppedItemsAsync(DragEventArgs e)
    {
        if (ActiveDragPayload != null && ActiveDragPayload.Count > 0)
        {
            var activeList = new List<(string SourcePath, long? VideoId)>(ActiveDragPayload);
            ActiveDragPayload = null;
            return activeList;
        }

        var list = new List<(string SourcePath, long? VideoId)>();
        if (e.DataView.Contains(StandardDataFormats.Text))
        {
            try
            {
                string text = await e.DataView.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in lines)
                    {
                        if (File.Exists(line))
                        {
                            list.Add((line, null));
                        }
                    }
                }
            }
            catch { }
        }

        if (list.Count == 0 && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            try
            {
                var storageItems = await e.DataView.GetStorageItemsAsync();
                foreach (var item in storageItems)
                {
                    if (item is Windows.Storage.IStorageFile file && File.Exists(file.Path))
                    {
                        list.Add((file.Path, null));
                    }
                }
            }
            catch { }
        }

        return list;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Segmented tab switching
    // ─────────────────────────────────────────────────────────────────────

    // Implements spec §4.2: Browsing - Activates the Sources tab.
    private void TabSources_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null) ViewModel.SelectedTabIndex = 0;
        SyncTabToggles();
    }

    // Implements spec §4.2: Browsing - Activates the Destinations tab.
    private void TabDestinations_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null) ViewModel.SelectedTabIndex = 1;
        SyncTabToggles();
    }

    // Implements spec §4.2: Browsing - Re-asserts the tab toggles from the view model.
    // A ToggleButton flips its own IsChecked before the Click handler runs. When the user clicks the
    // tab that is already active the view model's index does not change, so the OneWay binding has
    // nothing to push back and the active tab is left rendering as unchecked. Writing both states
    // here covers that case; the binding still handles selection changed from elsewhere.
    private void SyncTabToggles()
    {
        if (ViewModel == null) return;

        SourcesTabButton.IsChecked = ViewModel.SelectedTabIndex == 0;
        DestinationsTabButton.IsChecked = ViewModel.SelectedTabIndex == 1;
    }

    // Implements spec §4.2: Browsing - Lazy-loads directory nodes when tree view items are expanded
    private async void FsTreeView_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (args.Item is FileSystemTreeNodeViewModel nodeVM)
        {
            await nodeVM.EnsureChildrenLoadedAsync();
        }
        else if (args.Node?.Content is FileSystemTreeNodeViewModel nodeContent)
        {
            await nodeContent.EnsureChildrenLoadedAsync();
        }
    }

    private void FsTreeView_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (ViewModel != null && args.InvokedItem is FileSystemTreeNodeViewModel node)
        {
            ViewModel.SelectedTreeNode = node;
        }
    }

    private void FsTreeView_SelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args)
    {
        if (ViewModel != null && sender.SelectedItem is FileSystemTreeNodeViewModel node)
        {
            ViewModel.SelectedTreeNode = node;
        }
    }



    // ─────────────────────────────────────────────────────────────────────
    // Pinned folder actions
    // ─────────────────────────────────────────────────────────────────────

    // Implements spec §4.2: Browsing - Moves pinned target folder up in order
    private void PinnedMoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as PinnedFolderViewModel;
        ViewModel.MovePinnedFolderUp(item);
    }

    // Implements spec §4.2: Browsing - Moves pinned target folder down in order
    private void PinnedMoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as PinnedFolderViewModel;
        ViewModel.MovePinnedFolderDown(item);
    }

    // Implements spec §4.2: Browsing - Removes pinned target folder
    private void PinnedRemove_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as PinnedFolderViewModel;
        ViewModel.RemovePinnedFolder(item);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Hover-reveal: pinned folder row action buttons
    // ─────────────────────────────────────────────────────────────────────

    // Shows the action buttons (Move Up/Down/Remove) when the pointer enters a pinned row
    private void PinnedRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (FindNameInChildren(sender as DependencyObject, "PinnedActionButtons") is UIElement panel)
        {
            panel.Visibility = Visibility.Visible;
        }
    }

    // Hides the action buttons when the pointer leaves a pinned row
    private void PinnedRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (FindNameInChildren(sender as DependencyObject, "PinnedActionButtons") is UIElement panel)
        {
            panel.Visibility = Visibility.Collapsed;
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Hover-reveal: tree node pin button
    // ─────────────────────────────────────────────────────────────────────

    // Shows the pin button when the pointer enters a tree node row
    private void TreeNodeGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (FindNameInChildren(sender as DependencyObject, "TreeNodePinButton") is UIElement btn)
        {
            btn.Visibility = Visibility.Visible;
        }
    }

    // Hides the pin button when the pointer leaves a tree node row
    private void TreeNodeGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (FindNameInChildren(sender as DependencyObject, "TreeNodePinButton") is UIElement btn)
        {
            btn.Visibility = Visibility.Collapsed;
        }
    }

    // Implements spec §4.2: Browsing - Pins selected tree node to quick-access list
    private void PinTreeNode_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as FileSystemTreeNodeViewModel;
        ViewModel.PinTreeNode(item);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Source & Destination Context Menu Handlers (Text-Only)
    // ─────────────────────────────────────────────────────────────────────

    private void SourceTreeContextMenu_Opening(object sender, object e)
    {
        if (sender is MenuFlyout flyout && ViewModel != null)
        {
            var node = (flyout.Target as FrameworkElement)?.DataContext as FileSystemTreeNodeViewModel;
            bool isRoot = node != null && ViewModel.RootTreeNodes.Contains(node);

            foreach (var item in flyout.Items)
            {
                if (item is MenuFlyoutItem menuItem)
                {
                    if (menuItem.Name == "TreeMoveUpItem" || menuItem.Name == "TreeMoveDownItem" || menuItem.Name == "TreeRemoveSourceItem")
                    {
                        menuItem.IsEnabled = isRoot;
                        menuItem.Visibility = isRoot ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
                else if (item is MenuFlyoutSeparator separator && separator.Name == "TreeRemoveSeparator")
                {
                    separator.Visibility = isRoot ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }
    }

    private void TreePinAsFavourite_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as FileSystemTreeNodeViewModel;
        ViewModel.PinTreeNode(item);
    }

    private void SourceMoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as FileSystemTreeNodeViewModel;
        ViewModel.MoveSourceFolderUp(item);
    }

    private void SourceMoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as FileSystemTreeNodeViewModel;
        ViewModel.MoveSourceFolderDown(item);
    }

    private async void SourceRemove_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as FileSystemTreeNodeViewModel;
        await ViewModel.RemoveSourceFolderAsync(item);
    }

    private async void PinnedAddAsSource_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var item = (sender as FrameworkElement)?.DataContext as PinnedFolderViewModel;
        if (item != null && !string.IsNullOrWhiteSpace(item.Path))
        {
            await ViewModel.AddSourceFolderAsync(item.Path);
        }
    }

    private static string? GetFolderPathFromContext(object sender)
    {
        if (sender is FrameworkElement fe)
        {
            if (fe.DataContext is PinnedFolderViewModel p) return p.Path;
            if (fe.DataContext is FileSystemTreeNodeViewModel t) return t.Path;
        }
        return null;
    }

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        string? path = GetFolderPathFromContext(sender);
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    private void CopyFolderPath_Click(object sender, RoutedEventArgs e)
    {
        string? path = GetFolderPathFromContext(sender);
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                var dp = new DataPackage();
                dp.SetText(path);
                Clipboard.SetContent(dp);
            }
            catch { }
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Visual tree helper
    // ─────────────────────────────────────────────────────────────────────

    // Walks the visual children of a root element to find a named child.
    // This is needed because x:Name bindings inside DataTemplates are scoped
    // to each generated item — FindName on the UserControl itself won't reach them.
    private static DependencyObject? FindNameInChildren(DependencyObject? root, string name)
    {
        if (root == null) return null;

        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);

            if (child is FrameworkElement fe && fe.Name == name)
                return child;

            var found = FindNameInChildren(child, name);
            if (found != null) return found;
        }

        return null;
    }
}
