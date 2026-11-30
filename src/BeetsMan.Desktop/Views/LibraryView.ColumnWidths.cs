using Avalonia.Controls;
using Avalonia.Data;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    /// <summary>Sets up a sortable, wrapping column with the same displayed text available for measuring offscreen rows.</summary>
    /// <remarks>2026-11-27: Keep existing Details typography minimums and bind divider fitting for FR-LIBRARY-001#ac-browse and FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    private void AddColumn(string title, string path, Func<LibraryDetail, string> text, CatalogSortKey sort,
        double width, bool isFixed = false, double textEms = 0)
    {
        var column = new WrappingMusicColumn
        {
            Header = title,
            Binding = new Binding(path),
            Width = new DataGridLength(width, isFixed ? DataGridLengthUnitType.Pixel : DataGridLengthUnitType.Star)
        };
        detailColumns.Add(column, (title, sort));
        columnLayout.Add(column, text, textEms);
        details.Columns.Add(column);
    }
}
