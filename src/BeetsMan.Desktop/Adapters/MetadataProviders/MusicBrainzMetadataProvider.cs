using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.MetadataProviders;

/// <summary>Reads public MusicBrainz results for one exact disc, album, or recording review.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider keeps provider lookup separate from approved tag writes.</remarks>
internal sealed partial class MusicBrainzMetadataProvider(HttpClient client, Uri server, TimeProvider clock, ILogger logger) : IMetadataNetworkProvider
{
    internal static readonly HttpClient DefaultClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15)
    });

    private const int SearchLimit = 5;
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private readonly SemaphoreSlim pace = new(1, 1);
    private long? previousRequest;

    /// <inheritdoc />
    public MetadataProviderDescriptor Descriptor { get; } = new(MetadataProviderPreferences.MusicBrainz, "MusicBrainz",
        MetadataCapability.DiscId | MetadataCapability.Album | MetadataCapability.Track);

    /// <inheritdoc />
    public async Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest lookup, CancellationToken token)
    {
        if (!string.Equals(lookup.ProviderId, Descriptor.Id, StringComparison.Ordinal) || RequestPath(lookup) is not { } path)
            return new Outcome<ImmutableArray<MetadataCandidate>>.Invalid([new("musicbrainz-lookup-facts-required")]);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await WaitForRequestAsync(deadline.Token).ConfigureAwait(false);
            using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(server, path));
            message.Headers.UserAgent.ParseAdd("BeetsMan/1.0 (+https://github.com/sharpninja/beets-man)");
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (lookup.Required == MetadataCapability.DiscId && response.StatusCode == HttpStatusCode.NotFound)
                return Found([]);
            if (!response.IsSuccessStatusCode)
                return Unavailable(response.StatusCode == HttpStatusCode.TooManyRequests ? "musicbrainz-rate-limited" : "musicbrainz-unavailable",
                    response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500);
            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, deadline.Token).ConfigureAwait(false);
            using var data = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(data, cancellationToken: deadline.Token).ConfigureAwait(false);
            return Parse(document.RootElement, lookup);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<ImmutableArray<MetadataCandidate>>.Cancelled();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            logger.LogWarning(error, "Could not read a MusicBrainz metadata response.");
            return Unavailable("musicbrainz-unavailable", true);
        }
    }

    /// <summary>Builds the supported MusicBrainz request for the selected metadata capability.</summary>
    /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 use the supported disc includes.
    /// The disc endpoint already returns medium disc IDs and rejects the explicit discids include.</remarks>
    private static string? RequestPath(MetadataProviderRequest request)
    {
        var fact = request.Required switch
        {
            MetadataCapability.DiscId => request.DiscId,
            MetadataCapability.Album => request.Album,
            MetadataCapability.Track => request.TrackTitle,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(fact) || fact.Length > 512 || request.Artist is { Length: > 512 })
            return null;
        if (request.Required == MetadataCapability.DiscId)
        {
            return fact is { Length: 28 } && fact.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
                ? $"/ws/2/discid/{fact}?fmt=json&inc=recordings+artist-credits&cdstubs=no"
                : null;
        }

        var entity = request.Required == MetadataCapability.Album ? "release" : "recording";
        var query = entity + ":" + Quote(fact.Trim());
        if (!string.IsNullOrWhiteSpace(request.Artist))
            query += " AND artist:" + Quote(request.Artist.Trim());
        return $"/ws/2/{entity}?fmt=json&limit={SearchLimit}&query={Uri.EscapeDataString(query)}";
    }

    private async Task WaitForRequestAsync(CancellationToken token)
    {
        await pace.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (previousRequest is long previous)
            {
                var remaining = TimeSpan.FromSeconds(1) - clock.GetElapsedTime(previous);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, clock, token).ConfigureAwait(false);
            }
            previousRequest = clock.GetTimestamp();
        }
        finally
        {
            pace.Release();
        }
    }

    private static Outcome<ImmutableArray<MetadataCandidate>> Parse(JsonElement root, MetadataProviderRequest lookup)
    {
        var list = Property(root, lookup.Required == MetadataCapability.Track ? "recordings" : "releases");
        if (list.ValueKind != JsonValueKind.Array)
            return Unavailable("musicbrainz-response-malformed", true);
        if (lookup.Required == MetadataCapability.DiscId)
        {
            if (!string.Equals(Text(root, "id"), lookup.DiscId, StringComparison.Ordinal))
                return Unavailable("musicbrainz-disc-response-mismatch", true);
            return Found([.. list.EnumerateArray().SelectMany(release => ReadDiscMedia(release, lookup.DiscId!))
                .DistinctBy(candidate => candidate.Id, StringComparer.Ordinal)]);
        }

        return Found([.. list.EnumerateArray().Select(entry => ReadSearchResult(entry, lookup.Required))
            .OfType<MetadataCandidate>().DistinctBy(candidate => candidate.Id, StringComparer.Ordinal).Take(SearchLimit)]);
    }

    private static MetadataCandidate? ReadSearchResult(JsonElement entry, MetadataCapability capability)
    {
        if (!TryEntity(entry, out var id, out var title))
            return null;
        var artist = Credit(entry);
        return capability == MetadataCapability.Album
            ? new(id, title, artist, title, artist, ReleaseDate: Text(entry, "date"), Region: Text(entry, "country"))
            : new(id, title, artist);
    }

    private static IEnumerable<MetadataCandidate> ReadDiscMedia(JsonElement release, string discId)
    {
        if (!TryEntity(release, out var id, out var album))
            yield break;
        var albumArtist = Credit(release);
        foreach (var medium in Items(release, "media"))
        {
            var position = Number(medium, "position");
            if (position <= 0 || !Items(medium, "discs").Any(disc => string.Equals(Text(disc, "id"), discId, StringComparison.Ordinal)))
                continue;
            var tracks = Items(medium, "tracks").Select(ReadTrack).OfType<MetadataTrackCandidate>()
                .GroupBy(track => track.Number).Where(group => group.Count() == 1).Select(group => group.Single())
                .OrderBy(track => track.Number);
            yield return new(FormattableString.Invariant($"{id}:medium:{position}"), album, albumArtist, album, albumArtist, [.. tracks], position,
                Text(release, "date"), Text(release, "country"));
        }
    }

    private static MetadataTrackCandidate? ReadTrack(JsonElement track)
    {
        var number = Number(track, "position");
        var recording = Property(track, "recording");
        return number > 0 ? new(number, Text(track, "title") ?? Text(recording, "title"), Credit(track) ?? Credit(recording)) : null;
    }

    private static bool TryEntity(JsonElement item, out string key, out string? title)
    {
        var entityId = Guid.TryParseExact(Text(item, "id"), "D", out var id) && id != Guid.Empty;
        key = $"musicbrainz:{id:D}";
        title = Text(item, "title");
        return entityId && title is not null;
    }

    private static string? Credit(JsonElement item)
    {
        var text = string.Concat(Items(item, "artist-credit").Select(credit =>
            (Text(credit, "name") ?? Text(Property(credit, "artist"), "name")) + Text(credit, "joinphrase")));
        return string.IsNullOrWhiteSpace(text) || text.Length > 512 ? null : text;
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string key)
    {
        var items = Property(element, key);
        return items.ValueKind == JsonValueKind.Array ? items.EnumerateArray().ToArray() : [];
    }

    private static int Number(JsonElement item, string key)
    {
        var value = Property(item, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
    }

    private static string? Text(JsonElement item, string key)
    {
        var value = Property(item, key);
        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 512 } text &&
            !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    private static JsonElement Property(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static Outcome<ImmutableArray<MetadataCandidate>> Found(ImmutableArray<MetadataCandidate> candidates) =>
        new Outcome<ImmutableArray<MetadataCandidate>>.Success(candidates);

    private static Outcome<ImmutableArray<MetadataCandidate>> Unavailable(string code, bool retryable) =>
        new Outcome<ImmutableArray<MetadataCandidate>>.DependencyFailure(code, retryable);
}
