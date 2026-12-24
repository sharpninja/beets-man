using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

internal sealed partial class NativeMaintenanceReviewPanel
{
    private StackPanel? editFields;
    private StackPanel? repointFields;

    private void Render()
    {
        if (!Dialog.IsVisible)
            return;
        body.Children.Clear();
        dialogActions.Clear();
        rendering = true;
        try
        {
            switch (page)
            {
                case Page.Edit:
                    ShowEdit();
                    break;
                case Page.Organization:
                    ShowOrganization();
                    break;
                case Page.Operations:
                    ShowOperations();
                    break;
                case Page.Repoint:
                    ShowRepoint();
                    break;
                case Page.Review:
                    ShowReview();
                    break;
                case Page.Paths:
                    ShowPaths();
                    break;
                case Page.TagDirection:
                    ShowTagDirections();
                    break;
                case Page.Tags:
                    ShowTagReview();
                    break;
            }
        }
        finally
        {
            rendering = false;
        }
        if (localIssue is { } issue)
            body.Children.Add(Named(Text(issue), "Feedback"));
        else if (model.Failure is { } failure)
            body.Children.Add(Named(Text(FailureText(failure.Code ?? failure.Issues.FirstOrDefault()?.Code)), "Feedback"));
    }

    private void ShowEdit()
    {
        Heading("Edit native library tags", SelectionLabel());
        editFields ??= Panel(Text("Update"), targetKind, Text("Field"), field, Text("New value"), fieldValue, Text("Write direction"), direction);
        body.Children.Add(editFields);
        Footer(Action("Cancel", "Cancel", CancelAsync), Action("Review changes", "Review", EditAsync, primary: true));
    }

    private void ShowOrganization()
    {
        Heading("Review organization", SelectionLabel());
        body.Children.Add(Details("Naming", "Use the selected library’s effective beets path rules."));
        Footer(Action("Back", "Cancel", CancelAsync),
            Action("Copy files", "Organization.Copy", () => ChooseAsync(NativeMaintenanceAction.Copy)),
            Action("Move files", "Organization.Move", () => ChooseAsync(NativeMaintenanceAction.Move), primary: true));
    }

    private void ShowOperations()
    {
        Heading("Choose a library operation", SelectionLabel());
        body.Children.Add(Panel(
            Details("Move file", "Move the audio and update its catalog path."),
            Details("Repoint", "Keep the files and change the catalog path."),
            Details("Remove record", "Remove the catalog entry and keep the audio."),
            Details("Delete audio", "Review deletion of the exact audio and catalog records.")));
        Footer(Action("Back", "Cancel", CancelAsync),
            Action("Move file", "Operations.Move", () => ChooseAsync(NativeMaintenanceAction.Move)),
            Action("Copy file", "Operations.Copy", () => ChooseAsync(NativeMaintenanceAction.Copy)),
            Action("Repoint", "Operations.Repoint", () => ChooseAsync(NativeMaintenanceAction.Repoint), enabled: pinned?.Recordings.Length == 1),
            Action("Remove record", "Operations.Remove", () => ChooseAsync(NativeMaintenanceAction.RemoveCatalog)),
            Action("Delete audio", "Operations.Delete", () => ChooseAsync(NativeMaintenanceAction.DeleteAudio)));
    }

    private void ShowRepoint()
    {
        Heading("Repoint recording", SelectionLabel());
        repointFields ??= Panel(Text("Existing destination"), repointPath);
        body.Children.Add(repointFields);
        Footer(Action("Cancel", "Cancel", CancelAsync), Action("Review catalog path", "Repoint.Review", RepointAsync, primary: true));
    }

