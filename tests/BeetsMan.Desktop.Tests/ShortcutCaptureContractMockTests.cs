using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the shortcut capture and responsive Settings observations before binding the desktop actions.</summary>
/// <remarks>2026-12-04: Cover TEST-DESKTOPNAV-001, FR-DESKTOPNAV-001#ac-discoverable-assignment and ac-capture-owns-keys, and the applied TEST-SETTINGS-002 card criteria.</remarks>
public sealed class ShortcutCaptureContractMockTests
{
    private const string OpenLibrary = "Open Library";
    private const string FocusSearch = "Focus search";
    private const string PlayPause = "Play or pause";
    private const string Original = "Ctrl+L";
    private const string Replacement = "Ctrl+Shift+L";

    /// <summary>Exercises save, cancellation, conflict, and OS denial with app gestures before and after capture.</summary>
    /// <remarks>2026-12-04: Verify both rows and exclusive keyboard ownership for FR-DESKTOPNAV-001.</remarks>
    [Theory]
    [InlineData("Save")]
    [InlineData("Cancel")]
    [InlineData("Conflict")]
    [InlineData("Denied")]
    public void ShortcutCaptureOwnsInput(string resolution) => VerifyCapture(new CaptureFixture(), resolution);

    /// <summary>Opens the selected second shortcut in capture and exercises its own save or cancel path.</summary>
    /// <remarks>2026-12-04: Prove row-specific Assign visibility and focus for FR-DESKTOPNAV-001#ac-discoverable-assignment.</remarks>
    [Theory]
    [InlineData(1280, true)]
    [InlineData(700, false)]
    public void ShortcutAssignFollowsSelectedRow(int width, bool save) => VerifySecondRow(new CaptureFixture(), width, save);

