using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Oracle = BeetsMan.Testing.DirectNativeImportMediaOriginAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed class DirectNativeImportMediaOriginBindingTests
{
    /// <summary>Serves the actual stock import's approved bytes over mutually authenticated Direct ranges.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and ac-native-pending-track exercise real signed consent, outbox and filesystem owners.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task ImportedAudioUsesTheExactAuthoredGenerationAndLiveConsent()
    {
        using var fixture = new DirectPeerControlChannelTests();
        await fixture.AssertDirectNativeImportMediaOriginAsync(false, TestContext.Current.CancellationToken);
    }

    /// <summary>Replicates a stock same-path replacement over Direct through the verified playback owner.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-durable-reconciliation bind the origin, recipient, resumable transfer and local playback.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task ImportedReplacementBecomesPlayableOnlyAfterVerifiedWireCommit()
    {
        using var fixture = new DirectPeerControlChannelTests();
        await fixture.AssertDirectNativeImportMediaOriginAsync(true, TestContext.Current.CancellationToken);
    }

    /// <summary>Retains the baseline audio transport's existing resume, readback and revocation proof alongside the new edit source.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves complete native baseline transfer behavior.</remarks>
    [Fact]
    public async Task BaselineTransportRetainsOriginalScopedReceipts()
    {
        using var fixture = new DirectPeerControlChannelTests();
        await fixture.NativeMediaOwnedCheckpointAndMembershipSurviveRestartAndRevocation();
    }
}

