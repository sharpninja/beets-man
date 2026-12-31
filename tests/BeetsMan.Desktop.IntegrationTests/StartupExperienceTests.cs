using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;
using LayoutContract = BeetsMan.Desktop.Tests.StartupWinuiLayoutAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the branded launch, local music discovery and setup control readability.</summary>
/// <remarks>2026-11-26: Discriminate valid and defective startup observations for TEST-STARTUP-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class StartupExperienceTests
{
    /// <summary>Exercises initial picker placement, picker type, draft selection and scoped creation approval.</summary>
    /// <remarks>2026-12-29: Bind the first-run screen and bootstrap workflow for TEST-CONFIG-002#ac-initial-storage-folder-picker-regression.</remarks>
    [Theory]
    [InlineData(700, 480)]
    [InlineData(1120, 690)]
    [Trait("Category", "Integration")]
    public async Task FirstRunStorageHasFolderPickers(int width, int height)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"beets-startup-picker-{Guid.NewGuid():N}");
            var defaults = JsonBootstrapFile.ResolveDefaults(root, Path.Combine(root, "Music"));
            var selectedFolder = Directory.CreateDirectory(Path.Combine(root, "Selected")).FullName;
            var music = Directory.CreateDirectory(Path.Combine(root, "Records")).FullName;
            var database = Path.Combine(selectedFolder, Path.GetFileName(defaults.DatabasePath));
            await using var startup = DesktopApp.CreateStartup(defaults, null, null);
            var model = startup.Setup!.Configuration;
            var picks = new List<(string Title, bool Folder)>();
            string? selected = null;
            var view = new StartupView(model, (title, folder) =>
            {
                picks.Add((title, folder));
                return Task.FromResult(selected);
            });
            var window = new Window { Content = view, Width = width, Height = height };
            window.Show();
            try
            {
                await model.LoadCommand.ExecuteAsync(null).WaitAsync(token);
                window.UpdateLayout();
                Assert.Equal(BootstrapStatus.FirstRun, model.State?.Status);
                var databaseFolder = Find<Button>("Startup.BrowseDatabaseFolder");
                var databaseFile = Find<Button>("Startup.BrowseDatabase");
                var musicFolder = Find<Button>("Startup.BrowseMusic");
                VerifyRow(Find<TextBox>("Startup.DatabasePath"), databaseFolder, databaseFile);
                VerifyRow(Find<TextBox>("Startup.MusicRoot"), musicFolder, musicFolder);
                Assert.True(Find<TextBox>("Startup.SettingsPath").IsReadOnly);
                RemoteControlIntegrationTests.CaptureEvidence(window, $"stb01-storage-folder-pickers-{width}.png");

                Click(musicFolder);
                Assert.Equal(("Choose music folder", true), Assert.Single(picks));
                VerifyDraft(defaults.DatabasePath, defaults.MusicRoot, editing: false);

                selected = selectedFolder;
                Click(databaseFolder);
                await model.EditLocationsCommand.ExecutionTask!.WaitAsync(token);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
                Assert.Equal(("Choose local database folder", true), picks[1]);
                VerifyDraft(database, defaults.MusicRoot, editing: true);

                selected = music;
                Click(musicFolder);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
                Assert.Equal(("Choose music folder", true), picks[2]);
                VerifyDraft(database, music, editing: true);

                selected = database;
                Click(databaseFile);
                Assert.Equal(("Choose local database", false), picks[3]);
                VerifyDraft(database, music, editing: true);

                await model.ApplyLocationsCommand.ExecuteAsync(null).WaitAsync(token);
                Assert.Equal(BootstrapStatus.CreationApprovalRequired, model.State?.Status);
                Assert.Equal(database, model.State?.CreationProposal?.DatabasePath);
                Assert.Null(model.DatabaseApproval);
                Assert.False(Find<Button>("Startup.ApplyLocations").IsEnabled);
                Assert.False(File.Exists(database));
                Assert.False(File.Exists(defaults.SettingsPath));
            }
            finally { window.Close(); }
            return true;

            T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
                control => AutomationProperties.GetAutomationId(control) == id);

            void VerifyDraft(string expectedDatabase, string expectedMusic, bool editing) =>
                LayoutContract.VerifyStorageSelection(expectedDatabase, expectedMusic, model.ProposedSettings!.DatabasePath,
                    model.ProposedSettings.MusicRoot, editing, model.EditingLocations, File.Exists(defaults.SettingsPath));

            static void VerifyRow(TextBox input, Button first, Button last)
            {
                var row = Assert.IsType<Grid>(input.Parent);
                Assert.Same(row, first.Parent);
                Assert.Same(row, last.Parent);
                var scroll = Assert.Single(row.GetVisualAncestors().OfType<ScrollViewer>());
                var right = Assert.IsType<Point>(last.TranslatePoint(new Point(last.Bounds.Width, 0), scroll)).X;
                LayoutContract.VerifyStorageRow(first.IsEffectivelyVisible && last.IsEffectivelyVisible,
                    first.IsEffectivelyEnabled && last.IsEffectivelyEnabled, input.Bounds.Width,
                    input.Bounds.Right, first.Bounds.Left, last.Bounds.Right, row.Bounds.Width, scroll.Bounds.Width - right);
            }

            static void Click(Button button)
            {
                Assert.True(button.IsEffectivelyEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
        }, token);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [Trait("Category", "Integration")]
    public async Task SetupButtonsRemainReadable(bool dark, bool defective, bool production)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var button = new Button { Content = "Choose locations", Background = Brushes.White, Foreground = Brushes.Black };
            button.Resources["ButtonBackgroundPointerOver"] = Brushes.White;
            button.Resources["ButtonForegroundPointerOver"] = defective ? Brushes.White : Brushes.Black;
            button.Resources["ButtonBackgroundPressed"] = Brushes.LightGray;
            button.Resources["ButtonForegroundPressed"] = Brushes.Black;
            var window = new Window { Width = 1050, Height = 720, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
            if (production)
            {
                window.Width = 700;
                window.Height = 480;
                var root = Path.Combine(Path.GetTempPath(), $"beets-scope-{Guid.NewGuid():N}");
                var defaults = JsonBootstrapFile.ResolveDefaults(root, Path.Combine(root, "Music"));
                await VerifyActualAsync(defaults);
                return true;
            }
            window.Content = button;
            window.Show();
            try
            {
                if (defective)
                    Assert.Contains("pointerover", Assert.ThrowsAny<XunitException>(() => VerifyContrast(button)).Message);
                else
                    VerifyContrast(button);
            }
            finally { window.Close(); }
            return true;

            async Task VerifyActualAsync(BootstrapSettings defaults)
            {
                await using var startup = DesktopApp.CreateStartup(defaults, null, null);
                var model = startup.Setup!.Configuration;
                var view = new StartupView(model);
                window.Content = view;
                window.Show();
                try
                {
                    await model.LoadCommand.ExecuteAsync(null);
                    // 2026-11-26: Materialize templates before reading button colors for FR-STARTUP-001#ac-button-contrast.
                    window.UpdateLayout();
                    foreach (var id in new[] { "SCR01.C01", "SCR01.C02" })
                    {
                        var action = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                            item => AutomationProperties.GetAutomationId(item) == id && item.IsVisible && item.IsEnabled);
                        VerifyWinuiAction(action, window);
                        if (id == "SCR01.C01")
                            Assert.Equal(Color.Parse("#185ABD"), Assert.IsAssignableFrom<ISolidColorBrush>(action.Background).Color);
                    }
                    var sidebar = Assert.Single(view.GetVisualDescendants().OfType<Border>(),
                        item => AutomationProperties.GetAutomationId(item) == "Startup.Sidebar");
                    Assert.Equal(Color.Parse("#25324C"), Assert.IsAssignableFrom<ISolidColorBrush>(sidebar.Background).Color);
                    if (!dark)
                        RemoteControlIntegrationTests.CaptureEvidence(window, "stb01-first-run-minimum-size.png");
                }
                finally { window.Close(); }
            }
        }, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Integration")]
    public async Task StartupBrandingShowsTheRepositoryLink(bool defective, bool production)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(() =>
        {
            var link = new HyperlinkButton { NavigateUri = new(defective ? "https://github.com/" : "https://github.com/sharpninja/beets-man") };
            AutomationProperties.SetAutomationId(link, "Startup.Repository");
            Control view = production
                ? new StartupSplash()
                : new StackPanel { Children = { new TextBlock { Text = "Beets Man" }, link } };
            var window = new Window { Content = view };
            window.Show();
            try
            {
                if (defective)
                    Assert.ThrowsAny<XunitException>(() => VerifyBranding(view));
                else
                    VerifyBranding(view);
            }
            finally { window.Close(); }
        }, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("missing track")]
    [InlineData("changed identity")]
    [InlineData("modified audio")]
    [Trait("Category", "Integration")]
    public void StandaloneIndexKeepsMediaAndTrackIdentity(string? defect)
    {
        var id = Guid.Parse("4ec9282f-41b3-4c8a-a4d7-25e97caea930");
        var tracks = defect == "missing track" ? [] : new[] { ("Fixture Song", "Album/fixture.wav", id) };
        var mediaBefore = new byte[] { 17, 24, 81 };
        var mediaAfter = defect == "modified audio" ? new byte[] { 17, 24, 82 } : mediaBefore.ToArray();
        void Verify() => VerifyIndex(tracks, defect == "changed identity" ? Guid.Empty : id, mediaBefore, mediaAfter);
        if (defect is null)
            Verify();
        else
            Assert.ThrowsAny<XunitException>(Verify);
    }

    /// <summary>Runs standalone startup twice against a real tagged audio fixture and the same persisted catalog.</summary>
    /// <remarks>2026-11-26: Bind the TEST-STARTUP-001 identity and read-only assertions to the native startup composition.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task NativeCompositionFindsTheConfiguredMusicAfterRestart()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-index-");
        try
        {
            var album = root.CreateSubdirectory("Music/Album");
            var path = Path.Combine(album.FullName, "fixture.wav");
            WriteTaggedWave(path);
            await File.WriteAllTextAsync(Path.Combine(album.FullName, "corrupt.mp3"), "bad media", token);
            await File.WriteAllTextAsync(Path.Combine(album.FullName, "notes.txt"), "not music", token);
            var before = await File.ReadAllBytesAsync(path, token);
            var defaults = JsonBootstrapFile.ResolveDefaults(root.FullName, Path.Combine(root.FullName, "Music"));
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
            await session.Dispatch<bool>(async () =>
            {
                var first = await BrowseAsync();
                var second = await BrowseAsync();
                Assert.Equal(first.Revision, second.Revision);
                VerifyIndex(first.Rows.Select(row => (row.Title, row.RelativePath!, row.Id)).ToArray(),
                    Assert.Single(second.Rows).Id, before, await File.ReadAllBytesAsync(path, token));
                Assert.Equal(TrackAvailability.Downloaded, first.Rows[0].Availability);
                return true;

                async Task<CatalogPage> BrowseAsync()
                {
                    await using var startup = DesktopApp.CreateStartup(defaults, null, null);
                    var started = Assert.IsType<Outcome<BeetsMan.Desktop.Bootstrap.DesktopStartupState>.Success>(await startup.StartAsync(token));
                    var page = await started.Value.Workspace!.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)),
                        new RequestContext(Guid.NewGuid(), null), token);
                    return Assert.IsType<Outcome<CatalogPage>.Success>(page).Value;
                }
            }, token);
        }
        finally { root.Delete(recursive: true); }
    }

    private static void WriteTaggedWave(string path)
    {
        using var writer = new BinaryWriter(File.Open(path, FileMode.CreateNew));
        const int sampleBytes = 32_000;
        var title = Encoding.ASCII.GetBytes("Fixture Song\0\0");
        FourCc("RIFF");
        writer.Write(4 + 8 + 16 + 8 + 4 + 8 + title.Length + 8 + sampleBytes);
        FourCc("WAVE");
        FourCc("fmt ");
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16_000);
        writer.Write(32_000);
        writer.Write((short)2);
        writer.Write((short)16);
        FourCc("LIST");
        writer.Write(4 + 8 + title.Length);
        FourCc("INFO");
        FourCc("INAM");
        writer.Write(title.Length);
        writer.Write(title);
        FourCc("data");
        writer.Write(sampleBytes);
        writer.Write(new byte[sampleBytes]);

        void FourCc(string value) => writer.Write(Encoding.ASCII.GetBytes(value));
    }

    private static void VerifyBranding(Control view)
    {
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), item => item.Text == "Beets Man" && item.IsVisible);
        var link = Assert.Single(view.GetVisualDescendants().OfType<HyperlinkButton>(),
            item => AutomationProperties.GetAutomationId(item) == "Startup.Repository" && item.IsVisible && item.IsEnabled);
        Assert.Equal(new Uri("https://github.com/sharpninja/beets-man"), link.NavigateUri ?? Assert.IsType<Uri>(link.CommandParameter));
    }

    /// <summary>Applies the independently exercised SCR01 and SCR02 assertions to the rendered action.</summary>
    /// <remarks>2026-11-28: Measure accessible names, bounds and state contrast for TEST-STARTUP-001 and TEST-CONFIG-002.</remarks>
    internal static void VerifyWinuiAction(Button action, Window window)
    {
        var origin = action.TranslatePoint(default, window);
        Assert.True(origin.HasValue, "The setup action must belong to the window.");
        var contrast = MeasureContrast(action);
        LayoutContract.VerifyAction(new(AutomationProperties.GetAutomationId(action) ?? "", AutomationProperties.GetName(action),
            origin.Value.X, origin.Value.Y, action.Bounds.Width, action.Bounds.Height, contrast.Normal, contrast.Hover, contrast.Pressed));
    }

    private static void VerifyIndex((string Title, string RelativePath, Guid Id)[] tracks, Guid restartedId, byte[] before, byte[] after)
    {
        var track = Assert.Single(tracks);
        Assert.Equal("Fixture Song", track.Title);
        Assert.Equal("Album/fixture.wav", track.RelativePath);
        Assert.NotEqual(Guid.Empty, track.Id);
        Assert.Equal(track.Id, restartedId);
        Assert.Equal(before, after);
    }

    /// <summary>Checks the rendered Fluent presenter across normal, hover and pressed states.</summary>
    /// <remarks>2026-11-26: Reuse the FR-STARTUP-001#ac-button-contrast check for the dark SCR17 and SCR18 plot.</remarks>
    internal static void VerifyContrast(Button button)
    {
        var measured = MeasureContrast(button);
        Assert.True(measured.Normal >= 4.5, "Button content requires 4.5:1 contrast in the normal state.");
        Assert.True(measured.Hover >= 4.5, "Button content requires 4.5:1 contrast in the pointerover state.");
        Assert.True(measured.Pressed >= 4.5, "Button content requires 4.5:1 contrast in the pressed state.");
    }

    internal static (double Normal, double Hover, double Pressed) MeasureContrast(Button button)
    {
        var states = (IPseudoClasses)button.Classes;
        var presenter = Assert.Single(button.GetVisualDescendants().OfType<ContentPresenter>());
        try
        {
            var normal = Sample();
            states.Add(":pointerover");
            var hover = Sample();
            states.Add(":pressed");
            return (normal, hover, Sample());
        }
        finally
        {
            states.Remove(":pressed");
            states.Remove(":pointerover");
        }

        double Sample()
        {
            var label = presenter.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => !string.IsNullOrWhiteSpace(block.Text));
            var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(label?.Foreground ?? presenter.Foreground ?? button.Foreground);
            var brush = Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background ?? Brushes.Transparent);
            var background = brush.Color.A == byte.MaxValue && brush.Opacity == 1
                ? brush.Color : Flatten(brush, Backdrop());
            Assert.Equal(byte.MaxValue, background.A);
            var a = Luminance(Flatten(foreground, background));
            var b = Luminance(background);
            return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
        }

        Color Backdrop()
        {
            var background = Colors.Transparent;
            foreach (var ancestor in button.GetVisualAncestors().Reverse())
            {
                var brush = ancestor switch
                {
                    Panel panel => panel.Background,
                    Border border => border.Background,
                    Avalonia.Controls.Primitives.TemplatedControl control => control.Background,
                    _ => null
                };
                if (brush is ISolidColorBrush color)
                    background = Flatten(color, background);
            }
            return background;
        }

        static Color Flatten(ISolidColorBrush brush, Color background)
        {
            var color = brush.Color;
            var opacity = brush.Opacity * color.A / 255;
            var backing = background.A / 255d * (1 - opacity);
            var alpha = opacity + backing;
            if (alpha == 0) return Colors.Transparent;
            byte Mix(byte source, byte below) => (byte)Math.Round((source * opacity + below * backing) / alpha);
            return Color.FromArgb((byte)Math.Round(alpha * 255), Mix(color.R, background.R), Mix(color.G, background.G), Mix(color.B, background.B));
        }

        static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        static double Linear(byte component)
        {
            var channel = component / 255d;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
    }
}
