# Beets-man testing observations

Observations from Payton's testing, with diagnosis against commit `611e585`. These are notes only; no code has been changed.

## 1. No way to assign hotkeys in Settings

- **Observed:** Settings offers no usable way to assign hotkeys.
- **Diagnosis (medium-high):** Shortcut model, LiteDB `shortcut_bindings`, handlers and `ShortcutsViewModel` exist, and Settings hosts a Shortcuts route (`Workspace.Shortcuts`). Assignment is hard to discover and fragile: select a row, click the icon-only Reassign button, then type into a read-only capture box. Row click does not start capture. During capture, `BindContextualShortcuts` still dispatches Ctrl/Alt/Meta shortcuts (`IsTextEntry` only guards unmodified keys), so e.g. Ctrl+F leaves Settings. If capture focus fails, Space toggles play/pause.
- **Files:** `Views/ShortcutsView.cs`, `Views/SettingsView.cs`, `Views/LibraryView.Shortcuts.cs`, `Presentation/SettingsViewModel.cs`, `Configuration/ShortcutCatalog.cs`, `Configuration/ShortcutHandlers.cs`, `Adapters/Persistence/LiteDbShortcuts.cs`.
- **Suggested fix:** Start capture from the row (visible Assign button or double-click); suppress in-app shortcut dispatch while `CaptureTarget` is set; focus the capture box after layout.

## 2. Artist / Album / Genre nav items show an empty grid

- **Observed:** Clicking Artists or Albums in the left nav shows an empty grid. There is no Genre nav item.
- **Design intent (Payton):** The nav items should group the library. The toolbar Group-by dropdown was never intended. The Group-by options (Artist, Album, Genre, Year) need to be the nav menu items, and the dropdown should be removed. A Genre nav item is required.
- **Diagnosis (medium-high):** Nav Artists/Albums send `BrowseCatalog(Artists|Albums, empty filter, TrackNumber)`, which only reads `catalog_artists` / `catalog_albums`; nothing is derived from tracks. `StandaloneMusicIndex.AddFile` inserts an artist only when TagLib `FirstPerformer`/`FirstAlbumArtist` is set and an album only when `tag.Album` is set, and already-indexed paths are skipped with no backfill. Tracks still appear under Overview while Artists/Albums stay empty. Grid binding and click handling checked out for a single click. `CatalogCategory` has no Genres.
- **Files:** `Views/LibraryView.cs`, `Views/MusicGridGrouping.cs`, `Presentation/LibraryViewModel.cs`, `Library/CatalogContracts.cs`, `Adapters/Persistence/LiteDbCatalogReader.cs`, `Adapters/Configuration/StandaloneMusicIndex.cs`, `DesktopStartup.cs`.
- **Quick check:** Blank Artist/Album cells in Overview, or tracks > 0 with zero artists/albums in `~/.local/share/beets-man/data/beets-man.db`, confirms the indexing cause.
- **Suggested direction:** Make Artist / Album / Genre / Year nav items that apply grouping over the track library; remove the Group-by dropdown; add an empty-state message; add an integration test that indexes tagged files and browses via the nav path.

## 3. Clicking nav items too quickly crashes the app

- **Observed:** Rapid nav clicks crash the app.
- **Diagnosis (medium-high):** Catalog buttons bind `BrowseCommand` and also an async Click handler (`LeaveSyncDirectory()` then `showLibrary()`). Neither cancels an in-flight load. Overlapping requests run `PresentCatalog` (`Columns.Clear()`, replace `ItemsSource`, `SelectedItems.Add`) mid-layout, and the unhandled exception takes down the Avalonia process. `NavigateCommand` drops overlapping writes via `TryEnterWrite`, but the Click side effects still run.
- **Files:** `Views/LibraryView.cs`, `Presentation/ShellViewModel.cs`, `Presentation/PresentationViewModel.cs`, `PresentationState/ShellHandlers.cs`.
- **Suggested fix:** One serialized navigation path with cancellation; project the grid only for the latest request; drop the competing async Click.

## 4. Windows integration tests show a security prompt

