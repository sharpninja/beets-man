using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

internal sealed partial class NativeGuidedIntakePanel
{
    private void ShowSources()
    {
        heading.Text = "Guided beets import";
        var files = Action("Browse files", "NativeImport.BrowseFiles",
            () => SelectAsync(() => model.PickSourcesCommand.ExecuteAsync(NativeImportPickerKind.Files)));
        var folders = Action("Browse folders", "NativeImport.BrowseFolders",
            () => SelectAsync(() => model.PickSourcesCommand.ExecuteAsync(NativeImportPickerKind.Folders)));
        var drop = Named(Card(Panel(Text("Drop audio files, folders or ZIP archives here", 16), Actions(files, folders))),
            "NativeImport.Drop");
        BindDrop(drop);
        body.Children.Add(drop);
        if (selectedTracks is not null)
            body.Children.Add(Action("Retag selected tracks", "NativeImport.RetagSelected", RetagSelectedAsync));

        if (selection is { } selected)
        {
            body.Children.Add(Text("Selected sources", 16));
            body.Children.Add(Table("NativeImport.SelectedSources", [.. selected.Sources.Select(source =>
                new IntakeRow(source.Id, source.Name, string.Empty, string.Empty))], ("Source", nameof(IntakeRow.Source), row => row.Source, 1)));
            footer.Children.Add(Action("Review sources", "NativeImport.ReviewSources",
                () => BeginAsync(new NativeImportInput.Picked(selected.Token)), primary: true));
        }
        else if (model.Receipt is not null)
        {
            footer.Children.Add(Action("View last import result", "NativeImport.PreviousResult", () =>
            {
                Show(Page.Results);
                return Task.CompletedTask;
            }));
        }
        footer.Children.Insert(0, Action("Cancel", "NativeImport.Cancel", CancelAsync));
    }

    private async Task RetagSelectedAsync()
    {
        if (selectedTracks is null) return;
        var tracks = await selectedTracks().ConfigureAwait(true);
        if (tracks.IsDefaultOrEmpty)
        {
            actionIssue = "Select tracks in the Library before choosing Retag.";
            return;
        }
        var input = selection is { } captured
            ? (NativeImportInput)new NativeImportInput.Mixed(captured.Token,
                [.. tracks.Select((track, index) => new NativeImportOrderedTrack(captured.Sources.Length + index, track))])
            : new NativeImportInput.ExistingTracks(tracks);
        await BeginAsync(input).ConfigureAwait(true);
    }

    private void ShowChoices()
    {
        if (model.Review is not { } review)
            return;
        heading.Text = earlierOutcome is null ? "Guided beets import" : "Review the repaired archive";
        var choices = review.Sources.Select(source => new IntakeRow(source.Source.Id, source.Source.Name,
            ModeLabel(source.Decision.Mode), DecisionLabel(source))).ToArray();
        var table = Table("NativeImport.SourceChoices", choices, ("Source", nameof(IntakeRow.Source), row => row.Source, 1.5),
            ("File operation", nameof(IntakeRow.Status), row => row.Status, 1),
            ("Metadata decision", nameof(IntakeRow.Details), row => row.Details, 1.1));
        var row = choices.FirstOrDefault(candidate => candidate.Id == activeSource) ?? choices.FirstOrDefault();
        table.SelectedItem = row;
        activeSource = row?.Id;
        table.SelectionChanged += (_, _) =>
        {
            activeSource = (table.SelectedItem as IntakeRow)?.Id;
            ShowSourceDetails(review);
        };
        body.Children.Add(table);
        body.Children.Add(details);
        ShowSourceDetails(review);

        footer.Children.Add(Action(earlierOutcome is null ? "Cancel" : "Back to import result", "NativeImport.Choices.Back", CancelAsync));
        var preview = Action(earlierOutcome is null ? "Review import" : "Review archive members", "NativeImport.ExactReview", () =>
        {
            Show(Page.Preview);
            return Task.CompletedTask;
        }, primary: true);
        preview.IsEnabled = review.Approval is not null;
        footer.Children.Add(preview);
    }

