using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using Microsoft.UI.Xaml.Media;
using VideoSorter.App.Controls;
using VideoSorter.App.ViewModels;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Services;
using WinRT.Interop;

namespace VideoSorter.App;



/// <summary>
/// Main browsing page hosting virtualized grid &amp; list views, search, filtering &amp; source folder management. Spec §4.2.
/// </summary>
public sealed partial class MainPage : Page
{
    private static readonly Converters.TagColorToBrushConverter TagColorConverter = new();

    /// <summary>
    /// ViewModel instance driving browsing surface state, filters and commands. Spec §4.2.
    /// </summary>
    public MainViewModel ViewModel { get; }


    /// <summary>
    /// Initializes main browsing page, dispatcher queue and UI bindings. Spec §4.2.
    /// </summary>
    public MainPage()
    {
        // Store dispatcher queue for debounced search callback
        AppDispatcher.DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        ViewModel = new MainViewModel();
        InitializeComponent();

        // The filter pickers declare their own defaults in markup (the first RadioMenuFlyoutItem is
        // IsChecked, and each button's label matches), so no selection has to be forced here. That
        // also means no spurious filter change fires before the view model has finished starting.

        LeftRailControlView.ItemsDroppedOnFolder += LeftRailControlView_ItemsDroppedOnFolder;

        // The left rail's "pin a folder" command needs a folder picker, and a picker needs the UI
        // thread plus an owning HWND - neither of which a view-model has. This hands it the page's
        // own picker. Without it the rail fell back to a reflection-based path that never resolved
        // the WinRT type under CsWinRT and returned null inside a catch-all, so pinning a folder
        // from the rail silently did nothing. Spec §4.2.
        LeftRailViewModel.FolderPickerHandler = PickFolderForLeftRailAsync;
        MainViewModel.CrashRecoveryHandler = ShowCrashRecoveryDialogAsync;

        var undoAccel = new KeyboardAccelerator { Key = VirtualKey.Z, Modifiers = VirtualKeyModifiers.Control };
        undoAccel.Invoked += (s, args) =>
        {
            if (ViewModel.CanUndo)
            {
                ViewModel.UndoCommand.Execute(null);
                args.Handled = true;
            }
        };
        KeyboardAccelerators.Add(undoAccel);

        var redoAccel = new KeyboardAccelerator { Key = VirtualKey.Y, Modifiers = VirtualKeyModifiers.Control };
        redoAccel.Invoked += (s, args) =>
        {
            if (ViewModel.CanRedo)
            {
                ViewModel.RedoCommand.Execute(null);
                args.Handled = true;
            }
        };
        KeyboardAccelerators.Add(redoAccel);

        AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(MainPage_KeyDown), handledEventsToo: true);

