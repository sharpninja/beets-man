using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Observes an Android invitation and its acceptance without modifying the receiving folder.</summary>
/// <remarks>2026-11-27: Verify separate receiver consent for STB10 SCR51 and TEST-FILESYNC-001 under FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
internal sealed class NativeAndroidConsent
{
    internal const string ConfigVariable = "BEETSMAN_TEST_NATIVE_ANDROID_CONSENT";
    internal const string Probe = "Consent proof.flac";
    private readonly NativeAndroidReceiverConnection receiver = new();
    private HttpClient? sender;
    private string senderId = string.Empty;

    internal NativeAndroidConsent(string configPath)
    {
        Root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(configPath)))!;
        Folder = Path.GetFileName(Root);
        if (!Regex.IsMatch(Folder, "^native-consent-[0-9]{8}T[0-9]{6}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) ||
            !File.Exists(Path.Combine(Share, Probe)))
            throw new InvalidDataException("The dedicated consent fixture and its probe are required.");
        ReceiverRoot = "/storage/emulated/0/Music/Beets-Consent-" + Folder[^15..];
    }

    internal NativeAndroidReceiverConnection Receiver => receiver;
    internal string Root { get; }
    internal string Folder { get; }
    internal string Share => Path.Combine(Root, "offered");
    internal string ReceiverRoot { get; }
    internal string DeviceId { get; private set; } = string.Empty;
    private string FolderRoute => "rest/config/folders/" + Folder;

    /// <summary>Checks receiver identity and proves that neither endpoint has configured the case folder.</summary>
    internal async Task VerifyBeforeOfferAsync(HttpClient source, string sourceId, string device, CancellationToken token)
    {
        sender = source;
        senderId = sourceId;
        DeviceId = device;
        using var client = receiver.CreateClient();
        var identity = await client.GetFromJsonAsync<JsonElement>("rest/system/status", token);
        Assert.Equal(device, identity.GetProperty("myID").GetString());
        await VerifyUnconfiguredAsync(token);
    }

    /// <summary>Confirms that lookup or Cancel has no native side effect.</summary>
    internal async Task VerifyUnconfiguredAsync(CancellationToken token)
    {
        using var client = receiver.CreateClient();
        using var source = await sender!.GetAsync(FolderRoute, token);
        using var destination = await client.GetAsync(FolderRoute, token);
        Assert.Equal(HttpStatusCode.NotFound, source.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, destination.StatusCode);
    }

    /// <summary>Waits for a real native invitation from the exact sender and proves the folder is still absent.</summary>
    internal async Task VerifyPendingAsync(CancellationToken token)
    {
        using var client = receiver.CreateClient();
        var offered = await sender!.GetFromJsonAsync<JsonElement>(FolderRoute, token);
        Assert.Equal("sendonly", offered.GetProperty("type").GetString());
        Assert.Equal(Share, offered.GetProperty("path").GetString()?.TrimEnd('/'));
        AssertMembers(offered);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            while (true)
            {
                using var absent = await client.GetAsync(FolderRoute, limit.Token);
                Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
                var pending = await client.GetFromJsonAsync<JsonElement>("rest/cluster/pending/folders?device=" + Uri.EscapeDataString(senderId), limit.Token);
                if (pending.TryGetProperty(Folder, out var invitation) && invitation.GetProperty("offeredBy").TryGetProperty(senderId, out _))
                    return;
                await Task.Delay(250, limit.Token);
            }
        }
        catch (OperationCanceledException error) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("The sender created its share but the Android receiver never exposed the pending invitation.", error);
        }
    }

    /// <summary>Waits for independent receiver approval in Syncthing-Fork and checks the exact approved folder.</summary>
    internal async Task WaitForReceiverApprovalAsync(CancellationToken token)
    {
        using var client = receiver.CreateClient();
        while (true)
        {
            using var response = await client.GetAsync(FolderRoute, token);
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                var folder = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Equal("receiveonly", folder.GetProperty("type").GetString());
                Assert.Equal(ReceiverRoot, folder.GetProperty("path").GetString()?.TrimEnd('/'));
                Assert.False(folder.GetProperty("paused").GetBoolean());
                AssertMembers(folder);
                return;
            }
            await Task.Delay(400, token);
        }
    }

    private void AssertMembers(JsonElement folder)
    {
        var members = folder.GetProperty("devices").EnumerateArray().Select(item => item.GetProperty("deviceID").GetString()).ToArray();
        Assert.Equal(2, members.Length);
        Assert.Contains(senderId, members);
        Assert.Contains(DeviceId, members);
    }
}
