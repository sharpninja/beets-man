using System.IO.Compression;
using System.Text;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Testing;

/// <summary>Checks the reviewed inputs and independent native catalog and file observations for each import decision.</summary>
/// <remarks>2026-12-12: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
internal static class NativeImportModeAssertions
{
    internal enum Intake { AlbumFolder, Singleton, Zip }
    internal enum Mode { Copy, Move, InPlace, Retag }
    internal enum Status { Imported, Retagged, Duplicate, Skipped, Failed }
    internal enum Capability { AlbumLookup, DiscLookup }
    internal enum ProviderStatus { Resolved, Unsupported }
    internal enum MutationKind { PublishAudio, RemoveAudio, WriteNativeItem, WriteNativeAlbum, RemoveNativeItem }

    internal sealed record Selection(string Source, Intake Shape, Mode FileMode, ImportChoiceKind Choice, string? MatchId = null);
    internal sealed record ReviewedSource(Selection Selected, string[] Inputs, string[] ExactTargets, string[] AvailableMatches);
    internal sealed record Result(string Source, Status Disposition, string[] PublishedPaths, long? AlbumKey = null, long[]? ItemKeys = null);
    internal sealed record CatalogItem(long NativeKey, string Path, string Title, string? Album, long? AlbumKey = null);
    internal sealed record CatalogAlbum(long NativeKey, string Title, string Artist);
    internal sealed record AudioFile(string Path, string EmbeddedTitle, string Payload);
    internal sealed record State(CatalogItem[] Catalog, AudioFile[] Files, CatalogAlbum[] Albums);
    internal sealed record Review(ReviewedSource[] Entries, State Before, State After);
    internal sealed record Lookup(string ProviderId, Capability Capability, string Source, string[] Inputs);
    internal sealed record ProviderRoute(string ProviderId, Capability[] Offered, ProviderStatus Status, string[] Alternatives);
    internal sealed record Approval(Guid Token, ReviewedSource[] Entries);
    internal sealed record Mutation(Guid Approval, string Source, string Member, string Target, MutationKind Kind,
        long? NativeItemKey = null, long? NativeAlbumKey = null);
    internal sealed record RetryMutations(Guid Approval, Mutation[] Before, Mutation[] AfterRetry, Mutation[] AfterReplay);
    internal sealed record Journey(Review Review, ProviderRoute Configured, Lookup[] ReviewCalls, bool RejectedUnreviewed, State AfterUnreviewed,
        Result[] Results, State AfterImport, Review RetryReview, Result[] Retried, State AfterRetry, Result[] Replayed, State AfterReplay,
        RetryMutations Mutations, Lookup[] AllCalls, ProviderRoute Unsupported, ReviewedSource[] UnsupportedReview,
        Lookup[] AfterUnsupportedCalls, State AfterUnsupported);
    internal sealed record ProviderStep(Approval Approval, ProviderRoute Route, State Before, State After, Lookup[] Calls,
        Mutation[] BeforeEffects, Mutation[] AfterEffects);
    internal sealed record ApprovalAttempt(Guid Submitted, bool Applied, Result[] Results, State State, Approval? Pending,
        Lookup[] Calls, Mutation[] Effects);
    internal sealed record ProviderRecovery(ProviderStep Unsupported, bool RejectedUnsupported, State AfterRejected, ProviderStep Continued,
        Approval Prior, Approval? PriorPending, Approval? ContinuedPending, ApprovalAttempt Missing, ApprovalAttempt Wrong, ApprovalAttempt Superseded,
        bool Applied, Result[] Results, State AfterApply, Approval? AfterApplyPending, Lookup[] FinalCalls,
        Mutation[] FinalEffects, string ConfiguredProvider);

    // Both the mock and a production adapter expose independent native owner observations through this boundary.
    internal interface IImportJourneyPort
    {
        Approval Preview(Selection[] selections, string? providerOverride = null);
        bool TryApply(Guid approval, out Result[] results);
        void RepairArchive();
        ProviderRoute InspectProviderRoute();
        string InspectConfiguredProvider();
        Lookup[] InspectLookupCalls();
        void SelectProvider(string providerId);
    }

    // Bind these observations to the persisted draft and the physical/native store ports, outside the import dispatcher.
    internal interface IImportOwnerReadback
    {
        State Inspect();
        Approval? InspectPendingReview();
        Mutation[] InspectMutations();
    }

    internal const string AlbumProvider = "configured-album-provider";
    internal const string DiscOnlyProvider = "configured-disc-provider";
    internal const string MusicBrainz = "MusicBrainz";
    internal const string Embedded = "Embedded tags";
    internal const string OriginalMatch = "configured:open-water-original";
    internal const string SelectedMatch = "configured:open-water-2025";
    internal const string MusicBrainzMatch = "musicbrainz:open-water";
    internal const string MusicBrainzTarget = "library/Aster/Open Water/First Light.flac";
    internal const string EmbeddedTarget = "library/Aster/Open Water/First Light demo.flac";

