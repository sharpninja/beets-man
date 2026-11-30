using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Xml.Linq;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.IntegrationTests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Composes the production HTTPS host and registered desktop adapter against an owned native Android fixture.</summary>
/// <remarks>2026-11-27: Exercise actual sender reconnect events in the same STB21 controls for TEST-FILESYNC-002 and FR-FILESYNC-001#ac-arrival.</remarks>
/// <remarks>2026-11-27: Support a registered peer with no approved export for the connected STB10 consent route in TEST-FILESYNC-001.</remarks>
internal sealed class NativeAndroidScreenHost : IAsyncDisposable
{
    internal const string ConfigVariable = "BEETSMAN_TEST_NATIVE_ANDROID_CONFIG";
    internal const string ReceiverName = "Android 15 emulator";
    private const string FolderId = "beets-man-native-android";
    private readonly WebApplication host;
    private readonly HttpClient sender;
    private readonly HttpClient desktop;
    private readonly X509Certificate2 certificate;
    private readonly string receiver;
    private bool paused;

    private NativeAndroidScreenHost(WebApplication host, HttpClient sender, HttpClient desktop, X509Certificate2 certificate,
        string receiver, HttpDevicePlaylistExportHost adapter)
    {
        this.host = host;
        this.sender = sender;
        this.desktop = desktop;
        this.certificate = certificate;
        this.receiver = receiver;
        Adapter = adapter;
    }

    /// <summary>Gets the authenticated desktop adapter for the locally composed host.</summary>
    internal HttpDevicePlaylistExportHost Adapter { get; }

