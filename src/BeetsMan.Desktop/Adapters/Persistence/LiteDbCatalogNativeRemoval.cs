using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader
{
    /// <summary>Read the actual catalog revision and private proposal order without detaching them from the selected native owner.</summary>
    internal Task<Outcome<ImmutableArray<LibraryBatchEntry>>> ReadNativeRemovalInputAsync(NativeLibraryBinding binding,
        Guid agreement, Guid snapshot, LibraryBatchScope scope, long revision, CancellationToken token) =>
        store.ReadAsync<ImmutableArray<LibraryBatchEntry>>(database =>
        {
            var current = Volatile.Read(ref nativeCatalog);
            if (current?.Rows.Binding != binding || current.Agreement != agreement || current.Snapshot != snapshot)
                return new Outcome<ImmutableArray<LibraryBatchEntry>>.Conflict("native-removal-preview-scope-invalid", null);
            var actual = CatalogRevision(database, current);
            return actual == revision ? new Outcome<ImmutableArray<LibraryBatchEntry>>.Success(store.ReadLocalMaintenanceEntries(scope)) :
                new Outcome<ImmutableArray<LibraryBatchEntry>>.Conflict("stale-library-maintenance", actual);
        }, token);
}
