using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CoreSpectre.Services;
using CoreSpectre.Views;
using Xunit;

namespace CoreSpectre.Tests;

[Collection("Settings files")]
public class UiLoadingTests
{
    [Fact]
    public void App_Resources_And_Windows_Load_Without_Exceptions()
    {
        string isolatedSettingsPath = Path.Combine(AppContext.BaseDirectory, $"test_settings_{Guid.NewGuid():N}.json");
        SettingsPersistenceService.SettingsPathOverride = isolatedSettingsPath;
        string? failureDetails = null;

        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current == null)
                {
                    var app = new App();
                    app.InitializeComponent();
                }

                var mainWindow = new MainWindow();

                // Test all tabs
                for (int i = 0; i < 5; i++)
                {
                    mainWindow.HighlightTab(i);
                }

                // Test instantiation of all standalone views
                var overview = new OverviewView();
                Assert.Null(overview.FindName("DashDiskDRow"));
                overview.UpdateMetrics(10, "CPU", 40, 3.2, 8.0, "C", 11.14, 55.89, "Waiting", "Idle", "Healthy", "OK");
                Assert.Contains($"{11.14:0.00}", overview.DashDiskCVal.Text);
                Assert.Contains($"{11.14:0.00}", overview.DashDiskCSub.Text);
                Assert.Contains($"{55.89:0.00}", overview.DashDiskCSub.Text);
                _ = new PurgeView();
                var storage = new StorageView();
                Assert.Null(storage.FindName("BtnStorageOptions"));
                Assert.Null(storage.DiskAnalyzer.FindName("MapButton"));
                Assert.NotNull(storage.DiskAnalyzer.FindName("GrowthButton"));
                Assert.NotNull(storage.DiskAnalyzer.FindName("GrowthBaselineButton"));

                storage.ApplyLanguage("RU");
                foreach (double width in new[] { 644.0, 1164.0 })
                {
                    var size = new Size(width, 550);
                    storage.Measure(size);
                    storage.Arrange(new Rect(size));
                    storage.UpdateLayout();
                    var edge = storage.CleanTargetsTitle.TranslatePoint(new Point(storage.CleanTargetsTitle.ActualWidth, 0), storage);
                    var arrow = storage.BtnDiskAnalysis.TranslatePoint(new Point(), storage);
                    Assert.True(storage.CleanTargetsTitle.ActualWidth > 0);
                    Assert.InRange(arrow.X - edge.X, 0, 6);
                }
                storage.BtnDiskAnalysis.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var sectionMenu = Assert.IsType<ContextMenu>(storage.BtnDiskAnalysis.ContextMenu);
                Assert.Same(storage.BtnDiskAnalysis, sectionMenu.PlacementTarget);
                Assert.Equal(PlacementMode.Bottom, sectionMenu.Placement);
                Assert.Equal(Visibility.Visible, storage.CleanupWorkspace.Visibility);
                Assert.Equal(Visibility.Collapsed, storage.AnalyzerWorkspace.Visibility);
                Assert.Equal("Temp: Все", storage.TxtTempAgeFilter.Text);
                Assert.Equal("Сорт: Размер ↓", storage.TxtSortTargets.Text);
                var targets = new[] { new CleanTargetItem("user_temp", "Test", @"D:\Temp", "1 KB", 1024, false) };
                storage.CleanTargetsList.ItemsSource = targets;
                var analyzerChoice = Assert.IsType<MenuItem>(sectionMenu.Items[1]);
                Assert.Equal("Анализ диска", analyzerChoice.Header);
                analyzerChoice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(Visibility.Visible, storage.AnalyzerWorkspace.Visibility);
                Assert.Equal(Visibility.Collapsed, storage.CleanupWorkspace.Visibility);
                Assert.False(storage.DiskAnalyzer.IsScanning);

