using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks exact recording identity, separate metadata owners, partial saves and passive playback behavior.</summary>
/// <remarks>2026-12-12: FR-PLAYBACKPROFILE-001#ac-track-details and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
/// <remarks>2026-12-28: Check zero owner submissions and preservation of both edits after an early owner conflict.</remarks>
internal static class ScopedTrackDetailsAssertions
{
    internal enum Entry { Library, NowPlaying }
    internal enum Transport { Playing, Paused, Stopped }
    internal enum SaveCase { Both, NativeFailure, AppFailure, Stale, NativeOnly, AppOnly, AppStale, NativeDenied, OwnerStale }
    internal enum Outcome { Saved, Failed, Stale, Unchanged, Denied }
    internal enum Tab { Tags, PlaybackOptions, Versions }
    internal sealed record Scope(Guid Library, Guid Catalog, Guid Recording, long NativeKey);
    internal sealed record Recording(Scope Scope, string Title, string Album, string Artist, string File, string ReadOnlyAudio);
    internal sealed record NativeTags(string CatalogGenre, string EmbeddedGenre, long Revision);
    internal sealed record PlaybackOptions(double Gain, int FadeStart, string Eq, long Revision);
    internal sealed record Player(Scope Recording, Guid Occurrence, Transport State, int Seconds);
    internal sealed record Panel(Recording Recording, Tab Tab, NativeTags Tags, PlaybackOptions Options, string? TagDraft,
        PlaybackOptions? OptionsDraft, string? ActiveSource, Scope? LinkedRecording);
    internal sealed record Submission(Scope Scope, string Owner, long ExpectedRevision, string? Genre, PlaybackOptions? Options);
    internal sealed record Result(Outcome Native, Outcome App);
    internal sealed record OwnerState(Scope Scope, NativeTags Tags, PlaybackOptions Options);
    internal sealed record NativePermission(Scope Scope, long ExpectedRevision, bool Authorized);
    internal sealed record Journey(Entry Entry, Recording Expected, Recording OtherTitle, Player Before, Player After,
        Panel Opened, Panel Options, Panel Versions, Panel Draft, Result Saved, Panel SavedPanel, Panel Refreshed, Panel Reopened,
        NativeTags ReadBackTags, PlaybackOptions ReadBackOptions, NativeTags OtherBefore, NativeTags OtherAfter,
        PlaybackOptions OtherOptionsBefore, PlaybackOptions OtherOptionsAfter, Submission[] BeforeSave, Submission[] Submitted,
        string[] TransportWrites, bool FormatEditAccepted, Recording AfterFormatEdit,
        OwnerState[] ScopedOwnersBefore, OwnerState[] ScopedOwnersAfter, NativePermission[] Permissions, Scope ExpectedLinkedRecording);

    internal static readonly NativeTags InitialTags = new("Alternative Rock", "Rock", 12);
    internal static readonly PlaybackOptions InitialOptions = new(0, 0, "Inherited", 4);
    internal static readonly PlaybackOptions DraftOptions = new(3.3, 8, "Night Drive · Track override", 4);
    internal static readonly PlaybackOptions ConcurrentOptions = new(-1.5, 5, "Independent app update", 5);
    internal const string Genre = "Alternative Rock";

