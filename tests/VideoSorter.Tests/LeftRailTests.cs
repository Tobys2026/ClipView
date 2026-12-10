using System.Data;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Models;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests
{

// Implements spec §4.2: Browsing - Left Rail Persistence and Filesystem Enumeration Tests
public class LeftRailTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly PinnedFolderRepository _pinnedFolderRepository;

    public LeftRailTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_leftrail_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();
        _pinnedFolderRepository = new PinnedFolderRepository(_connectionFactory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    [Fact]
    // Implements spec §4.2: Browsing - Tests pinned target folder persistence across restarts
    public void PinnedFolders_PersistInSqliteAcrossRestarts()
    {
        var tempFolder1 = Path.Combine(Path.GetTempPath(), $"vs_leftrail_test_1_{Guid.NewGuid()}");
        var tempFolder2 = Path.Combine(Path.GetTempPath(), $"vs_leftrail_test_2_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempFolder1);
        Directory.CreateDirectory(tempFolder2);

        try
        {
            // Add pinned target folders
            var p1 = new PinnedFolder
            {
                Path = tempFolder1,
                DisplayName = "Folder 1",
                SortOrder = 0,
                AddedDate = DateTime.UtcNow.ToString("o")
            };
            var p2 = new PinnedFolder
            {
                Path = tempFolder2,
                DisplayName = "Folder 2",
                SortOrder = 1,
                AddedDate = DateTime.UtcNow.ToString("o")
            };

            var id1 = _pinnedFolderRepository.Add(p1);
            var id2 = _pinnedFolderRepository.Add(p2);
            Assert.True(id1 > 0);
            Assert.True(id2 > 0);

            // Re-instantiate repository (simulating app restart)
            var newRepoInstance = new PinnedFolderRepository(_connectionFactory);
            var retrieved = newRepoInstance.GetAll().ToList();

            Assert.Equal(2, retrieved.Count);
            Assert.Equal(tempFolder1, retrieved[0].Path);
            Assert.Equal(tempFolder2, retrieved[1].Path);

            // Re-order pinned folders
            retrieved[0].SortOrder = 1;
            retrieved[1].SortOrder = 0;
            newRepoInstance.UpdateOrder(retrieved);

            var reordered = newRepoInstance.GetAll().ToList();
            Assert.Equal(tempFolder2, reordered[0].Path);
            Assert.Equal(tempFolder1, reordered[1].Path);

            // Delete pinned folder
            Assert.True(newRepoInstance.Delete(id1));
            var finalPersisted = newRepoInstance.GetAll().ToList();
            Assert.Single(finalPersisted);
            Assert.Equal(tempFolder2, finalPersisted[0].Path);
        }
        finally
        {
            if (Directory.Exists(tempFolder1)) Directory.Delete(tempFolder1, true);
            if (Directory.Exists(tempFolder2)) Directory.Delete(tempFolder2, true);
        }
    }

    [Fact]
    // Implements spec §4.2: Browsing - Tests filesystem directory enumeration for non-blocking tree browsing
    public async Task FilesystemTree_EnumeratesDirectoriesNonBlocking()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"vs_tree_test_{Guid.NewGuid()}");
        var subDir1 = Path.Combine(rootDir, "Sub1");
        var subDir2 = Path.Combine(rootDir, "Sub2");

        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(subDir1);
        Directory.CreateDirectory(subDir2);

        try
        {
            var subDirs = await Task.Run(() =>
            {
                var dirInfo = new DirectoryInfo(rootDir);
                return dirInfo.GetDirectories()
                    .Where(d => (d.Attributes & FileAttributes.Hidden) == 0 && (d.Attributes & FileAttributes.System) == 0)
                    .Select(d => d.Name)
                    .OrderBy(n => n)
                    .ToList();
            });

            Assert.Equal(2, subDirs.Count);
            Assert.Equal("Sub1", subDirs[0]);
            Assert.Equal("Sub2", subDirs[1]);
        }
        finally
        {
            if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
        }
    }

    [Fact]
    public void DuplicateItemViewModel_FormatBytes_AtAndAbove1024TB_DoesNotThrow()
    {
        long bytes1024TB = 1024L * 1024L * 1024L * 1024L * 1024L;
        string formatted1024TB = VideoSorter.App.ViewModels.DuplicateItemViewModel.FormatBytes(bytes1024TB);
        Assert.Equal("1024 TB", formatted1024TB);

        long bytes2048TB = 2048L * 1024L * 1024L * 1024L * 1024L;
        string formatted2048TB = VideoSorter.App.ViewModels.DuplicateItemViewModel.FormatBytes(bytes2048TB);
        Assert.Equal("2048 TB", formatted2048TB);

        string formattedMax = VideoSorter.App.ViewModels.DuplicateItemViewModel.FormatBytes(long.MaxValue);
        Assert.EndsWith("TB", formattedMax);
    }

    [Fact]
    public async Task FileSystemTreeNodeViewModel_EnsureChildrenLoadedAsync_UIAndBackgroundThread()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"vs_tree_test_async_{Guid.NewGuid()}");
        var sub1 = Path.Combine(rootDir, "SubA");
        var sub2 = Path.Combine(rootDir, "SubB");
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(sub1);
        Directory.CreateDirectory(sub2);

        try
        {
            var nodeUI = new VideoSorter.App.ViewModels.FileSystemTreeNodeViewModel(rootDir, "RootUI");
            await nodeUI.EnsureChildrenLoadedAsync();

            Assert.Equal(2, nodeUI.Children.Count);
            Assert.Contains(nodeUI.Children, c => c.Name == "SubA");
            Assert.Contains(nodeUI.Children, c => c.Name == "SubB");

            var rootDirBg = Path.Combine(Path.GetTempPath(), $"vs_tree_test_bg_{Guid.NewGuid()}");
            Directory.CreateDirectory(rootDirBg);
            Directory.CreateDirectory(Path.Combine(rootDirBg, "ChildBG"));

            try
            {
                var nodeBg = new VideoSorter.App.ViewModels.FileSystemTreeNodeViewModel(rootDirBg, "RootBG");
                await Task.Run(async () =>
                {
                    await nodeBg.EnsureChildrenLoadedAsync();
                });

                Assert.Single(nodeBg.Children);
                Assert.Equal("ChildBG", nodeBg.Children[0].Name);
            }
            finally
            {
                if (Directory.Exists(rootDirBg)) Directory.Delete(rootDirBg, true);
            }
        }
        finally
        {
            if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
        }
    }

    [Fact]
    public async Task LeftRailViewModel_PopulatesTreeWithSourceFolders()
    {
        var tempSourceFolder = Path.Combine(Path.GetTempPath(), $"vs_leftrail_source_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempSourceFolder);

        try
        {
            var sourceRepo = new SourceFolderRepository(_connectionFactory);
            sourceRepo.Add(new SourceFolder { Path = tempSourceFolder, AddedDate = DateTime.UtcNow.ToString("o") });

            var vm = new VideoSorter.App.ViewModels.LeftRailViewModel(_pinnedFolderRepository, sourceRepo, deferInitialLoad: true);
            await vm.InitializeTreeAsync();

            Assert.Single(vm.RootTreeNodes);
            Assert.Equal(tempSourceFolder, vm.RootTreeNodes[0].Path);
        }
        finally
        {
            if (Directory.Exists(tempSourceFolder)) Directory.Delete(tempSourceFolder, true);
        }
    }

    [Fact]
    public async Task LeftRailViewModel_TabSwitching_And_AddActiveFolder()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), $"vs_leftrail_tab_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempFolder);

        try
        {
            var sourceRepo = new SourceFolderRepository(_connectionFactory);
            var vm = new VideoSorter.App.ViewModels.LeftRailViewModel(_pinnedFolderRepository, sourceRepo, deferInitialLoad: true);

            Assert.Equal(0, vm.SelectedTabIndex); // Default to Sources tab

            // Add Active Folder on Sources tab (0) -> should add to sourceRepo
            await vm.AddActiveFolderAsync(tempFolder);
            Assert.Single(vm.RootTreeNodes);

            // Switch to Destinations tab (1)
            vm.SelectedTabIndex = 1;
            Assert.Equal(1, vm.SelectedTabIndex);

            // Add Active Folder on Destinations tab (1) -> should add to PinnedFolders
            await vm.AddActiveFolderAsync(tempFolder);
            Assert.Single(vm.PinnedFolders);
        }
        finally
        {
            if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true);
        }
    }

    [Fact]
    public async Task LeftRailViewModel_RemoveSourceFolder_And_ReorderSourceFolders()
    {
        var folder1 = Path.Combine(Path.GetTempPath(), $"vs_leftrail_src_reorder1_{Guid.NewGuid()}");
        var folder2 = Path.Combine(Path.GetTempPath(), $"vs_leftrail_src_reorder2_{Guid.NewGuid()}");
        Directory.CreateDirectory(folder1);
        Directory.CreateDirectory(folder2);

        try
        {
            var sourceRepo = new SourceFolderRepository(_connectionFactory);
            sourceRepo.Add(new SourceFolder { Path = folder1, AddedDate = DateTime.UtcNow.ToString("o") });
            sourceRepo.Add(new SourceFolder { Path = folder2, AddedDate = DateTime.UtcNow.ToString("o") });

            var vm = new VideoSorter.App.ViewModels.LeftRailViewModel(_pinnedFolderRepository, sourceRepo, deferInitialLoad: true);
            await vm.InitializeTreeAsync();

            Assert.Equal(2, vm.RootTreeNodes.Count);
            Assert.Equal(folder1, vm.RootTreeNodes[0].Path);
            Assert.Equal(folder2, vm.RootTreeNodes[1].Path);

            // Test MoveSourceFolderDown
            vm.MoveSourceFolderDown(vm.RootTreeNodes[0]);
            Assert.Equal(folder2, vm.RootTreeNodes[0].Path);
            Assert.Equal(folder1, vm.RootTreeNodes[1].Path);

            // Test MoveSourceFolderUp
            vm.MoveSourceFolderUp(vm.RootTreeNodes[1]);
            Assert.Equal(folder1, vm.RootTreeNodes[0].Path);

            // Test RemoveSourceFolder
            await vm.RemoveSourceFolderAsync(vm.RootTreeNodes[0]);
            Assert.Single(vm.RootTreeNodes);
            Assert.Equal(folder2, vm.RootTreeNodes[0].Path);
        }
        finally
        {
            if (Directory.Exists(folder1)) Directory.Delete(folder1, true);
            if (Directory.Exists(folder2)) Directory.Delete(folder2, true);
        }
    }
}
}

namespace VideoSorter.App.ViewModels
{
    public static class AppDispatcher
    {
        public static void Enqueue(Action action)
        {
            action();
        }
    }
}