        // Deferred startup work (schema migration, opening queries, folder watchers) runs here rather
        // than in the MainViewModel constructor, so none of it sits between process start and the
        // first frame. Loaded fires after the window is up. Spec §4.2, §6.
        Loaded += MainPage_Loaded;
    }

    // Implements spec §4.2 & §6: Kicks off the view-model's off-thread startup work once the page is
    // in the visual tree. InitializeAsync handles its own failures, and the guard here keeps an
    // async void handler from ever throwing into the UI thread.
    private async void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainPage_Loaded;

        // Closing the window must tear down any live libVLC session rather than leaving it to a
        // finalizer during shutdown, which is the one path that can outlive the UI thread. Spec §6.
        if (App.CurrentWindow is Window window)
        {
            window.Closed += (_, _) => CloseInlinePlayer();
        }

        try
        {
            await ViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "MainPage deferred initialization failed");
        }
    }

    /// <summary>
    /// Forwards keyboard focus back to the inline player when shortcuts are pressed while playback is active. Spec §4.3.
    /// </summary>
    private void MainPage_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused is TextBox or AutoSuggestBox or RichEditBox or PasswordBox) return;

        if (e.Key == VirtualKey.F11)
        {
            if (_inlinePlayer != null && _inlinePlayer.IsOpen && _inlinePlayer.Visibility == Visibility.Visible)
            {
                _inlinePlayer.ToggleFullscreen();
            }
            else if (App.CurrentWindow is MainWindow mainWindow)
            {
                mainWindow.ToggleFullScreen();
            }
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (_inlinePlayer != null && _inlinePlayer.IsOpen && _inlinePlayer.Visibility == Visibility.Visible && _inlinePlayer.IsFullscreen)
            {
                _inlinePlayer.ToggleFullscreen();
                e.Handled = true;
                return;
            }
            else if (App.CurrentWindow is MainWindow mainWindow && mainWindow.AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
            {
                mainWindow.ToggleFullScreen();
                e.Handled = true;
                return;
            }
        }

        if (_inlinePlayer != null && _inlinePlayer.IsOpen && _inlinePlayer.Visibility == Visibility.Visible)
        {
            bool isFocusInsidePlayer = false;
            for (var node = focused; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (ReferenceEquals(node, _inlinePlayer))
                {
                    isFocusInsidePlayer = true;
                    break;
                }
            }

            if (!isFocusInsidePlayer)
            {
                _inlinePlayer.ReclaimFocus();
            }
        }
        else
        {
            var keyStateCtrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            var keyStateAlt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu);
            bool hasModifiers = (keyStateCtrl & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down
                || (keyStateAlt & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

            if (!hasModifiers)
            {
                if (e.Key == VirtualKey.G)
                {
                    GridViewModeButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (e.Key == VirtualKey.L)
                {
                    ListViewModeButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (e.Key == VirtualKey.E)
                {
                    SingleViewModeButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (ViewModel.IsGridView && !e.Handled)
                {
                    if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown)
                    {
                        if (NavigateGrid(e.Key))
                        {
                            e.Handled = true;
                        }
                    }
                    else if (e.Key == VirtualKey.Enter)
                    {
                        var selectedItem = MainGridView.SelectedItem as VideoDisplayModel
                            ?? (ViewModel.VirtualCollection.Count > 0 ? ViewModel.VirtualCollection[0] : null);
                        if (selectedItem != null)
                        {
                            HoverController.ResetActiveHover();
                            OpenInlinePlayer(selectedItem);
                            e.Handled = true;
                        }
                    }
                }
            }
        }
    }

    private void DurationFilterFlyout_Opening(object? sender, object e)
    {
        DurationFilterFlyout.Items.Clear();
        foreach (var duration in ViewModel.AvailableDurations)
        {
            var captured = duration;
            string text = captured switch
            {
                DurationBucketFilter.All => "All Durations",
                DurationBucketFilter.Under30Sec => "Under 30 sec",
                DurationBucketFilter.Sec30To60 => "30 sec – 1 min",
                DurationBucketFilter.Min1To2 => "1–2 min",
                DurationBucketFilter.Min2To5 => "2–5 min",
                DurationBucketFilter.Min5To10 => "5–10 min",
                DurationBucketFilter.Min10To20 => "10–20 min",
                DurationBucketFilter.Min20To30 => "20–30 min",
                DurationBucketFilter.Min30To60 => "30 min – 1 hour",
                DurationBucketFilter.Hr1To2 => "1–2 hours",
                DurationBucketFilter.Hr2To3 => "2–3 hours",
                DurationBucketFilter.Hr3To5 => "3–5 hours",
                DurationBucketFilter.Hr5To10 => "5–10 hours",
                DurationBucketFilter.Hr10To15 => "10–15 hours",
                DurationBucketFilter.Hr15To20 => "15–20 hours",
                DurationBucketFilter.Over20Hr => "20+ hours",
                _ => "Unknown"
            };

            var item = new RadioMenuFlyoutItem
            {
                Text = text,
                GroupName = "DurationFilter",
                IsChecked = ViewModel.SelectedDurationBucket == captured
            };
            item.Click += (s, args) =>
            {
                DurationFilterText.Text = text;
                ViewModel.SelectedDurationBucket = captured;
            };
            DurationFilterFlyout.Items.Add(item);
        }
    }

    private void ResolutionFilterFlyout_Opening(object? sender, object e)
    {
        ResolutionFilterFlyout.Items.Clear();
        foreach (var resolution in ViewModel.AvailableResolutions)
        {
            var captured = resolution;
            string text = captured switch
            {
                ResolutionFilter.All => "All",
                ResolutionFilter.Res480p => "480p",
                ResolutionFilter.Res720p => "720p",
                ResolutionFilter.Res1080p => "1080p",
                ResolutionFilter.Res4K => "4K",
                _ => "Unknown"
            };

            var item = new RadioMenuFlyoutItem
            {
                Text = text,
                GroupName = "ResolutionFilter",
                IsChecked = ViewModel.SelectedResolution == captured
            };
            item.Click += (s, args) =>
            {
                ResolutionFilterText.Text = text;
                ViewModel.SelectedResolution = captured;
            };
            ResolutionFilterFlyout.Items.Add(item);
        }
    }

    // Implements spec §4.2: Browsing - Handles date filter selection
    private void DateFilterItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem item && item.Tag is string tagStr && Enum.TryParse<DateFilter>(tagStr, out var val))
        {
            DateFilterText.Text = item.Text;
            ViewModel.SelectedDateFilter = val;
        }
    }

    // Implements spec §4.2: Browsing - Rebuilds the source folder menu each time it opens, since the
    // folder list changes as the user adds and removes source folders.
    private void SourceFolderFilterFlyout_Opening(object? sender, object e)
    {
        SourceFolderFilterFlyout.Items.Clear();

        var allItem = new RadioMenuFlyoutItem
        {
            Text = "All Folders (Merged)",
            GroupName = "SourceFolderFilter",
            IsChecked = ViewModel.SelectedSourceFolder == null
        };
        allItem.Click += (s, args) =>
        {
            SourceFolderFilterText.Text = "All Folders (Merged)";
            ViewModel.SelectedSourceFolder = null;
        };
        SourceFolderFilterFlyout.Items.Add(allItem);

        foreach (var folder in ViewModel.SourceFolders)
        {
            var captured = folder;
            var item = new RadioMenuFlyoutItem
            {
                Text = captured.Path,
                GroupName = "SourceFolderFilter",
                IsChecked = ReferenceEquals(ViewModel.SelectedSourceFolder, captured)
            };
            item.Click += (s, args) =>
            {
                SourceFolderFilterText.Text = captured.Path;
                ViewModel.SelectedSourceFolder = captured;
            };
            SourceFolderFilterFlyout.Items.Add(item);
        }
    }

    // Implements spec §4.7: Tagging - Rebuilds the tag menu each time it opens, since tags can be
    // added, renamed or deleted from the settings panel while the filter bar is up.
    private void TagFilterFlyout_Opening(object? sender, object e)
    {
        if (ViewModel.AvailableTags.Count == 0)
        {
            ViewModel.LoadAvailableTags();
        }

        TagFilterFlyout.Items.Clear();

        var allItem = new RadioMenuFlyoutItem
        {
            Text = "All Tags",
            GroupName = "TagFilter",
            IsChecked = ViewModel.SelectedTagFilter == null
        };
        allItem.Click += (s, args) =>
        {
            TagFilterText.Text = "All Tags";
            ViewModel.SelectedTagFilter = null;
        };
        TagFilterFlyout.Items.Add(allItem);

        foreach (var tag in ViewModel.AvailableTags)
        {
            var captured = tag;
            var item = new RadioMenuFlyoutItem
            {
                Text = captured.Name,
                GroupName = "TagFilter",
                IsChecked = ReferenceEquals(ViewModel.SelectedTagFilter, captured)
            };
            item.Click += (s, args) =>
            {
                TagFilterText.Text = captured.Name;
                ViewModel.SelectedTagFilter = captured;
            };
            TagFilterFlyout.Items.Add(item);
        }
    }

    // Implements spec §4.2: Browsing - Switches to the main browsing surface.
    private void BrowseViewToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDuplicatesView = false;
        ViewModel.IsProblemFilesView = false;
        SyncSurfaceToggles();
    }

    // Implements spec §4.8: Duplicate Detection - Switches to the duplicates surface.
    private void DuplicatesViewToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDuplicatesView = true;
        ViewModel.IsProblemFilesView = false;
        SyncSurfaceToggles();
    }

    // Implements spec §4.12: Switches to the problem files surface.
    private void ProblemFilesViewToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDuplicatesView = false;
        ViewModel.IsProblemFilesView = true;
        ViewModel.LoadProblemFiles();
        SyncSurfaceToggles();
    }

    // Implements spec §4.12: Opens the problem files surface from an InfoBar action.
    private void ShowProblemFiles_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDuplicatesView = false;
        ViewModel.IsProblemFilesView = true;
        ViewModel.LoadProblemFiles();
        SyncSurfaceToggles();
    }

    // Implements spec §4.2: Browsing - Re-asserts the surface switcher from the view model.
    // A ToggleButton flips its own IsChecked before Click runs, so clicking the surface that is
    // already active leaves the view model unchanged, gives the OneWay binding nothing to push back,
    // and strands the active segment rendering as unchecked. Writing all three states here fixes
    // that; the bindings still cover changes made from anywhere else.
    private void SyncSurfaceToggles()
    {
        BrowseViewToggleButton.IsChecked = ViewModel.IsBrowseView;
        DuplicatesViewToggleButton.IsChecked = ViewModel.IsDuplicatesView;
        ProblemFilesViewToggleButton.IsChecked = ViewModel.IsProblemFilesView;
    }

    private const double MinZoomSize = 160;
    private const double MaxZoomSize = 480;

    private static double ZoomPercentToSize(double percent) => MinZoomSize + (percent / 100.0) * (MaxZoomSize - MinZoomSize);
    private static double SizeToZoomPercent(double size) => Math.Clamp((size - MinZoomSize) / (MaxZoomSize - MinZoomSize) * 100.0, 0, 100);

    // Implements spec §4.2: Browsing - Applies the current zoom size once the panel is realised.
    private void MainGridView_Loaded(object sender, RoutedEventArgs e)
    {
        GridZoomSlider.Value = SizeToZoomPercent(ViewModel.GridZoomSize);
        ApplyGridZoom();
    }

    // Implements spec §4.2: Browsing - Adobe Lightroom-style continuous thumbnail zoom slider
    private void GridZoomSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        double size = ZoomPercentToSize(e.NewValue);
        ViewModel.GridZoomSize = size;
        ApplyGridZoom(size);
    }

    // Implements spec §4.2: Browsing - Ctrl+wheel zoom over the grid, smoothly adjusting the zoom slider
    private void MainGridView_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) != VirtualKeyModifiers.Control)
        {
            return;
        }

        int delta = e.GetCurrentPoint(MainGridView).Properties.MouseWheelDelta;
        if (delta == 0) return;

        double step = delta > 0 ? 3 : -3;
        double newPercent = Math.Clamp(GridZoomSlider.Value + step, 0, 100);
        GridZoomSlider.Value = newPercent;
        e.Handled = true;
    }

    private void MainGridView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep zoom level in sync on resize
        if (e.NewSize.Width > 0 && Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 1)
        {
            ApplyGridZoom();
        }
    }

    // Implements spec §4.2: Browsing - Finds a visual descendant of a specific type
    private static T? FindVisualDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T target) return target;
            var result = FindVisualDescendant<T>(child);
            if (result != null) return result;
        }
        return null;
    }

    // Implements spec §4.2: Browsing - Gets the usable width of the grid viewport
    private double GetGridViewportWidth()
    {
        var sv = FindVisualDescendant<ScrollViewer>(MainGridView);
        if (sv != null)
        {
            double scrollbarWidth = (sv.ComputedVerticalScrollBarVisibility == Visibility.Visible) ? 14.0 : 0.0;
            if (sv.ActualWidth > 0)
            {
                return Math.Max(0, sv.ActualWidth - scrollbarWidth);
            }
        }

        if (MainGridView.ActualWidth > 0)
        {
            return MainGridView.ActualWidth;
        }

        if (BrowseSurfaceGrid.ActualWidth > 0)
        {
            return BrowseSurfaceGrid.ActualWidth;
        }

        return 0;
    }

    // Implements spec §4.2: Browsing - Continuous smooth zoom maintaining 16:9 clip ratio and centering grid with even side spaces
    private void ApplyGridZoom(double size = 0)
    {
        if (size <= 0) size = ViewModel.GridZoomSize;
        if (size <= 0) size = 260;

        if (MainGridView.ItemsPanelRoot is ItemsWrapGrid wrapGrid)
        {
            double itemWidth = Math.Round(size);

            // 16:9 aspect ratio for the video clip thumbnail preview inside the card.
            // Card padding is 8px on each side (total 16px).
            // Footer text and metadata area occupies ~58px.
            double thumbWidth = Math.Max(itemWidth - 16.0, 32.0);
            double thumbHeight = Math.Round(thumbWidth * 9.0 / 16.0);
            double itemHeight = thumbHeight + 58.0;

            if (Math.Abs(wrapGrid.ItemWidth - itemWidth) >= 0.5 || Math.Abs(wrapGrid.ItemHeight - itemHeight) >= 0.5)
            {
                wrapGrid.ItemWidth = itemWidth;
                wrapGrid.ItemHeight = itemHeight;
            }

            double availableWidth = GetGridViewportWidth();
            if (availableWidth > 0 && itemWidth > 0)
            {
                int cols = Math.Max(1, (int)Math.Floor(availableWidth / itemWidth));
                double totalWidth = cols * itemWidth;
                double remaining = Math.Max(0, availableWidth - totalWidth);
                double sidePadding = Math.Floor(remaining / 2.0);

                if (Math.Abs(MainGridView.Padding.Left - sidePadding) >= 1.0)
                {
                    MainGridView.Padding = new Thickness(sidePadding, 0, sidePadding, 0);
                }
            }
        }
    }

    // Implements spec §4.2: Browsing - Selects the thumbnail grid view.
    private void GridViewModeButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SetViewMode("grid");
        CloseInlinePlayer();
        SyncViewModeToggles();
        ApplyGridZoom();
    }

    // Implements spec §4.2: Browsing - Selects the metadata list view.
    private void ListViewModeButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SetViewMode("list");
        CloseInlinePlayer();
        SyncViewModeToggles();
    }

    // Implements spec §4.2: Browsing - Selects single view mode (Loupe / full player).
    private void SingleViewModeButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SetViewMode("single");
        OpenSingleViewForSelectedOrFirst();
        SyncViewModeToggles();
    }

    private void OpenSingleViewForSelectedOrFirst()
    {
        var selectedItem = (MainGridView.SelectedItems.OfType<VideoDisplayModel>().FirstOrDefault()
            ?? MainListView.SelectedItems.OfType<VideoDisplayModel>().FirstOrDefault()
            ?? ViewModel.VirtualCollection.FirstOrDefault());

        if (selectedItem != null)
        {
            MainGridView.SelectedItem = selectedItem;
            MainListView.SelectedItem = selectedItem;
            OpenInlinePlayer(selectedItem);
        }
    }

    // Implements spec §4.2: Browsing - Re-asserts the grid/list view switcher state
    private void SyncViewModeToggles()
    {
        GridViewModeButton.IsChecked = ViewModel.IsGridView;
        ListViewModeButton.IsChecked = ViewModel.IsListView;
    }

    private async void FirstRunAddFolder_Click(object sender, RoutedEventArgs e)
    {
        Serilog.Log.Information("FirstRunAddFolder_Click clicked");
        try
        {
            await PickAndAddFolderAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "FirstRunAddFolder_Click exception");
        }
    }

    // Implements spec §4.2: Browsing - Resets search and all filter controls.
    // Each assignment below raises SelectionChanged, and each of those pushes a filter into the
    // view-model. Batching them means the collection is re-queried once at the end instead of once
    // per control plus once for the command.
    private void ClearFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.BeginFilterUpdate();
        try
        {
            ResetFilterPickerLabels();
            ViewModel.ClearFiltersCommand.Execute(null);
        }
        finally
        {
            ViewModel.EndFilterUpdate();
        }
    }

    // Implements spec §4.2: Browsing - Returns every filter picker to its "no filter" label.
    // The dynamic menus (folder, tag) rebuild their checked state from the view model each time they
    // open, so only their buttons need resetting; the static menus own theirs, so their first item is
    // re-checked here too.
    private void ResetFilterPickerLabels()
    {
        DurationFilterText.Text = "All Durations";
        ResolutionFilterText.Text = "All";
        DateFilterText.Text = "All Dates";
        TagFilterText.Text = "All Tags";
        SourceFolderFilterText.Text = "All Folders (Merged)";
        SortFieldText.Text = "None";
        SortDirectionText.Text = "Asc";
        SortDirectionIcon.Glyph = "\uE74A";
        SortByNoneItem.IsChecked = true;

        CheckFirstItem(DurationFilterButton);
        CheckFirstItem(ResolutionFilterButton);
        CheckFirstItem(DateFilterButton);
    }

    // Implements spec §4.2: Browsing - Re-checks the leading ("All") entry of a static filter menu.
    private static void CheckFirstItem(DropDownButton button)
    {
        if (button.Flyout is MenuFlyout flyout && flyout.Items.Count > 0 && flyout.Items[0] is RadioMenuFlyoutItem first)
        {
            first.IsChecked = true;
        }
    }

    // Implements spec §4.2: Browsing - Opens Source Folder Management dialog
    private async void ManageFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        var listView = new ListView
        {
            ItemsSource = ViewModel.SourceFolders,
            DisplayMemberPath = "Path",
            Height = 180,
            SelectionMode = ListViewSelectionMode.Single
        };

        var removeButton = new Button
        {
            Content = "Remove Selected Folder",
            IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        listView.SelectionChanged += (s, args) =>
        {
            removeButton.IsEnabled = listView.SelectedItem != null;
        };

        removeButton.Click += (s, args) =>
        {
            if (listView.SelectedItem is SourceFolder selectedFolder)
            {
                ViewModel.RemoveFolder(selectedFolder);
            }
        };

        var addFolderButton = new Button
        {
            Content = "Add Folder...",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };

        var panel = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Managed Source Folders:", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                listView,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { addFolderButton, removeButton }
                }
            }
        };

        var dialog = new ContentDialog
        {
            Title = "Source Folder Manager",
            Content = panel,
            CloseButtonText = "Close",
            XamlRoot = this.XamlRoot
        };

        addFolderButton.Click += async (s, args) =>
        {
            dialog.Hide();
            await PickAndAddFolderAsync();
        };

        await dialog.ShowAsync();
    }

    // Implements spec §4.2: Browsing - Folder picker used by the left rail's pin command. Returns the
    // chosen path, or null when the user cancels.
    private static async Task<string?> PickFolderForLeftRailAsync()
    {
        try
        {
            var currentWin = App.CurrentWindow;
            if (currentWin == null) return null;

            var hwnd = WindowNative.GetWindowHandle(currentWin);
            if (hwnd == IntPtr.Zero) return null;

            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "PickFolderForLeftRailAsync failed");
            return null;
        }
    }

    // Implements spec §4.2: Browsing - WinUI 3 FolderPicker integration for adding source folders
    private async System.Threading.Tasks.Task PickAndAddFolderAsync()
    {
        try
        {
            var currentWin = App.CurrentWindow;
            if (currentWin == null)
            {
                Serilog.Log.Warning("PickAndAddFolderAsync: CurrentWindow is null");
                return;
            }

            var hwnd = WindowNative.GetWindowHandle(currentWin);
            if (hwnd == IntPtr.Zero)
            {
                Serilog.Log.Warning("PickAndAddFolderAsync: HWND is zero");
                return;
            }

            var folderPicker = new FolderPicker();
            folderPicker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(folderPicker, hwnd);

            var folder = await folderPicker.PickSingleFolderAsync();
            if (folder != null && !string.IsNullOrWhiteSpace(folder.Path))
            {
                await ViewModel.AddFolderAsync(folder.Path);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "PickAndAddFolderAsync failed");
        }
    }

    // Implements spec §4.2: Browsing - Handles sort dropdown selection change
    private void SortFieldItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem item && item.Tag is string tagStr)
        {
            SortFieldText.Text = item.Text;
            ViewModel.SetSortFieldCommand.Execute(tagStr);
        }
    }

    // Implements spec §4.2: Browsing - Selects a sort field by name, from the list column headers.
    private void SelectSortField(string fieldName)
    {
        foreach (var candidate in new[] { SortByNoneItem, SortByNameItem, SortByDateItem, SortBySizeItem, SortByDurationItem, SortByResolutionItem })
        {
            bool isMatch = string.Equals(candidate.Tag as string, fieldName, StringComparison.OrdinalIgnoreCase);
            candidate.IsChecked = isMatch;

            if (isMatch)
            {
                SortFieldText.Text = candidate.Text;
                ViewModel.SetSortFieldCommand.Execute(candidate.Tag as string);
            }
        }
    }

    // Implements spec §4.2: Browsing - Handles sort direction button click
    private void SortDirectionButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleSortDirectionCommand.Execute(null);

        bool isAsc = ViewModel.SelectedSortDirection == SortDirection.Ascending;
        SortDirectionIcon.Glyph = isAsc ? "\uE74A" : "\uE74B";
        SortDirectionText.Text = isAsc ? "Asc" : "Desc";
    }

    // Implements spec §4.2: Browsing - Handles list header column click to set sort column
    private void HeaderColumn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string fieldName)
        {
            if (Enum.TryParse<VideoSortField>(fieldName, true, out var targetField))
            {
                if (ViewModel.SelectedSortField == targetField)
                {
                    SortDirectionButton_Click(sender, e);
                }
                else
                {
                    SelectSortField(fieldName);
                }
            }
        }
    }

    // Implements spec §4.2: Browsing - Tracks multi-selection changes in GridView and ListView
    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListViewBase listView)
        {
            foreach (var item in e.AddedItems.OfType<VideoDisplayModel>())
            {
                item.IsSelected = true;
            }
            foreach (var item in e.RemovedItems.OfType<VideoDisplayModel>())
            {
                item.IsSelected = false;
            }
            ViewModel.UpdateSelectionCount(listView.SelectedItems.Count);
        }
    }

    // Implements spec §4.2: Browsing - Full keyboard navigation: Enter opens inline playback, Delete triggers delete stub, Arrow keys navigate grid
    private void List_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is ListViewBase listView)
        {
            var isCtrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (isCtrl && e.Key == VirtualKey.A)
            {
                listView.SelectAll();
                e.Handled = true;
                return;
            }

            if (e.Key == VirtualKey.Escape)
            {
                if (listView.SelectedItems.Count > 0)
                {
                    listView.SelectedItems.Clear();
                    e.Handled = true;
                    return;
                }
            }

            if (e.Key == VirtualKey.Enter)
            {
                var selectedItem = listView.SelectedItem as VideoDisplayModel
                    ?? (ViewModel.VirtualCollection.Count > 0 ? ViewModel.VirtualCollection[0] : null);
                if (selectedItem != null)
                {
                    HoverController.ResetActiveHover();
                    OpenInlinePlayer(selectedItem);
                    e.Handled = true;
                }
            }
            else if (e.Key == VirtualKey.Delete)
            {
                var selectedItems = listView.SelectedItems
                    .OfType<VideoDisplayModel>()
                    .Select(x => (x.Path, (long?)x.Id))
                    .ToList();
                if (selectedItems.Count > 0)
                {
                    _ = PromptAndDeleteItemsAsync(selectedItems);
                    e.Handled = true;
                }
            }
            else if (listView == MainGridView && (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown))
            {
                if (NavigateGrid(e.Key))
                {
                    e.Handled = true;
                }
            }
        }
    }

    // Implements spec §4.2: Browsing - Navigates grid selection using keyboard arrow and paging keys
    private bool NavigateGrid(VirtualKey key)
    {
        int count = ViewModel.VirtualCollection.Count;
        if (count == 0) return false;

        int currentIndex = -1;
        if (MainGridView.SelectedItem is VideoDisplayModel current)
        {
            currentIndex = ViewModel.VirtualCollection.IndexOf(current);
        }
        if (currentIndex < 0)
        {
            currentIndex = MainGridView.SelectedIndex;
        }

        if (currentIndex < 0)
        {
            SelectAndFocusGridItem(0);
            return true;
        }

        int columns = GetGridColumnCount();
        int targetIndex = currentIndex;

        switch (key)
        {
            case VirtualKey.Left:
                targetIndex = Math.Max(0, currentIndex - 1);
                break;
            case VirtualKey.Right:
                targetIndex = Math.Min(count - 1, currentIndex + 1);
                break;
            case VirtualKey.Up:
                targetIndex = Math.Max(0, currentIndex - columns);
                break;
            case VirtualKey.Down:
                targetIndex = Math.Min(count - 1, currentIndex + columns);
                break;
            case VirtualKey.Home:
                targetIndex = 0;
                break;
            case VirtualKey.End:
                targetIndex = count - 1;
                break;
            case VirtualKey.PageUp:
                int rowsUp = GetGridRowCount();
                targetIndex = Math.Max(0, currentIndex - (columns * rowsUp));
                break;
            case VirtualKey.PageDown:
                int rowsDown = GetGridRowCount();
                targetIndex = Math.Min(count - 1, currentIndex + (columns * rowsDown));
                break;
            default:
                return false;
        }

        SelectAndFocusGridItem(targetIndex);
        return true;
    }

    // Implements spec §4.2: Browsing - Calculates number of columns currently visible in the grid
    private int GetGridColumnCount()
    {
        double availableWidth = GetGridViewportWidth();
        if (MainGridView.ItemsPanelRoot is ItemsWrapGrid wrapGrid && wrapGrid.ItemWidth > 0)
        {
            if (availableWidth > 0)
            {
                return Math.Max(1, (int)Math.Floor(availableWidth / wrapGrid.ItemWidth));
            }
        }

        double itemWidth = ViewModel.GridZoomSize > 0 ? ViewModel.GridZoomSize : 260;
        if (availableWidth > 0)
        {
            return Math.Max(1, (int)Math.Floor(availableWidth / itemWidth));
        }

        return 1;
    }

    // Implements spec §4.2: Browsing - Calculates number of visible rows in the grid viewport
    private int GetGridRowCount()
    {
        if (MainGridView.ItemsPanelRoot is ItemsWrapGrid wrapGrid && wrapGrid.ItemHeight > 0)
        {
            double availableHeight = MainGridView.ActualHeight;
            if (availableHeight > 0)
            {
                return Math.Max(1, (int)Math.Floor(availableHeight / wrapGrid.ItemHeight));
            }
        }

        double itemHeight = 195;
        double height = MainGridView.ActualHeight > 0 ? MainGridView.ActualHeight : BrowseSurfaceGrid.ActualHeight;
        if (height > 0)
        {
            return Math.Max(1, (int)Math.Floor(height / itemHeight));
        }

        return 1;
    }

    // Implements spec §4.2: Browsing - Selects, scrolls to, and focuses a grid item
    private void SelectAndFocusGridItem(int index)
    {
        if (index < 0 || index >= ViewModel.VirtualCollection.Count) return;

        var item = ViewModel.VirtualCollection[index];
        if (item == null) return;

        MainGridView.SelectedIndex = index;
        MainGridView.SelectedItem = item;
        MainGridView.ScrollIntoView(item);

        if (MainGridView.ContainerFromIndex(index) is Control container)
        {
            container.Focus(FocusState.Keyboard);
        }
        else
        {
            MainGridView.Focus(FocusState.Keyboard);
        }
    }

    /// <summary>
    /// Hover preview controller driving debounced scrub-strip frame swapping. Spec §4.3.
    /// </summary>
    public VideoSorter.App.Services.HoverPreviewController HoverController { get; } = new();

    /// <summary>
    /// Asks a tile for its thumbnail the moment its container is realized into the viewport.
    /// Spec §4.2, §4.3.
    /// </summary>
    /// <remarks>
    /// This is the only signal in the app that says "this item is on screen". Before it existed,
    /// thumbnail loading was driven solely by page materialization and shared a newest-first queue
    /// with SQL page prefetch, so on-screen tiles were reliably serviced last and their image did not
    /// appear until the user hovered - hover being the one path that skips the queue. The realized
    /// container gets its request into the priority lane instead.
    /// </remarks>
    private void VideoList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        // Recycled containers are off-screen by definition; their eventual re-realization will ask
        // again. Phase 0 only: this fires once per container per item, before the item renders.
        if (args.InRecycleQueue || args.Phase != 0) return;

        if (args.Item is VideoDisplayModel tile)
        {
            tile.IsSelected = sender.SelectedItems.Contains(tile);
            tile.RequestThumbnailNow();
        }
    }

    // Implements spec §4.3: Hover preview — Handles pointer entering tile container with 200ms debounce and adjacent prefetch
    private void Tile_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is VideoDisplayModel tile)
        {
            int index = ViewModel.VirtualCollection.IndexOf(tile);

            // Only prefetch a neighbour that is already paged in. Indexing the collection directly
            // would fetch a whole new page synchronously when hovering the last tile of one.
            VideoDisplayModel? nextTile = null;
            if (index >= 0)
            {
                ViewModel.VirtualCollection.TryGetRealized(index + 1, out nextTile);
            }

            HoverController.OnPointerEntered(tile, nextTile);
        }
    }

    // Implements spec §4.3: Hover preview — Cycles scrub-strip frames as cursor moves horizontally across tile container
    private void Tile_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is VideoDisplayModel tile)
        {
            var point = e.GetCurrentPoint(fe).Position;
            HoverController.OnPointerMoved(tile, point.X, fe.ActualWidth);
        }
    }

    // Implements spec §4.3: Hover preview — Handles pointer exit and evicts loaded scrub frames from RAM
    private void Tile_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is VideoDisplayModel tile)
        {
            HoverController.OnPointerExited(tile);
        }
    }

    // Implements spec §4.3: Preview - Double tap/click on item opens full playback inline in the browse pane
    private void Item_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        HoverController.ResetActiveHover();
        if (sender is ListViewBase listView && listView.SelectedItem is VideoDisplayModel selectedItem)
        {
            OpenInlinePlayer(selectedItem);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Inline playback surface, realised on first use because it is declared x:Load="False". Spec §4.3, §6.
    /// </summary>
    private InlinePlayerControl? _inlinePlayer;

    /// <summary>
    /// Resumes playback in the main application's inline player after popping out. Spec §4.3.
    /// </summary>
    public static void ReturnFromPopOut(string videoPath, long startPositionMs = 0)
    {
        if (App.CurrentWindow is Window window)
        {
            window.Activate();
            if (window.Content is Frame frame && frame.Content is MainPage mainPage)
            {
                mainPage.OpenInlinePlayer(videoPath, startPositionMs);
            }
        }
    }

    /// <summary>
    /// Opens the specified video for full playback in the browsing pane. Spec §4.3.
    /// </summary>
    /// <param name="video">Grid or list item whose file should play.</param>
    public void OpenInlinePlayer(VideoDisplayModel video)
    {
        if (video == null || string.IsNullOrWhiteSpace(video.Path)) return;
        OpenInlinePlayer(video.Path, 0);
    }

    /// <summary>
    /// Opens the specified video file path for full playback in the browsing pane. Spec §4.3.
    /// </summary>
    /// <param name="videoPath">Absolute path of the video file to play.</param>
    /// <param name="startPositionMs">Optional millisecond position to resume playback from.</param>
    public void OpenInlinePlayer(string videoPath, long startPositionMs = 0)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return;

        VideoSorter.App.Services.PlaybackSessionManager.RegisterActiveSession(() => CloseInlinePlayer());
        InlinePlayerControl player = EnsureInlinePlayer();
        player.Visibility = Visibility.Visible;
        player.Open(videoPath, startPositionMs);
    }

    /// <summary>
    /// Realises the deferred inline player and wires its host-owned behaviours once. Spec §4.3, §6.
    /// </summary>
    private InlinePlayerControl EnsureInlinePlayer()
    {
        if (_inlinePlayer != null) return _inlinePlayer;

        // x:Load="False" leaves the field null until the tree is realised on demand (spec §6).
        FindName(nameof(InlinePlayer));
        _inlinePlayer = InlinePlayer;

        _inlinePlayer.CloseRequested += InlinePlayer_CloseRequested;
        _inlinePlayer.PopOutRequested += InlinePlayer_PopOutRequested;
        _inlinePlayer.FullscreenRequested += InlinePlayer_FullscreenRequested;

        return _inlinePlayer;
    }

    // Implements spec §4.3: Preview - Closes the inline player and releases its libVLC session
    private void InlinePlayer_CloseRequested(object? sender, EventArgs e) => CloseInlinePlayer();

    // Implements spec §4.3: Preview - Detaches inline playback into the separate playback window
    private void InlinePlayer_PopOutRequested(object? sender, PopOutRequestedEventArgs e)
    {
        string path = e.Path;
        long positionMs = e.PositionMs;

        // Release the inline session first: two live libVLC players would both hold the same file
        // handle, which is exactly the lock that blocks a subsequent move. Spec §4.3, §6.
        CloseInlinePlayer();
        OpenPlaybackWindow(path, positionMs);
    }

    /// <summary>True when inline player session is open.</summary>
    public bool IsInlinePlayerOpen => _inlinePlayer?.IsOpen == true;

    /// <summary>True when inline player element is visible.</summary>
    public bool IsInlinePlayerVisible => _inlinePlayer?.Visibility == Visibility.Visible;

    /// <summary>True when inline player is in fullscreen mode.</summary>
    public bool IsInlinePlayerFullscreen => _inlinePlayer?.IsFullscreen == true;

    /// <summary>Toggles inline player fullscreen mode.</summary>
    public void ToggleInlinePlayerFullscreen() => _inlinePlayer?.ToggleFullscreen();

    // Implements spec §4.3: Preview - Applies fullscreen presentation requested by the inline player
    private void InlinePlayer_FullscreenRequested(object? sender, bool fullscreen) => ApplyPlayerFullscreen(fullscreen);

    /// <summary>
    /// Stops inline playback, disposes its libVLC objects and restores the grid. Spec §4.3, §6.
    /// </summary>
    public void CloseInlinePlayer()
    {
        if (_inlinePlayer == null) return;

        if (_inlinePlayer.IsFullscreen)
        {
            ApplyPlayerFullscreen(false);
        }

        _inlinePlayer.ClosePlayer();
        _inlinePlayer.Visibility = Visibility.Collapsed;
        VideoSorter.App.Services.PlaybackSessionManager.UnregisterSession(() => CloseInlinePlayer());

        if (ViewModel.IsSingleView)
        {
            ViewModel.SetViewMode("grid");
            SyncViewModeToggles();
        }
    }

    /// <summary>
    /// Collapses the surrounding browsing chrome and switches the window presenter for fullscreen. Spec §4.3.
    /// </summary>
    /// <param name="fullscreen">True to present the inline player fullscreen.</param>
    private void ApplyPlayerFullscreen(bool fullscreen)
    {
        if (_inlinePlayer == null) return;

        Visibility chromeVisibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        TopCommandBar.Visibility = chromeVisibility;
        FilterBar.Visibility = chromeVisibility;
        StatusBar.Visibility = chromeVisibility;
        LeftRailControlView.Visibility = chromeVisibility;

        // The rail's column keeps its 280px track even when the rail is hidden, so the track itself
        // has to collapse or fullscreen video would be inset by an empty gutter. Spec §4.3.
        LeftRailColumn.Width = fullscreen ? new GridLength(0) : new GridLength(300);
        BrowseSurfaceGrid.Margin = fullscreen ? new Thickness(0) : new Thickness(16, 12, 16, 12);

        if (App.CurrentWindow is Window window)
        {
            // The extended-into-content title bar is not part of this page's tree, so collapsing the
            // browsing chrome above left a 32px system drag strip lying across the top of the
            // "fullscreen" video, eating pointer input there. Spec §4.3.
            if (window is MainWindow mainWindow)
            {
                mainWindow.SetTitleBarVisible(!fullscreen);
            }

            IntPtr hwnd = WindowNative.GetWindowHandle(window);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            appWindow.SetPresenter(fullscreen
                ? Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen
                : Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
        }

        // Last, so it runs after the presenter swap that drops focus: SetFullscreenState reclaims
        // focus for the player, which is what keeps the shortcuts alive in fullscreen. Spec §4.2, §4.3.
        _inlinePlayer.SetFullscreenState(fullscreen);
    }

    /// <summary>
    /// Opens the full LibVLC playback window for the specified video. Spec §4.3.
    /// </summary>
    public void OpenPlaybackWindow(VideoDisplayModel video)
    {
        if (video == null) return;
        OpenPlaybackWindow(video.Path);
    }

    /// <summary>
    /// Opens the full LibVLC playback window for the specified file path. Spec §4.3.
    /// </summary>
    /// <param name="videoPath">Absolute path of the video file to play.</param>
    /// <param name="startPositionMs">Optional millisecond position to resume playback from.</param>
    public void OpenPlaybackWindow(string videoPath, long startPositionMs = 0)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return;
        if (!System.IO.File.Exists(videoPath)) return;

        CloseInlinePlayer();
        var playbackWindow = new PlaybackWindow(videoPath, startPositionMs);
        VideoSorter.App.Services.PlaybackSessionManager.RegisterActiveSession(() => { try { playbackWindow.Close(); } catch {} }, playbackWindow);
        playbackWindow.Activate();
    }

    // Implements spec §4.4: Drag-and-drop - Initiates drag of one or more selected video items
    private void List_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var selected = e.Items.OfType<VideoDisplayModel>().ToList();
        if (selected.Count == 0) return;

        LeftRailControl.ActiveDragPayload = selected.Select(x => (x.Path, (long?)x.Id)).ToList();
        e.Data.SetText(string.Join(Environment.NewLine, selected.Select(x => x.Path)));
    }

    // Implements spec §4.4: Custom compact drag visual showing a small icon instead of the full video thumbnail
    private void List_DragStarting(UIElement sender, DragStartingEventArgs e)
    {
        var selected = (ViewModel.IsGridView ? MainGridView.SelectedItems : MainListView.SelectedItems)
            .OfType<VideoDisplayModel>()
            .ToList();

        string? filename = selected.FirstOrDefault()?.Filename;
        if (string.IsNullOrEmpty(filename) && LeftRailControl.ActiveDragPayload != null && LeftRailControl.ActiveDragPayload.Count > 0)
        {
            filename = System.IO.Path.GetFileName(LeftRailControl.ActiveDragPayload[0].SourcePath);
        }

        filename ??= "Video";
        int totalCount = selected.Count > 0 ? selected.Count : (LeftRailControl.ActiveDragPayload?.Count ?? 1);
        if (totalCount > 1)
        {
            filename = $"{filename} (+{totalCount - 1} more)";
        }

        e.Data.Properties.Title = filename;
        try
        {
            var dragBitmap = VideoSorter.App.Services.DragVisualHelper.CreateDragIconBitmap(totalCount);
            if (dragBitmap != null)
            {
                e.DragUI.SetContentFromSoftwareBitmap(dragBitmap, new Windows.Foundation.Point(8, 8));
            }
            else
            {
                e.DragUI.SetContentFromDataPackage();
            }
        }
        catch
        {
            e.DragUI.SetContentFromDataPackage();
        }
    }

    // Implements spec §4.4: Drag-and-drop - Handles drop on left rail pinned folder or tree node
    private async void LeftRailControlView_ItemsDroppedOnFolder(object? sender, FolderDroppedEventArgs e)
    {
        await ViewModel.ExecuteSortOperationAsync(
            e.DroppedItems,
            e.TargetFolder,
            filename => PromptConflictDialogAsync(this.XamlRoot, filename));
    }

    // Implements spec §4.2: Right-click item selection - selects unselected item before opening context menu
    private void List_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement element)
        {
            var item = element.DataContext as VideoDisplayModel;
            var list = sender as ListViewBase;
            if (list != null && item != null)
            {
                if (!list.SelectedItems.Contains(item))
                {
                    list.SelectedItem = item;
                }
            }
        }
    }

    // Implements spec §4.4 & §4.6: Context Menu - Populates "Add to folder" flyout submenu and sets enabled state for Rename/Delete
    private void VideoContextMenu_Opening(object sender, object e)
    {
        var selectedItems = (ViewModel.IsGridView ? MainGridView.SelectedItems : MainListView.SelectedItems)
            .OfType<VideoDisplayModel>()
            .ToList();

        int count = selectedItems.Count;
        GridAddToFolderSubMenu.IsEnabled = (count > 0);
        ListAddToFolderSubMenu.IsEnabled = (count > 0);
        GridSmartSortSubMenu.IsEnabled = (count > 0 || ViewModel.VirtualCollection.Count > 0);
        ListSmartSortSubMenu.IsEnabled = (count > 0 || ViewModel.VirtualCollection.Count > 0);
        GridTagsSubMenu.IsEnabled = (count > 0);
        ListTagsSubMenu.IsEnabled = (count > 0);
        GridRenameMenuItem.IsEnabled = (count == 1);
        ListRenameMenuItem.IsEnabled = (count == 1);
        GridDeleteMenuItem.IsEnabled = (count > 0);
        ListDeleteMenuItem.IsEnabled = (count > 0);

        // The properties dialog describes one file, so it follows Rename's single-selection rule.
        GridViewInfoMenuItem.IsEnabled = (count == 1);
        ListViewInfoMenuItem.IsEnabled = (count == 1);

        var flyout = sender as MenuFlyout;
        if (flyout == null) return;

        var subMenu = flyout.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault(x => x.Name == "GridAddToFolderSubMenu" || x.Name == "ListAddToFolderSubMenu");
        if (subMenu == null) return;

        subMenu.Items.Clear();

        if (count == 0)
        {
            var placeholder = new MenuFlyoutItem { Text = "(No items selected)", IsEnabled = false };
            subMenu.Items.Add(placeholder);
            return;
        }

        var targets = selectedItems.Select(x => (x.Path, (long?)x.Id)).ToList();

        // Populate quick-access pinned target folders
        foreach (var pinned in ViewModel.LeftRail.PinnedFolders)
        {
            var item = new MenuFlyoutItem
            {
                Text = pinned.DisplayName,
                Icon = new FontIcon { Glyph = "\uE8B7" }
            };
            ToolTipService.SetToolTip(item, pinned.Path);

            string targetPath = pinned.Path;
            item.Click += async (s, args) =>
            {
                await ViewModel.ExecuteSortOperationAsync(
                    targets,
                    targetPath,
                    filename => PromptConflictDialogAsync(this.XamlRoot, filename));
            };

            subMenu.Items.Add(item);
        }

        subMenu.Items.Add(new MenuFlyoutSeparator());

        var browseItem = new MenuFlyoutItem
        {
            Text = "Browse...",
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        browseItem.Click += async (s, args) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");

            var hwnd = WindowNative.GetWindowHandle(App.CurrentWindow);
            InitializeWithWindow.Initialize(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder != null)
            {
                await ViewModel.ExecuteSortOperationAsync(
                    targets,
                    folder.Path,
                    filename => PromptConflictDialogAsync(this.XamlRoot, filename));
            }
        };
        subMenu.Items.Add(browseItem);

        // Populate Tags Sub-Menu (spec §4.7)
        var tagSubMenu = flyout.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault(x => x.Name == "GridTagsSubMenu" || x.Name == "ListTagsSubMenu");
        if (tagSubMenu != null)
        {
            tagSubMenu.Items.Clear();

            if (count == 0)
            {
                tagSubMenu.Items.Add(new MenuFlyoutItem { Text = "(No items selected)", IsEnabled = false });
            }
            else
            {
                // AvailableTags is loaded during startup and re-loaded whenever a tag is created or
                // edited, so re-querying SQLite on every right-click was a synchronous database
                // round trip on the UI thread for a list that had not changed. Spec §4.7.
                if (ViewModel.AvailableTags.Count == 0)
                {
                    ViewModel.LoadAvailableTags();
                }

                var selectedDisplayModels = selectedItems.ToList();
                var tagTargets = selectedDisplayModels.Select(x => (x.Id, x.Path)).ToList();

                foreach (var tag in ViewModel.AvailableTags)
                {
                    bool isAppliedToAll = selectedDisplayModels.All(v => v.Tags.Any(t => t.Id == tag.Id));

                    var tagItem = new ToggleMenuFlyoutItem
                    {
                        Text = tag.Name,
                        IsChecked = isAppliedToAll,
                        Icon = new FontIcon
                        {
                            Glyph = "\uE8EC",
                            Foreground = TagColorConverter.Convert(tag.Color, typeof(Microsoft.UI.Xaml.Media.Brush), string.Empty, string.Empty) as Microsoft.UI.Xaml.Media.Brush
                        }
                    };


                    tagItem.Click += async (s, args) =>
                    {
                        bool apply = !isAppliedToAll;
                        await ViewModel.ExecuteTagOperationAsync(tagTargets, tag.Id, apply);
                    };

                    tagSubMenu.Items.Add(tagItem);
                }

                tagSubMenu.Items.Add(new MenuFlyoutSeparator());

                var createTagItem = new MenuFlyoutItem
                {
                    Text = "New Tag...",
                    Icon = new FontIcon { Glyph = "\uE710" }
                };

                createTagItem.Click += async (s, args) =>
                {
                    await PromptCreateTagDialogAsync(tagTargets);
                };

                tagSubMenu.Items.Add(createTagItem);
            }
        }
    }

    // Implements spec §4.7: Prompt for custom tag creation
    private async Task PromptCreateTagDialogAsync(List<(long VideoId, string SourcePath)> targets)
    {
        var textBox = new TextBox { PlaceholderText = "Enter tag name..." };
        var dialog = new ContentDialog
        {
            Title = "Create New Tag",
            Content = textBox,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(textBox.Text))
        {
            var tag = ViewModel.CreateCustomTag(textBox.Text.Trim());
            if (targets != null && targets.Count > 0)
            {
                await ViewModel.ExecuteTagOperationAsync(targets, tag.Id, isApplying: true);
            }
        }
    }

    // Implements spec §4.6: Right-Click File Management - Handles Rename context menu action
    private async void RenameMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var selectedItem = (ViewModel.IsGridView ? MainGridView.SelectedItems : MainListView.SelectedItems)
            .OfType<VideoDisplayModel>()
            .FirstOrDefault();

        if (selectedItem == null || string.IsNullOrWhiteSpace(selectedItem.Path)) return;

        string currentName = selectedItem.Filename;
        var textBox = new TextBox
        {
            Text = currentName,
            SelectionStart = 0,
            SelectionLength = System.IO.Path.GetFileNameWithoutExtension(currentName).Length
        };

        var dialog = new ContentDialog
        {
            Title = "Rename Video File",
            Content = textBox,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            string newName = textBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(newName) && !string.Equals(newName, currentName, StringComparison.OrdinalIgnoreCase))
            {
                await ViewModel.ExecuteRenameAsync(selectedItem.Path, selectedItem.Id, newName);
            }
        }
    }

    // Implements spec §4.6: Right-Click File Management - Handles Create New Folder context menu action
    private async void CreateFolderMenuItem_Click(object sender, RoutedEventArgs e)
    {
        string? parentFolder = ViewModel.SelectedSourceFolder?.Path;
        if (string.IsNullOrWhiteSpace(parentFolder))
        {
            var firstItem = (ViewModel.IsGridView ? MainGridView.SelectedItems : MainListView.SelectedItems)
                .OfType<VideoDisplayModel>()
                .FirstOrDefault();

            if (firstItem != null && !string.IsNullOrWhiteSpace(firstItem.Path))
            {
                parentFolder = System.IO.Path.GetDirectoryName(firstItem.Path);
            }
            else if (ViewModel.SourceFolders.Count > 0)
            {
                parentFolder = ViewModel.SourceFolders[0].Path;
            }
        }

        if (string.IsNullOrWhiteSpace(parentFolder) || !System.IO.Directory.Exists(parentFolder))
        {
            return;
        }

        var textBox = new TextBox
        {
            PlaceholderText = "New Folder Name",
            Text = "New Folder"
        };

        var dialog = new ContentDialog
        {
            Title = "Create New Folder",
            Content = textBox,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            string folderName = textBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(folderName))
            {
                await ViewModel.CreateNewFolderAsync(parentFolder, folderName);
            }
        }
    }

    // Implements spec §4.6: Right-Click File Management - Handles Delete context menu action
    private async void DeleteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var selectedItems = (ViewModel.IsGridView ? MainGridView.SelectedItems : MainListView.SelectedItems)
            .OfType<VideoDisplayModel>()
            .Select(x => (x.Path, (long?)x.Id))
            .ToList();

        if (selectedItems.Count == 0) return;

        await PromptAndDeleteItemsAsync(selectedItems);
    }

    // Implements spec §4.6: Right-Click File Management - Prompts for confirmation if permanent delete is set, then deletes
    private async Task PromptAndDeleteItemsAsync(IEnumerable<(string Path, long? VideoId)> items)
    {
        var itemList = items.ToList();
        if (itemList.Count == 0) return;

        bool isPermanent = bool.TryParse(ViewModel.GetSetting("permanent_delete", "false"), out var pd) && pd;

        if (isPermanent)
        {
            var dialog = new ContentDialog
            {
                Title = "Confirm Permanent Delete",
                Content = $"Are you sure you want to permanently delete {itemList.Count} selected item(s)? This action CANNOT be undone.",
                PrimaryButtonText = "Permanently Delete",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
            {
                return;
            }
        }

        await ViewModel.ExecuteDeleteAsync(itemList, isPermanent);
    }

    // Implements spec §4.4: Filename conflict prompt dialog with apply-to-all option
    public static async Task<ConflictResolution> PromptConflictDialogAsync(XamlRoot xamlRoot, string filename)
    {
        var applyAllCheckBox = new CheckBox
        {
            Content = "Apply this action to all remaining conflicts in this batch",
            Margin = new Thickness(0, 8, 0, 0)
        };

        var stack = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = $"A file named '{filename}' already exists in the target folder. How would you like to proceed?",
                    TextWrapping = TextWrapping.Wrap
                },
                applyAllCheckBox
            }
        };

        var dialog = new ContentDialog
        {
            Title = "Filename Conflict",
            Content = stack,
            PrimaryButtonText = "Overwrite",
            SecondaryButtonText = "Skip",
            CloseButtonText = "Auto-Rename",
            XamlRoot = xamlRoot
        };

        var result = await dialog.ShowAsync();

        ConflictDecision decision = result switch
        {
            ContentDialogResult.Primary => ConflictDecision.Overwrite,
            ContentDialogResult.Secondary => ConflictDecision.Skip,
            _ => ConflictDecision.Rename
        };

        return new ConflictResolution(decision, applyAllCheckBox.IsChecked == true);
    }

    // Implements spec §4.4: Crash Recovery - Displays pop-up modal ContentDialog for unfinished operations from previous session
    private async Task<CrashRecoveryUserChoice> ShowCrashRecoveryDialogAsync(List<OperationLogRecord> pending)
    {
        var firstRecord = pending[0];
        string opType = firstRecord.Header.OperationType;
        int count = pending.Count;

        var dialog = new ContentDialog
        {
            Title = "Previous Session Interrupted",
            Content = new TextBlock
            {
                Text = $"Found {count} unfinished '{opType}' operation(s) from a previous session.\n\nWhat would you like to do?",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "Resume Operations",
            SecondaryButtonText = "Roll Back",
            CloseButtonText = "Discard / Ignore",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => CrashRecoveryUserChoice.Resume,
            ContentDialogResult.Secondary => CrashRecoveryUserChoice.Rollback,
            _ => CrashRecoveryUserChoice.Discard
        };
    }

    // Implements spec §4.5 & §9.3: Smart-Sort handlers for resolution, duration bucket, file date (month/week) & file size
    private async void SmartSortResolution_Click(object sender, RoutedEventArgs e) => await TriggerSmartSortAsync(SmartSortCriterion.Resolution);
    private async void SmartSortDuration_Click(object sender, RoutedEventArgs e) => await TriggerSmartSortAsync(SmartSortCriterion.DurationBucket);
    private async void SmartSortFileDateMonth_Click(object sender, RoutedEventArgs e) => await TriggerSmartSortAsync(SmartSortCriterion.FileDateMonth);
    private async void SmartSortFileDateWeek_Click(object sender, RoutedEventArgs e) => await TriggerSmartSortAsync(SmartSortCriterion.FileDateWeek);
    private async void SmartSortFileSize_Click(object sender, RoutedEventArgs e) => await TriggerSmartSortAsync(SmartSortCriterion.FileSize);

    private async Task TriggerSmartSortAsync(SmartSortCriterion criterion)
    {
        var selectedItems = (ViewModel.IsGridView ? MainGridView.SelectedItems : MainListView.SelectedItems)
            .OfType<VideoDisplayModel>()
            .ToList();

        await ViewModel.ExecuteSmartSortAsync(criterion, selectedItems.Count > 0 ? selectedItems : null);
    }

    /// <summary>
    /// Widens a ContentDialog card beyond WinUI's stock 548px. Spec §4.2.
    /// </summary>
    /// <remarks>
    /// The dialog's own MinWidth/MaxWidth properties are the wrong lever twice over. They size the
    /// full-window dialog *layer*, not the card - and because that layer is Stretch-aligned, a layer
    /// narrower than the window gets centred inside it, so the card ends up centred within the layer
    /// rather than the window (a MaxWidth of 900 on a 2556px window put the card at x=176). Meanwhile
    /// the card's real constraint is the ContentDialogMinWidth/ContentDialogMaxWidth theme resources
    /// read by the template, which those properties never touch - leaving wide content clipped at 548.
    /// Overriding the resources on the dialog itself puts them in the template's lookup chain, which
    /// an App.xaml-level override does not reach.
    /// </remarks>
    /// <param name="maxWidth">
    /// Ceiling for the card. Only the ceiling is raised, never a floor: each of these dialogs hosts a
    /// fixed-width control, so the card sizes itself to that content and stays centred with no slack.
    /// </param>
    private static void ApplyDialogWidth(ContentDialog dialog, double maxWidth)
    {
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
    }

    // Implements spec §4.9: Library Stats - Displays aggregate statistics ContentDialog panel
    /// <summary>
    /// Shows the read-only properties dialog for the single selected video. Spec §4.2.
    /// </summary>
    /// <remarks>
    /// Bitrate, frame rate, container and embedded capture date are not indexed, so the control
    /// reads them live from the file while the dialog is open. Nothing here writes.
    /// </remarks>
    private async void ViewInfoMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var selected = (ViewModel.IsGridView ? MainGridView.SelectedItems : MainListView.SelectedItems)
            .OfType<VideoDisplayModel>()
            .ToList();

        if (selected.Count != 1) return;

        var infoControl = new VideoSorter.App.Controls.VideoInfoControl();
        infoControl.Populate(selected[0], ViewModel.ExtendedMediaProbe);

        var dialog = new ContentDialog
        {
            Title = "Video info",
            Content = infoControl,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };

        // 760pt of content plus the dialog's own 24pt side padding.
        ApplyDialogWidth(dialog, 1000);

        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            // The metadata read outlives the dialog otherwise, holding a file handle open against a
            // video the user may be about to move or delete. Spec §6.
            infoControl.CancelProbe();
        }
    }

    private async void ShowLibraryStats_Click(object sender, RoutedEventArgs e)
    {
        var stats = await ViewModel.GetLibraryStatsAsync();
        var statsControl = new VideoSorter.App.Controls.LibraryStatsControl();
        statsControl.Populate(stats);

        var dialog = new ContentDialog
        {
            Title = "Library Statistics",
            Content = statsControl,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };

        // 520pt of content plus padding - just over the stock 548pt ceiling, so it clipped too.
        ApplyDialogWidth(dialog, 800);

        await dialog.ShowAsync();
    }

    // Implements spec §4.11: Settings Panel - Displays settings ContentDialog panel
    private async void ShowSettingsDialog_Click(object sender, RoutedEventArgs e)
    {
        var settingsControl = new VideoSorter.App.Controls.SettingsControl();
        settingsControl.InitializeSettings(ViewModel);

        var dialog = new ContentDialog
        {
            Title = "Settings",
            Content = settingsControl,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };

        // 820pt of content plus padding.
        ApplyDialogWidth(dialog, 1100);

        // The settings panel's own ScrollViewer caps its viewport at 620pt; with the title and button
        // rows on top of that the card needs more than the stock 756pt ceiling to honour it.
        dialog.Resources["ContentDialogMaxHeight"] = 860d;

        await dialog.ShowAsync();
    }
}

