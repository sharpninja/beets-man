using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Oracle = BeetsMan.Testing.NativeImportModeAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds approved guided native import observations to actual owned stock records, media bytes and retained reviews.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind use the same accepted paths and data.</remarks>
public sealed partial class NativeGuidedImportIntegrationTests
{
    /// <summary>Observes the real application, native catalog and byte-preserving file owners independently.</summary>
    /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 bind the saved configured provider across reopen to the stock import review.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeImportModesAndRetagging()
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);
        var before = await root.ObserveAsync(token);
        var providers = root.CreateMetadataCatalog();
        var request = new RequestContext(Guid.NewGuid(), root.Origin);
        var key = new GetPreference(MetadataProviderPreferences.Source);
        NativeLibraryBinding binding;
        EffectivePreference saved;
        using (var initial = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true))
        {
            binding = await root.BindAsync(initial, token);
            var settings = new PlaybackPreferenceHandlers(binding.LibraryId, initial, canSelectMetadataProvider: providers.CanSelect);
            var defaultPreference = Accepted(await settings.HandleAsync(key, request, token));
            Assert.Equal(MetadataProviderPreferences.MusicBrainz, Assert.IsType<PreferenceValue.Text>(defaultPreference.Value).Value);
            var update = new SetLocalOverride(key.Key, new PreferenceValue.Text(Oracle.AlbumProvider), defaultPreference.Revision);
            saved = Accepted(await settings.HandleAsync(update, new(request, Guid.NewGuid()), token));
        }

        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, false);
        var preferences = new PlaybackPreferenceHandlers(binding.LibraryId, store, canSelectMetadataProvider: providers.CanSelect);
        Assert.Equal(saved, Accepted(await preferences.HandleAsync(key, request, token)));
        var metadata = new MetadataProviderHandlers(root.Origin, preferences, providers, new EmbeddedMetadataReader(NullLogger.Instance));
        var workflow = root.Create(store, binding, metadataLookup: metadata);
        var selected = Accepted(await workflow.HandleAsync(new SelectNativeImportSources(root.Intake,
            [root.At("intake/Open Water"), root.At("intake/Winter Signals"), root.At("intake/archive.zip"),
             root.At("intake/Sea Passage"), root.At(Oracle.InPlaceSource), root.At(Oracle.SkipSource)]), root.Command(), token));
        var current = Accepted(await workflow.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Mixed(selected.Token,
            [new(2, new(root.Retag, 1))])), root.Command(), token));

        var decisions = Oracle.MixedSelections.Select((selection, index) => new NativeImportDecision(current.Sources[index].Source.Id,
            Mode(selection.FileMode), selection.Choice)).ToImmutableArray();
        current = Accepted(await workflow.HandleAsync(new ReviseNativeImport(current.Id, current.Revision, decisions), root.Command(), token));
        Assert.Null(current.Approval);
        var offered = Assert.IsType<MetadataLookupResult>(current.Sources[0].Lookup);
        Assert.Equal([Oracle.OriginalMatch, Oracle.SelectedMatch], offered.Candidates.Select(candidate => candidate.Id));
        current = Accepted(await workflow.HandleAsync(new ReviseNativeImport(current.Id, current.Revision,
            [decisions[0] with { Candidate = new(offered.Provider.Id, Oracle.SelectedMatch) }]), root.Command(), token));
        var approval = Assert.IsType<NativeImportApproval>(current.Approval);
        Assert.Equal([Oracle.CopyTarget], Targets(current.Sources[0]));
        Assert.Equal([Oracle.RetagTarget], Targets(current.Sources[2]));
        Assert.Empty(Targets(current.Sources[3]));
        Oracle.VerifyUnchanged(before, await root.ObserveAsync(token));

        var run = root.Command();
        Assert.IsType<Outcome<NativeImportReceipt>.Invalid>(await workflow.HandleAsync(
            new ApplyNativeImport(approval with { ApprovalId = Guid.Empty }), run, token));
        Oracle.VerifyUnchanged(before, await root.ObserveAsync(token));
        var first = Accepted(await workflow.HandleAsync(new ApplyNativeImport(approval), run, token));
        var after = await root.ObserveAsync(token);
        var results = first.Sources.Select(Result).ToArray();
        Oracle.VerifyInitialResult(before, after, results);
        await root.VerifyMemberReadbacksAsync(store, binding, token);
        var lookup = Assert.Single(root.LookupCalls);
        Assert.Equal((Oracle.AlbumProvider, MetadataCapability.Album, "Open Water", binding.LocalCatalogId),
            (lookup.ProviderId, lookup.Required, lookup.Album, lookup.Subject.NativeCatalogId));

        await File.WriteAllBytesAsync(root.At("intake/archive.zip"), Oracle.ArchiveFixture.CreateReviewedArchive(), token);
        var repaired = await root.ObserveAsync(token);
        Oracle.VerifyRepairedArchive(after, repaired);
        var retry = Accepted(await workflow.HandleAsync(new ReviewFailedNativeImport(current.Id, current.Revision, [current.Sources[3].Source.Id]),
            root.Command(), token));
        var archive = Assert.Single(retry.Sources);
        retry = Accepted(await workflow.HandleAsync(new ReviseNativeImport(retry.Id, retry.Revision,
            [archive.Decision with { Choice = ImportChoiceKind.KeepTags }]), root.Command(), token));
        archive = Assert.Single(retry.Sources);
        var retryApproval = Assert.IsType<NativeImportApproval>(retry.Approval);
        var retryPlan = new Oracle.Review([new(Oracle.MixedSelections[3], [.. archive.Members.Select(member => member.Name)],
            Targets(archive), [])], repaired, await root.ObserveAsync(token));
        Oracle.VerifyArchiveRetryReview(retryPlan);
        var retryRun = root.Command();
        var retried = Accepted(await workflow.HandleAsync(new ApplyNativeImport(retryApproval), retryRun, token));
        var retriedState = await root.ObserveAsync(token);

        store.Dispose();
        using var reopenedStore = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, false);
        var reopenedPreferences = new PlaybackPreferenceHandlers(binding.LibraryId, reopenedStore, canSelectMetadataProvider: providers.CanSelect);
        Assert.Equal(saved, Accepted(await reopenedPreferences.HandleAsync(key, request, token)));
        var reopenedLookup = new MetadataProviderHandlers(root.Origin, reopenedPreferences, providers, new EmbeddedMetadataReader(NullLogger.Instance));
        var reopened = root.Create(reopenedStore, binding, metadataLookup: reopenedLookup);
        var replayMutationCount = root.WorkerApplyRequests.Count;
        var replayed = Accepted(await reopened.HandleAsync(new ApplyNativeImport(retryApproval), retryRun, token));
        Assert.Equal(replayMutationCount, root.WorkerApplyRequests.Count);
        Assert.Equal(retried.Sources.Select(Result).Select(result => result.Source),
            replayed.Sources.Select(Result).Select(result => result.Source));
        Assert.Equal(retried.Approval, replayed.Approval);
        Oracle.VerifyArchiveRetry(repaired, retriedState, results, retried.Sources.Select(Result).ToArray(), await root.ObserveAsync(token));
    }

    /// <summary>Uses the accepted alternate source only after an unsupported route and rejects prior ready approvals.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeGuidedImportRecoversFromUnsupportedProvider(bool embedded)
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture { SelectedProvider = Oracle.DiscOnlyProvider };
        await root.PrepareAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        var desktopListener = Guid.NewGuid();
        var handlers = root.Create(store, binding, metadataListener: desktopListener);
        var baseline = await root.ObserveAsync(token);
        var original = await BeginAsync("intake/Open Water");
        var originalSource = Assert.Single(original.Sources);
        var requested = originalSource.Decision with { Choice = ImportChoiceKind.UseMatch };
        var unavailable = Accepted(await handlers.HandleAsync(new ReviseNativeImport(original.Id, original.Revision, [requested]),
            root.Command(), token));
        Assert.Null(unavailable.Approval);
        var unsupported = Assert.IsType<MetadataLookupResult>(Assert.Single(unavailable.Sources).Lookup);
        Assert.Equal((MetadataLookupStatus.Unsupported, MetadataCapability.DiscId, Oracle.DiscOnlyProvider),
            (unsupported.Status, unsupported.Provider.Capabilities, unsupported.Provider.Id));
        Assert.Equal(desktopListener, unsupported.Subject.ListenerId);
        Assert.Equal(binding.LocalCatalogId, unsupported.Subject.NativeCatalogId);
        Assert.Equal([MetadataRecoveryAction.MusicBrainz, MetadataRecoveryAction.EmbeddedTags], unsupported.Alternatives);
        Assert.Empty(unsupported.Candidates);
        Assert.Empty(root.LookupCalls);
        Oracle.VerifyUnchanged(baseline, await root.ObserveAsync(token));

        var prior = await BeginAsync(Oracle.InPlaceSource);
        var noNetwork = Assert.Single(prior.Sources).Decision with { Mode = NativeGuidedImportMode.InPlace, Choice = ImportChoiceKind.KeepTags };
        prior = Accepted(await handlers.HandleAsync(new ReviseNativeImport(prior.Id, prior.Revision, [noNetwork]), root.Command(), token));
        var priorApproval = Assert.IsType<NativeImportApproval>(prior.Approval);
        Assert.Equal([Oracle.InPlaceSource], Targets(Assert.Single(prior.Sources)));
        Assert.Empty(root.LookupCalls);

        var recovery = new NativeImportProviderRecovery(originalSource.Source.Id,
            embedded ? MetadataRecoveryAction.EmbeddedTags : MetadataRecoveryAction.MusicBrainz);
        var continued = Accepted(await handlers.HandleAsync(new ReviseNativeImport(unavailable.Id, unavailable.Revision,
            [requested with { Choice = embedded ? ImportChoiceKind.KeepTags : ImportChoiceKind.UseMatch }], recovery), root.Command(), token));
        var selected = Assert.Single(continued.Sources);
        if (!embedded)
        {
            var candidate = Assert.Single(Assert.IsType<MetadataLookupResult>(selected.Lookup).Candidates);
            Assert.Equal(Oracle.MusicBrainzMatch, candidate.Id);
            var exact = requested with { Candidate = new(MetadataProviderPreferences.MusicBrainz, candidate.Id) };
            continued = Accepted(await handlers.HandleAsync(new ReviseNativeImport(continued.Id, continued.Revision, [exact]), root.Command(), token));
            selected = Assert.Single(continued.Sources);
        }
        var current = Assert.IsType<NativeImportApproval>(continued.Approval);
        Assert.Equal(embedded ? MetadataProviderPreferences.EmbeddedTags : MetadataProviderPreferences.MusicBrainz, selected.Lookup?.Provider.Id);
        Assert.Equal([embedded ? Oracle.EmbeddedTarget : Oracle.MusicBrainzTarget], Targets(selected));
        Assert.Equal(Oracle.DiscOnlyProvider, root.SelectedProvider);
        CheckCalls();
        Oracle.VerifyUnchanged(baseline, await root.ObserveAsync(token));

        var run = root.Command();
        Assert.IsType<Outcome<NativeImportReceipt>.Invalid>(await handlers.HandleAsync(
            new ApplyNativeImport(current with { ApprovalId = Guid.Empty }), run, token));
        Assert.IsType<Outcome<NativeImportReceipt>.Conflict>(await handlers.HandleAsync(
            new ApplyNativeImport(current with { ApprovalId = Guid.NewGuid() }), run, token));
        var stale = Assert.IsType<Outcome<NativeImportReceipt>.Conflict>(await handlers.HandleAsync(new ApplyNativeImport(priorApproval), run, token));
        Assert.Equal("native-import-review-superseded", stale.Code);

        Assert.Empty(root.WorkerApplyRequests);
        CheckCalls();
        Oracle.VerifyUnchanged(baseline, await root.ObserveAsync(token));
        var receipt = Accepted(await handlers.HandleAsync(new ApplyNativeImport(current), run, token));
        var actual = Result(Assert.Single(receipt.Sources));
        Assert.Equal([embedded ? Oracle.EmbeddedTarget : Oracle.MusicBrainzTarget], actual.PublishedPaths);
        Assert.Single(root.WorkerApplyRequests);
        CheckCalls();
        var final = await root.ObserveAsync(token);
        var created = Assert.Single(final.Catalog, item => item.Path == actual.PublishedPaths[0]);
        Assert.Equal(embedded ? "First Light demo" : "First Light", created.Title);
        Assert.Equal(actual.AlbumKey, created.AlbumKey);
        Assert.Equal("Open Water", Assert.Single(final.Albums, row => row.NativeKey == created.AlbumKey).Title);
        var sourceBefore = Assert.Single(baseline.Files, file => file.Path == Oracle.CopySource);
        Assert.Equal(sourceBefore with { Path = created.Path }, Assert.Single(final.Files, file => file.Path == created.Path));
        Assert.All(baseline.Files, file => Assert.Contains(file, final.Files));
        Assert.All(baseline.Catalog, item => Assert.Contains(item, final.Catalog));

        async Task<NativeImportReview> BeginAsync(string path)
        {
            var selectedRoot = Accepted(await handlers.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At(path)]),
                root.Command(), token));
            return Accepted(await handlers.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(selectedRoot.Token)),
                root.Command(), token));
        }

        void CheckCalls()
        {
            if (embedded) Assert.Empty(root.LookupCalls);
            else
            {
                var call = Assert.Single(root.LookupCalls);
                Assert.Equal(desktopListener, call.Subject.ListenerId);
                Assert.Equal((MetadataProviderPreferences.MusicBrainz, MetadataCapability.Album, "Open Water",
                    originalSource.Source.Id.ToString("N"), binding.LocalCatalogId),
                    (call.ProviderId, call.Required, call.Album, call.Subject.NativeIdentity, call.Subject.NativeCatalogId));
            }
        }
    }

    /// <summary>Keeps separate album membership and exact member order when one folder contains multiple albums.</summary>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task OneFolderKeepsSeparateNativeAlbumOwners()
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);
        await root.AddMediaAsync("intake/Multiple/01 harbor.flac", "Harbor", "Harbor Relay", "North", token);
        await root.AddMediaAsync("intake/Multiple/02 relay.flac", "Relay", "Harbor Relay", "North", token);
        await root.AddMediaAsync("intake/Multiple/03 lamp.flac", "Lamp", "Lantern", "North", token);
        var before = await root.ObserveAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        var handlers = root.Create(store, binding);
        var selected = Accepted(await handlers.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At("intake/Multiple")]),
            root.Command(), token));
        var review = Accepted(await handlers.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(selected.Token)),
            root.Command(), token));
        Assert.Equal(["Harbor Relay", "Lantern"], review.Sources.Select(source => source.Source.Name));
        Assert.Equal(["01 harbor.flac", "02 relay.flac"], review.Sources[0].Members.Select(member => member.Name));
        Assert.Equal("03 lamp.flac", Assert.Single(review.Sources[1].Members).Name);
        review = Accepted(await handlers.HandleAsync(new ReviseNativeImport(review.Id, review.Revision,
            [.. review.Sources.Select(source => source.Decision with { Choice = ImportChoiceKind.KeepTags })]), root.Command(), token));
        var approval = Assert.IsType<NativeImportApproval>(review.Approval);
        Oracle.VerifyUnchanged(before, await root.ObserveAsync(token));
        var result = Accepted(await handlers.HandleAsync(new ApplyNativeImport(approval), root.Command(), token));
        Assert.Equal(2, result.Sources.Length);
        Assert.All(result.Sources, source =>
        {
            Assert.Equal(NativeImportDisposition.Imported, source.Disposition);
            Assert.NotNull(source.Album);
            Assert.All(source.Items, item => Assert.Equal(source.Album.NativeKey, item.AlbumNativeKey));
        });
        Assert.NotEqual(result.Sources[0].Album?.NativeKey, result.Sources[1].Album?.NativeKey);
        Assert.Equal(2, result.Sources[0].Items.Length);
        Assert.Single(result.Sources[1].Items);
        var after = await root.ObserveAsync(token);
        Assert.Equal(before.Catalog.Length + 3, after.Catalog.Length);
        Assert.Equal(before.Albums.Length + 2, after.Albums.Length);
        await root.VerifyMemberReadbacksAsync(store, binding, token);
        Assert.All(result.Sources.SelectMany(source => source.Files), file =>
            Assert.Equal(file.Sha256, Assert.Single(after.Files, observed => string.Equals(observed.Path,
                "library/" + file.RelativePath, StringComparison.Ordinal)).Payload));
    }

    /// <summary>Checks the exact producer-owned revision and ordered file subset in a distinct regular import review.</summary>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task PublishedMediaIntakePinsProducerRevisionTargetAndSubset()
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);
        var before = await root.ObserveAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        var handlers = root.Create(store, binding);
        var intended = Assert.Single(before.Files, file => file.Path == Oracle.CopySource);
        var omitted = Assert.Single(before.Files, file => file.Path == Oracle.SkipSource);
        var job = Guid.NewGuid();
        const int revision = 12;
        root.MediaPublication = new(job, revision, new(binding.LibraryId, binding.LocalCatalogId),
            [new(root.At(omitted.Path), omitted.Payload, new(omitted.EmbeddedTitle, null, null, null, 1)),
             new(root.At(intended.Path), intended.Payload, new(intended.EmbeddedTitle, null, null, null, 1))]);
        var input = new NativeImportInput.PublishedMedia(job, revision, [new(1, intended.Payload)]);
        Assert.IsType<Outcome<NativeImportReview>.Conflict>(await handlers.HandleAsync(new BeginNativeImport(root.Intake,
            input with { Members = [new(0, intended.Payload)] }), root.Command(), token));
        Assert.IsType<Outcome<NativeImportReview>.Conflict>(await handlers.HandleAsync(new BeginNativeImport(root.Intake,
            input with { JobRevision = revision - 1 }), root.Command(), token));

        var review = Accepted(await handlers.HandleAsync(new BeginNativeImport(root.Intake, input), root.Command(), token));
        var source = Assert.Single(review.Sources);
        Assert.Equal(intended.Payload, Assert.Single(source.Members).MediaSha256);
        review = Accepted(await handlers.HandleAsync(new ReviseNativeImport(review.Id, review.Revision,
            [source.Decision with { Choice = ImportChoiceKind.KeepTags }]), root.Command(), token));
        var approval = Assert.IsType<NativeImportApproval>(review.Approval);
        var valid = root.MediaPublication!;
        root.MediaPublication = valid with { Target = new(binding.LibraryId, Guid.NewGuid()) };
        Assert.IsType<Outcome<NativeImportReceipt>.Conflict>(await handlers.HandleAsync(new ApplyNativeImport(approval), root.Command(), token));
        Oracle.VerifyUnchanged(before, await root.ObserveAsync(token));
        Assert.Empty(root.WorkerApplyRequests);

        root.MediaPublication = valid;
        var finished = Accepted(await handlers.HandleAsync(new ApplyNativeImport(approval), root.Command(), token));
        var published = Assert.Single(Assert.Single(finished.Sources).Files);
        Assert.Equal(intended.Payload, published.Sha256);
        var final = await root.ObserveAsync(token);
        Assert.Contains(omitted, final.Files);
        Assert.Contains(intended, final.Files);
        Assert.Single(final.Files, file => !before.Files.Contains(file));
    }

    /// <summary>Uses the owning profile's effective import mode while keeping a guided choice explicit and review-local.</summary>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task GuidedIntakeCarriesTheScopedNativeDefaultIntoItsFirstReview()
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        var settings = (INativeImportDefaultStore)store;
        Accepted(await settings.SaveNativeImportDefaultAsync(binding, 0, NativeImportFileOperation.InPlace, token));
        var handlers = root.Create(store, binding);
        var selected = Accepted(await handlers.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At(Oracle.InPlaceSource)]),
            root.Command(), token));
        var before = await root.ObserveAsync(token);
        var initial = Accepted(await handlers.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(selected.Token)),
            root.Command(), token));
        var source = Assert.Single(initial.Sources);
        Assert.Equal(NativeGuidedImportMode.InPlace, source.Decision.Mode);
        Assert.Equal([Oracle.InPlaceSource], Targets(source));
        Assert.Null(initial.Approval);
        var changed = Accepted(await handlers.HandleAsync(new ReviseNativeImport(initial.Id, initial.Revision,
            [source.Decision with { Mode = NativeGuidedImportMode.Copy, Choice = ImportChoiceKind.KeepTags }]), root.Command(), token));
        Assert.Equal(NativeGuidedImportMode.Copy, Assert.Single(changed.Sources).Decision.Mode);
        Assert.Equal(NativeImportFileOperation.InPlace, Accepted(await settings.ReadNativeImportDefaultAsync(binding, token)).Override);
        Oracle.VerifyUnchanged(before, await root.ObserveAsync(token));
    }

    /// <summary>Reads the one explicitly selected release through MusicBrainz's actual client and imports its assigned track metadata.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "NativeDesktop")]
    public async Task SelectedMusicBrainzReleaseUsesExactMediumAndTrackMapping(bool substituteRelease)
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture { SelectedProvider = MetadataProviderPreferences.MusicBrainz };
        await root.PrepareAsync(token);
        await root.AddMediaAsync("intake/Harbor/01.flac", "First demo", "Harbor", "North", token);
        await root.AddMediaAsync("intake/Harbor/02.flac", "Second demo", "Harbor", "North", token, track: 2);
        var before = await root.ObserveAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        using var providerRoute = new SelectedReleaseTransport(substituteRelease);
        using var client = new HttpClient(providerRoute);
        var actualProvider = new MusicBrainzMetadataProvider(client, new Uri("https://musicbrainz.test"), TimeProvider.System, NullLogger.Instance);
        var handlers = root.Create(store, binding, actualProvider);

        var selected = Accepted(await handlers.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At("intake/Harbor")]),
            root.Command(), token));
        var review = Accepted(await handlers.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(selected.Token)),
            root.Command(), token));
        Assert.Empty(providerRoute.Paths);
        var requested = Assert.Single(review.Sources).Decision with { Choice = ImportChoiceKind.UseMatch };
        review = Accepted(await handlers.HandleAsync(new ReviseNativeImport(review.Id, review.Revision, [requested]), root.Command(), token));
        Assert.Null(review.Approval);
        var candidate = Assert.Single(Assert.IsType<MetadataLookupResult>(Assert.Single(review.Sources).Lookup).Candidates);
        Assert.True(candidate.Tracks.IsEmpty);
        Assert.StartsWith("/ws/2/release?fmt=json&limit=5&query=", Assert.Single(providerRoute.Paths));

        var chosen = requested with { Candidate = new(MetadataProviderPreferences.MusicBrainz, candidate.Id) };
        review = Accepted(await handlers.HandleAsync(new ReviseNativeImport(review.Id, review.Revision, [chosen]), root.Command(), token));
        var releasePath = FormattableString.Invariant($"/ws/2/release/{providerRoute.Requested:D}?fmt=json&inc=recordings+artist-credits+media");
        Assert.Equal(releasePath, providerRoute.Paths[1]);
        Assert.Equal(2, providerRoute.Paths.Count);
        Oracle.VerifyUnchanged(before, await root.ObserveAsync(token));
        if (substituteRelease)
        {
            Assert.Null(review.Approval);
            Assert.Equal("native-import-release-details-unavailable", Assert.Single(review.Sources).Diagnostic);
            Assert.Empty(root.WorkerApplyRequests);
            return;
        }
        var approval = Assert.IsType<NativeImportApproval>(review.Approval);
        var result = Accepted(await handlers.HandleAsync(new ApplyNativeImport(approval), root.Command(), token));
        var album = Assert.Single(result.Sources);
        Assert.Equal(["First mastered", "Second mastered"], album.Items.Select(row => row.Title));
        Assert.Equal("Harbor Remastered", album.Album?.Title);
        Assert.Equal(2, providerRoute.Paths.Count);
        var after = await root.ObserveAsync(token);
        for (var index = 0; index < album.Files.Length; index++)
        {
            var expected = Assert.Single(before.Files, file => file.Path.StartsWith("intake/Harbor/", StringComparison.Ordinal) &&
                file.Path.EndsWith(FormattableString.Invariant($"0{index + 1}.flac"), StringComparison.Ordinal));
            var relative = "library/" + album.Files[index].RelativePath;
            Assert.Equal(expected with { Path = relative }, Assert.Single(after.Files, file => string.Equals(file.Path, relative, StringComparison.Ordinal)));
        }
    }

    /// <summary>Verifies reviewed duplicate choices against independent stock keys, file generation and byte readback.</summary>
    [Theory]
    [InlineData(NativeImportCollisionChoice.KeepBoth, null)]
    [InlineData(NativeImportCollisionChoice.Replace, null)]
    [InlineData(NativeImportCollisionChoice.Replace, "generation")]
    [InlineData(NativeImportCollisionChoice.Replace, "mapping")]
    [Trait("Category", "NativeDesktop")]
    public async Task DuplicateChoiceUsesTheExactOwnedFileAndNativeRevision(NativeImportCollisionChoice choice, string? externalChange)
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);
        using (var incoming = TagLib.File.Create(root.At(Oracle.DuplicateSource)))
        {
            incoming.Tag.Comment = "Reviewed duplicate copy";
            incoming.Save();
        }
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        var handlers = root.Create(store, binding);
        var before = await root.ObserveAsync(token);
        var original = Assert.Single(before.Catalog, row => row.Path == Oracle.DuplicateTarget);
        var priorFile = Assert.Single(before.Files, row => row.Path == Oracle.DuplicateTarget);
        var originalSource = Assert.Single(before.Files, row => row.Path == Oracle.DuplicateSource);
        Assert.NotEqual(priorFile.Payload, originalSource.Payload);
        var selected = Accepted(await handlers.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At("intake/Winter Signals")]),
            root.Command(), token));
        var pending = Accepted(await handlers.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(selected.Token)),
            root.Command(), token));
        var duplicate = Assert.Single(pending.Sources);
        Assert.True(duplicate.CanReplace);
        Assert.Null(pending.Approval);
        var reviewed = Accepted(await handlers.HandleAsync(new ReviseNativeImport(pending.Id, pending.Revision,
            [duplicate.Decision with { Choice = ImportChoiceKind.KeepTags, Collision = choice }]), root.Command(), token));
        var plan = Assert.IsType<NativeImportGroupPlan>(Assert.Single(reviewed.Sources).Plan);
        Assert.Equal(choice, plan.Collision?.Choice);
        var approval = Assert.IsType<NativeImportApproval>(reviewed.Approval);
        Oracle.VerifyUnchanged(before, await root.ObserveAsync(token));
        if (externalChange == "generation")
        {
            var targetPath = root.At(Oracle.DuplicateTarget);
            var sameBytes = root.At("library/Juniper/Winter Signals/generation.tmp");
            File.Copy(targetPath, sameBytes);
            File.Move(sameBytes, targetPath, overwrite: true);
        }
        else if (externalChange == "mapping")
        {
            var owner = (INativeLibraryBindingStore)store;
            var old = Assert.IsType<NativeEntityKey>(Accepted(await owner.ReadNativeEntityKeyAsync(binding.LibraryId, binding.LocalCatalogId,
                NativeEntityKind.Item, root.Duplicate, token)));
            Accepted(await owner.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                [new(old with { LastObservedRevision = old.LastObservedRevision + 1 }, old.LastObservedRevision)], token));
        }

        var execution = root.Command();
        var result = Accepted(await handlers.HandleAsync(new ApplyNativeImport(approval), execution, token));
        var after = await root.ObserveAsync(token);
        var actual = Assert.Single(result.Sources);
        if (externalChange is not null)
        {
            Assert.Equal(NativeImportDisposition.Failed, actual.Disposition);
            Assert.Equal(externalChange == "mapping" ? "native-import-replace-native-revision-changed" :
                "native-import-replace-target-changed", actual.Diagnostic);
            Assert.Empty(root.WorkerApplyRequests);
            Oracle.VerifyUnchanged(before, after);
            return;
        }

        Assert.Equal(choice == NativeImportCollisionChoice.Replace ? NativeImportDisposition.Replaced : NativeImportDisposition.Imported,
            actual.Disposition);
        var path = choice == NativeImportCollisionChoice.Replace
            ? Oracle.DuplicateTarget : "library/Juniper/Winter Signals/orbit (2).flac";
        Assert.Equal(path, "library/" + Assert.Single(actual.Files).RelativePath);
        var observed = Assert.Single(after.Catalog, row => row.Path == path);
        Assert.Equal(originalSource with { Path = path }, Assert.Single(after.Files, file => file.Path == path));
        Assert.Contains(originalSource, after.Files);
        if (choice == NativeImportCollisionChoice.Replace)
        {
            Assert.Equal(original.NativeKey, observed.NativeKey);
            Assert.Equal(original.AlbumKey, observed.AlbumKey);
            Assert.Equal(before.Catalog.Length, after.Catalog.Length);
        }
        else
        {
            Assert.NotEqual(original.NativeKey, observed.NativeKey);
            Assert.Contains(original, after.Catalog);
            Assert.Contains(priorFile, after.Files);
        }
        var writes = root.WorkerApplyRequests.Count;
        var repeated = Accepted(await handlers.HandleAsync(new ApplyNativeImport(approval), execution, token));
        Assert.Equal(result.OperationId, repeated.OperationId);
        Assert.Equal(writes, root.WorkerApplyRequests.Count);
        Oracle.VerifyUnchanged(after, await root.ObserveAsync(token));
        await root.VerifyMemberReadbacksAsync(store, binding, token);
    }

    /// <summary>Refuses Move and Replace when the already resident source is the duplicate destination itself.</summary>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task MoveCannotReplaceAndRetireItsOwnSelectedTarget()
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true);
        var binding = await root.BindAsync(store, token);
        var handler = root.Create(store, binding);
        var baseline = await root.ObserveAsync(token);
        var selected = Accepted(await handler.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At(Oracle.DuplicateTarget)]),
            root.Command(), token));
        var review = Accepted(await handler.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(selected.Token)),
            root.Command(), token));
        var source = Assert.Single(review.Sources);
        Assert.False(source.CanReplace);
        var judged = Accepted(await handler.HandleAsync(new ReviseNativeImport(review.Id, review.Revision,
            [source.Decision with { Mode = NativeGuidedImportMode.Move, Choice = ImportChoiceKind.KeepTags,
                Collision = NativeImportCollisionChoice.Replace }]), root.Command(), token));
        Assert.Null(judged.Approval);
        Assert.False(Assert.Single(judged.Sources).CanReplace);
        Assert.Empty(root.WorkerApplyRequests);
        Oracle.VerifyUnchanged(baseline, await root.ObserveAsync(token));
    }

    private static T Accepted<T>(Outcome<T> result)
    {
        Assert.True(result is Outcome<T>.Success, result.ToString());
        return ((Outcome<T>.Success)result).Value;
    }

    private static NativeGuidedImportMode Mode(Oracle.Mode mode) => mode switch
    {
        Oracle.Mode.Copy => NativeGuidedImportMode.Copy,
        Oracle.Mode.Move => NativeGuidedImportMode.Move,
        Oracle.Mode.InPlace => NativeGuidedImportMode.InPlace,
        Oracle.Mode.Retag => NativeGuidedImportMode.Retag,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static string[] Targets(NativeImportSourceReview review) => review.Plan is null ? [] :
        [.. review.Plan.Members.Select(member => "library/" + member.Proposed.RelativeAudioPath)];

    private static Oracle.Result Result(NativeImportSourceResult result) => new(result.Source.Name, result.Disposition switch
    {
        NativeImportDisposition.Imported => Oracle.Status.Imported,
        NativeImportDisposition.Retagged => Oracle.Status.Retagged,
        NativeImportDisposition.Duplicate => Oracle.Status.Duplicate,
        NativeImportDisposition.Skipped => Oracle.Status.Skipped,
        NativeImportDisposition.Failed => Oracle.Status.Failed,
        _ => throw new InvalidDataException(result.Diagnostic)
    }, [.. result.Files.Select(file => "library/" + file.RelativePath)], result.Album?.NativeKey ?? result.Items.FirstOrDefault()?.AlbumNativeKey,
        [.. result.Items.Select(item => item.NativeKey)]);

    internal sealed partial class IntakeFixture : IDisposable
    {
        private readonly DirectoryInfo temporary = Directory.CreateTempSubdirectory("beets-guided-native-import-");
        private readonly Guid library = Guid.NewGuid(), catalog = Guid.NewGuid(), origin = Guid.NewGuid(), profile = Guid.NewGuid();
        private readonly NativeImportTagReader tags = new(NullLogger.Instance);
        private readonly Preferences preferences = new();
        private NativeLibraryLocations locations = null!;

        internal Guid Intake { get; } = Guid.NewGuid();
        internal Guid Origin => origin;
        internal Guid Retag { get; } = Guid.NewGuid();
        internal Guid Duplicate { get; } = Guid.NewGuid();
        internal string SelectedProvider { get => preferences.Selected; set => preferences.Selected = value; }
        internal List<MetadataProviderRequest> LookupCalls { get; } = [];
        internal List<NativeWorkerRequest> WorkerApplyRequests { get; } = [];
        internal string AppDatabase => At("desktop.db");
        internal MediaImportDraft? MediaPublication { get; set; }
        internal string At(string relative) => Path.Combine(temporary.FullName, Path.Combine(relative.Split('/')));
        internal CommandContext Command() => new(new(Guid.NewGuid(), origin), Guid.NewGuid());
        /// <summary>Exposes the controlled provider catalog to the real preference owner and guided-import lookup.</summary>
        /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider keeps configured choices and actual routing on the same catalog.</remarks>
        internal MetadataProviderCatalog CreateMetadataCatalog(IMetadataNetworkProvider? musicBrainz = null) =>
            new([new Network(Oracle.AlbumProvider, MetadataCapability.Album, LookupCalls),
                new Network(Oracle.DiscOnlyProvider, MetadataCapability.DiscId, LookupCalls),
                musicBrainz ?? new Network(MetadataProviderPreferences.MusicBrainz, MetadataCapability.Album, LookupCalls)]);

        internal NativeGuidedImportHandlers Create(LiteDbDesktopPlaylistStore store, NativeLibraryBinding binding, IMetadataNetworkProvider? musicBrainz = null,
            INativeImportSourcePicker? picker = null, IMetadataLookup? metadataLookup = null,
            Func<PrepareMediaJobImport, CommandContext, CancellationToken, Task<Outcome<MediaImportDraft>>>? prepareMedia = null,
            Guid? metadataListener = null) =>
            new(new Owner(binding, origin), store, new StockWorker(WorkerApplyRequests), metadataLookup ??
                new MetadataProviderHandlers(metadataListener ?? origin, preferences, CreateMetadataCatalog(musicBrainz), new EmbeddedMetadataReader(NullLogger.Instance)),
                new NativeImportFiles(tags, new NativeImportReplacementFileOwner()), store,
                prepareMedia ?? PrepareMediaAsync, picker, logger: NullLogger.Instance, defaults: store, metadataListener: metadataListener);

        internal Task AddMediaAsync(string relative, string title, string album, string artist, CancellationToken token, uint track = 1) =>
            MediaAsync(relative, title, album, artist, token, track);

        private Task<Outcome<MediaImportDraft>> PrepareMediaAsync(PrepareMediaJobImport request, CommandContext context, CancellationToken token) =>
            Task.FromResult<Outcome<MediaImportDraft>>(MediaPublication is { } publication && request.JobId == publication.JobId &&
                request.ExpectedRevision == publication.JobRevision ? new Outcome<MediaImportDraft>.Success(publication) :
                new Outcome<MediaImportDraft>.Conflict("fixture-publication-revision-changed", MediaPublication?.JobRevision));

        internal async Task PrepareAsync(CancellationToken token)
        {
            var native = temporary.CreateSubdirectory("native").FullName;
            var key = new NativeReplicaOperationKey(library, Guid.NewGuid(), origin, Guid.NewGuid());
            locations = new(At("profile.yaml"), NativeReplicaProvisioning.CatalogPath(native, key, catalog),
                temporary.CreateSubdirectory("library").FullName);
            await File.WriteAllTextAsync(locations.ConfigurationPath, JsonSerializer.Serialize(new
            {
                directory = locations.MusicRoot, library = locations.CatalogPath,
                paths = new Dictionary<string, string>
                {
                    ["album:Open Water (2025)"] = "Aster/Open Water (2025)/First Light",
                    ["album:Open Water"] = "Aster/Open Water/$title",
                    ["album:Winter Signals"] = "Juniper/Winter Signals/orbit",
                    ["album:Sea Passage"] = "Mara/Sea Passage/ferry",
                    ["album:Second Hand"] = "Mara/Second Hand/$track $title",
                    ["default"] = "$albumartist/$album/$title"
                }
            }), token);
            await MediaAsync(Oracle.CopySource, "First Light demo", "Open Water", "Aster and the Coast", token);
            await MediaAsync(Oracle.DuplicateSource, "Orbit", "Winter Signals", "Juniper", token);
            await MediaAsync(Oracle.DuplicateTarget, "Orbit", "Winter Signals", "Juniper", token);
            await MediaAsync(Oracle.RetagTarget, "Northbound", "", "North", token);
            await MediaAsync(Oracle.MoveSource, "Ferry", "Sea Passage", "Mara Vale", token);
            await MediaAsync(Oracle.InPlaceSource, "Unreleased Demo", "", "Artist", token);
            await MediaAsync(Oracle.SkipSource, "Quiet", "", "Artist", token);
            await MediaAsync("library/Private/untouched.flac", "Private", "", "Artist", token);
            await File.WriteAllBytesAsync(At("intake/archive.zip"), [0x50, 0x4b, 0x00], token);
            var album = Guid.NewGuid();
            var seed = new NativeReplicaProvisioningIntent(1, key, catalog, new string('B', 64), 0, native, locations,
            [
                new(album, null, new(NativeEntityKind.Album, 45, "Winter Signals", "Juniper", "Winter Signals", "Juniper",
                    null, null, "", 0, 0, 0, 0, new string('A', 64), [])),
                new(Guid.NewGuid(), album, new(NativeEntityKind.Item, 81, "Orbit", "Juniper", "Winter Signals", "Juniper",
                    45, Oracle.DuplicateTarget["library/".Length..], "", 0, 1, 0, 0, new string('A', 64), [])),
                new(Retag, null, new(NativeEntityKind.Item, 91, "Old Northbound", "North", "", "North",
                    null, Oracle.RetagTarget["library/".Length..], "", 0, 1, 0, 0, new string('A', 64), []))
            ]);
            var result = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
                Baseline: new(seed, NativeReplicaProvisioning.ComputeDigest(seed))), token);
            Assert.True(result.Status == NativeWorkerStatus.Success, result.Code);
        }

        internal async Task<NativeLibraryBinding> BindAsync(INativeLibraryBindingStore store, CancellationToken token)
        {
            var initial = await InspectAsync(token);
            var binding = Accepted(await store.SaveNativeLibraryBindingAsync(new(profile, library, catalog, locations.ConfigurationPath,
                locations.CatalogPath, locations.MusicRoot, initial.Capabilities.CapabilityDigest, null, 0), 0, token));
            var target = Assert.Single(initial.Items, item => "library/" + item.RelativeAudioPath == Oracle.RetagTarget);
            var duplicate = Assert.Single(initial.Items, item => "library/" + item.RelativeAudioPath == Oracle.DuplicateTarget);
            Accepted(await store.SaveNativeEntityKeysAsync(profile, binding.Revision,
                [new(new(library, NativeEntityKind.Item, Retag, catalog, target.NativeKey, 1, target.IdentityDigest), null),
                 new(new(library, NativeEntityKind.Item, Duplicate, catalog, duplicate.NativeKey, 1, duplicate.IdentityDigest), null)], token));
            return binding;
        }

        internal async Task VerifyMemberReadbacksAsync(INativeLibraryBindingStore store, NativeLibraryBinding binding, CancellationToken token)
        {
            foreach (var applied in WorkerApplyRequests)
            {
                var verifiedGroup = await NativeCatalogRemovalIntegrationTests.RunAsync(applied with
                {
                    Operation = NativeWorkerOperation.ReadImportGroupOutcome
                }, token);
                Assert.True(verifiedGroup.Status == NativeWorkerStatus.Success, verifiedGroup.Code);
                var readback = Assert.IsType<NativeImportGroupReadback>(verifiedGroup.ImportGroup?.Readback);
                if (readback.Album is not null) Assert.Equal(NativeEntityKind.Album, readback.Effects[0].Approval.Intent.TargetKind);
                Assert.Equal(readback.Items.Length + (readback.Album is null ? 0 : 1), readback.Effects.Length);
                foreach (var effect in readback.Effects)
                {
                    var intent = effect.Approval.Intent;
                    var genericOwner = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ReadOutcome,
                        locations, effect.Approval), token);
                    Assert.True(genericOwner.Status == NativeWorkerStatus.Success, genericOwner.Code);
                    Assert.Equal(intent.Key, genericOwner.Mutation?.OwningOperation);
                    Assert.Equal(effect.Approval.ApprovedIntentDigest, genericOwner.Mutation?.OwningApprovalDigest);
                    var mapped = Assert.IsType<NativeEntityKey>(Accepted(await store.ReadNativeEntityKeyAsync(binding.LibraryId,
                        binding.LocalCatalogId, intent.TargetKind, intent.StableEntityId, token)));
                    Assert.Equal(effect.Readback.NativeKey, mapped.NativeKey);
                    Assert.Equal((intent.ExpectedNativeRevision ?? 0) + 1, mapped.LastObservedRevision);
                    Assert.Equal(effect.Readback.Record!.IdentityDigest, mapped.NativeIdentityDigest);
                }
            }
        }

        /// <summary>Reads the stock catalog and hashes the supported files in both owned test directories.</summary>
        /// <remarks>2026-12-31: FR-MEDIAWORKFLOW-001#ac-convert-extract and FR-NATIVELIBRARY-001#ac-import-retag include M4A in the exact imported-file readback.</remarks>
        internal async Task<Oracle.State> ObserveAsync(CancellationToken token)
        {
            var native = await InspectAsync(token);
            var media = new List<Oracle.AudioFile>();
            foreach (var parent in new[] { "intake", "library" })
            {
                foreach (var path in Directory.EnumerateFiles(At(parent), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                {
                    var extension = Path.GetExtension(path);
                    if (extension is not (".flac" or ".m4a" or ".zip")) continue;
                    var bytes = await File.ReadAllBytesAsync(path, token);
                    var title = extension == ".zip" ? "" : Accepted(await tags.ReadAsync(path, token)).Title;
                    media.Add(new(Path.GetRelativePath(temporary.FullName, path).Replace(Path.DirectorySeparatorChar, '/'),
                        title, Convert.ToHexString(SHA256.HashData(bytes))));
                }
            }
            return new([.. native.Items.Select(item => new Oracle.CatalogItem(item.NativeKey, "library/" + item.RelativeAudioPath,
                    item.Title, string.IsNullOrEmpty(item.Album) ? null : item.Album, item.AlbumNativeKey))], [.. media],
                [.. native.Albums.Select(album => new Oracle.CatalogAlbum(album.NativeKey, album.Title, album.Artist))]);
        }

        private async Task<NativeCatalogInspection> InspectAsync(CancellationToken token)
        {
            var reply = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, locations), token);
            Assert.True(reply.Status == NativeWorkerStatus.Success, reply.Code);
            return Assert.IsType<NativeCatalogInspection>(reply.Inspection);
        }

        private async Task MediaAsync(string relative, string title, string album, string artist, CancellationToken token, uint track = 1)
        {
            using var template = new MemoryStream(Oracle.ArchiveFixture.CreateReviewedArchive());
            using var archive = new ZipArchive(template, ZipArchiveMode.Read);
            await using var original = archive.GetEntry(Oracle.ZipMember1)!.Open();
            var path = At(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var output = File.Create(path)) await original.CopyToAsync(output, token);
            using var editable = TagLib.File.Create(path);
            editable.Tag.Title = title;
            editable.Tag.Album = album;
            editable.Tag.Performers = [artist];
            editable.Tag.AlbumArtists = [artist];
            editable.Tag.Track = track;
            editable.Save();
        }

        public void Dispose() => temporary.Delete(recursive: true);
    }

    private sealed class Owner(NativeLibraryBinding binding, Guid actor) : INativeManagementOwnerResolver
    {
        public Task<Outcome<NativeManagementCatalogOwner>> ResolveAsync(RequestContext context, bool writable, CancellationToken token) =>
            Task.FromResult<Outcome<NativeManagementCatalogOwner>>(context.OriginInstanceId == actor && context.DirectCatalog is null
                ? new Outcome<NativeManagementCatalogOwner>.Success(new(binding, actor, null, null))
                : new Outcome<NativeManagementCatalogOwner>.Invalid([new("fixture-foreign-catalog")]));
    }

    private sealed class SelectedReleaseTransport(bool substituteRelease) : HttpMessageHandler
    {
        internal Guid Requested { get; } = Guid.NewGuid();
        internal List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Paths.Add(uri.PathAndQuery);
            var search = uri.AbsolutePath == "/ws/2/release";
            object body = search
                ? new { releases = new[] { new { id = Requested, title = "Harbor Remastered" } } }
                : new
                {
                    id = substituteRelease ? Guid.NewGuid() : Requested, title = "Harbor Remastered",
                    media = new[] { new
                    {
                        position = 1, tracks = new[]
                        {
                            new { position = 1, title = "First mastered", recording = new { title = "First mastered" } },
                            new { position = 2, title = "Second mastered", recording = new { title = "Second mastered" } }
                        }
                    } }
                };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StockWorker(List<NativeWorkerRequest> writes) : INativeLibraryWorker
    {
        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            if (request.Operation == NativeWorkerOperation.ApplyImportGroup) writes.Add(request);
            return NativeCatalogRemovalIntegrationTests.RunAsync(request, token);
        }
    }

    private sealed class Preferences : IQueryHandler<GetPreference, EffectivePreference>
    {
        internal string Selected { get; set; } = Oracle.AlbumProvider;
        public Task<Outcome<EffectivePreference>> HandleAsync(GetPreference query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<EffectivePreference>>(new Outcome<EffectivePreference>.Success(
                new(MetadataProviderPreferences.Source, new PreferenceValue.Text(Selected), PreferenceSource.LocalOverride, 1, true, false)));
    }

    private sealed class Network(string id, MetadataCapability capability, List<MetadataProviderRequest> calls) : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor { get; } = new(id, id, capability);
        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token)
        {
            calls.Add(request);
            ImmutableArray<MetadataCandidate> matches = id == Oracle.AlbumProvider
                ? [Suggestion(Oracle.OriginalMatch, "Open Water", "First Light"),
                   Suggestion(Oracle.SelectedMatch, "Open Water (2025)", "First Light (2025)")]
                : [Suggestion(Oracle.MusicBrainzMatch, "Open Water", "First Light")];
            return Task.FromResult<Outcome<ImmutableArray<MetadataCandidate>>>(new Outcome<ImmutableArray<MetadataCandidate>>.Success(matches));
        }

        private static MetadataCandidate Suggestion(string id, string album, string track) =>
            new(id, album, "Aster and the Coast", album, "Aster and the Coast", [new(1, track, "Aster and the Coast")], 1);
    }
}
