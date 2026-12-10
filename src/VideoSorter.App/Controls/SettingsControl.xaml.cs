using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VideoSorter.App.ViewModels;
using VideoSorter.Core.Models;

namespace VideoSorter.App.Controls;

// Implements spec §4.11: Settings Panel UserControl - Manages file operations, cache budget, deletion policy, and preset tag palette
public sealed partial class SettingsControl : UserControl
{
    private MainViewModel? _viewModel;
    private bool _isInitializing = true;

    public SettingsControl()
    {
        this.InitializeComponent();
    }

    // Implements spec §4.11: Initializes settings control with active MainViewModel
    public void InitializeSettings(MainViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        PopulateSettings();
    }

    // Implements spec §4.11: Loads active configuration setting values and tag list
    public void PopulateSettings()
    {
        var vm = _viewModel;
        if (vm == null) return;
        _isInitializing = true;

        try
        {
            // 1. File Operations
            string op = vm.DefaultFileOperation;
            if (string.Equals(op, "copy", StringComparison.OrdinalIgnoreCase))
            {
                CopyRadioButton.IsChecked = true;
            }
            else
            {
                MoveRadioButton.IsChecked = true;
            }

            // 2. Duration Filters
            var enabledDurations = vm.AvailableDurations.Select(d => d.ToString()).ToList();
            foreach (var child in DurationFilterGrid.Children)
            {
                if (child is CheckBox cb && cb.Tag is string tag)
                {
                    cb.IsChecked = enabledDurations.Contains(tag);
                }
            }

            // 3. Cache Limit & Usage
            int cacheGb = vm.CacheLimitGb;
            foreach (var item in CacheLimitComboBox.Items.OfType<ComboBoxItem>())
            {
                if (int.TryParse(item.Tag?.ToString(), out var g) && g == cacheGb)
                {
                    CacheLimitComboBox.SelectedItem = item;
                    break;
                }
            }
            if (CacheLimitComboBox.SelectedItem == null && CacheLimitComboBox.Items.Count > 2)
            {
                CacheLimitComboBox.SelectedIndex = 2; // Default 5 GB
            }

            UpdateCacheUsageDisplay();

            // 3. Deletion Policy
            bool isPermanent = vm.IsPermanentDelete;
            if (isPermanent)
            {
                PermanentDeleteRadioButton.IsChecked = true;
            }
            else
            {
                RecycleBinRadioButton.IsChecked = true;
            }

            // 4. Tags
            RefreshTagsList();

            // 5. GPU Hardware Acceleration
            bool isGpuEnabled = vm.EnableGpuAcceleration;
            GpuAccelerationToggle.IsOn = isGpuEnabled;
            GpuDecodingModeComboBox.IsEnabled = isGpuEnabled;

            string mode = vm.GpuDecodingMode;
            foreach (var item in GpuDecodingModeComboBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
                {
                    GpuDecodingModeComboBox.SelectedItem = item;
                    break;
                }
            }
            if (GpuDecodingModeComboBox.SelectedItem == null && GpuDecodingModeComboBox.Items.Count > 0)
            {
                GpuDecodingModeComboBox.SelectedIndex = 0;
            }
        }
        finally
        {
            _isInitializing = false;
        }
    }

    // Implements spec §4.11: Updates current cache usage text display
    private void UpdateCacheUsageDisplay()
    {
        if (_viewModel != null)
        {
            CacheUsageText.Text = _viewModel.GetCacheUsageFormatted();
        }
    }

    // Implements spec §4.11: Refreshes tags items control
    private void RefreshTagsList()
    {
        if (_viewModel != null)
        {
            TagsItemsControl.ItemsSource = _viewModel.GetAllTags();
        }
    }

