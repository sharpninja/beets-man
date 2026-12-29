using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;

namespace BeetsMan.Desktop.Views;

internal sealed partial class MediaJobsDialog
{
    private DiscDraft? discDraft;

    /// <summary>Shows the detected layout, candidate selection and independently editable CD tags.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider and ac-rip-tagged-disc preserve alternate-source scope and distinct compilation artists.</remarks>
    private void ShowDisc()
    {
        AddTitle(playDiscOnly ? "Play audio CD" : "Review CD metadata", model.Drives.IsEmpty ? "No local optical drive was found." : null);
        var drives = Choose(model.Drives, device => device.DisplayName, "Media.Disc.Drive");
        drives.SelectedItem = model.SelectedDrive;
        if (drives.SelectedItem is null && model.Drives.Length == 1)
            drives.SelectedIndex = 0;
        body.Children.Add(drives);
        if (playDiscOnly && playDisc is { } start)
        {
            body.Children.Add(Actions(Action("Play CD", "Media.Disc.Play", async () =>
            {
                if (drives.SelectedItem is not AudioDiscDevice device)
                    return;
                await model.OpenDiscCommand.ExecuteAsync(device);
                if (model.Disc is not { } selected || model.SelectedDrive != device || model.Failure is not null)
                    return;
                var failure = await start(device, selected);
                if (failure is null)
                    Close();
                else
                    feedback.Text = failure;
            }), Action("Refresh drives", "Media.Disc.Refresh", () => OpenDiscPickerAsync(true)), Back(Page.Sources)));
            return;
        }
        body.Children.Add(Actions(Action("Look up CD", "Media.Disc.Lookup", () => LookupDiscAsync(drives.SelectedItem as AudioDiscDevice)),
            Action("Refresh drives", "Media.Disc.Refresh", OpenDiscAsync), Back(Page.Sources)));
        if (model.Disc is not { } layout || model.SelectedDrive is null)
            return;

        var result = model.DiscMetadata;
        if (result?.Status is MetadataLookupStatus.Unsupported or MetadataLookupStatus.NoMatch)
        {
            body.Children.Add(Text(result.Status == MetadataLookupStatus.Unsupported
                ? $"{result.Provider.Label} cannot identify audio CDs."
                : $"{result.Provider.Label} returned no matching release."));
            if (result.Alternatives.Contains(MetadataRecoveryAction.MusicBrainz))
                body.Children.Add(Action("Use MusicBrainz", "Media.Disc.UseMusicBrainz", async () =>
                {
                    await model.IdentifyDiscCommand.ExecuteAsync(MetadataProviderPreferences.MusicBrainz).ConfigureAwait(true);
                    discDraft = null;
                    Show(Page.Disc);
                }));
        }
        if (result is { Candidates.IsDefaultOrEmpty: false })
        {
            var choices = Choose(result.Candidates, candidate => string.Join(" · ", new[]
            {
                candidate.Album ?? candidate.Title, candidate.AlbumArtist ?? candidate.Artist, candidate.ReleaseDate, candidate.Region
            }.Where(value => !string.IsNullOrWhiteSpace(value))), "Media.Disc.Release");
            choices.SelectedItem = result.Candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, discDraft?.Origin?.CandidateId, StringComparison.Ordinal));
            if (choices.SelectedItem is null && result.Candidates.Length == 1)
                choices.SelectedIndex = 0;
            body.Children.Add(Panel(Text($"Suggested releases · {result.Provider.Label}", 17), choices,
                Action("Review selected release", "Media.Disc.ReviewRelease", () =>
                {
                    if (choices.SelectedItem is MetadataCandidate selected)
                    {
                        discDraft = CreateDiscDraft(layout, selected, new(result.Provider.Id, selected.Id));
                        Show(Page.Disc);
                    }
                    return Task.CompletedTask;
                })));
        }
        body.Children.Add(Action("Enter tags manually", "Media.Disc.ManualTags", () =>
        {
            discDraft = CreateDiscDraft(layout, null, null);
            Show(Page.Disc);
            return Task.CompletedTask;
        }));
        if (discDraft is not null)
            AddDiscTags(discDraft);
    }

    private async Task LookupDiscAsync(AudioDiscDevice? device)
    {
        if (device is null)
            return;
        discDraft = null;
        await model.OpenDiscCommand.ExecuteAsync(device).ConfigureAwait(true);
        if (model.Disc is not null)
            await model.IdentifyDiscCommand.ExecuteAsync(null).ConfigureAwait(true);
        if (Dialog.IsVisible && current == Page.Disc)
            Show(Page.Disc);
    }

    private static DiscDraft CreateDiscDraft(AudioDiscLayout layout, MetadataCandidate? match, DiscMetadataSelection? origin)
    {
        var tags = layout.Tracks.Where(track => track.IsAudio).Select(track =>
        {
            var suggested = match is { Tracks.IsDefaultOrEmpty: false } ? match.Tracks.FirstOrDefault(item => item.Number == track.Number) : null;
            return new MediaTags(suggested?.Title, suggested?.Artist, match?.Album ?? match?.Title,
                match?.AlbumArtist ?? match?.Artist, track.Number);
        }).ToImmutableArray();
        return new(tags, origin);
    }

    private void AddDiscTags(DiscDraft draft)
    {
        body.Children.Add(Text("Track tags", 17));
        var tracks = Named(new MusicGridControl<DiscTagRow> { MinHeight = 150, MaxHeight = 260 }, "Media.Disc.Tracks");
        tracks.AddTextColumn("Track", nameof(DiscTagRow.Number), row => FormattableString.Invariant($"{row.Number:00}"), 66, fixedWidth: true);
        tracks.AddTextColumn("Title", nameof(DiscTagRow.Title), row => row.Title, 1.6, textEms: 8);
        tracks.AddTextColumn("Track artist", nameof(DiscTagRow.Artist), row => row.Artist, 1.3, textEms: 8);
        tracks.AddTextColumn("Album", nameof(DiscTagRow.Album), row => row.Album, 1.1, textEms: 8);
        tracks.AddTextColumn("Album artist", nameof(DiscTagRow.AlbumArtist), row => row.AlbumArtist, 1.3, textEms: 8);
        tracks.AddTextColumn("Duration", nameof(DiscTagRow.Duration), row => row.Duration, 85, fixedWidth: true);
        var editPane = Panel();
        ProjectDiscTagRows(tracks);
        body.Children.Add(tracks);
        body.Children.Add(Action("Edit selected track", "Media.Disc.EditTrack", () =>
        {
            if (tracks.SelectedItem is DiscTagRow row)
                BeginDiscTagEdit(editPane, tracks, row.Number);
            return Task.CompletedTask;
        }));
        body.Children.Add(editPane);
        body.Children.Add(Action("Choose encoding", "Media.Disc.ChooseEncoding", async () =>
        {
            if (discDraft is not { } currentDraft)
                return;
            if (currentDraft.Tags.FirstOrDefault(MissingTags) is { } incomplete)
            {
                feedback.Text = "Complete the title, track artist, album and album artist for each track.";
                feedback.IsVisible = true;
                BeginDiscTagEdit(editPane, tracks, incomplete.TrackNumber!.Value);
                return;
            }
            if (editPane.Children.Count > 0)
            {
                feedback.Text = "Apply or cancel the track tag edit before continuing.";
                feedback.IsVisible = true;
                return;
            }
            await model.LoadRuntimeCommand.ExecuteAsync(null).ConfigureAwait(true);
            Show(Page.DiscEncoding);
        }));
        if (draft.Tags.FirstOrDefault(MissingTags) is { } first)
            BeginDiscTagEdit(editPane, tracks, first.TrackNumber!.Value);
    }

    /// <summary>Projects the current tags and durations derived from the observed disc sectors.</summary>
    private void ProjectDiscTagRows(MusicGridControl<DiscTagRow> tracks)
    {
        if (model.Disc is not { } disc || discDraft is not { } currentDraft)
            return;
        var picked = (tracks.SelectedItem as DiscTagRow)?.Number;
        var durations = disc.Tracks.Select((track, index) =>
        {
            var end = index + 1 < disc.Tracks.Length ? disc.Tracks[index + 1].StartSector : disc.LeadOutSector;
            var duration = TimeSpan.FromSeconds((end - track.StartSector) / 75d);
            return (track.Number, Duration: FormattableString.Invariant($"{(int)duration.TotalMinutes}:{duration.Seconds:00}"));
        }).ToDictionary(track => track.Number, track => track.Duration);
        var rows = currentDraft.Tags.Select(tag => new DiscTagRow(tag.TrackNumber!.Value, tag.Title ?? string.Empty,
            tag.Artist ?? string.Empty, tag.Album ?? string.Empty, tag.AlbumArtist ?? string.Empty, durations[tag.TrackNumber.Value])).ToArray();
        tracks.ItemsSource = rows;
        tracks.SelectedItem = rows.FirstOrDefault(row => row.Number == picked) ?? rows.FirstOrDefault();
    }

    /// <summary>Stages edits for one exact track in the current disc draft until the user applies them.</summary>
    private void BeginDiscTagEdit(StackPanel editPane, MusicGridControl<DiscTagRow> tracks, int number)
    {
        if (discDraft is not { } currentDraft || currentDraft.Tags.FirstOrDefault(tag => tag.TrackNumber == number) is not { } tag)
            return;
        var prefix = FormattableString.Invariant($"Media.Disc.Track{number:00}");
        var editor = new DiscTagEditor(number, Field("Title", tag.Title, $"{prefix}.Title"), Field("Track artist", tag.Artist, $"{prefix}.Artist"),
            Field("Album", tag.Album, $"{prefix}.Album"), Field("Album artist", tag.AlbumArtist, $"{prefix}.AlbumArtist"));
        editPane.Children.Clear();
        var apply = Action("Apply track tags", "Media.Disc.ApplyTrack", () =>
        {
            var replacement = editor.Read();
            if (discDraft is { } before)
                discDraft = before with { Tags = before.Tags.Select(entry => entry.TrackNumber == number ? replacement : entry).ToImmutableArray() };
            editPane.Children.Clear();
            ProjectDiscTagRows(tracks);
            UpdateStatus();
            return Task.CompletedTask;
        });
        var cancel = Action("Cancel edit", "Media.Disc.CancelTrack", () => { editPane.Children.Clear(); return Task.CompletedTask; });
        editPane.Children.Add(WorkspaceChrome.Card(Panel(Text(FormattableString.Invariant($"Edit track {editor.Number:00}"), 17),
            editor.Title, editor.Artist, editor.Album, editor.AlbumArtist, Actions(apply, cancel))));
    }

    private static bool MissingTags(MediaTags tag) => string.IsNullOrWhiteSpace(tag.Title) || string.IsNullOrWhiteSpace(tag.Artist) ||
        string.IsNullOrWhiteSpace(tag.Album) || string.IsNullOrWhiteSpace(tag.AlbumArtist);

    /// <summary>Shows the reviewed track scope and produces requests using the current capability choices.</summary>
    private void ShowDiscEncoding()
    {
        AddTitle("Review audio output", "Options available from the selected FFmpeg executable");
        if (discDraft is not { } draft || model.Disc is not { } disc || model.SelectedDrive is not { } drive)
            return;
        body.Children.Add(Text($"Audio CD · {drive.DisplayName} · {draft.Tags[0].Album}"));
        body.Children.Add(Text("Metadata reviewed · Preserve originals"));
        var output = Field("Output directory", null, "Media.Disc.OutputDirectory");
        var browse = Action("Browse output directory", "Media.Disc.BrowseOutput", async () =>
        {
            if (TopLevel.GetTopLevel(Dialog)?.StorageProvider is not { CanPickFolder: true } picker)
                return;
            var items = await picker.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose audio output directory" }).ConfigureAwait(true);
            if (items.FirstOrDefault()?.TryGetLocalPath() is { } path)
                output.Text = path;
        });
        var encoding = EncodingEditor("Media.Disc");
        encoding.Load(model.Runtime?.Encodings.Select(item => new OutputChoice(item.Container, item, false)) ?? []);
        var start = Action("Start job", "Media.Disc.Start", async () =>
        {
            if (string.IsNullOrWhiteSpace(output.Text) || encoding.Selection() is not { } format)
                return;
            var tracks = draft.Tags.Select(tag =>
            {
                var title = string.Concat(tag.Title!.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
                var file = FormattableString.Invariant($"{tag.TrackNumber:00} {title}.{format.Container}");
                return new DiscTrackAssignment(tag.TrackNumber!.Value, Path.Combine(output.Text, file), tag);
            }).ToImmutableArray();
            var command = new ReviewAudioDiscRip(drive.DeviceId, disc.LayoutDigest, tracks, format, importTarget(), draft.Origin);
            await ReviewAndRunAsync(() => model.ReviewRipCommand.ExecuteAsync(command)).ConfigureAwait(true);
        });
        start.IsEnabled = false;
        output.TextChanged += (_, _) => UpdateStart();
        encoding.Control.SelectionChanged += (_, _) => UpdateStart();
        body.Children.Add(Panel(Text("Output directory"), output, Actions(browse)));
        body.Children.Add(encoding.Content);
        body.Children.Add(Actions(start, Back(Page.Disc)));

        void UpdateStart() => start.IsEnabled = !string.IsNullOrWhiteSpace(output.Text) && encoding.Selection() is not null;
    }

    private sealed record DiscDraft(ImmutableArray<MediaTags> Tags, DiscMetadataSelection? Origin);

    private sealed record DiscTagRow(int Number, string Title, string Artist, string Album, string AlbumArtist, string Duration);

    private sealed record DiscTagEditor(int Number, TextBox Title, TextBox Artist, TextBox Album, TextBox AlbumArtist)
    {
        internal MediaTags Read() => new(Title.Text?.Trim(), Artist.Text?.Trim(), Album.Text?.Trim(), AlbumArtist.Text?.Trim(), Number);
    }
}
