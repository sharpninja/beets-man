using System.Collections.Immutable;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the exact native track with separate tag, playback option, and recording version views.</summary>
/// <remarks>2026-12-27: Use the same modal for Library and Now Playing under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
internal sealed class NativeTrackDetailsDialog
{
    private static readonly (string Key, string Label)[] Editable =
    [
        ("title", "Title"), ("artist", "Artist"), ("album", "Album"), ("albumartist", "Album artist"),
        ("genre", "Genre"), ("year", "Year"), ("track", "Track number"), ("disc", "Disc number")
    ];

    private readonly NativeTrackDetailsViewModel model;
    private readonly Func<IEnumerable<CatalogRow>> knownTracks;
    private readonly TextBlock title = new() { FontSize = 23, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock source = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock lookupStatus = Named(new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap },
        "TrackDetails.Tags.LookupStatus", "Metadata lookup result");
    private readonly TextBlock format = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock gain = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock videoPreference = Named(new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap },
        "TrackDetails.Video.Preference", "Preferred video");
    private readonly TextBox fade = Named(new TextBox { PlaceholderText = "Use automatic duration", MinWidth = 160 },
        "TrackDetails.Playback.FadeSeconds", "Crossfade start seconds before track end");
    private readonly ComboBox profiles = Named(new ComboBox { MinWidth = 180 }, "TrackDetails.Playback.Equalizer", "Track equalizer profile");
    private readonly ListBox versions = Named(new ListBox { MaxHeight = 230 }, "TrackDetails.Versions.List", "Confirmed versions");
    private readonly ComboBox linkCandidates = Named(new ComboBox { MinWidth = 190 }, "TrackDetails.Versions.Candidate", "Alternate native track");
    private readonly ComboBox classification = Named(new ComboBox { MinWidth = 130 }, "TrackDetails.Versions.Classification", "Recording classification");
    private readonly ComboBox suggestions = Named(new ComboBox { IsVisible = false, MinWidth = 160 }, "TrackDetails.Tags.Suggestions", "Metadata suggestions");
    private readonly ComboBox albumProfiles = Named(new ComboBox { MinWidth = 160 }, "TrackDetails.Playback.AlbumProfile", "Album EQ profile");
    private readonly TextBlock albumName = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Control albumProfileCard;
    private readonly NativePlaybackProfileEditor profileEditor;
    private readonly Dictionary<string, TextBox> editors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> embedded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> extendedCatalog = new(StringComparer.Ordinal);
    private readonly Button save;
    private readonly Button lookup;
    private readonly Button useSuggestion;
    private readonly Button tryMusicBrainz = Named(new Button { Content = "Try MusicBrainz once", IsVisible = false },
        "TrackDetails.Tags.TryMusicBrainz", "Try MusicBrainz for this lookup");
    private readonly Button readEmbedded = Named(new Button { Content = "Read embedded tags", IsVisible = false },
        "TrackDetails.Tags.ReadEmbedded", "Read embedded tags for this lookup");
    private readonly TabControl tabs;
    private readonly Func<NativeTrackDetailsSnapshot, Task<VideoPreference?>>? readVideoPreference;
    private VideoPreference? acceptedVideoPreference;
    private NativeTrackDetailsSnapshot? displayed;

    /// <summary>Builds the dialog in the workspace modal host with reachable compact actions.</summary>
    /// <remarks>2026-12-29: Display the exact saved video through either entry point for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    internal NativeTrackDetailsDialog(NativeTrackDetailsViewModel model, Func<IEnumerable<CatalogRow>> knownTracks,
        Func<NativeTrackDetailsSnapshot, Task>? openVideo = null,
        Func<NativeTrackDetailsSnapshot, Task<VideoPreference?>>? readVideoPreference = null)
    {
        this.model = model;
        this.knownTracks = knownTracks;
        this.readVideoPreference = readVideoPreference;
        var fields = new StackPanel().WithSpacing(gap: 5);
        foreach (var (key, label) in Editable)
        {
            var editor = Named(new TextBox(), $"TrackDetails.Tags.{key}", $"Catalog {label}");
            var file = Named(new TextBlock { TextWrapping = TextWrapping.Wrap },
                $"TrackDetails.Tags.Embedded.{key}", $"Embedded {label}");
            editors.Add(key, editor);
            embedded.Add(key, file);
            fields.Children.Add(new StackPanel
            {
                Children = { new TextBlock { Text = label, FontWeight = FontWeight.SemiBold }, editor, file }
            }.WithSpacing(gap: 3));
        }

        AddExtendedTagRows(fields);
        lookup = Named(new Button { Content = "Look up metadata" }, "TrackDetails.Tags.Lookup", "Look up metadata");
        lookup.Click += async (_, _) => await model.LookupMetadataCommand.ExecuteAsync(null);
        tryMusicBrainz.Command = model.RecoverMetadataCommand;
        tryMusicBrainz.CommandParameter = MetadataRecoveryAction.MusicBrainz;
        readEmbedded.Command = model.RecoverMetadataCommand;
        readEmbedded.CommandParameter = MetadataRecoveryAction.EmbeddedTags;
        useSuggestion = Named(new Button { Content = "Use suggestion", IsVisible = false }, "TrackDetails.Tags.UseSuggestion", "Use selected metadata suggestion");
        useSuggestion.Click += (_, _) =>
        {
            if (suggestions.SelectedItem is Suggestion choice)
                ApplySuggestion(choice.Candidate);
        };

        var tagPanel = new StackPanel
        {
            Children = { source, format, new WrapPanel
                { Children = { lookup, suggestions, useSuggestion, tryMusicBrainz, readEmbedded } }.WithSpacing(itemGap: 8, lineGap: 6), lookupStatus, fields }
        }.WithSpacing(gap: 9);
        if (openVideo is not null)
        {
            var video = Named(new Button { Content = "Music video" }, "TrackDetails.Video", "Music video");
            video.Click += async (_, _) =>
            {
                if (model.Snapshot is { } recording)
                    await openVideo(recording);
            };
            tagPanel.Children.Insert(0, new WrapPanel { Children = { video, videoPreference } }.WithSpacing(itemGap: 8, lineGap: 6));
        }
        var saveAlbum = Named(new Button { Content = "Save album profile" }, "TrackDetails.Playback.SaveAlbumProfile", "Save album EQ profile");
        saveAlbum.Click += async (_, _) =>
        {
            if (albumProfiles.SelectedItem is ProfileChoice profile)
                await model.SaveAlbumProfileCommand.ExecuteAsync(profile.Id);
        };
        albumProfileCard = WorkspaceChrome.SettingCard("Album EQ profile", "TrackDetails.Playback.AlbumEqualizerCard",
            new WrapPanel { Children = { albumProfiles, saveAlbum } }.WithSpacing(itemGap: 8, lineGap: 6), albumName);
        profileEditor = new(model);
        var newProfile = Named(new Button { Content = "New profile" }, "TrackDetails.EqProfile.New", "New EQ profile");
        newProfile.Click += (_, _) => profileEditor.Open(null);
        var editProfile = Named(new Button { Content = "Edit selected profile", IsEnabled = false },
            "TrackDetails.EqProfile.Edit", "Edit selected custom EQ profile");
        editProfile.Click += (_, _) =>
        {
            if (SelectedTrackProfile() is { Kind: PlaybackProfileKind.Custom } selected)
                profileEditor.Open(selected);
        };
        profiles.SelectionChanged += (_, _) => editProfile.IsEnabled = SelectedTrackProfile()?.Kind == PlaybackProfileKind.Custom;
        NativePlaybackProfile? SelectedTrackProfile() => profiles.SelectedItem is ProfileChoice { Id: { } id }
            ? model.Snapshot?.Profiles.FirstOrDefault(profile => profile.ProfileId == id) : null;

        var soundPanel = new StackPanel
        {
            Children =
            {
                gain,
                WorkspaceChrome.SettingCard("Start crossfade before track end", "TrackDetails.Playback.FadeCard", fade,
                    new TextBlock { Text = "Seconds", TextWrapping = TextWrapping.Wrap }),
                WorkspaceChrome.SettingCard("Track EQ profile", "TrackDetails.Playback.EqualizerCard", profiles),
                albumProfileCard,
                new WrapPanel { Children = { newProfile, editProfile } }.WithSpacing(itemGap: 8, lineGap: 6),
                profileEditor.Pane
            }
        }.WithSpacing(gap: 9);
        classification.ItemsSource = new[]
        {
            new ClassificationChoice(RecordingClassification.Unknown, "Unclassified"),
            new ClassificationChoice(RecordingClassification.Studio, "Studio"),
            new ClassificationChoice(RecordingClassification.LivePerformance, "Live performance"),
            new ClassificationChoice(RecordingClassification.Karaoke, "Karaoke")
        };
        classification.SelectedIndex = 0;
        var confirm = VersionAction("Confirm link", "TrackDetails.Versions.Confirm", async () =>
        {
            if (linkCandidates.SelectedItem is TrackChoice track && classification.SelectedItem is ClassificationChoice choice)
                await model.ConfirmVersionCommand.ExecuteAsync(new TrackDetailsVersionEdit(track.Id, choice.Kind));
        });
        var playVersion = VersionAction("Play this version", "TrackDetails.Versions.Play", async () =>
        {
            if (versions.SelectedItem is VersionChoice version)
                await model.PlayVersionCommand.ExecuteAsync(version.Row.StableTrackId);
        });
        var prefer = VersionAction("Prefer this version", "TrackDetails.Versions.Prefer", async () =>
        {
            if (versions.SelectedItem is VersionChoice version)
                await model.PreferVersionCommand.ExecuteAsync(version.Row.StableTrackId);
        });
        var clear = VersionAction("Clear preference", "TrackDetails.Versions.Clear", () => model.PreferVersionCommand.ExecuteAsync(null));
        var classify = VersionAction("Update classification", "TrackDetails.Versions.Mark", async () =>
        {
            if (versions.SelectedItem is VersionChoice version && classification.SelectedItem is ClassificationChoice choice)
                await model.ConfirmVersionCommand.ExecuteAsync(new TrackDetailsVersionEdit(version.Row.StableTrackId, choice.Kind));
        });
        var versionPanel = new StackPanel
        {
            Children =
            {
                new WrapPanel { Children = { linkCandidates, classification, confirm } }.WithSpacing(itemGap: 8, lineGap: 6),
                versions,
                new WrapPanel { Children = { playVersion, prefer, clear, classify } }.WithSpacing(itemGap: 8, lineGap: 6)
            }
        }.WithSpacing(gap: 8);
        tabs = new TabControl
        {
            ItemsSource = new[]
            {
                Named(new TabItem { Header = "Tags", Content = tagPanel }, "TrackDetails.Tags", "Tags"),
                Named(new TabItem { Header = "Playback Options", Content = soundPanel }, "TrackDetails.Playback", "Playback Options"),
                Named(new TabItem { Header = "Versions", Content = versionPanel }, "TrackDetails.Versions", "Versions")
            }
        };

        save = Named(new Button { Content = "Save", IsEnabled = false }, "TrackDetails.Save", "Save track details");
        save.Click += async (_, _) => await SaveAsync();
        var close = Named(new Button { Content = "Close", Command = model.CloseCommand }, "TrackDetails.Close", "Close Track Details");
        var refresh = Named(new Button { Content = "Reload", Command = model.ReloadCommand }, "TrackDetails.Reload", "Reload track details");
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { refresh, close, save } }.WithSpacing(itemGap: 8, lineGap: 6);
        var content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            Children = { title, new ScrollViewer { Content = tabs }, message, actions }
        }.WithSpacing(rowGap: 10);
        Grid.SetRow(content.Children[1], 1);
        Grid.SetRow(message, 2);
        Grid.SetRow(actions, 3);
        Dialog = Named(WorkspaceDialog.Frame(content, maxWidth: 850, centered: true), "TrackDetails.Dialog", "Track Details");
        Dialog.IsVisible = false;
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape)
                return;
            model.CloseCommand.Execute(null);
            args.Handled = true;
        };
        model.PropertyChanged += (_, _) => Project();
    }

    /// <summary>Provides the modal over either desktop source workspace.</summary>
    internal Border Dialog { get; }

    /// <summary>Reopens the same modal for the supplied exact track.</summary>
    internal async Task OpenAsync(Guid track)
    {
        videoPreference.IsVisible = false;
        await model.OpenCommand.ExecuteAsync(track);
        if (Dialog.IsVisible)
            (save.IsEnabled ? (Control)save : tabs).Focus();
        if (readVideoPreference is not null && model.Snapshot is { } snapshot &&
            await readVideoPreference(snapshot) is { } preference)
            ShowVideoPreference(preference);
    }

    /// <summary>Shows saved or cleared video readback only for the recording the dialog still owns.</summary>
    internal void ShowVideoPreference(VideoPreference preference)
    {
        if (!Dialog.IsVisible || model.Snapshot is not { } snapshot ||
            VideoChoiceView.RecordingOf(snapshot) != preference.Recording ||
            acceptedVideoPreference is { } current && current.Recording == preference.Recording && current.Revision > preference.Revision)
            return;
        acceptedVideoPreference = preference;
        videoPreference.Text = $"Preferred video: {preference.Title ?? preference.VideoId ?? "None"}";
        videoPreference.IsVisible = true;
    }

    /// <summary>Opens the audible track when the active playback owner agrees with the selected native catalog.</summary>
    /// <remarks>2026-12-27: Share the exact modal while preserving Direct catalog identity for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    internal Task OpenFromPlaybackAsync(Guid track) => model.CanOpenPlaybackDetails ? OpenAsync(track) : Task.CompletedTask;

    /// <summary>Checks whether the active playback queue can safely open this dialog.</summary>
    internal bool CanOpenFromPlayback() => model.CanOpenPlaybackDetails;

    /// <summary>Projects accepted results and restores rejected edits when the same recording reopens.</summary>
    /// <remarks>2026-12-27: Show the exact recording's rejected draft under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    private void Project()
    {
        Dialog.IsVisible = model.OpenedTrack.HasValue;
        var state = model.Snapshot;
        if (state is null)
        {
            title.Text = "Track Details";
            save.IsEnabled = false;
            lookup.IsEnabled = false;
            tabs.IsVisible = false;
            profileEditor.Close();
            displayed = null;
        }
        else if (!ReferenceEquals(displayed, state))
        {
            var sameScope = displayed is { } prior &&
                NativeTrackDetailsViewModel.DraftRecording(prior.File.Identity) == NativeTrackDetailsViewModel.DraftRecording(state.File.Identity);
            var reopenedDraft = sameScope ? null : model.FindRejectedDraft(state.File.Identity);
            var retainedTags = sameScope && model.SaveResult?.NativeTags.Disposition is TrackDetailsSaveDisposition.Failed or TrackDetailsSaveDisposition.Stale or TrackDetailsSaveDisposition.Pending;
            var retainedOptions = sameScope && model.SaveResult?.PlaybackOptions.Disposition is TrackDetailsSaveDisposition.Failed or TrackDetailsSaveDisposition.Stale;
            // 2026-12-27: An album-only receipt must not replace unapplied track controls under FR-PLAYBACKPROFILE-001#ac-eq-profiles.
            var sameTrackDraft = sameScope && displayed is { } previous &&
                ReferenceEquals(previous.CatalogTags, state.CatalogTags) && ReferenceEquals(previous.Options, state.Options);
            var albumOnly = sameTrackDraft && displayed?.AlbumOptions != state.AlbumOptions;
            var profilesOnly = sameTrackDraft && displayed?.Profiles != state.Profiles;
            displayed = state;
            if (albumOnly || profilesOnly)
            {
                var pendingAlbum = (albumProfiles.SelectedItem as ProfileChoice)?.Id;
                ProjectTrackProfiles(state, (profiles.SelectedItem as ProfileChoice)?.Id);
                ProjectAlbum(state, pendingAlbum, preserveDraft: profilesOnly && !albumOnly);
                return;
            }
            if (!sameScope)
            {
                profileEditor.Close();
                tabs.SelectedIndex = 0;
            }
            tabs.IsVisible = true;
            title.Text = state.File.Title;
            source.Text = state.MetadataSource switch
            {
                MetadataProviderPreferences.MusicBrainz => "Metadata source: MusicBrainz",
                MetadataProviderPreferences.EmbeddedTags => "Metadata source: Embedded tags",
                { } id => $"Metadata source: {id}",
                _ => "Metadata source unavailable"
            };
            format.Text = state.Embedded is { Format.Length: > 0 } facts ? $"Audio format: {facts.Format}" : "Embedded audio facts unavailable";
            gain.Text = state.Options.GainOffsetDb is { } value
                ? $"Measured track gain: {value.ToString("+0.0;-0.0;0.0", CultureInfo.CurrentCulture)} dB" : "Measured track gain unavailable";
            foreach (var (key, _) in Editable)
            {
                if (!retainedTags)
                    editors[key].Text = reopenedDraft?.Tags?.TryGetValue(key, out var draftTag) == true
                        ? draftTag : state.CatalogTags.Tags.GetValueOrDefault(key);
                embedded[key].Text = state.Embedded?.Tags.GetValueOrDefault(key) is { } tag ? $"Embedded: {tag}" : "Embedded: empty";
            }
            foreach (var (key, _) in TrackDetailsExtendedTags.Fields)
            {
                extendedCatalog[key].Text = state.File.ExtendedCatalogTags?.GetValueOrDefault(key);
                embedded[key].Text = state.Embedded?.Tags.GetValueOrDefault(key) is { } tag ? $"Embedded: {tag}" : "Embedded: empty";
            }
            if (!retainedOptions)
            {
                var trackOptions = reopenedDraft?.Options ?? state.Options;
                fade.Text = trackOptions.CrossfadeOffsetTicks is { } ticks
                    ? TimeSpan.FromTicks(ticks).TotalSeconds.ToString("G", CultureInfo.CurrentCulture) : null;
                ProjectTrackProfiles(state, trackOptions.EqProfileId);
            }
            ProjectAlbum(state);
            versions.ItemsSource = state.VersionRows.Select(row => new VersionChoice(row)).ToArray();
            linkCandidates.ItemsSource = knownTracks().Where(track => track.NativeEntityRevision is > 0 && track.TrackIds.Length == 1 &&
                track.TrackIds[0] != state.File.Identity.StableEntityId).DistinctBy(track => track.TrackIds[0])
                .Select(track => new TrackChoice(track.TrackIds[0], track.Title)).OrderBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            save.IsEnabled = true;
            lookup.IsEnabled = true;
        }

        var matches = model.Lookup?.Candidates.Select(candidate => new Suggestion(candidate)).ToArray();
        suggestions.ItemsSource = matches;
        suggestions.IsVisible = matches is { Length: > 0 };
        useSuggestion.IsVisible = suggestions.IsVisible;
        ProjectLookupResult();
        message.Text = model.Failure is { } failure ? failure.Code : FormatSave(model.SaveResult);
    }

    /// <summary>Shows the actual lookup provider and the one-time recovery it offers.</summary>
    /// <remarks>2026-12-27: Expose unsupported sources and reviewable results under FR-MEDIAWORKFLOW-001#ac-explicit-provider.</remarks>
    private void ProjectLookupResult()
    {
        var result = model.Lookup;
        tryMusicBrainz.IsVisible = result?.Alternatives.Contains(MetadataRecoveryAction.MusicBrainz) == true;
        readEmbedded.IsVisible = result?.Alternatives.Contains(MetadataRecoveryAction.EmbeddedTags) == true;
        lookupStatus.Text = result switch
        {
            { Status: MetadataLookupStatus.Unsupported, Provider.Label: var label } => $"{label} does not support track lookup.",
            { Status: MetadataLookupStatus.NoMatch, Provider.Label: var label } => $"No track match from {label}.",
            { Provider.Label: var label } => $"Suggestions from {label}",
            _ => null
        };
        lookupStatus.IsVisible = lookupStatus.Text is not null;
    }

    /// <summary>Refreshes reusable profile choices while retaining the requested track selection.</summary>
    /// <remarks>2026-12-27: Keep saved curves and assignments independent for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    private void ProjectTrackProfiles(NativeTrackDetailsSnapshot state, Guid? selected)
    {
        var inherited = new ProfileChoice(null, InheritedProfileLabel(state));
        var choices = state.Profiles.Select(profile => new ProfileChoice(profile.ProfileId, profile.Name)).Prepend(inherited).ToArray();
        profiles.ItemsSource = choices;
        profiles.SelectedItem = choices.FirstOrDefault(choice => choice.Id == selected) ?? choices[0];
    }

    /// <summary>Names the saved fallback for the opened track and, when assigned, its displayed album.</summary>
    /// <remarks>2026-12-27: Present inheritance under FR-PLAYBACKPROFILE-001#ac-track-details without making an active-deck claim.</remarks>
    private static string InheritedProfileLabel(NativeTrackDetailsSnapshot state)
    {
        var albumProfile = state.AlbumOptions?.EqProfileId;
        if (state.PlaybackPolicy is null && albumProfile is null)
            return "Inherited profile unavailable";
        var policy = state.PlaybackPolicy ?? NativePlaybackPolicy.Default;
        var genre = state.CatalogTags.Tags.GetValueOrDefault("genre");
        var (profileId, source) = policy.SelectInheritedEqualizer(albumProfile, string.IsNullOrWhiteSpace(genre) ? [] : [genre]);
        if (profileId is null)
            return "Inherited from player defaults";
        var profile = state.Profiles.FirstOrDefault(choice => choice.ProfileId == profileId);
        if (profile is null)
            return "Inherited profile unavailable";
        return source == PlaybackProfileSource.Album
            ? $"Inherited in {state.File.Album?.Name} · {profile.Name}"
            : $"Inherited from genre · {profile.Name}";
    }

    /// <summary>Projects the profile of the exact native album, independently of the track editor.</summary>
    /// <remarks>2026-12-27: Show the accepted album readback for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    private void ProjectAlbum(NativeTrackDetailsSnapshot state, Guid? draft = null, bool preserveDraft = false)
    {
        albumProfileCard.IsVisible = state.File.Album is not null && state.AlbumOptions is not null;
        if (!albumProfileCard.IsVisible)
            return;
        albumName.Text = state.File.Album!.Name;
        var choices = state.Profiles.Select(profile => new ProfileChoice(profile.ProfileId, profile.Name)).Prepend(new(null, "None")).ToArray();
        albumProfiles.ItemsSource = choices;
        var selected = preserveDraft ? draft : state.AlbumOptions!.EqProfileId;
        albumProfiles.SelectedItem = choices.FirstOrDefault(choice => choice.Id == selected) ?? choices[0];
    }

    /// <summary>Adds read-only extended catalog fields with a separate embedded value for each field.</summary>
    /// <remarks>2026-12-27: Keep read-only fields out of the approved native patch under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    private void AddExtendedTagRows(StackPanel fields)
    {
        foreach (var (key, label) in TrackDetailsExtendedTags.Fields)
        {
            var catalog = Named(new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, PlaceholderText = "Empty" },
                $"TrackDetails.Tags.{key}", $"Catalog {label} (read-only)");
            var file = Named(new TextBlock { TextWrapping = TextWrapping.Wrap },
                $"TrackDetails.Tags.Embedded.{key}", $"Embedded {label}");
            extendedCatalog.Add(key, catalog);
            embedded.Add(key, file);
            fields.Children.Add(new StackPanel
            {
                Children = { new TextBlock { Text = $"{label} (read-only)", FontWeight = FontWeight.SemiBold }, catalog, file }
            }.WithSpacing(gap: 3));
        }
    }

    /// <summary>Copies the selected provider suggestion into the draft without publishing it.</summary>
    private void ApplySuggestion(MetadataCandidate value)
    {
        if (value.Title is { } name)
            editors["title"].Text = name;
        if (value.Artist is { } artist)
            editors["artist"].Text = artist;
        if (value.Album is { } album)
            editors["album"].Text = album;
        if (value.AlbumArtist is { } albumArtist)
            editors["albumartist"].Text = albumArtist;
    }

    /// <summary>Submits only changed editable fields and the proposed independent app options.</summary>
    private async Task SaveAsync()
    {
        if (displayed is not { } current)
            return;
        var tags = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.Ordinal);
        foreach (var (key, editor) in editors)
        {
            var entered = string.IsNullOrWhiteSpace(editor.Text) ? null : editor.Text;
            if (!string.Equals(entered, current.CatalogTags.Tags.GetValueOrDefault(key), StringComparison.Ordinal))
                tags.Add(key, entered);
        }
        TimeSpan? offset = null;
        if (!string.IsNullOrWhiteSpace(fade.Text))
        {
            if (!double.TryParse(fade.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var seconds) ||
                !double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
            {
                message.Text = "Enter a nonnegative crossfade offset in seconds.";
                fade.Focus();
                return;
            }
            offset = TimeSpan.FromSeconds(seconds);
        }
        var eq = (profiles.SelectedItem as ProfileChoice)?.Id;
        var optionsChanged = eq != current.Options.EqProfileId || offset?.Ticks != current.Options.CrossfadeOffsetTicks;
        if (tags.Count > 0 || optionsChanged)
            await model.SaveCommand.ExecuteAsync(new TrackDetailsDraft(tags.ToImmutable(), optionsChanged, eq, offset));
    }

    /// <summary>Shows the status of the two individual writers.</summary>
    private static string FormatSave(NativeTrackDetailsSaveResult? result) => result is null ? string.Empty :
        $"Catalog tags {FormatStage(result.NativeTags)}. Playback options {FormatStage(result.PlaybackOptions)}.";

    /// <summary>Forwards actionable repository and pending job feedback to the modal.</summary>
    private static string FormatStage(TrackDetailsSaveStage stage) => stage.Disposition switch
    {
        TrackDetailsSaveDisposition.Unchanged => "unchanged",
        TrackDetailsSaveDisposition.Saved => "saved",
        TrackDetailsSaveDisposition.Pending => "pending publication",
        TrackDetailsSaveDisposition.Stale => "changed elsewhere. Reload to review and retry",
        _ => stage.Code ?? "save failed"
    };

    /// <summary>Gives the control a stable automation identifier and display label.</summary>
    private static T Named<T>(T ui, string id, string name) where T : Control
    {
        AutomationProperties.SetAutomationId(ui, id);
        AutomationProperties.SetName(ui, name);
        return ui;
    }

    /// <summary>Displays the user-facing EQ name while retaining its stable ID.</summary>
    private sealed record ProfileChoice(Guid? Id, string Name)
    {
        /// <inheritdoc />
        public override string ToString() => Name;
    }

    /// <summary>Creates a version action that acts only when its current input is available.</summary>
    private static Button VersionAction(string label, string id, Func<Task> action)
    {
        var button = Named(new Button { Content = label }, id, label);
        button.Click += async (_, _) => await action();
        return button;
    }

    /// <summary>Displays a possible recording with its exact stable identity.</summary>
    private sealed record TrackChoice(Guid Id, string Title)
    {
        /// <inheritdoc />
        public override string ToString() => Title;
    }

    /// <summary>Shows a readable classification while carrying the domain value.</summary>
    private sealed record ClassificationChoice(RecordingClassification Kind, string Label)
    {
        /// <inheritdoc />
        public override string ToString() => Label;
    }

    /// <summary>Displays a confirmed recording and its retained preference.</summary>
    private sealed record VersionChoice(TrackDetailsVersionInfo Row)
    {
        /// <inheritdoc />
        public override string ToString() => Row.Preferred ? $"{Row.Title} · Preferred" : Row.Title;
    }

    /// <summary>Displays a provider's proposed title without changing the source recording.</summary>
    private sealed record Suggestion(MetadataCandidate Candidate)
    {
        /// <inheritdoc />
        public override string ToString() => string.Join(" · ", new[] { Candidate.Title, Candidate.Artist, Candidate.Album }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
    }
}