                var storageSettings = new UserSettingsModel();
                storage.BindSettings(storageSettings, () => { });
                string? forwardedStatus = null;
                storage.OnStatusChanged += msg => forwardedStatus = msg;
                string sampleFolder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
                storage.DiskAnalyzer.SelectFolder(sampleFolder);
                Assert.Contains(Path.GetFileName(sampleFolder), forwardedStatus);
                storage.ApplyLanguage("RU");
                Assert.Equal("Сканировать", storage.DiskAnalyzer.ScanButton.Content);
                Assert.StartsWith("Весь диск", storage.DiskAnalyzer.DriveButton.Content?.ToString());
                // Verify primary scan buttons share a single horizontal row
                var wideSize = new Size(1164, 550);
                storage.Measure(wideSize);
                storage.Arrange(new Rect(wideSize));
                storage.UpdateLayout();
                var scanPos = storage.DiskAnalyzer.ScanButton.TranslatePoint(new Point(), storage.DiskAnalyzer);
                var drivePos = storage.DiskAnalyzer.DriveButton.TranslatePoint(new Point(), storage.DiskAnalyzer);
                Assert.Equal(scanPos.Y, drivePos.Y, 1);
                var caretX = storage.DiskAnalyzer.SearchBox.GetRectFromCharacterIndex(0).Left;
                var phX = storage.DiskAnalyzer.SearchPlaceholder.TranslatePoint(new Point(), storage.DiskAnalyzer.SearchBox).X;
                Assert.True(phX >= caretX, $"Placeholder X ({phX}) overlapped caret X ({caretX})");
                storage.AnalyzerSectionButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var cleanupChoice = Assert.IsType<MenuItem>(storage.AnalyzerSectionButton.ContextMenu.Items[0]);
                Assert.Equal("Области безопасной очистки", cleanupChoice.Header);
                cleanupChoice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(Visibility.Visible, storage.CleanupWorkspace.Visibility);
                Assert.Equal(Visibility.Collapsed, storage.AnalyzerWorkspace.Visibility);
                Assert.Equal(1, Grid.GetColumnSpan(storage.CleanupPane));
                Assert.Same(targets, storage.CleanTargetsList.ItemsSource);
                Assert.Equal(Visibility.Visible, storage.StorageConsole.Visibility);
                Assert.Equal(Visibility.Visible, storage.CleanupActions.Visibility);
                storage.ApplyLanguage("EN");
                storage.StopAutoScan();
                _ = new GamesView();
                _ = new SettingsView();
                var hud = new TelemetryHudWindow();
                hud.ApplyLocalizationAndTheme();
                hud.ApplySnapshot(new TelemetrySnapshot(
                    CpuLoadPercent: 12.5,
                    RamUsedPercent: 45.0,
                    RamUsedBytes: 4L * 1024 * 1024 * 1024,
                    RamTotalBytes: 16L * 1024 * 1024 * 1024,
                    SystemDriveLetter: "C",
                    DiskCFreeGb: 50,
                    DiskCTotalGb: 100,
                    DataDriveLetter: "D",
                    DiskDFreeGb: 100,
                    DiskDTotalGb: 200,
                    HasSecondaryDataDrive: true,
                    IsGameRunning: false,
                    ActiveGameName: "",
                    GpuLoadPercent: 20,
                    GpuTempCelsius: 55,
                    CpuHistory: new[] { 12.5 },
                    RamHistory: new[] { 45.0 }));
                hud.Close();

                // Test theme switching (Light and Dark)
                var currentApp = Application.Current;
                Assert.NotNull(currentApp);
                foreach (bool isLight in new[] { true, false })
                {
                    mainWindow.SetTheme(isLight);
                    var scrollbar = new ScrollBar
                    {
                        Style = (Style)currentApp.FindResource(typeof(ScrollBar)),
                        Orientation = Orientation.Horizontal
                    };
                    scrollbar.ApplyTemplate();
                    var track = Assert.IsType<Track>(scrollbar.Template.FindName("PART_Track", scrollbar));
                    Assert.False(track.IsDirectionReversed);
                    Assert.Equal(4, scrollbar.Height);
                    Assert.Same(ScrollBar.PageLeftCommand, track.DecreaseRepeatButton.Command);
                    Assert.Same(ScrollBar.PageRightCommand, track.IncreaseRepeatButton.Command);
                }

