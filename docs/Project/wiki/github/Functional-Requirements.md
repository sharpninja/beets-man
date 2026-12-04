# Functional Requirements (QBrain.AI)

## FR-BEETS-001 Manage the host music library

Library operator can manage the host music library. Open a library on a connected desktop. Upload, review, edit, organize or remove music. Review the resulting catalog and any errors.
Scope: layer-1+
**Acceptance Criteria:**
- [x] An authorized desktop can open or initialize the beets library and manage supported paths, naming, import behavior and installed plugins. (evidence: Registered desktop and HTTPS handler tests verified existing and approved new libraries, supported paths, revision-checked naming and installed plugin updates, and persisted import defaults on Linux and Windows. Pre-UI review pre-ui-hv-20261126T084609 Task 3 AGREE 99/99 and desktop-ui-review-20261203T184334 T5B PASS. Verified TRXs: TestResults/beets-open-handler-acceptance-20261203T235527.json.)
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
- [x] First launch creates a populated per-user appsettings.json with Information by default, Microsoft at Warning, bounded rolling logs, a local LiteDB path, and a resolved Music folder. (evidence: First Run with default locations created populated per-user settings and local LiteDB, resolved the Music folder, and verified the default logging levels and rolling retention. Native Linux and Windows tests, prior independent Task 1 AGREE 99/99 and current T1A PASS. Verified TRXs: TestResults/configuration-criteria-acceptance-20261204T003912.json.)
- [x] After restart, explicit logging levels, database location, and music root take effect. Upgrades supply missing defaults and retain explicit and unknown keys. (evidence: A fresh bootstrap applied overridden log settings, database and music root, added the missing Microsoft default, and retained unknown settings and explicit values. Native Linux and Windows tests, prior independent Task 1 AGREE 99/99 and current T1A PASS. Verified TRXs: TestResults/configuration-criteria-acceptance-20261204T003912.json.)
- [ ] Malformed configuration and database paths inside a share show an actionable repair state. A newly selected missing database requires explicit creation approval; an unavailable music root leaves cached browsing usable.
- [x] Diagnostics expose category, event, correlation and plugin identity where relevant. Secrets, raw CLI arguments, and private media metadata are omitted, and high-rate events are bounded. (evidence: The logger and typed diagnostics query retained relevant category, event, correlation and plugin identity, redacted credentials, arguments and private metadata including exception messages, bounded repeated events, and retained the configured number of log files across restart. Native Linux and Windows tests, prior independent Task 1 AGREE 99/99 and current T1A PASS. Verified TRXs: TestResults/configuration-criteria-acceptance-20261204T003912.json.)

## FR-DESKTOPNAV-001 Capture shortcuts and navigate safely during concurrent reads

Capture shortcuts and navigate safely during concurrent reads.
Scope: observations+
**Acceptance Criteria:**
- [ ] Settings offers a visible Assign action for the selected shortcut row, brings focus into capture, and supports save and cancel.
- [ ] Ordinary and modified application shortcuts are suspended during capture and resume afterward. Cancel, conflict, or OS denial preserves accepted mappings.
- [ ] Rapid navigation, late reads, and recoverable query failures keep the process running and preserve the latest requested view. Failures appear in the scoped feedback and ILogger.

## FR-DISPATCH-001 Execute a desktop action

