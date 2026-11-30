# Functional Requirements (QBrain.AI)

## FR-BEETS-001 Manage the host music library

Library operator can manage the host music library. Open a library on a connected desktop. Upload, review, edit, organize or remove music. Review the resulting catalog and any errors.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] An authorized desktop can open or initialize the beets library and manage supported paths, naming, import behavior and installed plugins.
- [ ] Uploading makes staged copies. Guided import offers match, keep tags, or skip; failures show recoverable job state.
- [ ] Tag edits reject stale revisions. Organize previews affected paths; catalog removal and audio deletion are separate choices, and deletion requires confirmation.
- [ ] Partial beets changes are reconciled before publishing revisions or retrying; offline metadata mutations are unavailable.

## FR-CLI-001 Use an external playback strategy

Desktop operator can use an external playback strategy. Choose a CLI profile. Validate and switch backend; invoke transport. Observe structured status on success or an actionable error.
Scope: layer-1+
**Acceptance Criteria:**
- [x] Profiles validate declared actions, arguments, capabilities and status mappings for one-shot commands and stdin/stdout sessions. Unsupported controls are identified. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: Profiles_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Switching stops the prior backend, retains queue and track, and awaits explicit Play. Paths are passed as data; timeout, exit, and malformed replies are surfaced. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: ClassifiesFailuresAndRequiresExplicitPlayForAReplacementWorker, ReceivesStructuredTransportWithoutChangingTheMediaArgument, Switch_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)

## FR-CONFIG-001 Configure this desktop

Desktop operator can configure this desktop. Start with an absent configuration file. Launch the desktop. Inspect resolved settings; restart after editing a local value.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] First launch creates a populated per-user appsettings.json with Information by default, Microsoft at Warning, bounded rolling logs, a local LiteDB path, and a resolved Music folder.
- [ ] After restart, explicit logging levels, database location, and music root take effect. Upgrades supply missing defaults and retain explicit and unknown keys.
- [ ] Malformed configuration and database paths inside a share show an actionable repair state. A newly selected missing database requires explicit creation approval; an unavailable music root leaves cached browsing usable.
- [ ] Diagnostics expose category, event, correlation and plugin identity where relevant. Secrets, raw CLI arguments, and private media metadata are omitted, and high-rate events are bounded.

## FR-DISPATCH-001 Execute a desktop action

Desktop operator can execute a desktop action. Open Library. Invoke an action from a button, shortcut, or plugin. Observe the result after UI dispatch.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Each app action submits exactly one typed Unit of Work to its handler; real validation failures and cancellation produce a typed result.
- [ ] A result does not change bound UI state until a dispatcher callback applies it; a stale result cannot replace a newer view.
- [ ] A long import does not block commands for UI navigation. Commands writing the same state do not expose partially applied changes.
- [ ] While a background operation makes its owning UI scope logically noninteractive, that scope displays the operating system wait pointer. Completion, failure, or cancellation clears the override. Background work that leaves the scope interactive does not request the wait pointer.

## FR-FILESYNC-001 Mirror media to PCs and Android

Library operator can mirror media to PCs and Android. Pair a receiving peer. Select a layout or confirm mirror and sync. Verify playable media or diagnose share and transfer errors.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] PC peers mirror the full music library, show connection and share status, and expose pause, resume and rescan. A pending file remains unavailable to play.
- [ ] Each Android device can choose a validated YAML layout with independent export and share ID. New devices default to musicolet.yaml with album-based paths and relative UTF-8 M3U8 playlists.
- [ ] Preview identifies file adds, moves and removals and profile-driven removals need confirmation. Interrupted exports preserve the source and other shares.
- [ ] A registered Android connection immediately selects Normal UI on Sync and the peer through CQRS. Playback and modal draft/focus survive. Duplicate, desktop and historical events do not trigger navigation.
- [ ] Dropping a saved playlist into a device's Sync list stages a playlist file in the selected app profile's format, preserving every track in order. Stage only audio missing at that device's export destination, reusing audio already on the device or already staged. When all audio is present, stage just the playlist file.

