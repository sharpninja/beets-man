using System.Net;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.MetadataProviders;

internal sealed partial class MusicBrainzMetadataProvider : IMetadataReleaseNetworkSource
{
    /// <inheritdoc />
    public async Task<Outcome<MetadataReleaseDetail>> FindReleaseAsync(LookupMetadataRelease request, CancellationToken token)
    {
        const string prefix = "musicbrainz:";
        if (!string.Equals(request.ProviderId, Descriptor.Id, StringComparison.Ordinal) ||
            request.Subject.Consumer != MetadataConsumer.GuidedImport ||
            !request.CandidateId.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(request.CandidateId.AsSpan(prefix.Length), "D", out var id) || id == Guid.Empty)
            return new Outcome<MetadataReleaseDetail>.Invalid([new("musicbrainz-release-id-invalid")]);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await WaitForRequestAsync(deadline.Token).ConfigureAwait(false);
            var path = FormattableString.Invariant($"/ws/2/release/{id:D}?fmt=json&inc=recordings+artist-credits+media");
            using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(server, path));
            message.Headers.UserAgent.ParseAdd("BeetsMan/1.0 (+https://github.com/sharpninja/beets-man)");
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new Outcome<MetadataReleaseDetail>.DependencyFailure(
                    response.StatusCode == HttpStatusCode.TooManyRequests ? "musicbrainz-rate-limited" : "musicbrainz-release-unavailable",
                    response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500);
            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, deadline.Token).ConfigureAwait(false);
            using var data = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(data, cancellationToken: deadline.Token).ConfigureAwait(false);
            return ParseSelectedRelease(document.RootElement, request.CandidateId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<MetadataReleaseDetail>.Cancelled();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            logger.LogWarning(error, "Could not read the selected MusicBrainz album release.");
            return new Outcome<MetadataReleaseDetail>.DependencyFailure("musicbrainz-release-unavailable", true);
        }
    }

    private static Outcome<MetadataReleaseDetail> ParseSelectedRelease(JsonElement release, string requested)
    {
        if (!TryEntity(release, out var id, out _) || !string.Equals(id, requested, StringComparison.Ordinal))
            return new Outcome<MetadataReleaseDetail>.Conflict("musicbrainz-release-response-mismatch", null);
        var media = Items(release, "media").Select(medium => new MetadataReleaseMedium(Number(medium, "position"),
            [.. Items(medium, "tracks").Select(ReadTrack).OfType<MetadataTrackCandidate>()])).ToArray();
        return media.Length == 0 ? new Outcome<MetadataReleaseDetail>.DependencyFailure("musicbrainz-release-tracks-unavailable", false) :
            new Outcome<MetadataReleaseDetail>.Success(new(id, [.. media]));
    }
}
