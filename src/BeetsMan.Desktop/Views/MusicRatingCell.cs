using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays one track's stars and binds the same commands for pointer and keyboard users.</summary>
/// <remarks>2026-11-27: Project the rating and clear action for FR-LIBRARY-003#ac-track-rating and ac-rating-batch.</remarks>
internal sealed class MusicRatingCell : StackPanel
{
    private readonly LibraryViewModel owner;
    private readonly Func<CatalogRow?> readRow;
    private readonly Func<Guid> readOccurrence;
    private readonly string automationPrefix;
    private readonly INotifyPropertyChanged? updates;
    private Cursor? wait;
    internal const int RatingStarCount = 5;
    internal const double RatingStarWidth = 15;
    internal const double RatingColumnWidth = RatingStarCount * RatingStarWidth + 5;
    private readonly Button[] stars = new Button[RatingStarCount];
    private readonly MenuItem clear = new() { Header = "Clear rating" };

    internal MusicRatingCell(LibraryViewModel owner, Func<CatalogRow?> readRow, Func<Guid> readOccurrence, string automationPrefix,
        INotifyPropertyChanged? updates)
    {
        this.owner = owner;
        this.readRow = readRow;
        this.readOccurrence = readOccurrence;
        this.automationPrefix = automationPrefix;
        this.updates = updates;
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft, PlacementTarget = this };
        menu.Items.Add(clear);
        clear.Command = owner.SetRatingCommand;
        for (var index = 0; index < stars.Length; index++)
        {
            var button = new Button
            {
                Width = RatingStarWidth,
                MinWidth = 0,
                MinHeight = 22,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FontSize = 13,
                Command = owner.SetRatingCommand,
                ContextMenu = menu
            };
            button.KeyDown += async (_, args) =>
            {
                if (args.Key == Key.Apps || args.Key == Key.F10 && args.KeyModifiers == KeyModifiers.Shift)
                {
                    args.Handled = true;
                    menu.Open(button);
                    return;
                }
                if (args.KeyModifiers != KeyModifiers.None || readRow() is not { } row)
                    return;
                var stars = args.Key switch
                {
                    >= Key.D1 and <= Key.D5 => args.Key - Key.D1 + 1,
                    >= Key.NumPad1 and <= Key.NumPad5 => args.Key - Key.NumPad1 + 1,
                    Key.Delete => (int?)null,
                    _ => -1
                };
                var state = owner.EffectiveRating(row);
                var edit = CreateEdit(state, stars);
                if (stars == -1 || !owner.SetRatingCommand.CanExecute(edit))
                    return;
                args.Handled = true;
                await owner.SetRatingCommand.ExecuteAsync(edit);
            };
            stars[index] = button;
            Children.Add(button);
        }
        AttachedToVisualTree += (_, _) =>
        {
            owner.PropertyChanged += RatingChanged;
            owner.SetRatingCommand.PropertyChanged += RatingCommandChanged;
            if (updates is not null)
                updates.PropertyChanged += RatingChanged;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            owner.PropertyChanged -= RatingChanged;
            owner.SetRatingCommand.PropertyChanged -= RatingCommandChanged;
            if (updates is not null)
                updates.PropertyChanged -= RatingChanged;
            ClearWait();
        };
        Refresh();
    }

    private void RatingChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (ReferenceEquals(sender, updates) || args.PropertyName is nameof(LibraryViewModel.Ratings) or nameof(PresentationViewModel.Scope))
            Refresh();
    }

    private void RatingCommandChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(owner.SetRatingCommand.IsRunning))
            return;
        if (owner.SetRatingCommand.IsRunning)
            Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else
            ClearWait();
    }

    private void ClearWait()
    {
        if (wait is not { } cursor)
            return;
        ClearValue(CursorProperty);
        cursor.Dispose();
        wait = null;
    }

    private void Refresh()
    {
        var row = readRow();
        IsVisible = row is not null;
        if (row is null)
            return;
        var state = owner.EffectiveRating(row);
        var id = $"{automationPrefix}.{readOccurrence():N}";
        AutomationProperties.SetAutomationId(clear, $"{id}.Clear");
        for (var index = 0; index < stars.Length; index++)
        {
            var rating = index + 1;
            stars[index].Content = rating <= state.Rating ? "★" : "☆";
            stars[index].CommandParameter = CreateEdit(state, rating);
            AutomationProperties.SetName(stars[index], $"Rate {row.Title} {rating} {(rating == 1 ? "star" : "stars")}");
            AutomationProperties.SetAutomationId(stars[index], $"{id}.{rating}");
        }
        clear.CommandParameter = CreateEdit(state, null);
    }

    private SetTrackRating CreateEdit(TrackRatingState state, int? value) =>
        new(state.TrackId, state.TrackRevision, value) { SourceOccurrenceId = readOccurrence() };
}
