using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using static BeetsMan.Desktop.Views.CliPlaybackPanel;

namespace BeetsMan.Desktop.Views;

/// <summary>Edits local argv, action mappings, and reply metadata while retaining the captured profile revision.</summary>
/// <remarks>2026-11-26: Bind SCR20, FR-CLI-001#ac-profiles, and TEST-CLI-001 to the actual Toolkit commands.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class CliProfileEditor
{
    private readonly CliPlaybackViewModel model;
    private readonly Func<CliProfileReceipt, Task> saved;
    private readonly TextBox name = Field("Display name", "Cli.ProfileName");
    private readonly TextBox executable = Field("Executable", "Cli.Executable");
    private readonly ComboBox invocation = Named(new ComboBox { ItemsSource = new[] { "One-shot process", "Stdin/stdout session" } }, "Cli.Invocation");
    private readonly TextBox arguments = Field("Argument tokens", "Cli.Arguments");
    private readonly NumericUpDown timeout = Named(new NumericUpDown { Minimum = 1, Maximum = 300_000, Increment = 100,
        FormatString = "0", Value = 2000 }, "Cli.Timeout");
    private readonly TextBox statusField = Field("Status field", "Cli.StatusField");
    private readonly TextBox statuses = Field("Status mapping", "Cli.StatusMapping");
    private readonly TextBox positionField = Field("Position field", "Cli.PositionField");
    private readonly TextBox durationField = Field("Duration field", "Cli.DurationField");
    private readonly CheckBox transport = new() { Content = "Transport" };
    private readonly CheckBox seek = new() { Content = "Seek" };
    private readonly TextBlock feedback = Named(Text(), "Cli.ProfileStatus");
    private readonly TextBlock mappingHeading = Heading("Action mappings", 15);
    private readonly ActionFields[] actions;
    private readonly Control fields;
    private readonly Button back = LibraryView.IconButton("Cancel editing profile", "Cli.CancelEdit", CloseGlyph, null);
    private readonly Button validate = LibraryView.IconButton("Validate profile", "SCR20.C01", SettingsView.CheckGlyph, null);
    private readonly Button save = LibraryView.IconButton("Save profile", "SCR20.C02", LibraryView.SaveGlyph, null);
    private bool loading;
    private string? localIssue;
    private Cursor? wait;

    /// <summary>Builds the local profile form and scopes validation and save to the displayed draft.</summary>
    internal CliProfileEditor(CliPlaybackViewModel model, Func<CliProfileReceipt, Task> saved)
    {
        this.model = model;
        this.saved = saved;
        AutomationProperties.SetName(invocation, "Invocation style");
        AutomationProperties.SetName(timeout, "Reply timeout in milliseconds");
        arguments.PlaceholderText = """["--session", "value with space"]""";
        statuses.PlaceholderText = """{"playing":"Playing","paused":"Paused","stopped":"Stopped"}""";
        actions = Enum.GetValues<CliPlaybackAction>().Select(action =>
        {
            var tokens = Field($"{action} argument tokens", $"Cli.{action}.Arguments");
            tokens.PlaceholderText = action == CliPlaybackAction.Play ? """["{path}"]""" : "[]";
            var request = Field($"{action} request kind", $"Cli.{action}.Request");
            return new ActionFields(action, tokens, request);
        }).ToArray();
        var mappings = new StackPanel { Children = { mappingHeading } }.WithSpacing(gap: 5);
        foreach (var action in actions)
        {
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("78,*"), Children = { new TextBlock { Text = action.Action.ToString(), VerticalAlignment = VerticalAlignment.Center }, action.Args, action.Request } }.WithSpacing(columnGap: 8);
            Grid.SetColumn(action.Args, 1);
            Grid.SetColumn(action.Request, 1);
            mappings.Children.Add(line);
        }
        fields = new StackPanel
        {
            Children =
            {
                Text("Display name"), name, Text("Executable"), executable, Text("Invocation style"), invocation,
                Text("Argument tokens (JSON array)"), arguments, Text("Reply timeout (ms)"), timeout,
                mappings, Heading("JSON reply", 15), Text("Status field"), statusField,
                Text("Status mapping (worker value to Playing, Paused, or Stopped)"), statuses,
                Text("Position field (optional, milliseconds)"), positionField, Text("Duration field (optional, milliseconds)"), durationField,
                Heading("Declared capabilities", 15), transport, seek
            }
        }.WithSpacing(gap: 7);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), MinWidth = 450 }.WithSpacing(rowGap: 10);
        Place(Heading("CLI Profile", 24), 0);
        Place(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 1);
        Place(feedback, 2);
        Place(Actions(back, validate, save), 3);
        Dialog = Named(new Grid { IsVisible = false, Children = { WorkspaceDialog.Frame(layout) } }, "Cli.ProfileEditor");
        foreach (var field in new[] { name, executable, arguments, statusField, statuses, positionField, durationField })
            field.TextChanged += (_, _) => InvalidateValidation();
        foreach (var action in actions)
        {
            action.Args.TextChanged += (_, _) => InvalidateValidation();
            action.Request.TextChanged += (_, _) => InvalidateValidation();
        }
        invocation.SelectionChanged += (_, _) => { SetMappingMode(); InvalidateValidation(); };
        timeout.ValueChanged += (_, _) => InvalidateValidation();
        transport.IsCheckedChanged += (_, _) => InvalidateValidation();
        seek.IsCheckedChanged += (_, _) => InvalidateValidation();
        back.Click += (_, _) => Close();
        validate.Click += async (_, _) => await ApplyAsync(persist: false);
        save.Click += async (_, _) => await ApplyAsync(persist: true);
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && back.IsEffectivelyEnabled)
            {
                Close();
                args.Handled = true;
            }
        };
        Dialog.DetachedFromVisualTree += (_, _) => SetWait(false);

        void Place(Control child, int row)
        {
            layout.Children.Add(child);
            Grid.SetRow(child, row);
        }
    }

    /// <summary>Gets the dialog to place in the shared modal layer.</summary>
    internal Grid Dialog { get; }

    /// <summary>Projects the exact saved or new profile into independent form fields.</summary>
    internal void Open(CliProfileDraft profile)
    {
        loading = true;
        try
        {
            name.Text = profile.DisplayName;
            executable.Text = profile.Executable;
            invocation.SelectedIndex = profile.Mode == CliInvocationMode.Session ? 1 : 0;
            arguments.Text = JsonSerializer.Serialize(profile.Arguments);
            timeout.Value = (decimal)profile.Timeout.TotalMilliseconds;
            statusField.Text = profile.Reply?.StatusField;
            statuses.Text = profile.Reply is { } reply ? JsonSerializer.Serialize(reply.StatusValues.ToDictionary(pair => pair.Key,
                pair => pair.Value.ToString(), StringComparer.Ordinal)) : string.Empty;
            positionField.Text = profile.Reply?.PositionMillisecondsField;
            durationField.Text = profile.Reply?.DurationMillisecondsField;
            transport.IsChecked = profile.Capabilities.HasFlag(PlaybackCapabilities.Transport);
            seek.IsChecked = profile.Capabilities.HasFlag(PlaybackCapabilities.Seek);
            foreach (var action in actions)
            {
                var mapping = (profile.Actions.IsDefault ? [] : profile.Actions).FirstOrDefault(item => item.Action == action.Action);
                action.Args.Text = profile.Mode == CliInvocationMode.OneShot && mapping is not null
                    ? JsonSerializer.Serialize(mapping.Arguments) : string.Empty;
                action.Request.Text = mapping?.RequestKind;
            }
            localIssue = null;
            SetMappingMode();
        }
        finally { loading = false; }
        Dialog.IsVisible = true;
        Project();
        name.Focus();
    }

    /// <summary>Shows determinate validation feedback and a wait cursor only during a blocking save.</summary>
    internal void Project()
    {
        var busy = Dialog.IsVisible && model.IsWriting;
        fields.IsEnabled = back.IsEnabled = validate.IsEnabled = save.IsEnabled = !busy;
        SetWait(busy);
        if (!Dialog.IsVisible)
            return;
        feedback.Text = busy ? "Saving CLI profile…" :
            localIssue ?? (model.Failure is { } failure ? FailureText(failure, "The CLI profile could not be saved.") :
                model.Validation switch
                {
                    { Issues.IsEmpty: true } valid => "Profile validated · " + valid.Capabilities,
                    { } invalid => string.Join(Environment.NewLine, invalid.Issues.Select(issue => Explain(issue.Code))),
                    _ => string.Empty
                });
    }

    private async Task ApplyAsync(bool persist)
    {
        if (model.IsWriting || model.Profile is not { } initial)
            return;
        try
        {
            model.Profile = ReadForm(initial);
            localIssue = null;
        }
        catch (FormatException error)
        {
            localIssue = error.Message;
            Project();
            return;
        }
        if (persist)
        {
            await model.SaveProfileCommand.ExecuteAsync(null);
            if (model.Failure is null && model.Saved is { } result &&
                result.ProfileId == initial.ProfileId && result.Revision > initial.Revision)
            {
                Close();
                await saved(result);
            }
        }
        else
            await model.ValidateProfileCommand.ExecuteAsync(null);
        Project();
    }

    /// <summary>Reads structured UI values without interpreting user-entered arguments as shell text.</summary>
    private CliProfileDraft ReadForm(CliProfileDraft initial)
    {
        var mode = invocation.SelectedIndex == 1 ? CliInvocationMode.Session : CliInvocationMode.OneShot;
        var mapped = ImmutableArray.CreateBuilder<CliActionMapping>();
        foreach (var action in actions)
        {
            if (mode == CliInvocationMode.Session)
            {
                if (Optional(action.Request) is { } request)
                    mapped.Add(new(action.Action, [], request));
            }
            else if (Optional(action.Args) is { } tokens)
                mapped.Add(new(action.Action, ReadTokens(tokens, $"{action.Action} arguments")));
        }
        return initial with
        {
            DisplayName = Optional(name), Executable = Optional(executable) ?? string.Empty, Mode = mode,
            Arguments = ReadTokens(arguments.Text ?? string.Empty, "Argument tokens"),
            Timeout = TimeSpan.FromMilliseconds((double)(timeout.Value ?? 0)), Actions = mapped.ToImmutable(),
            Capabilities = (transport.IsChecked == true ? PlaybackCapabilities.Transport : PlaybackCapabilities.None) |
                (seek.IsChecked == true ? PlaybackCapabilities.Seek : PlaybackCapabilities.None),
            Reply = new(Optional(statusField) ?? string.Empty, ReadStatuses(statuses.Text ?? string.Empty),
                Optional(positionField), Optional(durationField))
        };
    }

    private static ImmutableArray<string> ReadTokens(string input, string label)
    {
        if (string.IsNullOrWhiteSpace(input))
            return [];
        try
        {
            using var document = JsonDocument.Parse(input);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                var elements = document.RootElement.EnumerateArray();
                if (elements.All(item => item.ValueKind == JsonValueKind.String))
                    return [.. elements.Select(item => item.GetString()!)];
            }
        }
        catch (JsonException) { }
        throw new FormatException($"{label} must be a JSON array of strings.");
    }

    private static ImmutableDictionary<string, TransportStatus> ReadStatuses(string input)
    {
        var result = ImmutableDictionary.CreateBuilder<string, TransportStatus>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(input))
            return result.ToImmutable();
        try
        {
            using var document = JsonDocument.Parse(input);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in document.RootElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.String ||
                        !Enum.TryParse<TransportStatus>(entry.Value.GetString(), ignoreCase: true, out var status) || !Enum.IsDefined(status) ||
                        !result.TryAdd(entry.Name, status))
                        throw StatusFormat();
                }
                return result.ToImmutable();
            }
        }
        catch (JsonException) { }
        throw StatusFormat();

        static FormatException StatusFormat() => new("Enter a JSON object with unique reply values mapped to Playing, Paused, or Stopped.");
    }

    private void SetMappingMode()
    {
        var session = invocation.SelectedIndex == 1;
        mappingHeading.Text = session ? "Action request kinds" : "Action argument tokens (JSON arrays)";
        foreach (var action in actions)
        {
            action.Args.IsVisible = !session;
            action.Request.IsVisible = session;
        }
    }

    private void InvalidateValidation()
    {
        if (loading)
            return;
        model.ValidateProfileCommand.Cancel();
        model.Validation = null;
        localIssue = null;
        feedback.Text = string.Empty;
    }

    private void Close()
    {
        if (!model.IsWriting)
        {
            model.ValidateProfileCommand.Cancel();
            Dialog.IsVisible = false;
        }
    }

    private void SetWait(bool busy)
    {
        if (busy)
            Dialog.Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } previous)
        {
            Dialog.ClearValue(InputElement.CursorProperty);
            previous.Dispose();
            wait = null;
        }
    }

    private static string Explain(string issue) => issue switch
    {
        "invalid-cli-profile-name" => "Display name must be at most 120 characters.",
        "invalid-cli-arguments" => "Enter an executable and valid separate argument tokens.",
        "invalid-cli-timeout" => "Reply timeout must be between 1 and 300,000 milliseconds.",
        "invalid-cli-action-map" => "Check the action mappings and required placeholders for this invocation style.",
        "cli-transport-mappings-required" => "Transport requires Play, Pause and Stop action mappings.",
        "cli-seek-mapping-required" => "Seek requires a Seek action and a position reply field.",
        "invalid-cli-status-map" => "Check the reply fields and map the worker's play, pause, and stop values.",
        _ => $"The profile contains an invalid setting ({issue})."
    };

    private static TextBox Field(string description, string id)
    {
        var input = Named(new TextBox { MaxLength = 65_536 }, id);
        AutomationProperties.SetName(input, description);
        return input;
    }

    private static string? Optional(TextBox input) => string.IsNullOrWhiteSpace(input.Text) ? null : input.Text;

    private sealed record ActionFields(CliPlaybackAction Action, TextBox Args, TextBox Request);
}
