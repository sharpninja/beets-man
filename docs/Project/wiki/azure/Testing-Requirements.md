# Testing Requirements (QBrain.AI)

## TEST-BEETS

### TEST-BEETS-001

xUnit v3, FR only. Inject a journal and fake beets results for upload A, a stale revision, a move preview, catalog removal and a write failure after one result. Compare intended changes and published revisions.
BEETSAcceptanceTests.Open_MatchesContract (FR-BEETS-001#ac-open): An authorized desktop can open or initialize the beets library and manage supported paths, naming, import behavior and installed plugins.
BEETSAcceptanceTests.Import_MatchesContract (FR-BEETS-001#ac-import): Uploading makes staged copies. Guided import offers match, keep tags, or skip; failures show recoverable job state.
BEETSAcceptanceTests.Edit_MatchesContract (FR-BEETS-001#ac-edit): Tag edits reject stale revisions. Organize previews affected paths; catalog removal and audio deletion are separate choices, and deletion requires confirmation.
BEETSAcceptanceTests.Recover_MatchesContract (FR-BEETS-001#ac-recover): Partial beets changes are reconciled before publishing revisions or retrying; offline metadata mutations are unavailable.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.


### TEST-BEETS-002

Use real beets and a disposable library, inspect staged bytes, tags, filenames, catalog revisions and partial job recovery.



## TEST-CLI

### TEST-CLI-001

xUnit v3, FR only. Supply synthetic one-shot and session replies for Play, an unsupported EQ action, an exit failure and a timeout. Compare the structured state and exact argument tokens.
CLIAcceptanceTests.Profiles_MatchesContract (FR-CLI-001#ac-profiles): Profiles validate declared actions, arguments, capabilities and status mappings for one-shot commands and stdin/stdout sessions. Unsupported controls are identified.
CLIAcceptanceTests.Switch_MatchesContract (FR-CLI-001#ac-switch): Switching stops the prior backend, retains queue and track, and awaits explicit Play. Paths are passed as data; timeout, exit, and malformed replies are surfaced.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.


### TEST-CLI-002

Use fixture executables with spaced arguments, timeout, process exit, request/reply and malformed records in both invocation modes.



## TEST-CONFIG

### TEST-CONFIG-001

xUnit v3, FR only. Inject a Windows or Linux profile root, absent JSON, configured overrides, malformed JSON, and a seeded private field. Compare generated/resolved keys and filtered events.
CONFIGAcceptanceTests.Defaults_MatchesContract (FR-CONFIG-001#ac-defaults): First launch creates a populated per-user appsettings.json with Information by default, Microsoft at Warning, bounded rolling logs, a local LiteDB path, and a resolved Music folder.
CONFIGAcceptanceTests.Overrides_MatchesContract (FR-CONFIG-001#ac-overrides): After restart, explicit logging levels, database location, and music root take effect. Upgrades supply missing defaults and retain explicit and unknown keys.
CONFIGAcceptanceTests.Repair_MatchesContract (FR-CONFIG-001#ac-repair): Malformed configuration and database paths inside a share show an actionable repair state. A newly selected missing database requires explicit creation approval; an unavailable music root leaves cached browsing usable.
CONFIGAcceptanceTests.Logs_MatchesContract (FR-CONFIG-001#ac-logs): Diagnostics expose category, event, correlation and plugin identity where relevant. Secrets, raw CLI arguments, and private media metadata are omitted, and high-rate events are bounded.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.


### TEST-CONFIG-002

Run first launch and restart against disposable directories. Inspect actual JSON, real LiteDB, and rolling app and worker log files.



## TEST-DESKTOPNAV

### TEST-DESKTOPNAV-001

FR-DESKTOPNAV-001#ac-discoverable-assignment -> ShortcutCaptureOwnsInput. Settings offers a visible Assign action for the selected shortcut row, brings focus into capture, and supports save and cancel.
FR-DESKTOPNAV-001#ac-capture-owns-keys -> ShortcutCaptureOwnsInput. Ordinary and modified application shortcuts are suspended during capture and resume afterward. Cancel, conflict, or OS denial preserves accepted mappings.
FR-DESKTOPNAV-001#ac-latest-navigation -> RapidNavigationKeepsLatestResult. Rapid navigation, late reads, and recoverable query failures keep the process running and preserve the latest requested view. Failures appear in the scoped feedback and ILogger.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-DISPATCH

### TEST-DISPATCH-001

xUnit v3, FR only. Use recording handlers and a queued fake dispatcher. Deliver query revision 2 before revision 1 and hold a fake import open while navigating.
DISPATCHAcceptanceTests.Routing_MatchesContract (FR-DISPATCH-001#ac-routing): Each app action submits exactly one typed Unit of Work to its handler; real validation failures and cancellation produce a typed result.
DISPATCHAcceptanceTests.Update_MatchesContract (FR-DISPATCH-001#ac-update): A result does not change bound UI state until a dispatcher callback applies it; a stale result cannot replace a newer view.
DISPATCHAcceptanceTests.Responsive_MatchesContract (FR-DISPATCH-001#ac-responsive): A long import does not block commands for UI navigation. Commands writing the same state do not expose partially applied changes.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.
Planned presentation verification (FR-DISPATCH-001#ac-wait-pointer): Hold startup with a controlled task, check the interaction-blocked state while waiting, and clear it on success, failure, or cancellation. A concurrent import or transfer leaves the logical cursor state clear. Reject inverted blocking and a stale completion that affects a new scope.


### TEST-DISPATCH-002

Exercise an actual Avalonia window, dispatcher, focus, modal draft and bound collection changes with background callbacks.
Planned pointer verification (FR-DISPATCH-001#ac-wait-pointer): Bind the owning Avalonia control to the system wait cursor while its action logically blocks interaction. Verify default cursor restoration and usable controls during independent background work on Windows and Linux.



## TEST-FILESYNC

### TEST-FILESYNC-001

xUnit v3, FR only. Inject Android and desktop IDs, overlapping template paths, one interrupted export and a modal draft. Compare export ownership, preview, allowed removals and the final selected peer.
FILESYNCAcceptanceTests.Mirror_MatchesContract (FR-FILESYNC-001#ac-mirror): PC peers mirror the full music library, show connection and share status, and expose pause, resume and rescan. A pending file remains unavailable to play.
FILESYNCAcceptanceTests.Layouts_MatchesContract (FR-FILESYNC-001#ac-layouts): Each Android device can choose a validated YAML layout with independent export and share ID. New devices default to musicolet.yaml with album-based paths and relative UTF-8 M3U8 playlists.
FILESYNCAcceptanceTests.Safety_MatchesContract (FR-FILESYNC-001#ac-safety): Preview identifies file adds, moves and removals and profile-driven removals need confirmation. Interrupted exports preserve the source and other shares.
FILESYNCAcceptanceTests.Arrival_MatchesContract (FR-FILESYNC-001#ac-arrival): A registered Android connection immediately selects Normal UI on Sync and the peer through CQRS. Playback and modal draft/focus survive. Duplicate, desktop and historical events do not trigger navigation.
FILESYNCAcceptanceTests.PlaylistDrop_MatchesContract (FR-FILESYNC-001#ac-playlist-drop): Exercise mixed and fully present device inventory, repeated or overlapping drops, and two selected app profiles with different playlist formats. Assert ordered references to every track in the formatted playlist, exactly the distinct missing audio destinations staged, and no additional audio when everything is already present.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.


### TEST-FILESYNC-002

Use two PC replicas and an Android device or the approved Google Play-enabled Android emulator with Syncthing-Fork. Verify authenticated arrival from all four desktop modes, share isolation, restart recovery and deletion propagation.
For the pre-UI checkpoint, inspect the documented Musicolet M3U8 structure, relative paths, exact playlist order and missing-audio staging, and verify the actual receiver transfer by file digest. The arrival-mode integration cases use controlled events through the application composition. Record the separate UI acceptance evidence when screens are implemented.



## TEST-LIBRARY

### TEST-LIBRARY-001

xUnit v3, FR only. Seed album A with matching downloaded track T1 and pending track T2. Disconnect the host and compare filtering, status, and the playback request.
LIBRARYAcceptanceTests.Browse_MatchesContract (FR-LIBRARY-001#ac-browse): Artists, albums, tracks, playlists, and search show matching catalog records and player actions.
LIBRARYAcceptanceTests.Offline_MatchesContract (FR-LIBRARY-001#ac-offline): Cached records remain browsable offline. Downloaded tracks play from the local root and pending media are identified as unavailable.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.


### TEST-LIBRARY-002

Open a real LiteDB cache and resolve tracks against a prepared local music tree while disconnected.


### TEST-LIBRARY-003

For FR-LIBRARY-002#ac-batch-local, FR-LIBRARY-002#ac-batch-review, FR-LIBRARY-002#ac-batch-commit and FR-LIBRARY-002#ac-batch-revert, exercise toggle on/off, edits from every library mutation family, full review, stale approval, successful commit and full revert. Independently reject fixtures that bypass batching through import, organize/move, removal/deletion, queue auto-save or a background writer, upload or publish early, omit a change, commit the wrong revision, or leave a local edit after revert. Include FR-LIBRARY-002#ac-batch-toggle-off by proving the dirty batch survives cancellation and exits only after commit or revert.


### TEST-LIBRARY-004

For FR-LIBRARY-002#ac-batch-local, FR-LIBRARY-002#ac-batch-review, FR-LIBRARY-002#ac-batch-commit and FR-LIBRARY-002#ac-batch-revert, exercise real desktop and host stores, scratch media, beets and registered peer replicas. Verify private files and records across restart, exact mixed-batch approval, commit and peer delivery, uncertain commit recovery and full revert. At the screen phase verify the toggle, complete change list and revision-bound approval dialog using the actual desktop. Include FR-LIBRARY-002#ac-batch-toggle-off by proving the dirty batch survives cancellation and exits only after commit or revert.


### TEST-LIBRARY-005

GridFitAndWrap_MatchesContract: prove divider double-click is distinct from sort/row playback and narrow cells wrap. MusicGroups_MatchContract: prove all four grouping keys, no grouping, missing metadata, duplicate occurrences, filtered pagination and unchanged playback order. TrackRating_MatchesContract: prove set, clear, persistence, correct identity, stale and failed replies, and no favorite or audio mutation. TrackRatingBatch_MatchesContract: prove staging, review, reboot, revert, approved commit and peer visibility, plus standalone behavior. Prove the same assertions against independent correct and deliberately incorrect fakes before binding to production.



## TEST-LIBRARYREPLICA

### TEST-LIBRARYREPLICA-001

FR-LIBRARYREPLICA-001#ac-direct-discovery -> CompleteReplicaAgreementLifecycle. When enabled, Windows and Linux Beets Man instances on the same local link discover peers, distinguish duplicate names, update candidates after disappearance or address changes, and grant no access through discovery alone. Registered-host enrollment remains available alongside Direct Sync.
FR-LIBRARYREPLICA-001#ac-full-replica -> CompleteReplicaWorksOfflineAndReconciles. Every enrolled desktop has a complete writable native beets catalog, metadata, and all audio in its chosen root for both registered-host and Direct Sync enrollment. Catalog and playback work locally after offline restart.
FR-LIBRARYREPLICA-001#ac-mutual-enrollment -> CompleteReplicaAgreementLifecycle. Both parties approve the exact library, identities, and full replica terms. Approval survives restart. Refused, expired, edited, stale, replayed, or mismatched proposals cannot grant access. Earlier narrower agreements require fresh approval. Revocation stops new exchange and retries while preserving local files and private libraries.
FR-LIBRARYREPLICA-001#ac-native-pending-track -> MetadataOnlyItemExistsInNativeBeets. An approved native beets adapter creates the native album or item when metadata arrives before audio. Playback stays unavailable until the corresponding bytes are verified.
FR-LIBRARYREPLICA-001#ac-baseline-resume -> CompleteReplicaBaselineResumes. Verified native metadata and its starting checkpoint activate as one observable state. Interruptions resume without replacing unrelated catalogs. Audio transfer reuses matching local bytes, rejects tampered data and unsafe paths, and preserves existing or private files on failure or conflict.
FR-LIBRARYREPLICA-001#ac-durable-reconciliation -> ReplicaRestartsWithoutDuplicateEffects. Committed catalog, ordered playlist, favorite, and listening-history edits from both desktops replay by stable origin, operation and entity identity. Acknowledgment follows durable application and readback by the owning store. Retries and restarts leave one effect. Compatible edits converge and competing versions stay reviewable until resolution converges.
FR-LIBRARYREPLICA-001#ac-local-review -> ReplicaBatchAndDeletionRemainReviewable. Unapproved changes remain in the local batch. Revert restores staged values and approved commit makes those changes eligible for replication. Physical file removal has separate review.
FR-LIBRARYREPLICA-001#ac-recovery-snapshot -> ReplicaRecoverySnapshotIsReadOnly. A read-only snapshot stored outside LiteDB supports setup or recovery. It is disposable and local native beets remains the writable library after enrollment.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-MEDIAWORKFLOW

### TEST-MEDIAWORKFLOW-001

FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc -> RipDiscWithReviewedCompilationTags. Windows and Linux rip physical audio CDs, identify disc metadata, and write track number, title, track artist, album, and album artist before native beets import. Partial and ambiguous matches require review and preserve compilation artists.
FR-MEDIAWORKFLOW-001#ac-runtime-capabilities -> MediaCapabilitiesRejectInvalidSettings. The actual FFmpeg executable determines compatible formats, encoders, and quality settings. Missing or unsupported encoders are explained before starting.
FR-MEDIAWORKFLOW-001#ac-convert-extract -> TranscodeAndExtractPreservingSourceAndTags. Local audio transcoding and selected video-audio extraction preserve source bytes and supported tags. Compatible extraction offers stream copy. The extraction import toggle defaults on and off preserves the catalog.
FR-MEDIAWORKFLOW-001#ac-explicit-provider -> MetadataProviderIsExplicit. Settings defaults to MusicBrainz and lists configured providers with supported capabilities for CD identification, guided import and Track Details. The chosen provider is visible, and embedded-tags-only uses no network lookups.
FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg -> WixReusesOrProvisionsFfmpeg. A WiX-built Windows MSI preserves usable installed FFmpeg. Windows setup supports vetted bundled and verified download alternatives, and verifies usable encoder discovery after installation.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-MUSICGRID

### TEST-MUSICGRID-001

FR-MUSICGRID-001#ac-continuous-scroll -> MusicGridContinuousScroll. Library, Search, playlists, and Queue present a single continuously scrollable result with no page actions. The listener can reach the last matching item beyond the old page limit.
FR-MUSICGRID-001#ac-shared-control -> MusicGridSharedBehaviors. Library, Search, saved and editable playlists, and all Queue layouts use the same grid control for sorting, manual resizing, double-click divider fit to heading and measured values, text wrapping with taller rows, selection, activation, ratings where enabled, and drag or reorder where enabled. Minimum column width follows font and spacing.
FR-MUSICGRID-001#ac-library-navigation-grouping -> MusicGridSharedBehaviors. Library navigation groups the complete filtered result by Artist, Album, Genre, or Year, with missing values under Unknown. The ungrouped Library view remains available. The Library toolbar has no group picker. Queue grouping is independent. Playback and saved playlist order are preserved.
FR-MUSICGRID-001#ac-select-drag-group -> MusicGridSelectsAndDragsCompleteGroup. Clicking a group header selects all its matching members, including unrealized rows. Dragging the header carries those exact rows in display order, preserving repeated occurrences.
FR-MUSICGRID-001#ac-rating -> MusicGridSharedBehaviors. Pointer and keyboard can set a one-to-five-star rating or clear the exact track rating. Accepted values survive restart. A failed or stale change preserves the accepted rating and exposes recovery. Ratings remain distinct from favorites and preserve media bytes.
FR-MUSICGRID-001#ac-rating-batch -> TrackRatingBatch_MatchesContract. Batch mode stages ratings locally for review and revert. A peer sees a rating only after approved commit, and standalone changes remain local.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-MUSICVIDEO

### TEST-MUSICVIDEO-001

FR-MUSICVIDEO-001#ac-video-choice -> YouTubeVisualizationUsesOneAudioSource. The opt-in extension offers candidate choice and a saved or cleared preferred video for each exact recording, using the supported embedded player with its controls and branding.
FR-MUSICVIDEO-001#ac-single-source-fallback -> YouTubeVisualizationUsesOneAudioSource. Only one audio source plays. Dismissal or failure restores local playback, and unavailable and late results leave the current queue and recording unchanged. The extension does not download or import YouTube media.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-NATIVELIBRARY

### TEST-NATIVELIBRARY-001

FR-NATIVELIBRARY-001#ac-native-readonly-open -> NativeLibraryOpensWithoutWrites. Opening an existing native library shows all preexisting albums and singleton tracks. Catalog, configuration, and media bytes stay unchanged during open, and LiteDB does not store a duplicate catalog.
FR-NATIVELIBRARY-001#ac-effective-config -> EffectiveBeetsConfigurationControlsWrites. Local and registered-host actions use the effective beets configuration, including includes, path rules, import defaults, and applicable provider settings. A supported override is visible before a write.
FR-NATIVELIBRARY-001#ac-legacy-selection -> LegacyProfileRequiresNativeSelection. An existing folder-index profile requires native catalog selection. Original data stays available and only uniquely matched, reviewed app references migrate.
FR-NATIVELIBRARY-001#ac-native-query -> NativeQueriesMatchBeets. Native item and album queries support keywords, fields, ranges, exclusions, combinations, and sort. Album and filtered-result selections include every intended target.
FR-NATIVELIBRARY-001#ac-bulk-review -> BulkReviewPinsExactTargets. Bulk review lists exact entities and paths, proposes changes and collisions, and rejects stale targets before applying.
FR-NATIVELIBRARY-001#ac-import-retag -> NativeImportModesAndRetagging. Copy, move, in-place and existing-library retag modes expose duplicate, skipped and failed outcomes. Singleton, multi-album and supported archive intake preserve the match, keep-tags and skip workflow.
FR-NATIVELIBRARY-001#ac-native-update-write -> NativeUpdateAndWriteRemainSeparate. Album and bulk native fields are editable where supported. Reading file tags to beets and writing beets tags to files are distinct operations. Refresh observes external native edits and missing files.
FR-NATIVELIBRARY-001#ac-organize-remove -> NativeOrganizationAndRemovalPreview. Organization follows effective native naming rules. Move, copy and repoint and catalog removal or explicit audio deletion appear distinctly in the review.
FR-NATIVELIBRARY-001#ac-inspection -> NativeLibraryInspection. The listener can read native statistics and field capabilities and receives actionable diagnostics for invalid configuration and native command failures.
FR-NATIVELIBRARY-001#ac-startup-experience -> NativeSetupPreservesStartupExperience. Startup shows the Beets Man icon, branding and clickable repository link, then opens setup, repair, or the workspace. Setup actions are readable in normal, hovered and pressed states in both themes. Invalid configuration or an unavailable catalog opens recoverable repair.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-PEERSYNC

### TEST-PEERSYNC-001

Use independent green mocks with deliberate negative controls before production code. Bind the same cases and assertions to production, then verify both native desktops on the same LAN without an HTTPS host or Syncthing. Cover the storage atomicity and recoverable audio journal with scoped fault injection.
DirectPeerSyncAcceptanceTests.Discovery_MatchesContract (FR-PEERSYNC-001#ac-discovery): When enabled, Windows and Linux Beets Man desktops on the same local link discover each other directly and distinguish duplicate names. Disappearance and address changes update the candidate list. Advertisements confer no authority to read or write library data.
DirectPeerSyncAcceptanceTests.MutualAgreement_MatchesContract (FR-PEERSYNC-001#ac-mutual-agreement): Both operators verify the two application identities and approve the exact library and record and audio directions before any exchange. Refusing, expiring or editing a proposal, a mismatched or replaced identity, and stale or replayed approval cannot grant access. An agreed identity and scope survive restart. Either operator can revoke the agreement, stopping new effects locally and denying stale sessions or retries once the other peer reconnects.
DirectPeerSyncAcceptanceTests.LibraryBaseline_MatchesContract (FR-PEERSYNC-001#ac-library-baseline): One selected library supplies the initial baseline. The receiving desktop uses an empty catalog or a separate shared catalog and preserves stable record identities. Interrupted transfer resumes, invalid content is rejected, and the verified baseline and its checkpoint become active together without replacing another catalog.
DirectPeerSyncAcceptanceTests.CommittedRecords_MatchesContract (FR-PEERSYNC-001#ac-committed-records): Both desktops exchange committed catalog, ordered playlist, favorite and listening-history changes. Uncommitted batches remain local. Offline changes replay or resume on reconnect without duplicate effects, and acknowledgments follow durable results. Competing edits retain both versions for explicit resolution and both desktops converge after resolution.
DirectPeerSyncAcceptanceTests.MissingAudio_MatchesContract (FR-PEERSYNC-001#ac-missing-audio): When both operators agree to the applicable audio direction, the receiving desktop retrieves only missing approved audio under its chosen local root. Matching content is reused. Interrupted transfers resume, modified bytes and unsafe paths are rejected, and an existing local file survives a failed or conflicting transfer. File removal stays separately reviewed.

**Acceptance Criteria:**
- [ ] Every linked FR criterion passes with discriminating mocks and production-bound checks. Native Windows and Linux peers demonstrate discovery, reciprocal approval, shared baseline, offline replay and conflict resolution, approved missing audio, recovery and revocation without a separate host.


## TEST-PLAYBACKPROFILE

### TEST-PLAYBACKPROFILE-001

FR-PLAYBACKPROFILE-001#ac-track-details -> TrackDetailsPreservesScopeAndDraft. A single dialog from Library and Now Playing shows the exact recording, catalog and embedded tags, read-only fields, and supported track options. It preserves drafts on failure, reports partial save, and rejects stale writes.
FR-PLAYBACKPROFILE-001#ac-loudness -> PlaybackProfilesPersistAndAvoidClipping. Quiet and loud tracks use measured per-track playback gain against an app-wide target after restart. Changing the target updates effective gain, prevents clipping, and preserves source and generated file bytes.
FR-PLAYBACKPROFILE-001#ac-crossfade-offset -> CrossfadeOffsetStartsAtExpectedPosition. A saved nonnegative start offset measured from track end applies with automatic crossfade and a playable successor. Reject values longer than the track; clearing restores default timing.
FR-PLAYBACKPROFILE-001#ac-eq-profiles -> PlaybackProfilesPersistAndAvoidClipping. Named EQ profiles and track or album assignments survive restart. Track overrides album, then mapped genre and player defaults. The active profile and source are visible.
FR-PLAYBACKPROFILE-001#ac-genre-eq -> GenreEqPrecedenceUsesOneProfile. Built-in genre curves can be mapped or cleared, and the listener can prioritize multiple genres and disable automatic genre EQ. Exactly one profile applies, and explicit assignments keep working.
FR-PLAYBACKPROFILE-001#ac-system-processing -> OutputProcessingReportsVerifiedCapability. The setting applies to the Beets Man playback stream. Verified backend and endpoint support is required to show bypass as active; unsupported or changed devices report their actual capability.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-PLAYER

### TEST-PLAYER-001

xUnit v3, FR only. Use a fake backend, two tracks A and B and a controllable audio clock. Compare queue, channel targets, fade cancellation, and state before and after each mode transition.
PLAYERAcceptanceTests.Transport_MatchesContract (FR-PLAYER-001#ac-transport): Play, pause, seek, previous, next, volume, shuffle and repeat update a persistent queue and the active deck.
PLAYERAcceptanceTests.Mix_MatchesContract (FR-PLAYER-001#ac-mix): Two independently cueable decks expose per-deck transport and gain; manual crossfader and bypassable master EQ apply to the output.
PLAYERAcceptanceTests.Fade_MatchesContract (FR-PLAYER-001#ac-fade): Automatic crossfade uses the configured duration; manual input takes over; an incoming-track failure preserves the outgoing track and surfaces the error.
PLAYERAcceptanceTests.Modes_MatchesContract (FR-PLAYER-001#ac-modes): Minimum, Normal, bounded visualization, and full visualization keep the session and queue. Escape restores the prior windowed mode; missing telemetry preserves usable transport and exit controls.
PLAYERAcceptanceTests.QueueAutoSave_MatchesContract (FR-PLAYER-001#ac-queue-autosave): Load a saved playlist into the active queue. With auto-save on, apply and persist an ordered queue edit to that playlist. With auto-save off, verify a queue edit leaves the saved playlist unchanged.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.
PLAYERAcceptanceTests.RestartResume_MatchesContract (FR-PLAYER-001#ac-resume-playback-after-restart): Model a restart with and without the toggle enabled. Verify that an eligible saved playlist resumes only when enabled and that restoration retains the saved queue occurrence and position.


### TEST-PLAYER-002

Verify SoundFlow native output by codec, mixer and EQ response, physical output and window transitions.
PlaybackRestartIntegrationTests.RestartResume_MatchesContract (FR-PLAYER-001#ac-resume-playback-after-restart): Restart against a disposable LiteDB playback store and the configured audio adapter. Verify opt-in playback, restore-only behavior with the toggle off, and a recoverable result if the saved track is unavailable.



## TEST-PLAYQUEUE

### TEST-PLAYQUEUE-001

FR-PLAYQUEUE-001#ac-mode-order -> QueueModesPreserveOccurrenceAndChecks. Album follows disc and track order, Playlist follows saved occurrence order, and Queue follows manual order. Switching modes preserves saved lists and item identities.
FR-PLAYQUEUE-001#ac-checked-occurrence -> QueueModesPreserveOccurrenceAndChecks. Each occurrence has an independent checkbox. Playback skips unchecked entries without changing order, rechecking restores eligibility, and no checked entries ends playback.
FR-PLAYQUEUE-001#ac-check-persistence -> QueueModesPreserveOccurrenceAndChecks. Album or disc checks survive reload and restart independently per source. Each playlist starts checked, with transient edits for that load. Queue keeps its session checks.
FR-PLAYQUEUE-001#ac-cd-album-mode -> DiscPlaybackSelectsAlbumMode. Playing a physical CD switches to Album mode and uses the disc tracks regardless of the previous mode or library versions.
FR-PLAYQUEUE-001#ac-fullscreen-queue -> FullScreenQueueTogglePreservesPlayback. Both full-screen surfaces toggle the same live queue without leaving full screen, interrupting playback, or changing order, mode, or checks.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-PLUGINS

### TEST-PLUGINS-001

xUnit v3, FR only. Supply plugin sample ID example.scope at versions 1 and 2, a valid view, an invalid view, a stale frame and a simulated dead worker. Observe trust, rendered contribution and recovery.
PLUGINSAcceptanceTests.Manage_MatchesContract (FR-PLUGINS-001#ac-manage): Local plugin packages can be installed, trusted per version, enabled, disabled, updated, and removed; shared defaults cannot trust or activate code.
PLUGINSAcceptanceTests.Visualize_MatchesContract (FR-PLUGINS-001#ac-visualize): Validated plugin contributions render in host-owned surfaces. Visualization receives bounded available telemetry and app commands enter CQRS.
PLUGINSAcceptanceTests.Recovery_MatchesContract (FR-PLUGINS-001#ac-recovery): Worker timeout or crash removes its contribution while playback and navigation remain usable. Diagnostics identify plugin/version, and recovery startup disables plugins.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.


### TEST-PLUGINS-002

Run real workers and send valid/invalid IPC; kill a worker during playback. Inspect categorized logs and recovery startup.



## TEST-RECORDS

### TEST-RECORDS-001

xUnit v3, FR only. Register A, B and C. Deliver the same change twice to B while C is offline, then reconnect C with an expired cursor and a conflicting draft.
RECORDSAcceptanceTests.Register_MatchesContract (FR-RECORDS-001#ac-register): Registered instances can originate host changes; revocation prevents further access from that instance.
RECORDSAcceptanceTests.Replicate_MatchesContract (FR-RECORDS-001#ac-replicate): Catalog, playlists, favorites, history and eligible defaults converge through stable IDs, revisions and tombstones. Applying a page and its checkpoint is atomic.
RECORDSAcceptanceTests.Notify_MatchesContract (FR-RECORDS-001#ac-notify): Other registered recipients pull and acknowledge committed changes independently. Duplicate delivery does not reapply changes and an offline recipient cannot block others.
RECORDSAcceptanceTests.Offline_MatchesContract (FR-RECORDS-001#ac-offline): Offline playlists, favorites and history retain stable operation IDs. Plays merge by play ID and conflicting drafts survive replay and snapshot recovery.
RECORDSAcceptanceTests.RepositoryWrites_MatchesContract (FR-RECORDS-001#ac-replicate, TR-RECORDS-ARCH-001#ac-litedb-repositories): Use independent fakes for the typed repositories, reject a stale expected revision and repeated operation with different intent, and inject a failure mid-write. Verify that records, receipt, and applicable revision or delivery entries become visible together only on commit.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.


### TEST-RECORDS-002

Restart live host and replicas around commit and acknowledgment, revoke an instance, and prove catch-up after expiry.
Repository and C4 verification (TR-RECORDS-ARCH-001#ac-litedb-repositories, TR-RECORDS-ARCH-001#ac-litedb-c4-entities): Use separate disposable LiteDB files to verify rollback across collections, replay receipt lookup after reopening, and atomic page and checkpoint writes. Validate the Structurizr model. LiteDbC4EntityParityTests.DesktopAndHostMappingsMatchDocumentedKeysFieldsAndRelationships compares collection inventories, keys, scoped mappings, compatibility rules and relationships. Verify first-run schema one, rejection and preservation of unsupported newer schemas, and schema-one reads that omit WasPlaying or IsDirect.



## TEST-SETTINGS

### TEST-SETTINGS-001

xUnit v3, FR only. Use fade duration 0 built-in, 4 shared, and 2 local. Drop connectivity, clear the local override, and deny a synthetic global shortcut.
SETTINGSAcceptanceTests.Precedence_MatchesContract (FR-SETTINGS-001#ac-precedence): An explicit local override wins over a shared default, which wins over a built-in default. Clearing the override restores inheritance.
SETTINGSAcceptanceTests.Availability_MatchesContract (FR-SETTINGS-001#ac-availability): Offline operation uses the last valid shared defaults. Invalid values are rejected; credentials, local paths, plugin trust and OS registration stay local.
SETTINGSAcceptanceTests.Shortcuts_MatchesContract (FR-SETTINGS-001#ac-shortcuts): Contextual key mappings identify conflicts. Opt-in system playback shortcuts report OS denial and leave in-app mappings usable.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.

**Acceptance Criteria:**
- [ ] WhitespacePreference_MatchesContract proves the three values, Normal fallback for absent and invalid stored values, idempotent application, persistence after reopening, stale or failed write recovery, local reset, and no shared publication in connected and standalone composition.

### TEST-SETTINGS-002

Propagate defaults between running desktops and exercise OS-level hotkey registrations and conflicts.

**Acceptance Criteria:**
- [x] WhitespaceLayout_MatchesContract proves the Appearance choices, promotion after Apply, failure and Reset outcomes, ordered spacing on open and newly opened desktop surfaces, restart startup spacing, theme independence, Normal parity, and representative wrapped-grid, font-relative minimum and hit-target behavior in narrow and normal layouts. (evidence: Frozen Phase 0 b57bb02 passed. Independent findings T51,U01 in docs/receipts/hv/20261204T123826-beets-man-phase-zero-exit-r01.verdict.md and docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.md. Full verdict in QBrain req-20261204T184530Z-prompt-ab6e.)
- [x] FluentSettingsLayout_MatchesContract verifies category navigation, order, action availability, keyboard focus and unclipped card controls at narrow and wide sizes on Windows and Linux. Verify both themes, existing draft, Apply and reset workflows, and standalone and connected Settings. Run discriminating mock cases before implementation and bind the same observations to the real Settings workspace. (evidence: Frozen Phase 0 b57bb02 passed. Independent findings F03C,F03 in docs/receipts/hv/20261204T123826-beets-man-phase-zero-exit-r01.verdict.md and docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.md. Full verdict in QBrain req-20261204T184530Z-prompt-ab6e.)


## TEST-STARTUP

### TEST-STARTUP-001

Verify the repository action, setup contrast, catalog discovery, restart, and read-only audio behavior.



## TEST-TRACKVERSION

### TEST-TRACKVERSION-001

FR-TRACKVERSION-001#ac-confirmed-versions -> VersionResolutionPreservesAlbumAndOccurrence. Alternate encodings and studio, live and karaoke recordings remain distinct native records. A user-confirmed preference survives restart and remains saved when its file is unavailable.
FR-TRACKVERSION-001#ac-album-precedence -> VersionResolutionPreservesAlbumAndOccurrence. Explicit Play this version wins. Automatic selection prioritizes the current album file under the active mode before the globally preferred eligible version. Missing files or alternatives have visible fallback.
FR-TRACKVERSION-001#ac-verified-modes -> VersionResolutionPreservesAlbumAndOccurrence. Concert, Studio, and Karaoke resolve only verified recording classifications. Disabling a mode restores normal selection and repeated occurrences retain their order and IDs.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.


## TEST-UNATTENDED

### TEST-UNATTENDED-001

FR-UNATTENDED-001#ac-no-prompt -> UnattendedWindowsTestSelection. Default Windows unit and integration gates finish unattended without a Firewall or elevation prompt.
FR-UNATTENDED-001#ac-explicit-lan-lane -> UnattendedWindowsTestSelection. The prepared opt-in network lane still validates discovery and listeners, and test code leaves firewall configuration unchanged.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.
