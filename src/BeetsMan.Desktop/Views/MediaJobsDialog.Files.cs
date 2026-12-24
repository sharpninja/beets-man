using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Application.MediaJobs;

namespace BeetsMan.Desktop.Views;

internal sealed partial class MediaJobsDialog
{
    /// <summary>Renders the local source, stream, runtime-dependent encoding and output choices.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract and ac-runtime-capabilities bind only observed streams and supported FFmpeg combinations.</remarks>
    private void ShowFileForm(bool video)
    {
        AddTitle(video ? "Extract audio" : "Convert audio", "Local files");
        var source = Field("Source", model.Source?.FullPath, "Media.File.Source");
        var destination = Field("Output", null, "Media.File.Destination");
        var stream = Choose(model.Source?.Streams.Where(item => item.Kind == MediaStreamKind.Audio) ?? [],
            item => FormattableString.Invariant($"{item.Index} · {item.Codec} · {item.Channels} channels") +
                (item.Language is null ? string.Empty : $" · {item.Language}"), "Media.File.Stream");
        stream.SelectedIndex = 0;
        var encoding = EncodingEditor("Media.File");
        var include = Named(new CheckBox { Content = "Import to library", IsChecked = video }, "Media.File.Import");
        var inspect = Action("Inspect source", "Media.File.Inspect", () => InspectFileAsync(source.Text, video));
        var choose = Action("Browse source", "Media.File.Browse", () => BrowseMediaSourceAsync(video));
        var save = Action("Browse output", "Media.File.BrowseOutput", () => BrowseMediaOutputAsync(destination, encoding.Selection()));
        var start = Action(video ? "Start extraction" : "Convert audio", "Media.File.Start", async () =>
        {
            if (model.Source is not { } inspected || stream.SelectedItem is not MediaStream selected || encoding.Selection() is not { } format ||
                string.IsNullOrWhiteSpace(destination.Text))
                return;
            var command = new ReviewMediaConversion(video ? MediaConversionMode.VideoAudioExtraction : MediaConversionMode.AudioTranscode,
                inspected.FullPath, selected.Index, destination.Text, format, include.IsChecked == true ? importTarget() : null,
                include.IsChecked == true);
            await ReviewAndRunAsync(() => model.ReviewConversionCommand.ExecuteAsync(command)).ConfigureAwait(true);
        });

        body.Children.Add(Panel(Text("Source"), source, Actions(choose, inspect)));
        body.Children.Add(Panel(Text("Audio stream"), stream));
        body.Children.Add(encoding.Content);
        body.Children.Add(Panel(Text("Output"), destination, Actions(save)));
        if (video)
        {
            body.Children.Add(include);
            body.Children.Add(Text("Keep supported source metadata"));
        }
        body.Children.Add(Actions(start, Back(Page.Sources)));
        stream.SelectionChanged += (_, _) => SelectEncodings();
        encoding.Control.SelectionChanged += (_, _) => UpdateOutput();
        destination.TextChanged += (_, _) => UpdateStart();
        source.TextChanged += (_, _) => UpdateStart();
        SelectEncodings();

        void SelectEncodings()
        {
            var encodings = model.Runtime?.Encodings.Select(item => new OutputChoice(item.Container, item, false)) ?? [];
            var copies = video && stream.SelectedItem is MediaStream audio ? model.Runtime?.CopyRules
                .Where(item => string.Equals(item.Codec, audio.Codec, StringComparison.Ordinal))
                .Select(item => new OutputChoice(item.Container, null, true)) ?? [] : [];
            encoding.Load(copies.Concat(encodings));
        }

        void UpdateOutput()
        {
            if (model.Source?.FullPath is { } input && encoding.Selection() is { } format)
            {
                var suggested = Path.ChangeExtension(input, format.Container);
                destination.Text = string.Equals(suggested, input, StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(Path.GetDirectoryName(input)!, $"{Path.GetFileNameWithoutExtension(input)} (converted).{format.Container}") : suggested;
            }
            UpdateStart();
        }

        void UpdateStart() => start.IsEnabled = model.Source is { } inspected &&
            string.Equals(source.Text, inspected.FullPath, StringComparison.Ordinal) && stream.SelectedItem is MediaStream &&
            encoding.Selection() is not null && !string.IsNullOrWhiteSpace(destination.Text);
    }

    /// <summary>Uses the native picker before inspecting the selected local file.</summary>
    private async Task BrowseMediaSourceAsync(bool video)
    {
        if (TopLevel.GetTopLevel(Dialog)?.StorageProvider is not { CanOpen: true } picker)
            return;
        var options = new FilePickerOpenOptions { Title = "Choose a local media file", AllowMultiple = false };
        var files = await picker.OpenFilePickerAsync(options).ConfigureAwait(true);
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await InspectFileAsync(path, video).ConfigureAwait(true);
    }

    /// <summary>Updates the proposed destination from the native picker for the selected format.</summary>
    private async Task BrowseMediaOutputAsync(TextBox destination, MediaEncoding? format)
    {
        if (TopLevel.GetTopLevel(Dialog)?.StorageProvider is not { CanSave: true } picker || format is null)
            return;
        var file = await picker.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Choose audio output", SuggestedFileName = Path.GetFileName(destination.Text), DefaultExtension = format.Container
        }).ConfigureAwait(true);
        if (file?.TryGetLocalPath() is { } path)
            destination.Text = path;
    }

    private async Task InspectFileAsync(string? path, bool video)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        await model.InspectSourceCommand.ExecuteAsync(path).ConfigureAwait(true);
        if (model.Source is not null && Dialog.IsVisible && current == (video ? Page.Video : Page.Audio))
            Show(video ? Page.Video : Page.Audio);
    }

    /// <summary>Starts only a new job accepted by the exact current review action.</summary>
    private async Task ReviewAndRunAsync(Func<Task> review)
    {
        var previous = model.Job?.JobId;
        await review().ConfigureAwait(true);
        if (model.Failure is not null || model.Job is not { } job || job.JobId == previous)
            return;
        Show(Page.Job);
        if (job.State == MediaJobState.Reviewed && model.RunJobCommand.CanExecute(null))
            await model.RunJobCommand.ExecuteAsync(null).ConfigureAwait(true);
    }

    /// <summary>Builds the common codec, container and optional quality editor from runtime capabilities.</summary>
    private static OutputEditor EncodingEditor(string prefix)
    {
        var option = Choose(Array.Empty<OutputChoice>(), value => value.Copy
            ? $"{value.Container.ToUpperInvariant()} · Copy original audio stream"
            : $"{value.Container.ToUpperInvariant()} · {value.Capability?.Encoder}", $"{prefix}.Encoding");
        var quality = Named(new NumericUpDown { Increment = 1, FormatString = "0", MinWidth = 112,
            HorizontalAlignment = HorizontalAlignment.Left }, $"{prefix}.Quality");
        var label = Text(string.Empty);
        option.SelectionChanged += (_, _) =>
        {
            var selected = (option.SelectedItem as OutputChoice)?.Capability;
            var adjustable = selected is { Minimum: not null, Maximum: not null };
            quality.IsVisible = label.IsVisible = adjustable;
            if (adjustable)
            {
                quality.Minimum = selected!.Minimum!.Value;
                quality.Maximum = selected.Maximum!.Value;
                quality.Value = string.Equals(selected.Quality, "compression", StringComparison.Ordinal) ? 5 : 192;
                label.Text = string.Equals(selected.Quality, "compression", StringComparison.Ordinal) ? "Compression level" : "Bitrate (kbps)";
            }
        };
        return new OutputEditor(option, quality, Panel(Text("Output format and encoding"), option, label, quality));
    }

    private static TextBox Field(string label, string? value, string id)
    {
        var field = Named(new TextBox { Text = value, PlaceholderText = label }, id);
        AutomationProperties.SetName(field, label);
        return field;
    }

    private sealed record OutputChoice(string Container, MediaEncodingCapability? Capability, bool Copy);

    private sealed record OutputEditor(ComboBox Control, NumericUpDown Quality, Control Content)
    {
        internal void Load(IEnumerable<OutputChoice> values)
        {
            Control.ItemsSource = values.ToArray();
            Control.SelectedIndex = 0;
        }

        internal MediaEncoding? Selection()
        {
            if (Control.SelectedItem is not OutputChoice selected)
                return null;
            var format = selected.Capability;
            return new MediaEncoding(selected.Container, selected.Copy, format?.Encoder, format?.Quality,
                format?.Quality is not null && Quality.Value is { } value ? decimal.ToInt32(value) : null);
        }
    }
}
