using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

internal sealed partial class NativeLibraryQueryPanel
{
    private readonly TextBlock totals = Value("Inspection.Totals");
    private readonly TextBlock mediaValue = Value("Inspection.Availability");
    private readonly TextBlock fields = Value("Inspection.Fields");
    private readonly TextBlock diagnostic = Value("Inspection.Diagnostic");
    private readonly TextBlock subject = Value("Inspection.Resource");
    private readonly Button readFileTags = Action("Choose file tags to read", "Inspection.ReadFileTags", primary: true);
    private readonly Button refresh = Action("Refresh", "Inspection.Refresh");
    private readonly Button chooseConfig = Action("Choose configuration", "Inspection.ChooseConfiguration", primary: true);
    private readonly Button retry = Action("Retry inspection", "Inspection.Retry", primary: true);
    private StackPanel informationFacts = null!;
    private string? informationFailure;
    private Cursor? wait;

    private Border BuildInformation()
    {
        var back = Action("Return to Library", "Inspection.Return");
        back.Click += (_, _) => CloseInformation();
        Observe(readFileTags, ReadSelectedFileTags);
        Observe(refresh, RefreshInformationAsync);
        Observe(chooseConfig, ChooseConfigurationAsync);
        Observe(retry, () => RetryInformationAsync(null));

        var heading = Named(Heading("Library information"), "Inspection.Heading");
        var subtitle = new TextBlock { Text = "Native beets diagnostics", TextWrapping = TextWrapping.Wrap };
        informationFacts = new StackPanel
        {
            Children =
            {
                Fact("Albums and tracks", totals), Fact("Music availability", mediaValue), Fact("Native fields", fields),
                Fact("Tag directions", new TextBlock
                {
                    Text = "Read file tags into catalog · Write catalog tags to files", TextWrapping = TextWrapping.Wrap
                }),
            }
        }.WithSpacing(gap: 8);
        var content = new StackPanel
        {
            Children = { heading, subtitle, informationFacts, diagnostic, subject,
                Actions(readFileTags, chooseConfig, retry, back, refresh) }
        }.WithSpacing(gap: 12);
        var dialog = Named(WorkspaceChrome.Card(new ScrollViewer { Content = content }).WithSpacing(padding: new Thickness(18, 14)),
            "Inspection");
        dialog.IsVisible = false;
        return dialog;
    }

    private async Task OpenInformationAsync()
    {
        if (model.Catalog is null)
            return;
        informationFailure = null;
        Dialog.IsVisible = true;
        Project();
        if (model.InspectCommand.CanExecute(null))
            await model.InspectCommand.ExecuteAsync(null);
        Project();
    }

    private async Task RetryInformationAsync(string? path)
    {
        informationFailure = null;
        if (Dialog.IsVisible && model.RetryInspectionCommand.CanExecute(path))
            await model.RetryInspectionCommand.ExecuteAsync(path);
        Project();
    }

    private async Task RefreshInformationAsync()
    {
        if (model.Catalog is not { } owner || !model.RefreshCatalogCommand.CanExecute(null))
            return;
        informationFailure = null;
        await model.RefreshCatalogCommand.ExecuteAsync(null);
        if (Dialog.IsVisible && owner == model.Catalog && model.InspectCommand.CanExecute(null))
            await model.InspectCommand.ExecuteAsync(null);
        Project();
    }