public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Publishes through the native review owner, reopens the author store, and observes actual ready/range frames.</summary>
    /// <remarks>2026-12-13: TEST-LIBRARYREPLICA-001#ac-mock-then-bind reuses the preceding mock oracle with independent stock and wire observations.</remarks>
    internal async Task AssertDirectNativeImportMediaOriginAsync(bool recipientRoundTrip, CancellationToken token)
    {
        using var authorCertificate = CreateCertificate();
        using var recipientCertificate = CreateCertificate();
        var directory = Directory.CreateTempSubdirectory("beets-direct-edit-origin-");
        try
        {
            var actor = new MediaStoreFixture(directory, new(Guid.NewGuid(), Key(authorCertificate)), new(Guid.NewGuid(), Key(recipientCertificate)));
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target,
                [.. Enumerable.Repeat((byte)1, 32)], [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(3));
            var digest = DirectPeerAgreementProof.GetTermsDigest(transcript);
            var firstInput = await DirectImportInputAsync(directory, "first.m4a", 'a', token);
            var replacementInput = await DirectImportInputAsync(directory, "replacement.m4a", 'b', token);
            var originalBytes = await File.ReadAllBytesAsync(firstInput, token);
            var bytes = await File.ReadAllBytesAsync(replacementInput, token);
            Assert.InRange(bytes.Length, Oracle.Boundary + 1, 2 * Oracle.Boundary);
            Assert.NotEqual(Convert.ToHexString(SHA256.HashData(originalBytes)), Convert.ToHexString(SHA256.HashData(bytes)));
            NativeImportSourceResult replaced;
            Guid receivedItem = Guid.Empty;
            MediaEndpoints endpoints;
            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var stock = await ProvisionMixedStockCatalogAsync(actor, source, target, authorCertificate, recipientCertificate, transcript, digest, token);
                endpoints = new(authorCertificate, recipientCertificate, new(source, TimeProvider.System), new(target, TimeProvider.System), actor.Source, actor.Target);
                var owner = new DirectImportOwner(new(stock.Binding, actor.Source.InstanceId, null, null));
                var handler = new NativeGuidedImportHandlers(owner, source, NewMixedStockProcess(), new DirectEmbeddedOnly(),
                    new(new NativeImportTagReader(NullLogger.Instance), new NativeImportReplacementFileOwner()), source,
                    (_, _, _) => throw new InvalidOperationException("Unexpected media-job lookup."), defaults: source);
                var imported = await ApplyDirectOriginImportAsync(handler, actor.Source.InstanceId, firstInput, NativeImportCollisionChoice.None, token);
                Assert.True(imported.Disposition == NativeImportDisposition.Imported, imported.Diagnostic);
                if (recipientRoundTrip)
                    receivedItem = await ReceiveFirstDirectImportGenerationAsync(actor, endpoints, source, target, imported, originalBytes, token);
                replaced = await ApplyDirectOriginImportAsync(handler, actor.Source.InstanceId, replacementInput, NativeImportCollisionChoice.Replace, token);
                Assert.True(replaced.Disposition == NativeImportDisposition.Replaced, replaced.Diagnostic);
                Assert.Equal(Assert.Single(imported.Items).NativeKey, Assert.Single(replaced.Items).NativeKey);
                Assert.Equal(Assert.Single(imported.Files).RelativePath, Assert.Single(replaced.Files).RelativePath);
            }

            if (recipientRoundTrip)
            {
                await VerifyDirectImportReplacementRoundTripAsync(actor, endpoints, receivedItem, replaced, originalBytes, bytes, digest, token);
                return;
            }

            using (var source = actor.OpenSource())
            using (var target = actor.OpenTarget())
            {
                var sender = new DirectNativeMediaSource(source, actor.SourceStage);
                endpoints = endpoints with { SenderJournal = new(source, TimeProvider.System), ReceiverJournal = new(target, TimeProvider.System) };
                var work = Assert.Single(MediaSuccess(await source.ReadPendingDirectNativeEditScopesAsync(actor.Source, token)));
                var head = MediaSuccess(await source.ReadDirectNativeEditHeadAsync(work.Outbound, actor.Source, actor.Target, token));
                var frame = Assert.IsType<DirectNativeEditFrame>(MediaSuccess(await source.ReadDirectNativeEditOutboundAsync(
                    new(work.Outbound, head), actor.Source, actor.Target, token)));
                var media = Assert.IsType<NativeImportedMedia>(frame.Delivery.ImportMedia);
                var path = Assert.Single(replaced.Files).RelativePath;
                Assert.Equal(path, media.RelativePath);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(originalBytes)), media.PreviousSha256);
                var item = frame.Delivery.Approval.Intent.StableEntityId;
                var offer = Assert.IsType<DirectNativeImportMediaOffer>(DirectNativeImportMedia.Create(frame, actor.TargetCatalog));
                var expectedScope = new NativeReplicaMediaScope(new(actor.Library, actor.Agreement, actor.Source.InstanceId, frame.Delivery.Key.OperationId),
                    actor.TargetCatalog, DirectNativeEditJson.Fingerprint(frame), frame.Delivery.Approval.ApprovedIntentDigest);
                var expected = new Oracle.Case(expectedScope, item, bytes, true, true, path);
                var pinned = Assert.IsType<DirectNativeMediaSourceAdmission>(await sender.ReadAsync(offer.Request,
                    offer.Approval.ApprovedManifestDigest, actor.Source, actor.Target, token));
                Assert.Equal(actor.SourceRoot, pinned.ApprovedRoot);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(actor.SourceRoot, path), token));
                var observation = await ObserveDirectOriginRangesAsync(endpoints, sender, offer, pinned.Approval, null, token);
                Oracle.Verify(expected, observation);

                var foreign = actor.Target with { InstanceId = Guid.NewGuid() };
                Assert.Null(await sender.ReadAsync(offer.Request, null, actor.Source, foreign, token));
                var wrongCatalog = Assert.IsType<DirectNativeImportMediaOffer>(DirectNativeImportMedia.Create(frame, Guid.NewGuid()));
                Assert.Null(await sender.ReadAsync(wrongCatalog.Request, wrongCatalog.Approval.ApprovedManifestDigest, actor.Source, actor.Target, token));
                Assert.Null(await sender.ReadAsync(offer.Request with { Scope = expectedScope with
                    { Baseline = expectedScope.Baseline with { OperationId = Guid.NewGuid() } } }, null, actor.Source, actor.Target, token));
                Assert.Null(await sender.ReadAsync(offer.Request with { Scope = expectedScope with { SourceManifestDigest = new string('E', 64) } },
                    null, actor.Source, actor.Target, token));
                Assert.Null(await sender.ReadAsync(offer.Request with { Scope = expectedScope with { MetadataApprovalDigest = new string('F', 64) } },
                    null, actor.Source, actor.Target, token));
                Assert.False(await sender.AllowsAsync(offer.Request, offer.Approval.ApprovedManifestDigest, actor.TargetRoot, actor.Source, actor.Target, token));

                var sourceFile = Path.Combine(actor.SourceRoot, path);
                await File.WriteAllBytesAsync(sourceFile, originalBytes, token);
                Oracle.Verify(expected with { Offered = false, Continued = false },
                    await ObserveDirectOriginRangesAsync(endpoints, sender, offer, pinned.Approval, null, token, expectDamagedSource: true));
                await File.WriteAllBytesAsync(sourceFile, bytes, token);

                var denied = await ObserveDirectOriginRangesAsync(endpoints, sender, offer, pinned.Approval, async cancellation =>
                {
                    var revoke = Sign(recipientCertificate, actor.Target.InstanceId, digest, DirectPeerProofKind.Revoke);
                    Assert.False(VerifyAccepted(await endpoints.SenderJournal.RecordAsync(actor.Agreement, actor.Target, revoke, 3, cancellation)).IsActive);
                }, token);
                Oracle.Verify(expected with { Continued = false }, denied);
                Assert.Null(await sender.ReadAsync(offer.Request, offer.Approval.ApprovedManifestDigest, actor.Source, actor.Target, token));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<string> DirectImportInputAsync(DirectoryInfo directory, string name, char generation, CancellationToken token)
    {
        var path = Path.Combine(directory.FullName, name);
        var fixture = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone-44100-mono.m4a"), token);
        await File.WriteAllBytesAsync(path, fixture, token);
        using var media = TagLib.File.Create(path);
        media.Tag.Title = "Direct fixture recording";
        media.Tag.Album = "Direct fixture album";
        media.Tag.Performers = ["Direct fixture artist"];
        media.Tag.AlbumArtists = ["Direct fixture artist"];
        media.Tag.Track = 1;
        media.Tag.Comment = new string(generation, Oracle.Boundary + 96);
        media.Save();
        return path;
    }

    private static async Task<NativeImportSourceResult> ApplyDirectOriginImportAsync(NativeGuidedImportHandlers handler,
        Guid origin, string audio, NativeImportCollisionChoice collision, CancellationToken token)
    {
        var request = new RequestContext(Guid.NewGuid(), origin);
        var intake = Guid.NewGuid();
        var selection = MediaSuccess(await handler.HandleAsync(new SelectNativeImportSources(intake, [audio]), new(request, Guid.NewGuid()), token));
        var review = MediaSuccess(await handler.HandleAsync(new BeginNativeImport(intake, new NativeImportInput.Picked(selection.Token)),
            new(request, Guid.NewGuid()), token));
        var decision = Assert.Single(review.Sources).Decision with
        {
            Mode = NativeGuidedImportMode.Copy, Choice = ImportChoiceKind.KeepTags, Collision = collision
        };
        review = MediaSuccess(await handler.HandleAsync(new ReviseNativeImport(review.Id, review.Revision, [decision]), new(request, Guid.NewGuid()), token));
        return Assert.Single(MediaSuccess(await handler.HandleAsync(new ApplyNativeImport(Assert.IsType<NativeImportApproval>(review.Approval)),
            new(request, Guid.NewGuid()), token)).Sources);
    }

    private static Task<Oracle.Observation> ObserveDirectOriginRangesAsync(MediaEndpoints endpoints, DirectNativeMediaSource sender,
        DirectNativeImportMediaOffer offer, NativeApprovedReplicaMedia independent, Func<CancellationToken, Task>? afterFirst, CancellationToken token,
        bool expectDamagedSource = false) => WithPairAsync(endpoints.SenderCertificate, endpoints.ReceiverCertificate,
        Key(endpoints.ReceiverCertificate), Key(endpoints.SenderCertificate), async (server, client, wire) =>
        {
            var offering = DirectPeerPairingSession.OpenAsync(server, endpoints.SenderJournal, endpoints.Sender, endpoints.Receiver, wire);
            var receiving = DirectPeerPairingSession.OpenAsync(client, endpoints.ReceiverJournal, endpoints.Receiver, endpoints.Sender, wire);
            await Task.WhenAll(offering, receiving);
            var sending = SendAsync(await offering);
            try
            {
                var agreement = offer.Request.Scope.Baseline.AgreementId;
                var correlation = Guid.NewGuid();
                var file = offer.FileRequest;
                await client.WriteAsync(new(DirectPeerControlKind.NativeMediaFileOpen, agreement, correlation, DirectNativeMediaWire.WriteFileOpen(file)), wire);
                if (await client.ReadAsync(wire) is not { } raw)
                    return new Oracle.Observation(null, [], []);
                Assert.Equal((DirectPeerControlKind.NativeMediaFileReady, agreement, correlation), (raw.Kind, raw.ScopeId, raw.CorrelationId));
                var ready = DirectNativeMediaWire.ReadFileReady(raw.Payload, offer.Request.Scope);
                Assert.Equal(file.Key, ready.File);
                var offered = Assert.Single(independent.Manifest.Files);
                Assert.Equal((offered.Length, offered.Sha256), (ready.Length, ready.Sha256));
                var first = await ReadAsync(0, Oracle.Boundary);
                if (afterFirst is not null) await afterFirst(wire);
                var rest = await ReadAsync(Oracle.Boundary, checked((int)ready.Length - Oracle.Boundary));
                return new Oracle.Observation(independent, first, rest);

                async Task<byte[]> ReadAsync(long offset, int count)
                {
                    var read = new DirectNativeMediaRead(file.Key, ready.Sha256, offset, count);
                    var requestId = Guid.NewGuid();
                    await client.WriteAsync(new(DirectPeerControlKind.NativeMediaRead, agreement, requestId, DirectNativeMediaWire.WriteRead(read)), wire);
                    if (await client.ReadAsync(wire) is not { } frame) return [];
                    Assert.Equal((DirectPeerControlKind.NativeMediaRange, agreement, requestId), (frame.Kind, frame.ScopeId, frame.CorrelationId));
                    return DirectNativeMediaWire.ReadRange(frame.Payload, read).Bytes.ToArray();
                }
            }
            finally
            {
                await client.DisposeAsync();
                await sending;
            }

            async Task SendAsync(DirectPeerPairingSession session)
            {
                try
                {
                    var open = Assert.IsType<DirectPeerControlFrame>(await server.ReadAsync(wire));
                    await session.ServeNativeMediaFileAsync(open, sender, wire);
                }
                catch (InvalidDataException exception) when (expectDamagedSource)
                {
                    Assert.Equal("The approved source audio content changed.", exception.Message);
                }
                finally { await server.DisposeAsync(); }
            }
        }, token);

    private sealed class DirectImportOwner(NativeManagementCatalogOwner owner) : INativeManagementOwnerResolver
    {
        public Task<Outcome<NativeManagementCatalogOwner>> ResolveAsync(RequestContext context, bool writable, CancellationToken token) =>
            Task.FromResult<Outcome<NativeManagementCatalogOwner>>(context.OriginInstanceId == owner.OriginInstanceId
                ? new Outcome<NativeManagementCatalogOwner>.Success(owner) : new Outcome<NativeManagementCatalogOwner>.Invalid([new("foreign-test-owner")]));
    }

    private sealed class DirectEmbeddedOnly : IMetadataLookup
    {
        public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token) =>
            Task.FromResult<Outcome<MetadataLookupResult>>(new Outcome<MetadataLookupResult>.Success(new(query.Subject,
                new("embedded", "Embedded", MetadataCapability.Album), MetadataCapability.Album,
                MetadataLookupStatus.NoMatch, [], [])));
    }
}
