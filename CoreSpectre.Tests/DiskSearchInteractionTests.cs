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

    private static async Task UntilAsync(Func<bool> predicate, DiskAnalysisView view)
    {
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            Assert.True(start.Elapsed < TimeSpan.FromSeconds(8), $"Query: {view.SearchBox.Text} | Scanning: {view.IsScanning} | Rows: {view.ResultsGrid.Items.Count}");
            await Task.Delay(15);
        }
    }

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