    private void ShowSourceDetails(NativeImportReview review)
    {
        details.Children.Clear();
        var source = review.Sources.FirstOrDefault(row => row.Source.Id == activeSource);
        if (source is null) return;

        var controls = Panel(Text(source.Source.Name, 17));
        if (!source.Members.IsDefaultOrEmpty)
            controls.Children.Add(Text(Count(source.Members.Length, "source audio file", "source audio files")));
        controls.Children.Add(ModeSelector(source));
        if (source.Diagnostic is { } diagnostic)
            controls.Children.Add(Named(Text(Diagnostic(diagnostic)), "NativeImport.SourceDiagnostic"));

        var duplicate = source.Plan?.Duplicate ?? source.Plan?.Collision?.Incumbent;
        if (duplicate is not null)
        {
            if (duplicate.Album is { } album)
                controls.Children.Add(Text($"Existing album · {album.Title}"));
            controls.Children.Add(Text(Count(duplicate.Items.Length, "existing catalog item", "existing catalog items")));
            var choices = Actions(CollisionAction(source, "Keep both", "NativeImport.Duplicate.KeepBoth", NativeImportCollisionChoice.KeepBoth));
            if (source.CanReplace) choices.Children.Add(CollisionAction(source, "Replace", "NativeImport.Duplicate.Replace", NativeImportCollisionChoice.Replace));
            choices.Children.Add(CollisionAction(source, "Skip duplicate", "NativeImport.SkipDuplicate", NativeImportCollisionChoice.Skip));
            controls.Children.Add(choices);
        }
        if (source.Lookup is { } lookup) ShowProvider(controls, source, lookup);
        controls.Children.Add(DecisionActions(source, duplicate is not null));
        details.Children.Add(Card(controls));
    }

    private Control ModeSelector(NativeImportSourceReview source)
    {
        NativeGuidedImportMode[] availableModes = source.Decision.Mode == NativeGuidedImportMode.Retag
            ? [NativeGuidedImportMode.Retag]
            : source.Source.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? [NativeGuidedImportMode.Copy]
                : [NativeGuidedImportMode.Copy, NativeGuidedImportMode.Move, NativeGuidedImportMode.InPlace];
        var selector = Named(new ComboBox
        {
            ItemsSource = availableModes.Select(ModeLabel).ToArray(),
            SelectedIndex = Array.IndexOf(availableModes, source.Decision.Mode),
            IsEnabled = availableModes.Length > 1
        }, "NativeImport.FileMode");
        AutomationProperties.SetName(selector, "File operation");
        selector.SelectionChanged += async (_, _) =>
        {
            if (selector.SelectedIndex < 0) return;
            var mode = availableModes[selector.SelectedIndex];
            if (mode != source.Decision.Mode)
                await RunAsync(() => ReviseAsync(source, source.Decision with { Mode = mode, Collision = NativeImportCollisionChoice.None })).ConfigureAwait(true);
        };
        return Panel(Text("File operation"), selector);
    }

