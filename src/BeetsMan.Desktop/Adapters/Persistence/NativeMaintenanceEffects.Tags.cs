using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed partial class NativeMaintenanceEffects
{
    private async Task<Outcome<bool>> WriteTagsAsync(NativeLibraryBinding binding, NativeMaintenanceReview review, Guid operationId,
        int position, CancellationToken token)
    {
        var item = review.Items[position];
        var pinned = item.Source!;
        var read = await ReadProgressAsync(review, operationId, token).ConfigureAwait(false);
        if (read is not Outcome<NativeMaintenanceProgress>.Success { Value: var progress })
            return CopyFailure<NativeMaintenanceProgress, bool>(read);
        var checkpoint = progress.Files[position];
        var effect = ChildOperation(operationId, item.Entity.StableId);
        if (checkpoint.DestinationVerified &&
            await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, pinned.RelativePath, token).ConfigureAwait(false) != checkpoint.Destination)
            return Pending<bool>("native-maintenance-tag-destination-changed");

        var replaced = await NativeSelectiveTagFileOwner.ReplaceAsync(binding, effect, pinned, checkpoint.Destination,
            EmbeddedFields(review, item), (prepared, ct) => RecordFileAsync(review, operationId, position,
                checkpoint with { Destination = prepared }, ct), token).ConfigureAwait(false);
        if (replaced is not Outcome<NativeMaintenanceMedia>.Success { Value: var actual })
            return CopyFailure<NativeMaintenanceMedia, bool>(replaced);

        var saved = await RecordFileAsync(review, operationId, position, checkpoint with
        {
            Destination = actual,
            DestinationVerified = true
        }, token).ConfigureAwait(false);
        if (saved is Outcome<bool>.Success)
            await new NativeSelectiveTagFileOwner(logger).CleanupAsync(binding, effect, pinned, token).ConfigureAwait(false);
        return saved;
    }

    private static ImmutableArray<NativeField> EmbeddedFields(NativeMaintenanceReview review, NativeMaintenanceItem item)
    {
        var parent = review.Albums.FirstOrDefault(album => album.StableId == item.AlbumId);
        var fields = parent is null ? item.Entity.Fields : parent.Fields.AddRange(item.Entity.Fields);
        return [.. fields.Select(change => change.Proposed).GroupBy(field => field.Name, StringComparer.Ordinal).Select(group => group.Last())];
    }
}
