using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.RecordingVersionAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises confirmed version relationships, source precedence and reviewed fallbacks for Task 5.</summary>
/// <remarks>2026-12-12: FR-TRACKVERSION-001#ac-confirmed-versions, ac-album-precedence, ac-verified-modes;
/// TR-TRACKVERSION-ARCH-001#ac-contract and TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
public sealed class RecordingVersionMockTests
{
    private bool bindProduction;

    private static readonly Scope Home = new("home-library", "home-catalog");
    private static readonly Scope Shadow = new("home-library", "offline-copy");
    private static readonly Scope Remote = new("studio-library", "home-catalog");
    private static readonly Occurrence OnAlbum = new("night-02", "40-original", Home, "open-water");
    private static readonly Occurrence Legacy = new("night-04", "40-original", Home, null);
    private static readonly Occurrence Middle = new("grey-03", "grey-streets", Home, "winter-signals");
    private static readonly Occurrence OtherCatalog = new("night-shadow", "40-original", Shadow, null);
    private static readonly Occurrence OtherLibrary = new("night-remote", "40-original", Remote, null);
    private static readonly Occurrence WrongAlbum = new("night-bad-album", "40-original", Home, "01-open-flac");
    private static readonly Occurrence[] Queue = [OnAlbum, Middle, Legacy, OtherCatalog, OtherLibrary, WrongAlbum];

    private static readonly NativeFile Original = new(Home, "40-original", "original-studio-take", "open-water",
        "/music/open-water/night-drive.wav", "6051E37148EDC8E54024C9AA511EBA5F0D17F7A5C4D6B5FC475F7242FE3FD3E5");
    private static readonly NativeFile AlbumEncoding = new(Home, "01-open-flac", "original-studio-take", "open-water",
        "/music/open-water/night-drive.flac", "F6B62CF2659FE33C3CC30BD19CD867C350B1C8D4071769BD8173FC4C58C55915");
    private static readonly NativeFile Sessions = new(Home, "30-sessions", "sessions-studio-take", "sessions",
        "/music/sessions/night-drive.flac", "4BC81C00D495CFBF772CAF12F1257CC6971086F3FB22A95C44F5F17761CC0610");
    private static readonly NativeFile AlbumLive = new(Home, "10-open-live", "open-water-live-take", "open-water",
        "/music/open-water/night-drive-live.flac", "C3880CBA74D84E1845CA7BA58DDB3E19BBB0CBC23E032E3C004F10B94EFA2501");
    private static readonly NativeFile Cobalt = new(Home, "20-cobalt", "cobalt-live-take", "cobalt-hall",
        "/music/cobalt-hall/night-drive.flac", "0AABED9D5C1DE9FD12347FB016985E24E99C04A21BB8767B40AA82F649B6D35F");
    private static readonly NativeFile Karaoke = new(Home, "05-karaoke", "practice-karaoke-take", "practice-tracks",
        "/music/practice-tracks/night-drive.flac", "065C7945395EE568F66D3F9B353B3F7D1A034B49C63A41923594FF569E61DDEE");
    private static readonly NativeFile UnverifiedLive = new(Home, "00-live-by-name", "unverified-live-take", "night-listings",
        "/music/night-listings/night-drive-live.flac", "6DF5493FB6666A6E9730D4EC32ECC0849017F079D0294D2EFC1C0FC94165843C");
    private static readonly NativeFile UnverifiedKaraoke = new(Home, "00-karaoke-by-name", "unverified-karaoke-take", "night-listings",
        "/music/night-listings/night-drive-karaoke.flac", "4A5F8E6F38EEE8E5732A26A1531ED45BB802E7AD447858A96B6FD48D759B3F20");
    private static readonly NativeFile UnverifiedStudio = new(Home, "00-studio-by-name", "unverified-studio-take", "night-listings",
        "/music/night-listings/night-drive-studio.flac", "A8CC86058B0800B55D7798A77A683927A169F258CD69E104D82F0BBA1086309F");
    private static readonly NativeFile Unconfirmed = new(Home, "00-unconfirmed", "unconfirmed-take", "sessions",
        "/music/sessions/night-drive-demo.flac", "1F295A8D4B1B2B96CE6B797B8B0137807A8FAD43D268390BEF484CBDC3EB0355");
    private static readonly NativeFile ShadowOriginal = new(Shadow, "40-original", "different-studio-take", "open-water",
        "/shadow/open-water/night-drive.flac", "2C99A81D1416EE90E31F47D39C7912453D75555934EDF2D7A74C7B6E56683D65");

