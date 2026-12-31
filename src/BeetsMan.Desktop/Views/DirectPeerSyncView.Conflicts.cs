using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

internal sealed partial class DirectPeerSyncView
{
    private static readonly JsonSerializerOptions IndentedRecord = new() { WriteIndented = true };
    private readonly StackPanel conflictArea = new StackPanel().WithSpacing(gap: 8);
    private readonly StackPanel conflictRows = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 6);
    private readonly StackPanel conflictVersions = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 8);
    private readonly TextBlock conflictStatus = Text();
    private readonly TextBlock conflictCaption = Text();
    private Button reloadConflicts = null!;
    private Button moreConflicts = null!;
    private Button resolveConflict = null!;
    private Border conflictReview = null!;
    private StackPanel legacyConflictDetails = null!;
    private DirectPeerConflictPage? renderedConflicts;
    private DirectPeerConflict? reviewedConflict;
    private DirectPeerVersionId? selectedVersion;

    /// <summary>Builds retained conflict browsing, exact head inspection, and an explicit resolution action.</summary>
    /// <remarks>2026-11-30: Bind FR-PEERSYNC-001#ac-committed-records to the immutable competing values.</remarks>
    private Control BuildConflicts()
    {
        reloadConflicts = Action("Load conflicts", "LoadConflicts", model.LoadConflictsCommand);
        moreConflicts = Action("Next page", "MoreConflicts", model.LoadConflictsCommand);
        resolveConflict = Action("Keep selected version", "ResolveConflict", model.ResolveConflictCommand);
        var close = Action("Close versions", "CloseConflict");
        close.Click += (_, _) => ShowConflict(null);
        Identity(conflictStatus, "Conflicts.Status");
        legacyConflictDetails = new StackPanel { Children = { close, Heading("Compare conflicting versions"), conflictCaption, conflictVersions, resolveConflict } }
            .WithSpacing(gap: 10);
        var review = new StackPanel { Children = { legacyConflictDetails, BuildNativeConflictDetails() } };
        conflictReview = WorkspaceChrome.Card(review).WithSpacing(padding: new Thickness(12));
        conflictArea.Children.AddRange([Heading("Conflicts"), conflictStatus, reloadConflicts, conflictRows, moreConflicts]);
        return conflictArea;
    }

    private void ProjectConflicts(DirectPeerAgreementProjection agreement)
    {
        conflictArea.IsVisible = agreement.SyncStage is DirectPeerSyncStage.Incremental or DirectPeerSyncStage.Revoked ||
            agreement.NativeReplica is { MetadataReady: true };
        reloadConflicts.IsEnabled = model.LoadConflictsCommand.CanExecute(null);
        if (agreement.Terms.IsCompleteNativeReplica)
        {
            ProjectNativeConflicts(agreement);
            return;
        }
        if (reviewedNativeConflict is not null)
            ShowNativeConflict(null);
        if (!renderedNativeConflicts.IsEmpty)
        {
            renderedNativeConflicts = [];
            renderedConflicts = null;
            conflictRows.Children.Clear();
        }
        var page = model.Conflicts;
        conflictStatus.Text = page?.Conflicts.IsEmpty == true ? "No conflicts on this page." :
            agreement.OpenConflicts == 0 ? "No conflicts reported." : $"Conflicts to review · {agreement.OpenConflicts}";
        moreConflicts.CommandParameter = page?.NextCursor;
        moreConflicts.IsVisible = page?.NextCursor is not null;
        if (!ReferenceEquals(renderedConflicts, page))
        {
            renderedConflicts = page;
            conflictRows.Children.Clear();
            foreach (var item in page?.Conflicts ?? [])
            {
                var choose = Action($"Compare versions · {ConflictName(item)}", $"Conflict.{item.Id}");
                choose.Click += (_, _) => ShowConflict(item);
                conflictRows.Children.Add(choose);
            }
            if (reviewedConflict is { } review && page?.Conflicts.Contains(review) != true)
                ShowConflict(null);
        }
        ProjectResolution();
    }

    private void ShowConflict(DirectPeerConflict? review)
    {
        reviewedConflict = review;
        reviewedNativeConflict = null;
        legacyConflictDetails.IsVisible = true;
        nativeConflictDetails.IsVisible = false;
        selectedVersion = null;
        conflictVersions.Children.Clear();
        foreach (var head in review?.Heads ?? [])
        {
            var local = model.State?.LocalIdentity?.InstanceId == head.Id.OriginId;
            var summary = Text(VersionText(head));
            Identity(summary, $"Version.{head.Id.OperationId:N}");
            var choose = new RadioButton { Content = local ? "Keep this desktop’s version" : "Keep the other desktop’s version",
                GroupName = "DirectSync.Conflict", IsChecked = false };
            Identity(choose, $"Keep.{head.Id.OperationId:N}");
            choose.IsCheckedChanged += (_, _) =>
            {
                if (choose.IsChecked == true)
                    selectedVersion = head.Id;
                else if (selectedVersion == head.Id)
                    selectedVersion = null;
                ProjectResolution();
            };
            var record = Copyable();
            record.Text = RecordFields(head);
            var details = new ScrollViewer { MaxHeight = 210, Content = record };
            var fields = new Expander { Header = "Record fields", Content = details };
            var source = Text($"Origin {head.Id.OriginId:D}\nVersion {head.Id.OperationId:D}");
            conflictVersions.Children.Add(new StackPanel { Children = { choose, summary, source, fields } }.WithSpacing(gap: 5));
        }
        conflictCaption.Text = review is null ? null : $"{ConflictName(review)} · revision {review.Revision}";
        ProjectResolution();
        ProjectSection();
    }

    private void ProjectResolution()
    {
        var choice = reviewedConflict is { } review && selectedVersion is { } version
            ? new DirectPeerConflictChoice(review, new DirectPeerResolution.Keep(version)) : null;
        resolveConflict.CommandParameter = choice;
        resolveConflict.IsEnabled = model.ResolveConflictCommand.CanExecute(choice);
    }

    private static string ConflictName(DirectPeerConflict conflict) => conflict.Heads.Select(ReadVersion)
        .Select(change => change?.Entity switch
        {
            ReplicaTrack track => track.Title,
            ReplicaPlaylist playlist => playlist.Name,
            ReplicaAlbum album => album.Title,
            ReplicaArtist artist => artist.Name,
            _ => null
        }).FirstOrDefault(title => !string.IsNullOrEmpty(title)) ?? $"Record {conflict.RecordId:D}";

    private static string VersionText(DirectPeerVersion version) => version.Value.Tombstone ? "Remove this record" : ReadVersion(version)?.Entity switch
    {
        ReplicaTrack track => $"{track.Title}\nRating {track.Rating?.ToString(System.Globalization.CultureInfo.CurrentCulture) ?? "unrated"} · {track.RelativePath}",
        ReplicaAlbum album => album.Title,
        ReplicaArtist artist => artist.Name,
        ReplicaPlaylist playlist => $"{playlist.Name} · {playlist.Entries.Length} entries",
        ReplicaFavorite => "Keep as a favorite",
        ReplicaPlay play => $"Played {play.PlayedAtUtc.ToLocalTime():g}",
        _ => "Record value unavailable"
    };

    private static CatalogFeedChange? ReadVersion(DirectPeerVersion version)
    {
        try { return JsonSerializer.Deserialize<CatalogFeedChange>(version.Value.CanonicalValue.AsSpan()); }
        catch (JsonException) { return null; }
    }

    private static string RecordFields(DirectPeerVersion version)
    {
        try
        {
            using var document = JsonDocument.Parse(version.Value.CanonicalValue.AsMemory());
            return JsonSerializer.Serialize(document.RootElement, IndentedRecord);
        }
        catch (JsonException) { return "Record fields unavailable"; }
    }
}
