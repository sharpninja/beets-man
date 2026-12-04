# Beets Man v1 implementation plan

This plan covers the frozen Phase 0 checkpoint and the [follow-on implementation](#follow-on-implementation). The checkpoint at `b57bb02` cleared both independent review gates at 99% accuracy and 98% completeness. Its [approved WinUI storyboards and evidence](ui-review-evidence.md) describe that candidate. The approved follow-on plan uses the QBrain `observations` layer and shares the existing build, review, and deployment process.

- [QBrain requirements payload and proposed mappings](requirements-candidate.json)
- [Structurizr workspace and architecture decisions](../architecture/README.md)
- [Rendered use-case diagrams and PlantUML sources](../use-cases/README.md)
- [Wireframe and storyboard traceability manifest](../ui-asset-manifest.json)
- [Asset Review catalog](../design/_manifest.md)
- [Test specifications](../testing/ui/index.md) and [asset traceability inventory](../testing/ui/coverage.md)
- [Local appsettings template contract](appsettings.template.json)
- [Interface and recovery decisions](contracts.md)
- [QBrain and design verification receipts](readback.md)
- [Follow-on use cases](../use-cases/README.md#follow-on-use-cases) and [target architecture and contracts](../architecture/follow-on-design.md)
- [Canonical BDPv4 plan](../plans/PLAN-BEETSMAN-001.yaml), [follow-on storyboard catalog](../design/follow-on/_manifest.md), and [use-case-to-frame traceability](../design/follow-on/traceability.md)

## Phase 0 checkpoint

## Baseline and acceptance

The QBrain baseline uses effective layer `layer-1`. See the [requirement source payload](requirements-candidate.json) for current records and the [readback](readback.md) for historical counts and verification. TEST records ending in 001 identify isolated xUnit v3 cases. Those ending in 002 are Windows/Linux integration obligations. macOS is a target with authored-only tests and no release or HV gate.

Asset Review presents linear and branching storyboards using full-size wireframes. Each frame shows the UI state after the preceding action, and branching storyboards show the available choices and returns. Open the review catalog from the repository root.

```powershell
asset-review --asset-root docs/design --feedback-file .asset-review/winui-feedback.jsonl
```

The [storyboard index](../testing/ui/coverage.md#storyboards) lists the action and visible result for each step. The [use-case index](../use-cases/README.md) connects all ten use cases to their wireframes and storyboard paths.

Library keeps collection navigation, the Details grid, and the Queue, Playlist, or Sync list in one window. Library, Tracks, Search, and saved playlists show the same default song columns in order: #, Title, Length, Rating, Contributing artist, Album, and Genre. Artists and Albums use album rows. Users can drag tracks or use **Add selected**, reorder a playlist, and save it beside the catalog. Dragging a saved playlist to Sync stages its playlist file in the selected player's format and any missing audio together. The preview shows all playlist entries in order and which audio files will transfer. Device preview and PC mirror management remain available from Sync.

Edit the [screen sources](../wireframes/screens/) for screen-specific changes and the [shared SVGs](../wireframes/shared/) for headers, navigation, transport, Library panels, dialog backdrops, and icons. The screen sources reference shared groups with `<use href="../shared/transport.svg#desktop-transport" />`. Group children inherit the screen’s font. Put any transforms or appearance unique to a component on its children.

Run `pwsh -NoProfile -NonInteractive -File docs/design/Publish-StoryboardWireframes.ps1` to publish authored states from [wireframes/frames](../wireframes/frames/). The publisher resolves their shared SVG components into self-contained frames. Existing review snapshots that have no authored frame stay at their current paths in `docs/design/frames`. Keep routing changes in the [Asset Review manifest](../design/_manifest.md) and the [UI traceability inventory](../ui-asset-manifest.json).

After changing the shared Library grid, run `pwsh -NoProfile -NonInteractive -File docs/design/Update-LibraryGrids.ps1`. It applies the grid to exported Track, Search, and Playlist states while carrying over each state's rows, selection, and cache status.

Phase 0 closed against the frozen candidate after independent review verified the versioned architecture, applicable coverage and accepted design. The operator authorized moving to the next task once both scores reached 98%. The complete verdict is recorded in QBrain. [Independent verdict](https://github.com/sharpninja/beets-man/blob/codex/beets-plan-hv/docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.md)

Accept a criterion at the CQRS boundary when production handler evidence establishes its full behavior. A screen, dialog, or other visible behavior that the criterion explicitly requires still needs evidence from that surface. The separate desktop screen tasks continue to verify the approved Asset Review states.

## Implementation gate sequence

Start with [C4 and CQRS interfaces](../architecture/cqrs.md). Define [ViewModels](../architecture/presentation.md) and [UI commands](../architecture/ui-commands.md) against those contracts next. Implement screens last, using the approved Asset Review states for screen acceptance. The [code structure](../architecture/code-structure.md) assigns the corresponding project and state boundaries.

### Application capability order

1. Bootstrap configuration, rolling logs, typed Unit of Work dispatch, playback strategies, and the read-only catalog.
2. Playback presentation state, settings inheritance, command registry, shortcuts, and process-isolated extensions.
3. Authenticated beets operations and guided import with durable job recovery.
4. Record snapshots and changes, registration, offline replay, settings propagation, and durable notification fan-out.
5. PC mirroring, Android layouts and automatic Sync navigation, Windows/Linux binary validation, and Android output and transfer verification.

Tasks 1 through 3 cleared independent review `pre-ui-hv-20261126T084609` with 99% accuracy and 99% completeness each. Tasks 4 and 5 cleared review `pre-ui-hv-20261126T104724` with the same scores, and the regression check cleared Tasks 1 through 3. The pre-UI implementation checkpoint is complete. The [review readback](readback.md#independent-review-remediation) records the receipts and findings.

For each slice, implement the named FR-only tests first. Use independent fakes and prove deliberate negative controls fail the expected assertions inside the green mock harness. Bind the same assertions to production. Use Nuke TestGroups after relevant edits and the full applicable gates at phase exit. Retain reports and paired review JSONL with the complete review in QBrain. A per-task and overall AGREE with at least 98% on both scores is required before marking work complete.

### Desktop screen tasks

The [desktop UI evidence index](ui-review-evidence.md) links the storyboard families to the tasks, passing test reports, captured states, and open review decisions.

Use the approved storyboard states together with the [test inventory](../testing/ui/coverage.md). Exercise real Avalonia controls by automation ID with SharpNinja.Avalonia.RemoteControl and remote input disabled. Verify that each action changes the visible state of the actual view and sends the documented request through its existing Toolkit command. Run each scenario against a green mock harness with negative controls before binding it to production. The evidence records the scope of the operator-approved historical test-order exceptions.

1. First run, configuration repair, startup handoff, and diagnostics. Verify explicit defaults and path approval, recovery, restart behavior, redacted diagnostics, and the system wait pointer on the affected UI scope. Use STB01 and STB11 and trace to `FR-CONFIG-001`, `FR-DISPATCH-001` and `FR-STARTUP-001`.
2. Normal Library, playlists, and the shared player. Verify the Details grid, category navigation and search, cached availability, multi-selection, in-place playlist creation, drag and reorder, the queue, and the shared seek slider. Use STB02–STB04, STB12 and STB13 and trace to `FR-LIBRARY-001`, `FR-LIBRARY-003`, `FR-PLAYER-001` and `FR-DISPATCH-001`.
3. Local batch review and the Sync list. Verify review, commit, revert, saved-playlist drops, existing audio exclusion, layout format, preview, publication, and Android arrival. Use STB10, STB21 and [STB22](../testing/ui/coverage.md#stb22-review-and-resolve-a-local-library-edit-batch) and trace to `FR-LIBRARY-002`, `FR-FILESYNC-001` and `FR-RECORDS-001`. Verify preservation of the active playlist draft while Sync opens.
4. Player presentations, external engines, and extensions. Verify the approved mode changes and shared playback, mixer and equalizer, capability changes, CLI switch confirmation, and extension trust, contribution and recovery. Use STB04–STB06 and the related recovery storyboards and trace to `FR-PLAYER-001`, `FR-CLI-001`, and `FR-PLUGINS-001`.
5. Settings, host library and registered peers. Verify effective preferences, opt-in playback resume and shortcuts, guided imports and recovery, catalog maintenance, and registration and conflict feedback. Use STB07–STB09 and each related settings, host, and replication path in the inventory. Trace to `FR-SETTINGS-001`, `FR-PLAYER-001`, `FR-BEETS-001` and `FR-RECORDS-001`.

At the screen phase exit, use the normal application entry point on Linux and on Windows with Linux-built artifacts. Include the applicable Nuke unit and integration TRXs, automation results, visible-state captures, and the approved source frames in the independent review. Supply the tested revision and commands so the reviewer can judge the results from retained evidence. Record each task verdict and the overall verdict in QBrain before checking off the screen phase.

### Windows validation from Linux-built binaries

Run `./build.ps1 CompileWindows --windows-artifacts <output>` on Linux. For the initial Windows stage, bundle the `bin/<project>/debug_win-x64` contents of `BeetsMan.Build`, `BeetsMan.Host`, and the four test projects under their project names. For a scoped run, start from the current files in the selected projects' output directories so newly added test dependencies enter the manifest. Compare with the staged hashes and transfer only new or changed contents. Verify the transfer and Windows copies by checksum, retaining previous versions. The bundled programs use the installed Windows .NET 10 runtime.

From the Windows Nuke workspace root, execute the bundled `BeetsMan.Build.dll` with `dotnet`, the normal `Test` or `MigrationIntegrationTests` target, and `--test-binaries <bundle>`. Nuke runs the copied test assemblies directly. Keep the Windows `BEETSMAN_TEST_BEETS` and `BEETSMAN_TEST_FFMPEG` fixtures configured, use an isolated `BEETSDIR`, and run the native hotkey test in an interactive Windows session.

## Follow-on implementation

Start Tasks 1 and 2 after plan approval. Task 2 is P0 and has an external adapter prerequisite. Tasks 4 and 5 can proceed against independent fixtures while the native adapter is pending. Task 6 can proceed after Tasks 1 and 5 for its UI and extension work. Workspace cutover and the integrated release require the applicable earlier tasks. Use the [follow-on requirement inventory](follow-on-requirements.json) for exact FR, TR, TEST, and acceptance criterion IDs. Test names below are planned until their receipts are recorded.

Select the QBrain `observations` layer for follow-on requirements. The superseded Phase 0 requirement records end at `layer-1`. `FR-LIBRARY-001` continues to require browsing and offline playback behavior. The native catalog and shared grid replace the LiteDB read-projection and cache implementation checks in the follow-on layer. [Inherited regression scope](../plans/PLAN-BEETSMAN-001.migration.md#inherited-regression-scope)

| Phase 0 requirement | Follow-on requirement | Product change |
| --- | --- | --- |
| `FR-LIBRARY-003` | `FR-MUSICGRID-001` | Continuous virtualized rows and whole-result selection in the shared music grid. |
| `FR-STARTUP-001` | `FR-NATIVELIBRARY-001` | Native beets profile setup and reviewed migration of app-owned references. |
| `FR-PEERSYNC-001` | `FR-LIBRARYREPLICA-001` | Complete writable native catalog, metadata, and audio on each enrolled desktop. |

### 1. Shared music grid and desktop stabilization

**Observations 1–5.** `FR-MUSICGRID-001`, `FR-DESKTOPNAV-001`, `FR-UNATTENDED-001`.

Replace the Library, Search, saved and editable playlist, and Queue grid presentations with one reusable Avalonia music-grid control. Use it for full, compact, and future full-screen Queue surfaces and for the album and CD rows added by Task 6. The control owns columns, rendering, continuous scroll, virtual row realization, sorting, manual resize, divider double-click fit, wrapping, minimum widths based on font and whitespace, grouping, selection, focus, row activation, editable stars, and drag and reorder gestures. Give it a row source, column definitions, capabilities, and typed commands. Keep catalog, rating, playlist, and playback operations in their existing application boundaries. The playlist and Sync destinations consume the same typed drag selection. Administrative tables retain their existing presentation.

Replace the grid's page commands, cursor arguments, page buttons, and page replacement with one result identity and stable virtual row ranges. A filter or sort change creates a new result. Scroll and selection follow stable catalog and occurrence keys within the active result. Determine sort and groups over the whole filtered result. A clicked or dragged group header selects all members in the group's display order, even outside realized rows. Route Library Artist, Album, Genre, and Year through the left navigation and remove the Library Group by picker. Queue keeps independent grouping and the playback and saved playlist orders. Preserve editable ratings, batch review, exact-occurrence activation, and drag-to-playlist behavior across the control refactor. Update the active storyboard and coverage to show scrolling and full-group selection in place of pagination.

Make shortcut assignment discoverable from each row. Focus capture on entry and suspend contextual dispatch while capturing, including modified keys. Cancel or denial preserves the last accepted binding, and normal shortcuts resume when capture closes. Place shortcut, metadata-provider, and playback preferences in the existing dedicated, scrollable Settings page with the approved WinUI-style settings cards. Use one cancellable navigation path and apply only results that still match the active navigation request. Route recoverable failures through the existing typed feedback and `ILogger` paths. Default Nuke unit and integration runs exclude `NetworkIntegration` unless `BEETSMAN_TEST_NETWORK=1`. The separately prepared LAN lane supplies any required firewall access before tests run. [Microsoft app settings guidance](https://learn.microsoft.com/en-us/windows/apps/design/app-settings/guidelines-for-app-settings)

**Acceptance.** `MusicGridContinuousScroll`, `MusicGridSharedBehaviors`, `MusicGridSelectsAndDragsCompleteGroup`, `ShortcutCaptureOwnsInput`, `RapidNavigationKeepsLatestResult`, and `UnattendedWindowsTestSelection`. Use a filtered catalog larger than the old page limit and repeated playlist and queue entries. Scroll to the last row, select and drag a group spanning virtual rows, retry stale ratings, and exercise rapid navigation, layout changes, and late failures. Exercise the same control suite through Library, playlist, and Queue hosts on both platforms. Verify the default Windows run stays prompt-free and the opted-in run still discovers peers.

### 2. Open native beets libraries and reconcile complete desktop replicas

**Observation 7, P0.** `FR-NATIVELIBRARY-001` and `FR-LIBRARYREPLICA-001`. This task gates native cutover, Task 3, and the integrated release.

Discover or select the existing native configuration, database, and music root. Use native beets-backed reads and native commands for user edits. Opening is read-only and shows preexisting albums and singletons with their native identities. Honor the effective includes, path rules, import defaults, and provider settings. Preview any supported override before the write. Require native library selection at startup for legacy folder-index profiles. Keep their original data and let users review uniquely matched playlist, queue, rating, and history references before migrating app state. Preserve unmatched references for later resolution. Keep branded startup, repair, contrast, and wait-pointer behavior.

Give each enrolled desktop its own complete writable native beets catalog, metadata, and audio under its chosen local root. Support registered-host enrollment and direct discovery on the same local link. Keep discovery separate from authorization. Bind reciprocal approval to the exact library, identities, and full replica terms. Require fresh approval when migrating an older agreement with narrower permissions. Populate native metadata while audio is pending, and expose playable audio only after verified bytes are present. Activate the verified native catalog and starting checkpoint together from the user's perspective. The desktop can edit its native library offline after enrollment and reopen it locally after restart. A separate, disposable read-only host snapshot supports setup or recovery. LiteDB stores app state, identity mappings, drafts, batch and operation journals, conflicts, and checkpoints.

Keep accepted catalog edits in native beets and ordered playlist, favorite, and listening-history edits in their app-owned repositories. Reconcile both over the existing host and direct transports. Carry stable shared entity IDs, origin, operation ID, base revision, and approval identity. Use a durable apply journal to recover between the native write and checkpoint update. Acknowledge each operation after durable readback from the owning store and checkpointing. Merge compatible changes and retain competing values for explicit review. Observe external native edits, protect stale writes, resume verified audio transfers, and keep physical removals separately reviewed. Preserve unrelated libraries, received files, and unsynchronized local edits when a peer is revoked.

Use an approved, available adapter to the documented beets Library API to create native items before audio arrives and apply replica operations. Require a capability and compatibility proof on Windows and Linux at the start of this task. Record a failed or unavailable adapter as the blocked cutover dependency. Direct SQLite writes and new Python tooling are outside the approved adapter boundary. [Native replica architecture and adapter contract](../architecture/follow-on-design.md#native-library-and-complete-replicas) · [beets Library Database API](https://beets.readthedocs.io/en/stable/dev/library.html)

**Acceptance.** `NativeLibraryOpensWithoutWrites`, `EffectiveBeetsConfigurationControlsWrites`, `LegacyProfileRequiresNativeSelection`, `MetadataOnlyItemExistsInNativeBeets`, `CompleteReplicaWorksOfflineAndReconciles`, and `ReplicaRestartsWithoutDuplicateEffects`. Start from independently populated native libraries, prove native rows and file bytes on both machines, then edit both replicas offline and reconcile after restart. Interrupt baseline, audio transfer, native commit and acknowledgment at distinct points. Verify no duplicate item or effect, no private library changes, explicit conflict resolution, and revocation. Compare app writes and external beets edits through native beets reads.

### 3. Complete native library management

**Observation 7, P1 and P2.** `FR-NATIVELIBRARY-001`. Depends on Task 2 for native commands and Task 1 for shared grid selection.

Expose native item and album queries with keywords, field filters, ranges, exclusions, combinations, and sort order. Select whole albums or filtered results in the shared grid. Before bulk writes, show exact targets, proposed metadata, affected paths, and collisions. Support copy, move, in-place import, duplicate decisions, skipped and failed items, and existing-library retagging without reuploading audio. Exercise singleton, multi-album, and supported archive intake. Preserve match, keep-tags, and skip options. Support album and bulk editing of native fields. Separate reading file tags into beets from writing catalog tags back to files. Distinguish file moves and copies from catalog repointing, and catalog removal from explicit audio deletion. Expose native statistics, field discovery, and actionable diagnostics.

**Acceptance.** `NativeQueriesMatchBeets`, `BulkReviewPinsExactTargets`, `NativeImportModesAndRetagging`, `NativeUpdateAndWriteRemainSeparate`, and `NativeOrganizationAndRemovalPreview`. Compare filtered and ordered results to beets. Change a reviewed record externally before Apply and verify stale rejection. Verify import, update, write, organization, and deletion by comparing native records and file bytes before and after each action.

### 4. Deliver CD intake, local conversion, and Windows setup

**Observations 6, 8, and 18.** `FR-MEDIAWORKFLOW-001`. Build against independent ports while Task 2 is pending. This task owns the metadata selection implementation for CD identification, guided import in Task 3, and Track Details in Task 5. Native import acceptance and the real three-consumer provider check run during integrated validation. Direct CD playback uses the queue behavior in Task 6.

Support physical audio CDs on Windows and Linux. Read the disc layout and track audio, look up metadata, and tag outputs before the import handoff. Populate track number, title, track artist, album title, and album artist. Preserve compilation artists and present ambiguous, partial, and unmatched results for correction. Use a common metadata-source preference for supported ripping, guided import, and Track Details lookups. Default to MusicBrainz. Expose configured providers and their disc, album, and track capabilities, and make embedded-tags-only operation network-free. Show the provider and let the user choose or correct the match before writing tags.

Discover usable encoders, containers, and quality settings from the selected FFmpeg executable. Validate the selected combination before CD ripping or conversion. For video extraction select the source audio track, offer stream copy when compatible, and default **Import to library** on. Finish and verify tags before handing successful output to the regular beets import flow. With import off, retain the output file only. Preserve source files and expose actionable errors for unavailable encoders, absent audio, and interrupted operations.

Publish a WiX-built Windows MSI through Nuke. Prefer a usable installed FFmpeg. Provide a vetted bundled payload for offline setup and a verified download setup path. Pin the supplied payload and checksum, detect encoder capability after installation, and retain existing usable FFmpeg installations and user settings through upgrade and uninstall. Keep Linux packaging self-contained ReadyToRun for the app with runtime capability discovery for FFmpeg.

**Acceptance.** `RipDiscWithReviewedCompilationTags`, `MediaCapabilitiesRejectInvalidSettings`, `TranscodeAndExtractPreservingSourceAndTags`, `MetadataProviderIsExplicit`, and `WixReusesOrProvisionsFfmpeg`. Use real CDs on both platforms and a tagged multi-audio video. Verify decoded output, native beets tags, source byte equality, both extraction import choices, unsupported provider behavior, and installer repair, offline and downloaded acquisition, and post-install detection. Qualify the combined packages from all six approved implementation outputs, then deploy those same package hashes. [Package and provider qualification](../plans/PLAN-BEETSMAN-001.migration.md#integrated-provider-and-package-qualification)

### 5. Deliver track details, playback profiles, and recording versions

**Observations 9–15, 17, and 19.** `FR-PLAYBACKPROFILE-001` and `FR-TRACKVERSION-001`. Implement audio and identity logic against mocks while Tasks 1 and 2 are pending. Production persistence and Track Details acceptance depend on Tasks 1–3.

Use one Track Details dialog from Library and Now Playing. Show all supported standard and extended tags with embedded and catalog values, editability, inherited playback options, and the exact recording or file being edited. Commit native tags and app state through their separate owners. Keep failed drafts, report each outcome after a partial save, and reject stale edits. Include gain analysis, crossfade, EQ, version links, Live Performance and Karaoke classification, and the preferred video when the extension is enabled.

Measure integrated loudness and store per-track playback gain in dB under the native library identity. Stage leveling as opt-in to a user-selected global target. Apply only during playback, limit gain for headroom, and show when the target cannot be safely reached. Recompute effective offsets when the target changes. Treat the crossfade override as time backward from the end of the outgoing track, valid from zero through track duration. Apply it only with automatic crossfade and a playable successor. Clearing restores the default.

Store named EQ profiles and assignments in LiteDB. Resolve one profile in track, album, mapped genre, then player-default order. Normalize genre keys, let the user prioritize multiple matches, and use the V1 preset curves with a neutral default preamp. Keep system output processing separate from app EQ and leveling. Use an app-stream capability query and show bypass as active only when the backend verifies it for the current endpoint. [V1 genre EQ curves](../architecture/follow-on-design.md#v1-genre-eq-curves)

Retain distinct native files and confirmed links between alternate encodings and different recordings of the same song. Play this version takes priority. Automatic resolution prefers the current album's eligible file, then the user's eligible preference, then a deterministic available version. Concert, Studio, and Karaoke modes require verified classifications. Show the chosen file and any fallback. Keep queue entry identity and order constant, and preserve saved preferences when their file is unavailable.

**Acceptance.** `TrackDetailsPreservesScopeAndDraft`, `PlaybackProfilesPersistAndAvoidClipping`, `CrossfadeOffsetStartsAtExpectedPosition`, `GenreEqPrecedenceUsesOneProfile`, `OutputProcessingReportsVerifiedCapability`, and `VersionResolutionPreservesAlbumAndOccurrence`. Measure gain and peak headroom with leveling, EQ, and fades active. Compare original and generated file bytes. Cover combined genre matches, changed devices, exact-version selection, repeated occurrences, no counterpart, and restart.

### 6. Complete queue modes and Now Playing

**Observations 16, 20, and 21.** `FR-PLAYQUEUE-001` and `FR-MUSICVIDEO-001`. Depends on Task 1 for the shared grid and Task 5 for recording identity. CD playback acceptance uses Task 4's physical source.

Album mode uses disc and track order and persists checked occurrences by album or disc identity. A physical CD always selects Album mode and plays the disc. Playlist mode uses saved order, repeats, and album context and loads every occurrence checked. Its checks belong to the current load. Queue mode uses the manual order and retains its own checks with the queue. All modes skip unchecked occurrences without removing them and stop when no checked entries remain. Rechecking makes that occurrence eligible again. Show mode and source in the shared control. Full-screen Now Playing and the full-screen visualizer can hide and reopen the same live queue while preserving mode, order, checks, and playback.

Make YouTube visualization an opt-in extension using the supported embedded player. Allow the user to choose among matches and save a preferred video per recording. Use the video's own audio and pause local audio while the embed is active. Keep the controls and branding. Report offline, blocked embed, and missing matches, and restore local playback when the video ends or closes. A result for an old playback occurrence cannot take over a newer track. Preserve media and playlist data. [YouTube IFrame Player API](https://developers.google.com/youtube/iframe_api_reference)

**Acceptance.** `QueueModesPreserveOccurrenceAndChecks`, `DiscPlaybackSelectsAlbumMode`, `FullScreenQueueTogglePreservesPlayback`, and `YouTubeVisualizationUsesOneAudioSource`. Test album-specific restoration, a playlist reload with all checked, repeated tracks checked independently, an all-unchecked queue, physical CD from Playlist and Queue, both full-screen surfaces, multiple video matches, blocked embeds, rapid skips, and return to local playback.

### Follow-on acceptance and release

Use QBrain's follow-on requirements, use-case links, and acceptance criteria as the contract for these tasks. Update the affected Asset Review storyboards and verify their graph diagnostics before the screen implementation gate. Run focused Nuke `TestGroups` for each changed slice and the full applicable suite at its HV exit. Use action-only `SharpNinja.Avalonia.RemoteControl`, an explicitly verified free X display when headless X11 is needed on Wayland, and Linux-built Windows binaries executed natively on Legion2. Supply the relevant TRXs, approved screens, C4 validation, and failure or recovery evidence to the reviewer. Record per-task and overall AGREE with at least 98% accuracy and completeness before accepting a slice. Use Nuke for lab deployments. Phase 0 and the follow-on retain separate candidates, receipts, and decisions.
