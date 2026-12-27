using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the agreement and occurrence used to play one exact recording from a Direct catalog.</summary>
/// <remarks>2026-12-27: Prove scoped file selection before binding FR-TRACKVERSION-001#ac-album-precedence,
/// TR-TRACKVERSION-ARCH-001#ac-contract, and TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
public sealed class DirectRecordingPlaybackTests
{
    /// <summary>Checks the complete scripted successful journey before it is bound to the real dispatcher.</summary>
    [Fact]
    public void DirectVersionRetainsOccurrenceAndAgreementWithScriptedReceipts()
    {
        var setup = new Scenario();
        Verify(setup, ScriptedJourney(setup, null));
    }

    /// <summary>Rejects incorrect scripted responses with the assertions used to verify the successful journey.</summary>
    [Theory]
    [InlineData("foreign-agreement", "Media agreement")]
    [InlineData("wrong-recording", "Selected recording")]
    [InlineData("wrong-file", "Prepared file")]
    [InlineData("replace-occurrence", "Original occurrence")]
    [InlineData("collapse-queue", "Original queue order")]
    [InlineData("wrong-transport-owner", "Scoped transport")]
    [InlineData("play-unavailable", "Unavailable file")]
    public void DirectVersionRejectsWrongScriptedReceipts(string fault, string rejection)
    {
        var setup = new Scenario();
        var error = Assert.ThrowsAny<XunitException>(() => Verify(setup, ScriptedJourney(setup, fault)));
        Assert.Contains(rejection, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Checks the selected file and owner's observable effects while the logical queue stays intact.</summary>
    internal static void Verify(Scenario setup, Observation observed)
    {
        Assert.True(observed.MediaAgreement == setup.Owner, "Media agreement must be the selected Direct agreement.");
        Assert.True(observed.SelectedRecording == setup.Alternate, "Selected recording must be the exact alternate native item.");
        Assert.True(observed.PreparedFile == setup.AlternateFile, "Prepared file must be the verified alternate file.");
        Assert.True(observed.ActiveEntry == setup.Second.EntryId && observed.LogicalTrack == setup.Second.TrackId,
            "Original occurrence and logical track must survive alternate playback.");
        Assert.True(observed.Queue.SequenceEqual([setup.First, setup.Second]), "Original queue order and both occurrences must survive.");
        Assert.True(observed.OwnerCanPause && !observed.ForeignCanPause, "Scoped transport must remain owned by the selected Direct agreement.");
        Assert.True(observed.PreparationsAfterFileUnavailable == 1 && observed.UnavailableDisclosed,
            "Unavailable file must be disclosed without another deck preparation.");
    }

    /// <summary>Supplies independent contract-derived observations, including deliberate wrong effects.</summary>
    private static Observation ScriptedJourney(Scenario setup, string? fault) => fault switch
    {
        "foreign-agreement" => ScriptedJourney(setup, null) with { MediaAgreement = setup.Foreign },
        "wrong-recording" => ScriptedJourney(setup, null) with { SelectedRecording = setup.First.TrackId },
        "wrong-file" => ScriptedJourney(setup, null) with { PreparedFile = "private-copy.wav" },
        "replace-occurrence" => ScriptedJourney(setup, null) with { ActiveEntry = setup.First.EntryId },
        "collapse-queue" => ScriptedJourney(setup, null) with { Queue = [setup.Second] },
        "wrong-transport-owner" => ScriptedJourney(setup, null) with { ForeignCanPause = true },
        "play-unavailable" => ScriptedJourney(setup, null) with { PreparationsAfterFileUnavailable = 2 },
        null => new(setup.Owner, setup.Alternate, "verified-alternate.wav", setup.Second.EntryId, setup.First.TrackId,
            [setup.First, setup.Second], true, false, 1, true),
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    /// <summary>Creates two occurrences of the same native item and two distinct agreement identities.</summary>
    internal sealed class Scenario
    {
        /// <summary>Creates a model for either scripted or production-driven receipts.</summary>
        internal Scenario()
        {
            var original = Guid.NewGuid();
            First = new(Guid.NewGuid(), original);
            Second = new(Guid.NewGuid(), original, Guid.NewGuid());
        }

        internal DirectPeerCatalogTarget Owner { get; init; } = new(Guid.NewGuid(), Guid.NewGuid());
        internal DirectPeerCatalogTarget Foreign { get; init; } = new(Guid.NewGuid(), Guid.NewGuid());
        internal Guid Alternate { get; init; } = Guid.NewGuid();
        internal string AlternateFile { get; init; } = "verified-alternate.wav";
        internal QueueEntry First { get; init; }
        internal QueueEntry Second { get; init; }
    }

    /// <summary>Records observed media, queue, transport authority, and unavailable-file effects.</summary>
    internal sealed record Observation(DirectPeerCatalogTarget MediaAgreement, Guid SelectedRecording, string PreparedFile,
        Guid ActiveEntry, Guid LogicalTrack, IReadOnlyList<QueueEntry> Queue, bool OwnerCanPause, bool ForeignCanPause,
        int PreparationsAfterFileUnavailable, bool UnavailableDisclosed);
}
