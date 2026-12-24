using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryBatchControls
{
    /// <summary>Displays the retained native approvals within the existing batch change list.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-review and FR-NATIVELIBRARY-001#ac-bulk-review list exact directions, values, and destinations before commit.</remarks>
    internal static (string Title, IEnumerable<string> Lines) DescribeNativeManagementChange(LibraryBatchChange change) => change switch
    {
        LibraryBatchChange.NativeImport import => ("Import audio", DescribeNativeImport(import.Approved)),
        LibraryBatchChange.NativeMaintenance maintenance => (MaintenanceHeading(maintenance.Review.Action), DescribeMaintenance(maintenance.Review)),
        LibraryBatchChange.NativeTagEffect tag => (TagHeading(tag.Review.Direction),
            tag.Review.Targets.SelectMany(target => DescribeFieldChanges(target.Entity))),
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };

    /// <summary>Lists each source decision and the actual relative paths of its selected members.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag retains exact source and duplicate decisions in the original approved order.</remarks>
    private static IEnumerable<string> DescribeNativeImport(NativeApprovedImportIntent intent)
    {
        foreach (var source in intent.Sources)
        {
            var mode = source.Decision.Mode switch
            {
                NativeGuidedImportMode.InPlace => "In place",
                NativeGuidedImportMode.Retag => "Retag in the catalog",
                _ => source.Decision.Mode.ToString()
            };
            var choice = source.Decision.Collision switch
            {
                NativeImportCollisionChoice.KeepBoth => " · Keep both",
                NativeImportCollisionChoice.Replace => " · Replace reviewed duplicate",
                NativeImportCollisionChoice.Skip => " · Skip duplicate",
                _ when source.Decision.Choice == ImportChoiceKind.Skip => " · Skip",
                _ => string.Empty
            };
            yield return $"{source.Source.Name} · {mode}{choice}";
            if (source.Plan is not { } plan)
                continue;
            if (plan.Album is { } album)
                yield return $"Album · {album.Title}";
            var members = source.Members.ToDictionary(member => member.MemberId);
            foreach (var member in plan.Members)
            {
                var name = members.TryGetValue(member.MemberId, out var original) ? original.Name : member.Proposed.Title;
                var destination = member.Proposed.RelativeAudioPath;
                yield return destination is null || plan.Mode == NativeGuidedImportMode.Retag ? name : $"{name} → {destination}";
                if (member.Before is { } before)
                    foreach (var text in DescribeRetag(before, member.Proposed))
                        yield return text;
            }
        }
    }

    /// <summary>Lists paths and metadata in the exact retained maintenance order.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove shows the occupied and approved alternative paths for each file.</remarks>
    private static IEnumerable<string> DescribeMaintenance(NativeMaintenanceReview review)
    {
        if (review.Action == NativeMaintenanceAction.WriteCatalogTags)
        {
            foreach (var entity in review.Albums.Concat(review.Items.Select(item => item.Entity)))
                foreach (var field in DescribeFieldChanges(entity))
                    yield return field;
            yield break;
        }
        var collisions = review.Collisions.ToDictionary(collision => collision.ItemId);
        foreach (var item in review.Items)
        {
            var source = item.Source?.RelativePath ?? item.Entity.Before.RelativeAudioPath ?? item.Entity.Before.Title;
            var collision = collisions.GetValueOrDefault(item.Entity.StableId);
            var destination = collision?.ResolvedPath ?? item.ProposedPath;
            yield return destination is null ? source : $"{source} → {destination}";
            if (collision is { Disposition: NativeMaintenanceDisposition.KeepBoth })
                yield return $"Keep both · {collision.Occupied.RelativePath}";
        }
    }

    /// <summary>Displays the explicitly changed native tag values on one retained entity.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-review preserves before and after values, including clears.</remarks>
    private static IEnumerable<string> DescribeFieldChanges(NativeMaintenanceEntity entity) =>
        entity.Fields.Length == 0 ? [entity.Before.Title] : entity.Fields.Select(field =>
            DescribeField(entity.Before.Title, field.Proposed.Name, field.Before?.Value, field.Proposed.Value));

    /// <summary>Displays proposed metadata changes to an existing track in the intake review.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag shows the exact retained before and after values.</remarks>
    private static IEnumerable<string> DescribeRetag(NativeEntityRecord before, NativeEntityRecord proposed)
    {
        var prior = NativeReplicaTrackTagPatch.Visible(before);
        var next = NativeReplicaTrackTagPatch.Visible(proposed);
        return prior.Keys.Union(next.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(field => !string.Equals(prior.GetValueOrDefault(field), next.GetValueOrDefault(field), StringComparison.Ordinal))
            .Select(field => DescribeField(before.Title, field, prior.GetValueOrDefault(field), next.GetValueOrDefault(field)));
    }

    /// <summary>Shows one approved field delta without losing a clear or an originally unset value.</summary>
    private static string DescribeField(string title, string field, string? before, string? after) =>
        $"{title} · {field}: {before ?? "(empty)"} → {after ?? "(remove)"}";

    /// <summary>Names the exact approved maintenance action in familiar Library terms.</summary>
    private static string MaintenanceHeading(NativeMaintenanceAction action) => action switch
    {
        NativeMaintenanceAction.WriteCatalogTags => "Edit native catalog fields",
        NativeMaintenanceAction.Move => "Move audio",
        NativeMaintenanceAction.Copy => "Copy audio",
        NativeMaintenanceAction.Repoint => "Repoint catalog records",
        NativeMaintenanceAction.RemoveCatalog => "Remove catalog records",
        NativeMaintenanceAction.DeleteAudio => "Delete audio and remove catalog records",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    /// <summary>Names the exact approved catalog and file direction.</summary>
    private static string TagHeading(NativeTagEffectDirection direction) => direction switch
    {
        NativeTagEffectDirection.CatalogOnly => "Edit native catalog fields",
        NativeTagEffectDirection.FileToCatalog => "Read file tags into the catalog",
        NativeTagEffectDirection.CatalogToFile => "Write catalog tags to audio",
        _ => throw new ArgumentOutOfRangeException(nameof(direction))
    };
}
