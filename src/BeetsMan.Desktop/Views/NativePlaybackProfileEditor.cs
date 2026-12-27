using System.Collections.Immutable;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Edits a named, reusable ten-band playback profile without assigning it.</summary>
/// <remarks>2026-12-27: Keep profile creation and assignment independent under FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
internal sealed class NativePlaybackProfileEditor
{
    private readonly NativeTrackDetailsViewModel model;
    private readonly TextBlock heading = new() { FontWeight = FontWeight.SemiBold };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox name = new();
    private readonly TextBox preamp = new();
    private readonly ImmutableArray<NumericUpDown> bands;
    private NativePlaybackProfile? original;

    /// <summary>Creates the reusable curve editor inside the existing Track Details surface.</summary>
    internal NativePlaybackProfileEditor(NativeTrackDetailsViewModel model)
    {
        this.model = model;
        AutomationProperties.SetAutomationId(name, "TrackDetails.EqProfile.Name");
        AutomationProperties.SetAutomationId(preamp, "TrackDetails.EqProfile.Preamp");
        var controls = ImmutableArray.CreateBuilder<NumericUpDown>(BuiltInPlaybackProfiles.BandCenters.Length);
        var adjustments = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 8);
        foreach (var (frequency, index) in BuiltInPlaybackProfiles.BandCenters.Select((value, index) => (value, index)))
        {
            var label = $"{frequency.ToString("G", CultureInfo.CurrentCulture)} Hz";
            var gain = new NumericUpDown { Minimum = -12, Maximum = 12, Increment = 0.5m, MinWidth = 104 };
            AutomationProperties.SetAutomationId(gain, $"TrackDetails.EqProfile.Band.{index.ToString(CultureInfo.InvariantCulture)}");
            AutomationProperties.SetName(gain, $"{label} gain in dB");
            controls.Add(gain);
            adjustments.Children.Add(new StackPanel { Children = { new TextBlock { Text = label }, gain } });
        }
        bands = controls.MoveToImmutable();

        var save = new Button { Content = "Save profile" };
        AutomationProperties.SetAutomationId(save, "TrackDetails.EqProfile.Save");
        save.Click += async (_, _) => await SaveAsync();
        var cancel = new Button { Content = "Cancel" };
        AutomationProperties.SetAutomationId(cancel, "TrackDetails.EqProfile.Cancel");
        cancel.Click += (_, _) => Close();

        Pane = new StackPanel
        {
            IsVisible = false,
            Children =
            {
                heading, WorkspaceChrome.SettingCard("Profile name", "TrackDetails.EqProfile.NameCard", name),
                WorkspaceChrome.SettingCard("Preamp (dB)", "TrackDetails.EqProfile.PreampCard", preamp),
                adjustments, new WrapPanel { Children = { save, cancel } }.WithSpacing(itemGap: 8, lineGap: 6), feedback
            }
        }.WithSpacing(gap: 8);
    }

    /// <summary>Gets the compact profile editing panel.</summary>
    internal Control Pane { get; }

    /// <summary>Opens a flat new curve or the exact revision of an existing custom curve.</summary>
    internal void Open(NativePlaybackProfile? profile)
    {
        original = profile ?? new(Guid.NewGuid(), 0, "", [.. BuiltInPlaybackProfiles.BandCenters.Select(frequency => new PlaybackProfileBand(frequency, 0))],
            0, PlaybackProfileKind.Custom);
        heading.Text = profile is null ? "New EQ profile" : "Edit EQ profile";
        name.Text = original.Name;
        preamp.Text = original.PreampDb.ToString("G", CultureInfo.CurrentCulture);
        for (var index = 0; index < bands.Length; index++)
            bands[index].Value = (decimal)original.Gains[index].GainDb;
        feedback.Text = null;
        Pane.IsVisible = true;
        name.Focus();
    }

    /// <summary>Dismisses the editor and discards its unsaved form values.</summary>
    internal void Close()
    {
        original = null;
        Pane.IsVisible = false;
    }

    /// <summary>Submits the reviewed curve without replacing any currently selected assignment.</summary>
    private async Task SaveAsync()
    {
        if (original is not { } draft)
            return;
        if (string.IsNullOrWhiteSpace(name.Text) || !double.TryParse(preamp.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var decibels) ||
            !double.IsFinite(decibels) || bands.Any(band => band.Value is null))
        {
            feedback.Text = "Enter a profile name and valid gain values.";
            return;
        }

        var nameToSave = name.Text.Trim();
        var gains = draft.Gains.Select((band, index) => band with { GainDb = (double)bands[index].Value!.Value }).ToImmutableArray();
        await model.SaveReusableProfileCommand.ExecuteAsync(draft with { Name = nameToSave, PreampDb = decibels, Gains = gains });
        if (original == draft && model.Failure is null && model.Snapshot?.Profiles.Any(profile => profile.ProfileId == draft.ProfileId &&
            profile.Name == nameToSave && profile.PreampDb == decibels && profile.Gains.SequenceEqual(gains)) == true)
            Close();
    }
}