                // Test language switching and CPU/RAM mode toggle
                mainWindow.SetLanguage("RU");
                Assert.EndsWith(" сек", mainWindow.ViewSettings.TxtIntervalCurrent.Text);
                Assert.EndsWith(" ГБ", mainWindow.ViewSettings.TxtThresholdCurrent.Text);
                mainWindow.SetPurgeTabMode(isCpu: true, saveSettings: false);
                mainWindow.SetPurgeTabMode(isCpu: false, saveSettings: false);
                mainWindow.SetLanguage("EN");
                Assert.EndsWith("s", mainWindow.ViewSettings.TxtIntervalCurrent.Text);
                Assert.EndsWith(" GB", mainWindow.ViewSettings.TxtThresholdCurrent.Text);

                // Verify required navigation icons exist in active theme
                Assert.NotNull(currentApp.TryFindResource("IconSquaresFour"));
                Assert.NotNull(currentApp.TryFindResource("IconCpu"));
                Assert.NotNull(currentApp.TryFindResource("IconRam"));

                // Verify footer clock updates cleanly for 12h and 24h formats and displays UTC offset
                var clockTb = mainWindow.FindName("FooterClockText") as System.Windows.Controls.TextBlock;
                Assert.NotNull(clockTb);
                mainWindow.SetTimeFormat(false);
                Assert.Contains("(UTC", clockTb.Text);
                Assert.Matches(@"^\d{2}:\d{2}:\d{2} \(UTC[+-]\d+(?::\d{2})?\)$", clockTb.Text);
                mainWindow.SetTimeFormat(true);
                Assert.Contains("(UTC", clockTb.Text);
                Assert.Matches(@"^\d{2}:\d{2}:\d{2} (AM|PM) \(UTC[+-]\d+(?::\d{2})?\)$", clockTb.Text);

                // Verify CompactOS Enabling state survives MainWindow.SetLanguage even while Storage tab is collapsed
                mainWindow.HighlightTab(2);
                mainWindow.ViewStorage.CompactOsState = CompactOsState.Enabling;
                mainWindow.HighlightTab(4);
                mainWindow.SetLanguage("RU");
                Assert.Equal(CompactOsState.Enabling, mainWindow.ViewStorage.CompactOsState);
                Assert.Equal("CompactOS: Включение...", mainWindow.ViewStorage.BtnCompactOsText.Text);
                Assert.False(mainWindow.ViewStorage.BtnCompactOs.IsEnabled);
                mainWindow.SetLanguage("EN");
                Assert.Equal(CompactOsState.Enabling, mainWindow.ViewStorage.CompactOsState);
                Assert.Equal("CompactOS: Enabling...", mainWindow.ViewStorage.BtnCompactOsText.Text);