    private void ShowProvider(Panel controls, NativeImportSourceReview source, MetadataLookupResult lookup)
    {
        controls.Children.Add(Named(Text(lookup.Status == MetadataLookupStatus.EmbeddedForReview
            ? "Metadata source · Embedded tags only"
            : $"Metadata source · {lookup.Provider.Label}"), "NativeImport.Provider"));
        if (lookup.Status is MetadataLookupStatus.Unsupported or MetadataLookupStatus.NoMatch)
        {
            if (lookup.Status == MetadataLookupStatus.Unsupported)
                controls.Children.Add(Text("The selected provider cannot match albums. Choose another source for this import."));
            if (lookup.Alternatives.Contains(MetadataRecoveryAction.MusicBrainz))
                controls.Children.Add(Action("Use MusicBrainz", "NativeImport.Provider.MusicBrainz", () => ReviseAsync(source,
                    source.Decision with { Choice = ImportChoiceKind.UseMatch, Candidate = null }, MetadataRecoveryAction.MusicBrainz)));
            if (lookup.Alternatives.Contains(MetadataRecoveryAction.EmbeddedTags))
                controls.Children.Add(Action("Keep embedded tags", "NativeImport.Provider.Embedded", () => ReviseAsync(source,
                    source.Decision with { Choice = ImportChoiceKind.KeepTags, Candidate = null }, MetadataRecoveryAction.EmbeddedTags)));
            return;
        }
        if (lookup.Status == MetadataLookupStatus.MatchForReview && !lookup.Candidates.IsEmpty)
        {
            var candidates = lookup.Candidates;
            var selected = Array.FindIndex(candidates.ToArray(), item => item.Id == source.Decision.Candidate?.CandidateId);
            var list = Named(new ComboBox
            {
                ItemsSource = candidates.Select(CandidateLabel).ToArray(),
                SelectedIndex = selected >= 0 ? selected : 0
            }, "NativeImport.Matches");
            AutomationProperties.SetName(list, "Proposed album releases");
            controls.Children.Add(Panel(Text("Proposed release"), list));
            controls.Children.Add(Action("Use match", "NativeImport.UseMatch", () => list.SelectedIndex < 0 ? Task.CompletedTask :
                ReviseAsync(source, source.Decision with
                {
                    Choice = ImportChoiceKind.UseMatch,
                    Collision = NativeImportCollisionChoice.None,
                    Candidate = new(lookup.Provider.Id, candidates[list.SelectedIndex].Id)
                })));
            if (openedInput is { } input)
                controls.Children.Add(Action("Choose different source", "NativeImport.Provider.Back", () => BeginAsync(input)));
        }
    }

    private Control DecisionActions(NativeImportSourceReview source, bool duplicate)
    {
        var decisions = Actions();
        if (source.Lookup is null && source.Decision.Mode != NativeGuidedImportMode.Retag && !source.Members.IsDefaultOrEmpty)
            decisions.Children.Add(DecisionAction(source, "Look up album", "NativeImport.Lookup", ImportChoiceKind.UseMatch));
        if (source.Lookup?.Status != MetadataLookupStatus.Unsupported)
        {
            decisions.Children.Add(DecisionAction(source, "Keep tags", "NativeImport.KeepTags", ImportChoiceKind.KeepTags));
            if (!duplicate) decisions.Children.Add(DecisionAction(source, "Skip", "NativeImport.Skip", ImportChoiceKind.Skip));
        }
        return decisions;
    }

    private Button CollisionAction(NativeImportSourceReview source, string label, string id, NativeImportCollisionChoice collision) =>
        Action(label, id, () => ReviseAsync(source, source.Decision with
        {
            Collision = collision,
            Candidate = collision == NativeImportCollisionChoice.Skip ? null : source.Decision.Candidate,
            Choice = collision == NativeImportCollisionChoice.Skip ? ImportChoiceKind.Skip :
                source.Decision.Choice is ImportChoiceKind.Unspecified or ImportChoiceKind.Skip ? ImportChoiceKind.KeepTags : source.Decision.Choice
        }));

    private Button DecisionAction(NativeImportSourceReview source, string label, string id, ImportChoiceKind choice) =>
        Action(label, id, () => ReviseAsync(source, source.Decision with { Choice = choice, Candidate = null, Collision = NativeImportCollisionChoice.None }));

    private void ShowPreview()
    {
        if (model.Review is not { Approval: { } } review)
        {
            Show(Page.Choices);
            return;
        }
        heading.Text = earlierOutcome is null ? "Review the selected import inputs" : "Review the repaired archive";
        body.Children.Add(Table("NativeImport.Review.Decisions", [.. review.Sources.Select(source => new IntakeRow(source.Source.Id,
            source.Source.Name, ModeLabel(source.Decision.Mode), DecisionLabel(source)))],
            ("Source", nameof(IntakeRow.Source), row => row.Source, 1.4),
            ("File operation", nameof(IntakeRow.Status), row => row.Status, 1),
            ("Metadata decision", nameof(IntakeRow.Details), row => row.Details, 1.3)));
        foreach (var source in review.Sources)
        {
            if (source.Plan is not { Duplicate: null } plan || source.Decision.Choice == ImportChoiceKind.Skip) continue;
            var rows = plan.Members.Select((member, index) => new IntakeRow(member.MemberId, source.Members[index].Name,
                member.Proposed.Title, member.Proposed.RelativeAudioPath ?? string.Empty)).ToArray();
            var fileTable = Table($"NativeImport.Review.Members.{source.Source.Ordinal}", rows,
                ("Source member", nameof(IntakeRow.Source), row => row.Source, 1),
                ("Catalog title", nameof(IntakeRow.Status), row => row.Status, 1),
                ("Destination", nameof(IntakeRow.Details), row => row.Details, 1.5));
            body.Children.Add(Card(Panel(Text(source.Source.Name, 16), fileTable)));
        }
        if (earlierOutcome is not null) body.Children.Add(Text("Only the selected failed source will be retried. Earlier results are retained."));
        footer.Children.Add(Action("Back", "NativeImport.Review.Back", CancelAsync));
        footer.Children.Add(Action(earlierOutcome is null ? "Apply reviewed import" : "Import these files", "NativeImport.Apply", ApplyAsync, primary: true));
    }