## FR-LIBRARY-001 Browse the music catalog

Listener can browse the music catalog. Open a cached or online catalog. Browse or search by artist, album or track. Select an available track or inspect a pending track.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Artists, albums, tracks, playlists, and search show matching catalog records and player actions.
- [ ] Cached records remain browsable offline. Downloaded tracks play from the local root and pending media are identified as unavailable.

## FR-LIBRARY-002 Review and apply a batch of library edits

The desktop exposes a batch-mode toggle. While enabled, every change to the library stays in the local batch until the operator approves and commits it or reverts the entire batch. Committed changes synchronize to peers.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Turning on the batch-mode toggle sends every library change, including imports, organization and file moves, removals and deletions, metadata edits and saved playlist changes, to the local batch. No library changes reach the host or peers before explicit commit.
- [ ] A review dialog lists every pending change in the batch and requires explicit approval to commit the reviewed changes.
- [x] Committing the approved batch makes its library edits eligible for synchronization to registered peers. Peers receive no unapproved changes. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: GuidedBatchExecutionRecoversBeforePublishingOneRevision, MixedNativeBatchResumesBeforePublishingAnyCatalogEffect, RegisteredDesktopSharesTheBatchGateForPlaylistsAndQueueAutoSave. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Reverting a pending batch restores all changes in that batch on the originating desktop and propagates none of them to peers. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: ImportCopiesStayPrivateAcrossRestartAndAreReleasedOnRevert, LocalMaintenanceProjectsTheWorkingCatalogUntilReverted, RegisteredDesktopSharesTheBatchGateForPlaylistsAndQueueAutoSave, TagAndNamedPlaylistCommandsStayLocalAndTheirEffectsRevert. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [ ] Turning batch mode off with pending edits requires the user to resolve the batch through commit or revert. Closing the review leaves the pending batch intact.

## FR-LIBRARY-003 Fit, group and rate tracks in grids

Desktop users can fit and read grid columns, group track views, and update track ratings directly.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Double-clicking a column divider fits the column to its heading and loaded values. Text wraps and rows grow when a column is narrowed. Sorting and manual resize stay available.
- [ ] The Library track grids and Queue offer None, Artist, Album, Genre and Year. Grouping applies across filtered catalog pages and keeps track and queue-occurrence identity. It does not change playback order or saved playlist order.
- [ ] Users can set or clear a 1 to 5 star rating directly in the track grid. The accepted value survives restart and remains distinct from favorites. Failed and stale edits retain the last accepted value and show an actionable error.
- [ ] With library batch mode enabled, star edits are local, appear in review, and can be reverted. The host and peers receive a rating only after approved commit. Standalone rating changes stay local.

## FR-PLAYER-001 Play and mix music

Listener can play and mix music. Cue two local tracks. Play and blend them; switch presentation. Observe continuity and return from fullscreen.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Play, pause, seek, previous, next, volume, shuffle and repeat update a persistent queue and the active deck.
- [ ] Two independently cueable decks expose per-deck transport and gain; manual crossfader and bypassable master EQ apply to the output.
- [x] Automatic crossfade uses the configured duration; manual input takes over; an incoming-track failure preserves the outgoing track and surfaces the error. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: DesktopPumpAdvancesAndPublishesTheFadeUntilOrderlyShutdown, Fade_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [ ] Minimum, Normal, bounded visualization, and full visualization keep the session and queue. Escape restores the prior windowed mode; missing telemetry preserves usable transport and exit controls.
- [x] When the active queue is backed by a saved playlist, the user can turn automatic saving of queue edits to that playlist on or off. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: QueueAutoSave_MatchesContract, RegisteredDesktopSharesTheBatchGateForPlaylistsAndQueueAutoSave. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [ ] A desktop-local toggle controls whether playback of the active playlist continues automatically when the desktop application restarts.