    /// <summary>Rejects an Assign action that exists only for Open Library or always opens it.</summary>
    /// <remarks>2026-12-04: Pin distinct second-row negative controls for TEST-DESKTOPNAV-001.</remarks>
    [Theory]
    [InlineData("AssignAlwaysOpensLibrary", "open Focus search")]
    [InlineData("AssignOnlyLibraryVisible", "visible Assign for Focus search")]
    public void SecondRowRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifySecondRow(new CaptureFixture(defect), 700, true));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Checks that the same assertions detect unsafe focus, dispatch, and assignment outcomes.</summary>
    /// <remarks>2026-12-04: Verify capture ownership and recovery controls for TEST-DESKTOPNAV-001.</remarks>
    [Theory]
    [InlineData("WrongRow", "Save", "Assign must open on the selected row")]
    [InlineData("NoFocus", "Save", "Assign must open on the selected row")]
    [InlineData("LeakOrdinary", "Save", "capture must keep both ordinary and modified gestures")]
    [InlineData("LeakModified", "Conflict", "capture must keep both ordinary and modified gestures")]
    [InlineData("ApplyEarly", "Save", "must leave the existing binding in place until Save")]
    [InlineData("ReplaceOnCancel", "Cancel", "Cancel must restore the accepted binding")]
    [InlineData("AcceptConflict", "Conflict", "rejected assignment must preserve both accepted mappings")]
    [InlineData("AcceptDenial", "Denied", "rejected assignment must preserve both accepted mappings")]
    [InlineData("DoNotResume", "Save", "ordinary and modified shortcuts must resume")]
    public void CaptureRejectsWrongFixture(string defect, string resolution, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyCapture(new CaptureFixture(defect), resolution));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Exercises the changed shortcut card at the four planned viewport widths in both themes and connection states.</summary>
    /// <remarks>2026-12-04: Verify row ownership, reachability, focus, and retained binding under the TEST-SETTINGS-002 responsive checks.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AdaptiveSettingsRetainsChangedCardValues(bool dark, bool connected)
    {
        foreach (var density in new[] { "Minimal", "Normal", "Spacious" })
            VerifyAdaptive(new CaptureFixture(), dark, connected, density);
    }

    /// <summary>Rejects an action that clips, detaches, or drops accepted state on a compact Settings surface.</summary>
    /// <remarks>2026-12-04: Verify independent compact-card negative controls for TEST-SETTINGS-002.</remarks>
    [Theory]
    [InlineData("ClipCompact", "complete Assign target")]
    [InlineData("DetachAssign", "owning shortcut row")]
    [InlineData("LoseAcceptedOnResize", "accepted shortcut must survive resize")]
    public void AdaptiveSettingsRejectsWrongFixture(string defect, string expected)
    {
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyAdaptive(new CaptureFixture(defect), true, true, "Spacious"));
        Assert.Contains(expected, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Runs the same keyboard and write assertions on whichever shortcut surface supplies observations.</summary>
    internal static void VerifyCapture(ICaptureObservation surface, string resolution)
    {
        surface.Press("Space");
        surface.Press("Ctrl+F");
        Assert.Equal(new[] { PlayPause, FocusSearch }, surface.Dispatched);

        surface.SelectRow(OpenLibrary);
        surface.AssignSelected();
        var opened = surface.Capture();
        Assert.True(opened is { Action: OpenLibrary, KeyboardFocused: true, Current: Original },
            "Assign must open on the selected row with keyboard focus and the accepted shortcut.");
        surface.Press("Space");
        Assert.Equal("Space", surface.Capture()?.Draft);
        var gesture = resolution is "Conflict" ? "Ctrl+F" : Replacement;
        surface.Press(gesture);
        Assert.Equal(gesture, surface.Capture()?.Draft);
        Assert.True(surface.Dispatched.SequenceEqual([PlayPause, FocusSearch], StringComparer.Ordinal), "The capture must keep both ordinary and modified gestures.");
        Assert.True(surface.Binding(OpenLibrary) is Original && surface.SaveAttempts.Count == 0,
            "Capture must leave the existing binding in place until Save.");

        if (resolution is "Cancel")
        {
            surface.Cancel();
            Assert.True(surface.Binding(OpenLibrary) is Original && surface.SaveAttempts.Count == 0,
                "Cancel must restore the accepted binding without a write.");
        }
        else
        {
            var denial = resolution switch { "Conflict" => "assigned", "Denied" => "denied", _ => null };
            surface.Save(denial);
            Assert.Equal(new Assignment(OpenLibrary, gesture), Assert.Single(surface.SaveAttempts));
            if (denial is null)
                Assert.Equal(Replacement, surface.Binding(OpenLibrary));
            else
            {
                Assert.True(surface.Binding(OpenLibrary) is Original && surface.Binding(FocusSearch) is "Ctrl+F",
                    "A rejected assignment must preserve both accepted mappings.");
                Assert.Equal(denial, surface.Capture()?.Feedback);
                surface.Cancel();
            }
        }

        Assert.Null(surface.Capture());
        surface.Press("Space");
        surface.Press("Ctrl+F");
        surface.Press(resolution is "Save" ? Replacement : Original);
        Assert.True(surface.Dispatched.SequenceEqual([PlayPause, FocusSearch, PlayPause, FocusSearch, OpenLibrary], StringComparer.Ordinal),
            "The ordinary and modified shortcuts must resume after capture closes.");
    }

    internal static void VerifySecondRow(ICaptureObservation surface, int width, bool save)
    {
        const string replacement = "Ctrl+Shift+F";
        surface.ShowSettings(width, false, false, "Normal");
        surface.SelectRow(OpenLibrary);
        Assert.Equal(OpenLibrary, surface.ReadCard().AssignOwner);

        surface.SelectRow(FocusSearch);
        var row = surface.ReadCard();
        Assert.True(row is { Selected: FocusSearch, AssignOwner: FocusSearch, Binding: "Ctrl+F", AssignWidth: > 0 } &&
            row.VisibleAssignWidth == row.AssignWidth, "The selected row must have a visible Assign for Focus search.");
        surface.AssignSelected();
        Assert.True(surface.Capture() is { Action: FocusSearch, Current: "Ctrl+F", KeyboardFocused: true },
            "Assign must open Focus search capture with its own accepted binding.");
        surface.Press(replacement);
        Assert.Equal(replacement, surface.Capture()?.Draft);
        Assert.Equal("Ctrl+F", surface.Binding(FocusSearch));
        if (save)
        {
            surface.Save(null);
            Assert.Equal(new Assignment(FocusSearch, replacement), Assert.Single(surface.SaveAttempts));
            Assert.Equal(replacement, surface.Binding(FocusSearch));
        }
        else
        {
            surface.Cancel();
            Assert.Empty(surface.SaveAttempts);
            Assert.Equal("Ctrl+F", surface.Binding(FocusSearch));
        }
        Assert.Null(surface.Capture());
        Assert.Equal(Original, surface.Binding(OpenLibrary));
        Assert.Equal(FocusSearch, surface.ReadCard().Selected);
    }

    /// <summary>Verifies the approved shortcut card retains its action, value, theme, and spacing across resize.</summary>
    internal static void VerifyAdaptive(ICaptureObservation surface, bool dark, bool connected, string density)
    {
        surface.ShowSettings(1280, dark, connected, density);
        surface.SelectRow(OpenLibrary);
        surface.AssignSelected();
        surface.Press(Replacement);
        surface.Save(null);

        foreach (var width in new[] { 1008, 1007, 700, 1280 })
        {
            surface.ShowSettings(width, dark, connected, density);
            var card = surface.ReadCard();
            Assert.True(card is { Selected: OpenLibrary, AssignOwner: OpenLibrary },
                "Assign must remain on its owning shortcut row.");
            Assert.True(card.AssignWidth > 0 && card.VisibleAssignWidth == card.AssignWidth,
                "The complete Assign target must be reachable in the active layout.");
            Assert.True(card.Binding is Replacement, "The accepted shortcut must survive resize.");
            Assert.Equal(width < 1008, card.Compact);
            Assert.Equal(dark, card.Dark);
            Assert.Equal(connected, card.Connected);
            Assert.Equal(density switch { "Minimal" => 12, "Spacious" => 20, _ => 16 }, card.CardPadding);
            surface.AssignSelected();
            Assert.True(surface.Capture() is { Action: OpenLibrary, KeyboardFocused: true, Current: Replacement });
            surface.Cancel();
        }
        Assert.Single(surface.SaveAttempts);
    }

    /// <summary>Supplies observations of the same commands and rendered state later bound to the desktop.</summary>
    internal interface ICaptureObservation
    {
        IReadOnlyList<string> Dispatched { get; }
        IReadOnlyList<Assignment> SaveAttempts { get; }
        void ShowSettings(int width, bool dark, bool connected, string density);
        Card ReadCard();
        void SelectRow(string action);
        void AssignSelected();
        void Press(string gesture);
        void Save(string? rejection);
        void Cancel();
        string Binding(string action);
        CaptureState? Capture();
    }

    internal sealed record Assignment(string Action, string Gesture);
    internal sealed record CaptureState(string Action, bool KeyboardFocused, string Current, string? Draft = null, string? Feedback = null);
    internal sealed record Card(string Selected, string? AssignOwner, string Binding, bool Compact, bool Dark, bool Connected,
        int CardPadding, int AssignWidth, int VisibleAssignWidth);

    private sealed class CaptureFixture(string? defect = null) : ICaptureObservation
    {
        private readonly Dictionary<string, string> bindings = new(StringComparer.Ordinal)
            { [OpenLibrary] = Original, [FocusSearch] = "Ctrl+F", [PlayPause] = "Space" };
        private readonly List<string> dispatches = [];
        private readonly List<Assignment> attempts = [];
        private CaptureState? capture;
        private string selected = OpenLibrary;
        private bool compact;
        private bool dark;
        private bool connected;
        private int padding = 16;
        private bool assignmentFinished;

        public IReadOnlyList<string> Dispatched => dispatches;
        public IReadOnlyList<Assignment> SaveAttempts => attempts;

        public void ShowSettings(int width, bool dark, bool connected, string density)
        {
            compact = width < 1008;
            this.dark = dark;
            this.connected = connected;
            padding = density switch { "Minimal" => 12, "Spacious" => 20, _ => 16 };
        }

        public Card ReadCard()
        {
            var owner = defect is "AssignOnlyLibraryVisible" && selected is not OpenLibrary ? null :
                compact && defect is "DetachAssign" ? FocusSearch : selected;
            var width = owner is null ? 0 : 64;
            return new(selected, owner, compact && defect is "LoseAcceptedOnResize" ? Original : Binding(selected),
                compact, dark, connected, padding, width, compact && defect is "ClipCompact" ? 43 : width);
        }

        public void SelectRow(string action) => selected = action;

        public void AssignSelected()
        {
            var target = defect switch
            {
                "WrongRow" => FocusSearch,
                "AssignAlwaysOpensLibrary" => OpenLibrary,
                _ => selected
            };
            capture = new(target, defect is not "NoFocus", Binding(target));
        }

        public void Press(string gesture)
        {
            if (capture is { } current)
            {
                capture = current with { Draft = gesture, Feedback = null };
                if (defect is "ApplyEarly")
                    bindings[current.Action] = gesture;
                var leakingDefect = gesture.Contains('+', StringComparison.Ordinal) ? "LeakModified" : "LeakOrdinary";
                if (!string.Equals(defect, leakingDefect, StringComparison.Ordinal))
                    return;
            }

            if (assignmentFinished && defect is "DoNotResume")
                return;
            foreach (var (action, binding) in bindings)
            {
                if (string.Equals(binding, gesture, StringComparison.Ordinal))
                    dispatches.Add(action);
            }
        }

        public void Save(string? rejection)
        {
            var draft = capture ?? throw new InvalidOperationException("Capture is closed.");
            var gesture = draft.Draft ?? throw new InvalidOperationException("No replacement gesture entered.");
            attempts.Add(new(draft.Action, gesture));
            if (rejection is null || rejection is "assigned" && defect is "AcceptConflict" || rejection is "denied" && defect is "AcceptDenial")
            {
                bindings[draft.Action] = gesture;
                capture = null;
                assignmentFinished = true;
            }
            else
                capture = draft with { Feedback = rejection };
        }

        public void Cancel()
        {
            if (defect is "ReplaceOnCancel" && capture is { Draft: { } gesture } current)
                bindings[current.Action] = gesture;
            capture = null;
            assignmentFinished = true;
        }

        public string Binding(string action) => bindings[action];
        public CaptureState? Capture() => capture;
    }
}
