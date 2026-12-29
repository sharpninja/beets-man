using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Testing;
using Xunit;
using static BeetsMan.Testing.TrackDetailsSaveAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the mounted Track Details observations catch wrong writes and underlying player mutations.</summary>
/// <remarks>2026-12-29: Mock TEST-PLAYBACKPROFILE-001#ac-mounted-direct-write-denial and ac-mounted-playback-reload-save.</remarks>
public sealed class TrackDetailsSaveMockTests
{
    private static readonly Player Paused = new(new Guid(1, 0, 0, new byte[8]), new Guid(2, 0, 0, new byte[8]),
        TransportStatus.Paused, TimeSpan.FromSeconds(1), 2);

    /// <summary>Accepts each expected owner and player state and rejects a defect at the same observation point.</summary>
    [Theory]
    [InlineData("denied-save", "occurrence")]
    [InlineData("denied-reopen", "publication")]
    [InlineData("first-save", "native-revision")]
    [InlineData("first-save", "recording")]
    [InlineData("reload", "option-revision")]
    [InlineData("reload", "transport")]
    [InlineData("retry", "publication")]
    [InlineData("retry", "position")]
    [InlineData("retry", "status")]
    public void RejectsWrongPlayerOrOwnerObservation(string stage, string defect)
    {
        var expected = stage switch
        {
            "denied-save" or "denied-reopen" => new Owners(7, 0, 4, TimeSpan.FromSeconds(1).Ticks),
            "first-save" or "reload" => new Owners(8, 1, 4, TimeSpan.FromMilliseconds(500).Ticks),
            "retry" => new Owners(8, 1, 5, TimeSpan.FromSeconds(1).Ticks),
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
        Verify(Paused, Paused, expected, expected);
        var player = defect switch
        {
            "occurrence" => Paused with { Occurrence = Paused.Recording },
            "recording" => Paused with { Recording = Paused.Occurrence },
            "transport" => Paused with { TransportCalls = Paused.TransportCalls + 1 },
            "position" => Paused with { Position = Paused.Position + TimeSpan.FromSeconds(1) },
            "status" => Paused with { Status = TransportStatus.Playing },
            _ => Paused
        };
        var owners = defect switch
        {
            "publication" => expected with { NativePublications = expected.NativePublications + 1 },
            "native-revision" => expected with { NativeRevision = expected.NativeRevision + 1 },
            "option-revision" => expected with { OptionsRevision = expected.OptionsRevision + 1 },
            _ => expected
        };
        Assert.NotNull(Record.Exception(() => Verify(Paused, player, expected, owners)));
    }
}