    private void ShowResults()
    {
        if (CurrentOutcome() is not { } receipt)
        {
            Show(Page.Sources);
            return;
        }
        if (receipt.BatchStage is not null)
        {
            heading.Text = "Import added to the local batch";
            body.Children.Add(Text("Review and commit the library batch to apply the prepared import."));
        }
        else
        {
            heading.Text = earlierOutcome is not null && receipt != earlierOutcome ? "Retry complete" : "Import result";
            var results = receipt.Sources.Select(result => new IntakeRow(result.Source.Id, result.Source.Name,
                ResultLabel(result), ResultDetails(result))).ToArray();
            var table = Table("NativeImport.Results", results, ("Source", nameof(IntakeRow.Source), row => row.Source, 1.1),
                ("Result", nameof(IntakeRow.Status), row => row.Status, 0.8),
                ("Details", nameof(IntakeRow.Details), row => row.Details, 1.6));
            var retry = Action("Retry failed item", "NativeImport.Retry", RetryAsync);
            retry.IsEnabled = false;
            table.SelectionChanged += (_, _) =>
            {
                var selected = (table.SelectedItem as IntakeRow)?.Id;
                failedSource = receipt.Sources.Any(result => result.Source.Id == selected && result.Disposition == NativeImportDisposition.Failed)
                    ? selected : null;
                retry.IsEnabled = failedSource is not null;
            };
            body.Children.Add(table);
            if (receipt.Sources.FirstOrDefault(result => result.Disposition == NativeImportDisposition.Failed) is { } failed)
            {
                table.SelectedItem = results.Single(row => row.Id == failed.Source.Id);
                footer.Children.Add(retry);
            }
        }
        footer.Children.Add(Action("Done", "NativeImport.Done", () =>
        {
            Dialog.IsVisible = false;
            return Task.CompletedTask;
        }, primary: true));
    }

    private static MusicGridControl<IntakeRow> Table(string id, IReadOnlyList<IntakeRow> rows,
        params (string Name, string Path, Func<IntakeRow, string> Text, double Width)[] columns)
    {
        var grid = Named(new MusicGridControl<IntakeRow>
        {
            ItemsSource = rows,
            SelectionMode = DataGridSelectionMode.Single,
            MinHeight = 96,
            MaxHeight = 265
        }, id);
        foreach (var column in columns)
            grid.AddTextColumn(column.Name, column.Path, column.Text, column.Width, textEms: 7);
        return grid;
    }

    private static string DecisionLabel(NativeImportSourceReview source) => source.Decision.Collision switch
    {
        NativeImportCollisionChoice.KeepBoth => "Keep both",
        NativeImportCollisionChoice.Replace => "Replace reviewed duplicate",
        NativeImportCollisionChoice.Skip => "Skip duplicate",
        _ => MetadataDecisionLabel(source)
    };

    private static string MetadataDecisionLabel(NativeImportSourceReview source) => source.Decision.Choice switch
    {
        ImportChoiceKind.UseMatch when source.Decision.Candidate is not null && source.Lookup is { } provider => $"Use match · {provider.Provider.Label}",
        ImportChoiceKind.UseMatch => "Choose a release",
        ImportChoiceKind.KeepTags => "Keep embedded tags",
        ImportChoiceKind.Skip when source.Plan?.Duplicate is not null => "Skip duplicate",
        ImportChoiceKind.Skip => "Skip",
        _ => "Choose how to import"
    };