    /// <summary>Verifies exact occurrence and confirmed file selection in each planned setup and recovery path.</summary>
    [Theory]
    [InlineData("confirmed-distinct-versions")]
    [InlineData("album-and-legacy")]
    [InlineData("album-live-and-legacy")]
    [InlineData("explicit-before-album-and-mode")]
    [InlineData("missing-album")]
    [InlineData("missing-saved-preference")]
    [InlineData("verified-modes")]
    [InlineData("karaoke-fallback")]
    [InlineData("deterministic-forward")]
    [InlineData("deterministic-reversed")]
    [InlineData("catalog-and-library-scope")]
    [InlineData("wrong-album-kind")]
    [InlineData("no-playable-file")]
    public void VersionResolutionPreservesAlbumAndOccurrence(string scenario)
    {
        var (expected, observed) = Run(scenario);
        Verify(expected, observed);
        bindProduction = true;
        var (boundExpected, boundObserved) = Run(scenario);
        Verify(boundExpected, boundObserved);
    }

    /// <summary>Proves listener action changes eligibility for the exact recording at UC 20033, flow 20077, step 10113.</summary>
    [Fact]
    public void VersionResolutionPreservesAlbumAndOccurrenceAfterListenerMarksLivePerformance()
    {
        CheckListenerMark("");
        bindProduction = true;
        CheckListenerMark("");
    }

