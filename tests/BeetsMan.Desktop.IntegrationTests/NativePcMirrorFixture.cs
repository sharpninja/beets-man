using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Xml.Linq;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds authenticated desktop media calls to the production host and a pair of isolated native Syncthing peers.</summary>
/// <remarks>2026-11-27: Verify STB10 mirror controls with real native folder state for TEST-FILESYNC-001 and FR-FILESYNC-001#ac-mirror.</remarks>
internal sealed class NativePcMirrorFixture : IAsyncDisposable
{
    internal const string ConfigVariable = "BEETSMAN_TEST_NATIVE_PC_MIRROR";
    internal const string PeerName = "Studio PC (fixture)";
    internal const string SeedFile = "01 Seed.m4a";
    internal const string PendingFile = "02 Pending.m4a";
    private const string Folder = "beets-man-native-pc-mirror";
    private const string FolderRoute = "rest/config/folders/" + Folder;
    private const string StatusRoute = "rest/db/status?folder=" + Folder;
    private readonly WebApplication host;
    private readonly HttpClient desktop;
    private readonly X509Certificate2 certificate;
    private readonly Peer sender;
    private readonly Peer receiver;

    private NativePcMirrorFixture(WebApplication host, HttpClient desktop, X509Certificate2 certificate, Peer sender, Peer receiver,
        HttpDevicePlaylistExportHost adapter, string root, Guid peerId)
    {
        this.host = host;
        this.desktop = desktop;
        this.certificate = certificate;
        this.sender = sender;
        this.receiver = receiver;
        Adapter = adapter;
        Root = root;
        PeerId = peerId;
    }

    internal HttpDevicePlaylistExportHost Adapter { get; }
    internal string Root { get; }
    internal Guid PeerId { get; }

    /// <summary>Validates both fixture configurations and starts the registered, certificate-pinned host.</summary>
    internal static async Task<NativePcMirrorFixture> StartAsync(string path, Guid origin, CancellationToken token)
    {
        var root = Path.GetFullPath(path);
        if (!Path.GetFileName(root).StartsWith("native-mirror-screen-", StringComparison.Ordinal) || !Directory.Exists(root) ||
            File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("An isolated mirror test directory is required.");
        var sender = new Peer(root, "send-config", "source", "sendonly");
        Peer? receiver = null;
        X509Certificate2? certificate = null;
        HttpClient? desktop = null;
        WebApplication? host = null;
        try
        {
            receiver = new(root, "receive-config", "receiver", "receiveonly");
            if (sender.Id == receiver.Id || sender.Base == receiver.Base || !sender.Contains(receiver.Id) || !receiver.Contains(sender.Id))
                throw new InvalidDataException("The fixture must share the same dedicated folder between two distinct peers.");
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
            ready.CancelAfter(TimeSpan.FromSeconds(15));
            await sender.VerifyIdentityAsync(ready.Token);
            await receiver.VerifyIdentityAsync(ready.Token);

            var library = Guid.NewGuid();
            var peer = Guid.NewGuid();
            var store = Path.Combine(root, "host.db");
            using (LiteDbHostPlaylistStore.Open(store, true)) { }
            using (var db = new LiteDatabase(store))
            {
                var registrations = db.GetCollection<BsonDocument>("registered_instances");
                registrations.Insert(new BsonDocument { ["_id"] = origin, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active" });
                registrations.Insert(new BsonDocument { ["_id"] = peer, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active",
                    ["Name"] = PeerName, ["SyncthingDeviceId"] = receiver.Id });
            }
            using var rsa = RSA.Create(2048);
            var now = DateTimeOffset.UtcNow;
            certificate = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
            var pin = certificate.Thumbprint;
            desktop = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, remote, _, _) => remote?.Thumbprint == pin });
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var options = new LibraryHostOptions(library, store, sender.Music, Path.Combine(root, "stage"), Path.Combine(root, "work"), [],
                PcMirrors: [new(peer, Folder, receiver.Base, receiver.Music, sender.Base, sender.Id)]);
            var credentials = new Credentials(library, origin, peer, sender, receiver);
            host = LibraryHostStartup.Build(builder, options, credentials, credentials, credentials);
            await host.StartAsync(token);
            var adapter = new HttpDevicePlaylistExportHost(desktop, new Uri(host.Urls.Single()), library, credentials);
            return new(host, desktop, certificate, sender, receiver, adapter, root, peer);
        }
        catch
        {
            if (host is not null)
                await host.DisposeAsync();
            desktop?.Dispose();
            certificate?.Dispose();
            receiver?.Dispose();
            sender.Dispose();
            throw;
        }
    }

    /// <summary>Indexes one fixture audio file while the approved receiver is paused.</summary>
    internal async Task IndexPendingFileAsync(CancellationToken token)
    {
        if (!await IsPausedAsync(token))
            throw new InvalidOperationException("Only stage the proof file after the receiver has acknowledged the pause.");
        File.Copy(Path.Combine(Root, PendingFile), Path.Combine(sender.Music, PendingFile));
        using var scan = await sender.Api.PostAsync("rest/db/scan?folder=" + Folder, null, token);
        scan.EnsureSuccessStatusCode();
        var status = await sender.ReadAsync(StatusRoute, token);
        if (status.GetProperty("localFiles").GetInt64() != 2 || status.GetProperty("state").GetString() != "idle")
            throw new InvalidOperationException("The native sender has not indexed both fixture audio files.");
    }