Desktop operator can execute a desktop action. Open Library. Invoke an action from a button, shortcut, or plugin. Observe the result after UI dispatch.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Each app action submits exactly one typed Unit of Work to its handler; real validation failures and cancellation produce a typed result.
- [x] A result does not change bound UI state until a dispatcher callback applies it; a stale result cannot replace a newer view. (evidence: The production ViewModel updates only at the scheduler callback. Out-of-order replies preserve the newer search, including the rows rendered by the production grid. Native Linux and Windows tests, prior independent Task 1 AGREE 99/99 and current T1B PASS. Verified TRXs: TestResults/phase-zero-dispatch-criteria-20261204T011714.json.)
- [x] A long import does not block commands for UI navigation. Commands writing the same state do not expose partially applied changes. (evidence: Search returns visible results while an import upload is still held. The shared presentation write owner rejects the competing write while navigation executes independently. Only the accepted import receipt is projected through the scheduler. Native Linux and Windows tests, prior independent Task 1 AGREE 99/99 and current T1B PASS. Verified TRXs: TestResults/phase-zero-dispatch-criteria-20261204T011714.json.)
- [x] While a background operation makes its owning UI scope logically noninteractive, that scope displays the operating system wait pointer. Completion, failure, or cancellation clears the override. Background work that leaves the scope interactive does not request the wait pointer. (evidence: Production First Run shows the system Wait cursor for its blocked scope. The shared converter and command scope clear it on completion, failure, cancellation and owner replacement. The unrelated scope stays interactive, and a held import does not request a wait cursor. Native Linux and Windows tests, prior independent Task 1 AGREE 99/99 and current T1B PASS. Verified TRXs: TestResults/phase-zero-dispatch-criteria-20261204T011714.json.)

## FR-FILESYNC-001 Mirror media to PCs and Android

Library operator can mirror media to PCs and Android. Pair a receiving peer. Select a layout or confirm mirror and sync. Verify playable media or diagnose share and transfer errors.
Scope: layer-1+
**Acceptance Criteria:**
- [x] PC peers mirror the full music library, show connection and share status, and expose pause, resume and rescan. A pending file remains unavailable to play. (evidence: Production screens and HTTPS handlers verify status, Pause, Resume and Rescan on the selected mirror. The native Syncthing run verifies pending bytes absent during Pause, exact transfer after Resume and the receiver scan event. The actual catalog resolver refuses a playable path while the file is pending. Native Linux and Windows tests, prior independent Task 5 AGREE 99/99 and current T3B T3C PASS. Verified TRXs: TestResults/phase-zero-sync-20261204T013253.json.)
- [x] Each Android device can choose a validated YAML layout with independent export and share ID. New devices default to musicolet.yaml with album-based paths and relative UTF-8 M3U8 playlists. (evidence: Validated per-device profiles, share assignment, default Musicolet album layout and relative UTF-8 M3U8 through the production parser and HTTPS handlers. Pre-UI review pre-ui-hv-20261126T104724 Task 5 AGREE 99/99 with QBrain readback req-20261126T174451Z-prompt-6e66. Current review desktop-ui-review-20261203T184334 T3B PASS with no regression. TRX verification: TestResults/direct-peer-final-gates-20261203T181700.json.)
- [x] Preview identifies file adds, moves and removals and profile-driven removals need confirmation. Interrupted exports preserve the source and other shares. (evidence: Production planner and publication tests verified exact adds, moves, removals, approval identity, restart, source preservation and other-share isolation. Pre-UI review pre-ui-hv-20261126T104724 Task 5 AGREE 99/99 with QBrain readback req-20261126T174451Z-prompt-6e66. Current review desktop-ui-review-20261203T184334 T3B PASS with no regression. TRX verification: TestResults/direct-peer-final-gates-20261203T181700.json.)
- [x] A registered Android connection immediately selects Normal UI on Sync and the peer through CQRS. Playback and modal draft/focus survive. Duplicate, desktop and historical events do not trigger navigation. (evidence: Production screens and an authenticated HTTPS fixture verify new registered Android connection routing from all four player modes into Normal Sync with the correct peer, preserved playback and draft focus. Historical and duplicate events and other peers leave the current view untouched. Native Linux and Windows tests, prior independent Task 5 AGREE 99/99 and current T3B T3C PASS. Verified TRXs: TestResults/phase-zero-sync-20261204T013253.json.)
- [x] Dropping a saved playlist into a device's Sync list stages a playlist file in the selected app profile's format, preserving every track in order. Stage only audio missing at that device's export destination, reusing audio already on the device or already staged. When all audio is present, stage just the playlist file. (evidence: The actual drop target submits the exact playlist, device and profile. The authenticated handlers produce the selected M3U8 or PLS file with repeated occurrences in order, reuse existing and staged audio, and stage only the playlist when all audio is present. Verified Linux and Windows tests and independent technical finding T3B. Evidence: TestResults/batch-sync-criteria-acceptance-20261204T004255.json.)