    private async Task ChooseConfigurationAsync()
    {
        if (model.Catalog is not { } owner || TopLevel.GetTopLevel(Dialog)?.StorageProvider is not { CanOpen: true } picker)
            return;
        var files = await picker.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose the beets configuration",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Beets configuration") { Patterns = ["*.yaml", "*.yml"] }, FilePickerFileTypes.All]
        });
        if (Dialog.IsVisible && owner == model.Catalog && files.Count == 1 && files[0].TryGetLocalPath() is { } path)
            await RetryInformationAsync(path);
    }

    private Task ReadSelectedFileTags() => openReadTags is not null && TagTarget() is { } target
        ? openReadTags(new(target, ["genre", "year"])) : Task.CompletedTask;

    private NativeCatalogTagTarget? TagTarget()
    {
        if (model.Catalog is not { } owner || !library.HasActionableMusicResult ||
            library.MusicResult is not { } result || result.Category is CatalogCategory.Albums or CatalogCategory.Artists or CatalogCategory.Playlists ||
            library.MusicSelection is not { Rows.Length: 1 } selected || selected.ResultId != result.ResultId)
            return null;
        var row = selected.Rows[0];
        // FR-NATIVELIBRARY-001#ac-native-update-write targets the native revision even after an app-only rating (2026-12-13).
        return row.Record is { NativeEntityRevision: > 0 and var revision, Availability: TrackAvailability.Downloaded, RelativePath: not null }
            ? new(owner, NativeEntityKind.Item, row.Key.CatalogId, revision) : null;
    }

    private void ProjectInformation()
    {
        var state = model.Inspection;
        var owner = model.Catalog;
        if (state?.Owner != owner)
            state = null;
        var available = state?.Statistics is not null;
        var failure = state?.Diagnostic;
        informationFacts.IsVisible = available;
        if (available && state?.Statistics is { } stats)
        {
            totals.Text = $"{stats.Albums:N0} {(stats.Albums == 1 ? "album" : "albums")} · " +
                $"{stats.Items:N0} {(stats.Items == 1 ? "track" : "tracks")}";
            mediaValue.Text = state.Media is { } physical ? DescribeAvailability(physical) : "Availability has not been checked.";
            fields.Text = string.Join(" · ", state.Fields.Where(field => field.Disposition == NativeFieldDisposition.Editable)
                .Select(field => DisplayField(field.Name)).Distinct(StringComparer.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(fields.Text))
                fields.Text = "Read-only";
        }
        var blocked = model.IsInteractionBlocked;
        diagnostic.Text = informationFailure ?? failure?.Detail ?? (available ? string.Empty : "Reading Library information…");
        diagnostic.IsVisible = !string.IsNullOrEmpty(diagnostic.Text);
        subject.Text = failure?.Subject ?? string.Empty;
        subject.IsVisible = !string.IsNullOrEmpty(subject.Text);
        chooseConfig.IsVisible = failure?.Action == NativeInspectionAction.ReviewConfiguration;
        chooseConfig.IsEnabled = !blocked;
        retry.IsVisible = failure?.Action == NativeInspectionAction.ReviewNativeOperation;
        retry.IsEnabled = !blocked;
        refresh.IsEnabled = owner is not null && !blocked;
        readFileTags.IsVisible = available && openReadTags is not null;
        readFileTags.IsEnabled = TagTarget() is not null && !blocked;
        ToolTip.SetTip(readFileTags, readFileTags.IsEnabled ? null : "Select one available track in the Library.");
        Dialog.Cursor = blocked ? wait ??= new Cursor(StandardCursorType.Wait) : null;
    }

    private static string DescribeAvailability(NativeLibraryMediaAvailability media)
    {
        var missing = $"{media.Missing:N0} missing {(media.Missing == 1 ? "file" : "files")}";
        return media.Unavailable == 0 ? $"{media.Available:N0} available · {missing}" :
            $"{media.Available:N0} available · {missing} · {media.Unavailable:N0} unavailable";
    }

    private static string DisplayField(string field) => field switch
    {
        "albumartist" => "Album artist",
        "disctotal" => "Disc total",
        _ => field.Length == 0 ? field : char.ToUpperInvariant(field[0]) + field[1..]
    };

    private void SetInformationFailure(string message)
    {
        informationFailure = message;
        ProjectInformation();
    }

    private static Grid Fact(string label, TextBlock value)
    {
        var name = new TextBlock
        {
            Text = label, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var field = WorkspaceChrome.Card(value).WithSpacing(padding: new Thickness(10, 6));
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("175,*"), RowDefinitions = new RowDefinitions("Auto,Auto"),
            Children = { name, field }
        }.WithSpacing(rowGap: 4, columnGap: 10);
        Grid.SetColumn(field, 1);
        row.SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Width < 385;
            Grid.SetRow(field, compact ? 1 : 0);
            Grid.SetColumn(field, compact ? 0 : 1);
            Grid.SetColumnSpan(field, compact ? 2 : 1);
        };
        return row;
    }
}
