using System.Collections.Immutable;
using Avalonia.Controls;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

internal sealed partial class DirectPeerSyncView
{
    private readonly StackPanel nativeConflictValues = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 12);
    private StackPanel nativeConflictDetails = null!;
    private Button keepNativeLocal = null!;
    private Button keepNativePeer = null!;
    private DirectNativeConflictReview? reviewedNativeConflict;
    private ImmutableArray<DirectNativeConflictReview> renderedNativeConflicts = [];

    private Control BuildNativeConflictDetails()
    {
        keepNativeLocal = Action("Keep local", "NativeConflict.KeepLocal", model.ResolveNativeConflictCommand);
        keepNativePeer = Action("Keep peer", "NativeConflict.KeepPeer", model.ResolveNativeConflictCommand);
        var defer = Action("Decide later", "NativeConflict.DecideLater");
        defer.Click += (_, _) => ShowNativeConflict(null);
        var actions = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        actions.Children.AddRange([keepNativeLocal, keepNativePeer, defer]);
        nativeConflictDetails = new StackPanel
        {
            IsVisible = false,
            Children = { Heading("Resolve a library conflict"), nativeConflictValues, actions }
        }.WithSpacing(gap: 12);
        return nativeConflictDetails;
    }

    private void ProjectNativeConflicts(DirectPeerAgreementProjection agreement)
    {
        moreConflicts.IsVisible = false;
        ImmutableArray<DirectNativeConflictReview> current = [
            .. model.NativeMetadataConflicts.Select(conflict => (DirectNativeConflictReview)new DirectNativeConflictReview.Metadata(conflict)),
            .. model.NativeAppRecordConflicts.Select(conflict => new DirectNativeConflictReview.AppRecords(conflict)),
            .. model.NativeRatingConflicts.Select(conflict => new DirectNativeConflictReview.Rating(conflict))];
        conflictStatus.Text = current.Any(item => ReviewState(item) == DirectNativeConflictReviewState.AuthorCompeting)
            ? "The peer changed a record again. Review the newer version."
            : current.Any(item => ReviewState(item) == DirectNativeConflictReviewState.AwaitingAuthor)
            ? "Waiting for the other desktop to confirm."
            : model.NativeConflictFeedback switch
        {
            { AwaitingPeer: true } => "Waiting for the other desktop to confirm.",
            { AwaitingPeer: false } => "Resolution applied.",
            _ when current.IsEmpty => agreement.OpenConflicts == 0 ? "No conflicts reported." : "Load conflicts to review the competing versions.",
            _ => $"Conflicts to review · {current.Length}"
        };
        if (!current.SequenceEqual(renderedNativeConflicts, NativeReviewComparer.Instance))
        {
            renderedConflicts = null;
            renderedNativeConflicts = current;
            conflictRows.Children.Clear();
            foreach (var item in current)
            {
                var choose = Action($"Compare versions · {NativeConflictLabel(item)}", $"NativeConflict.{NativeConflictId(item):N}");
                choose.Click += (_, _) => ShowNativeConflict(item);
                conflictRows.Children.Add(choose);
            }
            if (reviewedNativeConflict is { } review)
                ShowNativeConflict(current.FirstOrDefault(item => NativeReviewComparer.Instance.Equals(item, review)));
        }
        ProjectNativeResolution();
    }

    private void ShowNativeConflict(DirectNativeConflictReview? review)
    {
        reviewedNativeConflict = review;
        reviewedConflict = null;
        legacyConflictDetails.IsVisible = false;
        nativeConflictDetails.IsVisible = review is not null;
        nativeConflictValues.Children.Clear();
        switch (review)
        {
            case DirectNativeConflictReview.Metadata metadata:
                var conflict = metadata.Conflict;
                nativeConflictValues.Children.Add(DesktopTheme.StyleDataListHeading(Text(NativeConflictLabel(review))));
                nativeConflictValues.Children.Add(NativeMetadataValues("Local version", conflict.Local));
                nativeConflictValues.Children.Add(NativeMetadataValues("Peer version", conflict.Peer, "Removed from library"));
                if (conflict.AuthorCompetition?.CompetingValue is { } competing)
                    nativeConflictValues.Children.Add(NativeMetadataValues("Newer peer version", competing));
                break;
            case DirectNativeConflictReview.AppRecords records:
                nativeConflictValues.Children.Add(NativeAppValues("Local version", records.Conflict.Local));
                nativeConflictValues.Children.Add(NativeAppValues("Peer version", records.Conflict.Peer));
                if (!records.Conflict.AuthorCompetition.IsDefaultOrEmpty)
                    nativeConflictValues.Children.Add(NativeAppValues("Newer peer version", records.Conflict.AuthorCompetition));
                break;
            case DirectNativeConflictReview.Rating rating:
                nativeConflictValues.Children.Add(DesktopTheme.StyleDataListHeading(Text(NativeConflictLabel(review))));
                nativeConflictValues.Children.Add(NativeRatingValues("Local rating", rating.Conflict.Token.Local.Accepted));
                nativeConflictValues.Children.Add(NativeRatingValues("Peer rating", rating.Conflict.Incoming));
                if (rating.Conflict.AuthorCompetition is { } author)
                    nativeConflictValues.Children.Add(NativeRatingValues("Newer peer rating", author.Accepted));
                break;
        }
        ProjectNativeResolution();
        ProjectSection();
    }

    private void ProjectNativeResolution()
    {
        SetChoice(keepNativeLocal, DirectNativeMetadataChoice.KeepLocal);
        SetChoice(keepNativePeer, DirectNativeMetadataChoice.KeepPeer);

        void SetChoice(Button button, DirectNativeMetadataChoice choice)
        {
            var decision = reviewedNativeConflict is { } review ? new DirectNativeConflictDecision(review, choice) : null;
            button.CommandParameter = decision;
            button.IsEnabled = model.ResolveNativeConflictCommand.CanExecute(decision);
        }
    }

    private static string NativeConflictLabel(DirectNativeConflictReview review) => review switch
    {
        DirectNativeConflictReview.Metadata metadata =>
            metadata.Conflict.Peer?.Title ?? metadata.Conflict.Local?.Title ?? metadata.Conflict.Base?.Title ?? "Library record",
        DirectNativeConflictReview.AppRecords records => records.Conflict.Peer.FirstOrDefault(item => item.RecordId == records.Conflict.HeldRecordId)
            ?.Playlist?.Name ?? records.Conflict.HeldKind switch
            {
                CatalogEntityKind.Playlist => "Playlist",
                CatalogEntityKind.Favorite => "Favorite",
                _ => "Listening history"
            },
        DirectNativeConflictReview.Rating rating => string.IsNullOrWhiteSpace(rating.Conflict.TrackTitle)
            ? $"Track rating · {rating.Conflict.Token.StableTrackId:D}"
            : $"{rating.Conflict.TrackTitle} · Rating",
        _ => "Library record"
    };

    private static DirectNativeConflictReviewState ReviewState(DirectNativeConflictReview review) => review switch
    {
        DirectNativeConflictReview.Metadata metadata => metadata.Conflict.ReviewState,
        DirectNativeConflictReview.AppRecords records => records.Conflict.ReviewState,
        DirectNativeConflictReview.Rating rating => rating.Conflict.ReviewState,
        _ => DirectNativeConflictReviewState.Available
    };

    private static Guid NativeConflictId(DirectNativeConflictReview review) => review switch
    {
        DirectNativeConflictReview.Metadata metadata => metadata.Conflict.Token.ConflictId,
        DirectNativeConflictReview.AppRecords records => records.Conflict.Token.OriginalOperationId,
        DirectNativeConflictReview.Rating rating => rating.Conflict.Token.OriginalOperationId,
        _ => Guid.Empty
    };

    private static Control NativeMetadataValues(string label, NativeEntityRecord? record, string absent = "Record absent")
    {
        var fields = record is null ? absent : string.Join("\n", new[] { record.Title, record.Artist, record.Album, record.Genre }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        return new StackPanel { Children = { Heading(label), Text(fields) } }.WithSpacing(gap: 5);
    }

    private static Control NativeRatingValues(string label, NativeAcceptedTrackRating? accepted)
    {
        var value = accepted switch
        {
            null => "No rating record",
            { Rating: null } => "Rating cleared",
            { Rating: 1 } => "1 star",
            _ => $"{accepted.Rating} stars"
        };
        return new StackPanel { Children = { Heading(label), Text(value) } }.WithSpacing(gap: 5);
    }

    private static Control NativeAppValues(string label, ImmutableArray<DirectNativeAppRecordEdition> editions)
    {
        var values = new StackPanel { Children = { Heading(label) } }.WithSpacing(gap: 5);
        foreach (var edition in editions)
        {
            if (edition.Playlist is { } playlist)
            {
                values.Children.Add(Text($"{playlist.Name} · {playlist.Entries.Length} tracks"));
                var occurrences = string.Join("\n", playlist.Entries.Select((item, position) => item.AlbumContextId is { } album
                    ? $"{position + 1}. Track {item.TrackId:D} · album {album:D}" : $"{position + 1}. Track {item.TrackId:D}"));
                values.Children.Add(new Expander { Header = "Playlist order", Content = new ScrollViewer { Content = Text(occurrences), MaxHeight = 185 } });
            }
            else
            {
                var summary = edition.Listener?.Entity switch
                {
                    ReplicaFavorite => "Favorite",
                    ReplicaPlay play => $"Played {play.PlayedAtUtc.ToLocalTime():g}",
                    _ => edition.Kind == CatalogEntityKind.Favorite ? "Not a favorite" : "Record absent"
                };
                values.Children.Add(Text(summary));
            }
        }
        return values;
    }

    private sealed class NativeReviewComparer : IEqualityComparer<DirectNativeConflictReview>
    {
        internal static NativeReviewComparer Instance { get; } = new();

        public bool Equals(DirectNativeConflictReview? left, DirectNativeConflictReview? right) => (left, right) switch
        {
            (DirectNativeConflictReview.Metadata first, DirectNativeConflictReview.Metadata second) =>
                first.Conflict.Token == second.Conflict.Token && first.Conflict.HasActiveConsent == second.Conflict.HasActiveConsent &&
                first.Conflict.ReviewState == second.Conflict.ReviewState &&
                first.Conflict.AuthorCompetition?.OfferDigest == second.Conflict.AuthorCompetition?.OfferDigest,
            (DirectNativeConflictReview.AppRecords first, DirectNativeConflictReview.AppRecords second) =>
                first.Conflict.Token == second.Conflict.Token && first.Conflict.HasActiveConsent == second.Conflict.HasActiveConsent &&
                first.Conflict.ReviewState == second.Conflict.ReviewState &&
                first.Conflict.AuthorCompetition.IsDefaultOrEmpty == second.Conflict.AuthorCompetition.IsDefaultOrEmpty,
            (DirectNativeConflictReview.Rating first, DirectNativeConflictReview.Rating second) =>
                first.Conflict.Token == second.Conflict.Token && first.Conflict.HasActiveConsent == second.Conflict.HasActiveConsent &&
                first.Conflict.ReviewState == second.Conflict.ReviewState &&
                string.Equals(first.Conflict.TrackTitle, second.Conflict.TrackTitle, StringComparison.Ordinal),
            _ => false
        };

        public int GetHashCode(DirectNativeConflictReview review) => NativeConflictId(review).GetHashCode();
    }
}