    private static string ModeLabel(NativeGuidedImportMode mode) => mode switch
    {
        NativeGuidedImportMode.Copy => "Copy",
        NativeGuidedImportMode.Move => "Move",
        NativeGuidedImportMode.InPlace => "In place",
        NativeGuidedImportMode.Retag => "Retag existing track",
        _ => string.Empty
    };

    private static string ResultLabel(NativeImportSourceResult result) => result.Disposition switch
    {
        NativeImportDisposition.Imported => "Imported",
        NativeImportDisposition.Retagged => "Retagged",
        NativeImportDisposition.Replaced => "Replaced",
        NativeImportDisposition.Duplicate when result.ExplicitDuplicateSkip => "Skipped",
        NativeImportDisposition.Duplicate => "Duplicate kept",
        NativeImportDisposition.Skipped => "Skipped",
        NativeImportDisposition.Failed => "Failed",
        _ => "Waiting for verification"
    };

    private static string ResultDetails(NativeImportSourceResult result) => result.Disposition switch
    {
        NativeImportDisposition.Imported => $"{Count(result.Items.Length, "track added", "tracks added")} · {string.Join(", ", result.Files.Select(file => file.RelativePath))}",
        NativeImportDisposition.Replaced => $"{Count(result.Items.Length, "track replaced", "tracks replaced")} · {string.Join(", ", result.Files.Select(file => file.RelativePath))}",
        NativeImportDisposition.Retagged => "Updated the existing catalog item",
        NativeImportDisposition.Duplicate => result.Album is { } album ? $"Kept the existing album · {album.Title}" : "Kept the existing catalog item",
        NativeImportDisposition.Skipped => "Source skipped",
        _ => result.Diagnostic is { } diagnostic ? Diagnostic(diagnostic) : string.Empty
    };

    private static string CandidateLabel(MetadataCandidate candidate) => string.Join(" · ",
        new[] { candidate.Title ?? candidate.Album ?? "Untitled release", candidate.AlbumArtist ?? candidate.Artist,
            candidate.ReleaseDate, candidate.Region }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string Count(int count, string single, string multiple) =>
        count.ToString(CultureInfo.CurrentCulture) + " " + (count == 1 ? single : multiple);

    private static string Diagnostic(string code) => code switch
    {
        "native-import-selection-unsupported" => "Choose audio files, folders or ZIP archives.",
        "native-import-archive-invalid" => "The ZIP archive is unreadable. Repair or replace it before retrying the selected source.",
        "native-import-archive-copy-required" => "Choose Copy to import audio from this archive.",
        "native-import-no-supported-audio" => "This selection contains no supported audio.",
        "native-import-provider-unsupported" => "The current source cannot look up albums.",
        "native-import-match-not-reviewed" => "Choose a proposed release to review its matching tracks.",
        "native-import-match-track-mapping-unavailable" or "native-import-release-details-unavailable" =>
            "The selected release could not be matched to every source track. Choose another release or keep the file tags.",
        "native-import-duplicate" or "native-import-duplicate-requires-skip" => "A matching entry already exists in this catalog.",
        "native-import-inplace-owner-mismatch" => "Choose In place only for files already in the selected library folder.",
        "native-import-approval-stale" or "native-import-review-superseded" or "native-import-review-stale" =>
            "The import review changed. Open the current review before applying.",
        "native-import-replace-target-changed" or "native-import-replace-native-revision-changed" or "native-import-duplicate-review-changed" =>
            "The reviewed duplicate changed. Review the current file and catalog record before choosing Replace.",
        "native-import-replace-target-unavailable" => "Replace requires one exact existing file and catalog record for every selected track.",
        "native-import-replace-restore-pending" => "The original file is protected. Retry the review to restore or verify the existing copy.",
        "native-import-destination-occupied" => "The destination already contains a file. The existing file was preserved.",
        "native-import-source-changed" or "native-import-archive-changed" =>
            "The source changed after review. Review the current source before applying.",
        _ => "The selected source could not be processed. Check its files and review the import again."
    };

    private sealed record IntakeRow(Guid Id, string Source, string Status, string Details);
}