    internal static Journey Observe(IImportJourneyPort port, IImportOwnerReadback readback)
    {
        port.SelectProvider(AlbumProvider);
        var before = readback.Inspect();
        var approval = port.Preview(MixedSelections);
        var review = new Review(approval.Entries, before, readback.Inspect());
        var configured = port.InspectProviderRoute();
        var reviewCalls = port.InspectLookupCalls();
        var rejectedUnreviewed = !port.TryApply(Guid.Empty, out _);
        var afterUnreviewed = readback.Inspect();
        var results = Apply(approval);
        var afterImport = readback.Inspect();
        port.RepairArchive();
        var repaired = readback.Inspect();
        var retry = port.Preview([MixedSelections[3]]);
        var retryReview = new Review(retry.Entries, repaired, readback.Inspect());
        var beforeRetry = readback.InspectMutations();
        var retried = Apply(retry);
        var afterRetry = readback.Inspect();
        var afterRetryMutations = readback.InspectMutations();
        var replayed = Apply(retry);
        var afterReplay = readback.Inspect();
        var afterReplayMutations = readback.InspectMutations();
        var allCalls = port.InspectLookupCalls();

        port.SelectProvider(DiscOnlyProvider);
        var unsupported = port.Preview([MixedSelections[0]]);
        return new(review, configured, reviewCalls, rejectedUnreviewed, afterUnreviewed, results, afterImport, retryReview,
            retried, afterRetry, replayed, afterReplay, new(retry.Token, beforeRetry, afterRetryMutations, afterReplayMutations),
            allCalls, port.InspectProviderRoute(), unsupported.Entries, port.InspectLookupCalls(), readback.Inspect());

        Result[] Apply(Approval selected)
        {
            Assert.True(port.TryApply(selected.Token, out var receipt), "[approved-receipt] The port rejected an exact reviewed approval.");
            return receipt;
        }
    }

    internal static void Verify(Journey observed)
    {
        VerifyReview(observed.Review);
        Check("unreviewed-approval", () =>
        {
            Assert.True(observed.RejectedUnreviewed);
            VerifyUnchanged(observed.Review.After, observed.AfterUnreviewed);
        });
        Check("selected-provider-capability", () =>
        {
            Assert.Equal(AlbumProvider, observed.Configured.ProviderId);
            Assert.Equal([Capability.AlbumLookup], observed.Configured.Offered);
            Assert.Equal(ProviderStatus.Resolved, observed.Configured.Status);
        });
        Check("selected-provider-call", () =>
        {
            var call = Assert.Single(observed.ReviewCalls);
            Assert.Equal((AlbumProvider, Capability.AlbumLookup, "Open Water"), (call.ProviderId, call.Capability, call.Source));
            Assert.Equal([CopySource], call.Inputs);
            VerifyLookupHistory(observed.ReviewCalls, observed.AllCalls);
        });
        VerifyInitialResult(observed.Review.Before, observed.AfterImport, observed.Results);
        VerifyRepairedArchive(observed.AfterImport, observed.RetryReview.Before);
        VerifyArchiveRetryReview(observed.RetryReview);
        VerifyArchiveRetry(observed.RetryReview.Before, observed.AfterRetry, observed.Results, observed.Retried, observed.AfterReplay);
        Check("replay-receipt-source", () =>
            Assert.Equal(observed.Retried.Select(row => row.Source), observed.Replayed.Select(row => row.Source)));
        Check("replay-receipt", () =>
        {
            Assert.Equal(observed.Retried.Length, observed.Replayed.Length);
            foreach (var (retried, replayed) in observed.Retried.Zip(observed.Replayed))
                VerifySameResult(retried, replayed);
        });
        VerifyRetryMutations(observed.Mutations, observed.AfterRetry);
        Check("unsupported-provider-no-lookup", () => VerifyLookupHistory(observed.AllCalls, observed.AfterUnsupportedCalls));
        Check("unsupported-provider-alternatives", () =>
        {
            VerifyUnsupported(observed.Unsupported, observed.UnsupportedReview);
            VerifyUnchanged(observed.AfterReplay, observed.AfterUnsupported);
        });
    }

