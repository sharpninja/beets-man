using System.Globalization;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the accepted grouping and dispatches a user's selection through its ViewModel.</summary>
/// <remarks>2026-11-27: Share the Group by control between Library and Queue for FR-LIBRARY-003#ac-music-grouping.</remarks>
internal sealed class MusicGroupingPicker : StackPanel
{
    private readonly ComboBox choices = new()
    {
        MinWidth = 104,
        ItemsSource = Enum.GetValues<CatalogGrouping>(),
        SelectedItem = CatalogGrouping.None
    };
    private bool projecting;
    private long selection;

    /// <summary>Connects one picker to its display scope and command.</summary>
    /// <remarks>2026-11-27: Apply only the accepted selection and support rapid changes for FR-LIBRARY-003#ac-music-grouping.</remarks>
    internal MusicGroupingPicker(string automationId, Func<CatalogGrouping> accepted, Func<CatalogGrouping, Task> select)
    {
        Orientation = Orientation.Horizontal;
        // 2026-11-27: Track the shared whitespace for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.
        this.WithSpacing(gap: 8);
        AutomationProperties.SetAutomationId(choices, automationId);
        AutomationProperties.SetName(choices, "Group by");
        Children.Add(new TextBlock { Text = "Group by", VerticalAlignment = VerticalAlignment.Center });
        Children.Add(choices);
        choices.SelectionChanged += async (_, _) =>
        {
            if (projecting || choices.SelectedItem is not CatalogGrouping grouping)
                return;

            var requested = ++selection;
            await select(grouping);
            if (requested == selection)
                Show(accepted());
        };
    }

    /// <summary>Updates the picker from accepted state without issuing a new command.</summary>
    /// <remarks>2026-11-27: Restore the acknowledged selection after refresh or failure for FR-LIBRARY-003#ac-music-grouping.</remarks>
    internal void Show(CatalogGrouping grouping)
    {
        projecting = true;
        try { choices.SelectedItem = grouping; }
        finally { projecting = false; }
    }
}

/// <summary>Creates case-insensitive group headings and keeps missing metadata last.</summary>
/// <remarks>2026-11-27: Share the Library and Queue group presentation for FR-LIBRARY-003#ac-music-grouping.</remarks>
internal sealed class MusicGridGroups<TRow> : DataGridGroupDescription
{
    private readonly CatalogGrouping grouping;
    private readonly Func<TRow, CatalogRow?> metadata;

    /// <summary>Creates one grouping with the groups explicitly ordered ahead of row sorting.</summary>
    /// <remarks>2026-11-27: Keep the approved group order independent from the selected row sort for FR-LIBRARY-003#ac-music-grouping.</remarks>
    internal MusicGridGroups(CatalogGrouping grouping, IEnumerable<TRow> rows, Func<TRow, CatalogRow?> metadata)
    {
        this.grouping = grouping;
        this.metadata = metadata;
        var headings = rows.Select(GetKey).Distinct(KeyComparer.Instance).Order(KeyComparer.Instance);
        GroupKeys.AddRange(headings.Cast<object>());
    }

    /// <inheritdoc />
    public override object GroupKeyFromItem(object item, int level, CultureInfo culture) => GetKey((TRow)item);

    /// <inheritdoc />
    public override bool KeysMatch(object groupKey, object itemKey) => KeyComparer.Instance.Equals((GroupKey)groupKey, (GroupKey)itemKey);

    /// <summary>Normalizes text metadata and keeps missing data distinct from a named group.</summary>
    /// <remarks>2026-11-27: Match the catalog read's treatment of blank text and invalid dates for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private GroupKey GetKey(TRow row)
    {
        var track = metadata(row);
        var text = grouping switch
        {
            CatalogGrouping.Artist => track?.Artist,
            CatalogGrouping.Album => track?.Album,
            CatalogGrouping.Genre => track?.Genre,
            _ => null
        };
        return new(string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
            grouping == CatalogGrouping.Year && track?.Year is > 0 and var year ? year : null);
    }

    /// <summary>Formats the group heading while preserving the difference between named and missing metadata.</summary>
    private readonly record struct GroupKey(string? Text, int? Year)
    {
        internal bool IsMissing => Text is null && Year is null;

        public override string ToString() => Text ?? Year?.ToString(CultureInfo.CurrentCulture) ?? "Unknown";
    }

    /// <summary>Compares group keys using the catalog's stable text and numeric rules.</summary>
    private sealed class KeyComparer : IEqualityComparer<GroupKey>, IComparer<GroupKey>
    {
        internal static readonly KeyComparer Instance = new();

        public bool Equals(GroupKey x, GroupKey y) => x.Year == y.Year && StringComparer.OrdinalIgnoreCase.Equals(x.Text, y.Text);

        public int GetHashCode(GroupKey key) => HashCode.Combine(key.Year, key.Text is { } text ? StringComparer.OrdinalIgnoreCase.GetHashCode(text) : 0);

        public int Compare(GroupKey x, GroupKey y)
        {
            var missing = x.IsMissing.CompareTo(y.IsMissing);
            if (missing != 0)
                return missing;

            return x.Year.HasValue ? Nullable.Compare(x.Year, y.Year) : StringComparer.OrdinalIgnoreCase.Compare(x.Text, y.Text);
        }
    }
}
