using System.Collections.Immutable;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Edits the ten-band master equalizer and its independent bypass for the current playback session.</summary>
/// <remarks>2026-11-26: Bind SCR15 and STB04 to FR-PLAYER-001#ac-mix, applying band changes as the sliders move.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class EqualizerControls
{
    private static readonly string[] Frequencies = ["31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
    private readonly PlaybackViewModel model;
    private readonly Slider[] bands;
    private readonly Button reset;
    private readonly Button close;
    private readonly ToggleSwitch bypass = new() { OnContent = "Bypass", OffContent = "Bypass" };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private ImmutableArray<double> accepted;
    private Cursor? wait;
    private bool projecting;
    private int pending;

    /// <summary>Creates a dialog whose band edits and Reset act on the same playback owner as the mixer.</summary>
    internal EqualizerControls(PlaybackViewModel model)
    {
        this.model = model;
        OpenButton = CreateOpenButton("Player.NowPlaying.Equalizer");
        reset = LibraryView.IconButton("Reset equalizer bands", "SCR15.C02", SettingsView.ResetGlyph, null);
        close = LibraryView.IconButton("Close equalizer", "Player.Equalizer.Close", "M 1,2 L 2,1 L 7,6 L 12,1 L 13,2 L 8,7 L 13,12 L 12,13 L 7,8 L 2,13 L 1,12 L 6,7 Z", null);
        AutomationProperties.SetName(bypass, "Bypass master equalizer");
        AutomationProperties.SetAutomationId(bypass, "Player.Equalizer.Bypass");
        var bank = new Grid().WithSpacing(columnGap: 7);
        bands = Frequencies.Select((frequency, index) => AddBand(bank, frequency, index)).ToArray();
        var header = new StackPanel { Children = { new TextBlock { Text = "Master EQ", FontSize = 27, FontWeight = FontWeight.SemiBold }, bypass } }.WithSpacing(gap: 8);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { close, reset } }.WithSpacing(gap: 8);
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Children = { header, bank, status, actions } }.WithSpacing(rowGap: 14);
        Grid.SetRow(bank, 1);
        Grid.SetRow(status, 2);
        Grid.SetRow(actions, 3);
        Dialog = WorkspaceDialog.Frame(content);
        Dialog.IsVisible = false;
        AutomationProperties.SetAutomationId(Dialog, "Player.Equalizer.Dialog");
        close.Click += (_, _) => Close();
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && close.IsEnabled)
            {
                Close();
                args.Handled = true;
            }
        };
        Dialog.DetachedFromVisualTree += (_, _) => SetWaiting(false);
        reset.Click += async (_, _) => await ResetAsync();
        bypass.Click += async (_, _) => await ChangeBypassAsync();
        Project();
    }

    /// <summary>Gets the entry point for the master equalizer.</summary>
    internal Button OpenButton { get; }

    /// <summary>Gets the modal surface for live band adjustments.</summary>
    internal Border Dialog { get; }

    /// <summary>Creates another entry point to the same master EQ dialog.</summary>
    /// <remarks>2026-11-26: Use one EQ owner from both SCR12 and SCR14 for FR-PLAYER-001#ac-mix.</remarks>
    internal Button CreateOpenButton(string automationId)
    {
        var button = LibraryView.IconButton("Master EQ", automationId, "M 2,3 H 4 V 15 H 2 Z M 7,0 H 9 V 15 H 7 Z M 12,6 H 14 V 15 H 12 Z", null);
        button.Click += (_, _) =>
        {
            if (pending == 0)
                RestoreAccepted();
            Dialog.IsVisible = true;
            Project();
            close.Focus();
        };
        return button;
    }

    /// <summary>Updates capabilities and acknowledged values without overwriting a live gesture.</summary>
    internal void Project()
    {
        var state = model.State;
        var supported = state is not null && (state.Capabilities & PlaybackCapabilities.Equalizer) != 0;
        var incoming = state?.Output?.EqualizerBands ?? [];
        if (incoming.Length != bands.Length)
            incoming = PlaybackMixSettings.Default.EqualizerBands;
        if (accepted.IsDefault || !accepted.AsSpan().SequenceEqual(incoming.AsSpan()) || !supported)
        {
            accepted = incoming;
            if (pending == 0 || !supported)
                RestoreAccepted();
        }
        var editable = supported && model.ApplyEqualizerCommand.CanExecute(default(ImmutableArray<double>));
        foreach (var band in bands)
            band.IsEnabled = editable;
        var bypassed = state?.Output?.EqualizerBypassed == true;
        bypass.IsChecked = bypassed;
        bypass.IsEnabled = model.SetEqBypassCommand.CanExecute(!bypassed);
        var problem = model.Failure;
        status.Text = !supported ? "Equalizer unavailable" : problem is not null
            ? problem.Issues.FirstOrDefault()?.Code ?? problem.Code ?? "The equalizer could not apply the change."
            : bypassed ? "EQ is bypassed" : "EQ is active";
        var blocked = model.IsWriting && !model.IsAdjustingAudio;
        close.IsEnabled = !blocked;
        SetWaiting(Dialog.IsVisible && blocked);
        reset.IsEnabled = model.ResetEqualizerCommand.CanExecute(null);
    }

    private Slider AddBand(Grid bank, string label, int index)
    {
        var slider = new Slider { Minimum = -12, Maximum = 12, SmallChange = 1, LargeChange = 3, Orientation = Orientation.Vertical,
            MinHeight = 132, HorizontalAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetAutomationId(slider, $"Player.Equalizer.Band.{index}");
        AutomationProperties.SetName(slider, $"{label} Hz");
        var value = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center };
        void ShowValue() => value.Text = slider.Value.ToString("0.#", CultureInfo.CurrentCulture) + " dB";
        slider.ValueChanged += async (_, _) =>
        {
            ShowValue();
            if (!projecting && Dialog.IsVisible)
                await ApplyAsync();
        };
        ShowValue();
        var cell = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children =
            { value, slider, new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Center } } }.WithSpacing(rowGap: 7);
        Grid.SetRow(slider, 1);
        Grid.SetRow(cell.Children[2], 2);
        Grid.SetColumn(cell, index);
        bank.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        bank.Children.Add(cell);
        return slider;
    }

    private async Task ApplyAsync()
    {
        var bands = Draft();
        if (!model.ApplyEqualizerCommand.CanExecute(bands))
            return;
        pending++;
        try { await model.ApplyEqualizerCommand.ExecuteAsync(bands); }
        finally
        {
            pending--;
            if (pending == 0)
                RestoreAccepted();
            Project();
        }
    }

    private async Task ResetAsync()
    {
        if (!model.ResetEqualizerCommand.CanExecute(null))
            return;
        await model.ResetEqualizerCommand.ExecuteAsync(null);
        if (model.Failure is null)
            RestoreAccepted();
        Project();
    }

    private async Task ChangeBypassAsync()
    {
        var desired = model.State?.Output?.EqualizerBypassed != true;
        Project();
        if (model.SetEqBypassCommand.CanExecute(desired))
            await model.SetEqBypassCommand.ExecuteAsync(desired);
        Project();
    }

    private void RestoreAccepted()
    {
        if (accepted.IsDefault)
            return;
        projecting = true;
        try
        {
            for (var index = 0; index < bands.Length; index++)
                bands[index].Value = accepted[index];
        }
        finally { projecting = false; }
    }

    private ImmutableArray<double> Draft() => [.. bands.Select(band => band.Value)];

    private void Close()
    {
        Dialog.IsVisible = false;
        RestoreAccepted();
        SetWaiting(false);
    }

    private void SetWaiting(bool waiting)
    {
        if (waiting)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Dialog.Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            Dialog.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }
}
