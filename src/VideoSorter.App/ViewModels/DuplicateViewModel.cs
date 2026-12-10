using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;

namespace VideoSorter.App.ViewModels;

// Implements spec §4.8: Duplicate Detection - ViewModel for Duplicate Item in a Group
public partial class DuplicateItemViewModel : ObservableObject
{
    public Video Video { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public DuplicateItemViewModel(Video video, bool isSelected = false)
    {
        Video = video ?? throw new ArgumentNullException(nameof(video));
        IsSelected = isSelected;
    }

    public long Id => Video.Id;
    public string Path => Video.Path;
    public string Filename => Video.Filename;
    public string DirectoryName => System.IO.Path.GetDirectoryName(Video.Path) ?? string.Empty;
    public long SizeBytes => Video.SizeBytes;
    public string SizeFormatted => FormatBytes(Video.SizeBytes);
    public string DateModified => Video.DateModified;

    public static string FormatBytes(long bytes)
    {
        string[] suffix = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        double dblSByte = bytes;

        while (dblSByte >= 1024 && i < suffix.Length - 1)
        {
            dblSByte /= 1024;
            i++;
        }

        return $"{dblSByte:0.##} {suffix[i]}";
    }
}

// Implements spec §4.8: Duplicate Detection - ViewModel for Duplicate Group
public partial class DuplicateGroupViewModel : ObservableObject
{
    public string FullHash { get; }
    public long SizeBytes { get; }
    public ObservableCollection<DuplicateItemViewModel> Items { get; } = new();

    public DuplicateGroupViewModel(DuplicateGroup group)
    {
        FullHash = group.FullHash;
        SizeBytes = group.SizeBytes;

        // Auto-select copies (index >= 1), leaving index 0 as original
        for (int i = 0; i < group.Videos.Count; i++)
        {
            bool isDuplicate = i > 0;
            Items.Add(new DuplicateItemViewModel(group.Videos[i], isSelected: isDuplicate));
        }
    }

    public int TotalCount => Items.Count;
    public int DuplicateCount => Items.Count > 1 ? Items.Count - 1 : 0;
    public string SizeFormatted => FormatBytes(SizeBytes);
    public string ReclaimableSpaceFormatted => FormatBytes(DuplicateCount * SizeBytes);

    public IEnumerable<DuplicateItemViewModel> SelectedItems => Items.Where(x => x.IsSelected);

    private static string FormatBytes(long bytes)
    {
        string[] suffix = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        double dblSByte = bytes;
        while (dblSByte >= 1024 && i < suffix.Length - 1)
        {
            dblSByte /= 1024;
            i++;
        }
        return $"{dblSByte:0.##} {suffix[i]}";
    }
}

// Implements spec §4.8: Duplicate Detection - ViewModel for Duplicate Detection Mode
public partial class DuplicateViewModel : ObservableObject
{
    private readonly IVideoRepository _videoRepository;
    private readonly StagedDuplicateDetector _detector;
    private readonly Func<IEnumerable<(string Path, long? VideoId)>, Task> _deleteHandler;
    private readonly Func<IEnumerable<(string SourcePath, long? VideoId)>, Task> _moveHandler;
    private CancellationTokenSource? _scanCts;

    [ObservableProperty]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    public partial int CurrentStage { get; set; }

    [ObservableProperty]
    public partial int TotalFiles { get; set; }

    [ObservableProperty]
    public partial int ProcessedFiles { get; set; }

    [ObservableProperty]
    public partial int Stage1Count { get; set; }

    [ObservableProperty]
    public partial int Stage2Count { get; set; }

    [ObservableProperty]
    public partial int Stage3Count { get; set; }

    [ObservableProperty]
    public partial int GroupCount { get; set; }

    [ObservableProperty]
    public partial int DuplicateFileCount { get; set; }