    private void ShowReview()
    {
        if (model.MaintenanceReview is not { } review)
            return;
        if (model.MaintenanceResult is { Status: NativeMaintenanceStatus.Applied or NativeMaintenanceStatus.Staged } result)
        {
            ShowMaintenanceResult(review, result);
            return;
        }

        var stale = model.MaintenanceResult?.Status is NativeMaintenanceStatus.Stale or NativeMaintenanceStatus.CollisionChanged;
        var heading = stale ? "Refresh the library selection" :
            refreshed ? "Review refreshed library changes" : ReviewTitle(review);
        Heading(heading, ReviewLabel(review));

        if (stale)
            body.Children.Add(Details("Review status", model.MaintenanceResult?.Status == NativeMaintenanceStatus.CollisionChanged
                ? "A destination or collision decision changed after this preview." : "A reviewed library record, file or naming rule changed."));
        if (review.Action == NativeMaintenanceAction.WriteCatalogTags)
        {
            body.Children.Add(Details("Write direction", "Catalog tags to selected files"));
            AddFieldList(review.Albums.Concat(review.Items.Select(item => item.Entity)));
            if (refreshed && !stale)
                body.Children.Add(Details("Review version", "Current · New confirmation required"));
        }
        else
            body.Children.Add(Details("Audio effect", AudioEffect(review.Action)));

        if (review.Items.Length == 1)
        {
            var target = review.Items[0];
            body.Children.Add(Details("Current catalog path", target.Entity.Before.RelativeAudioPath ?? "Unavailable"));
            if (target.ProposedPath is { } path)
                body.Children.Add(Details("Resulting path", path));
            if (review.Action is NativeMaintenanceAction.RemoveCatalog or NativeMaintenanceAction.DeleteAudio)
                body.Children.Add(Details("Resulting catalog record", "None"));
        }
        else
            body.Children.Add(Details("Affected paths", $"{review.Items.Length} reviewed paths relative to the Music folder"));

        AddCollisionChoices(review, stale);
        var ready = !stale && review.Collisions.All(collision => collision.Disposition == NativeMaintenanceDisposition.KeepBoth);
        if (review.Action == NativeMaintenanceAction.DeleteAudio)
        {
            ready &= model.DeletionConsent?.Version == review.Version;
            body.Children.Add(Details("Separate approval", ready
                ? "Audio deletion is approved for this exact review." : "Approve deletion for the listed audio files before confirming."));
        }

        var actions = new List<Control>
        {
            Action("Cancel", "Cancel", CancelAsync),
            Action(review.Action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Copy ? "View reviewed paths" : "View affected paths",
                "ViewPaths", ShowPathsAsync)
        };
        if (review.Action == NativeMaintenanceAction.WriteCatalogTags && !stale)
            actions.Add(Action("Organize selection", "OrganizeSelection", () => ChooseAsync(NativeMaintenanceAction.Move)));
        if (review is { Action: NativeMaintenanceAction.Move, Items.Length: > 1 } &&
            library.MusicResult?.Category is CatalogCategory.Tracks or CatalogCategory.Search && !stale)
        {
            var first = review.Items[0];
            actions.Add(Action($"Review {first.Entity.Before.Title} only", "Narrow", () => NarrowOrganizationAsync(first)));
        }
        if (stale)
            actions.Add(Action("Refresh preview", "Refresh", RefreshAsync, primary: true));
        else if (model.Failure is { CanRetry: true, RequestType: { } requestType } &&
                 (requestType == typeof(ConfirmNativeMaintenance) || requestType == typeof(ResumeNativeMaintenance)))
            actions.Add(Action("Retry reviewed operation", "Resume", () => model.ResumeMaintenanceCommand.ExecuteAsync(null), primary: true));
        else if (review.Action == NativeMaintenanceAction.DeleteAudio && !ready)
            actions.Add(Action("Approve audio deletion", "ApproveDeletion", () => model.ApproveDeletionCommand.ExecuteAsync(null), primary: true));
        else
            actions.Add(Action(ApplyLabel(review, refreshed), "Apply", () => model.ConfirmMaintenanceCommand.ExecuteAsync(null), primary: true, enabled: ready));
        Footer([.. actions]);
    }