    internal static ProviderRecovery ObserveProviderRecovery(IImportJourneyPort port, IImportOwnerReadback readback, bool embedded)
    {
        port.SelectProvider(DiscOnlyProvider);
        var unsupported = Preview(MixedSelections[0], null);
        var rejected = !port.TryApply(unsupported.Approval.Token, out _);
        var afterRejected = readback.Inspect();
        // The prior token belonged to a valid, different no-network review and is superseded by the fallback review.
        var prior = port.Preview([MixedSelections[5]]);
        var priorPending = readback.InspectPendingReview();
        var continued = Preview(RecoverySelection(embedded), embedded ? Embedded : MusicBrainz);
        var continuedPending = readback.InspectPendingReview();
        var missing = TryApply(Guid.Empty);
        var wrong = TryApply(Guid.NewGuid());
        var superseded = TryApply(prior.Token);
        var applied = port.TryApply(continued.Approval.Token, out var results);
        return new(unsupported, rejected, afterRejected, continued, prior, priorPending, continuedPending, missing, wrong, superseded,
            applied, results, readback.Inspect(), readback.InspectPendingReview(), port.InspectLookupCalls(),
            readback.InspectMutations(), port.InspectConfiguredProvider());

        ProviderStep Preview(Selection selection, string? explicitProvider)
        {
            var before = readback.Inspect();
            var effects = readback.InspectMutations();
            var approval = port.Preview([selection], explicitProvider);
            return new(approval, port.InspectProviderRoute(), before, readback.Inspect(), port.InspectLookupCalls(),
                effects, readback.InspectMutations());
        }

        ApprovalAttempt TryApply(Guid token)
        {
            var applied = port.TryApply(token, out var receipt);
            return new(token, applied, receipt, readback.Inspect(), readback.InspectPendingReview(),
                port.InspectLookupCalls(), readback.InspectMutations());
        }
    }

    internal static void VerifyProviderRecovery(ProviderRecovery observed, bool embedded)
    {
        VerifyUnsupported(observed.Unsupported.Route, observed.Unsupported.Approval.Entries);
        Check("unsupported-provider-no-lookup", () => Assert.Empty(observed.Unsupported.Calls));
        Check("unsupported-preview-cannot-apply", () =>
        {
            Assert.True(observed.RejectedUnsupported);
            VerifyUnchanged(observed.Unsupported.Before, observed.Unsupported.After);
            VerifyUnchanged(observed.Unsupported.Before, observed.AfterRejected);
            VerifyUnchanged(observed.AfterRejected, observed.Continued.Before);
            Assert.Equal(observed.Unsupported.BeforeEffects, observed.Unsupported.AfterEffects);
            Assert.Equal(observed.Unsupported.AfterEffects, observed.Continued.BeforeEffects);
            Assert.NotEqual(observed.Unsupported.Approval.Token, observed.Continued.Approval.Token);
        });

        var provider = embedded ? Embedded : MusicBrainz;
        var target = embedded ? EmbeddedTarget : MusicBrainzTarget;
        var reviewed = Assert.Single(observed.Continued.Approval.Entries);
        Check("fallback-provider-route", () =>
        {
            Assert.Equal(new[] { provider, DiscOnlyProvider }, new[] { observed.Continued.Route.ProviderId, observed.ConfiguredProvider });
            Assert.Equal(ProviderStatus.Resolved, observed.Continued.Route.Status);
            Assert.Equal(RecoverySelection(embedded), reviewed.Selected);
            Assert.Equal([CopySource], reviewed.Inputs);
            Assert.Equal([target], reviewed.ExactTargets);
            Assert.Equal(embedded ? [] : [MusicBrainzMatch], reviewed.AvailableMatches);
            Assert.Equal(embedded ? [] : [Capability.AlbumLookup], observed.Continued.Route.Offered);
        });
        Check("fallback-review-read-only", () =>
        {
            VerifyUnchanged(observed.Continued.Before, observed.Continued.After);
            Assert.Equal(observed.Continued.BeforeEffects, observed.Continued.AfterEffects);
        });
        Check("fallback-current-approval-pinned", () =>
        {
            Assert.NotEqual(Guid.Empty, observed.Prior.Token);
            Assert.NotEqual(Guid.Empty, observed.Continued.Approval.Token);
            Assert.NotEqual(observed.Prior.Token, observed.Continued.Approval.Token);
            Assert.NotEqual(observed.Unsupported.Approval.Token, observed.Prior.Token);
            var prior = Assert.Single(observed.Prior.Entries);
            Assert.Equal(MixedSelections[5], prior.Selected);
            Assert.Equal([InPlaceSource], prior.Inputs);
            Assert.Equal([InPlaceSource], prior.ExactTargets);
            VerifyPendingReview(observed.Prior, observed.PriorPending);
            VerifyPendingReview(observed.Continued.Approval, observed.ContinuedPending);
        });
        Check("fallback-absent-approval-rejected", () =>
        {
            Assert.Equal(Guid.Empty, observed.Missing.Submitted);
            VerifyRejectedApproval(observed.Continued, observed.Missing);
        });
        Check("fallback-wrong-approval-rejected", () =>
        {
            Assert.DoesNotContain(observed.Wrong.Submitted, new[] { Guid.Empty, observed.Prior.Token,
                observed.Continued.Approval.Token, observed.Unsupported.Approval.Token });
            VerifyRejectedApproval(observed.Continued, observed.Wrong);
        });
        Check("fallback-prior-approval-rejected", () =>
        {
            Assert.Equal(observed.Prior.Token, observed.Superseded.Submitted);
            VerifyRejectedApproval(observed.Continued, observed.Superseded);
        });
        Check(embedded ? "embedded-recovery-no-network" : "musicbrainz-recovery-exact-lookup", () =>
        {
            Lookup[] expected = embedded ? [] : [new(MusicBrainz, Capability.AlbumLookup, "Open Water", [CopySource])];
            VerifyLookupHistory(expected, observed.Continued.Calls);
            VerifyLookupHistory(expected, observed.FinalCalls);
        });

        Check("fallback-approved-result", () =>
        {
            Assert.True(observed.Applied);
            Assert.Null(observed.AfterApplyPending);
            var result = Assert.Single(observed.Results);
            Assert.Equal(reviewed.Selected.Source, result.Source);
            VerifyResult(result, Status.Imported, target);
            VerifyAlbum(observed.AfterApply, result, "Open Water", "Aster and the Coast", target);
            var item = Catalog(observed.AfterApply, target);
            var approval = observed.Continued.Approval.Token;
            var fileWrite = new Mutation(approval, reviewed.Selected.Source, CopySource, target, MutationKind.PublishAudio);
            VerifyNewMutations(observed.Continued.AfterEffects, observed.FinalEffects,
            [
                fileWrite,
                new(approval, reviewed.Selected.Source, "", "Open Water", MutationKind.WriteNativeAlbum, NativeAlbumKey: item.AlbumKey),
                fileWrite with { Kind = MutationKind.WriteNativeItem, NativeItemKey = item.NativeKey, NativeAlbumKey = item.AlbumKey },
            ]);
            Assert.Equal((embedded ? "First Light demo" : "First Light", "Open Water"), CatalogTags(observed.AfterApply, target));
            Assert.Equal(observed.Continued.Before.Catalog.Length + 1, observed.AfterApply.Catalog.Length);
            Assert.Equal(observed.Continued.Before.Files.Length + 1, observed.AfterApply.Files.Length);
            Assert.Equal(Audio(observed.Continued.Before, CopySource) with { Path = target }, Audio(observed.AfterApply, target));
            Assert.All(observed.Continued.Before.Catalog, row => Assert.Equal(row, Catalog(observed.AfterApply, row.Path)));
            Assert.All(observed.Continued.Before.Files, file => Assert.Equal(file, Audio(observed.AfterApply, file.Path)));
        });
    }