    [Theory]
    [InlineData("trust-live-title", "A title alone cannot make the recording eligible")]
    [InlineData("mark-decoy", "Mark the exact linked recording")]
    [InlineData("store-unverified", "Reopen the verified listener classification")]
    [InlineData("drop-classification-on-reopen", "Reopen the verified listener classification")]
    [InlineData("ignore-marked-candidate", "Concert must play the exact newly verified recording")]
    public void VersionResolutionPreservesAlbumAndOccurrenceRejectsBadListenerMark(string fault, string rejection) =>
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => CheckListenerMark(fault)).Message, StringComparison.Ordinal);

    private void CheckListenerMark(string fault)
    {
        var expected = new Mark(OnAlbum.EntryId, Home, AlbumLive.TrackId, AlbumLive.RecordingId, Classification.LivePerformance);
        var before = Evidence(Sessions.TrackId,
            [new(OnAlbum, Mode.Concert, DecisionStatus.Offered, "mode-unavailable", Original)],
            [.. Probe(OnAlbum), new(Stage.Disclose, Home, "mode-unavailable")], [Original, AlbumLive, UnverifiedLive, Sessions]);
        var after = Evidence(Sessions.TrackId, [Playing(OnAlbum, Mode.Concert, "album-context", AlbumLive)],
            [.. Probe(OnAlbum), Prepared(OnAlbum, AlbumLive)], [Original, AlbumLive, UnverifiedLive, Sessions]);
        VerifyListenerMark(ExerciseListenerMark(fault), expected, before, after);
    }

    private ListenerMarkJourney ExerciseListenerMark(string fault)
    {
        var fixture = Fixture(listenerMarksLive: true);
        fixture.SetAvailability(Home, "20-cobalt", false);
        if (fault == "trust-live-title")
            fixture.MarkClassification(new("night-02", Home, "00-live-by-name", "unverified-live-take", Classification.LivePerformance));
        fixture.Resolve("night-02", Mode.Concert);
        var before = fixture.Observe(OnAlbum, "40-original", "10-open-live", "00-live-by-name", "30-sessions");
        var classification = fixture.ReadClassification(Home, "10-open-live");
        var mark = fault == "mark-decoy"
            ? new Mark("night-02", Home, "00-live-by-name", "unverified-live-take", Classification.LivePerformance)
            : new Mark("night-02", Home, "10-open-live", "open-water-live-take", Classification.LivePerformance);
        var reopened = fixture.Reopen();
        var accepted = fixture.MarkClassification(mark, verified: fault != "store-unverified");
        if (fault != "drop-classification-on-reopen") reopened = fixture.Reopen();
        if (fault == "ignore-marked-candidate") reopened.SetAvailability(Home, "10-open-live", false);
        reopened.Resolve("night-02", Mode.Concert);
        return new(fixture.ReadMarks(), accepted, classification, reopened.ReadClassification(Home, "10-open-live"),
            reopened.ReadClassification(Home, "00-live-by-name"),
            before, reopened.Observe(OnAlbum, "40-original", "10-open-live", "00-live-by-name", "30-sessions"));
    }

    /// <summary>Rejects wrong evidence using the same assertions and the exact intended diagnostic.</summary>
    [Theory]
    [InlineData("confirmed-distinct-versions", "merge-encoding", "Native records")]
    [InlineData("confirmed-distinct-versions", "unconfirmed-preference", "saved preference")]
    [InlineData("confirmed-distinct-versions", "use-unconfirmed-recording", "exact native recording file")]
    [InlineData("confirmed-distinct-versions", "skip-confirmation", "Scoped Item, Album and file effects")]
    [InlineData("album-and-legacy", "infer-legacy-album", "separate album context")]
    [InlineData("album-and-legacy", "ignore-explicit-album", "exact native recording file")]
    [InlineData("album-and-legacy", "drop-explicit-context", "separate album context")]
    [InlineData("album-live-and-legacy", "collapse-occurrences", "Queue order")]
    [InlineData("explicit-before-album-and-mode", "prefer-album-over-explicit", "exact native recording file")]
    [InlineData("missing-album", "silent-fallback", "visible fallback reason")]
    [InlineData("missing-saved-preference", "clear-missing-preference", "saved preference")]
    [InlineData("verified-modes", "trust-title", "exact native recording file")]
    [InlineData("verified-modes", "trust-karaoke-title", "exact native recording file")]
    [InlineData("verified-modes", "keep-karaoke-after-disable", "Mode, visible fallback")]
    [InlineData("karaoke-fallback", "play-before-disclosure", "Scoped Item, Album and file effects")]
    [InlineData("karaoke-fallback", "cancel-changes-source", "exact native recording file")]
    [InlineData("deterministic-forward", "first-enumerated", "exact native recording file")]
    [InlineData("deterministic-forward", "trust-studio-title", "exact native recording file")]
    [InlineData("catalog-and-library-scope", "match-only-stable-id", "exact native recording file")]
    [InlineData("catalog-and-library-scope", "accept-foreign-library", "Mode, visible fallback")]
    [InlineData("wrong-album-kind", "resolve-item-as-album", "Scoped Item, Album and file effects")]
    [InlineData("no-playable-file", "prepare-unavailable", "Scoped Item, Album and file effects")]
    public void RejectsWrongVersionResolution(string scenario, string defect, string reason)
    {
        var (expected, observed) = Run(scenario);
        Verify(expected, observed);
        var failure = Assert.ThrowsAny<XunitException>(() => Verify(expected, Corrupt(observed, defect)));
        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
    }

    private (Report Expected, Report Observed) Run(string scenario) => scenario switch
    {
        "confirmed-distinct-versions" => ConfirmedRecords(),
        "album-and-legacy" => AlbumAndLegacy(Mode.Studio, "30-sessions", AlbumEncoding, Sessions),
        "album-live-and-legacy" => AlbumAndLegacy(Mode.Concert, "20-cobalt", AlbumLive, Cobalt),
        "explicit-before-album-and-mode" => Explicit(),
        "missing-album" => MissingAlbum(),
        "missing-saved-preference" => MissingSaved(),
        "verified-modes" => VerifiedModes(),
        "karaoke-fallback" => KaraokeFallback(),
        "deterministic-forward" => Deterministic(false),
        "deterministic-reversed" => Deterministic(true),
        "catalog-and-library-scope" => ScopeIsolation(),
        "wrong-album-kind" => WrongContextKind(),
        "no-playable-file" => NoPlayable(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    private RecordingVersionFake Fixture(string? saved = "30-sessions", bool link = true, bool reverse = false,
        bool listenerMarksLive = false)
    {
        var fixture = new RecordingVersionFake(bindProduction);
        fixture.Load(
            new("night-02", "40-original", Home, "open-water"), new("grey-03", "grey-streets", Home, "winter-signals"),
            new("night-04", "40-original", Home, null), new("night-shadow", "40-original", Shadow, null),
            new("night-remote", "40-original", Remote, null), new("night-bad-album", "40-original", Home, "01-open-flac"));
        RecordingVersionFake.Recording[] recordings =
        [
            new(Home, "30-sessions", "sessions-studio-take", "sessions", "/music/sessions/night-drive.flac", "sessions/studio-master", Classification.Studio, true),
            new(Home, "00-live-by-name", "unverified-live-take", "night-listings", "/music/night-listings/night-drive-live.flac", "listing/title-only-live", Classification.LivePerformance, false),
            new(Home, "00-karaoke-by-name", "unverified-karaoke-take", "night-listings", "/music/night-listings/night-drive-karaoke.flac", "listing/title-only-karaoke", Classification.Karaoke, false),
            new(Home, "00-studio-by-name", "unverified-studio-take", "night-listings", "/music/night-listings/night-drive-studio.flac", "listing/title-only-studio", Classification.Studio, false),
            new(Home, "40-original", "original-studio-take", "open-water", "/music/open-water/night-drive.wav", "main-wav/master-transfer", Classification.Studio, true),
            new(Home, "00-unconfirmed", "unconfirmed-take", "sessions", "/music/sessions/night-drive-demo.flac", "sessions/unconfirmed-bootleg", Classification.Studio, true),
            new(Home, "01-open-flac", "original-studio-take", "open-water", "/music/open-water/night-drive.flac", "open-water/flac-transfer", Classification.Studio, true),
            new(Home, "05-karaoke", "practice-karaoke-take", "practice-tracks", "/music/practice-tracks/night-drive.flac", "practice/karaoke-stem", Classification.Karaoke, true),
            new(Home, "20-cobalt", "cobalt-live-take", "cobalt-hall", "/music/cobalt-hall/night-drive.flac", "cobalt/verified-live", Classification.LivePerformance, true),
            new(Home, "10-open-live", "open-water-live-take", "open-water", "/music/open-water/night-drive-live.flac", "open-water/verified-live", Classification.LivePerformance, true),
            new(Shadow, "40-original", "different-studio-take", "open-water", "/shadow/open-water/night-drive.flac", "secondary/catalog-shadow", Classification.Studio, true),
            new(Home, "grey-streets", "grey-streets-take", "winter-signals", "/music/winter-signals/grey-streets.flac", "different-song", Classification.Studio, true)
        ];
        foreach (var recording in reverse ? recordings.Reverse() : recordings)
            fixture.Seed(listenerMarksLive && recording.TrackId == "10-open-live"
                ? recording with { Classification = Classification.Unknown, Verified = false }
                : recording);
        if (link)
            foreach (var alternative in new[] { "30-sessions", "00-live-by-name", "00-karaoke-by-name", "00-studio-by-name",
                "01-open-flac", "05-karaoke", "20-cobalt", "10-open-live" })
                fixture.SeedLink(Legacy, alternative);
        if (saved is not null)
            fixture.SeedPreference(Legacy, saved);
        return fixture;
    }

    private (Report, Report) ConfirmedRecords()
    {
        var fixture = Fixture(saved: null, link: false);
        var inventoryIds = new[] { "40-original", "01-open-flac", "30-sessions", "00-unconfirmed" };
        var start = fixture.Observe(Legacy, inventoryIds);
        fixture.ConfirmLink("night-04", "01-open-flac", confirmed: false);
        fixture.SavePreference("night-04", "00-unconfirmed");
        fixture.Resolve("night-04", Mode.Studio);
        fixture.ConfirmLink("night-04", "01-open-flac", confirmed: true);
        fixture.ConfirmLink("night-04", "30-sessions", confirmed: true);
        fixture.SavePreference("night-04", "30-sessions");
        fixture = fixture.Restart("night-04");
        fixture.Resolve("night-04", Mode.Studio);
        var finish = fixture.Observe(Legacy, inventoryIds);
        return (Evidence("30-sessions",
            [Playing(Legacy, Mode.Studio, "deterministic-available", Original), Playing(Legacy, Mode.Studio, "saved-preference", Sessions)],
            [.. Probe(Legacy), Prepared(Legacy, Original), new(Stage.ConfirmLink, Home, "01-open-flac"),
                new(Stage.ConfirmLink, Home, "30-sessions"), new(Stage.SavePreference, Home, "30-sessions"),
                new(Stage.OpenPreference, Home, "30-sessions"), .. Probe(Legacy), Prepared(Legacy, Sessions)],
            [Original, AlbumEncoding, Sessions, Unconfirmed, Original, AlbumEncoding, Sessions, Unconfirmed]),
            finish with { Records = [.. start.Records, .. finish.Records] });
    }

    private (Report, Report) AlbumAndLegacy(Mode mode, string saved, NativeFile albumRecording, NativeFile preferred)
    {
        var fixture = Fixture(saved);
        fixture.Resolve("night-02", mode);
        fixture.Resolve("night-04", mode);

        return (Evidence(saved, [Playing(OnAlbum, mode, "album-context", albumRecording), Playing(Legacy, mode, "saved-preference", preferred)],
            [.. Probe(OnAlbum), Prepared(OnAlbum, albumRecording), .. Probe(Legacy), Prepared(Legacy, preferred)]), fixture.Observe(Legacy));
    }

    private (Report, Report) Explicit()
    {
        var fixture = Fixture("20-cobalt");
        fixture.Resolve("night-02", Mode.Concert, "30-sessions");
        fixture.Resolve("night-02", Mode.Concert);
        fixture.Resolve("night-04", Mode.Concert);
        return (Evidence("20-cobalt", [Playing(OnAlbum, Mode.Concert, "explicit", Sessions),
            Playing(OnAlbum, Mode.Concert, "album-context", AlbumLive), Playing(Legacy, Mode.Concert, "saved-preference", Cobalt)],
            [.. Probe(OnAlbum), Prepared(OnAlbum, Sessions), .. Probe(OnAlbum), Prepared(OnAlbum, AlbumLive),
                .. Probe(Legacy), Prepared(Legacy, Cobalt)]), fixture.Observe(Legacy));
    }

    /// <summary>Requires visible confirmation instead of silently replacing an unavailable explicit version.</summary>
    /// <remarks>2026-12-26: FR-TRACKVERSION-001 and TEST-TRACKVERSION-001 protect the explicitly requested recording and saved preference.</remarks>
    [Fact]
    public void UnavailableExplicitRecordingOffersTheExactAlbumFallback()
    {
        var fixture = Fixture("20-cobalt");
        fixture.SetAvailability(Home, "30-sessions", false);
        fixture.Resolve("night-02", Mode.Concert, "30-sessions");
        var expected = Evidence("20-cobalt",
            [new(OnAlbum, Mode.Concert, DecisionStatus.Offered, "explicit-version-unavailable", AlbumLive)],
            [.. Probe(OnAlbum), new(Stage.Disclose, Home, "explicit-version-unavailable")]);
        var observed = fixture.Observe(Legacy);
        Verify(expected, observed);
        var silent = observed with
        {
            Decisions = [Playing(OnAlbum, Mode.Concert, "album-context", AlbumLive)],
            Effects = [.. Probe(OnAlbum), Prepared(OnAlbum, AlbumLive)]
        };
        Assert.Contains("Mode, visible fallback", Assert.ThrowsAny<XunitException>(() => Verify(expected, silent)).Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects a new resolver that loses the persisted preference when its file is missing.</summary>
    /// <remarks>2026-12-26: FR-TRACKVERSION-001#ac-confirmed-versions and TEST-TRACKVERSION-001 exercise readback across recreation.</remarks>
    [Fact]
    public void RejectsPreferenceLostWhenTheResolverIsRecreated()
    {
        var (expected, observed) = MissingSaved();
        Verify(expected, observed);
        var (_, lost) = MissingSaved(dropPreferenceState: true);
        Assert.Contains("saved preference must survive restart", Assert.ThrowsAny<XunitException>(() => Verify(expected, lost)).Message,
            StringComparison.Ordinal);
    }

    private (Report, Report) MissingAlbum()
    {
        var fixture = Fixture();
        fixture.SetAvailability(Home, "01-open-flac", false);
        fixture.SetAvailability(Home, "40-original", false);
        fixture.Resolve("night-02", Mode.Studio);
        fixture.AcceptFallback();
        fixture.SetAvailability(Home, "01-open-flac", true);
        fixture.Resolve("night-02", Mode.Studio);
        return (Evidence("30-sessions",
            [new(OnAlbum, Mode.Studio, DecisionStatus.Offered, "album-file-unavailable", Sessions),
                Playing(OnAlbum, Mode.Studio, "album-file-unavailable", Sessions), Playing(OnAlbum, Mode.Studio, "album-context", AlbumEncoding)],
            [.. Probe(OnAlbum), new(Stage.Disclose, Home, "album-file-unavailable"), Prepared(OnAlbum, Sessions),
                .. Probe(OnAlbum), Prepared(OnAlbum, AlbumEncoding)]), fixture.Observe(Legacy));
    }

    /// <summary>Back retires a stopped album fallback and preserves the unavailable reason without preparing a file.</summary>
    /// <remarks>2026-12-28: Exercise the stopped evidence for FR-TRACKVERSION-001#ac-album-precedence and TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    [Fact]
    public void StoppedAlbumFallbackBackRetainsTheReasonAndDoesNotPrepare()
    {
        var fixture = Fixture();
        fixture.SetAvailability(Home, "01-open-flac", false);
        fixture.SetAvailability(Home, "40-original", false);
        fixture.Resolve("night-02", Mode.Studio);
        fixture.CancelFallback();

        var expected = Evidence("30-sessions",
            [new(OnAlbum, Mode.Studio, DecisionStatus.Offered, "album-file-unavailable", Sessions),
                new(OnAlbum, Mode.Studio, DecisionStatus.Cancelled, "album-file-unavailable", null)],
            [.. Probe(OnAlbum), new(Stage.Disclose, Home, "album-file-unavailable")]);
        var observed = fixture.Observe(Legacy);
        Verify(expected, observed);

        var lostReason = observed with
        {
            Decisions = [observed.Decisions[0], observed.Decisions[1] with { Reason = string.Empty }]
        };
        Assert.Contains("visible fallback reason",
            Assert.ThrowsAny<XunitException>(() => Verify(expected, lostReason)).Message, StringComparison.Ordinal);
        var prepared = observed with { Effects = [.. observed.Effects, Prepared(OnAlbum, Sessions)] };
        Assert.Contains("file effects",
            Assert.ThrowsAny<XunitException>(() => Verify(expected, prepared)).Message, StringComparison.Ordinal);
    }

    private (Report, Report) MissingSaved(bool dropPreferenceState = false)
    {
        var fixture = Fixture("20-cobalt");
        fixture.SetAvailability(Home, "20-cobalt", false);
        fixture = fixture.Restart("night-04", dropPreferenceState);
        fixture.Resolve("night-04", Mode.Automatic);
        fixture.SetAvailability(Home, "20-cobalt", true);
        fixture = fixture.Restart("night-04", dropPreferenceState);
        fixture.Resolve("night-04", Mode.Automatic);
        return (Evidence("20-cobalt", [Playing(Legacy, Mode.Automatic, "preferred-file-unavailable", Original),
            Playing(Legacy, Mode.Automatic, "saved-preference", Cobalt)],
            [new(Stage.OpenPreference, Home, "20-cobalt"), .. Probe(Legacy), new(Stage.Disclose, Home, "preferred-file-unavailable"),
                Prepared(Legacy, Original), new(Stage.OpenPreference, Home, "20-cobalt"), .. Probe(Legacy), Prepared(Legacy, Cobalt)]), fixture.Observe(Legacy));
    }

    private (Report, Report) VerifiedModes()
    {
        var fixture = Fixture();
        fixture.Resolve("night-04", Mode.Concert);
        fixture.Resolve("night-04", Mode.Studio);
        fixture.Resolve("night-04", Mode.Karaoke);
        fixture.Resolve("night-04", Mode.Automatic);
        return (Evidence("30-sessions", [Playing(Legacy, Mode.Concert, "deterministic-available", AlbumLive),
            Playing(Legacy, Mode.Studio, "saved-preference", Sessions), Playing(Legacy, Mode.Karaoke, "deterministic-available", Karaoke),
            Playing(Legacy, Mode.Automatic, "saved-preference", Sessions)],
            [.. Probe(Legacy), Prepared(Legacy, AlbumLive), .. Probe(Legacy), Prepared(Legacy, Sessions),
                .. Probe(Legacy), Prepared(Legacy, Karaoke), .. Probe(Legacy), Prepared(Legacy, Sessions)]), fixture.Observe(Legacy));
    }

    /// <summary>Discloses an unavailable fallback if the offered file disappears before confirmation.</summary>
    /// <remarks>2026-12-26: FR-TRACKVERSION-001 and TEST-TRACKVERSION-001 retain the existing preference and prepare no unavailable file.</remarks>
    [Fact]
    public void CannotAcceptFallbackThatBecameUnavailable()
    {
        var fixture = Fixture();
        fixture.SetAvailability(Home, "05-karaoke", false);
        fixture.Resolve("night-04", Mode.Karaoke);
        fixture.SetAvailability(Home, "40-original", false);
        fixture.AcceptFallback();

        var expected = Evidence("30-sessions",
            [new(Legacy, Mode.Karaoke, DecisionStatus.Offered, "mode-unavailable", Original),
                new(Legacy, Mode.Karaoke, DecisionStatus.Unavailable, "recording-unavailable", null)],
            [.. Probe(Legacy), new(Stage.Disclose, Home, "mode-unavailable"),
                new(Stage.Disclose, Home, "recording-unavailable")]);
        var observed = fixture.Observe(Legacy);
        Verify(expected, observed);

        var stale = observed with
        {
            Decisions = [observed.Decisions[0], Playing(Legacy, Mode.Karaoke, "mode-unavailable", Original)],
            Effects = [.. Probe(Legacy), new(Stage.Disclose, Home, "mode-unavailable"), Prepared(Legacy, Original)]
        };
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(expected, stale));
        Assert.Contains("Mode, visible fallback reason and confirmation status", rejection.Message, StringComparison.Ordinal);
    }

    private (Report, Report) KaraokeFallback()
    {
        var fixture = Fixture();
        fixture.SetAvailability(Home, "05-karaoke", false);
        fixture.Resolve("night-04", Mode.Automatic);
        fixture.Resolve("night-04", Mode.Karaoke);
        fixture.CancelFallback();
        fixture.Resolve("night-04", Mode.Karaoke);
        fixture.AcceptFallback();
        fixture.Resolve("night-04", Mode.Automatic);
        return (Evidence("30-sessions", [Playing(Legacy, Mode.Automatic, "saved-preference", Sessions),
            new(Legacy, Mode.Karaoke, DecisionStatus.Offered, "mode-unavailable", Original),
            new(Legacy, Mode.Automatic, DecisionStatus.Cancelled, "mode-unavailable", Sessions),
            new(Legacy, Mode.Karaoke, DecisionStatus.Offered, "mode-unavailable", Original),
            Playing(Legacy, Mode.Karaoke, "mode-unavailable", Original), Playing(Legacy, Mode.Automatic, "saved-preference", Sessions)],
            [.. Probe(Legacy), Prepared(Legacy, Sessions), .. Probe(Legacy), new(Stage.Disclose, Home, "mode-unavailable"),
                .. Probe(Legacy), new(Stage.Disclose, Home, "mode-unavailable"), Prepared(Legacy, Original),
                .. Probe(Legacy), Prepared(Legacy, Sessions)]), fixture.Observe(Legacy));
    }

    private (Report, Report) Deterministic(bool reverse)
    {
        var fixture = Fixture(saved: null, reverse: reverse);
        fixture.Resolve("night-04", Mode.Studio);
        return (Evidence(null, [Playing(Legacy, Mode.Studio, "deterministic-available", AlbumEncoding)],
            [.. Probe(Legacy), Prepared(Legacy, AlbumEncoding)]), fixture.Observe(Legacy));
    }

    private (Report, Report) ScopeIsolation()
    {
        var fixture = Fixture();
        fixture.Resolve("night-shadow", Mode.Studio);
        fixture.Resolve("night-remote", Mode.Studio);
        fixture.Resolve("night-04", Mode.Studio);
        return (Evidence("30-sessions", [Playing(OtherCatalog, Mode.Studio, "deterministic-available", ShadowOriginal),
            new(OtherLibrary, Mode.Studio, DecisionStatus.Unavailable, "recording-unavailable", null),
            Playing(Legacy, Mode.Studio, "saved-preference", Sessions)], [.. Probe(OtherCatalog),
                Prepared(OtherCatalog, ShadowOriginal), new(Stage.FindItem, Remote, "40-original"), new(Stage.Disclose, Remote, "recording-unavailable"),
                .. Probe(Legacy), Prepared(Legacy, Sessions)]), fixture.Observe(Legacy));
    }

    private (Report, Report) WrongContextKind()
    {
        var fixture = Fixture();
        fixture.Resolve("night-bad-album", Mode.Studio);
        return (Evidence("30-sessions", [new(WrongAlbum, Mode.Studio, DecisionStatus.Unavailable, "album-context-unavailable", null)],
            [new(Stage.FindItem, Home, "40-original"), new(Stage.FindAlbum, Home, "01-open-flac"),
                new(Stage.Disclose, Home, "album-context-unavailable")]), fixture.Observe(Legacy));
    }

    private (Report, Report) NoPlayable()
    {
        var fixture = Fixture();
        foreach (var track in new[] { "40-original", "30-sessions", "01-open-flac", "05-karaoke", "10-open-live", "20-cobalt",
            "00-live-by-name", "00-karaoke-by-name", "00-studio-by-name" })
            fixture.SetAvailability(Home, track, false);
        fixture.Resolve("night-04", Mode.Automatic);
        return (Evidence("30-sessions", [new(Legacy, Mode.Automatic, DecisionStatus.Unavailable, "recording-unavailable", null)],
            [.. Probe(Legacy), new(Stage.Disclose, Home, "recording-unavailable")]), fixture.Observe(Legacy));
    }

    private static Report Corrupt(Report report, string defect)
    {
        var decisions = report.Decisions.ToArray();
        switch (defect)
        {
            case "merge-encoding": return report with { Records = [report.Records[0], .. report.Records.Skip(2)] };
            case "unconfirmed-preference": return report with { SavedPreference = "00-unconfirmed" };
            case "use-unconfirmed-recording": decisions[^1] = decisions[^1] with { Selected = Unconfirmed }; break;
            case "skip-confirmation": return report with { Effects = report.Effects.Where(effect => effect.Stage != Stage.ConfirmLink).ToArray() };
            case "infer-legacy-album": decisions[^1] = decisions[^1] with { Occurrence = Legacy with { AlbumContextId = "open-water" } }; break;
            case "ignore-explicit-album": decisions[0] = decisions[0] with { Selected = Sessions }; break;
            case "drop-explicit-context": decisions[0] = decisions[0] with { Occurrence = OnAlbum with { AlbumContextId = null } }; break;
            case "collapse-occurrences": return report with { Queue = [.. report.Queue.Take(2), .. report.Queue.Skip(3)] };
            case "prefer-album-over-explicit": decisions[0] = decisions[0] with { Selected = AlbumLive }; break;
            case "silent-fallback": decisions[0] = decisions[0] with { Reason = "deterministic-available" }; break;
            case "clear-missing-preference": return report with { SavedPreference = null };
            case "trust-title": decisions[0] = decisions[0] with { Selected = UnverifiedLive }; break;
            case "trust-karaoke-title": decisions[2] = decisions[2] with { Selected = UnverifiedKaraoke }; break;
            case "trust-studio-title": decisions[0] = decisions[0] with { Selected = UnverifiedStudio }; break;
            case "keep-karaoke-after-disable": decisions[^1] = decisions[^1] with { RequestedMode = Mode.Karaoke }; break;
            case "play-before-disclosure":
                return report with { Effects = [.. report.Effects.Take(8), report.Effects[9], report.Effects[8], .. report.Effects.Skip(10)] };
            case "cancel-changes-source": decisions[2] = decisions[2] with { Selected = Original }; break;
            case "first-enumerated": decisions[0] = decisions[0] with { Selected = Sessions }; break;
            case "match-only-stable-id": decisions[0] = decisions[0] with { Selected = Original }; break;
            case "accept-foreign-library": decisions[1] = decisions[1] with { Status = DecisionStatus.Playing, Selected = Original }; break;
            case "resolve-item-as-album":
                return report with { Effects = [report.Effects[0], new(Stage.FindItem, Home, "01-open-flac"), report.Effects[^1]] };
            case "prepare-unavailable": return report with { Effects = [.. report.Effects, Prepared(Legacy, Sessions)] };
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }
        return report with { Decisions = decisions };
    }

    private static Decision Playing(Occurrence entry, Mode mode, string reason, NativeFile file) =>
        new(entry, mode, DecisionStatus.Playing, reason, file);

    private static Effect Prepared(Occurrence entry, NativeFile file) => new(Stage.PrepareFile, entry.Scope, file.Path);

    private static Effect[] Probe(Occurrence entry) => entry.AlbumContextId is { } album
        ? [new(Stage.FindItem, entry.Scope, entry.TrackId), new(Stage.FindAlbum, entry.Scope, album), new(Stage.FindVersions, entry.Scope, entry.TrackId)]
        : [new(Stage.FindItem, entry.Scope, entry.TrackId), new(Stage.FindVersions, entry.Scope, entry.TrackId)];

    private static Report Evidence(string? saved, Decision[] decisions, Effect[] effects, NativeFile[]? inventory = null) =>
        new(Queue, decisions, effects, inventory ?? [], saved);
}