    /// <summary>Starts an isolated host with a read-only Android registration and waits for its silent connected baseline.</summary>
    internal static async Task<NativeAndroidScreenHost> StartAsync(string configPath, Guid instance, Guid peer, CancellationToken token,
        NativeAndroidPublication? publication = null, NativeAndroidConsent? consent = null)
    {
        if (publication is not null && consent is not null)
            throw new ArgumentException("Select one native Android fixture per host.");
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(configPath)))!;
        var config = XDocument.Load(configPath).Root ?? throw new InvalidDataException("The native fixture XML is empty.");
        var localPort = (string?)config.Element("gui")?.Element("address");
        var senderKey = (string?)config.Element("gui")?.Element("apikey");
        var receiverId = config.Elements("device").SingleOrDefault(device => (string?)device.Attribute("name") == "Beets Man Android Test")?.Attribute("id")?.Value;
        var folder = config.Elements("folder").SingleOrDefault(entry => (string?)entry.Attribute("id") == FolderId);
        var share = Path.Combine(root, "export");
        var expectedPrefix = consent is not null ? "native-consent-" : publication?.RecoverLayout == true ? "native-recovery-" :
            publication?.ReplaceLayout == true ? "native-layout-" : publication is null ? "native-screen-" : "native-publish-";
        if (!Path.GetFileName(root).StartsWith(expectedPrefix, StringComparison.Ordinal) ||
            !Uri.TryCreate($"http://{localPort}/", UriKind.Absolute, out var endpoint) || endpoint.Host != "127.0.0.1" ||
            endpoint.UserInfo.Length != 0 || endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(senderKey) || string.IsNullOrWhiteSpace(receiverId) || config.Elements("device").Count() != 2 ||
            (consent is null ? folder is null || (string?)folder.Attribute("path") != share || (string?)folder.Attribute("type") != "sendonly" : folder is not null))
            throw new InvalidDataException("The owned loopback Android fixture must match the expected sender scope.");

        var sender = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = endpoint };
        sender.DefaultRequestHeaders.Add("X-API-Key", senderKey);
        var certificate = CreateCertificate();
        var desktop = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, remote, _, _) => remote?.Thumbprint == certificate.Thumbprint });
        WebApplication? app = null;
        try
        {
            using var nativeStatus = await sender.GetFromJsonAsync<JsonDocument>("rest/system/status", token);
            var senderId = nativeStatus?.RootElement.GetProperty("myID").GetString() ?? throw new InvalidDataException("Native sender ID was unavailable.");
            if (senderId == receiverId || (folder is null ? config.Elements("folder").Any(entry => entry.Elements("device").Any(
                    device => (string?)device.Attribute("id") == receiverId)) : !folder.Elements("device").Select(device => (string?)device.Attribute("id"))
                    .ToHashSet(StringComparer.Ordinal).SetEquals([senderId, receiverId])))
                throw new InvalidDataException("The running sender does not own the fixture share.");
            publication?.SetNativePeers(senderId, receiverId);
            if (consent is not null)
                await consent.VerifyBeforeOfferAsync(sender, senderId, receiverId, token);

            var library = Guid.NewGuid();
            var caseRoot = Directory.CreateDirectory(Path.Combine(root, library.ToString("N"))).FullName;
            var store = Path.Combine(caseRoot, "host.db");
            var music = Directory.CreateDirectory(Path.Combine(caseRoot, "music")).FullName;
            using (LiteDbHostPlaylistStore.Open(store, true)) { }
            using (var seed = new LiteDatabase(store))
            {
                var registered = seed.GetCollection<BsonDocument>("registered_instances");
                registered.Insert(new BsonDocument
                {
                    ["_id"] = instance, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active"
                });
                if (consent is not null)
                    registered.Insert(new BsonDocument { ["_id"] = peer, ["LibraryId"] = library, ["Role"] = "Android", ["Status"] = "Active",
                        ["Name"] = ReceiverName, ["SyncthingDeviceId"] = receiverId });
                else
                {
                    var receiverEndpoint = publication?.Endpoint ?? new Uri("http://127.0.0.1:1/");
                    TestAndroidRegistration.Seed(seed, new RegisteredAndroidExport(library, peer, 1, FolderId, receiverId, receiverEndpoint, false));
                    var android = registered.FindById(peer);
                    android["Name"] = ReceiverName;
                    if (publication is not null)
                    {
                        android["AndroidExport"].AsDocument["ReceiverRoot"] = NativeAndroidPublication.ReceiverRoot;
                        android["AndroidExport"].AsDocument["ApprovedSenderId"] = senderId;
                        android["AndroidExport"].AsDocument["ReceiverAcceptedAtOffer"] = true;
                    }
                    registered.Update(android);
                }
            }
            if (publication is not null)
                await publication.SeedAsync(library, instance, store, music, token);
            var credentials = new Credentials(library, instance, senderId, senderKey, peer, publication?.Credential ?? consent?.Receiver.Credential);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            publication?.ConfigureReceiver(builder.Services);
            consent?.Receiver.Configure(builder.Services, nameof(SyncthingMediaShareOffer), nameof(SyncthingReceiverInventory));
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var options = new LibraryHostOptions(library, store, music, Path.Combine(caseRoot, "stage"), Path.Combine(caseRoot, "work"),
                [new(peer, consent?.Folder ?? FolderId, new(endpoint, senderId, consent?.Share ?? share), publication?.Endpoint ?? consent?.Receiver.Endpoint,
                    consent?.ReceiverRoot ?? (publication is null ? null : NativeAndroidPublication.ReceiverRoot))],
                AndroidLayoutFiles: publication is { ReplaceLayout: true } ? [await NativeAndroidPublication.WriteAlternateLayoutAsync(caseRoot, token)] : []);
            app = LibraryHostStartup.Build(builder, options, credentials, credentials, credentials);
            await app.StartAsync(token);
            var adapter = new HttpDevicePlaylistExportHost(desktop, new Uri(app.Urls.Single()), library, credentials);
            if (consent is not null)
                return new(app, sender, desktop, certificate, receiverId, adapter);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (!timeout.IsCancellationRequested)
            {
                var result = await adapter.ReadArrivalsAsync(null, null, new(Guid.NewGuid(), instance), timeout.Token);
                if (result is Outcome<AndroidArrivalFrame>.Success { Value: { Baseline: true, Connections: [var connected] } } &&
                    connected.PeerId == peer && connected.Connected && connected.ArrivedAtRevision is null)
                    return new(app, sender, desktop, certificate, receiverId, adapter);
                await Task.Delay(200, timeout.Token);
            }
            throw new TimeoutException("The host did not acknowledge the fixture Android peer.");
        }
        catch
        {
            if (app is not null)
                await app.DisposeAsync();
            desktop.Dispose();
            sender.Dispose();
            certificate.Dispose();
            throw;
        }
    }

    /// <summary>Pauses or resumes only the fixture receiver, producing real native disconnect and reconnect events.</summary>
    internal async Task SetPausedAsync(bool value, CancellationToken token)
    {
        using var result = await sender.PostAsync($"rest/system/{(value ? "pause" : "resume")}?device={Uri.EscapeDataString(receiver)}", null, token);
        result.EnsureSuccessStatusCode();
        paused = value;
    }

    /// <summary>Releases the isolated host and rolls back any still-paused fixture receiver.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (paused)
                await SetPausedAsync(false, timeout.Token);
            await host.StopAsync(timeout.Token);
        }
        finally
        {
            await host.DisposeAsync();
            desktop.Dispose();
            sender.Dispose();
            certificate.Dispose();
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
    }

    private sealed class Credentials(Guid library, Guid instance, string senderId, string senderKey, Guid peer, string? receiverKey) : IHostAccessTokenVerifier,
        IRegisteredHostTokenProvider, IHostSenderTokenProvider, IRegisteredSyncthingTokenProvider
    {
        private readonly string desktopToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(bearerToken == desktopToken ? new(library, instance) : null);

        ValueTask<string?> IRegisteredHostTokenProvider.GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(libraryId == library && instanceId == instance ? desktopToken : null);

        ValueTask<string?> IHostSenderTokenProvider.GetTokenAsync(Guid libraryId, string senderDeviceId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && senderDeviceId == senderId ? senderKey : null);

        ValueTask<string?> IRegisteredSyncthingTokenProvider.GetTokenAsync(Guid libraryId, Guid deviceId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && deviceId == peer ? receiverKey : null);
    }
}
