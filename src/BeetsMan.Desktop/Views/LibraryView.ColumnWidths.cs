using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    /// <summary>Sets up a sortable, wrapping column with the same displayed text available for measuring offscreen rows.</summary>
    /// <remarks>2026-11-27: Keep existing Details typography minimums and bind divider fitting for FR-LIBRARY-001#ac-browse and FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    private void AddColumn(string title, string path, Func<LibraryDetail, string> text, CatalogSortKey sort,
        double width, bool isFixed = false, double textEms = 0)
    {
        var column = details.AddTextColumn(title, path, text, width, isFixed, textEms);
        detailColumns.Add(column, (title, sort));
    }
}
