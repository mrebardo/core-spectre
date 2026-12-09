using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using CoreSpectre.Services;

namespace CoreSpectre.Views;

/// <summary>
/// "Game automation" rows of the Settings tab: tweaks that follow the running game
/// (Windows Game Mode, mouse acceleration in shooters, Sticky Keys in games).
/// </summary>
public partial class SettingsView
{
    private UserSettingsModel? _automationModel;

    /// <summary>Raised after any game automation option changed; the main window saves the settings.</summary>
    public event Action? OnGameAutomationChanged;

    private void BindGameAutomation(UserSettingsModel model)
    {
        _automationModel = model;
        BuildGameAutomation();
    }

    private void BuildGameAutomation()
    {
        if (_automationModel == null) return;
        UserSettingsModel model = _automationModel;
        GameAutomationPanel.Children.Clear();

        var section = new TextBlock
        {
            Text = LocalizationService.Get("Settings.GameAuto.Section"),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 12)
        };
        section.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextMuted");
        GameAutomationPanel.Children.Add(section);

        AddToggleRow("Settings.GameAuto.WinMode", () => model.GameAutoWindowsGameMode, value => model.GameAutoWindowsGameMode = value);
        AddToggleRow("Settings.GameAuto.Mouse", () => model.GameDisableMouseAccelInShooters, value => model.GameDisableMouseAccelInShooters = value);
        AddToggleRow("Settings.GameAuto.Sticky", () => model.GameDisableStickyKeys, value => model.GameDisableStickyKeys = value);
        AddShootersRow(model);
    }

    private void AddToggleRow(string keyPrefix, Func<bool> get, Action<bool> set)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock
        {
            Text = LocalizationService.Get(keyPrefix + ".Title"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextPrimary");
        var desc = new TextBlock
        {
            Text = LocalizationService.Get(keyPrefix + ".Desc"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 10, 0)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextSecondary");
        texts.Children.Add(title);
        texts.Children.Add(desc);
        Grid.SetColumn(texts, 0);

        bool on = get();
        var status = new TextBlock
        {
            Text = LocalizationService.Get(on ? "Settings.GameAuto.On" : "Settings.GameAuto.Off"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        var button = new Button
        {
            Content = status,
            Padding = new Thickness(14, 6, 14, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, on ? "BtnPrimaryWhite" : "BtnPill");
        button.Click += (_, _) =>
        {
            set(!get());
            OnGameAutomationChanged?.Invoke();
            BuildGameAutomation();
        };
        Grid.SetColumn(button, 1);

        grid.Children.Add(texts);
        grid.Children.Add(button);
        GameAutomationPanel.Children.Add(grid);
    }

    private void AddShootersRow(UserSettingsModel model)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };

        var title = new TextBlock
        {
            Text = LocalizationService.Get("Settings.GameAuto.Shooters.Title"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextPrimary");
        var desc = new TextBlock
        {
            Text = LocalizationService.Get("Settings.GameAuto.Shooters.Desc"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 8)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextSecondary");

        var box = new TextBox
        {
            Height = 32,
            FontSize = 12,
            Padding = new Thickness(8, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            Text = string.Join(", ", model.CustomShooterProcesses ?? new List<string>())
        };
        box.SetResourceReference(Control.BackgroundProperty, "BrushBgBase");
        box.SetResourceReference(Control.ForegroundProperty, "BrushTextPrimary");
        box.SetResourceReference(Control.BorderBrushProperty, "BrushBorderCard");
        box.LostFocus += (_, _) =>
        {
            List<string> parsed = ParseShooterList(box.Text);
            if (model.CustomShooterProcesses != null && model.CustomShooterProcesses.SequenceEqual(parsed)) return;
            model.CustomShooterProcesses = parsed;
            OnGameAutomationChanged?.Invoke();
        };

        panel.Children.Add(title);
        panel.Children.Add(desc);
        panel.Children.Add(box);
        GameAutomationPanel.Children.Add(panel);
    }

    private static List<string> ParseShooterList(string? text) =>
        (text ?? string.Empty)
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
