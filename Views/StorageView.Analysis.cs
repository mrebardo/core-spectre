using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CoreSpectre.Services;

namespace CoreSpectre.Views;

public partial class StorageView
{
    private bool ShowingAnalyzer => AnalyzerWorkspace.Visibility == Visibility.Visible;

    private static string L(string en, string ru) => LocalizationService.IsEnglish ? en : ru;

    private void StorageSectionMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_stopped || sender is not Button anchor) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        AddSection(L("Safe cleanup targets", "Области безопасной очистки"), analyzer: false);
        AddSection(L("Disk analyzer", "Анализ диска"), analyzer: true);
        anchor.ContextMenu = menu;
        if (PresentationSource.FromVisual(anchor) != null) menu.IsOpen = true;

        void AddSection(string title, bool analyzer)
        {
            var item = new MenuItem { Header = title, FontWeight = ShowingAnalyzer == analyzer ? FontWeights.Bold : FontWeights.Normal };
            item.Click += (_, _) =>
            {
                menu.IsOpen = false;
                if (_stopped || ShowingAnalyzer == analyzer) return;
                CleanupWorkspace.Visibility = analyzer ? Visibility.Collapsed : Visibility.Visible;
                AnalyzerWorkspace.Visibility = analyzer ? Visibility.Visible : Visibility.Collapsed;
                (analyzer ? AnalyzerSectionButton : BtnDiskAnalysis).Focus();
            };
            menu.Items.Add(item);
        }
    }

    private void UpdateStorageSectionLabels()
    {
        AnalyzerTitle.Text = L("DISK ANALYZER", "АНАЛИЗ ДИСКА");
        string label = L("Select storage view", "Выбрать раздел хранилища");
        BtnDiskAnalysis.ToolTip = AnalyzerSectionButton.ToolTip = label;
        AutomationProperties.SetName(BtnDiskAnalysis, label);
        AutomationProperties.SetName(AnalyzerSectionButton, label);
    }

    private void CleanupHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wrap = e.NewSize.Width < 400;
        DockPanel.SetDock(CleanupToolbar, wrap ? Dock.Bottom : Dock.Right);
        CleanupToolbar.Margin = wrap ? new Thickness(0, 4, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    private bool ReportBusyAnalyzer()
    {
        if (!DiskAnalyzer.IsScanning) return false;
        OnStatusChanged?.Invoke(L("Wait for disk analysis to finish or stop it.", "Дождитесь окончания анализа диска или остановите его."));
        return true;
    }
}
