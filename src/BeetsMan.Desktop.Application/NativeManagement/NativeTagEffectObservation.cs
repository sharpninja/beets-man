using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeManagement;

public sealed partial class NativeTagEffectHandlers
{
    /// <summary>Observes the complete ordered selection in one stock catalog snapshot.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write pins explicitly selected Albums and Items within the same native observation.</remarks>
    private async Task<Outcome<TagObservation>> ObserveAsync(ImmutableArray<NativeCatalogTagTarget> requested, RequestContext context,
        CancellationToken token)
    {
        if (requested.IsDefaultOrEmpty || requested.DistinctBy(target => (target.Kind, target.StableEntityId)).Count() != requested.Length ||
            requested.Any(target => target.StableEntityId == Guid.Empty || !Enum.IsDefined(target.Kind) || target.ExpectedNativeRevision <= 0))
            return Invalid<TagObservation>("native-tag-effect-selection-invalid");

        var resolved = await owners.ResolveAsync(context, writable: true, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeManagementCatalogOwner>.Success { Value: var owner })
            return Forward<NativeManagementCatalogOwner, TagObservation>(resolved);
        var binding = owner.Binding;
        var ownerScope = NativeCatalogScope.FromBinding(binding);
        if (requested.Any(target => target.Owner != ownerScope))
            return Conflict<TagObservation>("native-tag-effect-owner-changed", binding.Revision);

        var selected = ImmutableArray.CreateBuilder<NativeEntityKey>(requested.Length);
        foreach (var target in requested)
        {
            var key = await mappings.ReadNativeEntityKeyAsync(binding.LibraryId, binding.LocalCatalogId, target.Kind,
                target.StableEntityId, token).ConfigureAwait(false);
            if (key is not Outcome<NativeEntityKey?>.Success { Value: var mapped })
                return Forward<NativeEntityKey?, TagObservation>(key);
            if (mapped is null || mapped.LastObservedRevision != target.ExpectedNativeRevision)
                return Conflict<TagObservation>("native-tag-effect-target-stale", mapped?.LastObservedRevision);
            selected.Add(mapped);
        }

        var scope = Scope(owner);
        var keys = selected.ToImmutable();
        var itemKeys = NativeKeys(keys, NativeEntityKind.Item);
        var albumKeys = NativeKeys(keys, NativeEntityKind.Album);
        var reply = await worker.ExecuteAsync(new(NativeWorkerOperation.PreviewMaintenancePaths, Locations(binding),
            Maintenance: new(scope, Guid.Empty, itemKeys, AlbumKeys: albumKeys)), token).ConfigureAwait(false);
        if (reply is not { Status: NativeWorkerStatus.Success, Maintenance: { } stock })
            return WorkerFailure<TagObservation>(reply, "native-tag-effect-inspection-unavailable");
        if (!MatchesKeys(stock, itemKeys, albumKeys) || !NativeReplicaEnrollmentProtocol.IsScopeDigest(stock.CatalogFingerprint) ||
            !NativeReplicaEnrollmentProtocol.IsScopeDigest(stock.ConfigurationFingerprint))
            return Conflict<TagObservation>("native-tag-effect-stock-observation-invalid");

        var candidates = stock.Albums.Concat(stock.Items).ToDictionary(row => (row.Kind, row.NativeKey));
        var entities = ImmutableArray.CreateBuilder<NativeMaintenanceEntity>(keys.Length);
        foreach (var key in keys)
        {
            if (!candidates.TryGetValue((key.EntityKind, key.NativeKey), out var native) ||
                !string.Equals(native.IdentityDigest, key.NativeIdentityDigest, StringComparison.Ordinal))
                return Conflict<TagObservation>("native-tag-effect-identity-changed", key.LastObservedRevision);
            entities.Add(new(key.StableEntityId, key.LastObservedRevision, native, []));
        }

        var current = await owners.ResolveAsync(context, writable: true, token).ConfigureAwait(false);
        if (current is not Outcome<NativeManagementCatalogOwner>.Success { Value: var active })
            return Forward<NativeManagementCatalogOwner, TagObservation>(current);
        if (active != owner)
            return Conflict<TagObservation>("native-tag-effect-owner-changed", active.Binding.Revision);

        var observation = new NativeMaintenanceObservation(keys.Max(key => key.LastObservedRevision),
            stock.CatalogFingerprint, stock.ConfigurationFingerprint);
        return Success(new TagObservation(owner, scope, observation, entities.ToImmutable()));
    }

