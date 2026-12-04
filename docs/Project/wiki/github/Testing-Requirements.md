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
- [ ] WhitespaceLayout_MatchesContract proves the Appearance choices, promotion after Apply, failure and Reset outcomes, ordered spacing on open and newly opened desktop surfaces, restart startup spacing, theme independence, Normal parity, and representative wrapped-grid, font-relative minimum and hit-target behavior in narrow and normal layouts.
- [ ] FluentSettingsLayout_MatchesContract verifies category navigation, order, action availability, keyboard focus and unclipped card controls at narrow and wide sizes on Windows and Linux. Verify both themes, existing draft, Apply and reset workflows, and standalone and connected Settings. Run discriminating mock cases before implementation and bind the same observations to the real Settings workspace.


## TEST-STARTUP

### TEST-STARTUP-001

Verify the repository action, setup contrast, catalog discovery, restart, and read-only audio behavior.