    private static void VerifyRejectedApproval(ProviderStep current, ApprovalAttempt attempt)
    {
        Assert.False(attempt.Applied);
        Assert.Empty(attempt.Results);
        VerifyUnchanged(current.After, attempt.State);
        VerifyPendingReview(current.Approval, attempt.Pending);
        Assert.Equal(current.AfterEffects, attempt.Effects);
        VerifyLookupHistory(current.Calls, attempt.Calls);
    }

    private static void VerifyPendingReview(Approval expected, Approval? current)
    {
        var actual = Assert.IsType<Approval>(current);
        Assert.Equal(expected.Token, actual.Token);
        Assert.Equal(expected.Entries.Length, actual.Entries.Length);
        foreach (var (left, right) in expected.Entries.Zip(actual.Entries))
        {
            Assert.Equal(left.Selected, right.Selected);
            Assert.Equal(left.Inputs, right.Inputs);
            Assert.Equal(left.ExactTargets, right.ExactTargets);
            Assert.Equal(left.AvailableMatches, right.AvailableMatches);
        }
    }

    private static Selection RecoverySelection(bool embedded) => MixedSelections[0] with
    {
        Choice = embedded ? ImportChoiceKind.KeepTags : ImportChoiceKind.UseMatch,
        MatchId = embedded ? null : MusicBrainzMatch
    };

    private static void VerifyUnsupported(ProviderRoute route, ReviewedSource[] entries)
    {
        Assert.Equal(DiscOnlyProvider, route.ProviderId);
        Assert.Equal([Capability.DiscLookup], route.Offered);
        Assert.Equal(ProviderStatus.Unsupported, route.Status);
        Assert.Equal([MusicBrainz, Embedded], route.Alternatives);
        var reviewed = Assert.Single(entries);
        Assert.Equal(MixedSelections[0], reviewed.Selected);
        Assert.Equal([CopySource], reviewed.Inputs);
        Assert.Empty(reviewed.AvailableMatches);
        Assert.Empty(reviewed.ExactTargets);
    }

