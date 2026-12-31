using System.Collections.Immutable;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeetsMan.Desktop.Views;

/// <summary>Connects the standalone Sync workspace to the approved direct peer CQRS workflow.</summary>
/// <remarks>2026-11-30: Show discovery and immutable consent for FR-PEERSYNC-001#ac-discovery, ac-mutual-agreement, and ac-library-baseline.</remarks>
internal sealed partial class DirectPeerSyncView : ScrollViewer
{
    private const string ControlPrefix = "DirectSync.";
    private const DirectPeerDirections BothDirections = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
    private const DirectPeerRecordKinds CompleteLibraryRecords = DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
        DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1;
    private readonly DirectPeerSyncViewModel model;
    private readonly ShellViewModel shell;
    private readonly ILogger logger;
    private readonly StackPanel content = new StackPanel().WithSpacing(gap: 14, margin: new Thickness(24));
    private readonly StackPanel overview = new StackPanel().WithSpacing(gap: 14);
    private readonly StackPanel peers = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 6);
    private readonly StackPanel proposals = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 6);
    private readonly TextBlock discoveryStatus = Text();
    private readonly TextBlock failure = Text();
    private readonly TextBlock candidateStatus = Text();
    private readonly TextBlock sharingSummary = Text();
    private readonly CheckBox catalogRecords = Choice("Library metadata", "Records.Catalog", true);
    private readonly CheckBox playlistRecords = Choice("Playlists", "Records.Playlists", true);
    private readonly CheckBox favoriteRecords = Choice("Favorites", "Records.Favorites", false);
    private readonly CheckBox historyRecords = Choice("Listening history", "Records.History", false);
    private readonly CheckBox sendAudio = Choice("Allow the other desktop to request audio from me", "Audio.Send", false);
    private readonly CheckBox receiveAudio = Choice("Allow me to request audio from the other desktop", "Audio.Receive", false);
    private readonly Button discover;
    private readonly Button retryDiscovery;
    private readonly Button enrollWithHost = Action("Enroll with registered host", "EnrollRegisteredHost");
    private readonly Button propose;
    private readonly Border offerCard;
    private ImmutableArray<DirectPeerCandidate> renderedPeers = [];
    private ImmutableArray<DirectPeerProposalReview> renderedProposals = [];
    private Guid? candidateId;
    private Cursor? wait;
    private CancellationTokenSource? visibleLifetime;
    private bool attached;
    private Control? currentSection;

    internal DirectPeerSyncView(DirectPeerSyncViewModel model, ShellViewModel shell, ILogger? logger = null)
    {
        this.model = model;
        this.shell = shell;
        this.logger = logger ?? NullLogger.Instance;
        discover = Action("Enable discovery", "Discover", model.SetDiscoveryCommand);
        retryDiscovery = Action("Retry discovery", "RetryDiscovery", model.SetDiscoveryCommand, true);
        propose = Action("Create proposal", "Propose", model.CreateProposalCommand);
        offerCard = BuildOffer();
        Identity(this, "Workspace", "Direct Sync");
        Identity(discoveryStatus, "DiscoveryStatus");
        Identity(failure, "Failure");
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        content.MaxWidth = 1040;
        content.HorizontalAlignment = HorizontalAlignment.Stretch;
        Content = content;
        var discoveryActions = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        enrollWithHost.IsVisible = false;
        discoveryActions.Children.AddRange([discover, retryDiscovery, enrollWithHost]);
        overview.Children.AddRange([
            WorkspaceChrome.SettingCard("Nearby desktops", ControlPrefix + "DiscoverCard", discoveryActions, discoveryStatus),
            peers, offerCard, proposals, agreements
        ]);
        content.Children.AddRange([
            new TextBlock { Text = "Direct Sync", FontSize = 30, FontWeight = FontWeight.SemiBold },
            overview, BuildReview(), BuildAgreementArea(), conflictReview, failure
        ]);
        AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            model.PropertyChanged += ModelChanged;
            Project();
            FollowVisibility();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            attached = false;
            model.PropertyChanged -= ModelChanged;
            StopFollowing();
            Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        IsVisible = false;
        Project();
    }

    /// <summary>Opens the same registered enrollment from the desktop discovery overview.</summary>
    internal void BindRegisteredEnrollment(Action open)
    {
        enrollWithHost.Click += (_, _) => open();
        enrollWithHost.IsVisible = true;
    }

    /// <summary>Reads direct peer progress only while the Sync destination is visible.</summary>
    /// <remarks>2026-11-30: Keep discovery updates independent of approval and avoid background screen polling when hidden for FR-PEERSYNC-001#ac-discovery.</remarks>
    internal void SetActive(bool active)
    {
        IsVisible = active;
        FollowVisibility();
    }

    private void FollowVisibility()
    {
        if (!attached || !IsVisible)
        {
            StopFollowing();
            return;
        }
        if (visibleLifetime is null)
        {
            visibleLifetime = new();
            var token = visibleLifetime.Token;
            _ = DesktopFaults.ObserveBackgroundAsync(() => FollowAsync(token), logger, token);
        }
    }

    private void StopFollowing()
    {
        if (visibleLifetime is not { } source)
            return;
        visibleLifetime = null;
        source.Cancel();
        source.Dispose();
    }

    private async Task FollowAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do { await model.RefreshInBackgroundAsync(token); }
        while (await timer.WaitForNextTickAsync(token));
    }

    private Border BuildOffer()
    {
        var options = new StackPanel().WithSpacing(gap: 8);
        options.Children.AddRange([
            Heading("Set sharing permissions"), candidateStatus, sharingSummary,
            catalogRecords, playlistRecords, favoriteRecords, historyRecords, sendAudio, receiveAudio, propose
        ]);
        foreach (var choice in new[] { catalogRecords, playlistRecords, favoriteRecords, historyRecords, sendAudio, receiveAudio })
            choice.IsCheckedChanged += (_, _) => ProjectOffer();
        return WorkspaceChrome.Card(options).WithSpacing(padding: new Thickness(16));
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void Project()
    {
        var state = model.State;
        var discovery = state?.Discovery;
        var enabled = discovery?.Enabled == true;
        var label = enabled ? "Disable discovery" : "Enable discovery";
        discover.Content = label;
        discover.CommandParameter = !enabled;
        discover.IsEnabled = model.SetDiscoveryCommand.CanExecute(!enabled);
        retryDiscovery.IsVisible = discovery is { Enabled: true, IsRunning: false };
        AutomationProperties.SetName(discover, label);
        discoveryStatus.Text = discovery switch
        {
            null => "Loading discovery…",
            { Enabled: false } => "Discovery is off on this desktop.",
            { IsRunning: false } => "Discovery is enabled. The local listener is unavailable.",
            { Candidates.IsEmpty: true } => "Looking for Beets Man on the local network…",
            _ => "Select a desktop to review what you want to share."
        };
        ProjectPeers(discovery?.Candidates ?? []);
        ProjectOffer();
        ProjectProposals(state?.Proposals ?? []);
        ProjectReview();
        ProjectAgreements(state?.Agreements ?? []);
        ProjectSection();
        failure.Text = FailureText(model.Failure);
        failure.IsVisible = model.Failure is not null;
        Cursor = model.IsInteractionBlocked ? wait ??= new(StandardCursorType.Wait) : null;
    }

    private void ProjectSection()
    {
        var visibleSection = model.SelectedAgreement is not null ? reviewedConflict is not null || reviewedNativeConflict is not null ? (Control)conflictReview : agreementCard :
            model.ReviewedProposal is not null ? reviewCard : overview;
        overview.IsVisible = visibleSection == overview;
        reviewCard.IsVisible = visibleSection == reviewCard;
        agreementCard.IsVisible = visibleSection == agreementCard;
        conflictReview.IsVisible = visibleSection == conflictReview;
        if (currentSection != visibleSection)
        {
            currentSection = visibleSection;
            Offset = default;
        }
    }

    private void ProjectPeers(ImmutableArray<DirectPeerCandidate> found)
    {
        if (renderedPeers.SequenceEqual(found))
            return;
        var labels = found.GroupBy(item => item.DisplayName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        renderedPeers = found;
        peers.Children.Clear();
        foreach (var candidate in found)
        {
            var label = labels[candidate.DisplayName] > 1 ? $"{candidate.DisplayName} · {candidate.Id:N}" : candidate.DisplayName;
            var button = WorkspaceChrome.NavigationItem(label, ControlPrefix + $"Candidate.{candidate.Id:N}", null);
            button.Click += (_, _) =>
            {
                candidateId = candidate.Id;
                ProjectOffer();
            };
            peers.Children.Add(button);
        }
    }

    private void ProjectOffer()
    {
        var candidate = renderedPeers.FirstOrDefault(item => item.Id == candidateId);
        foreach (var button in peers.Children.OfType<Button>())
            WorkspaceChrome.Select(button, candidate is not null && string.Equals(AutomationProperties.GetAutomationId(button),
                ControlPrefix + $"Candidate.{candidate.Id:N}", StringComparison.Ordinal));
        offerCard.IsVisible = candidate is not null;
        candidateStatus.Text = candidate is null ? null : $"{candidate.DisplayName}\nLibrary {model.PrimaryCatalogId:D}";
        var complete = model.NativeSourceCatalogId.HasValue;
        sharingSummary.Text = complete ? "The complete library and all audio sync in both directions." : "Committed records sync in both directions.";
        foreach (var option in new[] { catalogRecords, playlistRecords, favoriteRecords, historyRecords, sendAudio, receiveAudio })
            option.IsVisible = !complete;
        var kinds = complete ? CompleteLibraryRecords : (catalogRecords.IsChecked == true ? DirectPeerRecordKinds.Catalog : 0) |
            (playlistRecords.IsChecked == true ? DirectPeerRecordKinds.Playlist : 0) |
            (favoriteRecords.IsChecked == true ? DirectPeerRecordKinds.Favorite : 0) |
            (historyRecords.IsChecked == true ? DirectPeerRecordKinds.ListeningHistory : 0);
        var audio = complete ? BothDirections : (sendAudio.IsChecked == true ? DirectPeerDirections.InitiatorToResponder : 0) |
            (receiveAudio.IsChecked == true ? DirectPeerDirections.ResponderToInitiator : 0);
        propose.CommandParameter = candidate is not null && model.State?.LocalIdentity is { } local && kinds != DirectPeerRecordKinds.None
            ? new CreateDirectPeerProposal(candidate.Id, candidate.Revision, new(model.PrimaryCatalogId, local.InstanceId, kinds, BothDirections, audio))
            : null;
    }

    private void ProjectProposals(ImmutableArray<DirectPeerProposalReview> items)
    {
        if (renderedProposals.SequenceEqual(items))
            return;
        renderedProposals = items;
        proposals.Children.Clear();
        if (items.IsEmpty)
            return;
        proposals.Children.Add(DesktopTheme.StyleDataListHeading(Heading("Proposals")));
        foreach (var item in items)
        {
            var participant = model.State?.LocalIdentity?.InstanceId == item.Initiator.InstanceId ? item.Responder : item.Initiator;
            proposals.Children.Add(Action($"{ProposalStatus(item)} · {ShortIdentity(participant.InstanceId)}", $"Review.{item.ProposalId:N}",
                model.ReviewProposalCommand, item));
        }
    }

    private static string FailureText(PresentationFailure? result) => (result?.Code ?? result?.Issues.FirstOrDefault()?.Code) switch
    {
        "direct-peer-candidate-changed" => "That desktop changed its discovery address. Select it again and create a new proposal.",
        "direct-peer-proposal-changed" => "The proposal changed. Open its current review before approving it.",
        "direct-peer-baseline-destination-unavailable" => "That catalog is unavailable for this agreement. Choose a separate shared library if this desktop already has music.",
        "direct-peer-conflict-changed" => "These versions changed. Close the comparison and load the conflicts again.",
        "direct-peer-audio-version-changed" => "The track version changed. Open the shared library and review it again.",
        "direct-peer-audio-root-required" => "The approved receiving folder is unavailable for this agreement.",
        null when result is not null => "Direct Sync could not complete the action.",
        null => string.Empty,
        var code => $"Direct Sync could not complete the action ({code})."
    };

    private static TextBlock Text(string? value = null) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Heading(string value) => new() { Text = value, FontSize = 18, FontWeight = FontWeight.SemiBold };
    private static string ShortIdentity(Guid id) => id.ToString("N")[..8];

    private static void Identity(StyledElement control, string id, string? name = null)
    {
        AutomationProperties.SetAutomationId(control, ControlPrefix + id);
        if (name is not null)
            AutomationProperties.SetName(control, name);
    }

    private static Button Action(string label, string id, ICommand? command = null, object? parameter = null)
    {
        var button = new Button { Content = label, Command = command, CommandParameter = parameter };
        Identity(button, id, label);
        return button;
    }

    private static CheckBox Choice(string label, string id, bool selected)
    {
        var check = new CheckBox { Content = Text(label), IsChecked = selected };
        Identity(check, id, label);
        return check;
    }
}
