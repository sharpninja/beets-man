using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    private readonly Button ratingReload;

    private void AddRatingColumn()
    {
        var column = details.AddRatingColumn(library, row => row.IsLoaded ? row.Catalog : null, row => row.SelectionId,
            "Library.Rating", $"{nameof(LibraryDetail.Catalog)}.{nameof(CatalogRow.Rating)}");
        detailColumns.Add(column, ("Rating", CatalogSortKey.Rating));
    }
}

/// <summary>Shares the exact-track recovery action across Library and full Queue.</summary>
internal static class TrackRatingRecovery
{
    internal const string Message = "The track changed. Reload track to try again.";

    internal static Button CreateReload(LibraryViewModel ratings, string automationId)
    {
        var reload = new Button
        {
            Content = "Reload track",
            Command = ratings.ReloadRatingCommand,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(reload, automationId);
        return reload;
    }

    internal static void ProjectReload(Button reload, Guid? trackId)
    {
        reload.CommandParameter = trackId ?? Guid.Empty;
        reload.IsVisible = trackId is not null;
    }
}
