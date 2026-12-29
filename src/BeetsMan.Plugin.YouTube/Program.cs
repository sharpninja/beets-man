using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using BeetsMan.Plugin.Protocol.V1;

namespace BeetsMan.Plugin.YouTube;

/// <summary>Provides candidate metadata through the approved local plugin protocol.</summary>
/// <remarks>2026-12-29: Use supported embeddable YouTube search for FR-MUSICVIDEO-001#ac-video-choice and TR-MUSICVIDEO-ARCH-001#ac-contract.</remarks>
internal static class Program
{
    private const string Plugin = "beetsman.youtube";
    private const string Version = "1.0.0";
    private const string Contribution = "music-video";
    private const int Protocol = 1;
    private const int MaximumMessage = 16_384;

    /// <summary>Runs the versioned handshake and correlated candidate lookups.</summary>
    public static async Task<int> Main()
    {
        try
        {
            if (await Console.In.ReadLineAsync().ConfigureAwait(false) is not { Length: > 0 and <= MaximumMessage } greeting ||
                JsonSerializer.Deserialize<WorkerHello>(greeting) is not { Kind: "hello", Protocol: Protocol, PluginId: Plugin, Version: Version } hello ||
                hello.RequestId == Guid.Empty)
                return 1;
            await ReplyAsync(new WorkerReady(Protocol, "ready", hello.RequestId, Plugin, Version, [new(Contribution, "video")])).ConfigureAwait(false);

            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(9),
                MaxResponseContentBufferSize = 512 * 1024
            };
            var credential = Environment.GetEnvironmentVariable("BEETSMAN_YOUTUBE_API_KEY");
            while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > MaximumMessage || JsonSerializer.Deserialize<WorkerVideoLookup>(line) is not { } lookup || !ValidLookup(lookup))
                    return 2;
                var (status, candidates) = await SearchAsync(client, credential, lookup).ConfigureAwait(false);
                await ReplyAsync(new WorkerVideoLookupResult(Protocol, "video-candidates", lookup.RequestId, Plugin, Version, Contribution,
                    lookup.ActivationId, lookup.SessionId, lookup.EntryId, lookup.LibraryId, lookup.CatalogId, lookup.RecordingId,
                    status, candidates)).ConfigureAwait(false);
            }
            return 0;
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return 2;
        }
    }

    /// <summary>Verifies the requested contribution and its exact recording scope.</summary>
    private static bool ValidLookup(WorkerVideoLookup lookup) =>
        lookup is { Kind: "lookup-video", Protocol: Protocol, PluginId: Plugin, Version: Version, ContributionId: Contribution,
            Title.Length: > 0 and <= 256 } && lookup.RequestId != Guid.Empty && lookup.ActivationId != Guid.Empty &&
        lookup.SessionId != Guid.Empty && lookup.EntryId != Guid.Empty && lookup.LibraryId != Guid.Empty && lookup.CatalogId != Guid.Empty &&
        lookup.RecordingId != Guid.Empty && !lookup.Title.Any(char.IsControl) &&
        (lookup.Artist is null || lookup.Artist.Length <= 256 && !lookup.Artist.Any(char.IsControl));

    /// <summary>Returns bounded metadata from the official search endpoint without requesting media.</summary>
    private static async Task<(string Status, ImmutableArray<WorkerVideoCandidate> Candidates)> SearchAsync(HttpClient client,
        string? credential, WorkerVideoLookup lookup)
    {
        if (string.IsNullOrWhiteSpace(credential))
            return ("unconfigured", []);
        var terms = string.IsNullOrWhiteSpace(lookup.Artist) ? lookup.Title : lookup.Artist + " " + lookup.Title;
        var query = Uri.EscapeDataString(terms);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://youtube.googleapis.com/youtube/v3/search?" +
            $"part=snippet&type=video&videoEmbeddable=true&maxResults=12&fields=items(id(videoId),snippet(title))&q={query}");
        if (!request.Headers.TryAddWithoutValidation("X-Goog-Api-Key", credential))
            return ("offline", []);
        try
        {
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return ("offline", []);
            using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body).ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return ("offline", []);
            var result = ImmutableArray.CreateBuilder<WorkerVideoCandidate>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray().Take(12))
            {
                if (!item.TryGetProperty("id", out var id) || !id.TryGetProperty("videoId", out var video) ||
                    video.GetString() is not { Length: 11 } key || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                    !item.TryGetProperty("snippet", out var snippet) || !snippet.TryGetProperty("title", out var title))
                    continue;
                var label = WebUtility.HtmlDecode(title.GetString());
                if (label is { Length: > 0 and <= 256 } && !label.Any(char.IsControl) && seen.Add(key))
                    result.Add(new(key, label));
            }
            return result.Count == 0 ? ("no-matches", []) : ("matches", result.ToImmutable());
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return ("offline", []);
        }
    }

    /// <summary>Writes only the versioned protocol response to the worker stream.</summary>
    private static async Task ReplyAsync<T>(T response)
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response)).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }
}