    internal static void Verify(Entry entry, Transport transport, SaveCase save, Journey observed)
    {
        Assert.Equal(entry, observed.Entry);
        Assert.Equal(transport, observed.Before.State);
        Assert.NotEqual(Guid.Empty, observed.Before.Occurrence);
        Assert.Equal(entry == Entry.Library ? observed.OtherTitle.Scope : observed.Expected.Scope, observed.Before.Recording);
        Assert.Equal(observed.Before, observed.After);
        Assert.Empty(observed.TransportWrites);
        Assert.Equal(observed.Expected.Title, observed.OtherTitle.Title);
        Assert.NotEqual(observed.Expected.Scope, observed.OtherTitle.Scope);
        Assert.NotEqual(observed.Expected.Scope.Library, observed.OtherTitle.Scope.Library);
        Assert.NotEqual(observed.Expected.Scope.Catalog, observed.OtherTitle.Scope.Catalog);
        Assert.NotEqual(observed.Expected.File, observed.OtherTitle.File);
        var scope = observed.Expected.Scope;
        var sameCatalog = Assert.Single(observed.ScopedOwnersBefore,
            owner => owner.Scope.Catalog == scope.Catalog && owner.Scope.Library != scope.Library);
        var sameLibrary = Assert.Single(observed.ScopedOwnersBefore,
            owner => owner.Scope.Library == scope.Library && owner.Scope.Catalog != scope.Catalog);
        Assert.All(new[] { sameCatalog, sameLibrary }, owner =>
            Assert.Equal((scope.Recording, scope.NativeKey), (owner.Scope.Recording, owner.Scope.NativeKey)));
        Assert.Equal(("Night Drive", "Open Water", "Aster and the Coast", "FLAC 44.1 kHz stereo"),
            (observed.Expected.Title, observed.Expected.Album, observed.Expected.Artist, observed.Expected.ReadOnlyAudio));
        Assert.False(observed.FormatEditAccepted, "Refuse an attempted edit to the read-only audio format.");
        Assert.Equal(observed.Opened.Recording, observed.AfterFormatEdit);
        Assert.All(new[] { observed.Opened, observed.Options, observed.Versions, observed.Draft, observed.SavedPanel,
            observed.Refreshed, observed.Reopened }, panel => Assert.True(panel.Recording == observed.Expected,
                "Open the exact selected recording for this entry and keep its scope through reopen."));
        Assert.Equal(observed.ScopedOwnersBefore, observed.ScopedOwnersAfter);
        Assert.Equal((Tab.Tags, Tab.PlaybackOptions, Tab.Versions), (observed.Opened.Tab, observed.Options.Tab, observed.Versions.Tab));
        Assert.Equal("MusicBrainz", observed.Opened.ActiveSource);
        Assert.True(observed.Versions.LinkedRecording == observed.ExpectedLinkedRecording,
            "Show the exact linked recording, including its native key.");
        Assert.NotNull(observed.Versions.LinkedRecording);
        Assert.Equal(observed.Expected.Scope.Library, observed.Versions.LinkedRecording.Library);
        Assert.Equal(observed.Expected.Scope.Catalog, observed.Versions.LinkedRecording.Catalog);
        Assert.NotEqual(observed.Expected.Scope.Recording, observed.Versions.LinkedRecording.Recording);
        Assert.NotEqual(observed.OtherTitle.Scope, observed.Versions.LinkedRecording);
        Assert.Equal(InitialTags, observed.Opened.Tags);
        Assert.Equal(InitialOptions, observed.Options.Options);
        Assert.Empty(observed.BeforeSave);
        var tagDraft = save == SaveCase.AppOnly ? null : Genre;
        var optionsDraft = save == SaveCase.NativeOnly ? null : DraftOptions;
        Assert.Equal(tagDraft, observed.Draft.TagDraft);
        Assert.Equal(optionsDraft, observed.Draft.OptionsDraft);
        var planned = new List<Submission>();
        if (save == SaveCase.OwnerStale)
            Assert.True(observed.Submitted.Length == 0, "Reject a stale owner before either stage writes.");
        else
        {
            if (tagDraft is not null) planned.Add(new(observed.Expected.Scope, "native", InitialTags.Revision, tagDraft, null));
            if (optionsDraft is not null) planned.Add(new(observed.Expected.Scope, "app", InitialOptions.Revision, null, optionsDraft));
            Assert.Equal(planned, observed.Submitted);
        }

        var native = save switch { SaveCase.NativeFailure => Outcome.Failed, SaveCase.Stale or SaveCase.OwnerStale => Outcome.Stale,
            SaveCase.AppOnly => Outcome.Unchanged, SaveCase.NativeDenied => Outcome.Denied, _ => Outcome.Saved };
        var app = save switch { SaveCase.AppFailure => Outcome.Failed, SaveCase.NativeOnly => Outcome.Unchanged,
            SaveCase.AppStale or SaveCase.OwnerStale => Outcome.Stale, _ => Outcome.Saved };
        Assert.True(app == observed.Saved.App, "Reject the stale app revision independently of the native commit.");
        if (save == SaveCase.NativeDenied)
        {
            Assert.True(observed.Permissions.SequenceEqual([new(scope, InitialTags.Revision, false)]) &&
                observed.Saved.Native == Outcome.Denied && observed.ReadBackTags == InitialTags,
                "native permission denial preserves the exact native and embedded tags");
            Assert.True(observed.Saved.App == Outcome.Saved && observed.ReadBackOptions == (DraftOptions with { Revision = 5 }),
                "native permission denial preserves the independently committed app options");
        }
        Assert.Equal(new Result(native, app), observed.Saved);
        NativeTags acceptedTags = native switch
        {
            Outcome.Saved => new(Genre, Genre, 13),
            Outcome.Stale when save == SaveCase.Stale => new("Rock", "Rock", 13),
            _ => InitialTags
        };
        var acceptedOptions = app switch
        {
            Outcome.Saved => DraftOptions with { Revision = 5 },
            Outcome.Stale when save == SaveCase.AppStale => ConcurrentOptions,
            _ => InitialOptions
        };
        Assert.Equal(acceptedTags, observed.ReadBackTags);
        Assert.Equal(acceptedOptions, observed.ReadBackOptions);
        // 2026-12-26: FR-PLAYBACKPROFILE-001#ac-track-details and TEST-PLAYBACKPROFILE-001 preserve stage-specific refresh readback.
        Assert.Equal(app == Outcome.Stale ? InitialOptions : acceptedOptions, observed.SavedPanel.Options);
        Assert.True(observed.Refreshed.Options == acceptedOptions, "Refresh shows current app options.");
        Assert.Equal(acceptedOptions, observed.Reopened.Options);
        foreach (var panel in new[] { observed.SavedPanel, observed.Refreshed, observed.Reopened })
        {
            if (save == SaveCase.OwnerStale)
                Assert.True(panel.TagDraft == tagDraft && panel.OptionsDraft == optionsDraft,
                    "Retain both submitted drafts when the owner rejects before either stage.");
            Assert.Equal(native == Outcome.Saved ? null : tagDraft, panel.TagDraft);
            Assert.True((app == Outcome.Saved ? null : optionsDraft) == panel.OptionsDraft,
                "Retain only the refused owner's draft through refresh and reopen.");
        }
        if (native == Outcome.Stale)
            Assert.Equal(InitialTags, observed.SavedPanel.Tags);
        else
            Assert.Equal(acceptedTags, observed.SavedPanel.Tags);
        Assert.Equal(acceptedTags, observed.Refreshed.Tags);
        Assert.Equal(acceptedTags, observed.Reopened.Tags);
        Assert.Equal(observed.OtherBefore, observed.OtherAfter);
        Assert.Equal(observed.OtherOptionsBefore, observed.OtherOptionsAfter);
    }
}
