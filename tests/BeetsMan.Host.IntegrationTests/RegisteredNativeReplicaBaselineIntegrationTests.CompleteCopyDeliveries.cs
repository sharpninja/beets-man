using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using Xunit;
using static BeetsMan.Testing.CompleteReplicaDeliveryAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    private static async Task<string[]> ObserveCompleteRegisteredDeliveriesAsync(X509Certificate2 certificate, Uri endpoint,
        LiteDbDesktopPlaylistStore leftStore, CompleteRegisteredOwner leftOwner, LiteDbDesktopPlaylistStore rightStore,
        CompleteRegisteredOwner rightOwner, Guid play, Guid playlist, CancellationToken token)
    {
        var leftEdit = Assert.IsType<RegisteredNativeAuthorEdit>(DesktopAccepted(await leftStore.ReadRegisteredNativeEditOutboundAsync(leftOwner.Authority, token)));
        var rightEdit = Assert.IsType<RegisteredNativeAuthorEdit>(DesktopAccepted(await rightStore.ReadRegisteredNativeEditOutboundAsync(rightOwner.Authority, token)));
        var favorite = Assert.IsType<RegisteredNativeListenerDelivery>(DesktopAccepted(await leftStore.ReadRegisteredNativeListenerOutboundAsync(leftOwner.Authority, token)));
        var history = Assert.IsType<RegisteredNativeListenerDelivery>(DesktopAccepted(await rightStore.ReadRegisteredNativeListenerOutboundAsync(rightOwner.Authority, token)));
        var saved = Assert.IsType<RegisteredNativePlaylistDelivery>(DesktopAccepted(await rightStore.ReadRegisteredNativePlaylistOutboundAsync(rightOwner.Authority, token)));
        Assert.Equal((StableItem, true), (Assert.IsType<LibraryRecordIntent.Favorite>(favorite.Intent).TrackId,
            Assert.IsType<LibraryRecordIntent.Favorite>(favorite.Intent).IsFavorite));
        Assert.Equal((SingletonTrack, play), (Assert.IsType<LibraryRecordIntent.Play>(history.Intent).TrackId,
            Assert.IsType<LibraryRecordIntent.Play>(history.Intent).PlayId));
        Assert.Equal(playlist, Assert.Single(saved.Changes).Accepted.PlaylistId);
        var authorLeft = new Effect[] { new(leftEdit.Approval.Intent.Key.OperationId, StableItem), new(favorite.Operation.OperationId, StableItem) };
        var authorRight = new Effect[] { new(rightEdit.Approval.Intent.Key.OperationId, SingletonTrack),
            new(history.Operation.OperationId, SingletonTrack), new(saved.Operation.OperationId, playlist) };

        using var leftWire = new CompleteRegisteredFeedObserver(certificate, leftStore, leftOwner, dropFirstMetadataReceipt: true);
        using var rightWire = new CompleteRegisteredFeedObserver(certificate, rightStore, rightOwner, dropFirstMetadataReceipt: false);
        using var leftClient = new HttpClient(leftWire, disposeHandler: false);
        using var rightClient = new HttpClient(rightWire, disposeHandler: false);
        var leftTransport = new HttpRegisteredNativeEditsHost(leftClient, endpoint, Library, Desktop, new MetadataToken(Desktop));
        var rightTransport = new HttpRegisteredNativeEditsHost(rightClient, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
        Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.DependencyFailure>(await CatchUpRegisteredAsync(leftStore, leftOwner.Worker, leftTransport, Desktop, token));
        Assert.Equal(leftOwner.Authority.Position, DesktopAccepted(await leftStore.ReadReplicaAsync(Library, Desktop, token)).Cursor);
        var exactPending = DesktopAccepted(await leftStore.ReadRegisteredNativeEditOutboundAsync(leftOwner.Authority, token));
        Assert.Equal(leftEdit.Approval.ApprovedIntentDigest, Assert.IsType<RegisteredNativeAuthorEdit>(exactPending).Approval.ApprovedIntentDigest);
        Assert.Empty(leftWire.Feed);

        await CatchUpCompleteCopyAsync(leftStore, leftOwner.Worker, leftTransport, Desktop, token);
        await CatchUpCompleteCopyAsync(rightStore, rightOwner.Worker, rightTransport, OtherDesktop, token);
        await CatchUpCompleteCopyAsync(leftStore, leftOwner.Worker, leftTransport, Desktop, token);
        var leftBeforeRetry = leftWire.Feed.ToArray();
        var rightBeforeRetry = rightWire.Feed.ToArray();
        await CatchUpCompleteCopyAsync(leftStore, leftOwner.Worker, leftTransport, Desktop, token);
        await CatchUpCompleteCopyAsync(rightStore, rightOwner.Worker, rightTransport, OtherDesktop, token);

        Assert.Collection(leftWire.MetadataReceipts, first => Assert.Equal(authorLeft[0].Operation, first.OperationId),
            repeat => Assert.Equal(leftWire.MetadataReceipts[0], repeat));
        VerifyRecipient(leftOwner.Authority, leftBeforeRetry, leftWire.Feed.ToArray(), leftWire.AcknowledgedThrough);
        VerifyRecipient(rightOwner.Authority, rightBeforeRetry, rightWire.Feed.ToArray(), rightWire.AcknowledgedThrough);
        // The shared copy assertions use a fixed list of effects. Derive that membership from the verified feed receipts.
        return [Name(authorLeft[0], "desktop-title"), Name(authorLeft[1], "desktop-favorite"),
            Name(authorRight[0], "receiver-title"), Name(authorRight[2], "host-playlist-order"), Name(authorRight[1], "host-history")];

        string Name(Effect expected, string name)
        {
            Assert.Single(leftBeforeRetry, receipt => receipt.Effect == expected);
            return name;
        }

        void VerifyRecipient(RegisteredNativeEditAuthority owner, Receipt[] observed, Receipt[] replayed, long through)
        {
            var initial = owner.Position;
            Assert.Equal(initial + 5, through);
            Assert.Equal(5, observed.Length);
            Assert.Equal(5, replayed.Length);
            var label = "registered-host-feed";
            var enrollment = owner.Access.Enrollment;
            var scope = new Scope(Library, enrollment.AgreementId, owner.Access.SnapshotId, Desktop, owner.Recipient, label);
            Verify(new(initial, observed[1].Position, observed[..2], replayed[..2]), scope, initial, authorLeft);
            Verify(new(observed[1].Position, through, observed[2..], replayed[2..]), scope with { Author = OtherDesktop }, initial + 2, authorRight);
        }
    }

    private sealed class CompleteRegisteredFeedObserver(X509Certificate2 certificate, LiteDbDesktopPlaylistStore store,
        CompleteRegisteredOwner owner, bool dropFirstMetadataReceipt) : DelegatingHandler(LoopbackHttpsFixture.CreateClientHandler(certificate))
    {
        private RegisteredNativeEditPage? pending;
        internal List<Receipt> Feed { get; } = [];
        internal List<RegisteredNativeEditReceipt> MetadataReceipts { get; } = [];
        internal long AcknowledgedThrough { get; private set; } = owner.Authority.Position;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var json = RegisteredNativeEditJson.Default;
            var isFeed = path.EndsWith("/native-replica-edits/next", StringComparison.Ordinal);
            if (isFeed)
            {
                var query = Assert.IsType<ReadRegisteredNativeEdit>(await request.Content!.ReadFromJsonAsync(json.ReadRegisteredNativeEdit, token));
                Assert.Equal(owner.Authority.Access, query.Access);
                Assert.Equal(DesktopAccepted(await store.ReadReplicaAsync(Library, owner.Authority.Recipient, token)).Cursor, query.AfterPosition);
                if (pending is { } page)
                {
                    Assert.Equal(page.ThroughPosition, query.AfterPosition);
                    Feed.Add(await ReadOwningEffectAsync(page, token));
                    pending = null;
                }
                AcknowledgedThrough = query.AfterPosition;
            }

            var response = await base.SendAsync(request, token);
            if (response.IsSuccessStatusCode && isFeed)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(token);
                var page = Assert.IsType<RegisteredNativeEditPage>(JsonSerializer.Deserialize(bytes, json.RegisteredNativeEditPage));
                if (page.ThroughPosition > page.AfterPosition)
                    pending = page;
            }
            if (response.IsSuccessStatusCode && path.EndsWith("/native-replica-edits/submit", StringComparison.Ordinal))
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(token);
                MetadataReceipts.Add(Assert.IsType<RegisteredNativeEditReceipt>(JsonSerializer.Deserialize(bytes, json.RegisteredNativeEditReceipt)));
                if (dropFirstMetadataReceipt && MetadataReceipts.Count == 1)
                {
                    response.Dispose();
                    throw new HttpRequestException("The test dropped the first accepted Host acknowledgement.");
                }
            }
            return response;
        }

        private async Task<Receipt> ReadOwningEffectAsync(RegisteredNativeEditPage page, CancellationToken token)
        {
            Guid author;
            Effect effect;
            if (page.Native is { } native)
            {
                var intent = native.Author.Approval.Intent;
                author = native.Receipt.OriginInstanceId;
                effect = new(native.Receipt.OperationId, intent.StableEntityId);
                var record = Assert.IsType<NativeEntityRecord>(native.Author.Readback.Record);
                var actual = await owner.Worker.InspectAsync(Locations(owner.Authority), token);
                Assert.Equal(record.Title, Assert.Single(actual.Items, item => item.RelativeAudioPath == record.RelativeAudioPath).Title);
            }
            else if (page.Listener is { } listener)
            {
                author = listener.Delivery.Operation.OriginInstanceId;
                effect = new(listener.Delivery.Operation.OperationId, RegisteredNativeListenerJson.Track(listener.Delivery));
                if (listener.Delivery.Intent is LibraryRecordIntent.Favorite favorite)
                {
                    var actual = DesktopAccepted(await owner.Routes.QueryAsync(new GetFavorite(favorite.TrackId), owner.Request, token));
                    Assert.Equal(favorite.IsFavorite, actual.IsFavorite);
                }
                else
                {
                    var play = Assert.IsType<LibraryRecordIntent.Play>(listener.Delivery.Intent);
                    var actual = DesktopAccepted(await owner.Routes.QueryAsync(new GetListeningHistory(10), owner.Request, token));
                    Assert.Equal(play.TrackId, Assert.Single(actual, item => item.PlayId == play.PlayId).TrackId);
                }
            }
            else
            {
                var group = Assert.IsType<RegisteredNativePlaylistPublication>(page.Playlist);
                var edition = Assert.Single(group.Delivery.Changes).Accepted;
                author = group.Delivery.Operation.OriginInstanceId;
                effect = new(group.Delivery.Operation.OperationId, edition.PlaylistId);
                var actual = DesktopAccepted(await owner.Playlists.ReadAsync(edition.PlaylistId, token));
                Assert.Equal(edition.Revision, actual.Version.Revision);
                Assert.Equal(edition.Entries.Select(row => (row.EntryId, row.TrackId, row.AlbumContextId)),
                    actual.Entries.Select(row => (row.EntryId, row.TrackId, row.AlbumContextId)));
            }
            return new(new(page.LibraryId, page.AgreementId, page.SnapshotId, author, page.RecipientInstanceId, "registered-host-feed"),
                page.ThroughPosition, effect, OwnerVerifiedBeforeAcknowledgment: true);
        }
    }
}