    // Implements spec §4.11: Handles file operation radio button change
    private void OperationRadioButton_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _viewModel == null) return;
        _viewModel.DefaultFileOperation = CopyRadioButton.IsChecked == true ? "copy" : "move";
    }

    // Implements spec §4.11: Handles deletion policy radio button change
    private void DeletionRadioButton_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _viewModel == null) return;
        _viewModel.IsPermanentDelete = PermanentDeleteRadioButton.IsChecked == true;
    }

    private void GpuAccelerationToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _viewModel == null) return;
        bool isEnabled = GpuAccelerationToggle.IsOn;
        _viewModel.EnableGpuAcceleration = isEnabled;
        GpuDecodingModeComboBox.IsEnabled = isEnabled;
    }

    private void DurationCheckbox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _viewModel == null) return;
        
        var selectedTags = DurationFilterGrid.Children
            .OfType<CheckBox>()
            .Where(cb => cb.IsChecked == true)
            .Select(cb => cb.Tag?.ToString())
            .Where(t => !string.IsNullOrEmpty(t))
            .ToList();
            
        string joined = string.Join(",", selectedTags);
        _viewModel.SaveDurationFilters(joined);
    }

    // Handles GPU decoder API mode selection change
    private void GpuDecodingModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _viewModel == null) return;
        if (GpuDecodingModeComboBox.SelectedItem is ComboBoxItem item && item.Tag?.ToString() is string mode)
        {
            _viewModel.GpuDecodingMode = mode;
        }
    }

    // Implements spec §4.11: Handles cache limit selection change — lowering limit triggers immediate eviction
    private void CacheLimitComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _viewModel == null) return;

        if (CacheLimitComboBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out var newLimitGb))
        {
            _viewModel.CacheLimitGb = newLimitGb;
            UpdateCacheUsageDisplay();
        }
    }

    // Implements spec §4.11: Handles manual cache clear button click
    private void ClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        _viewModel.ClearCache();
        UpdateCacheUsageDisplay();
    }

    // Implements spec §4.11 & §4.7: Builds the colour picker shared by the add and edit tag forms
    private static ComboBox CreateColorBox(string? initialValue)
    {
        var colorBox = new ComboBox
        {
            ItemsSource = new[] { "Red", "Orange", "Yellow", "Green", "Blue", "Purple", "Gray", "#E74C3C", "#3498DB", "#2ECC71" },
            IsEditable = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        if (string.IsNullOrWhiteSpace(initialValue))
        {
            colorBox.SelectedIndex = 0;
        }
        else
        {
            colorBox.Text = initialValue;
        }

        return colorBox;
    }

    // Implements spec §4.11 & §4.7: Builds a small confirm/cancel form shown as a Flyout.
    // These prompts are Flyouts rather than ContentDialogs on purpose. SettingsControl is itself
    // hosted inside the Settings ContentDialog, and WinUI allows only one ContentDialog open per
    // XamlRoot: a second ShowAsync throws COMException "Only a single ContentDialog can be open at
    // any time", which from an async void Click handler terminated the process instead of surfacing.
    private static Flyout BuildFormFlyout(string title, UIElement form, string confirmText, Action onConfirm)
    {
        var confirmButton = new Button { Content = confirmText, MinWidth = 80 };
        var cancelButton = new Button { Content = "Cancel", MinWidth = 80 };

        var panel = new StackPanel
        {
            Spacing = 10,
            MinWidth = 260,
            Children =
            {
                new TextBlock
                {
                    Text = title,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                },
                form,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancelButton, confirmButton }
                }
            }
        };

        var flyout = new Flyout { Content = panel };

        confirmButton.Click += (_, _) =>
        {
            flyout.Hide();
            onConfirm();
        };
        cancelButton.Click += (_, _) => flyout.Hide();

        return flyout;
    }

    // Implements spec §4.11 & §4.7: Adds new tag to palette
    private void AddTagButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || sender is not FrameworkElement anchor) return;

        var nameBox = new TextBox { PlaceholderText = "Tag Name (e.g. Action, Travel)" };
        var colorBox = CreateColorBox(null);

        var form = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Tag Name:" },
                nameBox,
                new TextBlock { Text = "Color (Preset Name or Hex Code):" },
                colorBox
            }
        };

        var flyout = BuildFormFlyout("Add New Tag", form, "Save", () =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text)) return;

            string colorVal = colorBox.SelectedItem?.ToString() ?? colorBox.Text;
            if (string.IsNullOrWhiteSpace(colorVal)) colorVal = "Blue";

            _viewModel.SaveTag(new Tag
            {
                Name = nameBox.Text.Trim(),
                Color = colorVal.Trim(),
                IsPreset = true
            });
            RefreshTagsList();
        });

        flyout.ShowAt(anchor);
        nameBox.Focus(FocusState.Programmatic);
    }

    // Implements spec §4.11 & §4.7: Edits existing tag color/name
    private void EditTagButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || sender is not FrameworkElement anchor) return;
        if ((sender as Button)?.Tag is not Tag tag) return;

        var nameBox = new TextBox { Text = tag.Name };
        var colorBox = CreateColorBox(tag.Color);

        var form = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Tag Name:" },
                nameBox,
                new TextBlock { Text = "Color (Preset Name or Hex Code):" },
                colorBox
            }
        };

        var flyout = BuildFormFlyout("Edit Tag", form, "Save", () =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text)) return;

            tag.Name = nameBox.Text.Trim();
            tag.Color = colorBox.Text.Trim();
            _viewModel.SaveTag(tag);
            RefreshTagsList();
        });

        flyout.ShowAt(anchor);
        nameBox.Focus(FocusState.Programmatic);
    }

    // Implements spec §4.11 & §4.7: Deletes tag from palette
    private void DeleteTagButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || sender is not FrameworkElement anchor) return;
        if ((sender as Button)?.Tag is not Tag tag) return;

        var form = new TextBlock
        {
            Text = $"Are you sure you want to delete the tag '{tag.Name}'?",
            TextWrapping = TextWrapping.Wrap
        };

        var flyout = BuildFormFlyout("Delete Tag", form, "Delete", () =>
        {
            _viewModel.DeleteTag(tag.Id);
            RefreshTagsList();
        });

        flyout.ShowAt(anchor);
    }

    // Implements spec §4.11 & §4.13: Opens rolling log folder in Windows File Explorer
    private async void OpenLogFolderButton_Click(object sender, RoutedEventArgs e)
    {
        string logFolder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoSorter", "logs");
        if (!System.IO.Directory.Exists(logFolder))
        {
            System.IO.Directory.CreateDirectory(logFolder);
        }

        try
        {
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(logFolder);
            await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = logFolder,
                UseShellExecute = true
            });
        }
    }
}
