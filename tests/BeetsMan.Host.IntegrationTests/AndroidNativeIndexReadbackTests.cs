using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Application;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Checks the actual host inventory, sender proof and receiver version checks on one scoped Android share.</summary>
/// <remarks>2026-11-27: Bind native index readback to TEST-FILESYNC-002 and FR-FILESYNC-001#ac-playlist-drop and ac-safety.</remarks>
public sealed class AndroidNativeIndexReadbackTests
{
    private const string Folder = "beets-man-native-android";
    private const string ReceiverRoot = "/storage/emulated/0/Music/Beets";
    private const string Missing = "playlists/Unpublished native control.m3u8";

    /// <summary>Confirms missing paths and rejects the wrong receiver scope or file version with the same checks in both lanes.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReceiverRequiresTheApprovedFolderAndExactIndexedVersion()
    {
        var token = TestContext.Current.CancellationToken;
        var config = Environment.GetEnvironmentVariable("BEETSMAN_TEST_NATIVE_ANDROID_SENDER");
        var scratch = config is null ? Directory.CreateTempSubdirectory("beets-man-native-index-") : null;
        var fixture = config is null ? IndexFixture.Mock(scratch!.FullName) : IndexFixture.ReadNative(config);
        try
        {
            using var client = new HttpClient(fixture.Handler) { Timeout = TimeSpan.FromSeconds(7) };
            var inventory = new SyncthingReceiverInventory(client);
            var scanner = new SyncthingHostExportScanner(client, fixture);
            var verifier = new SyncthingDeviceExportReceiverVerifier(client, scanner, fixture, fixture);
            var target = fixture.Target;
            var share = new SyncthingReceiver(target.ReceiverEndpoint, target.SyncthingDeviceId, Folder, ReceiverRoot, fixture.Sender.DeviceId);
            var ready = Value(await inventory.ReadShareStatusAsync(share, fixture.ReceiverKey, token));
            Assert.Equal(AndroidShareCondition.Ready, ready);
            var observed = Value(await inventory.ReadAsync(share, [fixture.File, Missing, fixture.File], fixture.ReceiverKey, token));
            Assert.Equal(2, observed.Count);
            Assert.True(observed[fixture.File]);
            Assert.False(observed[Missing]);
            var wrongRoot = await inventory.ReadAsync(share with { ApprovedRoot = ReceiverRoot + "/other" }, [fixture.File], fixture.ReceiverKey, token);
            Assert.Equal("export-receiver-folder-scope-mismatch", Assert.IsType<HostOutcome<ImmutableDictionary<string, bool>>.Rejected>(wrongRoot).Code);

            using var original = File.OpenRead(Path.Combine(fixture.Sender.ExportRoot, fixture.File));
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(original, token));
            var captured = Value(await scanner.ScanAsync(target, token));
            Assert.True(captured);
            var item = Assert.Single(Value(await verifier.CaptureSenderAsync(target, [new(fixture.File, digest)], token)));
            Assert.Equal(original.Length, item.Bytes);
            Assert.False(string.IsNullOrWhiteSpace(item.Version));
            var verified = Value(await verifier.ObserveReceiverAsync(target, [item], token));
            Assert.Equal((true, 1, 1, original.Length, original.Length),
                (verified.Completed, verified.FilesVerified, verified.TotalFiles, verified.BytesVerified, verified.TotalBytes));
            var stale = Value(await verifier.ObserveReceiverAsync(target, [item with { Version = "different-from-sender:1" }], token));
            Assert.Equal((false, 0, 1, 0L, original.Length), (stale.Completed, stale.FilesVerified, stale.TotalFiles, stale.BytesVerified, stale.TotalBytes));
        }
        finally
        {
            scratch?.Delete(recursive: true);
        }
    }

    private static T Value<T>(HostOutcome<T> result)
    {
        Assert.True(result is HostOutcome<T>.Success, result.ToString());
        return ((HostOutcome<T>.Success)result).Value;
    }

    private sealed record IndexFixture(RegisteredAndroidExport Target, SyncthingExportSender Sender, string File, string ReceiverKey,
        string SenderKey, HttpMessageHandler Handler) : ISyncthingExportSenderRegistry, IRegisteredSyncthingTokenProvider
    {
        public SyncthingExportSender? Find(RegisteredAndroidExport target) => target == Target ? Sender : null;

        public ValueTask<string?> GetTokenAsync(RegisteredAndroidExport target, CancellationToken token) =>
            ValueTask.FromResult(target == Target ? SenderKey : null);

        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid deviceId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == Target.LibraryId && deviceId == Target.DeviceId ? ReceiverKey : null);

        /// <summary>Provides controlled payload and index responses for the portable acceptance check.</summary>
        internal static IndexFixture Mock(string root)
        {
            const string path = "Fixture Album/01 Fixture.flac";
            var fullPath = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            System.IO.File.WriteAllText(fullPath, "native index fixture", new UTF8Encoding(false));
            var receiver = Registration("receiver", "sender", new("http://127.0.0.1:40101/"));
            var sender = new SyncthingExportSender(new("http://127.0.0.1:40102/"), "sender", root);
            return new(receiver, sender, path, "fixture-receiver", "fixture-sender", new IndexReplies(receiver, sender, path, new FileInfo(fullPath).Length));
        }

        /// <summary>Loads only the disposable endpoints and certificate pin for the explicit native run.</summary>
        internal static IndexFixture ReadNative(string config)
        {
            var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(config)))!;
            var layout = XDocument.Load(config).Root!;
            var devices = layout.Elements("device").ToArray();
            var peer = devices.Single(device => (string?)device.Attribute("name") == "Beets Man Android Test");
            var senderId = (string?)devices.Single(device => device != peer).Attribute("id");
            var receiverId = (string?)peer.Attribute("id");
            var gui = layout.Element("gui");
            var sender = new Uri($"http://{gui?.Element("address")?.Value}/");
            var receiver = new Uri(Environment.GetEnvironmentVariable("BEETSMAN_TEST_NATIVE_RECEIVER_URL") ?? string.Empty);
            var pin = Environment.GetEnvironmentVariable("BEETSMAN_TEST_NATIVE_RECEIVER_TLS");
            var receiverKey = Environment.GetEnvironmentVariable("BEETSMAN_TEST_NATIVE_RECEIVER_CREDENTIAL");
            var senderKey = gui?.Element("apikey")?.Value;
            var proof = $"playlists/Arrival Proof {Path.GetFileName(root)}.m3u8";
            var share = Path.Combine(root, "export");
            if (!Path.GetFileName(root).StartsWith("native-index-", StringComparison.Ordinal) || receiver.Scheme != "https" ||
                !LocalEndpoint(receiver) || !LocalEndpoint(sender) || receiver.Port == sender.Port || pin is not { Length: 64 } ||
                !pin.All(char.IsAsciiHexDigit) || string.IsNullOrWhiteSpace(receiverKey) || string.IsNullOrWhiteSpace(senderKey) ||
                string.IsNullOrWhiteSpace(senderId) || string.IsNullOrWhiteSpace(receiverId) || !System.IO.File.Exists(Path.Combine(share, proof)))
                throw new InvalidDataException("The explicitly owned native index fixture is unavailable.");

            return new(Registration(receiverId, senderId, receiver), new(sender, senderId, share), proof, receiverKey, senderKey,
                new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false,
                    ServerCertificateCustomValidationCallback = (request, certificate, _, _) => request.RequestUri is { } uri &&
                        uri.GetLeftPart(UriPartial.Authority) == receiver.GetLeftPart(UriPartial.Authority) &&
                        certificate?.GetCertHashString(HashAlgorithmName.SHA256) == pin });
        }

        private static bool LocalEndpoint(Uri uri) => uri.Host == "127.0.0.1" && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0;

        private static RegisteredAndroidExport Registration(string receiver, string sender, Uri endpoint) =>
            new(Guid.NewGuid(), Guid.NewGuid(), 1, Folder, receiver, endpoint, false) { ReceiverRoot = ReceiverRoot, ApprovedSenderId = sender };
    }

    private sealed class IndexReplies(RegisteredAndroidExport receiver, SyncthingExportSender sender, string path, long length) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var isReceiver = uri.Port == receiver.ReceiverEndpoint.Port;
            Assert.Equal(isReceiver ? "fixture-receiver" : "fixture-sender", request.Headers.Authorization?.Parameter);
            var status = HttpStatusCode.OK;
            HttpContent? body = uri.AbsolutePath switch
            {
                "/rest/system/status" => JsonContent.Create(new { myID = isReceiver ? receiver.SyncthingDeviceId : sender.DeviceId }),
                "/rest/config/folders/" + Folder => JsonContent.Create(new { id = Folder,
                    type = isReceiver ? "receiveonly" : "sendonly", path = isReceiver ? ReceiverRoot : sender.ExportRoot, paused = false,
                    devices = new[] { new { deviceID = receiver.SyncthingDeviceId }, new { deviceID = sender.DeviceId } } }),
                "/rest/db/status" => JsonContent.Create(new { state = "idle", sequence = 3, stateChanged = "2026-11-27T00:00:00Z", ignorePatterns = false }),
                "/rest/db/file" when Uri.UnescapeDataString(uri.Query).EndsWith("file=" + path, StringComparison.Ordinal) => JsonContent.Create(new
                { local = new { name = path, size = length, type = "FILE_INFO_TYPE_FILE", version = new[] { "sender:2" },
                    deleted = false, invalid = false, ignored = false, mustRescan = false } }),
                "/rest/db/file" when Uri.UnescapeDataString(uri.Query).EndsWith("file=" + Missing, StringComparison.Ordinal) => null,
                "/rest/db/scan" when !isReceiver && request.Method == HttpMethod.Post => new StringContent(string.Empty),
                _ => throw new InvalidOperationException("The fixture received an unexpected scoped index request.")
            };
            if (body is null)
            {
                status = HttpStatusCode.NotFound;
                body = new StringContent("No such object in the index");
            }
            return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = body });
        }
    }
}
