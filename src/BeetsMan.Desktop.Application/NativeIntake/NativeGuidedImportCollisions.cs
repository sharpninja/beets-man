using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeIntake;

public sealed partial class NativeGuidedImportHandlers
{
    private static readonly StringComparer ImportPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private async Task<NativeImportPreparedSource> ReviewCollisionAsync(NativeImportOwner scope, NativeImportPreparedSource source,
        NativeImportSourceIntent intent, NativeImportGroupPlan ordinary, CancellationToken token)
    {
        NativeImportCollisionOffer? offered;
        try
        {
            offered = await ObserveCollisionAsync(scope, intent, ordinary, token).ConfigureAwait(false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return source with { Intent = intent with { Diagnostic = error is NativeImportFileException failure ?
                failure.Code : "native-import-duplicate-observation-unavailable" } };
        }

        var decision = intent.Decision;
        if (offered is null)
        {
            if (decision.Collision != NativeImportCollisionChoice.None)
                return source with { Intent = intent with { Plan = ordinary, Diagnostic = "native-import-duplicate-review-changed" } };
            return source with { Intent = intent with { Plan = ordinary, Diagnostic = null, CollisionOffer = null },
                Ready = decision.Choice != ImportChoiceKind.Unspecified };
        }
        var proposed = ordinary with { Duplicate = offered.Incumbent };
        var previous = source.Intent.CollisionOffer;
        intent = intent with { Plan = proposed, CollisionOffer = offered, Diagnostic = "native-import-duplicate" };
        if (decision.Choice == ImportChoiceKind.Skip || decision.Collision == NativeImportCollisionChoice.Skip)
            return source with { Intent = intent, Ready = true };
        if (decision.Collision == NativeImportCollisionChoice.None)
            return source with { Intent = intent };
        if (previous is null || !SameOffer(previous, offered))
            return source with { Intent = intent with { Decision = intent.Decision with { Collision = NativeImportCollisionChoice.None },
                Diagnostic = "native-import-duplicate-review-changed" } };
        if (decision.Collision == NativeImportCollisionChoice.Replace && !offered.CanReplace)
            return source with { Intent = intent with { Diagnostic = "native-import-replace-target-unavailable" } };

        var targets = decision.Collision == NativeImportCollisionChoice.Replace
            ? offered.Targets : await FindAlternatesAsync(scope, ordinary, token).ConfigureAwait(false);
        if (targets.IsDefaultOrEmpty)
            return source with { Intent = intent with { Diagnostic = "native-import-duplicate-alternate-unavailable" } };
        var choice = new NativeImportCollisionPlan(decision.Collision, offered.Incumbent, ordinary.Members, ordinary.Album, [.. targets]);
        var preview = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.PreviewImportGroup,
            Locations(scope.Binding), ImportGroup: new(Preview: new(ordinary.Mode, ordinary.Members, ordinary.Album, choice))), token).ConfigureAwait(false);
        return preview is { Status: NativeWorkerStatus.Success, ImportGroup.Plan: { Duplicate: null, Collision: not null } resolved } ?
            source with { Intent = intent with { Plan = resolved, Diagnostic = null }, Ready = decision.Choice != ImportChoiceKind.Unspecified } :
            source with { Intent = intent with { Diagnostic = preview.Code ?? "native-import-duplicate-review-changed" } };
    }

    private async Task<NativeImportCollisionOffer?> ObserveCollisionAsync(NativeImportOwner scope, NativeImportSourceIntent source, NativeImportGroupPlan plan,
        CancellationToken token)
    {
        if (plan.Mode == NativeGuidedImportMode.Retag) return null;
        var duplicate = plan.Duplicate;
        var mayReplace = plan.Mode is NativeGuidedImportMode.Copy or NativeGuidedImportMode.Move;
        var occupied = plan.Members.Select(member => member.Proposed.RelativeAudioPath!).Where(path =>
            mayReplace && (File.Exists(NativeImportFiles.RootedPath(scope.Binding.MusicRoot, path)) ||
                Directory.Exists(NativeImportFiles.RootedPath(scope.Binding.MusicRoot, path))))
            .ToHashSet(ImportPathComparer);
        if (duplicate is null && occupied.Count == 0) return null;

        var items = duplicate?.Items ?? [];
        var eligible = mayReplace && items.Length > 0 && plan.Members.Length == occupied.Count &&
            plan.Members.All(member => items.Count(item => ImportPathComparer.Equals(item.RelativeAudioPath,
                member.Proposed.RelativeAudioPath)) == 1 && !NativeImportFiles.SameSourceAndTarget(source,
                scope.Binding.MusicRoot, member.Proposed.RelativeAudioPath!, member.Ordinal));
        ImmutableArray<NativeEntityKey> keys = [];
        if (eligible)
        {
            var observed = await entityKeys.ReadNativeEntityKeysAsync(scope.Binding.LibraryId, scope.Binding.LocalCatalogId, token)
                .ConfigureAwait(false);
            if (observed is Outcome<ImmutableArray<NativeEntityKey>>.Success { Value: var values }) keys = values;
        }

        var targets = ImmutableArray.CreateBuilder<NativeImportCollisionTarget>(plan.Members.Length);
        foreach (var member in plan.Members)
        {
            var path = member.Proposed.RelativeAudioPath!;
            var incumbent = eligible ? items.Single(item => ImportPathComparer.Equals(item.RelativeAudioPath, path)) : null;
            var stamp = occupied.Contains(path) ? await files.InspectIncumbentAsync(scope.Binding.MusicRoot, path, token).ConfigureAwait(false) : null;
            var key = incumbent is null ? null : keys.FirstOrDefault(observation => observation.EntityKind == NativeEntityKind.Item &&
                observation.NativeKey == incumbent.NativeKey && observation.NativeIdentityDigest == incumbent.IdentityDigest);
            targets.Add(new(member.MemberId, path, incumbent, key?.StableEntityId, key?.LastObservedRevision, stamp));
        }
        return new(duplicate ?? new(null, []), targets.MoveToImmutable());
    }

    private async Task<ImmutableArray<NativeImportCollisionTarget>> FindAlternatesAsync(NativeImportOwner scope, NativeImportGroupPlan plan,
        CancellationToken token)
    {
        var catalog = await InspectCatalogAsync(scope.Binding, token).ConfigureAwait(false);
        if (catalog is not Outcome<NativeCatalogInspection>.Success { Value: var current }) return [];
        var claims = current.Items.Select(item => item.RelativeAudioPath).OfType<string>().ToHashSet(ImportPathComparer);
        var result = ImmutableArray.CreateBuilder<NativeImportCollisionTarget>(plan.Members.Length);
        foreach (var member in plan.Members)
        {
            var normal = member.Proposed.RelativeAudioPath!;
            var chosen = plan.Mode == NativeGuidedImportMode.InPlace
                ? claims.Contains(normal) ? null : normal
                : AlternatePath(normal, scope.Binding.MusicRoot, claims);
            if (chosen is null) return [];
            claims.Add(chosen);
            result.Add(new(member.MemberId, chosen));
        }
        return result.MoveToImmutable();
    }

    private static string? AlternatePath(string relative, string root, HashSet<string> claimed)
    {
        if (!Occupied(relative)) return relative;
        var name = Path.GetFileNameWithoutExtension(relative);
        var extension = Path.GetExtension(relative);
        var parent = relative[..(relative.LastIndexOf('/') + 1)];
        for (var attempt = 2; attempt < 1000; attempt++)
        {
            var candidate = FormattableString.Invariant($"{parent}{name} ({attempt}){extension}");
            if (!Occupied(candidate)) return candidate;
        }
        return null;

        bool Occupied(string candidate)
        {
            if (claimed.Contains(candidate)) return true;
            var path = NativeImportFiles.RootedPath(root, candidate);
            return File.Exists(path) || Directory.Exists(path);
        }
    }

    private async Task<bool> ReplaceMappingsAreCurrentAsync(NativeLibraryBinding binding, NativeImportGroupPlan plan,
        CancellationToken token)
    {
        if (plan.Collision is not { Choice: NativeImportCollisionChoice.Replace } collision) return true;
        foreach (var target in collision.Targets)
        {
            if (target is not { Existing: { } existing, StableTrackId: { } stable, ExpectedTrackRevision: { } revision })
                return false;
            var represented = await entityKeys.ReadNativeEntityKeyAsync(binding.LibraryId, binding.LocalCatalogId,
                NativeEntityKind.Item, stable, token).ConfigureAwait(false);
            if (represented is not Outcome<NativeEntityKey?>.Success { Value: { } key } || key.LibraryId != binding.LibraryId ||
                key.LocalCatalogId != binding.LocalCatalogId || key.StableEntityId != stable || key.EntityKind != NativeEntityKind.Item ||
                key.NativeKey != existing.NativeKey || key.LastObservedRevision != revision ||
                !string.Equals(key.NativeIdentityDigest, existing.IdentityDigest, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool SameOffer(NativeImportCollisionOffer first, NativeImportCollisionOffer second) =>
        SameRecord(first.Incumbent.Album, second.Incumbent.Album) &&
        first.Incumbent.Items.Length == second.Incumbent.Items.Length &&
        first.Incumbent.Items.OrderBy(item => item.NativeKey).Zip(second.Incumbent.Items.OrderBy(item => item.NativeKey))
            .All(pair => SameRecord(pair.First, pair.Second)) &&
        first.Targets.Length == second.Targets.Length && first.Targets.Zip(second.Targets).All(pair =>
            pair.First with { Existing = pair.Second.Existing } == pair.Second && SameRecord(pair.First.Existing, pair.Second.Existing));

    private static bool SameRecord(NativeEntityRecord? first, NativeEntityRecord? second) =>
        first is null ? second is null : second is not null &&
            first with { Fields = second.Fields } == second && first.Fields.SequenceEqual(second.Fields);
}
