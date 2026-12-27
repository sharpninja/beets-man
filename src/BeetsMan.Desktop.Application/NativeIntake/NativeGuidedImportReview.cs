using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Application.NativeIntake;

public sealed partial class NativeGuidedImportHandlers
{
    private async Task InspectSelectedRootAsync(NativeImportOwner scope, NativeImportRoot root, NativeGuidedImportMode initialMode,
        ImmutableArray<NativeImportPreparedSource>.Builder attempts, CancellationToken token)
    {
        var mode = root.RetagTarget is null ? initialMode : NativeGuidedImportMode.Retag;
        var positioned = root with { Descriptor = root.Descriptor with { Ordinal = attempts.Count } };
        if (root.RetagTarget is not null || root.MemberNames is not null ||
            !Directory.Exists(root.Path) && !string.Equals(Path.GetExtension(root.Path), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            attempts.Add(await InspectAsync(scope, positioned, new(root.Descriptor.Id, mode, ImportChoiceKind.Unspecified),
                null, token).ConfigureAwait(false));
            return;
        }

        NativeImportInspectedSource observed;
        try { observed = await files.InspectAsync(root.Path, root.Descriptor.Id, token).ConfigureAwait(false); }
        catch (Exception error) when (IsFileError(error))
        {
            attempts.Add(FailedInspection(positioned, new(root.Descriptor.Id, mode, ImportChoiceKind.Unspecified), error));
            return;
        }

        var groups = observed.Members.GroupBy(member =>
        {
            var tags = member.Tags;
            return string.IsNullOrWhiteSpace(tags.Album)
                ? (Album: string.Empty, Artist: member.Source.Name)
                : (Album: tags.Album, Artist: tags.AlbumArtist.ToUpperInvariant());
        }).ToArray();
        if (groups.Length <= 1)
        {
            positioned = positioned with { AlbumContext = groups.Length == 1 && groups[0].Key.Album.Length > 0 };
            attempts.Add(await InspectAsync(scope, positioned, new(root.Descriptor.Id, mode, ImportChoiceKind.Unspecified),
                null, token, observed).ConfigureAwait(false));
            return;
        }

        foreach (var group in groups)
        {
            var first = group.First();
            var album = group.Key.Album;
            var label = album.Length == 0 ? Path.GetFileName(first.Source.Name) : album;
            var identity = FormattableString.Invariant($"{root.Descriptor.Id:N}\n{first.Source.Ordinal}\n{label}");
            var id = new Guid(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
            var subgroup = positioned with
            {
                Descriptor = new(id, attempts.Count, label),
                MemberNames = [.. group.Select(member => member.Source.Name)],
                AlbumContext = album.Length > 0
            };
            attempts.Add(await InspectAsync(scope, subgroup, new(id, mode, ImportChoiceKind.Unspecified),
                null, token, observed).ConfigureAwait(false));
        }
    }

    private async Task<NativeImportPreparedSource> InspectAsync(NativeImportOwner scope, NativeImportRoot root,
        NativeImportDecision decision, string? provider, CancellationToken token, NativeImportInspectedSource? retained = null)
    {
        var data = new NativeImportSourceIntent(root.Descriptor, root.Path, null, [], decision, null, root.RetagTarget);
        try
        {
            var inspected = retained ?? await files.InspectAsync(root.Path, root.Descriptor.Id, token, root.MemberNames).ConfigureAwait(false);
            if (root.MemberNames is { } names)
                inspected = RescopeMembers(inspected, names, root.Descriptor.Id);
            if (inspected.Members.IsDefaultOrEmpty)
                return MarkFailure(new(root, [], data, null, false), "native-import-no-supported-audio");
            data = data with
            {
                ArchiveSha256 = inspected.ArchiveSha256,
                Members = [.. inspected.Members.Select(member => member.Source)]
            };
            var prepared = new NativeImportPreparedSource(root, inspected.Members, data, null, false);
            if (root.RetagTarget is not null || provider is null && decision.Choice != ImportChoiceKind.UseMatch)
                return await PlanAsync(scope, prepared, decision, token).ConfigureAwait(false);
            var first = inspected.Members[0];
            // 2026-12-27: Keep the Direct catalog scope and use the desktop listener preference for FR-MEDIAWORKFLOW-001#ac-explicit-provider.
            var subject = new MetadataLookupSubject(metadataListener ?? scope.OriginInstanceId, MetadataConsumer.GuidedImport,
                root.Descriptor.Id.ToString("N"), scope.Binding.LocalCatalogId);
            var lookup = await files.WithMemberFileAsync(data, first.Source, path => metadata.LookupAsync(
                new LookupMetadata(subject, new MetadataLookupFacts(Album: NullIfEmpty(first.Tags.Album),
                    Artist: NullIfEmpty(first.Tags.AlbumArtist) ?? NullIfEmpty(first.Tags.Artist),
                    TrackTitle: NullIfEmpty(first.Tags.Title), EmbeddedFile: path), provider), token), token).ConfigureAwait(false);
            if (lookup is not Outcome<MetadataLookupResult>.Success { Value: var result } || result.Subject != subject ||
                result.Required != MetadataCapability.Album || provider is not null && result.Provider.Id != provider)
                return prepared with { Intent = data with { Diagnostic = "native-import-provider-unavailable" } };
            result = result with
            {
                Candidates = [.. result.Candidates.Select(candidate => candidate with { Tracks = candidate.Tracks.IsDefault ? [] : candidate.Tracks })],
                Alternatives = result.Alternatives.IsDefault ? [] : result.Alternatives
            };
            prepared = prepared with { Lookup = result, Intent = data with { Lookup = result } };
            return await PlanAsync(scope, prepared, decision, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return FailedInspection(root, decision, error);
        }
    }

    private NativeImportPreparedSource FailedInspection(NativeImportRoot root, NativeImportDecision decision, Exception error)
    {
        log.LogWarning(error, "Could not inspect native import source {SourceId}.", root.Descriptor.Id);
        var diagnostic = error is NativeImportFileException native ? native.Code :
            error is InvalidDataException ? "native-import-archive-invalid" : "native-import-source-unavailable";
        return MarkFailure(new(root, [], new(root.Descriptor, root.Path, null, [], decision, null, root.RetagTarget), null, false), diagnostic);
    }

    private static NativeImportInspectedSource RescopeMembers(NativeImportInspectedSource inspected, ImmutableArray<string> names, Guid group)
    {
        var observed = inspected.Members.ToDictionary(member => member.Source.Name, StringComparer.Ordinal);
        if (names.Any(name => !observed.ContainsKey(name))) throw new NativeImportFileException("native-import-source-changed");
        return inspected with
        {
            Members = [.. names.Select((name, ordinal) =>
            {
                var member = observed[name];
                return member with { Source = member.Source with { MemberId = NativeImportFiles.MemberId(group, ordinal, name), Ordinal = ordinal } };
            })]
        };
    }

    private async Task<NativeImportPreparedSource> PlanAsync(NativeImportOwner scope, NativeImportPreparedSource source,
        NativeImportDecision decision, CancellationToken token)
    {
        var intent = source.Intent with { Decision = decision, Plan = null, Lookup = source.Lookup, Release = null };
        source = source with { Intent = intent, Ready = false };
        if (source.Root.RetagTarget is not null && decision.Mode != NativeGuidedImportMode.Retag ||
            source.Root.RetagTarget is null && decision.Mode == NativeGuidedImportMode.Retag)
            return source with { Intent = intent with { Diagnostic = "native-import-mode-source-mismatch" } };
        if (source.Members.IsDefaultOrEmpty)
            return MarkFailure(source, intent.Diagnostic ?? "native-import-no-supported-audio");
        if (source.Lookup is { Status: MetadataLookupStatus.Unsupported })
            return source with { Intent = intent with { Diagnostic = "native-import-provider-unsupported" } };
        if (decision.Choice == ImportChoiceKind.UseMatch && source.Lookup is null)
            return source with { Intent = intent with { Diagnostic = "native-import-provider-unavailable" } };
        if (source.Intent.ArchiveSha256 is not null && decision.Mode is not NativeGuidedImportMode.Copy)
            return source with { Intent = intent with { Diagnostic = "native-import-archive-copy-required" } };

        var selected = decision.Candidate;
        MetadataCandidate? match = null;
        if (decision.Choice == ImportChoiceKind.UseMatch)
        {
            if (selected is null || source.Lookup is not { Status: MetadataLookupStatus.MatchForReview } lookup ||
                selected.ProviderId != lookup.Provider.Id ||
                lookup.Candidates.Where(candidate => candidate.Id == selected.CandidateId).Take(2).ToArray() is not [var exact])
                return source with { Intent = intent with { Diagnostic = "native-import-match-not-reviewed" } };
            match = exact;
            if (exact.Tracks.IsDefaultOrEmpty)
            {
                var detail = source.Release;
                if (!string.Equals(detail?.CandidateId, selected.CandidateId, StringComparison.Ordinal))
                {
                    if (metadata is not IGuidedImportReleaseLookup releases)
                        return source with { Intent = intent with { Diagnostic = "native-import-release-details-unavailable" } };
                    var read = await releases.LookupReleaseAsync(lookup, selected.CandidateId, token).ConfigureAwait(false);
                    if (read is not Outcome<MetadataReleaseDetail>.Success { Value: var release })
                        return source with { Intent = intent with { Diagnostic = "native-import-release-details-unavailable" } };
                    detail = release;
                }
                intent = intent with { Release = detail };
                source = source with { Intent = intent, Release = detail };
            }
        }
        else if (selected is not null)
            return source with { Intent = intent with { Diagnostic = "native-import-match-not-reviewed" } };

        var proposed = source.Members.Select(member => DraftMember(scope, source, decision.Mode, member, match, intent.Release)).ToArray();
        if (proposed.Any(member => member is null))
            return source with { Intent = intent with { Diagnostic = match is null
                ? "native-import-inplace-owner-mismatch" : "native-import-match-track-mapping-unavailable" } };
        var members = proposed.OfType<NativeImportGroupMember>().ToArray();
        var hasAlbumContext = decision.Mode != NativeGuidedImportMode.Retag &&
            (source.Root.AlbumContext ?? (members.Length > 1 || Directory.Exists(source.Root.Path)));
        var album = hasAlbumContext ? BuildAlbum(members, ReleaseId(selected)) : null;
        if (hasAlbumContext && album is null)
            return source with { Intent = intent with { Diagnostic = "native-import-album-context-ambiguous" } };

        var preview = await worker.ExecuteAsync(new NativeWorkerRequest(NativeWorkerOperation.PreviewImportGroup,
            Locations(scope.Binding), ImportGroup: new(Preview: new(decision.Mode, members, album))), token).ConfigureAwait(false);
        if (preview is not { Status: NativeWorkerStatus.Success, ImportGroup.Plan: { } plan } ||
            plan.Members.Length != members.Length || !plan.Members.Select(member => member.MemberId).SequenceEqual(members.Select(member => member.MemberId)))
            return source with { Intent = intent with { Diagnostic = preview.Code ?? "native-import-native-preview-unavailable" } };
        return await ReviewCollisionAsync(scope, source, intent, plan, token).ConfigureAwait(false);
    }

    private static NativeImportGroupMember? DraftMember(NativeImportOwner scope, NativeImportPreparedSource source,
        NativeGuidedImportMode mode, NativeImportInspectedMember member, MetadataCandidate? match, MetadataReleaseDetail? detail)
    {
        var tags = member.Tags;
        var before = source.Root.RetagBefore;
        var root = scope.Binding.MusicRoot;
        var sourcePath = Directory.Exists(source.Root.Path)
            ? Path.Combine(source.Root.Path, Path.Combine(member.Source.Name.Split('/'))) : source.Root.Path;
        var relative = mode is NativeGuidedImportMode.InPlace or NativeGuidedImportMode.Retag
            ? NativeImportFiles.RelativeToRoot(root, sourcePath) : null;
        if (mode is NativeGuidedImportMode.InPlace or NativeGuidedImportMode.Retag && relative is null)
            return null;
        if (match is { MediumPosition: { } medium } && tags.DiscNumber > 0 && medium != tags.DiscNumber)
            return null;
        MetadataTrackCandidate? matchedTrack = null;
        if (match is not null)
        {
            var tracks = ReviewedTracks(match, detail, tags.DiscNumber);
            if (tracks.IsDefaultOrEmpty) return null;
            var trackNumber = tags.TrackNumber;
            var found = tracks.Where(track => track.Number == trackNumber ||
                trackNumber == 0 && tracks.Length == 1 && source.Members.Length == 1).Take(2).ToArray();
            if (found is not [var exact] || string.IsNullOrWhiteSpace(exact.Title)) return null;
            matchedTrack = exact;
        }

        var albumTitle = NullIfEmpty(match?.Album) ?? NullIfEmpty(match?.Title) ?? tags.Album;
        var albumArtist = NullIfEmpty(match?.AlbumArtist) ?? NullIfEmpty(match?.Artist) ?? tags.AlbumArtist;
        var artist = NullIfEmpty(matchedTrack?.Artist) ?? (source.Members.Length == 1 ? NullIfEmpty(match?.Artist) : null) ?? tags.Artist;
        var title = NullIfEmpty(matchedTrack?.Title) ?? NullIfEmpty(tags.Title) ?? Path.GetFileNameWithoutExtension(member.Source.Name);
        var fields = MergeFields(before?.Fields ?? [], tags.Fields, ReleaseId(source.Intent.Decision.Candidate), mode);
        var proposed = new NativeEntityRecord(NativeEntityKind.Item, before?.NativeKey ?? 0, title, artist, albumTitle, albumArtist,
            before?.AlbumNativeKey, relative, tags.Genre, tags.Year, tags.TrackNumber, tags.DiscNumber, tags.DurationSeconds,
            before?.IdentityDigest ?? string.Empty, fields);
        return new(member.Source.MemberId, member.Source.Ordinal, member.Source.MediaSha256, member.Source.MediaSize,
            member.Extension, proposed, before, source.Root.RetagTarget?.StableTrackId, source.Root.RetagTarget?.ExpectedRevision);
    }

    private static ImmutableArray<MetadataTrackCandidate> ReviewedTracks(MetadataCandidate match, MetadataReleaseDetail? detail, int disc)
    {
        if (detail is null) return match.Tracks;
        if (disc <= 0) return detail.Media is [var sole] ? sole.Tracks : [];
        return detail.Media.FirstOrDefault(medium => medium.Position == disc)?.Tracks ?? [];
    }

    private static string? ReleaseId(NativeImportCandidateKey? candidate)
    {
        const string prefix = "musicbrainz:";
        return candidate is not null && string.Equals(candidate.ProviderId, MetadataProviderPreferences.MusicBrainz, StringComparison.Ordinal) &&
            candidate.CandidateId.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(candidate.CandidateId.AsSpan(prefix.Length), "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;
    }

    private static NativeEntityRecord? BuildAlbum(NativeImportGroupMember[] members, string? releaseId)
    {
        var first = members[0].Proposed;
        if (string.IsNullOrWhiteSpace(first.Album) || members.Any(member =>
            !string.Equals(member.Proposed.Album, first.Album, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(member.Proposed.AlbumArtist, first.AlbumArtist, StringComparison.OrdinalIgnoreCase)))
            return null;
        NativeField[] fields = releaseId is null ? [] : [new("mb_albumid", NativeFieldKind.Text, releaseId)];
        return new(NativeEntityKind.Album, 0, first.Album, first.AlbumArtist, first.Album, first.AlbumArtist,
            null, null, first.Genre, first.Year, 0, 0, 0, string.Empty, fields);
    }

    private static NativeField[] MergeFields(IEnumerable<NativeField> before, ImmutableArray<NativeField> tags,
        string? releaseId, NativeGuidedImportMode mode)
    {
        var typed = before.ToDictionary(field => field.Name, StringComparer.Ordinal);
        foreach (var tag in tags) typed[tag.Name] = tag;
        if (mode == NativeGuidedImportMode.Retag)
        {
            foreach (var name in new[] { "title", "artist", "album", "albumartist", "genre", "year", "track", "disc", "length" })
                typed.Remove(name);
        }
        if (releaseId is not null) typed["mb_albumid"] = new("mb_albumid", NativeFieldKind.Text, releaseId);
        return [.. typed.Values.OrderBy(field => field.Name, StringComparer.Ordinal)];
    }

    private static NativeImportPreparedSource MarkFailure(NativeImportPreparedSource source, string code) =>
        source with { Intent = source.Intent with { Diagnostic = code }, Ready = source.Intent.Decision.Choice is
            ImportChoiceKind.KeepTags or ImportChoiceKind.Skip };

    private static NativeStoredImport WithReview(NativeStoredImport value)
    {
        var approvalId = Guid.NewGuid();
        var intent = value.Active.Select(source => source.Intent).ToImmutableArray();
        var approval = value.Active.All(source => source.Ready) && value.Active.Length > 0
            ? new NativeImportApproval(value.Review.Id, value.Review.Revision, approvalId,
                ApprovalDigest(new(value.Owner, value.Review.Id, value.Review.Revision, approvalId, intent, Producer(value.Input))))
            : null;
        var sources = value.Active.Select(source => new NativeImportSourceReview(source.Root.Descriptor, source.Intent.Decision,
            source.Lookup, source.Intent.Plan, source.Intent.Diagnostic, source.Intent.Members, source.Intent.CollisionOffer?.CanReplace == true)).ToImmutableArray();
        return value with { Review = new(value.Review.Id, value.Review.Revision, sources, approval), Execution = null };
    }

    private static NativeImportProducerIntent? Producer(NativeImportInput input) => input is NativeImportInput.PublishedMedia media
        ? new(media.JobId, media.JobRevision, media.Members) : null;

    private static string ApprovalDigest(NativeImportApprovalProof proof) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(proof, NativeIntakeJson.Default.NativeImportApprovalProof)));

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
