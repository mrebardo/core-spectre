using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using CoreSpectre.Services;

namespace CoreSpectre.Views;

/// <summary>
/// "Tweaks" tab: small, reversible Windows settings grouped by topic, each with an on/off switch.
/// Everything is built from <see cref="TweakCatalog"/>; colours and styles are referenced dynamically
/// so light/dark theme switching keeps working.
/// </summary>
public partial class TweaksView : UserControl
{
    private readonly TweakService _service = TweakService.Default;
    private readonly List<TweakRow> _rows = new();
    private readonly Dictionary<string, TweakState> _explorerBaseline = new();
    private bool _busy;

    public event Action<string>? OnStatusChanged;

    /// <summary>Modern confirmation dialog of the main window: (title, message, confirm text, cancel text, icon key).</summary>
    internal Func<string, string, string, string, string, Task<bool>>? ShowConfirmDialogAsync { get; set; }

    public TweaksView()
    {
        InitializeComponent();
        CaptureExplorerBaseline();
        ApplyLanguage(LocalizationService.CurrentLanguage);
    }

    public void ApplyLanguage(string language)
    {
        TweaksHeading.Text = LocalizationService.Get("Tweaks.Title");
        TweaksSub.Text = LocalizationService.Get("Tweaks.Subtitle");
        TweaksInfoText.Text = LocalizationService.Get("Tweaks.Info");
        BtnRestartExplorer.Content = LocalizationService.Get("Tweaks.RestartExplorer");
        BtnRestartExplorer.ToolTip = LocalizationService.Get("Tweaks.RestartExplorerTip");
        Refresh();
    }

    /// <summary>Rebuilds the list so it always reflects what is currently in the registry.</summary>
    public void Refresh()
    {
        TweaksList.Children.Clear();
        _rows.Clear();

        foreach (TweakGroup group in Enum.GetValues<TweakGroup>())
        {
            var inGroup = _service.Tweaks.Where(t => t.Group == group).ToList();
            if (inGroup.Count == 0) continue;

            var heading = new TextBlock
            {
                Text = LocalizationService.Get("Tweaks.Group." + group).ToUpperInvariant(),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(4, 14, 0, 8)
            };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextMuted");
            TweaksList.Children.Add(heading);

            foreach (TweakDefinition tweak in inGroup)
            {
                TweakRow row = BuildRow(tweak);
                _rows.Add(row);
                TweaksList.Children.Add(row.Card);
                UpdateRow(row);
            }
        }

        UpdateRestartButton();
    }

    /// <summary>Remembers how the File Explorer tweaks look now; a restart is only needed when they differ from this.</summary>
    private void CaptureExplorerBaseline()
    {
        _explorerBaseline.Clear();
        foreach (TweakDefinition tweak in _service.Tweaks.Where(t => t.Note == TweakNote.ReopenExplorer))
        {
            _explorerBaseline[tweak.Id] = _service.GetState(tweak);
        }
    }

    /// <summary>Shows "Restart Explorer" only while some File Explorer tweak differs from what the running Explorer has loaded.</summary>
    private void UpdateRestartButton()
    {
        bool needed = _service.Tweaks
            .Where(t => t.Note == TweakNote.ReopenExplorer)
            .Any(t => !_explorerBaseline.TryGetValue(t.Id, out TweakState was) || was != _service.GetState(t));

        BtnRestartExplorer.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
    }

