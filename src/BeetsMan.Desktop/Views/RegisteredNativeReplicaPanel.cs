using System.ComponentModel;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

/// <summary>Presents the exact registered agreement, writable local setup, and the separate read-only snapshot.</summary>
/// <remarks>2026-12-05: Binds obs-replicas for FR-LIBRARYREPLICA-001#ac-mutual-enrollment, ac-baseline-resume and ac-recovery-snapshot.</remarks>
internal sealed class RegisteredNativeReplicaPanel : StackPanel
{
    private readonly ReplicaViewModel model;
    private readonly RegistryConnection host;
    private readonly ComboBox agreements = Named(new ComboBox(), "RegisteredReplica.Agreements");
    private readonly ComboBox recipient = Named(new ComboBox(), "RegisteredReplica.Offer.Recipient");
    private readonly DatePicker expirationDate = Named(new DatePicker(), "RegisteredReplica.Offer.Date");
    private readonly TimePicker expirationTime = Named(new TimePicker(), "RegisteredReplica.Offer.Time");
    private readonly TextBlock enrollStatus = Named(Text(), "RegisteredReplica.Status");
    private readonly TextBlock actionFailure = Named(Text(), "RegisteredReplica.Feedback");
    private readonly TextBlock identities = Text();
    private readonly TextBlock root = Named(Text(), "RegisteredReplica.Root");
    private readonly TextBlock transfer = Named(Text(), "RegisteredReplica.Transfer");
    private readonly Button chooseRoot;
    private readonly Button approve;
    private readonly Button decline;
    private readonly Button baseline;
    private readonly Button audio;
    private readonly Button offer;
    private readonly Button reviewRevocation;
    private readonly Button confirmRevocation;
    private readonly Button openRecovery;
    private readonly Button openLibrary;
    private readonly StackPanel offerPanel;
    private readonly StackPanel reviewPanel;
    private readonly StackPanel revocationPanel;
    private readonly StackPanel controls;
    private readonly StackPanel recoveryPanel;
    private readonly DataGrid snapshot = Named(new DataGrid { IsReadOnly = true, AutoGenerateColumns = false,
        CanUserResizeColumns = true, CanUserSortColumns = true, MaxHeight = 420, MinHeight = 140 }, "RegisteredReplica.Recovery.Tracks");
    private readonly MusicGridColumnLayout<NativeRecoverySnapshotTrack> columns;
    private NativeReplicaEnrollmentDirectory? listed;
    private RegisteredInstancesSnapshot? roster;
    private NativeReplicaEnrollmentSnapshot? reviewedRevocation;
    private NativeRecoverySnapshot? shownRecovery;
    private Cursor? wait;
    private bool projecting;

