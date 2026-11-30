using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    private const int RatingStarCount = 5;
    private const double RatingStarWidth = 15;
    private const double RatingColumnWidth = RatingStarCount * RatingStarWidth + 5;
    private readonly Button ratingReload = new() { Content = "Reload track", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };

    /// <summary>Creates the STB03 action for refreshing a stale rating without leaving the grid.</summary>
    /// <remarks>2026-11-27: Bind explicit recovery to FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
    private Button CreateRatingReload()
    {
        AutomationProperties.SetAutomationId(ratingReload, "Library.Rating.Reload");
        ratingReload.Command = library.ReloadRatingCommand;
        return ratingReload;
    }

    /// <summary>Reuses the catalog's source sort while exposing the interactive rating cell.</summary>
    /// <remarks>2026-11-27: Preserve the existing track Rating column for FR-LIBRARY-003#ac-track-rating.</remarks>
    /// <remarks>2026-11-27: Protect all five star targets from clipping when Details columns resize for FR-LIBRARY-003#ac-track-rating and FR-LIBRARY-001#ac-browse.</remarks>
    private void AddRatingColumn()
    {
        var column = new DataGridTemplateColumn
        {
            Header = "Rating",
            SortMemberPath = $"{nameof(LibraryDetail.Catalog)}.{nameof(CatalogRow.Rating)}",
            MinWidth = RatingColumnWidth,
            Width = new DataGridLength(RatingColumnWidth),
            CellTemplate = new FuncDataTemplate<LibraryDetail>((row, _) => row is null ? null : new RatingCell(library, row))
        };
        detailColumns.Add(column, ("Rating", CatalogSortKey.Rating));
        columnLayout.Add(column, templateWidth: RatingColumnWidth);
        details.Columns.Add(column);
    }

    /// <summary>Displays one track's stars and binds the same commands for pointer and keyboard users.</summary>
    /// <remarks>2026-11-27: Project the rating and clear action for FR-LIBRARY-003#ac-track-rating and ac-rating-batch.</remarks>
    private sealed class RatingCell : StackPanel
    {
        private readonly LibraryViewModel owner;
        private readonly LibraryDetail row;
        private readonly Button[] stars = new Button[RatingStarCount];
        private readonly MenuItem clear = new() { Header = "Clear rating" };

        internal RatingCell(LibraryViewModel owner, LibraryDetail row)
        {
            this.owner = owner;
            this.row = row;
            Orientation = Orientation.Horizontal;
            VerticalAlignment = VerticalAlignment.Center;
            var id = $"Library.Rating.{row.SelectionId:N}";
            var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft, PlacementTarget = this };
            menu.Items.Add(clear);
            clear.Command = owner.SetRatingCommand;
            AutomationProperties.SetAutomationId(clear, $"{id}.Clear");
            for (var index = 0; index < stars.Length; index++)
            {
                var rating = index + 1;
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
                var label = $"Rate {row.Title} {rating} {(rating == 1 ? "star" : "stars")}";
                AutomationProperties.SetName(button, label);
                AutomationProperties.SetAutomationId(button, $"{id}.{rating}");
                button.KeyDown += (_, args) =>
                {
                    if (args.Key != Key.Apps && (args.Key != Key.F10 || args.KeyModifiers != KeyModifiers.Shift))
                        return;
                    args.Handled = true;
                    menu.Open(button);
                };
                stars[index] = button;
                Children.Add(button);
            }
            AttachedToVisualTree += (_, _) =>
            {
                owner.PropertyChanged += RatingChanged;
                owner.SetRatingCommand.PropertyChanged += RatingCommandChanged;
                Refresh();
            };
            DetachedFromVisualTree += (_, _) =>
            {
                owner.PropertyChanged -= RatingChanged;
                owner.SetRatingCommand.PropertyChanged -= RatingCommandChanged;
            };
            Refresh();
        }

        private void RatingChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(LibraryViewModel.Ratings))
                Refresh();
        }

        private void RatingCommandChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(owner.SetRatingCommand.IsRunning))
                Cursor = owner.SetRatingCommand.IsRunning ? new Cursor(StandardCursorType.Wait) : null;
        }

        private void Refresh()
        {
            var state = owner.EffectiveRating(row.Catalog);
            for (var index = 0; index < stars.Length; index++)
            {
                var rating = index + 1;
                stars[index].Content = rating <= state.Rating ? "★" : "☆";
                stars[index].CommandParameter = new SetTrackRating(state.TrackId, state.TrackRevision, rating);
            }
            clear.CommandParameter = new SetTrackRating(state.TrackId, state.TrackRevision, null);
        }
    }
}
