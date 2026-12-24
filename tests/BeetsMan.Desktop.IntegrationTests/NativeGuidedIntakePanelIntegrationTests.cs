using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Oracle = BeetsMan.Testing.NativeImportModeAssertions;
using IntakeFixture = BeetsMan.Desktop.IntegrationTests.NativeGuidedImportIntegrationTests.IntakeFixture;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Drives mounted native intake through the actual Library surface, Toolkit commands, and independent stock owners.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag verifies provider selection and archive-only recovery over RemoteControl.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class NativeGuidedIntakePanelIntegrationTests
{
    /// <summary>Checks exact applied or retry outcomes after reviewing the mounted application using RemoteControl.</summary>
    [Theory]
    [InlineData(false, NativeImportCollisionChoice.None)]
    [InlineData(true, NativeImportCollisionChoice.None)]
    [InlineData(false, NativeImportCollisionChoice.KeepBoth)]
    [InlineData(false, NativeImportCollisionChoice.Replace)]
    [Trait("Category", "NativeDesktop")]
    public async Task MountedGuidedImportPreservesProviderArchiveAndDuplicateRoutes(bool archive, NativeImportCollisionChoice collision)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IntakeFixture { SelectedProvider = Oracle.DiscOnlyProvider };
        await fixture.PrepareAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, true);
        var binding = await fixture.BindAsync(store, token);
        var before = await fixture.ObserveAsync(token);
        var source = archive ? "intake/archive.zip" : collision == NativeImportCollisionChoice.None ? "intake/Open Water" : "intake/Winter Signals";
        var picker = new ControlledPicker(fixture.At(source), archive);
        var routes = new RequestDispatcher.Builder();
        fixture.Create(store, binding, picker: picker).Register(routes);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler(), fixture.Origin);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var native = new NativeLibraryViewModel(services, Guid.NewGuid(), library);
            using var intake = new NativeIntakeViewModel(services, Guid.NewGuid());
            var selected = new NativeCatalogScope(binding.LibraryId, binding.LocalCatalogId, binding.Revision);
            native.SelectCatalog(selected, null);
            intake.SelectCatalog(selected, null);
            var content = new LibraryView(library, playlist, nativeLibraryModel: native, nativeIntakeModel: intake);
            var window = new Window
            {
                Content = content, Width = archive ? 1000 : 1280, Height = 840,
                RequestedThemeVariant = archive ? ThemeVariant.Light : ThemeVariant.Dark
            };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                var dialog = Assert.Single(content.GetVisualDescendants().OfType<Border>(),
                    item => AutomationProperties.GetAutomationId(item) == "NativeImport.Dialog");
                async Task ClickAsync(string id)
                {
                    for (var attempt = 0; attempt < 300; attempt++)
                    {
                        var deadline = DateTime.UtcNow.AddSeconds(10);
                        var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var node = snapshot.Nodes.SingleOrDefault(item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                        if (node is not null)
                        {
                            var invoked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                            Assert.True(invoked.Succeeded, invoked.Message);
                            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                            return;
                        }
                        await Task.Delay(20, token);
                    }
                    Assert.Fail($"The mounted command {id} did not become available.");
                }

                await ClickAsync("NativeImport.Open");
                Assert.True(dialog.IsVisible);
                var pickerAction = ClickAsync(archive ? "NativeImport.BrowseFiles" : "NativeImport.BrowseFolders");
                await picker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                await UntilAsync(() => intake.IsInteractionBlocked, token);
                Assert.Equal(StandardWait(), dialog.Cursor?.ToString());
                picker.Allow.SetResult();
                await pickerAction;
                await ClickAsync("NativeImport.ReviewSources");
                await UntilAsync(() => intake.Review is not null, token);

                if (archive)
                {
                    await ApplyKeepAsync();
                    Assert.Equal(NativeImportDisposition.Failed, Assert.Single(intake.Receipt!.Sources).Disposition);
                    Oracle.VerifyUnchanged(before, await fixture.ObserveAsync(token));
                    await File.WriteAllBytesAsync(fixture.At("intake/archive.zip"), Oracle.ArchiveFixture.CreateReviewedArchive(), token);
                    await ClickAsync("NativeImport.Retry");
                    await UntilAsync(() => intake.Receipt is null && intake.Review?.Sources.Single().Members.Length == 2, token);
                    await ApplyKeepAsync();
                    var imported = Assert.Single(intake.Receipt!.Sources);
                    Assert.Equal(NativeImportDisposition.Imported, imported.Disposition);
                    Assert.Equal([Oracle.ZipTarget1, Oracle.ZipTarget2], imported.Files.Select(file => "library/" + file.RelativePath));
                }
                else if (collision is NativeImportCollisionChoice.KeepBoth or NativeImportCollisionChoice.Replace)
                {
                    Assert.True(Assert.Single(intake.Review!.Sources).CanReplace);
                    Assert.Null(intake.Review.Approval);
                    await ClickAsync(collision == NativeImportCollisionChoice.KeepBoth ? "NativeImport.Duplicate.KeepBoth" : "NativeImport.Duplicate.Replace");
                    await ClickAsync("NativeImport.ExactReview");
                    Assert.Equal(collision, Assert.Single(intake.Review.Sources).Decision.Collision);
                    await ClickAsync("NativeImport.Apply");
                    await UntilAsync(() => intake.Receipt is not null, token);
                    var replacement = Assert.Single(intake.Receipt!.Sources);
                    Assert.Equal(collision == NativeImportCollisionChoice.Replace ? NativeImportDisposition.Replaced : NativeImportDisposition.Imported,
                        replacement.Disposition);
                    var selectedPath = "library/" + Assert.Single(replacement.Files).RelativePath;
                    Assert.Equal(collision == NativeImportCollisionChoice.Replace ? Oracle.DuplicateTarget :
                        "library/Juniper/Winter Signals/orbit (2).flac", selectedPath);
                }
                else
                {
                    await ClickAsync("NativeImport.Lookup");
                    await UntilAsync(() => intake.Review?.Sources[0].Lookup?.Status ==
                        BeetsMan.Desktop.Application.MetadataProviders.MetadataLookupStatus.Unsupported, token);
                    Assert.Empty(fixture.LookupCalls);
                    Assert.Null(intake.Review!.Approval);
                    await ClickAsync("NativeImport.Provider.Embedded");
                    await ClickAsync("NativeImport.ExactReview");
                    await ClickAsync("NativeImport.Apply");
                    await UntilAsync(() => intake.Receipt is not null, token);
                    var effect = Assert.Single(intake.Receipt!.Sources);
                    Assert.Equal(Oracle.EmbeddedTarget, "library/" + Assert.Single(effect.Files).RelativePath);
                    Assert.Empty(fixture.LookupCalls);
                    Assert.Equal(Oracle.DiscOnlyProvider, fixture.SelectedProvider);
                }
                var frame = archive ? "archive" : collision == NativeImportCollisionChoice.None ? "embedded" : collision.ToString().ToLowerInvariant();
                RemoteControlIntegrationTests.CaptureEvidence(window, $"native-guided-{frame}-result.png");
                await ClickAsync("NativeImport.Done");
                Assert.False(dialog.IsVisible);

                async Task ApplyKeepAsync()
                {
                    await ClickAsync("NativeImport.KeepTags");
                    await ClickAsync("NativeImport.ExactReview");
                    await ClickAsync("NativeImport.Apply");
                    await UntilAsync(() => intake.Receipt is not null, token);
                }
            }, token, maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, token);
    }

    private static string StandardWait()
    {
        using var wait = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Wait);
        return wait.ToString() ?? string.Empty;
    }

    private static async Task UntilAsync(Func<bool> observed, CancellationToken token)
    {
        for (var attempt = 0; attempt < 450 && !observed(); attempt++)
            await Task.Delay(20, token);
        Assert.True(observed(), "The mounted native intake did not reach the expected state.");
    }

    private sealed class ControlledPicker(string selected, bool archive) : INativeImportSourcePicker
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Allow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ImmutableArray<string>> PickAsync(Guid intakeOwnerId, NativeImportPickerKind kind, CancellationToken token)
        {
            Assert.Equal(archive ? NativeImportPickerKind.Files : NativeImportPickerKind.Folders, kind);
            Entered.SetResult();
            await Allow.Task.WaitAsync(token).ConfigureAwait(false);
            return [selected];
        }
    }
}
