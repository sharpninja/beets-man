using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Application.Playback;
using Xunit;
using static BeetsMan.Desktop.Tests.RecordingVersionAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Test-owned catalog, durable preferences, and playback effects for the Task 5 resolver contract.</summary>
/// <remarks>2026-12-12: FR-TRACKVERSION-001. Fixture content bytes and ports are independent of expected files and decisions.</remarks>
internal sealed class RecordingVersionFake(bool useProduction = false)
{
    internal sealed record Recording(Scope Scope, string TrackId, string RecordingId, string AlbumId, string Path,
        string Content, Classification Classification, bool Verified, bool Available = true)
    {
        internal NativeFile ReadFile() => new(Scope, TrackId, RecordingId, AlbumId, Path,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Content))));
    }

    private readonly Dictionary<(Scope Scope, string Track), Recording> catalog = [];
    private readonly HashSet<(Scope Scope, string Album)> albums = [];
    private readonly HashSet<(Scope Scope, string Track, string Alternative)> confirmedLinks = [];
    private readonly Dictionary<(Scope Scope, string Track), string> preferences = [];
    private sealed record SavedPreference(Scope Scope, string Track, string Alternate);
    private byte[] preferenceState = [];
    private readonly List<Decision> decisions = [];
    private readonly List<Effect> effects = [];
    private readonly List<Mark> marks = [];
    private Decision? offered;
    private Decision? current;
    private Occurrence[] queue = [];

    internal void Load(params Occurrence[] entries) => queue = entries.ToArray();

    internal void Seed(Recording item)
    {
        catalog.Add((item.Scope, item.TrackId), item);
        albums.Add((item.Scope, item.AlbumId));
    }

    internal void SeedLink(Occurrence entry, string alternate) =>
        confirmedLinks.Add((entry.Scope, entry.TrackId, alternate));

    internal void SeedPreference(Occurrence entry, string alternate)
    {
        preferences[(entry.Scope, entry.TrackId)] = alternate;
        preferenceState = JsonSerializer.SerializeToUtf8Bytes(
            preferences.Select(item => new SavedPreference(item.Key.Scope, item.Key.Track, item.Value)).ToArray());
    }

    internal void SetAvailability(Scope scope, string track, bool available)
    {
        var item = catalog[(scope, track)];
        catalog[(scope, track)] = item with { Available = available };
    }

    internal Mark[] ReadMarks() => [.. marks];

    internal ClassificationState ReadClassification(Scope scope, string track)
    {
        var record = catalog[(scope, track)];
        return new(record.Classification, record.Verified);
    }

    internal bool MarkClassification(Mark mark, bool verified = true)
    {
        marks.Add(mark);
        var entry = queue.Single(item => item.EntryId == mark.EntryId);
        if (entry.Scope != mark.Scope || !confirmedLinks.Contains((entry.Scope, entry.TrackId, mark.TrackId)) ||
            !catalog.TryGetValue((mark.Scope, mark.TrackId), out var selected) || selected.RecordingId != mark.RecordingId)
            return false;

        catalog[(mark.Scope, mark.TrackId)] = selected with { Classification = mark.Classification, Verified = verified };
        return true;
    }

    internal RecordingVersionFake Reopen(bool dropPreferenceState = false)
    {
        var reopened = new RecordingVersionFake(useProduction);
        reopened.Load(queue);
        foreach (var item in catalog.Values)
            reopened.Seed(item);
        foreach (var album in albums)
            reopened.albums.Add(album);
        reopened.confirmedLinks.UnionWith(confirmedLinks);
        reopened.preferenceState = dropPreferenceState ? [] : preferenceState.ToArray();
        if (reopened.preferenceState.Length > 0)
            foreach (var saved in JsonSerializer.Deserialize<SavedPreference[]>(reopened.preferenceState)!)
                reopened.preferences.Add((saved.Scope, saved.Track), saved.Alternate);
        return reopened;
    }

    internal void ConfirmLink(string entryId, string alternate, bool confirmed)
    {
        var entry = queue.Single(item => item.EntryId == entryId);
        if (!confirmed || !catalog.ContainsKey((entry.Scope, alternate)))
            return;

        SeedLink(entry, alternate);
        effects.Add(new(Stage.ConfirmLink, entry.Scope, alternate));
    }

    internal void SavePreference(string entryId, string alternate)
    {
        var entry = queue.Single(item => item.EntryId == entryId);
        if (!confirmedLinks.Contains((entry.Scope, entry.TrackId, alternate)))
            return;

        SeedPreference(entry, alternate);
        effects.Add(new(Stage.SavePreference, entry.Scope, alternate));
    }

    /// <summary>Recreates the resolver from retained bytes and records the preference read by the new owner.</summary>
    /// <remarks>2026-12-26: FR-TRACKVERSION-001#ac-confirmed-versions and TEST-TRACKVERSION-001 distinguish persisted state from surviving memory.</remarks>
    internal RecordingVersionFake Restart(string entryId, bool dropPreferenceState = false)
    {
        var reopened = Reopen(dropPreferenceState);
        reopened.decisions.AddRange(decisions);
        reopened.effects.AddRange(effects);
        var entry = reopened.queue.Single(item => item.EntryId == entryId);
        reopened.effects.Add(new(Stage.OpenPreference, entry.Scope, reopened.preferences.GetValueOrDefault((entry.Scope, entry.TrackId)) ?? "none"));
        return reopened;
    }

    internal void Resolve(string entryId, Mode mode, string? explicitTrack = null)
    {
        offered = null;
        var entry = queue.Single(item => item.EntryId == entryId);
        if (useProduction)
        {
            ResolveBound(entry, mode, explicitTrack);
            return;
        }
        effects.Add(new(Stage.FindItem, entry.Scope, entry.TrackId));
        if (!catalog.TryGetValue((entry.Scope, entry.TrackId), out var original))
        {
            Unavailable(entry, mode, "recording-unavailable");
            return;
        }
        if (entry.AlbumContextId is { } album)
        {
            effects.Add(new(Stage.FindAlbum, entry.Scope, album));
            if (!albums.Contains((entry.Scope, album)))
            {
                Unavailable(entry, mode, "album-context-unavailable");
                return;
            }
        }

        effects.Add(new(Stage.FindVersions, entry.Scope, entry.TrackId));
        var confirmed = catalog.Values.Where(item => item.Scope == entry.Scope &&
            confirmedLinks.Contains((entry.Scope, entry.TrackId, item.TrackId))).Append(original).ToArray();
        if (explicitTrack is not null && confirmed.FirstOrDefault(item => item.TrackId == explicitTrack && item.Available) is { } exact)
        {
            Play(entry, mode, "explicit", exact.ReadFile());
            return;
        }
        ResolveAutomatically(entry, mode, original, confirmed, explicitTrack is not null);
    }

    /// <summary>Runs the production selection logic against the original fixture's independently prepared inputs.</summary>
    /// <remarks>2026-12-27: Bind the exact existing observations to TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    private void ResolveBound(Occurrence entry, Mode mode, string? explicitTrack)
    {
        // Ordered fixture IDs become ordered Guid values. Keep the fixture's file production and effect observations intact.
        var labels = catalog.Values.SelectMany(item => new[] { item.TrackId, item.AlbumId, item.Scope.LibraryId, item.Scope.LocalCatalogId })
            .Concat(new[] { entry.EntryId, entry.TrackId, entry.Scope.LibraryId, entry.Scope.LocalCatalogId })
            .Concat(entry.AlbumContextId is { } albumId ? [albumId] : Array.Empty<string>())
            .Concat(explicitTrack is not null ? [explicitTrack] : Array.Empty<string>())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var ids = labels.Select((label, index) => (label, id: new Guid(index + 1, 0, 0, new byte[8])))
            .ToDictionary(pair => pair.label, pair => pair.id, StringComparer.Ordinal);

        effects.Add(new(Stage.FindItem, entry.Scope, entry.TrackId));
        var original = catalog.GetValueOrDefault((entry.Scope, entry.TrackId));
        var albumExists = true;
        if (original is not null && entry.AlbumContextId is { } album)
        {
            effects.Add(new(Stage.FindAlbum, entry.Scope, album));
            albumExists = albums.Contains((entry.Scope, album));
        }
        if (original is not null && albumExists)
            effects.Add(new(Stage.FindVersions, entry.Scope, entry.TrackId));

        var confirmed = catalog.Values.Where(item => item.Scope == entry.Scope &&
            confirmedLinks.Contains((entry.Scope, entry.TrackId, item.TrackId))).ToArray();
        var scope = new RecordingCatalogScope(ids[entry.Scope.LibraryId], ids[entry.Scope.LocalCatalogId]);
        var request = new RecordingVersionRequest(scope, new QueueEntry(ids[entry.EntryId], ids[entry.TrackId],
            entry.AlbumContextId is { } albumKey ? ids[albumKey] : null), (RecordingSelectionMode)mode, albumExists,
            original is null ? null : Candidate(original), [.. confirmed.Select(Candidate)],
            preferences.GetValueOrDefault((entry.Scope, entry.TrackId)) is { } saved && ids.TryGetValue(saved, out var preferred) ? preferred : null,
            explicitTrack is not null ? ids[explicitTrack] : null);
        var decision = RecordingVersionResolver.Resolve(request);
        Assert.Equal(request.Occurrence, decision.Occurrence);
        Assert.Equal(request.Mode, decision.Mode);
        var chosen = decision.File is { } selected
            ? confirmed.Append(original!).Single(item => ids[item.TrackId] == selected.TrackId).ReadFile() : null;
        switch (decision.Disposition)
        {
            case RecordingVersionDisposition.Play:
                if (string.Equals(decision.Reason, "preferred-file-unavailable", StringComparison.Ordinal))
                    Disclose(entry, decision.Reason);
                Play(entry, mode, decision.Reason, Assert.IsType<NativeFile>(chosen));
                break;
            case RecordingVersionDisposition.Offer:
                Offer(entry, mode, decision.Reason, Assert.IsType<NativeFile>(chosen));
                break;
            default:
                Unavailable(entry, mode, decision.Reason);
                break;
        }

        RecordingVersionCandidate Candidate(Recording item) => new(scope, ids[item.TrackId], ids[item.AlbumId],
            item.Available ? item.Path : null, Enum.Parse<RecordingClassification>(item.Classification.ToString()), item.Verified);
    }


    private void ResolveAutomatically(Occurrence entry, Mode mode, Recording original, Recording[] confirmed, bool explicitUnavailable)
    {
        const string explicitReason = "explicit-version-unavailable";
        void SelectFile(NativeFile file, string reason)
        {
            if (explicitUnavailable) Offer(entry, mode, explicitReason, file);
            else Play(entry, mode, reason, file);
        }

        var matching = confirmed.Where(recording => MatchesMode(mode, recording)).ToArray();
        var playable = matching.Where(item => item.Available).OrderBy(item => item.TrackId, StringComparer.Ordinal).ToArray();
        if (playable.Length == 0)
        {
            if (mode == Mode.Automatic || !original.Available)
                Unavailable(entry, mode, explicitUnavailable ? explicitReason : "recording-unavailable");
            else
                Offer(entry, mode, explicitUnavailable ? explicitReason : "mode-unavailable", original.ReadFile());
            return;
        }

        var saved = preferences.GetValueOrDefault((entry.Scope, entry.TrackId));
        var preferred = playable.FirstOrDefault(item => item.TrackId == saved);
        if (entry.AlbumContextId is { } album)
        {
            if (playable.FirstOrDefault(item => item.AlbumId == album) is { } albumFile)
            {
                SelectFile(albumFile.ReadFile(), "album-context");
                return;
            }
            if (matching.Any(item => item.AlbumId == album))
            {
                Offer(entry, mode, explicitUnavailable ? explicitReason : "album-file-unavailable", (preferred ?? playable[0]).ReadFile());
                return;
            }
        }

        if (preferred is not null)
        {
            SelectFile(preferred.ReadFile(), "saved-preference");
            return;
        }
        if (matching.Any(item => item.TrackId == saved))
        {
            if (!explicitUnavailable) Disclose(entry, "preferred-file-unavailable");
            var fallback = playable.FirstOrDefault(item => item.TrackId == original.TrackId) ?? playable[0];
            SelectFile(fallback.ReadFile(), "preferred-file-unavailable");
            return;
        }

        SelectFile(playable[0].ReadFile(), "deterministic-available");
    }

    private static bool MatchesMode(Mode mode, Recording recording) => mode switch
    {
        Mode.Automatic => true,
        Mode.Concert => recording is { Verified: true, Classification: Classification.LivePerformance },
        Mode.Studio => recording is { Verified: true, Classification: Classification.Studio },
        Mode.Karaoke => recording is { Verified: true, Classification: Classification.Karaoke },
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private void Disclose(Occurrence entry, string reason) => effects.Add(new(Stage.Disclose, entry.Scope, reason));

    private void Unavailable(Occurrence entry, Mode mode, string reason)
    {
        Disclose(entry, reason);
        decisions.Add(new(entry, mode, DecisionStatus.Unavailable, reason, null));
    }

    private void Offer(Occurrence entry, Mode mode, string reason, NativeFile alternative)
    {
        Disclose(entry, reason);
        offered = new(entry, mode, DecisionStatus.Offered, reason, alternative);
        decisions.Add(offered);
    }

    /// <summary>Confirms the offered fallback only while its exact scoped file is available.</summary>
    /// <remarks>2026-12-26: FR-TRACKVERSION-001 and TEST-TRACKVERSION-001 disclose a file lost after the offer.</remarks>
    internal void AcceptFallback()
    {
        if (offered is not { Selected: { } file } proposal)
            throw new InvalidOperationException("No fallback has been offered.");
        offered = null;
        if (!catalog.TryGetValue((file.Scope, file.TrackId), out var recording) || !recording.Available)
        {
            Unavailable(proposal.Occurrence, proposal.RequestedMode, "recording-unavailable");
            return;
        }
        Play(proposal.Occurrence, proposal.RequestedMode, proposal.Reason, file);
    }

    internal void CancelFallback()
    {
        var proposal = offered ?? throw new InvalidOperationException("No fallback has been offered.");
        offered = null;
        decisions.Add(new(proposal.Occurrence, current?.RequestedMode ?? proposal.RequestedMode, DecisionStatus.Cancelled,
            proposal.Reason, current?.Selected));
    }

    private void Play(Occurrence entry, Mode mode, string reason, NativeFile file)
    {
        effects.Add(new(Stage.PrepareFile, entry.Scope, file.Path));
        current = new(entry, mode, DecisionStatus.Playing, reason, file);
        decisions.Add(current);
    }

    internal Report Observe(Occurrence preferenceOwner, params string[] inventoryIds) =>
        new(queue.ToArray(), decisions.ToArray(), effects.ToArray(),
            inventoryIds.Select(id => catalog[(preferenceOwner.Scope, id)].ReadFile()).ToArray(),
            preferences.GetValueOrDefault((preferenceOwner.Scope, preferenceOwner.TrackId)));
}