## FR-LIBRARY-001 Browse the music catalog

Listener can browse the music catalog. Open a cached or online catalog. Browse or search by artist, album or track. Select an available track or inspect a pending track.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Artists, albums, tracks, playlists, and search show matching catalog records and player actions.
- [x] Cached records remain browsable offline. Downloaded tracks play from the local root and pending media are identified as unavailable. (evidence: Production CQRS and media resolution preserved the offline catalog and selection through a registered-host outage, played downloaded local audio through SoundFlow, and rejected pending playback. Single and mixed selections both passed. Exact native Linux and Windows TRXs and independent technical finding T2A in desktop-ui-review-20261203T184334: TestResults/local-catalog-criteria-acceptance-20261204T002746.json.)

## FR-LIBRARY-002 Review and apply a batch of library edits

The desktop exposes a batch-mode toggle. While enabled, every change to the library stays in the local batch until the operator approves and commits it or reverts the entire batch. Committed changes synchronize to peers.
Scope: layer-1+
**Acceptance Criteria:**
- [x] Turning on the batch-mode toggle sends every library change, including imports, organization and file moves, removals and deletions, metadata edits and saved playlist changes, to the local batch. No library changes reach the host or peers before explicit commit. (evidence: The enabled local batch held private import copies, file moves, both removal modes, metadata and rating changes, and playlist saves including queue auto-save. The registered host and peer receipts establish privacy through explicit commit. Verified Linux and Windows tests and independent technical finding T3A. Evidence: TestResults/batch-sync-criteria-acceptance-20261204T004255.json.)
- [x] A review dialog lists every pending change in the batch and requires explicit approval to commit the reviewed changes. (evidence: The production dialog renders every staged item in order, including metadata, imports, moves, deletions, and saved playlist changes. Opening and canceling send no commit. Explicit confirmation sends the displayed revision and review identifier. The connected flow verifies publication of the approved playlist and the persistence test rejects a foreign or incomplete receipt. Native Linux and Windows tests, prior independent Task 3 AGREE 99/99 and current T3A PASS. Verified TRXs: TestResults/phase-zero-library-batch-review-20261204T012848.json.)
- [x] Committing the approved batch makes its library edits eligible for synchronization to registered peers. Peers receive no unapproved changes. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: GuidedBatchExecutionRecoversBeforePublishingOneRevision, MixedNativeBatchResumesBeforePublishingAnyCatalogEffect, RegisteredDesktopSharesTheBatchGateForPlaylistsAndQueueAutoSave. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Reverting a pending batch restores all changes in that batch on the originating desktop and propagates none of them to peers. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: ImportCopiesStayPrivateAcrossRestartAndAreReleasedOnRevert, LocalMaintenanceProjectsTheWorkingCatalogUntilReverted, RegisteredDesktopSharesTheBatchGateForPlaylistsAndQueueAutoSave, TagAndNamedPlaylistCommandsStayLocalAndTheirEffectsRevert. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] Turning batch mode off with pending edits requires the user to resolve the batch through commit or revert. Closing the review leaves the pending batch intact. (evidence: A dirty toggle-off opens the review with the toggle still on. Commit and revert each resolve the displayed version and turn mode off. Cancel closes without sending a command that changes the batch and preserves its pending count. The durable lifecycle rejects a direct attempt to disable an unresolved batch. Native Linux and Windows tests, prior independent Task 3 AGREE 99/99 and current T3A PASS. Verified TRXs: TestResults/phase-zero-library-batch-review-20261204T012848.json.)

## FR-LIBRARY-003 Fit, group and rate tracks in grids