                // Verify closing MainWindow actually closes the app instead of minimizing to tray
                if (currentApp.CheckAccess()) Assert.Equal(ShutdownMode.OnMainWindowClose, currentApp.ShutdownMode);
                bool wasClosed = false;
                mainWindow.Closed += (_, _) => wasClosed = true;
                mainWindow.Close();
                Assert.True(wasClosed);
                HardwareTelemetry.DisposeCounters();
            }
            catch (Exception ex)
            {
                var cur = ex;
                var sb = new System.Text.StringBuilder();
                while (cur != null)
                {
                    sb.AppendLine($"[{cur.GetType().FullName}] {cur.Message}");
                    cur = cur.InnerException;
                }
                failureDetails = sb.ToString();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try
        {
            SettingsPersistenceService.SettingsPathOverride = null;
            if (File.Exists(isolatedSettingsPath)) File.Delete(isolatedSettingsPath);
        }
        catch { }

        if (failureDetails != null)
        {
            Assert.Fail(failureDetails);
        }
    }

    [Fact]
    public void StorageView_CompactOsState_TranslatesOnLanguageSwitchAndBlocksReentry()
    {
        string isolatedSettingsPath = Path.Combine(AppContext.BaseDirectory, $"test_settings_{Guid.NewGuid():N}.json");
        SettingsPersistenceService.SettingsPathOverride = isolatedSettingsPath;
        string? failureDetails = null;

        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current == null)
                {
                    var app = new App();
                    app.InitializeComponent();
                    Assert.Equal(ShutdownMode.OnMainWindowClose, app.ShutdownMode);
                }

                LocalizationService.CurrentLanguage = "EN";
                var storageView = new StorageView();
                storageView.CompactOsState = CompactOsState.Enabling;
                Assert.False(storageView.CanExecuteCompactOs);
                Assert.False(storageView.BtnCompactOs.IsEnabled);
                Assert.Equal("CompactOS: Enabling...", storageView.CompactOsButtonText);
                Assert.Equal("CompactOS: Enabling...", storageView.BtnCompactOsText.Text);

                // Switching language while Enabling must translate the active state, not reset to Off
                storageView.ApplyLanguage("RU");
                Assert.Equal(CompactOsState.Enabling, storageView.CompactOsState);
                Assert.False(storageView.CanExecuteCompactOs);
                Assert.False(storageView.BtnCompactOs.IsEnabled);
                Assert.Equal("CompactOS: Включение...", storageView.CompactOsButtonText);
                Assert.Equal("CompactOS: Включение...", storageView.BtnCompactOsText.Text);

                storageView.CompactOsState = CompactOsState.Disabling;
                Assert.False(storageView.CanExecuteCompactOs);
                Assert.False(storageView.BtnCompactOs.IsEnabled);
                Assert.Equal("CompactOS: Отключение...", storageView.CompactOsButtonText);
                Assert.Equal("CompactOS: Отключение...", storageView.BtnCompactOsText.Text);

                storageView.ApplyLanguage("EN");
                Assert.Equal(CompactOsState.Disabling, storageView.CompactOsState);
                Assert.Equal("CompactOS: Disabling...", storageView.CompactOsButtonText);
                Assert.Equal("CompactOS: Disabling...", storageView.BtnCompactOsText.Text);

                storageView.CompactOsState = CompactOsState.On;
                Assert.True(storageView.CanExecuteCompactOs);
                Assert.True(storageView.BtnCompactOs.IsEnabled);
                Assert.Equal("CompactOS: On", storageView.CompactOsButtonText);

                storageView.StopAutoScan();
            }
            catch (Exception ex)
            {
                var cur = ex;
                var sb = new System.Text.StringBuilder();
                while (cur != null)
                {
                    sb.AppendLine($"[{cur.GetType().FullName}] {cur.Message}");
                    cur = cur.InnerException;
                }
                failureDetails = sb.ToString();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try
        {
            LocalizationService.CurrentLanguage = "EN";
            SettingsPersistenceService.SettingsPathOverride = null;
            if (File.Exists(isolatedSettingsPath)) File.Delete(isolatedSettingsPath);
        }
        catch { }

        if (failureDetails != null)
        {
            Assert.Fail(failureDetails);
        }
    }

    [Fact]
    public void ActivationPipeSecurity_WithoutSacl_CreatesPipeServerWithoutPrivilegeError()
    {
        string pipeName = $"CoreSpectre_TestPipe_{Guid.NewGuid():N}";
        var sec = App.CreateActivationPipeSecurity(includeIntegritySacl: false);
        using var server = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 1024,
            outBufferSize: 1024,
            sec);

        Assert.NotNull(server);
    }

    [Fact]
    public void SustainedThresholdTracker_IgnoresBriefSpikes_AndTriggersOnlyAfterDuration()
    {
        var tracker = new SustainedThresholdTracker(TimeSpan.FromSeconds(10));
        var t0 = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

        Assert.False(tracker.Evaluate(true, t0));
        Assert.False(tracker.Evaluate(true, t0.AddSeconds(5)));
        Assert.False(tracker.Evaluate(true, t0.AddSeconds(9)));
        Assert.True(tracker.Evaluate(true, t0.AddSeconds(10)));

        // Brief drop resets the sustained window
        Assert.False(tracker.Evaluate(false, t0.AddSeconds(11)));
        Assert.False(tracker.Evaluate(true, t0.AddSeconds(12)));
        Assert.False(tracker.Evaluate(true, t0.AddSeconds(21)));
        Assert.True(tracker.Evaluate(true, t0.AddSeconds(22)));
    }
}