    internal RegisteredNativeReplicaPanel(ReplicaViewModel model, RegistryConnection host)
    {
        this.model = model;
        this.host = host;
        this.WithSpacing(gap: 10);
        Named(this, "RegisteredReplica.Panel");
        SetName(agreements, "Native library agreements");
        SetName(recipient, "Receiving desktop");
        SetName(expirationDate, "Offer expiration date");
        SetName(expirationTime, "Offer expiration time");
        agreements.ItemTemplate = new FuncDataTemplate<NativeReplicaEnrollmentSnapshot>((row, _) =>
            Text(row is null ? null : $"{row.State} · {row.Terms.AgreementId:D}"));
        recipient.ItemTemplate = new FuncDataTemplate<RegisteredInstance>((row, _) => Text(row?.Name));
        offer = Action("Offer library", "Offer", model.OfferNativeEnrollmentCommand);
        chooseRoot = Action("Choose music folder", "ChooseRoot");
        chooseRoot.Click += async (_, _) => await PickFolderAsync();
        approve = Action("Approve enrollment", "Approve", model.DecideNativeEnrollmentCommand);
        decline = Action("Decline", "Decline", model.DecideNativeEnrollmentCommand);
        baseline = Action("Copy native catalog", "Baseline", model.StartRegisteredBaselineCommand);
        audio = Action("Copy and verify audio", "Audio", model.StartRegisteredAudioCommand);
        openRecovery = Action("Open recovery snapshot", "Recovery.Open", model.OpenRecoverySnapshotCommand);
        openLibrary = Action("Open local library", "OpenLibrary", model.OpenRegisteredLibraryCommand);
        reviewRevocation = Action("Revoke agreement", "Revoke.Review");
        reviewRevocation.Click += (_, _) => { reviewedRevocation = model.NativeEnrollmentReview; Project(); };
        confirmRevocation = Action("Confirm revocation", "Revoke.Confirm", model.RevokeNativeEnrollmentCommand);
        var refresh = Action("Refresh agreements", "Refresh", model.LoadNativeEnrollmentsCommand);
        offerPanel = Panel(Text("Offer a writable copy of this library, including all audio"), Row(recipient, expirationDate, expirationTime, offer));
        var cancel = Action("Cancel", "Revoke.Cancel");
        cancel.Click += (_, _) => { reviewedRevocation = null; Project(); };
        revocationPanel = Panel(Text("End future exchange under this agreement? Local catalog edits and verified audio will be retained."),
            Row(cancel, confirmRevocation));
        reviewPanel = Panel(identities, Row(root, chooseRoot), Row(approve, decline), transfer, Row(baseline, audio, openLibrary),
            reviewRevocation, revocationPanel);
        controls = Panel(Row(agreements, refresh, openRecovery), enrollStatus, offerPanel, reviewPanel);
        columns = new(snapshot);
        Column("Track", nameof(NativeRecoverySnapshotTrack.Title), row => row.Title, 2);
        Column("Album", nameof(NativeRecoverySnapshotTrack.Album), row => row.Album, 1);
        Column("Catalog status", null, _ => "Cached record", 1);
        var chooseNativeLibrary = Action("Choose native library", "Recovery.ChooseLibrary", model.OpenRegisteredLibraryCommand);
        recoveryPanel = Panel(Heading("Recovery snapshot", 20), Text("Read only · Setup or recovery"),
            Row(chooseNativeLibrary, Action("Close snapshot", "Recovery.Close", model.CloseRecoverySnapshotCommand)), snapshot);
        Children.AddRange([Heading("Registered host replicas", 24), controls, recoveryPanel, actionFailure]);
        recipient.SelectionChanged += (_, _) => ProjectOffer();
        expirationDate.SelectedDateChanged += (_, _) => ProjectOffer();
        expirationTime.SelectedTimeChanged += (_, _) => ProjectOffer();
        agreements.SelectionChanged += (_, _) =>
        {
            if (!projecting && model.ReviewNativeEnrollmentCommand.CanExecute(agreements.SelectedItem))
                model.ReviewNativeEnrollmentCommand.Execute(agreements.SelectedItem);
        };
        AttachedToVisualTree += (_, _) => { model.PropertyChanged += ModelChanged; Project(); };
        DetachedFromVisualTree += (_, _) => { model.PropertyChanged -= ModelChanged; SetWait(false); };
        Project();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void Project()
    {
        var directory = model.NativeEnrollmentDirectory;
        var review = model.NativeEnrollmentReview;
        var selected = model.NativeCopyEnrollment;
        var setup = model.NativeCopySetup;
        var blocked = model.IsInteractionBlocked;
        var recipientReview = review is not null && review.Terms.DesktopInstanceId == model.InstanceId;
        ProjectLists(directory, review);
        var recovering = model.RecoverySnapshot is { IsReadOnly: true };
        controls.IsVisible = !recovering;
        recoveryPanel.IsVisible = recovering;
        if (!ReferenceEquals(shownRecovery, model.RecoverySnapshot))
        {
            shownRecovery = model.RecoverySnapshot;
            snapshot.ItemsSource = shownRecovery?.Tracks;
        }
        agreements.IsEnabled = !blocked;
        offerPanel.IsVisible = directory?.Role == NativeReplicaEnrollmentRole.Operator;
        enrollStatus.Text = model.NativeEnrollmentDirectoryIssue ?? (directory is null ? "Refresh to load agreements for this desktop." :
            directory.Agreements.IsEmpty ? "No agreements for this desktop." : null);
        reviewPanel.IsVisible = review is not null;
        identities.Text = review is null ? null : $"Writable native catalog, metadata and all audio\n" +
            $"Library {review.Terms.LibraryId:D} · {host.Endpoint.Host}\n" +
            $"Desktop {review.Terms.DesktopInstanceId:D} · Operator {review.Terms.OperatorInstanceId:D}\n" +
            $"Desktop {(review.DesktopApproved ? "approved" : "awaiting approval")} · Host {(review.OperatorApproved ? "approved" : "awaiting approval")}\n" +
            $"{review.State} · Offer expires {review.ExpiresAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}";
        root.Text = recipientReview ? setup?.MusicRoot ?? model.NativeCopyReceivingRoot?.AbsolutePath : null;
        chooseRoot.IsVisible = recipientReview && selected?.State is NativeReplicaEnrollmentState.Active or NativeReplicaEnrollmentState.Pending && setup is null;
        chooseRoot.IsEnabled = model.CanChooseNativeCopyRoot;
        approve.IsVisible = decline.IsVisible = review?.State == NativeReplicaEnrollmentState.Pending &&
            (recipientReview ? !review.DesktopApproved : !review.OperatorApproved);
        approve.CommandParameter = review is null ? null : new DecideRegisteredNativeReplicaEnrollment(review, true);
        decline.CommandParameter = review is null ? null : new DecideRegisteredNativeReplicaEnrollment(review, false);
        baseline.IsVisible = recipientReview && selected?.State == NativeReplicaEnrollmentState.Active && setup?.Baseline is null;
        baseline.Content = setup is null ? "Copy native catalog" : "Resume catalog copy";
        audio.IsVisible = recipientReview && selected?.State == NativeReplicaEnrollmentState.Active && setup?.Baseline is not null &&
            model.NativeCopyAudio?.AudioComplete != true;
        audio.Content = setup?.Audio is null ? "Copy and verify audio" :
            setup.Audio.VerifiedFiles < setup.Audio.ExpectedFiles ? "Resume audio copy" : "Recheck copied audio";
        openRecovery.IsVisible = model.HasRecoverySource;
        openLibrary.IsVisible = recipientReview && (setup?.Baseline is not null ||
            review?.State == NativeReplicaEnrollmentState.Revoked && model.HasSelectedLocalCopy(review.Terms.AgreementId));
        transfer.Text = recipientReview ? TransferStatus(review!, setup) : null;
        ProjectRevocation(review, blocked);
        actionFailure.Text = model.Failure is { } failure && IsReplicaAction(failure.RequestType) ? failure.Code :
            model.RecoverySnapshotMissing ? "No saved recovery snapshot is available for the local library." : null;
        SetWait(blocked && IsEffectivelyVisible);
    }

    private void ProjectLists(NativeReplicaEnrollmentDirectory? directory, NativeReplicaEnrollmentSnapshot? review)
    {
        if (!ReferenceEquals(listed, directory))
        {
            listed = directory;
            projecting = true;
            agreements.ItemsSource = directory?.Agreements.OrderByDescending(row => row.State == NativeReplicaEnrollmentState.Pending)
                .ThenByDescending(row => row.Terms.ScopeRevision).ToArray();
            agreements.SelectedItem = review;
            projecting = false;
        }
        else if (agreements.SelectedItem as NativeReplicaEnrollmentSnapshot != review)
        {
            projecting = true;
            agreements.SelectedItem = review;
            projecting = false;
        }
        if (!ReferenceEquals(roster, model.Instances))
        {
            var previous = (recipient.SelectedItem as RegisteredInstance)?.InstanceId;
            roster = model.Instances;
            var available = roster?.Instances.Where(row => !row.Revoked && row.InstanceId != model.InstanceId).ToArray();
            recipient.ItemsSource = available;
            recipient.SelectedItem = available?.FirstOrDefault(row => row.InstanceId == previous);
        }
        ProjectOffer();
    }

    private void ProjectOffer()
    {
        offer.CommandParameter = null;
        if (recipient.SelectedItem is not RegisteredInstance target || expirationDate.SelectedDate is not { } day ||
            expirationTime.SelectedTime is not { } time)
            return;
        var wallTime = DateTime.SpecifyKind(day.Date + time, DateTimeKind.Unspecified);
        if (!TimeZoneInfo.Local.IsInvalidTime(wallTime) && !TimeZoneInfo.Local.IsAmbiguousTime(wallTime))
            offer.CommandParameter = new NativeEnrollmentOfferDraft(target.InstanceId,
                new DateTimeOffset(wallTime, TimeZoneInfo.Local.GetUtcOffset(wallTime)));
    }

    private void ProjectRevocation(NativeReplicaEnrollmentSnapshot? review, bool blocked)
    {
        if (reviewedRevocation != review)
            reviewedRevocation = null;
        reviewRevocation.IsVisible = reviewedRevocation is null &&
            review?.State is NativeReplicaEnrollmentState.Pending or NativeReplicaEnrollmentState.Active;
        reviewRevocation.IsEnabled = !blocked && model.RevokeNativeEnrollmentCommand.CanExecute(review);
        revocationPanel.IsVisible = reviewedRevocation is not null;
        confirmRevocation.CommandParameter = reviewedRevocation;
    }

    private string? TransferStatus(NativeReplicaEnrollmentSnapshot review, RegisteredNativeReplicaSetup? setup)
    {
        if (review.State == NativeReplicaEnrollmentState.Revoked)
            return "Agreement revoked. Future exchange has stopped. Any local catalog and verified audio remain available.";
        if (setup?.Baseline is null)
            return setup is null ? null : "The catalog copy is incomplete. Resume to use the original local destination.";
        if (model.NativeCopyAudio is { } progress)
        {
            var verified = progress.Files.Count(file => file.Status is NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused);
            return $"{verified:N0} of {progress.Files.Length:N0} audio files verified.";
        }
        return setup.Audio is { } audio
            ? $"Last verified {audio.VerifiedFiles:N0} of {audio.ExpectedFiles:N0} audio files."
            : "Native catalog verified and available. Audio verification can resume separately.";
    }

    private async Task PickFolderAsync()
    {
        if (model.NativeCopyEnrollment is not { } reviewed ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } picker)
            return;
        var selection = await picker.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose local music folder", AllowMultiple = false });
        if (model.NativeCopyEnrollment == reviewed && selection.Count == 1 && selection[0].TryGetLocalPath() is { } path &&
            model.ChooseRegisteredMusicRootCommand.CanExecute(path))
            await model.ChooseRegisteredMusicRootCommand.ExecuteAsync(path);
    }