    private void AddCollisionChoices(NativeMaintenanceReview review, bool stale)
    {
        foreach (var collision in review.Collisions)
        {
            var kept = collision.Disposition == NativeMaintenanceDisposition.KeepBoth;
            var heading = Details("Collision", $"{collision.Occupied.RelativePath} already exists.");
            var detail = Details("Reviewed resolution", kept
                ? $"Keep both files. Use {collision.ResolvedPath}." : "Choose how to handle the existing file before applying.");
            var id = collision.ItemId.ToString("N", System.Globalization.CultureInfo.InvariantCulture);
            var change = kept ? NativeMaintenanceDisposition.Unresolved : NativeMaintenanceDisposition.KeepBoth;
            body.Children.Add(Panel(heading, detail, Action(kept ? "Clear reviewed choice" : "Keep both",
                $"Collision.{id}.{change}", () => model.ResolveCollisionCommand.ExecuteAsync(
                    new(review.Version, collision.ItemId, collision.Revision, change)), enabled: !stale)));
        }
    }

    private void ShowPaths()
    {
        if (model.MaintenanceReview is not { } review)
            return;
        Heading("Review affected paths", ReviewLabel(review));
        var paths = review.Items.Select((item, index) => new ReviewPath(index + 1, item.Entity.Before.Title,
            item.Entity.Before.RelativeAudioPath ?? "Unavailable", item.ProposedPath, AudioEffect(review.Action))).ToArray();
        var list = Named(new ListBox
        {
            ItemsSource = paths,
            MinHeight = 130,
            MaxHeight = 345,
            ItemTemplate = new FuncDataTemplate<ReviewPath>((item, _) => item is null ? new TextBlock() :
                Panel(Text($"{item.Position}. {item.Title}"), Text(item.Source), item.Destination is { } destination
                    ? Text($"Resulting path: {destination}") : Text(item.Effect)))
        }, "Paths");
        body.Children.Add(list);
        Footer(Action("Back to review", "Paths.Back", CancelAsync, primary: true));
    }

    private Task ShowPathsAsync()
    {
        page = Page.Paths;
        scroll.Offset = default;
        return Task.CompletedTask;
    }

    /// <summary>Shows the completed stock and file effects from the exact applied review.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove displays the verified retained audio in the catalog-only removal result.</remarks>
    private void ShowMaintenanceResult(NativeMaintenanceReview review, NativeMaintenanceResult result)
    {
        var staged = result.Status == NativeMaintenanceStatus.Staged;
        Heading(staged ? "Changes staged for batch review" : ResultHeading(review.Action), ReviewLabel(review));
        if (staged)
            body.Children.Add(Text("The local batch holds the approved changes. Review and commit the batch to apply them."));
        else
        {
            var confirmed = result.VerifiedItems.ToHashSet();
            body.Children.Add(Details("Verified recordings", $"{confirmed.Count} of {review.Items.Length}"));
            foreach (var album in review.Albums)
            {
                var targets = review.Items.Where(item => item.AlbumId == album.StableId).ToArray();
                if (targets.Length == 0)
                    continue;
                body.Children.Add(Details(album.Before.Title,
                    $"{targets.Count(item => confirmed.Contains(item.Entity.StableId))} of {targets.Length} verified"));
            }
            if (review.Items.Length == 1)
            {
                var item = review.Items[0];
                if (item.ProposedPath is { } destination)
                    body.Children.Add(Details("Verified path", destination));
                if (review.Action == NativeMaintenanceAction.RemoveCatalog && confirmed.Contains(item.Entity.StableId))
                {
                    body.Children.Add(Details("Catalog record", $"{item.Entity.Before.Title} · Removed"));
                    if (item.Source is { } retained)
                    {
                        body.Children.Add(Details("Audio file", retained.RelativePath));
                        body.Children.Add(Details("Audio effect", "File retained at original path"));
                    }
                }
            }
            foreach (var collision in review.Collisions)
                body.Children.Add(Details("Existing file preserved", collision.Occupied.RelativePath));
        }
        Footer(Action("Done", "Done", CancelAsync, primary: true));
    }

