using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CoreSpectre.Services;
using CoreSpectre.Views;

namespace CoreSpectre.Tests;

[Collection("Settings files")]
public class DiskSearchInteractionTests
{
    [Fact]
    public async Task FindBeforeFirstScan_FiltersRealFiles_AndRevealsSelectedMatchInTree()
    {
        string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"search-{Guid.NewGuid():N}")).FullName;
        try
        {
            foreach (string name in new[] { "Весна", "Осень" })
            {
                var directory = Directory.CreateDirectory(Path.Combine(root, name));
                File.WriteAllText(Path.Combine(directory.FullName, "Отчёт.ZIP"), name);
            }
            File.WriteAllText(Path.Combine(root, "other.txt"), "other");

            await OnStaAsync(async () =>
            {
                string language = LocalizationService.CurrentLanguage;
                LocalizationService.CurrentLanguage = "RU";
                int scans = 0;
                var view = new DiskAnalysisView((path, english, progress, ct) =>
                {
                    scans++;
                    return Task.Run(() =>
                    {
                        var entries = new List<DiskScanEntry>();
                        var summary = DiskAnalysisService.Scan(path, entries.Add, progress.Report, ct);
                        return new DiskScanRunResult(false, new DiskScanIndex(summary, entries), null);
                    }, ct);
                });
                string? status = null;
                view.OnStatusChanged += message => status = message;
                try
                {
                    view.SelectFolder(root);
                    Assert.True(view.SearchBox.IsEnabled);
                    view.SearchBox.Text = "*.zip";
                    Assert.True(view.FindButton.IsEnabled);
                    Assert.Equal(0, scans);
                    view.FindButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    await UntilAsync(() => !view.IsScanning && status == "Найдено: 2", view);

                    view.LargestButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Empty(view.SearchBox.Text);
                    view.SearchBox.Text = "Осень"; // A folder must be searchable even when the previous view listed only files.
                    await UntilAsync(() => view.ResultsGrid.Items.Count == 1 && status == "Найдено: 1", view);
                    view.SearchBox.Text = Path.Combine(root, "Осень") + Path.DirectorySeparatorChar; // Trailing slash must still match the folder itself.
                    await UntilAsync(() => view.ResultsGrid.Items.Count == 1 && status == "Найдено: 1", view);
                    view.SearchBox.Text = "совсем другое имя";
                    await UntilAsync(() => view.ResultsGrid.Items.Count == 0 && status == "Ничего не найдено.", view);
                    view.SearchBox.Text = @"Весна\Отчёт";
                    await UntilAsync(() => view.ResultsGrid.Items.Count == 1 && status == "Найдено: 1", view);
                    var size = new Size(820, 430);
                    view.Measure(size);
                    view.Arrange(new Rect(size));
                    view.UpdateLayout();
                    var selected = view.ResultsGrid.SelectedItem;
                    Assert.NotNull(selected);
                    Assert.Equal(Path.Combine(root, "Весна"), Assert.IsType<TextBlock>(view.LocationColumn.GetCellContent(selected)).Text);
                    Assert.True(view.RevealButton.IsEnabled);
                    view.RevealButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    await UntilAsync(() => view.SearchBox.Text.Length == 0 && view.ResultsGrid.Items.Count == 5, view);
                    var selectedRow = view.ResultsGrid.SelectedItem!;
                    Assert.Equal(Path.Combine(root, "Весна", "Отчёт.ZIP"),
                        System.ComponentModel.TypeDescriptor.GetProperties(selectedRow)["Path"]!.GetValue(selectedRow));
                    Assert.Equal(1, scans);
                    Assert.Equal(root, view.ScanButton.ToolTip);
                }
                finally { view.Stop(); LocalizationService.CurrentLanguage = language; }
            });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public Task CancelledScan_ReportsToFooterAndIgnoresLateProgressAndRedraws() => OnStaAsync(async () =>
    {
        string language = LocalizationService.CurrentLanguage;
        LocalizationService.CurrentLanguage = "RU";
        IProgress<DiskScanProgress>? sink = null;
        var view = new DiskAnalysisView(async (_, _, progress, ct) =>
        {
            sink = progress;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The test scan must end by cancellation.");
        });
        var messages = new List<string>();
        view.OnStatusChanged += messages.Add;
        try
        {
            view.ApplyLanguage();
            Assert.Empty(messages);
            view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.NotNull(sink);
            sink.Report(new DiskScanProgress(1, 3));
            await UntilAsync(() => messages.Contains("Сканирование… Папок: 1, файлов: 3."), view);
            view.StopButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await UntilAsync(() => !view.IsScanning, view);
            Assert.Equal("Сканирование отменено.", messages[^1]);
            int count = messages.Count;
            sink.Report(new DiskScanProgress(2, 7));
            await Dispatcher.Yield(DispatcherPriority.Background);
            view.ApplyLanguage();
            Assert.Equal(count, messages.Count);
        }
        finally { view.Stop(); LocalizationService.CurrentLanguage = language; }
    });

    [Fact]
    public Task ProgressiveScan_ShowsLiveFoldersAndPercentBeforeCompletion() => OnStaAsync(async () =>
    {
        string language = LocalizationService.CurrentLanguage;
        LocalizationService.CurrentLanguage = "RU";
        IProgress<DiskScanProgress>? sink = null;
        var finishScan = new TaskCompletionSource();
        var view = new DiskAnalysisView(async (path, _, progress, ct) =>
        {
            sink = progress;
            await finishScan.Task.WaitAsync(ct);
            var summary = new DiskScanSummary(path, 1, DateTimeOffset.UtcNow, 0, 0);
            var index = new DiskScanIndex(summary, [
                new DiskScanEntry(0, -1, path, 2048, 4096, 1, DiskEntryFlags.Directory),
                new DiskScanEntry(1, 0, "Windows", 2048, 4096, 1, DiskEntryFlags.Directory)
            ]);
            return new DiskScanRunResult(false, index, null);
        });
        string? lastStatus = null;
        view.OnStatusChanged += s => lastStatus = s;
        try
        {
            view.ApplyLanguage();
            view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.NotNull(sink);
            sink.Report(new DiskScanProgress(
                Directories: 12,
                Files: 40,
                ScannedBytes: 500L * 1024 * 1024,
                TotalExpectedBytes: 1000L * 1024 * 1024,
                LiveEntries: [
                    new DiskLiveEntry("Windows", 400L * 1024 * 1024, 400L * 1024 * 1024, 30, true, false),
                    new DiskLiveEntry("Users", 100L * 1024 * 1024, 100L * 1024 * 1024, 10, true, true)
                ]));
            await UntilAsync(() => view.ResultsGrid.Items.Count == 2 && (lastStatus?.Contains("50%") ?? false), view);
            Assert.False(view.ExplorerButton.IsEnabled);

            finishScan.SetResult();
            await UntilAsync(() => !view.IsScanning && view.ResultsGrid.Items.Count == 2, view);
        }
        finally { view.Stop(); LocalizationService.CurrentLanguage = language; }
    });

    [Fact]
    public Task SelectedRow_AppliesRowSelectedBackgroundAndLeftAccentBorder() => OnStaAsync(async () =>
    {
        var scan = new DiskScanRunResult(false, new DiskScanIndex(
            new DiskScanSummary(@"C:\Root", 1, DateTimeOffset.UtcNow, 0, 0),
            [
                new(0, -1, @"C:\Root", 200, 200, 2, DiskEntryFlags.Directory),
                new(1, 0, "alpha.bin", 120, 120, 1, DiskEntryFlags.None),
                new(2, 0, "beta.bin", 80, 80, 1, DiskEntryFlags.None)
            ]), null);

        var view = new DiskAnalysisView((_, _, _, _) => Task.FromResult(scan));
        try
        {
            view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await UntilAsync(() => !view.IsScanning && view.ResultsGrid.Items.Count == 3, view);

            var size = new Size(820, 430);
            view.Measure(size);
            view.Arrange(new Rect(size));
            view.UpdateLayout();

            view.ResultsGrid.SelectedIndex = 0;
            view.ResultsGrid.UpdateLayout();

            var row = Assert.IsType<DataGridRow>(view.ResultsGrid.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Same(Application.Current!.FindResource("BrushBgRowSelected"), row.Background);
            Assert.Same(Application.Current.FindResource("BrushTextPrimary"), row.BorderBrush);
            Assert.True(row.BorderThickness.Left > 0);
        }
        finally { view.Stop(); }
    });

    [Fact]
    public Task MultiSelection_And_ContextMenu_WorkForSingleAndMultipleItems_AndDeletesWithoutDoubleSubtraction() => OnStaAsync(async () =>
    {
        string language = LocalizationService.CurrentLanguage;
        LocalizationService.CurrentLanguage = "RU";
        var recycled = new List<string>();
        var scan = new DiskScanRunResult(false, new DiskScanIndex(
            new DiskScanSummary(@"C:\Root", 1, DateTimeOffset.UtcNow, 0, 0),
            [
                new(0, -1, @"C:\Root", 300, 300, 3, DiskEntryFlags.Directory),
                new(1, 0, "alpha.bin", 100, 100, 1, DiskEntryFlags.None),
                new(2, 0, "beta.bin", 120, 120, 1, DiskEntryFlags.None),
                new(3, 0, "gamma.bin", 80, 80, 1, DiskEntryFlags.None)
            ]), null);

        var view = new DiskAnalysisView((_, _, _, _) => Task.FromResult(scan), (path, _) =>
        {
            recycled.Add(path);
            return true;
        });
        string? lastStatus = null;
        int diskChanged = 0;
        view.OnStatusChanged += s => lastStatus = s;
        view.OnDiskChanged += () => diskChanged++;
        view.ShowConfirmDialogAsync = (_, _, _, _, _) => Task.FromResult(true);

        try
        {
            Assert.True(DiskAnalysisView.IsProtectedPath(@"C:\Root", 0));
            Assert.True(DiskAnalysisView.IsProtectedPath(@"C:\", 1));
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            Assert.True(DiskAnalysisView.IsProtectedPath(winDir, 1));
            Assert.True(DiskAnalysisView.IsProtectedPath(sysDir, 1));
            Assert.True(DiskAnalysisView.IsProtectedPath(Path.Combine(sysDir, "drivers", "etc", "hosts"), 1));
            Assert.True(DiskAnalysisView.IsProtectedPath(Path.Combine(winDir, "SysWOW64", "cmd.exe"), 1));
            Assert.True(DiskAnalysisView.IsProtectedPath(Path.Combine(winDir, "WinSxS", "Backup"), 1));
            Assert.True(DiskAnalysisView.IsProtectedPath(Path.Combine(winDir, "explorer.exe"), 1));
            Assert.True(DiskAnalysisView.IsProtectedPath(@"C:\pagefile.sys", 1));
            Assert.True(DiskAnalysisView.IsProtectedPath(@"C:\$Recycle.Bin", 1));
            Assert.False(DiskAnalysisView.IsProtectedPath(Path.Combine(winDir, "Temp", "junk.tmp"), 1));
            Assert.False(DiskAnalysisView.IsProtectedPath(@"C:\Root\alpha.bin", 1));

            view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await UntilAsync(() => !view.IsScanning && view.ResultsGrid.Items.Count == 4, view);

            // Single selection context menu includes Explorer, Properties, Copy path, Move to Recycle Bin
            view.ResultsGrid.SelectedItems.Clear();
            view.ResultsGrid.SelectedItems.Add(view.ResultsGrid.Items[1]);
            Assert.True(view.ExplorerButton.IsEnabled);
            var singleMenu = view.BuildRowContextMenu();
            Assert.NotNull(singleMenu);
            var singleHeaders = singleMenu!.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            Assert.Contains("Открыть в Проводнике", singleHeaders);
            Assert.Contains("Свойства", singleHeaders);
            Assert.Contains("Копировать путь", singleHeaders);
            Assert.Contains("Удалить в Корзину", singleHeaders);

            // Multi-selection disables single-target Explorer button, updates summary, and builds batch menu
            view.ResultsGrid.SelectedItems.Add(view.ResultsGrid.Items[2]);
            Assert.Equal(2, view.ResultsGrid.SelectedItems.Count);
            Assert.False(view.ExplorerButton.IsEnabled);
            Assert.Contains("Выбрано объектов: 2", lastStatus);

            var multiMenu = view.BuildRowContextMenu();
            Assert.NotNull(multiMenu);
            var multiHeaders = multiMenu!.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
            Assert.DoesNotContain("Открыть в Проводнике", multiHeaders);
            Assert.Contains("Копировать пути (2)", multiHeaders);
            Assert.Contains("Удалить в Корзину (2)", multiHeaders);

            // Confirm delete moves both items via injected recycler and prunes tree immediately
            await view.DeleteSelectedAsync();
            Assert.Equal(2, recycled.Count);
            Assert.Equal(2, view.ResultsGrid.Items.Count);
            Assert.Equal(1, diskChanged);
        }
        finally
        {
            view.Stop();
            LocalizationService.CurrentLanguage = language;
        }
    });

    [Fact]
    public void MarqueeRowRange_MatchesWindowsBoxIntersectionBoundaries()
    {
        Assert.Equal((0, -1), DiskAnalysisView.GetIntersectingRowRange(0, 10, 28, 0));
        Assert.Equal((0, 0), DiskAnalysisView.GetIntersectingRowRange(5, 5, 28, 5));
        Assert.Equal((0, 1), DiskAnalysisView.GetIntersectingRowRange(10, 30, 28, 5));
        Assert.Equal((1, 2), DiskAnalysisView.GetIntersectingRowRange(28, 84, 28, 5));
        Assert.Equal((0, -1), DiskAnalysisView.GetIntersectingRowRange(150, 220, 28, 5));
    }

    [Fact]
    public Task EmptySpaceRightClick_ClearsSelection_And_ThemeStylesSeparatorWithoutGutterOffset() => OnStaAsync(async () =>
    {
        var scan = new DiskScanRunResult(false, new DiskScanIndex(
            new DiskScanSummary(@"C:\Root", 1, DateTimeOffset.UtcNow, 0, 0),
            [
                new(0, -1, @"C:\Root", 200, 200, 2, DiskEntryFlags.Directory),
                new(1, 0, "alpha.bin", 120, 120, 1, DiskEntryFlags.None),
                new(2, 0, "beta.bin", 80, 80, 1, DiskEntryFlags.None)
            ]), null);

        var view = new DiskAnalysisView((_, _, _, _) => Task.FromResult(scan));
        try
        {
            view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await UntilAsync(() => !view.IsScanning && view.ResultsGrid.Items.Count == 3, view);

            view.ResultsGrid.SelectedItems.Add(view.ResultsGrid.Items[1]);
            Assert.NotEmpty(view.ResultsGrid.SelectedItems);

            // Empty-space context menu when nothing is selected only exposes Select All
            view.ResultsGrid.SelectedItems.Clear();
            var emptyMenu = view.BuildRowContextMenu();
            Assert.NotNull(emptyMenu);
            Assert.Single(emptyMenu!.Items.OfType<MenuItem>());

            // Both dark and light themes must define MenuItem.SeparatorStyleKey (no 24px Aero gutter offset)
            var mainWindow = new MainWindow();
            foreach (bool isLight in new[] { true, false })
            {
                mainWindow.SetTheme(isLight);
                var sepStyle = Assert.IsType<Style>(Application.Current!.TryFindResource(MenuItem.SeparatorStyleKey));
                Assert.Equal(typeof(Separator), sepStyle.TargetType);
            }
            mainWindow.Close();
        }
        finally { view.Stop(); }
    });

    [Fact]
    public Task SelectFolders_SupportsMultipleFolders_UpdatesButton_AndScansBothBranches() => OnStaAsync(async () =>
    {
        string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"multi-folder-{Guid.NewGuid():N}")).FullName;
        string dirA = Directory.CreateDirectory(Path.Combine(root, "LogsA")).FullName;
        string dirB = Directory.CreateDirectory(Path.Combine(root, "CacheB")).FullName;
        File.WriteAllBytes(Path.Combine(dirA, "one.log"), new byte[100]);
        File.WriteAllBytes(Path.Combine(dirB, "two.dat"), new byte[250]);

        string language = LocalizationService.CurrentLanguage;
        LocalizationService.CurrentLanguage = "RU";
        try
        {
            IReadOnlyList<string>? receivedTargets = null;
            var view = new DiskAnalysisView((paths, english, progress, ct) =>
            {
                receivedTargets = paths;
                var list = new List<DiskScanEntry>();
                var summary = DiskAnalysisService.ScanMany(paths, list.Add, progress.Report, ct, english);
                return Task.FromResult(new DiskScanRunResult(false, new DiskScanIndex(summary, list), null));
            }, null);

            try
            {
                view.SelectFolders([dirA, dirB]);
                Assert.Equal("Папок: 2…", view.FolderButton.Content);
                Assert.True(view.DriveButton.IsEnabled);

                view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await UntilAsync(() => !view.IsScanning && view.ResultsGrid.Items.Count == 3, view);

                Assert.Equal([dirA, dirB], receivedTargets);
                Assert.False(view.ExplorerButton.IsEnabled); // Virtual root selected by default

                view.DriveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal("Выбрать папки…", view.FolderButton.Content);
                Assert.False(view.DriveButton.IsEnabled);
            }
            finally { view.Stop(); }
        }
        finally
        {
            LocalizationService.CurrentLanguage = language;
            Directory.Delete(root, recursive: true);
        }
    });

    [Fact]
    public Task GrowthMode_SavesBaseline_FallsBackToRecentSnapshot_AndRevealsGrownFolder() => OnStaAsync(async () =>
    {
        string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"growth-{Guid.NewGuid():N}")).FullName;
        string historyDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"growth-hist-{Guid.NewGuid():N}")).FullName;
        string language = LocalizationService.CurrentLanguage;
        LocalizationService.CurrentLanguage = "RU";
        try
        {
            string grownDir = Directory.CreateDirectory(Path.Combine(root, "Cache")).FullName;
            string payload = Path.Combine(grownDir, "pack.bin");
            File.WriteAllBytes(payload, new byte[100]);

            var view = new DiskAnalysisView((paths, _, progress, ct) => Task.Run(() =>
            {
                var entries = new List<DiskScanEntry>();
                var summary = DiskAnalysisService.Scan(paths[0], entries.Add, progress.Report, ct);
                return new DiskScanRunResult(false, new DiskScanIndex(summary, entries), null);
            }, ct), null)
            {
                GrowthHistoryDirectory = historyDir
            };
            string? status = null;
            view.OnStatusChanged += message => status = message;
            try
            {
                view.SelectFolder(root);
                view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await UntilAsync(() => !view.IsScanning && view.ResultsGrid.Items.Count > 0, view);

                view.GrowthButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await UntilAsync(() => status != null && status.Contains("Базовый снимок сохранён", StringComparison.Ordinal), view);
                Assert.Equal(Visibility.Visible, view.GrowthBaselineButton.Visibility);
                Assert.Equal(Visibility.Visible, view.GrowthColumn.Visibility);

                // Grow folder by +400 bytes and rescan within seconds; 24h default period must fall back cleanly.
                File.WriteAllBytes(payload, new byte[500]);
                await Task.Delay(30);
                view.TreeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await UntilAsync(() => view.GrowthColumn.Visibility == Visibility.Collapsed, view);

                view.ScanButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await UntilAsync(() => !view.IsScanning && view.ResultsGrid.Items.Count > 0, view);

                view.GrowthButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await UntilAsync(() => status != null && status.Contains("Выросло папок:", StringComparison.Ordinal), view);
                Assert.Contains("ближайшая база", status);
                Assert.Equal(2, view.ResultsGrid.Items.Count); // root + Cache

                var cacheRow = view.ResultsGrid.Items.Cast<object>().First(item =>
                    Equals(System.ComponentModel.TypeDescriptor.GetProperties(item)["Name"]?.GetValue(item), "Cache"));
                Assert.Equal("+400 B", System.ComponentModel.TypeDescriptor.GetProperties(cacheRow)["Growth"]?.GetValue(cacheRow));
                view.ResultsGrid.SelectedItem = cacheRow;
                Assert.True(view.RevealButton.IsEnabled);

                view.RevealButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await UntilAsync(() => view.GrowthColumn.Visibility == Visibility.Collapsed && view.ResultsGrid.Items.Count >= 2, view);
            }
            finally { view.Stop(); }
        }
        finally
        {
            LocalizationService.CurrentLanguage = language;
            Directory.Delete(root, recursive: true);
            Directory.Delete(historyDir, recursive: true);
        }
    });

    private static async Task UntilAsync(Func<bool> predicate, DiskAnalysisView view)
    {
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            Assert.True(start.Elapsed < TimeSpan.FromSeconds(8), $"Query: {view.SearchBox.Text} | Scanning: {view.IsScanning} | Rows: {view.ResultsGrid.Items.Count}");
            await Task.Delay(15);
        }
    }

    [Fact]
    public Task LacksRecycleBin_DetectsNetworkPaths_AndKeepsFixedDrivesOnRecycleBin() => OnStaAsync(() =>
    {
        // Network (UNC) paths have no Recycle Bin, so deletion there is permanent.
        Assert.True(DiskAnalysisView.LacksRecycleBin(@"\\server\share\folder\file.bin"));

        // The system drive is a fixed disk and must keep the normal "move to Recycle Bin" flow.
        string systemFile = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.False(DiskAnalysisView.LacksRecycleBin(systemFile));

        // Garbage input must never be reported as permanent deletion.
        Assert.False(DiskAnalysisView.LacksRecycleBin(""));
        return Task.CompletedTask;
    });

    private static Task OnStaAsync(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            _ = dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (Application.Current == null) new App().InitializeComponent();
                    await action();
                    done.TrySetResult();
                }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(25));
    }
}