- **Observed:** Windows integration tests display a UAC-style dialog. Requirement: unit and integration tests must run unattended.
- **Diagnosis (high):** It is the Windows Defender Firewall "Windows Security Alert", not real UAC elevation. Nuke excludes `NativeDesktop` and `CrossMachine` from unattended runs but not `Category=NetworkIntegration`, so `MigrationIntegrationTests` runs `DirectPeerLanDiscoveryTests` and `DirectPeerDesktopStartupTests`. These bind UDP `0.0.0.0:5353` with a multicast join (`DirectPeerLanDiscovery.cs`) and a `TcpListener` on `IPAddress.Any` (`DirectPeerDesktopNetwork.StartAsync`). No admin manifest, `runas`, or installer is involved.
- **Suggested fix:** In `build/Build.cs` `RunTests`, exclude `Category!=NetworkIntegration` unless `BEETSMAN_TEST_NETWORK=1`. Provision any firewall rule for the LAN lane out of band, never from tests.


## 5. Clicking a grid group header should select the group

- **Expected (Payton):** In a grouped grid, clicking a group header selects all items in that group.
- **Expected drag behavior (Payton):** Dragging a group header selects all items in that group and drags them together.

## 6. Audio CD ripping is missing

- **Observed (Payton):** Beets Man does not include audio CD ripping, a vital Windows Media Player workflow.
- **Expected:** Rip tracks from a physical audio CD in Beets Man and bring the resulting files into the beets library. Importing audio files already on disk does not cover this workflow.
- **Metadata (Payton):** Automatically identify the album, track titles, and artists from the disc. Populate track number, title, track artist, album title, and album artist in the ripped files before beets imports them. Preserve per-track artists on compilations; let users review or correct partial, ambiguous, or missing matches rather than writing guesses.
- **Encoding (Payton):** Let users configure the output format, audio encoder, and applicable quality settings using the capabilities of the FFmpeg installation that will perform the rip. Detect available audio encoders and output formats at runtime, offer only compatible combinations, and validate the selected settings before ripping. If FFmpeg or the selected encoder is unavailable, explain the problem rather than silently substituting another format.
- **Windows distribution (Payton):** Ship Beets Man as a WiX-built MSI. Windows setup must detect and reuse a usable installed FFmpeg; when absent or unusable, provide FFmpeg by bundling a vetted build or downloading and installing a verified build. Keep both delivery options open. Verify FFmpeg detection and encoder discovery after installation, and preserve an existing usable installation.

## 7. Baseline beets library-management parity is incomplete