    private void ShowTagDirections()
    {
        Heading("Choose a file tag operation", SelectionLabel());
        var allowed = pinned is { SingleRoot.Record.NativeEntityRevision: > 0, Recordings.Length: 1 };
        body.Children.Add(Details("Read file tags into catalog", "Review the embedded values as changes to the native catalog."));
        body.Children.Add(Details("Write catalog tags to file", "Review the catalog values as changes to the selected audio file."));
        Footer(Action("Back", "Cancel", CancelAsync),
            Action("Read file tags", "Tag.Read", () => OpenSelectedTagsAsync(writeFile: false), enabled: allowed),
            Action("Write file tags", "Tag.Write", () => OpenSelectedTagsAsync(writeFile: true), enabled: allowed));
    }

    private void ShowTagReview()
    {
        if (model.TagReview is not { } review || visibleTagReview != review.ReviewId)
        {
            Heading("Review file tags", SelectionLabel());
            Footer(Action("Cancel", "Tag.Cancel", CancelAsync));
            return;
        }

        var title = review.Direction switch
        {
            NativeTagEffectDirection.FileToCatalog => "Read file tags into catalog",
            NativeTagEffectDirection.CatalogToFile => "Write catalog tags to file",
            _ => "Review native catalog fields"
        };
        Heading(model.TagReceipt?.Status switch
        {
            NativeTagEffectStatus.Staged => "Tag changes staged for batch review",
            NativeTagEffectStatus.Applied => "Reviewed tag changes applied",
            _ => title
        }, review.Targets.Length == 1 ? review.Targets[0].Entity.Before.Title : $"{review.Targets.Length} reviewed records");
        foreach (var target in review.Targets)
        {
            var entity = target.Entity;
            body.Children.Add(Details(entity.Before.Kind == NativeEntityKind.Album ? "Native catalog album" : "Native catalog item", entity.Before.Title));
            if (target.ObservedMedia is { } file)
                body.Children.Add(Details(review.Direction == NativeTagEffectDirection.FileToCatalog ? "Source file" : "Reviewed audio file",
                    file.RelativePath));
        }
        AddFieldList(review.Targets.Select(target => target.Entity));
        if (model.TagReceipt is not null)
        {
            Footer(Action("Done", "Tag.Done", CancelAsync, primary: true));
            return;
        }
        var applyLabel = review.Direction == NativeTagEffectDirection.FileToCatalog ? "Update catalog from file" :
            review.Direction == NativeTagEffectDirection.CatalogToFile ? "Write reviewed file tags" : "Apply catalog changes";
        Footer(Action("Cancel", "Tag.Cancel", CancelAsync),
            Action(applyLabel, "Tag.Apply", () => model.ApplyTagsCommand.ExecuteAsync(null), primary: true));
    }

    private void AddFieldList(IEnumerable<NativeMaintenanceEntity> entities)
    {
        foreach (var entity in entities)
            foreach (var field in entity.Fields)
                body.Children.Add(Details($"{entity.Before.Title} · {FieldName(field.Proposed.Name)}",
                    $"{field.Before?.Value ?? "No value"} → {field.Proposed.Value ?? "No value"}"));
    }

    private string SelectionLabel() => pinned is { } selection
        ? selection.SingleRoot?.Record.Title is { Length: > 0 } title ? title : $"{selection.Recordings.Length} selected recordings"
        : string.Empty;

    private void Heading(string title, string subtitle)
    {
        body.Children.Add(Named(Text(title, 25), "Heading"));
        if (!string.IsNullOrWhiteSpace(subtitle))
            body.Children.Add(Named(Text(subtitle), "Selection"));
    }

    private void Footer(params Control[] contents)
    {
        var row = Actions(contents);
        row.HorizontalAlignment = HorizontalAlignment.Right;
        body.Children.Add(row);
    }

    private static string ReviewLabel(NativeMaintenanceReview review) =>
        review.Items.Length == 1 ? review.Items[0].Entity.Before.Title :
            $"{review.Albums.Length} albums · {review.Items.Length} recordings";

