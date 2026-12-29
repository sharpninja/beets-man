using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace BeetsMan.Plugin.Protocol.V1;

/// <summary>Requests video candidates for one exact recording and optional queue occurrence.</summary>
/// <remarks>2026-12-29: Use correlated worker IPC for TR-MUSICVIDEO-ARCH-001#ac-contract.</remarks>
public sealed record WorkerVideoLookup(
    [property: JsonPropertyName("protocol")] int Protocol,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("requestId")] Guid RequestId,
    [property: JsonPropertyName("pluginId")] string PluginId,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("contributionId")] string ContributionId,
    [property: JsonPropertyName("activationId")] Guid ActivationId,
    [property: JsonPropertyName("sessionId")] Guid SessionId,
    [property: JsonPropertyName("entryId")] Guid? EntryId,
    [property: JsonPropertyName("libraryId")] Guid LibraryId,
    [property: JsonPropertyName("catalogId")] Guid CatalogId,
    [property: JsonPropertyName("recordingId")] Guid RecordingId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string? Artist);

/// <summary>Returns bounded YouTube identifiers and display titles for the corresponding lookup.</summary>
/// <remarks>2026-12-29: Bind results to the ready activation for TR-MUSICVIDEO-ARCH-001#ac-contract.</remarks>
public sealed record WorkerVideoLookupResult(
    [property: JsonPropertyName("protocol")] int Protocol,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("requestId")] Guid RequestId,
    [property: JsonPropertyName("pluginId")] string PluginId,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("contributionId")] string ContributionId,
    [property: JsonPropertyName("activationId")] Guid ActivationId,
    [property: JsonPropertyName("sessionId")] Guid SessionId,
    [property: JsonPropertyName("entryId")] Guid? EntryId,
    [property: JsonPropertyName("libraryId")] Guid LibraryId,
    [property: JsonPropertyName("catalogId")] Guid CatalogId,
    [property: JsonPropertyName("recordingId")] Guid RecordingId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("candidates")] ImmutableArray<WorkerVideoCandidate> Candidates);

/// <summary>Identifies a candidate without returning a media address or player markup.</summary>
/// <remarks>2026-12-29: Keep the desktop responsible for supported player construction for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
public sealed record WorkerVideoCandidate(
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("title")] string Title);
