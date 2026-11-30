using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

internal sealed partial class DirectPeerSyncView
{
    private readonly StackPanel reviewContent = new StackPanel().WithSpacing(gap: 8);
    private readonly TextBlock reviewStatus = Text();
    private readonly TextBlock ownCaption = Text();
    private readonly TextBlock peerCaption = Text();
    private readonly TextBlock reviewTerms = Text();
    private readonly SelectableTextBlock ownIdentity = Copyable();
    private readonly SelectableTextBlock peerIdentity = Copyable();
    private readonly SelectableTextBlock fingerprint = Copyable();
    private readonly TextBox compared = new() { PlaceholderText = "Fingerprint displayed on the other desktop", MaxLength = 128 };
    private readonly StackPanel reviewActions = new StackPanel().WithSpacing(gap: 8);
    private Button approve = null!;
    private Button openAgreement = null!;
    private Border reviewCard = null!;
    private DirectPeerProposalReview? displayed;

    /// <summary>Builds the review of both public identities, exact terms and the independently compared fingerprint.</summary>
    /// <remarks>2026-11-30: Require explicit comparison before consent for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
    private Border BuildReview()
    {
        approve = Action("Approve", "Approve", model.DecideProposalCommand);
        var refuse = Action("Decline", "Decline", model.DecideProposalCommand, new DirectPeerProposalChoice(false));
        var close = Action("Close review", "CloseReview", model.ReviewProposalCommand);
        openAgreement = Action("Open agreement", "OpenAgreement");
        openAgreement.Click += (_, _) =>
        {
            if (displayed is not { ProposalId: var id } || !model.SelectAgreementCommand.CanExecute(id))
                return;
            model.ReviewProposalCommand.Execute(null);
            model.SelectAgreementCommand.Execute(id);
        };
        Identity(reviewStatus, "ReviewStatus");
        Identity(ownIdentity, "OwnIdentity");
        Identity(peerIdentity, "PeerIdentity");
        Identity(fingerprint, "Fingerprint");
        Identity(compared, "PeerCode", "Fingerprint displayed on the other desktop");
        compared.TextChanged += (_, _) => ProjectDecision();
        var actions = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        actions.Children.AddRange([approve, refuse]);
        reviewActions.Children.AddRange([compared, actions]);
        reviewContent.Children.AddRange([close, Heading("Review proposal"), reviewStatus, reviewTerms, ownCaption, ownIdentity,
            peerCaption, peerIdentity, Text("Pairing fingerprint"), fingerprint, reviewActions, openAgreement]);
        reviewCard = WorkspaceChrome.Card(reviewContent).WithSpacing(padding: new Thickness(16));
        Identity(reviewCard, "ProposalReview");
        return reviewCard;
    }

    /// <summary>Projects the pinned review independently of the live proposal list.</summary>
    /// <remarks>2026-11-30: Treat each reopened revision as a fresh comparison for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
    private void ProjectReview()
    {
        var review = model.ReviewedProposal;
        if (review is null)
        {
            displayed = null;
            compared.Text = null;
            return;
        }
        if (displayed?.ProposalId != review.ProposalId || displayed?.Revision != review.Revision)
            compared.Text = null;
        displayed = review;
        var userInitiated = model.State?.LocalIdentity?.InstanceId == review.Initiator.InstanceId;
        var own = userInitiated ? review.Initiator : review.Responder;
        var peer = userInitiated ? review.Responder : review.Initiator;
        ownCaption.Text = $"This desktop · {own.InstanceId:D}";
        ownIdentity.Text = own.PublicKeyDigest;
        peerCaption.Text = $"Other desktop · {peer.InstanceId:D}";
        peerIdentity.Text = peer.PublicKeyDigest;
        reviewTerms.Text = TermsText(review.Terms, own.InstanceId, userInitiated) +
            $"\nExpires {review.ExpiresAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}";
        fingerprint.Text = review.Fingerprint;
        var latest = renderedProposals.FirstOrDefault(item => item.ProposalId == review.ProposalId);
        var hasNewRevision = latest is not null && (latest.Revision > review.Revision || latest.Status != review.Status);
        reviewStatus.Text = hasNewRevision ? $"{ProposalStatus(latest!)}. Reopen this proposal to review its current revision." : ProposalStatus(review);
        reviewActions.IsVisible = !hasNewRevision && review is { Status: DirectPeerProposalStatus.Pending, LocallyApproved: false };
        openAgreement.IsVisible = model.State?.Agreements.Any(item => item.AgreementId == review.ProposalId) == true;
        openAgreement.IsEnabled = model.SelectAgreementCommand.CanExecute(review.ProposalId);
        ProjectDecision();
    }

    private void ProjectDecision()
    {
        var choice = new DirectPeerProposalChoice(true, compared.Text);
        approve.CommandParameter = choice;
        approve.IsEnabled = model.DecideProposalCommand.CanExecute(choice);
    }

    private static string ProposalStatus(DirectPeerProposalReview review) => review.Status switch
    {
        DirectPeerProposalStatus.Pending when review.LocallyApproved => "Waiting for the other desktop to approve",
        DirectPeerProposalStatus.Pending when review.RemotelyApproved => "The other desktop approved. Review the proposal",
        DirectPeerProposalStatus.Pending => "Approval pending",
        DirectPeerProposalStatus.Accepted => "Approved by both desktops",
        DirectPeerProposalStatus.Refused => "Declined",
        DirectPeerProposalStatus.Expired => "Expired",
        DirectPeerProposalStatus.Revoked => "Revoked",
        _ => "Proposal unavailable"
    };

    private static string TermsText(DirectPeerTerms terms, Guid local, bool initiator)
    {
        var names = new List<string>();
        if (terms.RecordKinds.HasFlag(DirectPeerRecordKinds.Catalog)) names.Add("library metadata");
        if (terms.RecordKinds.HasFlag(DirectPeerRecordKinds.Playlist)) names.Add("playlists");
        if (terms.RecordKinds.HasFlag(DirectPeerRecordKinds.Favorite)) names.Add("favorites");
        if (terms.RecordKinds.HasFlag(DirectPeerRecordKinds.ListeningHistory)) names.Add("listening history");
        var audio = terms.AudioDirections switch
        {
            DirectPeerDirections.None => "Audio requests are off.",
            BothDirections => "Both desktops can request audio.",
            var direction when direction == (initiator ? DirectPeerDirections.InitiatorToResponder : DirectPeerDirections.ResponderToInitiator) =>
                "The other desktop can request audio from this desktop.",
            _ => "This desktop can request audio from the other desktop."
        };
        var source = terms.BaselineSourceId == local ? "This desktop supplies the initial library." : "The other desktop supplies the initial library.";
        return $"Library {terms.LibraryId:D}\n{source}\nRecords shared both ways are {string.Join(", ", names)}.\n{audio}";
    }

    private static SelectableTextBlock Copyable() => new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("monospace") };
}