    private static string ReviewTitle(NativeMaintenanceReview review) => review.Action switch
    {
        NativeMaintenanceAction.WriteCatalogTags => "Review native library changes",
        NativeMaintenanceAction.Move when review.Items.Length == 1 => "Move recording",
        NativeMaintenanceAction.Move or NativeMaintenanceAction.Copy => "Review organization",
        NativeMaintenanceAction.Repoint => "Repoint recording",
        NativeMaintenanceAction.RemoveCatalog => "Remove catalog entry",
        _ => "Review audio deletion"
    };

    private static string ResultHeading(NativeMaintenanceAction action) => action switch
    {
        NativeMaintenanceAction.Move => "Reviewed move complete",
        NativeMaintenanceAction.Copy => "Reviewed copy complete",
        NativeMaintenanceAction.Repoint => "Reviewed catalog path updated",
        NativeMaintenanceAction.RemoveCatalog => "Reviewed catalog removal complete",
        NativeMaintenanceAction.DeleteAudio => "Reviewed audio deletion complete",
        _ => "Reviewed changes applied"
    };

    private static string ApplyLabel(NativeMaintenanceReview review, bool refreshedReview) => review.Action switch
    {
        NativeMaintenanceAction.Move => review.Items.Length == 1 ? "Move reviewed file" : "Move reviewed files",
        NativeMaintenanceAction.Copy => review.Items.Length == 1 ? "Copy reviewed file" : "Copy reviewed files",
        NativeMaintenanceAction.Repoint => "Apply catalog path",
        NativeMaintenanceAction.RemoveCatalog => "Remove record only",
        NativeMaintenanceAction.DeleteAudio => "Delete reviewed audio",
        _ => refreshedReview ? "Apply refreshed changes" : "Apply reviewed change"
    };

    private static string AudioEffect(NativeMaintenanceAction action) => action switch
    {
        NativeMaintenanceAction.Move => "Move the source to the reviewed path and update its catalog record.",
        NativeMaintenanceAction.Copy => "Create the reviewed copy and keep the original audio and catalog path.",
        NativeMaintenanceAction.Repoint => "Keep the source and the verified destination audio files.",
        NativeMaintenanceAction.RemoveCatalog => "Keep the exact audio at its current path.",
        NativeMaintenanceAction.DeleteAudio => "Delete the listed audio files and their catalog records after separate approval.",
        _ => "Write the reviewed catalog fields to the selected audio files."
    };

    private static string FieldName(string field) => field switch
    {
        "genre" => "Genre",
        "year" => "Year",
        "albumartist" => "Album artist",
        _ => field
    };

    private static string FailureText(string? code) => code switch
    {
        "native-maintenance-repoint-content-mismatch" => "The existing file must match the audio in the reviewed recording.",
        "native-maintenance-source-file-missing" => "The reviewed recording’s audio file is unavailable.",
        "native-maintenance-source-is-destination" => "The configured destination conflicts with an existing reviewed source.",
        "native-maintenance-batch-resume-required" => "Resume the approved library batch to complete this review.",
        "native-management-write-unavailable" => "The selected library is unavailable for changes.",
        "native-maintenance-review-stale" or "stale-music-grid-result" => "Refresh the selection and review the exact changes again.",
        "native-maintenance-collision-changed" => "The destination changed. Refresh the preview and verify the current paths.",
        _ => "The current review could not be completed. Check the selected recordings and retry."
    };

    private static StackPanel Details(string label, string value) => Panel(Text(label, 16), Text(value));

    private static StackPanel Panel(params Control[] contents)
    {
        var panel = new StackPanel().WithSpacing(gap: 6);
        panel.Children.AddRange(contents);
        return panel;
    }

    private static WrapPanel Actions(params Control[] contents)
    {
        var panel = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 8);
        panel.Children.AddRange(contents);
        return panel;
    }

    private static TextBlock Text(string value, int size = 14) => new()
    {
        Text = value,
        FontSize = size,
        FontWeight = size >= 16 ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap
    };

    private sealed record ReviewPath(int Position, string Title, string Source, string? Destination, string Effect);
}