    /// <summary>Reads the current paused flag from the exact approved receiver folder.</summary>
    internal async Task<bool> IsPausedAsync(CancellationToken token)
    {
        var folder = await receiver.ReadAsync(FolderRoute, token);
        if (folder.GetProperty("type").GetString() != "receiveonly" || folder.GetProperty("path").GetString() != receiver.Music ||
            !folder.GetProperty("devices").EnumerateArray().Select(item => item.GetProperty("deviceID").GetString())
                .ToHashSet(StringComparer.Ordinal).SetEquals([sender.Id, receiver.Id]))
            throw new InvalidOperationException("The native receiver configuration differs from the approved fixture.");
        return folder.GetProperty("paused").GetBoolean();
    }

    internal bool ReceiverHas(string file) => File.Exists(Path.Combine(receiver.Music, file));

    /// <summary>Verifies that both source and received bytes match the independently staged media fixture.</summary>
    internal async Task<string> VerifyDigestAsync(string file, string expected, CancellationToken token)
    {
        var hash = await GetHashAsync(expected, token);
        if (await GetHashAsync(Path.Combine(sender.Music, file), token) != hash ||
            await GetHashAsync(Path.Combine(receiver.Music, file), token) != hash)
            throw new InvalidDataException("The mirrored audio bytes differ from the fixture.");
        return hash;

        static async Task<string> GetHashAsync(string path, CancellationToken token)
        {
            await using var stream = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        }
    }

    /// <summary>Reads native folder state events so the test can distinguish a fresh receiver scan from prior activity.</summary>
    internal async Task<(long Cursor, long? Scan)> ReadReceiverScanAsync(long after, CancellationToken token)
    {
        var events = await receiver.ReadAsync($"rest/events?events=StateChanged&since={after}&timeout=1", token);
        long? scan = null;
        var cursor = after;
        foreach (var entry in events.EnumerateArray())
        {
            var id = entry.GetProperty("id").GetInt64();
            if (id <= after)
                continue;
            cursor = Math.Max(cursor, id);
            var data = entry.GetProperty("data");
            if (data.GetProperty("folder").GetString() == Folder && data.GetProperty("to").GetString() == "scanning")
                scan = id;
        }
        return (cursor, scan);
    }

    /// <summary>Releases the test HTTPS host and its authenticated clients.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await host.StopAsync(timeout.Token);
        }
        finally
        {
            await host.DisposeAsync();
            desktop.Dispose();
            certificate.Dispose();
            sender.Dispose();
            receiver.Dispose();
        }
    }

    private sealed class Peer : IDisposable
    {
        private readonly HashSet<string?> devices;

        public Peer(string root, string configPath, string musicPath, string mode)
        {
            var config = XDocument.Load(Path.Combine(root, configPath, "config.xml")).Root!;
            var folder = config.Elements("folder").Single();
            var address = (string?)config.Element("gui")?.Element("address");
            var key = (string?)config.Element("gui")?.Element("apikey");
            Music = Path.Combine(root, musicPath);
            devices = folder.Elements("device").Select(item => (string?)item.Attribute("id")).ToHashSet(StringComparer.Ordinal);
            if (!Uri.TryCreate($"http://{address}/", UriKind.Absolute, out var endpoint) || endpoint.Host != "127.0.0.1" ||
                endpoint.UserInfo.Length != 0 || endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
                string.IsNullOrWhiteSpace(key) || (string?)folder.Attribute("id") != Folder || (string?)folder.Attribute("path") != Music ||
                (string?)folder.Attribute("type") != mode || devices.Count != 2 || config.Elements("device").Count() != 2 ||
                File.GetAttributes(Music).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("The mirror fixture needs a dedicated loopback peer and share.");
            Id = (string?)config.Elements("device").Single(item => (string?)item.Attribute("name") !=
                (mode == "sendonly" ? "receive-config" : "send-config")).Attribute("id") ?? throw new InvalidDataException("No local peer ID.");
            Base = endpoint;
            Credential = key;
            Api = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = Base, Timeout = TimeSpan.FromSeconds(4) };
            Api.DefaultRequestHeaders.Add("X-API-Key", key);
        }

        public string Id { get; }
        public Uri Base { get; }
        public string Music { get; }
        public string Credential { get; }
        public HttpClient Api { get; }

        public bool Contains(string other) => devices.SetEquals([Id, other]);

        public async Task VerifyIdentityAsync(CancellationToken token)
        {
            while (true)
            {
                try
                {
                    var status = await ReadAsync("rest/system/status", token);
                    if (status.GetProperty("myID").GetString() != Id)
                        throw new InvalidDataException("The connected Syncthing process is not the configured fixture.");
                    return;
                }
                catch (HttpRequestException) { await Task.Delay(150, token); }
            }
        }

        public async Task<JsonElement> ReadAsync(string route, CancellationToken token) => await Api.GetFromJsonAsync<JsonElement>(route, token);
        public void Dispose() => Api.Dispose();
    }

    private sealed class Credentials(Guid library, Guid origin, Guid peer, Peer source, Peer destination) : IHostAccessTokenVerifier,
        IRegisteredHostTokenProvider, IHostSenderTokenProvider, IRegisteredSyncthingTokenProvider
    {
        private readonly string desktopToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken token) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(bearerToken == desktopToken ? new(library, origin) : null);

        ValueTask<string?> IRegisteredHostTokenProvider.GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && instanceId == origin ? desktopToken : null);

        ValueTask<string?> IHostSenderTokenProvider.GetTokenAsync(Guid libraryId, string senderId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && senderId == source.Id ? source.Credential : null);

        ValueTask<string?> IRegisteredSyncthingTokenProvider.GetTokenAsync(Guid libraryId, Guid peerId, CancellationToken token) =>
            ValueTask.FromResult(libraryId == library && peerId == peer ? destination.Credential : null);
    }
}