    private void SetWait(bool active)
    {
        if (active)
            Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } cursor)
        {
            ClearValue(CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    private void Column(string title, string? property, Func<NativeRecoverySnapshotTrack, string> value, double weight)
    {
        var column = new DataGridTemplateColumn { Header = title, SortMemberPath = property, CanUserSort = property is not null,
            Width = new DataGridLength(weight, DataGridLengthUnitType.Star),
            CellTemplate = new FuncDataTemplate<NativeRecoverySnapshotTrack>((row, _) => Text(row is null ? null : value(row))) };
        columns.Add(column, value, 6);
        snapshot.Columns.Add(column);
    }

    internal static bool IsReplicaAction(Type? request) => request == typeof(OfferRegisteredNativeReplicaEnrollment) ||
        request == typeof(DecideRegisteredNativeReplicaEnrollment) || request == typeof(RevokeRegisteredNativeReplicaEnrollment) ||
        request == typeof(StartRegisteredNativeReplicaBaseline) || request == typeof(StartRegisteredNativeReplicaAudio) ||
        request == typeof(GetRegisteredNativeReplicaSetup) || request == typeof(OpenNativeRecoverySnapshot) ||
        request == typeof(GetNativeRecoverySnapshot) || request == typeof(CloseNativeRecoverySnapshot) ||
        request == typeof(BeetsMan.Desktop.Application.PeerSync.ApproveDirectPeerReceivingRoot);

    private static Button Action(string text, string id, System.Windows.Input.ICommand? command = null) =>
        Named(new Button { Content = text, Command = command }, $"RegisteredReplica.{id}");

    private static TextBlock Text(string? value = null) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Heading(string value, double fontSize) => new()
        { Text = value, FontSize = fontSize, FontWeight = FontWeight.SemiBold };
    private static StackPanel Panel(params Control[] children)
    {
        var panel = new StackPanel().WithSpacing(gap: 8);
        panel.Children.AddRange(children);
        return panel;
    }

    private static WrapPanel Row(params Control[] children)
    {
        var row = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        row.Children.AddRange(children);
        return row;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private static void SetName(Control control, string name) => AutomationProperties.SetName(control, name);
}