    private static ImmutableArray<long> NativeKeys(ImmutableArray<NativeEntityKey> keys, NativeEntityKind kind) =>
        [.. keys.Where(key => key.EntityKind == kind).Select(key => key.NativeKey)];

    private static bool MatchesKeys(NativeMaintenanceWorkerReadback stock, ImmutableArray<long> items, ImmutableArray<long> albums) =>
        !stock.Items.IsDefault && !stock.Albums.IsDefault &&
        stock.Items.All(row => row.Kind == NativeEntityKind.Item) &&
        stock.Albums.All(row => row.Kind == NativeEntityKind.Album) &&
        stock.Items.Select(row => row.NativeKey).SequenceEqual(items) &&
        stock.Albums.Select(row => row.NativeKey).SequenceEqual(albums);

    /// <summary>Recognizes the same supported fields used by native inspection before issuing a draft.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection and ac-native-update-write refuse unsupported or read-only fields before approval.</remarks>
    private static bool ValidProposals(NativeEntityKind kind, ImmutableArray<NativeField> fields) =>
        !fields.IsDefaultOrEmpty && fields.All(field => field is not null && ValidValue(kind, field)) &&
        fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() == fields.Length;

    private static bool ValidValue(NativeEntityKind kind, NativeField field)
    {
        if (NativeFieldCapabilities.GetSupported(kind, field.Name) is not { Disposition: NativeFieldDisposition.Editable } capability ||
            !string.Equals(capability.Name, field.Name, StringComparison.Ordinal) || capability.ValueKind != field.Kind ||
            field.Value is null || field.Value.Length > 4096 || field.Value.Any(char.IsControl))
            return false;
        return field.Kind != NativeFieldKind.Integer ||
            (int.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
                (field.Name != "year" || value <= 9999));
    }

    private static bool Editable(NativeEntityKind kind, string field) =>
        NativeFieldCapabilities.GetSupported(kind, field) is { Disposition: NativeFieldDisposition.Editable } capability &&
        string.Equals(capability.Name, field, StringComparison.Ordinal);

    private static NativeMaintenanceEntity WithCatalogChanges(NativeMaintenanceEntity entity, ImmutableArray<NativeField> proposed) =>
        entity with { Fields = [.. proposed.Select(field => new NativeMaintenanceFieldDelta(ReadLogicalField(entity.Before, field.Name), field))] };

    private static NativeField ReadLogicalField(NativeEntityRecord native, string field) => field switch
    {
        "genre" => new(field, NativeFieldKind.Text, native.Genre),
        "year" => new(field, NativeFieldKind.Integer, native.Year.ToString(CultureInfo.InvariantCulture)),
        "track" => new(field, NativeFieldKind.Integer, native.TrackNumber.ToString(CultureInfo.InvariantCulture)),
        "disc" => new(field, NativeFieldKind.Integer, native.DiscNumber.ToString(CultureInfo.InvariantCulture)),
        "title" => new(field, NativeFieldKind.Text, native.Title),
        "artist" => new(field, NativeFieldKind.Text, native.Artist),
        "album" => new(field, NativeFieldKind.Text, native.Album),
        "albumartist" => new(field, NativeFieldKind.Text, native.AlbumArtist),
        _ => throw new ArgumentException("The checked native field is unavailable.", nameof(field))
    };
}