Desktop users can fit and read grid columns, group track views, and update track ratings directly.
Scope: layer-1..layer-1
**Acceptance Criteria:**
- [x] Double-clicking a column divider fits the column to its heading and loaded values. Text wraps and rows grow when a column is narrowed. Sorting and manual resize stay available. (evidence: Production Library, Queue, and compact Queue headers fit against headings and loaded values. Narrowing wraps cells and grows the rows while manual resize and sort still work. Native Linux and Windows tests, current independent technical Task 2 AGREE 99/99 and T2B PASS, with the operator's grid mock chronology disposition. Verified TRXs: TestResults/phase-zero-grid-20261204T014516.json.)
- [x] The Library track grids and Queue offer None, Artist, Album, Genre and Year. Grouping applies across filtered catalog pages and keeps track and queue-occurrence identity. It does not change playback order or saved playlist order. (evidence: The actual grouping selectors retain the filter, sort, next-page occurrence and selected rows. The catalog groups filtered results before paging and the Queue display leaves playback and saved playlist order intact. Native Linux and Windows tests, current independent technical Task 2 AGREE 99/99 and T2B PASS, with the operator's grid mock chronology disposition. Verified TRXs: TestResults/phase-zero-grid-20261204T014516.json.)
- [x] Users can set or clear a 1 to 5 star rating directly in the track grid. The accepted value survives restart and remains distinct from favorites. Failed and stale edits retain the last accepted value and show an actionable error. (evidence: The real stars are addressable by pointer and keyboard. Set, clear, stale retention and Reload track are verified in the grid. The durable handler retains the last accepted value on rejection and restores the accepted value on reopen. The mixed listener batch verifies separate favorite and star-rating entries. Native Linux and Windows tests, current independent technical Task 2 AGREE 99/99 and T2B PASS, with the operator's grid mock chronology disposition. Verified TRXs: TestResults/phase-zero-grid-20261204T014516.json.)
- [x] With library batch mode enabled, star edits are local, appear in review, and can be reverted. The host and peers receive a rating only after approved commit. Standalone rating changes stay local. (evidence: Production stars and review show local staged ratings before any publication. The real standalone catalog keeps ordered rating changes through restart and restores them on revert. The authenticated host feed and direct peer receiver expose the rating only after approved commit. Native Linux and Windows tests, current independent technical Task 2 AGREE 99/99 and T2B PASS, with the operator's grid mock chronology disposition. Verified TRXs: TestResults/phase-zero-grid-20261204T014516.json.)

## FR-LIBRARYREPLICA-001 Reconcile complete writable native beets desktop replicas

Reconcile complete writable native beets desktop replicas.
Scope: observations+
**Acceptance Criteria:**
- [ ] When enabled, Windows and Linux Beets Man instances on the same local link discover peers, distinguish duplicate names, update candidates after disappearance or address changes, and grant no access through discovery alone. Registered-host enrollment remains available alongside Direct Sync.
- [ ] Every enrolled desktop has a complete writable native beets catalog, metadata, and all audio in its chosen root for both registered-host and Direct Sync enrollment. Catalog and playback work locally after offline restart.
- [ ] Both parties approve the exact library, identities, and full replica terms. Approval survives restart. Refused, expired, edited, stale, replayed, or mismatched proposals cannot grant access. Earlier narrower agreements require fresh approval. Revocation stops new exchange and retries while preserving local files and private libraries.
- [ ] An approved native beets adapter creates the native album or item when metadata arrives before audio. Playback stays unavailable until the corresponding bytes are verified.
- [ ] Verified native metadata and its starting checkpoint activate as one observable state. Interruptions resume without replacing unrelated catalogs. Audio transfer reuses matching local bytes, rejects tampered data and unsafe paths, and preserves existing or private files on failure or conflict.
- [ ] Committed catalog, ordered playlist, favorite, and listening-history edits from both desktops replay by stable origin, operation and entity identity. Acknowledgment follows durable application and readback by the owning store. Retries and restarts leave one effect. Compatible edits converge and competing versions stay reviewable until resolution converges.
- [ ] Unapproved changes remain in the local batch. Revert restores staged values and approved commit makes those changes eligible for replication. Physical file removal has separate review.
- [ ] A read-only snapshot stored outside LiteDB supports setup or recovery. It is disposable and local native beets remains the writable library after enrollment.

## FR-MEDIAWORKFLOW-001 Rip CDs, convert local media, and configure metadata sources

Rip CDs, convert local media, and configure metadata sources.
Scope: observations+
**Acceptance Criteria:**
- [ ] Windows and Linux rip physical audio CDs, identify disc metadata, and write track number, title, track artist, album, and album artist before native beets import. Partial and ambiguous matches require review and preserve compilation artists.
- [ ] The actual FFmpeg executable determines compatible formats, encoders, and quality settings. Missing or unsupported encoders are explained before starting.
- [ ] Local audio transcoding and selected video-audio extraction preserve source bytes and supported tags. Compatible extraction offers stream copy. The extraction import toggle defaults on and off preserves the catalog.
- [ ] Settings defaults to MusicBrainz and lists configured providers with supported capabilities for CD identification, guided import and Track Details. The chosen provider is visible, and embedded-tags-only uses no network lookups.
- [ ] A WiX-built Windows MSI preserves usable installed FFmpeg. Windows setup supports vetted bundled and verified download alternatives, and verifies usable encoder discovery after installation.

## FR-MUSICGRID-001 Browse and act on music in one continuous grid

Browse and act on music in one continuous grid.
Scope: observations+
**Acceptance Criteria:**
- [ ] Library, Search, playlists, and Queue present a single continuously scrollable result with no page actions. The listener can reach the last matching item beyond the old page limit.
- [ ] Library, Search, saved and editable playlists, and all Queue layouts use the same grid control for sorting, manual resizing, double-click divider fit to heading and measured values, text wrapping with taller rows, selection, activation, ratings where enabled, and drag or reorder where enabled. Minimum column width follows font and spacing.
- [ ] Library navigation groups the complete filtered result by Artist, Album, Genre, or Year, with missing values under Unknown. The ungrouped Library view remains available. The Library toolbar has no group picker. Queue grouping is independent. Playback and saved playlist order are preserved.
- [ ] Clicking a group header selects all its matching members, including unrealized rows. Dragging the header carries those exact rows in display order, preserving repeated occurrences.
- [ ] Pointer and keyboard can set a one-to-five-star rating or clear the exact track rating. Accepted values survive restart. A failed or stale change preserves the accepted rating and exposes recovery. Ratings remain distinct from favorites and preserve media bytes.
- [ ] Batch mode stages ratings locally for review and revert. A peer sees a rating only after approved commit, and standalone changes remain local.

## FR-MUSICVIDEO-001 Play a matching YouTube video in the Now Playing extension

Play a matching YouTube video in the Now Playing extension.
Scope: observations+
**Acceptance Criteria:**
- [ ] The opt-in extension offers candidate choice and a saved or cleared preferred video for each exact recording, using the supported embedded player with its controls and branding.
- [ ] Only one audio source plays. Dismissal or failure restores local playback, and unavailable and late results leave the current queue and recording unchanged. The extension does not download or import YouTube media.

## FR-NATIVELIBRARY-001 Open and manage a native beets library

Open and manage a native beets library.
Scope: observations+
**Acceptance Criteria:**
- [ ] Opening an existing native library shows all preexisting albums and singleton tracks. Catalog, configuration, and media bytes stay unchanged during open, and LiteDB does not store a duplicate catalog.
- [ ] Local and registered-host actions use the effective beets configuration, including includes, path rules, import defaults, and applicable provider settings. A supported override is visible before a write.
- [ ] An existing folder-index profile requires native catalog selection. Original data stays available and only uniquely matched, reviewed app references migrate.
- [ ] Native item and album queries support keywords, fields, ranges, exclusions, combinations, and sort. Album and filtered-result selections include every intended target.
- [ ] Bulk review lists exact entities and paths, proposes changes and collisions, and rejects stale targets before applying.
- [ ] Copy, move, in-place and existing-library retag modes expose duplicate, skipped and failed outcomes. Singleton, multi-album and supported archive intake preserve the match, keep-tags and skip workflow.
- [ ] Album and bulk native fields are editable where supported. Reading file tags to beets and writing beets tags to files are distinct operations. Refresh observes external native edits and missing files.
- [ ] Organization follows effective native naming rules. Move, copy and repoint and catalog removal or explicit audio deletion appear distinctly in the review.
- [ ] The listener can read native statistics and field capabilities and receives actionable diagnostics for invalid configuration and native command failures.
- [ ] Startup shows the Beets Man icon, branding and clickable repository link, then opens setup, repair, or the workspace. Setup actions are readable in normal, hovered and pressed states in both themes. Invalid configuration or an unavailable catalog opens recoverable repair.

## FR-PEERSYNC-001 Discover and sync directly with another desktop

Two Windows or Linux Beets Man desktops on the same local link discover and pair without a separate host, establish an explicitly chosen shared library baseline, exchange committed records in both directions, and optionally transfer missing audio under reciprocal approval.
Scope: layer-1..layer-1
**Acceptance Criteria:**
- [ ] When enabled, Windows and Linux Beets Man desktops on the same local link discover each other directly and distinguish duplicate names. Disappearance and address changes update the candidate list. Advertisements confer no authority to read or write library data.
- [ ] Both operators verify the two application identities and approve the exact library and record and audio directions before any exchange. Refusing, expiring or editing a proposal, a mismatched or replaced identity, and stale or replayed approval cannot grant access. An agreed identity and scope survive restart. Either operator can revoke the agreement, stopping new effects locally and denying stale sessions or retries once the other peer reconnects.
- [ ] One selected library supplies the initial baseline. The receiving desktop uses an empty catalog or a separate shared catalog and preserves stable record identities. Interrupted transfer resumes, invalid content is rejected, and the verified baseline and its checkpoint become active together without replacing another catalog.
- [ ] Both desktops exchange committed catalog, ordered playlist, favorite and listening-history changes. Uncommitted batches remain local. Offline changes replay or resume on reconnect without duplicate effects, and acknowledgments follow durable results. Competing edits retain both versions for explicit resolution and both desktops converge after resolution.
- [ ] When both operators agree to the applicable audio direction, the receiving desktop retrieves only missing approved audio under its chosen local root. Matching content is reused. Interrupted transfers resume, modified bytes and unsafe paths are rejected, and an existing local file survives a failed or conflicting transfer. File removal stays separately reviewed.

## FR-PLAYBACKPROFILE-001 Configure track playback and edit native metadata in Track Details

Configure track playback and edit native metadata in Track Details.
Scope: observations+
**Acceptance Criteria:**
- [ ] A single dialog from Library and Now Playing shows the exact recording, catalog and embedded tags, read-only fields, and supported track options. It preserves drafts on failure, reports partial save, and rejects stale writes.
- [ ] Quiet and loud tracks use measured per-track playback gain against an app-wide target after restart. Changing the target updates effective gain, prevents clipping, and preserves source and generated file bytes.
- [ ] A saved nonnegative start offset measured from track end applies with automatic crossfade and a playable successor. Reject values longer than the track; clearing restores default timing.
- [ ] Named EQ profiles and track or album assignments survive restart. Track overrides album, then mapped genre and player defaults. The active profile and source are visible.
- [ ] Built-in genre curves can be mapped or cleared, and the listener can prioritize multiple genres and disable automatic genre EQ. Exactly one profile applies, and explicit assignments keep working.
- [ ] The setting applies to the Beets Man playback stream. Verified backend and endpoint support is required to show bypass as active; unsupported or changed devices report their actual capability.

## FR-PLAYER-001 Play and mix music

Listener can play and mix music. Cue two local tracks. Play and blend them; switch presentation. Observe continuity and return from fullscreen.
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Play, pause, seek, previous, next, volume, shuffle and repeat update a persistent queue and the active deck.
- [ ] Two independently cueable decks expose per-deck transport and gain; manual crossfader and bypassable master EQ apply to the output.
- [x] Automatic crossfade uses the configured duration; manual input takes over; an incoming-track failure preserves the outgoing track and surfaces the error. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: DesktopPumpAdvancesAndPublishesTheFadeUntilOrderlyShutdown, Fade_MatchesContract. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [ ] Minimum, Normal, bounded visualization, and full visualization keep the session and queue. Escape restores the prior windowed mode; missing telemetry preserves usable transport and exit controls.
- [x] When the active queue is backed by a saved playlist, the user can turn automatic saving of queue edits to that playlist on or off. (evidence: Production handler evidence on LAB-OMARCHY and PAYTON-LEGION2. Cases: QueueAutoSave_MatchesContract, RegisteredDesktopSharesTheBatchGateForPlaylistsAndQueueAutoSave. TRX: TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/linux-pre-ui-20261126T104044/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Desktop.IntegrationTests/BeetsMan.Desktop.IntegrationTests.trx, TestResults/windows-pre-ui-20261126T104101/integration/BeetsMan.Host.IntegrationTests/BeetsMan.Host.IntegrationTests.trx. Independent pre-UI pre-ui-hv-20261126T104724 AGREE 99/99.)
- [x] A desktop-local toggle controls whether playback of the active playlist continues automatically when the desktop application restarts. (evidence: The production Settings switch sends the desktop-local preference for both choices. After restart, both choices restore the same saved occurrence and position, and only the enabled eligible playlist starts playback. The real SoundFlow deck starts at the saved position. The handlers keep paused and unbacked queues stopped, preserve play identity, reject shared override and allow retry for unavailable audio. Native Linux and Windows tests, prior independent Task 2 AGREE 99/99 and current T5A PASS. Verified TRXs: TestResults/phase-zero-playback-restart-20261204T012342.json.)

## FR-PLAYQUEUE-001 Play checked occurrences in Album, Playlist and Queue modes

Play checked occurrences in Album, Playlist and Queue modes.
Scope: observations+
**Acceptance Criteria:**
- [ ] Album follows disc and track order, Playlist follows saved occurrence order, and Queue follows manual order. Switching modes preserves saved lists and item identities.
- [ ] Each occurrence has an independent checkbox. Playback skips unchecked entries without changing order, rechecking restores eligibility, and no checked entries ends playback.
- [ ] Album or disc checks survive reload and restart independently per source. Each playlist starts checked, with transient edits for that load. Queue keeps its session checks.
- [ ] Playing a physical CD switches to Album mode and uses the disc tracks regardless of the previous mode or library versions.
- [ ] Both full-screen surfaces toggle the same live queue without leaving full screen, interrupting playback, or changing order, mode, or checks.

## FR-PLUGINS-001 Install and run extensions

Desktop operator can install and run extensions. Select a local plugin package. Review compatibility and trust; enable it. Use its contribution or observe isolated failure.
Scope: layer-1+
**Acceptance Criteria:**
- [x] Local plugin packages can be installed, trusted per version, enabled, disabled, updated, and removed; shared defaults cannot trust or activate code. (evidence: Actual ZIP, LiteDB and desktop CQRS gates verify version-scoped trust, exact archive identity, enable, disable, update, remove and restart persistence. The shared-default handler rejects plugin trust, and plugin activation is owned by the trusted local package registry. Native Linux and Windows tests, prior independent Task 2 AGREE 99/99 and current T4C PASS. Verified TRXs: TestResults/phase-zero-extension-criteria-20261204T010858.json.)
- [x] Validated plugin contributions render in host-owned surfaces. Visualization receives bounded available telemetry and app commands enter CQRS. (evidence: The live worker and host-owned views verified the mounted contribution, scoped visualization frame data, bounded worker replies, stale-frame rejection, and the real listening-notes action through the desktop command and registered handler. Native Linux and Windows tests, prior independent Task 2 AGREE 99/99 and current T4C PASS. Verified TRXs: TestResults/phase-zero-extension-criteria-20261204T010858.json.)
- [x] Worker timeout or crash removes its contribution while playback and navigation remain usable. Diagnostics identify plugin/version, and recovery startup disables plugins. (evidence: The actual crash and timeout paths detach the contribution and preserve playback and navigation. Redacted diagnostics identify the failed plugin version and its correlation. The recovery startup suppresses workers before any restart attempt and preserves registrations for later normal startup. Native Linux and Windows tests, prior independent Task 2 AGREE 99/99 and current T4C PASS. Verified TRXs: TestResults/phase-zero-extension-criteria-20261204T010858.json.)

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
- [x] Contextual key mappings identify conflicts. Opt-in system playback shortcuts report OS denial and leave in-app mappings usable. (evidence: The production Settings control identifies the winning binding and displays registration denial while retaining the in-app mapping. Contextual actions route by focus, dialog and workspace. Windows User32 rejects duplicate ownership until release. The production Linux Portal adapter verifies authorization and revocation over private D-Bus, and an unavailable portal leaves local bindings usable. Native Linux and Windows tests, prior independent Task 4 AGREE 99/99 and current T5A PASS. Verified TRXs: TestResults/phase-zero-shortcuts-20261204T012606.json.)
- [ ] Appearance offers Minimal, Normal and Spacious UI whitespace on this desktop. Normal preserves the default spacing for existing and new catalogs. Applying a choice updates the spacing of the desktop UI, including open screens and dialogs, and retains it after restart. The setting works with or without a connected host. A failed save leaves the last applied spacing visible and presents a recoverable error.
- [ ] The Settings workspace follows Windows 11 and Windows App SDK settings patterns. Users navigate the existing categories and read related options in one scrolling column of grouped settings cards. At narrow widths, users can reach the same categories and settings without clipped controls. Existing settings actions stay available according to their current connection and permission rules.

## FR-STARTUP-001 Open a branded desktop and discover local music

Standard desktop startup presents Beets Man branding, readable setup and the current local music catalog.
Scope: layer-1..layer-1
**Acceptance Criteria:**
- [ ] Desktop launch uses Beets Man icons, shows a branded startup view with a clickable repository URL, and proceeds to setup, repair or the workspace when startup completes.
- [x] Standalone startup indexes supported audio from the configured Music folder into the local catalog; restart preserves track IDs and existing data, and scanning never modifies the media. (evidence: The real standalone composition indexed tagged audio from the configured folder, excluded nonmedia, retained its catalog revision and track ID on restart, and preserved the media bytes. Four standalone index fixture cases also passed, including the negative controls. Exact native Linux and Windows TRXs and independent technical finding T1C in desktop-ui-review-20261203T184334: TestResults/local-catalog-criteria-acceptance-20261204T002746.json.)
- [ ] Setup buttons are readable in normal, hovered and pressed states in light and dark desktop themes.

## FR-TRACKVERSION-001 Choose album-aware preferred and alternate recordings

Choose album-aware preferred and alternate recordings.
Scope: observations+
**Acceptance Criteria:**
- [ ] Alternate encodings and studio, live and karaoke recordings remain distinct native records. A user-confirmed preference survives restart and remains saved when its file is unavailable.
- [ ] Explicit Play this version wins. Automatic selection prioritizes the current album file under the active mode before the globally preferred eligible version. Missing files or alternatives have visible fallback.
- [ ] Concert, Studio, and Karaoke resolve only verified recording classifications. Disabling a mode restores normal selection and repeated occurrences retain their order and IDs.

## FR-UNATTENDED-001 Run default Windows unit and integration gates unattended

Run default Windows unit and integration gates unattended.
Scope: observations+
**Acceptance Criteria:**
- [ ] Default Windows unit and integration gates finish unattended without a Firewall or elevation prompt.
- [ ] The prepared opt-in network lane still validates discovery and listeners, and test code leaves firewall configuration unchanged.

