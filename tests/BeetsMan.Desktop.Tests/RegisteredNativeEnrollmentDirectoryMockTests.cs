using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Specifies the Registered native enrollment directory before binding the authenticated Host contract.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment requires exact parties, full terms and both owning approvals.</remarks>
public sealed class RegisteredNativeEnrollmentDirectoryMockTests
{
    private static readonly Guid Library = Guid.Parse("517a2e9c-75c2-42c1-9a9b-221bf564d8ab");
    private static readonly Guid OtherLibrary = Guid.Parse("4b6f50d9-2c5b-4966-ad3a-94db230970ec");
    private static readonly Actor Desktop = new(Library, Guid.Parse("abe672bf-366d-4146-8f2b-eea33db30014"), Role.Desktop, false, true);
    private static readonly Actor Operator = new(Library, Guid.Parse("7d7cecf3-b6bd-4f3e-83e8-094aea581e29"), Role.Operator, true, true);
    private static readonly Actor OtherDesktop = new(Library, Guid.Parse("bbc1d1a7-a148-41c2-8df1-d17ab383a144"), Role.Desktop, false, true);
    private static readonly Actor OtherOperator = new(Library, Guid.Parse("61fe604c-d514-43b6-85b1-55906a5f6120"), Role.Operator, true, true);
    private static readonly Guid NewOffer = Guid.Parse("00000000-0000-4000-8000-000000000001");
    private static readonly Guid PriorOffer = Guid.Parse("00000000-0000-4000-8000-000000000002");
    private static readonly Guid SeparateOffer = Guid.Parse("00000000-0000-4000-8000-000000000003");
    private static readonly Guid ForeignOffer = Guid.Parse("00000000-0000-4000-8000-000000000004");

    [Theory]
    [InlineData("desktop", "valid", null)]
    [InlineData("operator", "valid", null)]
    [InlineData("other operator", "valid", null)]
    [InlineData("operator without management", "valid", null)]
    [InlineData("revoked desktop", "valid", null)]
    [InlineData("desktop", "other desktop", "exact agreement IDs")]
    [InlineData("desktop", "other actor reply", "authenticated actor")]
    [InlineData("operator", "other operator's offer", "exact agreement IDs")]
    [InlineData("operator", "foreign library", "exact agreement IDs")]
    [InlineData("operator without management", "grant", "management required")]
    [InlineData("revoked desktop", "grant", "management required")]
    [InlineData("desktop", "approve one role early", "approval state")]
    [InlineData("desktop", "hide revoked result", "exact agreement IDs")]
    [InlineData("desktop", "narrow terms", "full writable terms")]
    [InlineData("operator", "baseline available", "desktop-only baseline")]
    public void DirectoryFindsOnlyExactOwningReviews(string actorKind, string fault, string? rejected)
    {
        var actor = ChooseActor(actorKind);
        var owning = new DirectoryFixture();
        var actual = owning.Read(actor, fault);
        if (rejected is null)
            AssertDirectory(actorKind, actor, actual);
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(() => AssertDirectory(actorKind, actor, actual)).Message, StringComparison.Ordinal);
    }

    private static Actor ChooseActor(string actorKind) => actorKind switch
    {
        "desktop" => Desktop,
        "operator" => Operator,
        "other operator" => OtherOperator,
        "operator without management" => Operator with { Managing = false },
        "revoked desktop" => Desktop with { Active = false },
        _ => throw new ArgumentException("Unknown mock actor.", nameof(actorKind))
    };

    private static void AssertDirectory(string actorKind, Actor actor, DirectoryView? actual)
    {
        if (actorKind is "operator without management" or "revoked desktop")
        {
            Assert.True(actual is null, "Active credentials and management required.");
            return;
        }

        Assert.True(actual is not null && (actual.Library, actual.Actor, actual.Role) == (Library, actor.Id, actor.Role), "The authenticated actor owns the response.");
        Guid[] expected = actorKind == "other operator" ? new[] { SeparateOffer } : [NewOffer, PriorOffer];
        Assert.True(actual!.Rows.Select(row => row.AgreementId).SequenceEqual(expected), "Only the exact agreement IDs for this actor are visible.");
        Assert.All(actual.Rows, row => Assert.True(row.Library == Library && row.Writable && row.AllAudio, "Review the full writable terms in this library."));
        (State, bool, bool)[] expectedStates = actorKind == "other operator" ? new[] { (State.Pending, false, false) } :
            [(State.Pending, false, true), (State.Revoked, true, true)];
        Assert.True(actual.Rows.Select(row => (row.State, row.DesktopApproved, row.OperatorApproved)).SequenceEqual(expectedStates),
            "The displayed approval state must match its current owning receipt.");
        Assert.False(actual.BaselineCanStart, "A pending Desktop needs both approvals and a desktop-only baseline authorization.");
    }

    private sealed class DirectoryFixture
    {
        private readonly Agreement[] rows =
        [
            new(NewOffer, Library, Desktop.Id, Operator.Id, true, true, State.Pending, false, true),
            new(PriorOffer, Library, Desktop.Id, Operator.Id, true, true, State.Revoked, true, true),
            new(SeparateOffer, Library, OtherDesktop.Id, OtherOperator.Id, true, true, State.Pending, false, false),
            new(ForeignOffer, OtherLibrary, Desktop.Id, Operator.Id, true, true, State.Pending, false, true)
        ];

        internal DirectoryView? Read(Actor actor, string fault)
        {
            if ((!actor.Active || actor.Role == Role.Operator && !actor.Managing) && fault != "grant")
                return null;
            var approved = rows.Where(row => row.Library == actor.Library &&
                (actor.Role == Role.Desktop ? row.Desktop == actor.Id : row.Operator == actor.Id)).ToArray();
            Agreement[] visible = fault switch
            {
                "other desktop" or "other operator's offer" => [.. approved, rows[2]],
                "foreign library" => [.. approved, rows[3]],
                "approve one role early" => [approved[0] with { State = State.Active }, .. approved.Skip(1)],
                "hide revoked result" => approved.Where(row => row.State != State.Revoked).ToArray(),
                "narrow terms" => [approved[0] with { AllAudio = false }, .. approved.Skip(1)],
                _ => approved
            };
            return new(actor.Library, fault == "other actor reply" ? OtherDesktop.Id : actor.Id, actor.Role, visible,
                fault == "baseline available");
        }
    }

    private enum Role { Desktop, Operator }
    private enum State { Pending, Active, Revoked }
    private sealed record Actor(Guid Library, Guid Id, Role Role, bool Managing, bool Active);
    private sealed record Agreement(Guid AgreementId, Guid Library, Guid Desktop, Guid Operator, bool Writable, bool AllAudio, State State,
        bool DesktopApproved, bool OperatorApproved);
    private sealed record DirectoryView(Guid Library, Guid Actor, Role Role, Agreement[] Rows, bool BaselineCanStart);
}
