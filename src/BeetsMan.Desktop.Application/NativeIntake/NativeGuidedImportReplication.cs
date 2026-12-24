using System.Collections.Immutable;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeIntake;

public sealed partial class NativeGuidedImportHandlers
{
    /// <summary>Attaches only the source owner's verified audio to each stock Item effect before its outbox entry is accepted.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARYREPLICA-001#ac-durable-reconciliation retain the reviewed predecessor for replacement and preserve stock operation digests.</remarks>
    private static bool TryCollectPublishedEffects(NativeStoredImport payload, NativeImportExecution execution,
        out ImmutableArray<NativeCatalogEffectProof> effects)
    {
        var published = ImmutableArray.CreateBuilder<NativeCatalogEffectProof>();
        effects = [];
        if (payload.Active.Length != execution.Sources.Length)
            return false;
        for (var index = 0; index < execution.Sources.Length; index++)
        {
            var progress = execution.Sources[index];
            var source = payload.Active[index].Intent;
            if (source.Source.Id != progress.SourceId || progress.Phase != NativeImportPhase.Completed || progress.Result is null)
                return false;
            if (progress.Result.Disposition is not (NativeImportDisposition.Imported or NativeImportDisposition.Replaced))
            {
                published.AddRange(progress.Effects);
                continue;
            }
            if (source.Plan is not { } plan || !TryAttachMedia(plan, progress, published))
                return false;
        }
        effects = published.ToImmutable();
        return true;
    }

    /// <summary>Matches each ordered reviewed member, file-owner observation and stock child before admitting media.</summary>
    private static bool TryAttachMedia(NativeImportGroupPlan plan, NativeImportExecutionSource progress,
        ImmutableArray<NativeCatalogEffectProof>.Builder published)
    {
        var replacement = plan.Collision is { Choice: NativeImportCollisionChoice.Replace } collision ? collision.Targets : null;
        var albumCount = plan.Album is null ? 0 : 1;
        if (progress.Effects.Length != albumCount + plan.Members.Length || progress.Files.Length != plan.Members.Length ||
            replacement is not null && replacement.Length != plan.Members.Length)
            return false;
        if (albumCount != 0)
            published.Add(progress.Effects[0]);
        for (var position = 0; position < plan.Members.Length; position++)
        {
            var member = plan.Members[position];
            var actual = progress.Files[position];
            var effect = progress.Effects[position + albumCount];
            var target = replacement?[position];
            var media = new NativeImportedMedia(actual.RelativePath, actual.Size, actual.Sha256, target?.Audio?.Sha256);
            if (actual.MemberId != member.MemberId || actual.Size != member.MediaSize ||
                !string.Equals(actual.Sha256, member.MediaSha256, StringComparison.Ordinal) ||
                target is not null && (target.MemberId != actual.MemberId ||
                    !string.Equals(target.RelativePath, actual.RelativePath, StringComparison.Ordinal)) ||
                !media.Matches(effect.Approval.Intent))
                return false;
            published.Add(effect with { ImportMedia = media });
        }
        return true;
    }
}