    private static void VerifyLookupHistory(Lookup[] expected, Lookup[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        foreach (var (left, right) in expected.Zip(actual))
        {
            Assert.Equal((left.ProviderId, left.Capability, left.Source), (right.ProviderId, right.Capability, right.Source));
            Assert.Equal(left.Inputs, right.Inputs);
        }
    }

    private static void VerifyRetryMutations(RetryMutations trace, State afterRetry)
    {
        var archive = MixedSelections[3].Source;
        var first = new Mutation(trace.Approval, archive, ZipMember1, ZipTarget1, MutationKind.PublishAudio);
        var second = new Mutation(trace.Approval, archive, ZipMember2, ZipTarget2, MutationKind.PublishAudio);
        var firstItem = Catalog(afterRetry, ZipTarget1);
        var secondItem = Catalog(afterRetry, ZipTarget2);
        var album = Assert.Single(afterRetry.Albums, row => row.NativeKey == firstItem.AlbumKey);
        Check("retry-only-reviewed-archive-effects", () =>
        {
            VerifyNewMutations(trace.Before, trace.AfterRetry,
            [
                first,
                new(trace.Approval, archive, "", album.Title, MutationKind.WriteNativeAlbum, NativeAlbumKey: album.NativeKey),
                first with { Kind = MutationKind.WriteNativeItem, NativeItemKey = firstItem.NativeKey, NativeAlbumKey = firstItem.AlbumKey },
                second,
                second with { Kind = MutationKind.WriteNativeItem, NativeItemKey = secondItem.NativeKey, NativeAlbumKey = secondItem.AlbumKey },
            ]);
        });
        Check("replay-no-owner-mutation-attempts", () => Assert.Equal(trace.AfterRetry, trace.AfterReplay));
    }

    private static void VerifyNewMutations(Mutation[] baseline, Mutation[] actual, Mutation[] expected)
    {
        Assert.Equal(baseline, actual.Take(baseline.Length));
        Assert.Equal(Sort(expected), Sort(actual.Skip(baseline.Length)));
        return;

        static IOrderedEnumerable<Mutation> Sort(IEnumerable<Mutation> entries) =>
            entries.OrderBy(entry => entry.Kind).ThenBy(entry => entry.Target, StringComparer.Ordinal);
    }

    internal static readonly Selection[] MixedSelections =
    [
        new("Open Water", Intake.AlbumFolder, Mode.Copy, ImportChoiceKind.UseMatch, SelectedMatch),
        new("Winter Signals", Intake.AlbumFolder, Mode.Copy, ImportChoiceKind.Skip),
        new("northbound.flac", Intake.Singleton, Mode.Retag, ImportChoiceKind.KeepTags),
        new("archive.zip", Intake.Zip, Mode.Copy, ImportChoiceKind.KeepTags),
        new("Sea Passage", Intake.AlbumFolder, Mode.Move, ImportChoiceKind.KeepTags),
        new("demo.flac", Intake.Singleton, Mode.InPlace, ImportChoiceKind.KeepTags),
        new("quiet.flac", Intake.Singleton, Mode.Copy, ImportChoiceKind.Skip)
    ];

    internal const string CopySource = "intake/Open Water/first.flac";
    internal const string CopyTarget = "library/Aster/Open Water (2025)/First Light.flac";
    internal const string DuplicateSource = "intake/Winter Signals/orbit.flac";
    internal const string DuplicateTarget = "library/Juniper/Winter Signals/orbit.flac";
    internal const string RetagTarget = "library/Loose/northbound.flac";
    internal const string MoveSource = "intake/Sea Passage/ferry.flac";
    internal const string MoveTarget = "library/Mara/Sea Passage/ferry.flac";
    internal const string InPlaceSource = "library/Loose/demo.flac";
    internal const string SkipSource = "intake/quiet.flac";
    internal const string ZipMember1 = "01 One More.flac";
    internal const string ZipMember2 = "02 Still.flac";
    internal const string ZipTarget1 = "library/Mara/Second Hand/01 One More.flac";
    internal const string ZipTarget2 = "library/Mara/Second Hand/02 Still.flac";
    internal const string ZipPayload1 = "B289C334FAB2EB431A22CF548D2B0B3F28893563F6D6F2FAF00CEB93F3B6EE4A";
    internal const string ZipPayload2 = "19DD7BF030E515C5B3E08CE28A93EDF1623DA4721A86D869FCD70C61935C6AFB";

    internal static void VerifyReview(Review review)
    {
        Assert.Equal(MixedSelections, review.Entries.Select(item => item.Selected));
        Check("review-ownership", () => VerifyUnchanged(review.Before, review.After));
        var matched = Assert.Single(review.Entries, item => item.Selected.Source == "Open Water");
        Assert.Equal([CopySource], matched.Inputs);
        Assert.Equal([CopyTarget], matched.ExactTargets);
        Assert.Equal([OriginalMatch, SelectedMatch], matched.AvailableMatches);
        Assert.Equal([RetagTarget], Assert.Single(review.Entries, item => item.Selected.FileMode == Mode.Retag).ExactTargets);
        Assert.Equal([MoveSource], Assert.Single(review.Entries, item => item.Selected.FileMode == Mode.Move).Inputs);
        Assert.Empty(Assert.Single(review.Entries, item => item.Selected.Shape == Intake.Zip).ExactTargets);
    }

    internal static void VerifyInitialResult(State before, State after, Result[] results)
    {
        Assert.Equal(MixedSelections.Select(item => item.Source), results.Select(item => item.Source));
        VerifyResult(results[0], Status.Imported, CopyTarget);
        Check("duplicate-disposition", () => VerifyResult(results[1], Status.Duplicate));
        VerifyResult(results[2], Status.Retagged, RetagTarget);
        Check("archive-failure-disposition", () => VerifyResult(results[3], Status.Failed));
        VerifyResult(results[4], Status.Imported, MoveTarget);
        Check("in-place-path", () => VerifyResult(results[5], Status.Imported, InPlaceSource));
        Check("skip-disposition", () => VerifyResult(results[6], Status.Skipped));

        Assert.Equal(before.Catalog.Length + 3, after.Catalog.Length);
        Check("selected-match", () => Assert.Equal(("First Light (2025)", "Open Water (2025)"), CatalogTags(after, CopyTarget)));
        Assert.Equal(("Ferry", "Sea Passage"), CatalogTags(after, MoveTarget));
        Assert.Equal(("Unreleased Demo", null), CatalogTags(after, InPlaceSource));
        var existing = Catalog(before, RetagTarget);
        Check("retag-native-identity", () =>
        {
            Assert.Equal(existing with { Title = "Northbound" }, Catalog(after, RetagTarget));
            Assert.Equal([existing.NativeKey], results[2].ItemKeys ?? []);
            Assert.Equal(existing.AlbumKey, results[2].AlbumKey);
        });
        Assert.Equal(Catalog(before, DuplicateTarget), Catalog(after, DuplicateTarget));
        Check("import-native-album-identity", () =>
        {
            VerifyAlbum(after, results[0], "Open Water (2025)", "Aster and the Coast", CopyTarget);
            VerifyAlbum(after, results[4], "Sea Passage", "Mara Vale", MoveTarget);
            Assert.Equal(before.Albums.Single(), Assert.Single(after.Albums, album => album.Title == "Winter Signals"));
            var duplicate = Catalog(before, DuplicateTarget);
            Assert.Equal(duplicate.AlbumKey, results[1].AlbumKey);
            Assert.Equal([duplicate.NativeKey], results[1].ItemKeys ?? []);
            Assert.Null(results[5].AlbumKey);
            Assert.Null(Catalog(after, InPlaceSource).AlbumKey);
            Assert.Equal([Catalog(after, InPlaceSource).NativeKey], results[5].ItemKeys ?? []);
        });

        Check("copy-source-retained", () => Assert.Equal(Audio(before, CopySource), Audio(after, CopySource)));
        Check("move-source-retired", () => Assert.DoesNotContain(after.Files, file => file.Path == MoveSource));
        Assert.Equal(before.Files.Length + 1, after.Files.Length);
        Assert.Equal(Audio(before, CopySource) with { Path = CopyTarget }, Audio(after, CopyTarget));
        Assert.Equal(Audio(before, MoveSource) with { Path = MoveTarget }, Audio(after, MoveTarget));
        Assert.All(before.Files.Where(file => file.Path != MoveSource), file => Assert.Equal(file, Audio(after, file.Path)));
    }

    internal static void VerifyArchiveRetryReview(Review review)
    {
        VerifyUnchanged(review.Before, review.After);
        var archive = Assert.Single(review.Entries);
        Assert.Equal(MixedSelections[3], archive.Selected);
        Check("archive-member-selection", () =>
        {
            Assert.Equal([ZipMember1, ZipMember2], archive.Inputs);
            Assert.Equal([ZipTarget1, ZipTarget2], archive.ExactTargets);
        });
    }

    internal static void VerifyRepairedArchive(State failed, State repaired)
    {
        const string archive = "intake/archive.zip";
        Assert.Equal(failed.Catalog, repaired.Catalog);
        Assert.Equal(failed.Albums, repaired.Albums);
        Assert.Equal(failed.Files.Where(file => file.Path != archive), repaired.Files.Where(file => file.Path != archive));
        Assert.NotEqual(Audio(failed, archive).Payload, Audio(repaired, archive).Payload);
    }

    internal static void VerifyArchiveRetry(State before, State after, Result[] original, Result[] retried, State replay)
    {
        Assert.Equal(original.Select(item => item.Source), retried.Select(item => item.Source));
        for (var index = 0; index < original.Length; index++)
        {
            if (original[index].Source == "archive.zip") continue;
            VerifySameResult(original[index], retried[index]);
        }
        var archive = Assert.Single(retried, item => item.Source == "archive.zip");
        VerifyResult(archive, Status.Imported, ZipTarget1, ZipTarget2);
        Check("retry-preserves-current-catalog", () =>
        {
            Assert.Equal(before.Catalog.Length + 2, after.Catalog.Length);
            Assert.All(before.Catalog, item => Assert.Equal(item, Catalog(after, item.Path)));
        });
        Check("archive-native-album-membership", () => VerifyAlbum(after, archive, "Second Hand", "Mara Vale", ZipTarget1, ZipTarget2));
        Assert.Equal(("One More", "Second Hand"), CatalogTags(after, ZipTarget1));
        Assert.Equal(("Still", "Second Hand"), CatalogTags(after, ZipTarget2));
        Assert.Equal(before.Files.Length + 2, after.Files.Length);
        Assert.Equal(new AudioFile(ZipTarget1, "One More", ZipPayload1), Audio(after, ZipTarget1));
        Assert.Equal(new AudioFile(ZipTarget2, "Still", ZipPayload2), Audio(after, ZipTarget2));
        Assert.All(before.Files, file => Assert.Equal(file, Audio(after, file.Path)));
        Check("replay-no-new-effects", () => VerifyUnchanged(after, replay));
    }

    private static void VerifyAlbum(State owner, Result result, string title, string artist, params string[] paths)
    {
        var album = Assert.Single(owner.Albums, row => row.Title == title && row.Artist == artist);
        Assert.Equal(album.NativeKey, result.AlbumKey);
        var members = owner.Catalog.Where(row => row.AlbumKey == album.NativeKey).OrderBy(row => row.Path, StringComparer.Ordinal).ToArray();
        Assert.Equal(paths, members.Select(row => row.Path));
        Assert.All(members, row => Assert.Equal(title, row.Album));
        Assert.Equal(paths.Select(path => Catalog(owner, path).NativeKey), result.ItemKeys);
        Assert.Equal(members.Length, members.Select(row => row.NativeKey).Distinct().Count());
    }

    private static void VerifySameResult(Result expected, Result actual)
    {
        Assert.Equal(expected.Source, actual.Source);
        VerifyResult(actual, expected.Disposition, expected.PublishedPaths);
        Assert.Equal(expected.AlbumKey, actual.AlbumKey);
        Assert.Equal(expected.ItemKeys, actual.ItemKeys);
    }

    private static void VerifyResult(Result result, Status status, params string[] paths)
    {
        Assert.Equal(status, result.Disposition);
        Assert.Equal(paths, result.PublishedPaths);
    }

    private static CatalogItem Catalog(State state, string path) => Assert.Single(state.Catalog, item => item.Path == path);
    private static AudioFile Audio(State state, string path) => Assert.Single(state.Files, file => file.Path == path);
    private static (string Title, string? Album) CatalogTags(State state, string path) => (Catalog(state, path).Title, Catalog(state, path).Album);

    internal static void VerifyUnchanged(State before, State after)
    {
        Assert.Equal(before.Albums.OrderBy(item => item.NativeKey), after.Albums.OrderBy(item => item.NativeKey));
        Assert.Equal(before.Catalog.OrderBy(item => item.Path, StringComparer.Ordinal), after.Catalog.OrderBy(item => item.Path, StringComparer.Ordinal));
        Assert.Equal(before.Files.OrderBy(file => file.Path, StringComparer.Ordinal), after.Files.OrderBy(file => file.Path, StringComparer.Ordinal));
    }

    private static void Check(string reason, Action verify)
    {
        try { verify(); }
        catch (XunitException failure) { throw new XunitException($"[{reason}] {failure.Message}", failure); }
    }

    /// <summary>Two real, freely generated PCM sine tones encoded as FLAC with stock-readable tags.</summary>
    internal static class ArchiveFixture
    {
        private static readonly byte[] FirstTrack = Convert.FromBase64String(
            "ZkxhQwAAACIDcgNyAAFiAAFiCsRA8AAAA3LKsINpk8/DG9FM3iovjNIyhAAAkw0AAABMYXZmNjMuMTYuMTAwBgAAAA4AAAB0aXRsZT1PbmUgTW9yZREAAABhbGJ1bT1TZWNvbmQgSGFuZBAAAABhcnRpc3Q9TWFyYSBWYWxlFQAAAEFMQlVNQVJUSVNUPU1hcmEgVmFsZQ0AAABUUkFDS05VTUJFUj0xFQAAAGVuY29kZXI9TGF2ZjYzLjE2LjEwMP/4eQgAA3EOTgAAAIABAAGAAf8CfwL9A3vmJfrIxhcMCNfC4LJet8ESgBwzkw4GSGGHAoGSSSGGGGGQoFDCSGSEoEySFDJmBEDhzJQkw5oEQyRAiBECIEEMp+YhSz0poRDQqU8iaX+lCJpKcwiBZMmFAoZlAoYUOFAyTMMJDCSFCQyGSGQoUJMChMJhSBEA4ZJJQKTMyUOZQpznKUIhSlJdNClPQ9D0NNKESRC6EQsiGnPyUChTChQw4YUkKGBSSEQJkhkhQkkMkkkkhkKGFAoTCFAkQCITDhk4cnCIUMoUhECIRDkphE+Up/f//0KfOhEKXMoRIUiBQoUKFKEwwpJQMKSTCgUJMkyEyQwkkkkwkkkkhkhKBQMMkoFAzCUCyYZyhQIgYUKcIhc8KU+WaEQpcvy8iGnPNCJpzQIhTOZQMoUCJmEoBEKBkmYZJMMMmGSEwkmBJhMMkhQKGSHChkmL/w==");
        private static readonly byte[] SecondTrack = Convert.FromBase64String(
            "ZkxhQwAAACIDcgNyAAFCAAFCCsRA8AAAA3IozNjC/kaP9y1kjQ5J6JPlhAAAkA0AAABMYXZmNjMuMTYuMTAwBgAAAAsAAAB0aXRsZT1TdGlsbBEAAABhbGJ1bT1TZWNvbmQgSGFuZBAAAABhcnRpc3Q9TWFyYSBWYWxlFQAAAEFMQlVNQVJUSVNUPU1hcmEgVmFsZQ0AAABUUkFDS05VTUJFUj0yFQAAAGVuY29kZXI9TGF2ZjYzLjE2LjEwMP/4eQgAA3EOTAAAAQAB/wL9A/gE7gXg5ibHyhgK4Ai4Ht99wKBAChMmYQoZkkkyFChhSUJTAiFJYaZzQpTeUnM5OZTJQ8PJkkmTJQwoeHCcJQnJkyZMyhThZIhpTmlPmUJzM5kwoEQoFApMMkhQmTCESHJnMyU5QiGZnP5wiFDKZmTJQJOGhyFChmGTDwoWGZOBSEpKBTDhEKFoaYUyhEOaFQlnMNCkKTMnDMmHDIZMlJScNChQpKQiE8PC5oaGlJEJSknCUhQ8IgShhQKBSGSFJMMmQyZkkyYUwpmUIhlKb+czhwuUChKZyZhmQpJhmGcKHJhmFOGUCzOWFJZmyhSUPOc5QnCyZJQwpCkMhQyFDM5ChJM5QlM+UymZzodCJKFk8mFJhSShSEyZCUJkkkkwoSmHhQKZKFDykoecKFPKe4I=");

        internal static byte[] CreateReviewedArchive()
        {
            using var content = new MemoryStream();
            using (var destination = new ZipArchive(content, ZipArchiveMode.Create, leaveOpen: true))
            {
                AddMember(destination, ZipMember1, FirstTrack);
                AddMember(destination, ZipMember2, SecondTrack);
                AddMember(destination, "cover.jpg", [0xff, 0xd8, 0xff, 0xd9]);
            }
            return content.ToArray();
        }

        private static void AddMember(ZipArchive destination, string member, byte[] bytes)
        {
            using var stream = destination.CreateEntry(member).Open();
            stream.Write(bytes);
        }

        internal static (string Title, string Album, string AlbumArtist) ReadTags(byte[] bytes)
        {
            using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual("fLaC"u8))
                throw new InvalidDataException("The stock archive fixture member is not a FLAC file.");

            while (true)
            {
                var header = reader.ReadByte();
                var length = reader.ReadByte() << 16 | reader.ReadByte() << 8 | reader.ReadByte();
                if ((header & 0x7f) == 4)
                {
                    using var comments = new BinaryReader(new MemoryStream(reader.ReadBytes(length)), Encoding.UTF8);
                    comments.ReadBytes(comments.ReadInt32());
                    var count = comments.ReadInt32();
                    var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var index = 0; index < count; index++)
                    {
                        var pair = Encoding.UTF8.GetString(comments.ReadBytes(comments.ReadInt32())).Split('=', 2);
                        tags.Add(pair[0], pair[1]);
                    }
                    return (tags["title"], tags["album"], tags["albumartist"]);
                }
                if ((header & 0x80) != 0)
                    throw new InvalidDataException("The stock archive fixture member has no FLAC comments.");
                reader.BaseStream.Seek(length, SeekOrigin.Current);
            }
        }
    }
}
