using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    private readonly Button ratingReload = new() { Content = "Reload track", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };

    /// <summary>Creates the STB03 action for refreshing a stale rating without leaving the grid.</summary>
    /// <remarks>2026-11-27: Bind explicit recovery to FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
    private Button CreateRatingReload()
    {
        AutomationProperties.SetAutomationId(ratingReload, "Library.Rating.Reload");
        ratingReload.Command = library.ReloadRatingCommand;
        return ratingReload;
    }

    private void AddRatingColumn()
    {
        var column = details.AddRatingColumn(library, row => row.IsLoaded ? row.Catalog : null, row => row.SelectionId,
            "Library.Rating", $"{nameof(LibraryDetail.Catalog)}.{nameof(CatalogRow.Rating)}");
        detailColumns.Add(column, ("Rating", CatalogSortKey.Rating));
    }
}