- **Scope:** Beets Man is a UI for core beets library management. Upstream plugin parity belongs in extensions. Audio CD ripping is a separate Windows Media Player workflow tracked in observation #6.
- **P0 — Open and manage an existing native library:** Discover or select the existing beets configuration, database, and music root. Show all preexisting albums and singleton tracks without reimporting, copying, or modifying anything on open. Use native beets-backed reads on the local machine or through the configured host. Beets owns its catalog and configuration; LiteDB stores only app-specific state, not a second track, album, or artist catalog.
- **P0 — Honor the existing configuration:** Use the library's effective core configuration, including its path rules, includes, and import defaults. Show the effective configuration and disclose any supported override before running a write. Preserving the YAML on disk is not enough if jobs use different rules.
- **P1 — Find and select:** Add native item and album queries: keywords, field filters, ranges, exclusions, combinations, and sort order. Support whole-album and filtered-result selection across pages; show the exact targets before a bulk write.
- **P1 — Complete import and retagging:** Add explicit copy, move, and in-place modes; surface duplicate decisions and skipped/failed items; support existing-library retagging without reuploading audio. Verify singleton, multi-album folder, and supported archive intake against upstream beets. Keep the existing match, keep-tags, and skip flow.
- **P1 — Complete metadata maintenance:** Add album-level and bulk edits and expose supported native fields beyond the current single-track editor. Separate previewable “read tags from files” (update) from “write catalog tags to files” (write). Refresh changes made outside Beets Man, surface missing files, and reject stale write targets.
- **P1 — Complete organization and removal:** Apply the library's naming rules; expose the difference between a true move, a copy, and repointing a catalog record. Support album and filtered-set operations; show affected paths and collisions before applying. Preserve the existing distinction between removing catalog entries and explicitly deleting audio.
- **P2 — Library inspection:** Expose core library statistics, native field discovery, and actionable diagnostics for config and command failures.
- **Acceptance check:** Start with an independently populated native library (albums and singletons), a real configuration, and empty app state. Open in the UI with no native writes. Compare results with beets; make a UI edit and verify it in beets, then make an external beets edit and verify it after UI refresh. Repeat for local and registered-host use, and verify that LiteDB does not persist a duplicate catalog.
- **Audit basis:** Commit `611e585`; 17 focused host integration tests passed, but the existing-library setup test uses an empty native catalog. See the [upstream core commands](https://beets.readthedocs.io/en/stable/reference/cli.html) and the [Beets Man desktop command catalog](docs/architecture/ui-commands.md).

## 8. FFmpeg audio transcoding and extraction from video

- **Requested (Payton):** Let users convert existing audio files to another format and extract an audio-only file from a video using FFmpeg.
- **Encoding:** Reuse the FFmpeg capability detection and output settings from observation #6. Offer compatible formats, encoders, and quality settings from the actual FFmpeg build. For video with multiple audio tracks, let users select the track. Offer extraction without re-encoding when the output container supports stream copy.
- **Output and tags:** Preserve the source by default. Carry over supported metadata. In the extraction dialog, show an Import to library toggle that is on by default. After successful extraction, hand off to the normal beets import flow when enabled. When off, save the audio file only; do not create a library entry. Verify that beets can read the tags rather than relying only on FFmpeg output.
- **Acceptance check:** Transcode a tagged audio file and extract the selected audio track from a video with multiple tracks. Verify the output formats, readable tags, and unchanged source files. Check that the default imports the extracted track and disabling the toggle leaves the library unchanged. Report missing audio tracks or unsupported settings without producing a misleading success.
- **Scope:** This is a Beets Man feature request, separate from baseline beets parity and upstream plugin parity.

## 9. Audio volume leveling to a configurable global baseline

- **Requested (Payton):** Let users set one app-wide loudness target so tracks from different sources play at a consistent perceived volume.
- **Behavior (Payton):** Measure perceived loudness and store a per-track gain offset in dB in LiteDB as Beets Man playback state, keyed by the track's native library identity. Apply the offset only during playback. Do not resample, re-encode, rewrite tags, or alter source files or generated outputs for leveling. Prevent clipping and report when a track cannot safely reach the target.
- **Acceptance check:** Verify quiet and loud tracks use their stored offsets after restart and play toward the same global target without clipping. Changing the target must update the effective offsets without rewriting media. Verify source and generated file bytes remain unchanged when leveling is enabled and that disabling leveling bypasses the offsets.

## 10. Per-track crossfade start offset

- **Requested (Payton):** Let users set and clear a crossfade start offset for each track, measured backward from the end of the outgoing track. For example, an offset of 8 seconds on a 3:00 track starts the transition at 2:52.
- **Behavior:** Store the override in LiteDB as Beets Man playback state, keyed by the track's native library identity. When automatic crossfade is enabled and there is a next track, the override replaces the default start timing for that track. Clearing it restores the default. Reject negative offsets or offsets longer than the track, and do not modify media files or tags.
- **Acceptance check:** Verify that a saved offset applies after restart and across playlists, that an unconfigured track still uses default timing, and that clearing the offset restores default timing.

## 11. Saved EQ profiles for tracks and albums

- **Requested (Payton):** Let users save named, reusable equalizer profiles and assign or clear a profile on individual tracks or whole albums.
- **Suggested behavior:** Store profiles and assignments in LiteDB as Beets Man playback state, referencing native library identities. On playback, use the track assignment first, then the album assignment, then the normal player EQ setting. Show which profile is active and where it came from. Do not alter audio files or tags.
- **Acceptance check:** Save and reuse a profile, assign it to an album, and assign a different profile to one track. Verify that both assignments survive restart, the other tracks inherit the album profile, and clearing the track override restores the album profile.

## 12. Historical genre EQ presets and genre mapping

- **Requested (Payton):** Provide built-in EQ presets for common genres based on historically public settings. Let users map genre tags to any built-in or saved preset, change or clear mappings, and disable automatic genre EQ.
- **Suggested resolution:** Track override → album override → genre mapping → player EQ default. Match normalized genre names without rewriting tags. For tracks with several genres, let users set mapping priority and apply one profile, never a stack. Show the applied profile and why it was chosen.
- **Starter preset curves:** Based on [VideoLAN's published VLC 3.0.21 presets](https://github.com/videolan/vlc/blob/3.0.21/modules/audio_filter/equalizer_presets.h). Interpolate the legacy bands on a log-frequency axis onto the centers used by Beets Man, hold the lowest endpoint below 60 Hz, halve the gain and round to 0.5 dB. These are adapted starting points, not canonical genre settings. Do not copy the historical preamp boosts. Verify peak headroom with leveling and crossfades active before shipping.

| Preset (dB) | 31.25 Hz | 62.5 Hz | 125 Hz | 250 Hz | 500 Hz | 1 kHz | 2 kHz | 4 kHz | 8 kHz | 16 kHz |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Flat | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 |
| Classical | 0 | 0 | 0 | 0 | 0 | 0 | 0 | -1.5 | -3.5 | -5 |
| Dance | 5 | 5 | 4 | 2 | 0.5 | 0 | -2 | -3 | -3.5 | 0 |
| Pop | -1 | -0.5 | 1.5 | 3 | 4 | 3 | 1 | -0.5 | -1 | -1 |
| Reggae | 0 | 0 | 0 | 0 | -2 | 0 | 2 | 3 | 2 | 0 |
| Rock | 4 | 4 | 3 | -1 | -3.5 | -1.5 | 0.5 | 3 | 5 | 5.5 |
| Ska | -1 | -1 | -2 | -2 | -0.5 | 2 | 2.5 | 3.5 | 4.5 | 5 |
| Soft Rock | 2 | 2 | 2 | 1.5 | 0.5 | -2 | -2.5 | -2.5 | -1 | 4.5 |
| Techno | 4 | 4 | 3 | 1 | -2 | -2.5 | -1 | 1.5 | 4.5 | 4.5 |

- **Acceptance check:** Test a mapped genre, a track with multiple mapped genres, both explicit overrides, a missing genre, and mapping persistence after restart. Confirm that disabling genre EQ leaves explicit track and album profiles working.

## 13. Enable or bypass system audio post-processing

- **Requested (Payton):** Let users choose whether Beets Man playback uses system audio post-processing or bypasses it.
- **Suggested behavior:** Keep this separate from Beets Man's own EQ, leveling, and crossfade. Scope the setting to this app's playback stream; do not modify system-wide settings. Report bypass as active only if the device and playback backend support a verified bypass path. Otherwise show why it is unavailable. Do not imply that bypass disables hardware DSP or makes the stream bit-perfect.
- **Validation:** Verify both paths on supported Windows and Linux output devices, and the unavailable case. Candidates to evaluate: [Windows audio processing modes](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/audio-signal-processing-modes) and [PipeWire filter routing](https://docs.pipewire.org/page_module_filter_chain.html).

## 14. Multiple files and preferred versions for the same track

- **Requested (Payton):** Track multiple files for the same song and let the user pick a preferred version. Support both alternate files of the same recording and distinct recordings of the same song, such as studio and live.
- **Suggested behavior:** Keep each file's native beets record and metadata. Store only user-confirmed relationships and playback preferences in LiteDB where beets does not model them. Do not merge based only on song title or delete any alternate. Show recording type and format for each choice. Use the album-aware playback rule in #20 before considering the preferred version. Keep an explicit play-this-version action available.
- **Acceptance check:** Retain two encodings of a studio recording and a separate live recording. Verify preferred playback after restart, and that an unavailable preferred file falls back visibly without changing the preference or removing entries.

## 15. Live Performance tags, Concert Mode, and Studio Mode

- **Requested (Payton):** Allow tagging a recording as Live Performance. In Concert Mode, play a known live version of each song in a playlist when available. In Studio Mode, play a known studio version when a live track is selected.
- **Suggested behavior:** Resolve versions at playback, not by rewriting playlist entries. Keep the playlist order and repeated occurrences. Prefer the user's chosen version when it matches the mode and is playable. If no verified counterpart exists, play the original if available and make the fallback visible. Do not assume an unclassified recording is studio. Show the exact version being played.
- **Acceptance check:** Test both modes with linked studio/live recordings, multiple live versions, already-matching selections, missing counterparts, and repeated playlist entries. Verify that turning the mode off restores normal version selection without changing the playlist.

## 16. YouTube music-video visualization plugin

- **Requested (Payton):** Offer a Now Playing visualization plugin that plays a matching YouTube music video for the current track.
- **Suggested behavior:** Make it opt-in. Offer a choice when multiple videos match, and let the user save or clear a preferred video for the exact recording so live and studio versions can have different videos. In video mode, play the video's own audio and pause local audio to avoid double playback. Use YouTube's supported embedded player with its controls and branding intact. Don't download, extract, or import YouTube media; observation #8 covers local files.
- **Fallback:** If offline, no suitable video is found, or embedding or autoplay is blocked, keep the local track available and clearly show the reason. A late result for a skipped track must not start playing.
- **Acceptance check:** Test a saved match, multiple candidates, track changes, no match, a blocked embed, and switching back to local audio. Verify that only one audio source plays and the original playlist is unchanged.
- **Reference:** [YouTube IFrame Player API](https://developers.google.com/youtube/iframe_api_reference) and [YouTube developer policies](https://developers.google.com/youtube/terms/developer-policies).

## 17. Track Details dialog for tags and playback options

- **Requested (Payton):** Provide one Track Details dialog from the library and Now Playing where users can view all supported track tags and manage every track-specific option.
- **Tags:** Show standard and extended tags supported by beets for the selected file, including embedded values and catalog values when they differ. Let users edit and clear writable values, label read-only values and unsupported fields, and keep unedited tags intact. Include Live Performance classification; store it in beets where supported. Use native beets operations to save library metadata.
- **Track options:** Manage the track EQ override, crossfade start offset, loudness analysis and playback gain, linked versions and preferred playback file, and preferred YouTube video when the plugin is enabled. Show inherited defaults and provide a way to clear overrides. Surface which exact recording or file is being edited; selecting a different version must not silently transfer edits to it.
- **Persistence and safety:** Keep beets-owned metadata separate from Beets Man-only settings in LiteDB. Clearly distinguish media and catalog changes from playback-only changes. Preserve drafts on a failed save, show any partial save explicitly, and do not overwrite a newer edit or silently retag sibling versions.
- **Acceptance check:** Open Track Details from the library and Now Playing; edit a tag, clear a track override, and change the preferred file. Verify the intended beets tag and app options independently after reopening. Confirm cancel leaves both stores unchanged and read-only fields or unavailable extension settings are clearly identified.

## 18. Configurable metadata sources

- **Requested (Payton):** Add a Settings control for selecting the metadata source used by Beets Man. Apply the choice to CD ripping, guided import, and lookup in Track Details where the selected provider supports the operation.
- **Suggested behavior:** Default to MusicBrainz. Offer other configured beets metadata-provider plugins when available, and an embedded-tags-only option that makes no external lookup. Show which providers support Disc ID lookup, album matching, or track lookup. Do not silently switch providers when one lacks a capability or is unavailable; let the user choose another source or enter tags manually.
- **Storage and review:** Honor the active beets library's native provider configuration; keep only Beets Man-specific workflow preferences in LiteDB. Show the provider on each proposed match and let users approve or correct it before writing tags.
- **Acceptance check:** Change the default source and verify which provider is queried in each supported workflow. Check persistence after restart, no network lookup in embedded-tags-only mode, and a clear choice when the selected provider cannot identify a CD.

## 19. Karaoke Mode

- **Requested (Payton):** In Karaoke Mode, play a linked karaoke recording of the selected song. Let users identify a recording as Karaoke and link it to the song in Track Details, reusing the version relationships in #14.
- **Suggested behavior:** Resolve Karaoke alongside Concert and Studio Mode at playback time, without changing the playlist. If several karaoke versions are playable, use the user's preferred karaoke version when set. If no karaoke version is available, clearly say so before falling back to the original. Do not treat every instrumental as a karaoke match or remove vocals from the original.
- **Acceptance check:** Select a standard track with a linked karaoke version and verify the karaoke file plays. Check that an already-selected karaoke version is not needlessly replaced, that missing versions are disclosed, and that disabling Karaoke Mode restores normal version selection.

## 20. Album-aware version selection and play queue modes

- **Requested (Payton):** A song can appear on multiple albums, each with a different audio file. If the song exists on the current album, play that album's file instead of the globally preferred version. Keep the native beets records and album associations distinct; use the confirmed song relationships in #14, not a title-only match.
- **Requested queue modes (Payton):** Album, Playlist, and Queue.
- **Track checkboxes (Payton):** Show a checkbox on every track row in the play queue in Album, Playlist, and Queue modes, including audio CDs. During queue playback, skip unchecked entries and play checked entries in the existing order. Unchecking an entry does not remove it; checking it again makes it eligible for playback. Each occurrence has its own checkbox, even if the same song appears more than once.
- **Checkbox state by mode (Payton):** Album mode remembers which tracks are checked and unchecked independently for each album and restores those choices when the album is loaded again, including after restart. Playlist mode always loads with all tracks checked. Changes while playing a playlist affect only that load and do not change the saved playlist.
- **Audio CD playback (Payton):** Playing directly from an audio CD always uses Album mode, regardless of the previously active queue mode. The disc is the active album and playback uses its tracks, not matching files from the library. This does not require ripping or importing the disc; files already ripped into the library follow the normal queue mode rules.
- **Suggested mode behavior:** Album uses the selected album in disc and track order. Playlist uses the selected playlist in its saved order, preserving repeats and each entry's album context when present. Queue uses the manually assembled list in its current order, preserving repeats and any album context carried by its entries. Show which mode and source are active; switching modes must not rewrite a saved playlist or album.
- **Suggested fallback:** If there is no album context or the song is absent from that album, use the existing preferred-version rule from #14. If the song exists on the current album but its file is unavailable, disclose that before trying an alternative. The queue modes select what plays next; Concert, Studio, and Karaoke are separate recording-selection options (#15 and #19).
- **Acceptance check:** Put the same song on two albums with different files and set a global preference for the first. Verify that playback in the second album's context uses its own file. Verify behavior without album context, with a missing album file, and when changing among all three queue modes. Confirm repeated entries and ordering are preserved and no saved list or album is changed. Verify that starting audio CD playback from Playlist or Queue switches to Album mode and plays the disc rather than a matching library file. In each mode, uncheck a track between two checked tracks and verify playback skips it without removing or reordering entries. Recheck it and verify it is eligible again. Verify that unchecking one occurrence does not affect another and that playback stops when no checked entries remain. Change selections on two albums, switch away, and verify each restores its own choices after restart. Uncheck a playlist entry, reload the playlist, and verify that all entries are checked and the saved playlist is unchanged.

## 21. Show or hide the queue in full-screen playback

- **Requested (Payton):** Full-screen Now Playing and the full-screen visualizer must each allow the user to show or hide the play queue without exiting full screen.
- **Suggested behavior:** Use the same live queue in both views, including the active mode and per-track checkboxes from #20. Keep the Show Queue control accessible when the queue is hidden. Toggling visibility changes only the layout, not playback, queue order, or checked tracks.
- **Acceptance check:** In each full-screen view, show, hide, and reopen the queue while a track is playing. Verify the view stays full-screen, playback continues, and the queue still shows the same order and checkbox states.

## 22. Radio Garden inspiration for music discovery

- **Design reference:** [Radio Garden](https://radio.garden/) makes exploration feel natural: pick something, hear it right away, and keep your place as you move on.
- **Beets Man direction:** Apply that interaction to discovery in the existing music library. Let listeners preview a track without leaving the browse view, then move on without losing their place.
- **Scope:** Borrow the interaction, not the map or live radio streaming.