    [ObservableProperty]
    public partial long ReclaimableBytes { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Ready to scan for duplicate video files.";

    public ObservableCollection<DuplicateGroupViewModel> DuplicateGroups { get; } = new();

    public DuplicateViewModel(
        IVideoRepository videoRepository,
        Func<IEnumerable<(string Path, long? VideoId)>, Task> deleteHandler,
        Func<IEnumerable<(string SourcePath, long? VideoId)>, Task> moveHandler)
    {
        _videoRepository = videoRepository ?? throw new ArgumentNullException(nameof(videoRepository));
        _detector = new StagedDuplicateDetector();
        _deleteHandler = deleteHandler ?? throw new ArgumentNullException(nameof(deleteHandler));
        _moveHandler = moveHandler ?? throw new ArgumentNullException(nameof(moveHandler));
    }

    public string ReclaimableSpaceFormatted => FormatBytes(ReclaimableBytes);

    public int SelectedCount => DuplicateGroups.Sum(g => g.Items.Count(i => i.IsSelected));

    [RelayCommand]
    public async Task StartScanAsync()
    {
        if (IsScanning) return;

        IsScanning = true;
        DuplicateGroups.Clear();
        Stage1Count = 0;
        Stage2Count = 0;
        Stage3Count = 0;
        GroupCount = 0;
        DuplicateFileCount = 0;
        ReclaimableBytes = 0;

        _scanCts = new CancellationTokenSource();

        var progress = new Progress<DuplicateScanProgress>(p =>
        {
            CurrentStage = p.CurrentStage;
            TotalFiles = p.TotalFiles;
            ProcessedFiles = p.ProcessedFiles;
            Stage1Count = p.Stage1SizeCandidates;
            Stage2Count = p.Stage2PartialHashCandidates;
            Stage3Count = p.Stage3FullHashCandidates;
            GroupCount = p.DuplicateGroupsFound;
            DuplicateFileCount = p.TotalDuplicateFilesCount;
            ReclaimableBytes = p.TotalReclaimableBytes;
            StatusText = p.StatusText;
            OnPropertyChanged(nameof(ReclaimableSpaceFormatted));
        });

        try
        {
            var result = await _detector.ScanForDuplicatesAsync(_videoRepository, progress, _scanCts.Token);

            DuplicateGroups.Clear();
            foreach (var g in result.DuplicateGroups)
            {
                var groupVm = new DuplicateGroupViewModel(g);
                foreach (var item in groupVm.Items)
                {
                    item.PropertyChanged += (s, e) => OnPropertyChanged(nameof(SelectedCount));
                }
                DuplicateGroups.Add(groupVm);
            }

            Stage1Count = result.Stage1SizeCandidates;
            Stage2Count = result.Stage2PartialHashCandidates;
            Stage3Count = result.Stage3FullHashCandidates;
            GroupCount = result.DuplicateGroups.Count;
            DuplicateFileCount = result.TotalDuplicateFilesCount;
            ReclaimableBytes = result.TotalReclaimableBytes;
            StatusText = $"Scan Complete: Found {GroupCount} duplicate group(s), {DuplicateFileCount} duplicate file(s). ({Stage3Count} files reached Stage 3 full hash).";

            OnPropertyChanged(nameof(ReclaimableSpaceFormatted));
            OnPropertyChanged(nameof(SelectedCount));
        }
        catch (OperationCanceledException)
        {
            StatusText = "Duplicate scan was cancelled.";
        }
        catch (Exception ex)
        {
            StatusText = $"Error during scan: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    public void CancelScan()
    {
        _scanCts?.Cancel();
    }

    [RelayCommand]
    public void SelectDuplicatesExceptFirst()
    {
        foreach (var group in DuplicateGroups)
        {
            for (int i = 0; i < group.Items.Count; i++)
            {
                group.Items[i].IsSelected = (i > 0);
            }
        }
        OnPropertyChanged(nameof(SelectedCount));
    }

    [RelayCommand]
    public void SelectAll()
    {
        foreach (var group in DuplicateGroups)
        {
            foreach (var item in group.Items)
            {
                item.IsSelected = true;
            }
        }
        OnPropertyChanged(nameof(SelectedCount));
    }

    [RelayCommand]
    public void ClearSelection()
    {
        foreach (var group in DuplicateGroups)
        {
            foreach (var item in group.Items)
            {
                item.IsSelected = false;
            }
        }
        OnPropertyChanged(nameof(SelectedCount));
    }

    [RelayCommand]
    public async Task DeleteSelectedAsync()
    {
        var selected = DuplicateGroups
            .SelectMany(g => g.Items)
            .Where(i => i.IsSelected)
            .Select(i => (i.Path, (long?)i.Id))
            .ToList();

        if (selected.Count == 0) return;

        await _deleteHandler(selected);
        await RefreshGroupsAfterActionAsync();
    }

    [RelayCommand]
    public async Task MoveSelectedAsync()
    {
        var selected = DuplicateGroups
            .SelectMany(g => g.Items)
            .Where(i => i.IsSelected)
            .Select(i => (i.Path, (long?)i.Id))
            .ToList();

        if (selected.Count == 0) return;

        await _moveHandler(selected);
        await RefreshGroupsAfterActionAsync();
    }

    private async Task RefreshGroupsAfterActionAsync()
    {
        // Re-evaluate existing groups and remove missing files
        for (int i = DuplicateGroups.Count - 1; i >= 0; i--)
        {
            var group = DuplicateGroups[i];
            for (int j = group.Items.Count - 1; j >= 0; j--)
            {
                if (!File.Exists(group.Items[j].Path))
                {
                    group.Items.RemoveAt(j);
                }
            }

            if (group.Items.Count <= 1)
            {
                DuplicateGroups.RemoveAt(i);
            }
        }

        GroupCount = DuplicateGroups.Count;
        DuplicateFileCount = DuplicateGroups.Sum(g => g.DuplicateCount);
        ReclaimableBytes = DuplicateGroups.Sum(g => (long)g.DuplicateCount * g.SizeBytes);

        OnPropertyChanged(nameof(ReclaimableSpaceFormatted));
        OnPropertyChanged(nameof(SelectedCount));
    }

    private static string FormatBytes(long bytes)
    {
        string[] suffix = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        double dblSByte = bytes;
        while (dblSByte >= 1024 && i < suffix.Length - 1)
        {
            dblSByte /= 1024;
            i++;
        }
        return $"{dblSByte:0.##} {suffix[i]}";
    }
}
