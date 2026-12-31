using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;

namespace BeetsMan.Desktop.Views;

internal sealed partial class DirectPeerSyncView
{
    private readonly StackPanel agreements = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 6);
    private readonly StackPanel agreementDetails = new StackPanel().WithSpacing(gap: 8);
    private readonly StackPanel destination = new StackPanel().WithSpacing(gap: 6);
    private readonly StackPanel audioFolders = new StackPanel().WithSpacing(gap: 6);
    private readonly StackPanel revocation = new StackPanel().WithSpacing(gap: 6);
    private readonly TextBlock agreementStatus = Text();
    private readonly TextBlock agreementTerms = Text();
    private readonly TextBlock storagePath = Text();
    private readonly TextBlock revokeStatus = Text();
    private readonly TextBlock nativeProgress = Text();
    private readonly RadioButton separate = new() { Content = "Create a separate shared library", GroupName = "DirectSync.Destination" };
    private readonly RadioButton empty = new() { Content = "Use this desktop’s empty library", GroupName = "DirectSync.Destination" };
    private readonly ComboBox roots = new();
    private readonly ProgressBar baseline = new() { Minimum = 0, Maximum = 1 };
    private Button start = null!;
    private Button openCatalog = null!;
    private Button primaryLibrary = null!;
    private Button reviewRevoke = null!;
    private Button revoke = null!;
    private Border agreementCard = null!;
    private ImmutableArray<DirectPeerReceivingRoot> renderedRoots = [];
    private ImmutableArray<(Guid Id, string Label)> renderedAgreements = [];
    private Guid? viewedAgreement;
    private Guid separateCatalogId;
    private Guid? lastApprovedRoot;
    private DirectPeerAgreementProjection? pendingRevocation;

    /// <summary>Builds local storage review, baseline progress, catalog navigation and explicit revocation.</summary>
    /// <remarks>2026-11-30: Keep local destinations and revocation scoped to the exact agreement for FR-PEERSYNC-001#ac-library-baseline and ac-mutual-agreement.</remarks>
    private Border BuildAgreementArea()
    {
        start = Action("Start initial sync", "Start", model.StartSyncCommand);
        openCatalog = Action("Open shared library", "OpenCatalog");
        primaryLibrary = Action("Return to my library", "PrimaryLibrary");
        reviewRevoke = Action("Review revocation", "ReviewRevoke");
        revoke = Action("Revoke agreement", "ConfirmRevoke", model.RevokeAgreementCommand);
        var cancelRevoke = Action("Cancel", "CancelRevoke");
        var back = Action("Back to Direct Sync", "BackToOverview", model.SelectAgreementCommand);
        var chooseFolder = Action("Choose folder…", "ChooseFolder");
        chooseFolder.Click += async (_, _) => await DesktopFaults.ObserveBackgroundAsync(ChooseFolderAsync, logger, CancellationToken.None);
        openCatalog.Click += async (_, _) => await DesktopFaults.ObserveBackgroundAsync(() => OpenLibraryAsync(viewedAgreement), logger, CancellationToken.None);
        primaryLibrary.Click += async (_, _) => await DesktopFaults.ObserveBackgroundAsync(() => OpenLibraryAsync(null), logger, CancellationToken.None);
        reviewRevoke.Click += (_, _) => { pendingRevocation = model.SelectedAgreement; ProjectAgreement(); };
        cancelRevoke.Click += (_, _) => { pendingRevocation = null; ProjectAgreement(); };
        revoke.Click += (_, _) => ProjectAgreement();
        separate.IsCheckedChanged += (_, _) => ProjectStart();
        empty.IsCheckedChanged += (_, _) => ProjectStart();
        roots.SelectionChanged += (_, _) => ProjectStart();
        Identity(agreementStatus, "AgreementStatus");
        Identity(separate, "SeparateCatalog");
        Identity(empty, "EmptyCatalog");
        Identity(roots, "ReceivingFolder", "Approved receiving folder");
        Identity(baseline, "BaselineProgress");
        Identity(nativeProgress, "NativeReplicaProgress");
        var revokeActions = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        revokeActions.Children.AddRange([revoke, cancelRevoke]);
        revocation.Children.AddRange([Text("This stops further sync under this agreement. The local catalog and received audio remain available."), revokeStatus, revokeActions]);
        destination.Children.AddRange([Text("Where should the shared catalog be stored on this desktop?"), separate, empty]);
        audioFolders.Children.AddRange([Text("Receiving folder for approved audio"), roots, chooseFolder]);
        var navigation = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        navigation.Children.AddRange([openCatalog, primaryLibrary]);
        agreementDetails.Children.AddRange([back, Heading("Shared library"), agreementStatus, agreementTerms, destination,
            audioFolders, storagePath, start, baseline, nativeProgress, navigation, BuildAudio(), BuildConflicts(), reviewRevoke, revocation]);
        agreementCard = WorkspaceChrome.Card(agreementDetails).WithSpacing(padding: new Thickness(16));
        return agreementCard;
    }

    /// <summary>Projects agreements with striped data rows beneath the heading.</summary>
    /// <remarks>2026-12-29: Exclude the heading from the row count for TR-DESKTOPSTYLE-ARCH-001#ac-visible-row-order.</remarks>
    private void ProjectAgreements(ImmutableArray<DirectPeerAgreementProjection> items)
    {
        var rows = items.Select(item => (item.AgreementId, Label: $"{ShortIdentity(item.Peer.InstanceId)} · {AgreementLabel(item)}")).ToImmutableArray();
        if (!renderedAgreements.SequenceEqual(rows))
        {
            renderedAgreements = rows;
            agreements.Children.Clear();
            if (!rows.IsEmpty)
                agreements.Children.Add(DesktopTheme.StyleDataListHeading(Heading("Agreements")));
            foreach (var item in rows)
                agreements.Children.Add(Action(item.Label, $"Agreement.{item.AgreementId:N}", model.SelectAgreementCommand, item.AgreementId));
        }
        ProjectAgreement();
    }

    private void ProjectAgreement()
    {
        var agreement = model.SelectedAgreement;
        if (agreement is null)
        {
            viewedAgreement = null;
            start.IsVisible = false;
            openCatalog.IsVisible = false;
            return;
        }
        if (viewedAgreement != agreement.AgreementId)
        {
            viewedAgreement = agreement.AgreementId;
            separateCatalogId = Guid.NewGuid();
            pendingRevocation = null;
            separate.IsChecked = false;
            empty.IsChecked = false;
            roots.SelectedIndex = -1;
        }
        var local = model.State?.LocalIdentity?.InstanceId ?? Guid.Empty;
        var roles = model.State?.Proposals.FirstOrDefault(item => item.ProposalId == agreement.AgreementId);
        var initiating = roles?.Initiator.InstanceId == local;
        var settingUp = agreement is { IsRevoked: false, SyncStage: null };
        agreementStatus.Text = AgreementLabel(agreement);
        agreementTerms.Text = TermsText(agreement.Terms, local, initiating);
        destination.IsVisible = settingUp && agreement.Terms.BaselineSourceId != local;
        audioFolders.IsVisible = settingUp && AllowsIncomingAudio(agreement, initiating) &&
            (!agreement.Terms.IsCompleteNativeReplica || agreement.Terms.BaselineSourceId != local);
        start.IsVisible = settingUp;
        ProjectFolders();
        ProjectStart();
        ProjectProgress(agreement);
        ProjectAudio(agreement);
        ProjectConflicts(agreement);
        openCatalog.IsVisible = model.SelectCatalogCommand.CanExecute(agreement.AgreementId);
        openCatalog.IsEnabled = !model.IsWriting;
        primaryLibrary.IsVisible = model.SelectedCatalog is not null;
        reviewRevoke.IsVisible = !agreement.IsRevoked && pendingRevocation is null;
        reviewRevoke.IsEnabled = !model.IsWriting;
        if (agreement.IsRevoked)
            pendingRevocation = null;
        revocation.IsVisible = pendingRevocation is not null;
        revoke.CommandParameter = pendingRevocation;
        revokeStatus.Text = pendingRevocation is { Revision: var revision } && agreement.Revision != revision
            ? "This agreement changed. Cancel and review it again." : string.Empty;
    }

    private void ProjectFolders()
    {
        if (!renderedRoots.SequenceEqual(model.ReceivingRoots))
        {
            var selected = (roots.SelectedItem as ComboBoxItem)?.Tag;
            renderedRoots = model.ReceivingRoots;
            var choices = renderedRoots.Select(root => new ComboBoxItem { Content = root.AbsolutePath, Tag = root.Id }).ToArray();
            roots.ItemsSource = choices;
            roots.SelectedItem = choices.FirstOrDefault(item => Equals(item.Tag, selected));
        }
        if (model.ApprovedRoot is { } approved && approved.Id != lastApprovedRoot)
        {
            lastApprovedRoot = approved.Id;
            roots.SelectedItem = roots.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, approved.Id));
        }
    }

    private void ProjectStart()
    {
        if (model.SelectedAgreement is not { IsRevoked: false, SyncStage: null } agreement || model.State?.LocalIdentity is not { } local)
        {
            start.CommandParameter = null;
            start.IsEnabled = false;
            storagePath.Text = null;
            return;
        }
        var choice = agreement.Terms.BaselineSourceId == local.InstanceId ? DirectPeerCatalogChoice.UseSourceCatalog :
            separate.IsChecked == true ? DirectPeerCatalogChoice.CreateSeparateCatalog :
            empty.IsChecked == true ? DirectPeerCatalogChoice.UseEmptyCatalog : (DirectPeerCatalogChoice?)null;
        var target = choice switch
        {
            DirectPeerCatalogChoice.UseSourceCatalog when agreement.Terms.IsCompleteNativeReplica => model.NativeSourceCatalogId ?? Guid.Empty,
            DirectPeerCatalogChoice.UseSourceCatalog => agreement.Terms.LibraryId,
            DirectPeerCatalogChoice.UseEmptyCatalog => model.PrimaryCatalogId,
            DirectPeerCatalogChoice.CreateSeparateCatalog => separateCatalogId,
            _ => Guid.Empty
        };
        storagePath.Text = choice is null ? null : $"Local catalog {target:D}";
        var folder = audioFolders.IsVisible && roots.SelectedItem is ComboBoxItem { Tag: Guid root } ? root : (Guid?)null;
        var request = choice is { } selected ? new StartDirectPeerSync(agreement.AgreementId, agreement.Revision, target, selected, folder) : null;
        start.CommandParameter = request;
        start.IsEnabled = model.StartSyncCommand.CanExecute(request);
    }

    private void ProjectProgress(DirectPeerAgreementProjection agreement)
    {
        var metadataReady = agreement.NativeReplica is { MetadataReady: true };
        baseline.IsVisible = !metadataReady &&
            agreement.SyncStage is DirectPeerSyncStage.Admitted or DirectPeerSyncStage.StagingBaseline or DirectPeerSyncStage.VerifiedBaseline;
        baseline.IsIndeterminate = agreement.TotalBaselineRows is null;
        baseline.Maximum = Math.Max(1, agreement.TotalBaselineRows ?? 0);
        baseline.Value = agreement.VerifiedBaselineRows;
        nativeProgress.IsVisible = metadataReady;
        nativeProgress.Text = agreement.NativeReplica is { AvailableAudioFiles: { } available, TotalAudioFiles: { } total }
            ? $"Library ready · {available} of {total} audio files verified" : "Library metadata ready";
    }

    private async Task ChooseFolderAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } provider)
            return;
        var selected = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose shared audio folder", AllowMultiple = false });
        if (selected.FirstOrDefault()?.TryGetLocalPath() is { } path && model.ApproveReceivingRootCommand.CanExecute(path))
            await model.ApproveReceivingRootCommand.ExecuteAsync(path);
    }

    private async Task OpenLibraryAsync(Guid? agreement)
    {
        if (!model.SelectCatalogCommand.CanExecute(agreement))
            return;
        model.SelectCatalogCommand.Execute(agreement);
        var route = new WorkspaceRoute(Workspace.Library);
        if (shell.NavigateCommand.CanExecute(route))
            await shell.NavigateCommand.ExecuteAsync(route);
    }

    private static bool AllowsIncomingAudio(DirectPeerAgreementProjection agreement, bool initiator) => agreement.Terms.AudioDirections.HasFlag(
        initiator ? DirectPeerDirections.ResponderToInitiator : DirectPeerDirections.InitiatorToResponder);

    private static string AgreementLabel(DirectPeerAgreementProjection agreement)
    {
        if (agreement.IsRevoked)
            return "Revoked · cached library";
        return agreement.SyncStage switch
        {
            null => "Ready to choose local storage",
            DirectPeerSyncStage.Admitted => "Waiting to exchange the initial library",
            DirectPeerSyncStage.StagingBaseline => agreement.TotalBaselineRows is { } total
                ? $"Verified {agreement.VerifiedBaselineRows} of {total} records" : "Receiving the initial library",
            DirectPeerSyncStage.VerifiedBaseline => "Initial library verified. Waiting for the other desktop to confirm.",
            DirectPeerSyncStage.Incremental when agreement.OpenConflicts == 0 => "Library ready · changes sync in the background",
            DirectPeerSyncStage.Incremental when agreement.OpenConflicts == 1 => "Library ready · 1 conflict",
            DirectPeerSyncStage.Incremental => $"Library ready · {agreement.OpenConflicts} conflicts",
            _ => "Agreement unavailable"
        };
    }
}
