using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

internal sealed partial class ReplicaRecordsPanel
{
    private readonly TextBlock ratingTrack = Named(Heading(null, 16), "Records.Rating.Track");
    private readonly TextBlock ratingStatus = Named(Text(), "Records.Rating.Status");
    private readonly TextBlock localRating = Named(Text(), "Records.Rating.Local");
    private readonly TextBlock hostRating = Named(Text(), "Records.Rating.Host");
    private readonly Border ratingReviewCard = Named(new Border(), "Records.Rating.Review");
    private readonly StackPanel ratingConflictPanel = Named(Panel(), "Records.Rating");
    private readonly Button openRating = Named(new Button { Content = "Review conflict" }, "Records.Rating.Compare");
    private readonly Button keepLocalRating = Named(new Button { Content = "Keep local" }, "Records.Rating.KeepLocal");
    private readonly Button keepHostRating = Named(new Button { Content = "Keep host" }, "Records.Rating.KeepHost");
    private readonly Button deferRating = Named(new Button { Content = "Defer" }, "Records.Rating.Defer");
    private readonly Button retryRating = Named(new Button { Content = "Retry original decision" }, "Records.Rating.Retry");

    private void AddRegisteredRatingReview()
    {
        openRating.Command = model.OpenRegisteredRatingReviewCommand;
        keepLocalRating.Command = model.ResolveRegisteredRatingCommand;
        keepHostRating.Command = model.ResolveRegisteredRatingCommand;
        deferRating.Command = model.DeferRegisteredRatingReviewCommand;
        retryRating.Command = model.RetryRegisteredRatingCommand;
        var versions = new Grid { ColumnDefinitions = new("*,*") }.WithSpacing(columnGap: 16);
        AddAt(versions, 0, Panel(Heading("Local version", 16), localRating));
        AddAt(versions, 1, Panel(Heading("Host version", 16), hostRating));
        var choices = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { deferRating, keepLocalRating, keepHostRating } };
        ratingReviewCard.Child = Panel(versions, choices);
        ratingConflictPanel.Children.AddRange([Heading("Track rating conflict", 18), ratingTrack, ratingStatus,
            Actions(openRating, retryRating), ratingReviewCard]);
        Children.Add(ratingConflictPanel);
    }

    private void ProjectRegisteredRatingReview()
    {
        var review = model.CurrentRegisteredRatingReview;
        ratingConflictPanel.IsVisible = review is not null;
        if (review is null)
        {
            keepLocalRating.CommandParameter = null;
            keepHostRating.CommandParameter = null;
            retryRating.CommandParameter = null;
            return;
        }

        ratingTrack.Text = model.RegisteredRatingTrackTitle ?? review.Original.StableTrackId.ToString("D", CultureInfo.InvariantCulture);
        ratingStatus.Text = review.IsAwaitingHost ? "Waiting for the Host to confirm the original decision."
            : model.IsRegisteredRatingReviewOpen ? string.Empty : "The conflict remains open.";
        ratingStatus.IsVisible = !string.IsNullOrEmpty(ratingStatus.Text);
        openRating.IsVisible = !model.IsRegisteredRatingReviewOpen;
        openRating.IsEnabled = deferRating.IsEnabled = !model.IsWriting;
        retryRating.IsVisible = review.IsAwaitingHost;
        retryRating.CommandParameter = review;
        ratingReviewCard.IsVisible = model.IsRegisteredRatingReviewOpen;
        localRating.Text = FormatRatingVersion(review.Local);
        hostRating.Text = review.Host is { } host ? FormatRatingVersion(host.Host) : "Host version unavailable";
        keepLocalRating.CommandParameter = new ResolveRegisteredNativeRatingConflict(review, RegisteredNativeAppConflictChoice.KeepLocal);
        keepHostRating.CommandParameter = new ResolveRegisteredNativeRatingConflict(review, RegisteredNativeAppConflictChoice.KeepHost);
    }

    private static string FormatRatingVersion(RegisteredNativeRatingOwner version) => version.Accepted switch
    {
        null => string.Create(CultureInfo.CurrentCulture, $"No rating saved (track revision {version.ItemRevision})"),
        { Rating: null } cleared => string.Create(CultureInfo.CurrentCulture,
            $"Rating cleared (rating revision {cleared.AcceptedTrackRevision}, track revision {version.ItemRevision})"),
        { Rating: var stars } accepted => string.Create(CultureInfo.CurrentCulture,
            $"{stars} / 5 stars (rating revision {accepted.AcceptedTrackRevision}, track revision {version.ItemRevision})")
    };
}