## FR-PLUGINS-001 Install and run extensions

Desktop operator can install and run extensions. Select a local plugin package. Review compatibility and trust; enable it. Use its contribution or observe isolated failure.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Local plugin packages can be installed, trusted per version, enabled, disabled, updated, and removed; shared defaults cannot trust or activate code.
- [ ] Validated plugin contributions render in host-owned surfaces. Visualization receives bounded available telemetry and app commands enter CQRS.
- [ ] Worker timeout or crash removes its contribution while playback and navigation remain usable. Diagnostics identify plugin/version, and recovery startup disables plugins.

## FR-RECORDS-001 Sync catalog, listening records and defaults

Registered desktop operator can sync catalog, listening records and defaults. Register two desktops. Edit from one and reconnect the other. Observe independent catch-up and conflict handling.
Scope: layer-1+
**Acceptance Criteria:**
- [x] Registered instances can originate host changes; revocation prevents further access from that instance. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: Host.IntegrationTests.RECORDSAcceptanceTests.Register_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Catalog, playlists, favorites, history and eligible defaults converge through stable IDs, revisions and tombstones. Applying a page and its checkpoint is atomic. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: Host.IntegrationTests.RECORDSAcceptanceTests.Notify_MatchesContract, Host.IntegrationTests.RECORDSAcceptanceTests.Replicate_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Other registered recipients pull and acknowledge committed changes independently. Duplicate delivery does not reapply changes and an offline recipient cannot block others. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: Host.IntegrationTests.RECORDSAcceptanceTests.Notify_MatchesContract, RegisteredDesktopSharesTheBatchGateForPlaylistsAndQueueAutoSave. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Offline playlists, favorites and history retain stable operation IDs. Plays merge by play ID and conflicting drafts survive replay and snapshot recovery. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: Host.IntegrationTests.RECORDSAcceptanceTests.Offline_MatchesContract, ReorderedDraftAndPendingSaveSurviveRestartThenReplayExactlyOnce. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)

## FR-SETTINGS-001 Set shared and local preferences

Desktop operator can set shared and local preferences. Open Settings. Change an eligible default or apply a local override. Inspect the effective value and source.
Scope: layer-1+
**Acceptance Criteria:**
- [x] An explicit local override wins over a shared default, which wins over a built-in default. Clearing the override restores inheritance. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: SETTINGSAcceptanceTests.Precedence_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Offline operation uses the last valid shared defaults. Invalid values are rejected; credentials, local paths, plugin trust and OS registration stay local. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: Host.IntegrationTests.RECORDSAcceptanceTests.Replicate_MatchesContract, SETTINGSAcceptanceTests.Availability_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [ ] Contextual key mappings identify conflicts. Opt-in system playback shortcuts report OS denial and leave in-app mappings usable.
- [ ] Appearance offers Minimal, Normal and Spacious UI whitespace on this desktop. Normal preserves the default spacing for existing and new catalogs. Applying a choice updates the spacing of the desktop UI, including open screens and dialogs, and retains it after restart. The setting works with or without a connected host. A failed save leaves the last applied spacing visible and presents a recoverable error.
- [ ] The Settings workspace follows Windows 11 and Windows App SDK settings patterns. Users navigate the existing categories and read related options in one scrolling column of grouped settings cards. At narrow widths, users can reach the same categories and settings without clipped controls. Existing settings actions stay available according to their current connection and permission rules.

## FR-STARTUP-001 Open a branded desktop and discover local music

Standard desktop startup presents Beets Man branding, readable setup and the current local music catalog.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Desktop launch uses Beets Man icons, shows a branded startup view with a clickable repository URL, and proceeds to setup, repair or the workspace when startup completes.
- [ ] Standalone startup indexes supported audio from the configured Music folder into the local catalog; restart preserves track IDs and existing data, and scanning never modifies the media.
- [ ] Setup buttons are readable in normal, hovered and pressed states in light and dark desktop themes.

