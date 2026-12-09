using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CoreSpectre.Services;
using Microsoft.Win32;

namespace CoreSpectre.Views;

public partial class DiskAnalysisView : UserControl
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<IReadOnlyList<string>, bool, IProgress<DiskScanProgress>, CancellationToken, Task<DiskScanRunResult>> _scanMany;
    private readonly Func<string, bool, bool> _recyclePath;
    private readonly HashSet<int> _expanded = [0];
    private string _driveRoot = @"C:\";
    private IReadOnlyList<string>? _folders;
    private DiskScanIndex? _index;
    private DiskScanMode _mode;
    private DiskScanSort _sort = DiskScanSort.Logical;
    private bool _descending = true;
    private bool _exporting;
    private bool _deleting;
    private bool _stopped;
    private bool _settingSearchText;
    private bool _suppressSelectionStatus;
    private bool _showingSelectionStatus;
    private bool _rightClickHandled;
    private Point? _dragStartPoint;
    private double _dragAnchorContentY;
    private double _dragCurrentX;
    private double _dragCurrentY;
    private bool _isMarqueeSelecting;
    private bool _marqueeCtrlHeld;
    private bool _marqueeShiftHeld;
    private HashSet<int>? _marqueeBaseIds;
    private DispatcherTimer? _marqueeScrollTimer;
    private CancellationTokenSource? _scanCts, _rowsCts;
    private int _growthLookbackMinutes = 24 * 60;
    private long? _growthBaselineTicks;
    private DiskGrowthResult? _growth;
    private List<DiskSnapshotEntry> _growthSnapshots = [];

    internal string? GrowthHistoryDirectory { get; set; }
    internal Func<bool>? CanStartScan { get; set; }
    internal Func<string, string, string, string, string, Task<bool>>? ShowConfirmDialogAsync { get; set; }
    internal event Action<string>? OnStatusChanged;
    internal event Action? OnDiskChanged;
    internal bool IsScanning => _scanCts != null;
    private string Target => _folders is { Count: > 0 } ? _folders[0] : _driveRoot;
    private IReadOnlyList<string> Targets => _folders is { Count: > 0 } ? _folders : [_driveRoot];

    public DiskAnalysisView() : this(StorageService.ScanDiskManyAsync, null)
    {
        GrowthHistoryDirectory = DiskGrowthHistory.DefaultDirectory;
    }

    internal DiskAnalysisView(Func<string, bool, IProgress<DiskScanProgress>, CancellationToken, Task<DiskScanRunResult>> scanDisk)
        : this((paths, isEn, progress, ct) => scanDisk(paths[0], isEn, progress, ct), null) { }

    internal DiskAnalysisView(
        Func<IReadOnlyList<string>, bool, IProgress<DiskScanProgress>, CancellationToken, Task<DiskScanRunResult>> scanMany,
        Func<string, bool, bool>? recyclePath)
    {
        _scanMany = scanMany;
        _recyclePath = recyclePath ?? RecyclePathDefault;
        InitializeComponent();
        ApplyLanguage();
    }

    private static string L(string en, string ru) => LocalizationService.IsEnglish ? en : ru;

    private void ReportStatus(string message)
    {
        if (!_stopped) OnStatusChanged?.Invoke(message);
    }

    internal void SetDefaultDrive(string letter)
    {
        string root = $@"{StorageService.ValidateDriveLetter(letter)}:\";
        if (_driveRoot == root) return;
        _driveRoot = root;
        if (_folders == null) ResetResult();
    }

    internal void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        EndMarqueeSelection();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    internal void ApplyLanguage()
    {
        ScanButton.Content = L("Scan", "Сканировать");
        StopButton.Content = L("Stop", "Остановить");
        TreeButton.Content = L("Tree", "Дерево");
        LargestButton.Content = L("Largest files", "Крупнейшие файлы");
        GrowthButton.Content = L("What grew?", "Что выросло?");
        ExplorerButton.Content = L("Explorer", "Проводник");
        ExportButton.Content = L("Export CSV", "Экспорт CSV");
        SearchLabel.Text = L("Search", "Поиск");
        SearchPlaceholder.Text = L("Folder, file, path or mask (*.zip)", "Папка, файл, путь или маска (*.zip)");
        SearchBox.ToolTip = SearchPlaceholder.Text;
        FindButton.Content = L("Find", "Найти");
        RevealButton.Content = L("Show in tree", "Показать в дереве");
        LocationColumn.Header = L("Location", "Расположение");
        NameColumn.Header = L("Name", "Имя");
        LogicalColumn.Header = L("Size", "Размер");
        GrowthColumn.Header = L("Growth", "Прирост");
        AllocatedColumn.Header = L("On disk", "На диске");
        FilesColumn.Header = L("Files", "Файлов");
        ShareColumn.Header = L("% parent", "Доля, %");
        AutomationProperties.SetName(ResultsGrid, L("Disk analysis results", "Результаты анализа диска"));
        ExportButton.ToolTip = L("Export the entire scan to D:", "Экспортировать весь замер на D:");
        LargestButton.ToolTip = L("The 100 largest matching files by logical size", "100 крупнейших файлов по логическому размеру с учётом поиска");
        GrowthButton.ToolTip = L("Folders that grew compared to an earlier saved scan", "Папки, которые выросли по сравнению с прошлым сканом");
        GrowthBaselineButton.ToolTip = L("Choose comparison period or saved snapshot", "Выбрать период сравнения или сохранённый снимок");
        UpdateControls();
        if (_index != null) _ = RefreshResultsAsync();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await StartScanAsync();

    private async Task StartScanAsync()
    {
        if (_stopped || IsScanning) return;
        if (CanStartScan?.Invoke() == false)
        {
            ReportStatus(L("Wait for the current storage operation to finish.", "Дождитесь завершения текущей операции с хранилищем."));
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scanCts = cts;
        _rowsCts?.Cancel();
        _index = null;
        _growth = null;
        _growthSnapshots = [];
        ResultsGrid.ItemsSource = null;
        IReadOnlyList<string> targets = Targets;
        bool reading = true;
        UpdateControls();
        try
        {
            ReportStatus(StorageService.IsAdministrator() ? L("Scanning…", "Сканирование…")
                : L("Waiting for Windows administrator approval…", "Ожидание разрешения администратора Windows…"));
            var progress = new Progress<DiskScanProgress>(sample =>
            {
                if (!reading || cts.IsCancellationRequested || !ReferenceEquals(_scanCts, cts)) return;

                if (sample.TotalExpectedBytes > 0 && sample.ScannedBytes > 0)
                {
                    double pct = Math.Clamp((double)sample.ScannedBytes / sample.TotalExpectedBytes * 100.0, 0, 99.9);
                    ReportStatus(L(
                        $"Scanning… {pct:0.#}% ({StorageService.FormatBytes(sample.ScannedBytes)} / {StorageService.FormatBytes(sample.TotalExpectedBytes)}) · {sample.Directories:N0} folders, {sample.Files:N0} files.",
                        $"Сканирование… {pct:0.#}% ({StorageService.FormatBytes(sample.ScannedBytes)} / {StorageService.FormatBytes(sample.TotalExpectedBytes)}) · Папок: {sample.Directories:N0}, файлов: {sample.Files:N0}."));
                }
                else if (sample.ScannedBytes > 0)
                {
                    ReportStatus(L(
                        $"Scanning… {StorageService.FormatBytes(sample.ScannedBytes)} · {sample.Directories:N0} folders, {sample.Files:N0} files.",
                        $"Сканирование… {StorageService.FormatBytes(sample.ScannedBytes)} · Папок: {sample.Directories:N0}, файлов: {sample.Files:N0}."));
                }
                else
                {
                    ReportStatus(L($"Scanning… {sample.Directories:N0} folders, {sample.Files:N0} files.",
                        $"Сканирование… Папок: {sample.Directories:N0}, файлов: {sample.Files:N0}."));
                }

                if (sample.LiveEntries is { Length: > 0 } live)
                {
                    string? selectedName = (ResultsGrid.SelectedItem as TableRow)?.Name;
                    var rows = live.Select(entry => new TableRow(entry, sample.ScannedBytes)).ToList();
                    ResultsGrid.ItemsSource = rows;
                    if (!string.IsNullOrEmpty(selectedName))
                    {
                        ResultsGrid.SelectedItem = rows.Find(r => string.Equals(r.Name, selectedName, StringComparison.OrdinalIgnoreCase));
                    }
                }
            });
            var result = await _scanMany(targets, LocalizationService.IsEnglish, progress, cts.Token);
            reading = false;
            cts.Token.ThrowIfCancellationRequested();
            if (result.ElevationCancelled)
            {
                ReportStatus(L("Administrator access was declined. No scan started.", "Права администратора не выданы. Сканирование не начато."));
                return;
            }
            if (result.Index == null)
            {
                Logger.Warn($"Disk scan returned no result: {result.ErrorMessage}");
                ReportStatus(L("Scan failed. ", "Не удалось просканировать. ") + result.ErrorMessage);
                return;
            }
            ResultsGrid.ItemsSource = null;
            _index = result.Index;
            _growth = null;
            _growthSnapshots = [];
            if (GrowthHistoryDirectory is { Length: > 0 } historyDir)
            {
                try
                {
                    await Task.Run(() => DiskGrowthHistory.SaveSnapshot(result.Index, cts.Token, historyDir), cts.Token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Debug($"Disk growth snapshot skipped: {ex.Message}");
                }
            }
            _expanded.Clear();
            _expanded.Add(0);
            UpdateControls();
            var summary = _index.Summary;
            ReportStatus(L($"Scan complete: {_index[0].FileCount:N0} files · skipped {summary.SkippedEntries:N0} · unknown allocation {summary.UnknownAllocations:N0}",
                $"Сканирование завершено. Файлов: {_index[0].FileCount:N0} · пропущено: {summary.SkippedEntries:N0} · размер на диске неизвестен: {summary.UnknownAllocations:N0}"));
            await RefreshResultsAsync(reportResult: true, cancellationToken: cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ReportStatus(L("Scan cancelled.", "Сканирование отменено."));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Disk scan failed: {ex.Message}");
            ReportStatus(L("Scan failed. ", "Не удалось просканировать. ") + ex.Message);
        }
        finally
        {
            reading = false;
            _scanCts = null;
            if (!_stopped) UpdateControls();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        StopButton.IsEnabled = false;
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = L("Choose one or more local folders", "Выберите одну или несколько локальных папок"),
                InitialDirectory = Target,
                Multiselect = true
            };
            var owner = Window.GetWindow(this);
            if ((owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;
            IReadOnlyList<string> chosen = dialog.FolderNames is { Length: > 0 } ? dialog.FolderNames : [dialog.FolderName];
            SelectFolders(chosen);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ReportStatus(L("One or more selected folders cannot be scanned.", "Одну или несколько выбранных папок нельзя просканировать."));
        }
    }

    internal void SelectFolder(string path) => SelectFolders([path]);

    internal void SelectFolders(IReadOnlyList<string> paths)
    {
        var folders = DiskAnalysisService.NormalizeAndDeduplicateRoots(paths);
        if (folders.Count == 0) throw new ArgumentException(L("Choose at least one folder.", "Выберите хотя бы одну папку."), nameof(paths));
        _folders = folders;
        ResetResult();
        if (folders.Count == 1)
        {
            ReportStatus(L("Selected folder: ", "Выбрана папка: ") + folders[0]);
        }
        else
        {
            ReportStatus(L($"Selected {folders.Count} folders: ", $"Выбрано папок ({folders.Count}): ") +
                string.Join(", ", folders.Select(f => string.IsNullOrEmpty(Path.GetFileName(f)) ? f : Path.GetFileName(f))));
        }
    }

    private void Drive_Click(object sender, RoutedEventArgs e)
    {
        _folders = null;
        ResetResult();
        ReportStatus(L("Selected drive: ", "Выбран диск: ") + _driveRoot);
    }

    private void ResetResult()
    {
        _scanCts?.Cancel();
        _rowsCts?.Cancel();
        _index = null;
        _growth = null;
        _growthSnapshots = [];
        _growthBaselineTicks = null;
        _mode = DiskScanMode.Tree;
        UpdateControls();
        ResultsGrid.ItemsSource = null;
    }

    private void UpdateControls()
    {
        bool hasResult = _index != null;
        string targetTip = string.Join(Environment.NewLine, Targets);
        ScanButton.ToolTip = targetTip;
        AutomationProperties.SetHelpText(ScanButton, targetTip);
        DriveButton.Content = L($"Whole drive ({_driveRoot[..2]})", $"Весь диск ({_driveRoot[..2]})");
        FolderButton.Content = _folders is { Count: > 1 }
            ? L($"Folders: {_folders.Count}…", $"Папок: {_folders.Count}…")
            : L("Select folders…", "Выбрать папки…");
        FolderButton.ToolTip = _folders is { Count: > 0 }
            ? targetTip
            : L("Select one or multiple folders (Ctrl / Shift)", "Выберите одну или несколько папок (Ctrl / Shift)");
        ScanButton.IsEnabled = !IsScanning && !_deleting;
        FolderButton.IsEnabled = !IsScanning && !_deleting;
        DriveButton.IsEnabled = !IsScanning && !_deleting && _folders != null;
        StopButton.Visibility = IsScanning ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = _scanCts?.IsCancellationRequested == false;
        ResultTools.Visibility = hasResult ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = hasResult && !_exporting && !_deleting;
        var selected = SelectedRows();
        ExplorerButton.IsEnabled = hasResult && !_deleting && selected.Count == 1 && !selected[0].IsVirtualRoot;
        foreach (Button button in new[] { TreeButton, LargestButton, GrowthButton })
        {
            button.IsEnabled = hasResult;
            button.SetResourceReference(StyleProperty, button.Tag?.ToString() == _mode.ToString() ? "BtnPrimaryWhite" : "BtnPill");
        }
        bool showGrowth = hasResult && _mode == DiskScanMode.Growth;
        GrowthBaselineButton.Visibility = showGrowth ? Visibility.Visible : Visibility.Collapsed;
        GrowthBaselineButton.IsEnabled = showGrowth && !IsScanning && !_deleting;
        GrowthBaselineLabel.Text = FormatGrowthBaselineLabel();
        GrowthColumn.Visibility = showGrowth ? Visibility.Visible : Visibility.Collapsed;
        foreach (var column in ResultsGrid.Columns)
            column.SortDirection = column.SortMemberPath == _sort.ToString()
                ? (_descending ? ListSortDirection.Descending : ListSortDirection.Ascending) : null;
        UpdateSearchControls();
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse(tag, out DiskScanMode mode)) SetMode(mode);
    }

    private void SetMode(DiskScanMode mode, bool keepQuery = false)
    {
        if (mode is not (DiskScanMode.Tree or DiskScanMode.Largest or DiskScanMode.Growth) || mode == _mode) return;
        _mode = mode;
        if (!keepQuery) ClearSearchText();
        _sort = mode == DiskScanMode.Growth ? DiskScanSort.Growth : DiskScanSort.Logical;
        _descending = true;
        UpdateControls();
        _ = RefreshResultsAsync(debounce: keepQuery, reportResult: true);
    }

    private void GrowthBaseline_Click(object sender, RoutedEventArgs e)
    {
        if (_stopped || _index == null) return;
        var menu = new ContextMenu { PlacementTarget = GrowthBaselineButton, Placement = PlacementMode.Bottom };

        foreach (int minutes in new[] { 15, 60, 24 * 60, 7 * 24 * 60, 30 * 24 * 60 })
        {
            int period = minutes;
            var item = new MenuItem
            {
                Header = FormatGrowthPeriod(period),
                FontWeight = _growthBaselineTicks == null && _growthLookbackMinutes == period ? FontWeights.Bold : FontWeights.Normal
            };
            item.Click += (_, _) =>
            {
                menu.IsOpen = false;
                _growthLookbackMinutes = period;
                _growthBaselineTicks = null;
                _growth = null;
                UpdateControls();
                _ = RefreshResultsAsync(reportResult: true);
            };
            menu.Items.Add(item);
        }

        if (_growthSnapshots.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var snapshot in _growthSnapshots.Take(8))
            {
                var snap = snapshot;
                string stamp = snap.CapturedUtc.ToLocalTime().ToString("dd.MM HH:mm");
                var item = new MenuItem
                {
                    Header = L($"Snapshot: {stamp}", $"Снимок: {stamp}"),
                    FontWeight = _growthBaselineTicks == snap.Ticks ? FontWeights.Bold : FontWeights.Normal
                };
                item.Click += (_, _) =>
                {
                    menu.IsOpen = false;
                    _growthBaselineTicks = snap.Ticks;
                    _growth = null;
                    UpdateControls();
                    _ = RefreshResultsAsync(reportResult: true);
                };
                menu.Items.Add(item);
            }
        }

        GrowthBaselineButton.ContextMenu = menu;
        if (PresentationSource.FromVisual(GrowthBaselineButton) != null) menu.IsOpen = true;
    }

    private string FormatGrowthBaselineLabel()
    {
        if (_growthBaselineTicks is { } ticks)
            return new DateTimeOffset(ticks, TimeSpan.Zero).ToLocalTime().ToString("dd.MM HH:mm");
        return FormatGrowthPeriod(_growthLookbackMinutes);
    }

    private string FormatGrowthPeriod(int minutes) => minutes switch
    {
        < 60 => L($"{minutes}m", $"{minutes} мин"),
        < 24 * 60 => L($"{minutes / 60}h", $"{minutes / 60} ч"),
        _ => L($"{minutes / (24 * 60)}d", $"{minutes / (24 * 60)} д")
    };

    private string FormatGrowthStatus(DiskGrowthResult? growth)
    {
        if (growth == null || growth.BaselineUtc is not { } baselineUtc)
        {
            return L("Baseline snapshot saved. Scan this location again later to see what grew.",
                "Базовый снимок сохранён. Просканируй повторно позже, чтобы увидеть прирост.");
        }

        string stamp = baselineUtc.ToLocalTime().ToString("dd.MM HH:mm");
        string fallbackNote = growth.FallbackToAvailable
            ? L($" (earliest available for {FormatGrowthPeriod(_growthLookbackMinutes)})",
                $" (ближайшая база для «{FormatGrowthPeriod(_growthLookbackMinutes)}»)")
            : "";

        if (growth.Entries.Count == 0)
        {
            return L($"No folder growth since {stamp}{fallbackNote}.",
                $"Прироста папок нет со снимка от {stamp}{fallbackNote}.");
        }

        return L($"Grown folders: {growth.Entries.Count:N0} · baseline {stamp}{fallbackNote}",
            $"Выросло папок: {growth.Entries.Count:N0} · база от {stamp}{fallbackNote}");
    }

    private async Task RefreshResultsAsync(int? select = null, bool debounce = false, bool reportResult = false,
        CancellationToken cancellationToken = default)
    {
        if (_stopped || _index is not { } index) return;
        _rowsCts?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        _rowsCts = cts;
        DiskScanMode mode = _mode;
        DiskScanSort sort = _sort;
        bool descending = _descending;
        string search = SearchBox.Text.Trim();
        var expanded = new HashSet<int>(_expanded);
        var selectedIds = select.HasValue
            ? new HashSet<int>([select.Value])
            : SelectedRows().Select(r => r.Id).ToHashSet();
        int? primaryId = select ?? (ResultsGrid.SelectedItem as TableRow)?.Id;
        DiskGrowthResult? cachedGrowth = _growth;
        int lookback = _growthLookbackMinutes;
        long? explicitTicks = _growthBaselineTicks;
        string? historyDir = GrowthHistoryDirectory;
        try
        {
            if (debounce) await Task.Delay(150, cts.Token);
            var (rows, growth, snapshots) = await Task.Run(() =>
            {
                DiskGrowthResult? nextGrowth = cachedGrowth;
                List<DiskSnapshotEntry>? nextSnapshots = null;
                if (mode == DiskScanMode.Growth && nextGrowth == null && !string.IsNullOrWhiteSpace(historyDir))
                {
                    try
                    {
                        nextGrowth = DiskGrowthHistory.EvaluateWithFallback(index, lookback, explicitTicks, save: false, cts.Token, historyDir);
                        nextSnapshots = DiskGrowthHistory.ListAvailableSnapshots(index, cts.Token, historyDir);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Logger.Debug($"Disk growth history unavailable: {ex.Message}");
                    }
                }
                var queried = DiskScanResults.Query(index, mode, sort, descending, search, expanded, nextGrowth, cts.Token)
                    .Select(row => new TableRow(index, row, mode == DiskScanMode.Tree && search.Length == 0, expanded.Contains(row.Id))).ToList();
                return (queried, nextGrowth, nextSnapshots);
            }, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (ReferenceEquals(_index, index))
            {
                if (growth != null) _growth = growth;
                if (snapshots != null) _growthSnapshots = snapshots;
            }
            _suppressSelectionStatus = true;
            try
            {
                ResultsGrid.ItemsSource = rows;
                ResultsGrid.SelectedItems.Clear();
                TableRow? primaryRow = null;
                foreach (var row in rows)
                {
                    if (selectedIds.Contains(row.Id))
                    {
                        ResultsGrid.SelectedItems.Add(row);
                        if (row.Id == primaryId) primaryRow ??= row;
                    }
                }
                if (ResultsGrid.SelectedItems.Count == 0 && rows.Count > 0)
                {
                    primaryRow = rows[0];
                    ResultsGrid.SelectedItems.Add(primaryRow);
                }
                if (primaryRow != null) ResultsGrid.ScrollIntoView(primaryRow);
                else if (ResultsGrid.SelectedItems.Count > 0) ResultsGrid.ScrollIntoView(ResultsGrid.SelectedItems[0]);
            }
            finally { _suppressSelectionStatus = false; }
            UpdateControls();
            if (reportResult)
            {
                if (search.Length != 0)
                    ReportStatus(rows.Count == 0 ? L("No matches.", "Ничего не найдено.") : L($"Matches: {rows.Count:N0}", $"Найдено: {rows.Count:N0}"));
                else if (mode == DiskScanMode.Growth)
                    ReportStatus(FormatGrowthStatus(growth ?? _growth));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Warn($"Disk result view: {ex.Message}");
            if (!cts.IsCancellationRequested) ReportStatus(L("Could not display the scan result.", "Не удалось отобразить результат сканирования."));
        }
        finally { if (ReferenceEquals(_rowsCts, cts)) _rowsCts = null; }
    }

    private void UpdateSearchControls()
    {
        string query = SearchBox.Text.Trim();
        bool hasQuery = query.Length > 0;
        bool flat = hasQuery || _mode != DiskScanMode.Tree;
        FindButton.IsEnabled = hasQuery && !IsScanning && !_stopped;
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LocationColumn.Visibility = flat ? Visibility.Visible : Visibility.Collapsed;
        RevealButton.Visibility = flat ? Visibility.Visible : Visibility.Collapsed;
        var selected = SelectedRows();
        RevealButton.IsEnabled = !_deleting && selected.Count == 1;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingSearchText || !IsInitialized) return;
        if (_mode == DiskScanMode.Largest && !string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            SetMode(DiskScanMode.Tree, keepQuery: true);
            return;
        }
        UpdateSearchControls();
        _ = RefreshResultsAsync(debounce: true, reportResult: true);
    }

    private async void Find_Click(object sender, RoutedEventArgs e) => await SubmitSearchAsync();

    private async Task SubmitSearchAsync()
    {
        if (_stopped || IsScanning || string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        if (_index == null) await StartScanAsync();
        else await RefreshResultsAsync(reportResult: true);
    }

    private async void Search_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SubmitSearchAsync();
        }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    private void Analyzer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return;
        SearchBox.Focus();
        SearchBox.SelectAll();
        e.Handled = true;
    }

    private void Results_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (_index == null || !Enum.TryParse(e.Column.SortMemberPath, out DiskScanSort sort)) return;
        _descending = sort == _sort ? !_descending : sort != DiskScanSort.Name;
        _sort = sort;
        UpdateControls();
        _ = RefreshResultsAsync();
    }

    private List<TableRow> SelectedRows()
    {
        var list = new List<TableRow>(ResultsGrid.SelectedItems.Count);
        foreach (object? item in ResultsGrid.SelectedItems)
        {
            if (item is TableRow { IsLive: false } row) list.Add(row);
        }
        return list;
    }

    private void Results_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = SelectedRows();
        bool single = _index != null && !_deleting && selected.Count == 1;
        ExplorerButton.IsEnabled = single && !selected[0].IsVirtualRoot;
        RevealButton.IsEnabled = single && selected[0].Flat;

        if (_suppressSelectionStatus || IsScanning || _deleting || _index is not { } index) return;

        if (selected.Count > 1)
        {
            long bytes = DiskScanResults.SumLogicalBytes(index, selected.Select(r => r.Id));
            _showingSelectionStatus = true;
            ReportStatus(L(
                $"Selected: {selected.Count} items · {StorageService.FormatBytes(bytes)}",
                $"Выбрано объектов: {selected.Count} · {StorageService.FormatBytes(bytes)}"));
        }
        else if (_showingSelectionStatus)
        {
            _showingSelectionStatus = false;
            ReportStatus(L("Ready", "Готов к работе"));
        }
    }

    internal static (int First, int Last) GetIntersectingRowRange(double minContentY, double maxContentY, double rowHeight, int itemCount)
    {
        if (itemCount <= 0 || rowHeight <= 0) return (0, -1);
        double effectiveMaxY = maxContentY > minContentY ? maxContentY : minContentY + 1.0;
        int first = Math.Max(0, (int)Math.Floor(minContentY / rowHeight));
        int last = Math.Min(itemCount - 1, (int)Math.Floor((effectiveMaxY - 0.001) / rowHeight));
        return first <= last ? (first, last) : (0, -1);
    }

    private Rect GetRowsViewport(out ScrollViewer? scrollViewer)
    {
        scrollViewer = FindDescendant<ScrollViewer>(ResultsGrid);
        var host = scrollViewer != null ? FindDescendant<ScrollContentPresenter>(scrollViewer) : null;
        if (host != null && host.ActualWidth > 0 && host.ActualHeight > 0)
        {
            return new Rect(host.TranslatePoint(new Point(0, 0), ResultsGrid), new Size(host.ActualWidth, host.ActualHeight));
        }

        var headers = FindDescendant<DataGridColumnHeadersPresenter>(ResultsGrid);
        double headerH = headers != null && headers.ActualHeight > 0 ? headers.ActualHeight : 30.0;
        double width = Math.Max(0, ResultsGrid.ActualWidth);
        double height = Math.Max(0, ResultsGrid.ActualHeight - headerH);
        return new Rect(0, headerH, width, height);
    }

    private void Results_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        EndMarqueeSelection();
        if (_stopped || IsScanning || _deleting || _index == null || e.ClickCount >= 2) return;
        if (e.OriginalSource is not DependencyObject origin) return;
        if (FindAncestor<DataGridColumnHeader>(origin) != null ||
            FindAncestor<ScrollBar>(origin) != null ||
            FindAncestor<Button>(origin) != null)
            return;

        Point pos = e.GetPosition(ResultsGrid);
        Rect viewport = GetRowsViewport(out ScrollViewer? sv);
        if (!viewport.Contains(pos)) return;

        var rowContainer = ItemsControl.ContainerFromElement(ResultsGrid, origin) as DataGridRow;
        if (rowContainer == null)
        {
            if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            {
                ResultsGrid.SelectedItems.Clear();
            }
            ResultsGrid.Focus();
        }

        double rowH = ResultsGrid.RowHeight > 0 ? ResultsGrid.RowHeight : 28.0;
        double scrollPx = (sv?.VerticalOffset ?? 0) * rowH;
        _dragStartPoint = pos;
        _dragCurrentX = pos.X;
        _dragCurrentY = pos.Y;
        _dragAnchorContentY = (pos.Y - viewport.Top) + scrollPx;
        _marqueeCtrlHeld = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        _marqueeShiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        _marqueeBaseIds = (_marqueeCtrlHeld || _marqueeShiftHeld)
            ? SelectedRows().Select(r => r.Id).ToHashSet()
            : new HashSet<int>();
    }

    private void Results_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStartPoint is not { } start || e.LeftButton != MouseButtonState.Pressed ||
            _stopped || IsScanning || _deleting || _index == null)
            return;

        Point pos = e.GetPosition(ResultsGrid);
        _dragCurrentX = pos.X;
        _dragCurrentY = pos.Y;

        if (!_isMarqueeSelecting)
        {
            if (Math.Abs(pos.X - start.X) < 5 && Math.Abs(pos.Y - start.Y) < 5) return;
            _isMarqueeSelecting = true;
            ResultsGrid.CaptureMouse();
            StartMarqueeScrollTimer();
        }

        UpdateMarqueeSelection(pos.X, pos.Y);
    }

    private void Results_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasMarquee = _isMarqueeSelecting;
        EndMarqueeSelection();
        if (wasMarquee) e.Handled = true;
    }

    private void Results_LostMouseCapture(object sender, MouseEventArgs e) => EndMarqueeSelection();

    private void StartMarqueeScrollTimer()
    {
        _marqueeScrollTimer?.Stop();
        _marqueeScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        _marqueeScrollTimer.Tick += (_, _) =>
        {
            if (!_isMarqueeSelecting || Mouse.LeftButton != MouseButtonState.Pressed)
            {
                EndMarqueeSelection();
                return;
            }
            Rect viewport = GetRowsViewport(out ScrollViewer? sv);
            if (sv == null) return;
            if (_dragCurrentY < viewport.Top && sv.VerticalOffset > 0)
            {
                sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset - 1));
                UpdateMarqueeSelection(_dragCurrentX, _dragCurrentY);
            }
            else if (_dragCurrentY > viewport.Bottom && sv.VerticalOffset < sv.ScrollableHeight)
            {
                sv.ScrollToVerticalOffset(Math.Min(sv.ScrollableHeight, sv.VerticalOffset + 1));
                UpdateMarqueeSelection(_dragCurrentX, _dragCurrentY);
            }
        };
        _marqueeScrollTimer.Start();
    }

    private void UpdateMarqueeSelection(double curX, double curY)
    {
        if (_dragStartPoint is not { } start) return;
        Rect viewport = GetRowsViewport(out ScrollViewer? sv);
        double rowH = ResultsGrid.RowHeight > 0 ? ResultsGrid.RowHeight : 28.0;
        double scrollPx = (sv?.VerticalOffset ?? 0) * rowH;

        double anchorY = _dragAnchorContentY - scrollPx + viewport.Top;
        double left = Math.Clamp(Math.Min(start.X, curX), viewport.Left, viewport.Right);
        double right = Math.Clamp(Math.Max(start.X, curX), viewport.Left, viewport.Right);
        double top = Math.Clamp(Math.Min(anchorY, curY), viewport.Top, viewport.Bottom);
        double bottom = Math.Clamp(Math.Max(anchorY, curY), viewport.Top, viewport.Bottom);

        Canvas.SetLeft(SelectionBox, left);
        Canvas.SetTop(SelectionBox, top);
        SelectionBox.Width = Math.Max(1, right - left);
        SelectionBox.Height = Math.Max(1, bottom - top);
        SelectionBox.Visibility = Visibility.Visible;

        double curContentY = (Math.Clamp(curY, viewport.Top, viewport.Bottom) - viewport.Top) + scrollPx;
        double minContentY = Math.Min(_dragAnchorContentY, curContentY);
        double maxContentY = Math.Max(_dragAnchorContentY, curContentY);
        var (first, last) = GetIntersectingRowRange(minContentY, maxContentY, rowH, ResultsGrid.Items.Count);

        var boxIds = new HashSet<int>();
        for (int i = first; i <= last; i++)
        {
            if (ResultsGrid.Items[i] is TableRow { IsLive: false } r) boxIds.Add(r.Id);
        }

        HashSet<int> targetIds;
        if (_marqueeCtrlHeld)
        {
            targetIds = new HashSet<int>(_marqueeBaseIds ?? []);
            targetIds.SymmetricExceptWith(boxIds);
        }
        else if (_marqueeShiftHeld)
        {
            targetIds = new HashSet<int>(_marqueeBaseIds ?? []);
            targetIds.UnionWith(boxIds);
        }
        else
        {
            targetIds = boxIds;
        }

        ApplySelectedIdSet(targetIds);
    }

    private void ApplySelectedIdSet(HashSet<int> targetIds)
    {
        var current = SelectedRows().Select(r => r.Id).ToHashSet();
        if (current.SetEquals(targetIds)) return;

        for (int i = ResultsGrid.SelectedItems.Count - 1; i >= 0; i--)
        {
            if (ResultsGrid.SelectedItems[i] is TableRow row && !targetIds.Contains(row.Id))
            {
                ResultsGrid.SelectedItems.RemoveAt(i);
            }
        }
        foreach (object? item in ResultsGrid.Items)
        {
            if (item is TableRow { IsLive: false } row && targetIds.Contains(row.Id) && !current.Contains(row.Id))
            {
                ResultsGrid.SelectedItems.Add(row);
            }
        }
    }

    private void EndMarqueeSelection()
    {
        _marqueeScrollTimer?.Stop();
        _marqueeScrollTimer = null;
        _dragStartPoint = null;
        _marqueeBaseIds = null;
        if (_isMarqueeSelecting)
        {
            _isMarqueeSelecting = false;
            if (ResultsGrid.IsMouseCaptured) ResultsGrid.ReleaseMouseCapture();
        }
        if (SelectionBox != null) SelectionBox.Visibility = Visibility.Collapsed;
    }

    private void Results_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _rightClickHandled = false;
        EndMarqueeSelection();
        if (_stopped || IsScanning || _deleting || _index == null) return;
        if (e.OriginalSource is not DependencyObject origin) return;
        if (FindAncestor<DataGridColumnHeader>(origin) != null || FindAncestor<ScrollBar>(origin) != null) return;

        if (ItemsControl.ContainerFromElement(ResultsGrid, origin) is DataGridRow { Item: TableRow { IsLive: false } row } container)
        {
            if (!container.IsSelected)
            {
                ResultsGrid.SelectedItems.Clear();
                ResultsGrid.SelectedItems.Add(row);
            }
            container.Focus();
            _rightClickHandled = true;
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
        {
            ResultsGrid.SelectedItems.Clear();
        }
        ResultsGrid.Focus();
        _rightClickHandled = ResultsGrid.Items.Count > 0;
        e.Handled = true;
    }

    private void Results_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_rightClickHandled) return;
        _rightClickHandled = false;
        e.Handled = true;
        OpenResultsContextMenu(e.OriginalSource as DependencyObject);
    }

    private void Results_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_stopped || IsScanning || _deleting || _index == null ||
            e.OriginalSource is DependencyObject d &&
            (FindAncestor<DataGridColumnHeader>(d) != null || FindAncestor<ScrollBar>(d) != null))
        {
            e.Handled = true;
            return;
        }

        var menu = BuildRowContextMenu();
        if (menu == null)
        {
            e.Handled = true;
            return;
        }

        ResultsGrid.ContextMenu = menu;
    }

    private void OpenResultsContextMenu(DependencyObject? origin)
    {
        if (_stopped || IsScanning || _deleting || _index == null) return;
        var menu = BuildRowContextMenu();
        if (menu == null) return;

        ResultsGrid.ContextMenu = menu;
        menu.PlacementTarget = origin is UIElement el ? el : ResultsGrid;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    internal ContextMenu? BuildRowContextMenu()
    {
        if (_index is not { } index) return null;
        var selected = SelectedRows();
        if (selected.Count == 0 && ResultsGrid.Items.Count == 0) return null;

        var menu = new ContextMenu { MinWidth = 195 };
        if (selected.Count == 1)
        {
            var single = selected[0];
            if (!single.IsVirtualRoot)
                AddItem(L("Open in Explorer", "Открыть в Проводнике"), () => OpenExplorer(single.Id), isBold: true);
            if (single.Flat)
                AddItem(L("Show in tree", "Показать в дереве"), () => RevealInTree(single));
            if (single.CanExpand)
                AddItem(_expanded.Contains(single.Id) ? L("Collapse", "Свернуть") : L("Expand", "Раскрыть"), () => ToggleRow(single));
            if (!single.IsVirtualRoot)
                AddItem(L("Properties", "Свойства"), () => OpenProperties(single.Id));
            menu.Items.Add(new Separator());
        }

        if (selected.Count > 0)
        {
            string copyLabel = selected.Count == 1 && !selected[0].IsVirtualRoot
                ? L("Copy path", "Копировать путь")
                : L($"Copy paths ({(selected.Count == 1 && selected[0].IsVirtualRoot ? index.Summary.Roots!.Count : selected.Count)})",
                    $"Копировать пути ({(selected.Count == 1 && selected[0].IsVirtualRoot ? index.Summary.Roots!.Count : selected.Count)})");
            AddItem(copyLabel, () => CopySelectedPaths(selected));
        }

        if (ResultsGrid.Items.Count > 0)
        {
            AddItem(L("Select all (Ctrl+A)", "Выбрать всё (Ctrl+A)"), SelectAllRows);
        }

        if (selected.Count > 0)
        {
            AddItem(L("Clear selection", "Снять выделение"), () => ResultsGrid.SelectedItems.Clear());
            menu.Items.Add(new Separator());

            var deletable = GetDeletableTopLevelIds(index, selected);
            bool permanentDelete = deletable.Any(id => LacksRecycleBin(index.FullPath(id)));
            string deleteLabel = permanentDelete
                ? (deletable.Count <= 1
                    ? L("Delete permanently", "Удалить безвозвратно")
                    : L($"Delete {deletable.Count} items permanently", $"Удалить безвозвратно ({deletable.Count})"))
                : (deletable.Count <= 1
                    ? L("Move to Recycle Bin", "Удалить в Корзину")
                    : L($"Move {deletable.Count} items to Recycle Bin", $"Удалить в Корзину ({deletable.Count})"));
            var deleteItem = AddItem(deleteLabel, () => _ = DeleteSelectedAsync());
            deleteItem.IsEnabled = deletable.Count > 0 && !_deleting && !IsScanning;
        }

        return menu.Items.Count > 0 ? menu : null;

        MenuItem AddItem(string header, Action onClick, bool isBold = false)
        {
            var item = new MenuItem { Header = header, FontWeight = isBold ? FontWeights.SemiBold : FontWeights.Normal };
            item.Click += (_, _) => onClick();
            menu.Items.Add(item);
            return item;
        }
    }

    private void SelectAllRows()
    {
        if (_stopped || IsScanning) return;
        ResultsGrid.SelectAll();
    }

    private void CopySelectedPaths(IReadOnlyList<TableRow> selected)
    {
        if (selected.Count == 0 || _index is not { } index) return;
        var paths = new List<string>();
        foreach (var row in selected)
        {
            if (row.IsVirtualRoot && index.Summary.Roots is { Count: > 0 } roots) paths.AddRange(roots);
            else paths.Add(index.FullPath(row.Id));
        }
        string text = string.Join(Environment.NewLine, paths.Distinct(StringComparer.OrdinalIgnoreCase));
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                _showingSelectionStatus = false;
                ReportStatus(selected.Count == 1
                    ? L("Path copied to clipboard.", "Путь скопирован в буфер обмена.")
                    : L($"Copied {selected.Count} paths to clipboard.", $"Скопировано путей: {selected.Count}."));
                return;
            }
            catch (COMException)
            {
                Thread.Sleep(25);
            }
        }
        ReportStatus(L("Clipboard is busy. Try copying again.", "Буфер обмена занят. Попробуйте ещё раз."));
    }

    internal static bool IsProtectedPath(string path, int entryId)
    {
        if (entryId == 0) return true;
        string normalized;
        try { normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return true; }

        string rootDir = Path.GetPathRoot(normalized) ?? "";
        string root = Path.TrimEndingDirectorySeparator(rootDir);
        if (normalized.Length <= 2 || string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
            return true;

        static bool IsSameOrChild(string candidate, string protectedBase)
        {
            if (string.IsNullOrEmpty(protectedBase)) return false;
            return string.Equals(candidate, protectedBase, StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(protectedBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        string windowsDir = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        string systemDir = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.System));
        string programFiles = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string programFilesX86 = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        string programData = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        string userProfile = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string? usersRoot = string.IsNullOrEmpty(userProfile) ? null : Path.GetDirectoryName(userProfile);

        string[] protectedExact =
        [
            windowsDir,
            programFiles,
            programFilesX86,
            programData,
            userProfile,
            usersRoot ?? ""
        ];
        foreach (string p in protectedExact)
        {
            if (!string.IsNullOrEmpty(p) && string.Equals(normalized, p, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        string[] protectedSubtrees =
        [
            systemDir,
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "SysWOW64"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "WinSxS"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "Boot"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "servicing"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "System"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "SystemApps"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "SystemResources"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "Fonts"),
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "INF"),
            string.IsNullOrEmpty(programFiles) ? "" : Path.Combine(programFiles, "WindowsApps"),
            string.IsNullOrEmpty(programData) ? "" : Path.Combine(programData, "Microsoft", "Windows"),
            Path.Combine(rootDir, "Recovery"),
            Path.Combine(rootDir, "Boot"),
            Path.Combine(rootDir, "EFI"),
            Path.Combine(rootDir, "System Volume Information"),
            Path.Combine(rootDir, "$Recycle.Bin")
        ];
        foreach (string sub in protectedSubtrees)
        {
            if (IsSameOrChild(normalized, sub)) return true;
        }

        if (!string.IsNullOrEmpty(windowsDir) &&
            string.Equals(Path.GetDirectoryName(normalized), windowsDir, StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(normalized))
        {
            string ext = Path.GetExtension(normalized);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".ini", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dat", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".sys", StringComparison.OrdinalIgnoreCase) ||
                File.Exists(normalized))
            {
                return true;
            }
        }

        string fileName = Path.GetFileName(normalized);
        if (string.Equals(Path.GetDirectoryName(normalized), rootDir, StringComparison.OrdinalIgnoreCase) &&
            (fileName.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("bootmgr", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("BOOTNXT", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(Environment.ProcessPath) &&
            string.Equals(normalized, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ProcessPath)), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// True when the path is on a drive without a Windows Recycle Bin (removable or network),
    /// so a "move to Recycle Bin" request would delete the item permanently.
    /// </summary>
    internal static bool LacksRecycleBin(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            var type = new DriveInfo(root).DriveType;
            return type is DriveType.Removable or DriveType.Network;
        }
        catch
        {
            return false;
        }
    }

    private static List<int> GetDeletableTopLevelIds(DiskScanIndex index, IReadOnlyList<TableRow> selected)
    {
        var topLevel = DiskScanResults.FilterTopLevelIds(index, selected.Where(r => !r.IsLive).Select(r => r.Id));
        return topLevel.Where(id => !IsProtectedPath(index.FullPath(id), id)).ToList();
    }

    internal async Task DeleteSelectedAsync()
    {
        if (_stopped || _deleting || IsScanning || _index is not { } index) return;
        var selected = SelectedRows();
        if (selected.Count == 0) return;

        var deletableIds = GetDeletableTopLevelIds(index, selected);
        if (deletableIds.Count == 0)
        {
            ReportStatus(L("The selected root or system folder cannot be deleted.", "Корневую или системную папку нельзя удалить."));
            return;
        }

        long bytes = DiskScanResults.SumLogicalBytes(index, deletableIds);
        bool permanent = deletableIds.Any(id => LacksRecycleBin(index.FullPath(id)));
        if (ShowConfirmDialogAsync != null)
        {
            string title = permanent
                ? L("Delete permanently", "Безвозвратное удаление")
                : L("Move to Recycle Bin", "Удаление в Корзину");
            string details = deletableIds.Count == 1
                ? index.FullPath(deletableIds[0])
                : string.Join("\n", deletableIds.Take(3).Select(id => "• " + index[id].Name)) +
                  (deletableIds.Count > 3 ? L($"\n…and {deletableIds.Count - 3} more", $"\n…и ещё {deletableIds.Count - 3}") : "");
            string msg = permanent
                ? L(
                    $"{deletableIds.Count} item(s) ({StorageService.FormatBytes(bytes)}) are on a removable or network drive that has no Recycle Bin. They will be deleted PERMANENTLY and cannot be restored.\n\n{details}",
                    $"Выбранные объекты ({deletableIds.Count} шт., {StorageService.FormatBytes(bytes)}) находятся на съёмном или сетевом диске, где нет Корзины. Они будут удалены БЕЗВОЗВРАТНО, восстановить их будет нельзя.\n\n{details}")
                : L(
                    $"Move {deletableIds.Count} item(s) ({StorageService.FormatBytes(bytes)}) to the Windows Recycle Bin?\n\n{details}",
                    $"Переместить выбранные объекты ({deletableIds.Count} шт., {StorageService.FormatBytes(bytes)}) в Корзину Windows?\n\n{details}");

            string confirmText = permanent
                ? L("Delete permanently", "Удалить безвозвратно")
                : L("Move to Recycle Bin", "В Корзину");
            bool confirmed = await ShowConfirmDialogAsync(title, msg, confirmText, L("Cancel", "Отмена"), "IconTrash");
            if (!confirmed || _stopped || IsScanning) return;
        }

        _deleting = true;
        UpdateControls();
        try
        {
            ReportStatus(permanent
                ? L($"Deleting {deletableIds.Count} item(s)…", $"Удаление ({deletableIds.Count})…")
                : L($"Moving {deletableIds.Count} item(s) to Recycle Bin…", $"Перемещение в Корзину ({deletableIds.Count})…"));
            var targets = deletableIds.Select(id => (Id: id, Path: index.FullPath(id), IsDir: index[id].IsDirectory)).ToList();

            var deletedIds = await Task.Run(() =>
            {
                var removed = new HashSet<int>();
                foreach (var item in targets)
                {
                    if (_stopped) break;
                    try
                    {
                        if (_recyclePath(item.Path, item.IsDir)) removed.Add(item.Id);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Recycle failed for '{item.Path}': {ex.Message}");
                    }
                }
                return removed;
            });

            if (_stopped) return;

            if (deletedIds.Count > 0 && ReferenceEquals(_index, index))
            {
                _index = index.WithoutDeleted(deletedIds, out var remap);
                _growth = null;
                var nextExpanded = new HashSet<int>([0]);
                foreach (int id in _expanded)
                {
                    if (remap.TryGetValue(id, out int mapped)) nextExpanded.Add(mapped);
                }
                _expanded.Clear();
                foreach (int id in nextExpanded) _expanded.Add(id);

                ResultsGrid.SelectedItems.Clear();
                await RefreshResultsAsync();
                OnDiskChanged?.Invoke();
            }

            int failed = deletableIds.Count - deletedIds.Count;
            _showingSelectionStatus = false;
            if (deletedIds.Count == 0)
            {
                ReportStatus(permanent
                    ? L("Could not delete selected items (in use or Administrator rights required).",
                        "Не удалось удалить выбранные объекты (заняты или нужны права администратора).")
                    : L("Could not move selected items to Recycle Bin (in use or Administrator rights required).",
                        "Не удалось удалить выбранные объекты в Корзину (заняты или нужны права администратора)."));
            }
            else if (failed > 0)
            {
                ReportStatus(permanent
                    ? L($"Deleted {deletedIds.Count} item(s) permanently; skipped {failed} (locked or protected).",
                        $"Удалено безвозвратно: {deletedIds.Count}, пропущено: {failed} (заняты или защищены).")
                    : L($"Moved {deletedIds.Count} item(s) to Recycle Bin; skipped {failed} (locked or protected).",
                        $"Перемещено в Корзину: {deletedIds.Count}, пропущено: {failed} (заняты или защищены)."));
            }
            else
            {
                ReportStatus(permanent
                    ? L($"Deleted {deletedIds.Count} item(s) permanently.",
                        $"Удалено безвозвратно: {deletedIds.Count}.")
                    : L($"Moved {deletedIds.Count} item(s) to Recycle Bin.",
                        $"Перемещено в Корзину: {deletedIds.Count}."));
            }
        }
        finally
        {
            _deleting = false;
            if (!_stopped) UpdateControls();
        }
    }

    private static bool RecyclePathDefault(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            if (!Directory.Exists(path)) return true;
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        else
        {
            if (!File.Exists(path)) return true;
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        return !File.Exists(path) && !Directory.Exists(path);
    }

    private void OpenProperties(int id)
    {
        if (_index is not { } index) return;
        try
        {
            string path = index.FullPath(id);
            var owner = Window.GetWindow(this);
            var info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = 0x0000000C, // SEE_MASK_INVOKEIDLIST
                hwnd = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero,
                lpVerb = "properties",
                lpFile = path,
                nShow = 5
            };
            if (!ShellExecuteEx(ref info))
                ReportStatus(L("Could not open Windows Properties.", "Не удалось открыть свойства файла."));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Properties dialog failed: {ex.Message}");
            ReportStatus(L("Could not open Windows Properties.", "Не удалось открыть свойства файла."));
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root == null) return null;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private void ToggleRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TableRow { IsLive: false } row })
        {
            ResultsGrid.SelectedItem = row;
            ToggleRow(row);
        }
    }

    private void ToggleRow(TableRow row)
    {
        if (row.IsLive || !row.CanExpand) return;
        if (!_expanded.Add(row.Id)) _expanded.Remove(row.Id);
        _ = RefreshResultsAsync(row.Id);
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is TableRow { IsLive: false } row) RevealInTree(row);
    }

    private void RevealInTree(TableRow row)
    {
        if (row.IsLive || _index is not { } index) return;
        for (int id = row.Entry.ParentId; id >= 0; id = index[id].ParentId) _expanded.Add(id);
        _mode = DiskScanMode.Tree;
        ClearSearchText();
        UpdateControls();
        _ = RefreshResultsAsync(row.Id);
    }

    private void ClearSearchText()
    {
        _settingSearchText = true;
        try { SearchBox.Clear(); }
        finally { _settingSearchText = false; }
    }

    private void ActivateRow(TableRow row)
    {
        if (row.IsLive) return;
        if (row.Flat) RevealInTree(row);
        else if (row.CanExpand) ToggleRow(row);
        else if (!row.IsVirtualRoot) OpenExplorer(row.Id);
    }

    private void Results_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject origin ||
            ItemsControl.ContainerFromElement(ResultsGrid, origin) is not DataGridRow { Item: TableRow { IsLive: false } row }) return;
        ActivateRow(row);
        e.Handled = true;
    }

    private void Results_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_isMarqueeSelecting)
            {
                EndMarqueeSelection();
                e.Handled = true;
                return;
            }
            if (ResultsGrid.SelectedItems.Count > 0)
            {
                ResultsGrid.SelectedItems.Clear();
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Delete && SelectedRows().Count > 0)
        {
            _ = DeleteSelectedAsync();
            e.Handled = true;
            return;
        }
        if (SelectedRows().Count != 1 || ResultsGrid.SelectedItem is not TableRow { IsLive: false } row) return;
        if (e.Key == Key.Right && row.CanExpand && !_expanded.Contains(row.Id) ||
            e.Key == Key.Left && row.CanExpand && _expanded.Contains(row.Id))
        {
            ToggleRow(row);
            e.Handled = true;
        }
        else if (e.Key == Key.Left && _mode == DiskScanMode.Tree && SearchBox.Text.Trim().Length == 0 && row.Id != 0)
        {
            _ = RefreshResultsAsync(row.Entry.ParentId);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ActivateRow(row);
            e.Handled = true;
        }
    }

    private void Explorer_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is TableRow { IsLive: false, IsVirtualRoot: false } row) OpenExplorer(row.Id);
    }

    private void OpenExplorer(int id)
    {
        if (_index is not { } index) return;
        try
        {
            string path = index.FullPath(id);
            if (index[id].IsDirectory)
            {
                using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else
            {
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                using var process = Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not open location: {ex.Message}");
            ReportStatus(L("Could not open this location in Explorer.", "Не удалось открыть путь в Проводнике."));
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_stopped || _exporting || _index is not { } index) return;
        _exporting = true;
        UpdateControls();
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = L("Export disk scan", "Экспорт анализа диска"), Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv",
                InitialDirectory = @"D:\", FileName = $"CoreSpectre-disk-{index.Summary.CapturedUtc:yyyyMMdd-HHmmss}.csv"
            };
            var owner = Window.GetWindow(this);
            if ((owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true || _stopped) return;
            var token = _lifetime.Token;
            bool english = LocalizationService.IsEnglish;
            string file = dialog.FileName;
            await Task.Run(() => DiskScanResults.ExportCsv(index, _growth, file, english, token), token);
            ReportStatus(L("CSV exported: ", "CSV сохранён: ") + file);
        }
        catch (OperationCanceledException) when (_stopped) { }
        catch (Exception ex)
        {
            Logger.Warn($"CSV export failed: {ex.Message}");
            ReportStatus(L("Could not export CSV. Select a writable path on D:.", "Не удалось экспортировать CSV. Выберите доступную папку на D:."));
        }
        finally
        {
            _exporting = false;
            if (!_stopped) UpdateControls();
        }
    }

    private sealed class TableRow
    {
        private readonly DiskScanIndex? _index;
        private readonly DiskResultRow _row;
        private readonly bool _tree;
        private readonly bool _expanded;
        private readonly DiskLiveEntry? _live;
        private readonly long _liveTotalBytes;

        public TableRow(DiskScanIndex index, DiskResultRow row, bool tree, bool expanded)
        {
            _index = index;
            _row = row;
            _tree = tree;
            _expanded = expanded;
        }

        public TableRow(DiskLiveEntry live, long liveTotalBytes)
        {
            _live = live;
            _liveTotalBytes = liveTotalBytes;
        }

        public bool IsLive => _live.HasValue;
        public bool IsVirtualRoot => !IsLive && Id == 0 && _index!.IsMultiRoot;
        public bool IsDirectory => _live is { } l ? l.IsDirectory : Entry.IsDirectory;
        public Visibility FolderIconVisibility => IsDirectory ? Visibility.Visible : Visibility.Collapsed;
        public int Id => _row.Id;
        public DiskScanEntry Entry => _index![_row.Id];
        public bool Flat => !_tree;
        public bool CanExpand => !IsLive && _tree && _index!.HasChildren(Id);
        public Visibility ToggleVisibility => IsLive || !_tree ? Visibility.Collapsed : CanExpand ? Visibility.Visible : Visibility.Hidden;
        public Thickness Indent => new(!IsLive && _tree ? Math.Min(_row.Depth, 20) * 13 : 4, 0, 4, 0);
        public int Angle => _expanded ? 0 : -90;
        public string ToggleLabel => IsLive ? "" : (_expanded ? L("Collapse ", "Свернуть ") : L("Expand ", "Раскрыть ")) + Name;
        public string Name => _live is { } l ? l.Name : Entry.Name;
        public string Path => _live is { } l ? l.Name : _index!.FullPath(Id);
        public string FolderPath => _live is not null ? "" :
            (Entry.ParentId < 0 ? Path :
            (Entry.ParentId == 0 && _index!.IsMultiRoot ? (System.IO.Path.GetDirectoryName(Path) ?? Path) : _index!.FullPath(Entry.ParentId)));
        private bool Excluded => !IsLive && (Entry.Flags & DiskEntryFlags.Excluded) != 0;
        private bool Incomplete => !IsLive && (Entry.Flags & DiskEntryFlags.Incomplete) != 0;
        private bool UnknownAllocation => !IsLive && (Entry.Flags & DiskEntryFlags.UnknownAllocation) != 0;

        public string Logical => _live is { } l
            ? StorageService.FormatBytes(l.LogicalBytes)
            : Excluded ? "—" : (Incomplete ? "≥ " : "") + StorageService.FormatBytes(Entry.LogicalBytes);

        public string Growth => !IsLive && _row.Increase is { } inc ? "+" + StorageService.FormatBytes(inc) : "";

        public string Allocated => _live is { } l
            ? StorageService.FormatBytes(l.AllocatedBytes)
            : Excluded || (!Entry.IsDirectory && UnknownAllocation) ? "—" :
                (Incomplete || UnknownAllocation ? "≥ " : "") + StorageService.FormatBytes(Entry.AllocatedBytes);

        public string Files => _live is { } l
            ? l.FileCount.ToString("N0")
            : Excluded ? "—" : (Incomplete ? "≥ " : "") + Entry.FileCount.ToString("N0");

        public string Share
        {
            get
            {
                if (_live is { } l)
                {
                    string pct = _liveTotalBytes > 0 ? $"{(double)l.LogicalBytes / _liveTotalBytes * 100:0.#}%" : "";
                    return l.IsDone ? (pct.Length > 0 ? pct : L("done", "готово")) : (pct.Length > 0 ? $"{pct} …" : "…");
                }
                if (Excluded) return "—";
                long total = Id == 0 ? Entry.LogicalBytes : _index![Entry.ParentId].LogicalBytes;
                if (total <= 0) return "—";
                string pctDone = $"{DiskScanResults.Share(_index!, Id) * 100:0.#}%";
                return Incomplete || (Id != 0 && (_index![Entry.ParentId].Flags & DiskEntryFlags.Incomplete) != 0) ? "~" + pctDone : pctDone;
            }
        }

        public string Details => _live is { } l
            ? $"{l.Name} ({(l.IsDone ? L("scanned", "просканировано") : L("scanning…", "сканируется…"))})"
            : (IsVirtualRoot ? string.Join(Environment.NewLine, _index!.Summary.Roots!) : Path) + (Excluded ? L("\nSkipped link or offline entry", "\nПропущена ссылка или офлайн-объект")
                : Incomplete ? L("\nIncomplete scan", "\nНеполные данные")
                : UnknownAllocation ? L("\nAllocation could not be measured", "\nРазмер на диске не удалось измерить")
                : (Entry.Flags & DiskEntryFlags.HardLinkCounted) != 0 ? L("\nAllocation already counted under another link", "\nРазмер на диске уже учтён у другой ссылки") : "");
    }
}