    private TweakRow BuildRow(TweakDefinition tweak)
    {
        bool isRu = LocalizationService.IsRussian;

        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(Border.BackgroundProperty, "BrushBgSurface");
        card.SetResourceReference(Border.BorderBrushProperty, "BrushBorderCard");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left: title, description, optional note
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(left, 0);

        var title = new TextBlock
        {
            Text = isRu ? tweak.RuTitle : tweak.EnTitle,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextPrimary");
        left.Children.Add(title);

        var description = new TextBlock
        {
            Text = isRu ? tweak.RuDescription : tweak.EnDescription,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        description.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextSecondary");
        left.Children.Add(description);

        string? noteText = tweak.Note switch
        {
            TweakNote.ReopenExplorer => LocalizationService.Get("Tweaks.NoteExplorer"),
            TweakNote.SignOutRequired => LocalizationService.Get("Tweaks.NoteSignOut"),
            _ => null
        };
        if (noteText != null)
        {
            var note = new TextBlock
            {
                Text = noteText,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextMuted");
            left.Children.Add(note);
        }

        // Right: state label + on/off switch
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0)
        };
        Grid.SetColumn(right, 1);

        var status = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        right.Children.Add(status);

        var thumb = new Ellipse
        {
            Width = 18,
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center
        };
        var track = new Border
        {
            Width = 46,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Child = thumb
        };
        right.Children.Add(track);

        grid.Children.Add(left);
        grid.Children.Add(right);
        card.Child = grid;

        var row = new TweakRow(tweak, card, status, track, thumb);
        track.MouseLeftButtonUp += (_, _) => OnToggle(row);
        return row;
    }

    private void UpdateRow(TweakRow row)
    {
        TweakState state = _service.GetState(row.Tweak);
        bool on = state == TweakState.Applied;

        row.Status.Text = LocalizationService.Get(state switch
        {
            TweakState.Applied => "Tweaks.StateApplied",
            TweakState.Partial => "Tweaks.StatePartial",
            _ => "Tweaks.StateNotApplied"
        });
        row.Status.SetResourceReference(TextBlock.ForegroundProperty, on ? "BrushTextPrimary" : "BrushTextMuted");

        row.Track.SetResourceReference(Border.BackgroundProperty, on ? "BrushTextPrimary" : "BrushBgInner");
        row.Track.SetResourceReference(Border.BorderBrushProperty, on ? "BrushTextPrimary" : "BrushBorderButton");
        row.Thumb.SetResourceReference(Shape.FillProperty, on ? "BrushBgBase" : "BrushTextMuted");
        row.Thumb.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        row.Thumb.Margin = on ? new Thickness(0, 0, 3, 0) : new Thickness(3, 0, 0, 0);
        row.Track.ToolTip = LocalizationService.Get(on ? "Tweaks.Revert" : "Tweaks.Apply");
    }

    private void OnToggle(TweakRow row)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            bool wasOn = _service.GetState(row.Tweak) == TweakState.Applied;
            TweakResult result = wasOn ? _service.Revert(row.Tweak) : _service.Apply(row.Tweak);

            string name = LocalizationService.IsRussian ? row.Tweak.RuTitle : row.Tweak.EnTitle;
            string message = result.Success
                ? LocalizationService.Get(wasOn ? "Tweaks.StatusReverted" : "Tweaks.StatusApplied", name)
                : LocalizationService.Get("Tweaks.StatusFailed", name, result.Error ?? string.Empty);

            OnStatusChanged?.Invoke(message);
            UpdateRow(row);

            // File Explorer tweaks only show up after a restart; switching one back makes the restart unnecessary again.
            UpdateRestartButton();
        }
        finally
        {
            _busy = false;
        }
    }

    private async void BtnRestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (ShowConfirmDialogAsync != null)
        {
            bool confirmed = await ShowConfirmDialogAsync(
                LocalizationService.Get("Tweaks.RestartExplorer"),
                LocalizationService.Get("Tweaks.RestartExplorerConfirm"),
                LocalizationService.Get("Tweaks.RestartExplorerYes"),
                LocalizationService.Get("Tweaks.RestartExplorerNo"),
                "IconInfo");
            if (!confirmed) return;
        }

        BtnRestartExplorer.IsEnabled = false;
        try
        {
            await Task.Run(TweakSystemNotifier.RestartExplorer);
            CaptureExplorerBaseline();
            UpdateRestartButton();
            OnStatusChanged?.Invoke(LocalizationService.Get("Tweaks.StatusExplorerRestarted"));
        }
        catch (Exception ex)
        {
            OnStatusChanged?.Invoke(LocalizationService.Get("Tweaks.StatusFailed", "Explorer", ex.Message));
        }
        finally
        {
            BtnRestartExplorer.IsEnabled = true;
            Refresh();
        }
    }

    private sealed class TweakRow
    {
        public TweakRow(TweakDefinition tweak, Border card, TextBlock status, Border track, Ellipse thumb)
        {
            Tweak = tweak;
            Card = card;
            Status = status;
            Track = track;
            Thumb = thumb;
        }

        public TweakDefinition Tweak { get; }
        public Border Card { get; }
        public TextBlock Status { get; }
        public Border Track { get; }
        public Ellipse Thumb { get; }
    }
}
