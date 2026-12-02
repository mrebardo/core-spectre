using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using CoreSpectre.Services;
using Microsoft.Win32;

namespace CoreSpectre.Views;

public partial class DiskAnalysisView : UserControl
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<string, bool, IProgress<DiskScanProgress>, CancellationToken, Task<DiskScanRunResult>> _scanDisk;
    private readonly HashSet<int> _expanded = [0];
    private string _driveRoot = @"C:\";
    private string? _folder;
    private DiskScanIndex? _index;
    private DiskScanMode _mode;
    private DiskScanSort _sort = DiskScanSort.Logical;
    private bool _descending = true;
    private bool _exporting;
    private bool _stopped;
    private bool _settingSearchText;
    private CancellationTokenSource? _scanCts, _rowsCts;

    internal Func<bool>? CanStartScan { get; set; }
    internal event Action<string>? OnStatusChanged;
    internal bool IsScanning => _scanCts != null;
    private string Target => _folder ?? _driveRoot;

    public DiskAnalysisView() : this(StorageService.ScanDiskAsync) { }

    internal DiskAnalysisView(Func<string, bool, IProgress<DiskScanProgress>, CancellationToken, Task<DiskScanRunResult>> scanDisk)
    {
        _scanDisk = scanDisk;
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
        if (_folder == null) ResetResult();
    }

    internal void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    internal void ApplyLanguage()
    {
        ScanButton.Content = L("Scan", "Сканировать");
        FolderButton.Content = L("Select folder…", "Выбрать папку…");
        StopButton.Content = L("Stop", "Остановить");
        TreeButton.Content = L("Tree", "Дерево");
        LargestButton.Content = L("Largest files", "Крупнейшие файлы");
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
        AllocatedColumn.Header = L("On disk", "На диске");
        FilesColumn.Header = L("Files", "Файлов");
        ShareColumn.Header = L("% parent", "Доля, %");
        AutomationProperties.SetName(ResultsGrid, L("Disk analysis results", "Результаты анализа диска"));
        ExportButton.ToolTip = L("Export the entire scan to D:", "Экспортировать весь замер на D:");
        LargestButton.ToolTip = L("The 100 largest matching files by logical size", "100 крупнейших файлов по логическому размеру с учётом поиска");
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
        ResultsGrid.ItemsSource = null;
        string target = Target;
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
            var result = await _scanDisk(target, LocalizationService.IsEnglish, progress, cts.Token);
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
            var dialog = new OpenFolderDialog { Title = L("Choose a local folder", "Выбрать локальную папку"), InitialDirectory = Target };
            var owner = Window.GetWindow(this);
            if ((owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;
            SelectFolder(dialog.FolderName);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ReportStatus(L("This folder cannot be scanned.", "Эту папку нельзя просканировать."));
        }
    }

    internal void SelectFolder(string path)
    {
        string folder = DiskAnalysisService.NormalizeLocalPath(path);
        if (new DriveInfo(Path.GetPathRoot(folder)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException(L("Choose a local drive.", "Выберите локальный диск."));
        _folder = folder;
        ResetResult();
        ReportStatus(L("Selected folder: ", "Выбрана папка: ") + folder);
    }

    private void Drive_Click(object sender, RoutedEventArgs e)
    {
        _folder = null;
        ResetResult();
        ReportStatus(L("Selected drive: ", "Выбран диск: ") + _driveRoot);
    }

    private void ResetResult()
    {
        _scanCts?.Cancel();
        _rowsCts?.Cancel();
        _index = null;
        _mode = DiskScanMode.Tree;
        UpdateControls();
        ResultsGrid.ItemsSource = null;
    }

    private void UpdateControls()
    {
        bool hasResult = _index != null;
        ScanButton.ToolTip = Target;
        AutomationProperties.SetHelpText(ScanButton, Target);
        DriveButton.Content = L($"Whole drive ({_driveRoot[..2]})", $"Весь диск ({_driveRoot[..2]})");
        FolderButton.ToolTip = _folder;
        ScanButton.IsEnabled = !IsScanning;
        FolderButton.IsEnabled = !IsScanning;
        DriveButton.IsEnabled = !IsScanning && _folder != null;
        StopButton.Visibility = IsScanning ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = _scanCts?.IsCancellationRequested == false;
        ResultTools.Visibility = hasResult ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = hasResult && !_exporting;
        ExplorerButton.IsEnabled = hasResult && ResultsGrid.SelectedItem is TableRow { IsLive: false };
        foreach (Button button in new[] { TreeButton, LargestButton })
        {
            button.IsEnabled = hasResult;
            button.SetResourceReference(StyleProperty, button.Tag?.ToString() == _mode.ToString() ? "BtnPrimaryWhite" : "BtnPill");
        }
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
        if (mode is not (DiskScanMode.Tree or DiskScanMode.Largest) || mode == _mode) return;
        _mode = mode;
        if (!keepQuery) ClearSearchText();
        _sort = DiskScanSort.Logical;
        _descending = true;
        UpdateControls();
        _ = RefreshResultsAsync(debounce: keepQuery, reportResult: true);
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
        select ??= (ResultsGrid.SelectedItem as TableRow)?.Id;
        try
        {
            if (debounce) await Task.Delay(150, cts.Token);
            var rows = await Task.Run(() => DiskScanResults.Query(index, mode, sort, descending, search, expanded, null, cts.Token)
                .Select(row => new TableRow(index, row, mode == DiskScanMode.Tree && search.Length == 0, expanded.Contains(row.Id))).ToList(), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            ResultsGrid.ItemsSource = rows;
            ResultsGrid.SelectedItem = rows.Find(row => row.Id == select) ?? rows.FirstOrDefault();
            if (ResultsGrid.SelectedItem is { } item) ResultsGrid.ScrollIntoView(item);
            UpdateSearchControls();
            if (reportResult && search.Length != 0)
                ReportStatus(rows.Count == 0 ? L("No matches.", "Ничего не найдено.") : L($"Matches: {rows.Count:N0}", $"Найдено: {rows.Count:N0}"));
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
        bool flat = hasQuery || _mode == DiskScanMode.Largest;
        FindButton.IsEnabled = hasQuery && !IsScanning && !_stopped;
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LocationColumn.Visibility = flat ? Visibility.Visible : Visibility.Collapsed;
        RevealButton.Visibility = flat ? Visibility.Visible : Visibility.Collapsed;
        RevealButton.IsEnabled = ResultsGrid.SelectedItem is TableRow { IsLive: false };
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingSearchText || !IsInitialized) return;
        if (_mode != DiskScanMode.Tree && !string.IsNullOrWhiteSpace(SearchBox.Text))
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

    private void Results_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        bool ready = _index != null && ResultsGrid.SelectedItem is TableRow { IsLive: false };
        ExplorerButton.IsEnabled = ready;
        RevealButton.IsEnabled = ready;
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
        else OpenExplorer(row.Id);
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
        if (ResultsGrid.SelectedItem is not TableRow { IsLive: false } row) return;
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
        if (ResultsGrid.SelectedItem is TableRow { IsLive: false } row) OpenExplorer(row.Id);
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
            await Task.Run(() => DiskScanResults.ExportCsv(index, null, file, english, token), token);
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
        public string FolderPath => _live is not null ? "" : (Entry.ParentId < 0 ? Path : _index!.FullPath(Entry.ParentId));
        private bool Excluded => !IsLive && (Entry.Flags & DiskEntryFlags.Excluded) != 0;
        private bool Incomplete => !IsLive && (Entry.Flags & DiskEntryFlags.Incomplete) != 0;
        private bool UnknownAllocation => !IsLive && (Entry.Flags & DiskEntryFlags.UnknownAllocation) != 0;

        public string Logical => _live is { } l
            ? StorageService.FormatBytes(l.LogicalBytes)
            : Excluded ? "—" : (Incomplete ? "≥ " : "") + StorageService.FormatBytes(Entry.LogicalBytes);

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
            : Path + (Excluded ? L("\nSkipped link or offline entry", "\nПропущена ссылка или офлайн-объект")
                : Incomplete ? L("\nIncomplete scan", "\nНеполные данные")
                : UnknownAllocation ? L("\nAllocation could not be measured", "\nРазмер на диске не удалось измерить")
                : (Entry.Flags & DiskEntryFlags.HardLinkCounted) != 0 ? L("\nAllocation already counted under another link", "\nРазмер на диске уже учтён у другой ссылки") : "");
    }
}
