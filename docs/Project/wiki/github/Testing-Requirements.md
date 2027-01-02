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

**Acceptance Criteria:**
- [x] The Windows/Linux integration case Switch_MatchesContract revises profile metadata and reads back the unchanged configured startup timeout. An earlier proposal is rejected as stale before a worker starts. A freshly approved switch retains the existing queue and still waits for explicit Play. (evidence: Independent Legion2 Codex AGREE for 58be1c9c1e6700cfc868110c0c1dbea11e54a668, accuracy 99/100, completeness 100/100, 82 PASS, 0 FAIL, 0 UNKNOWN. Witness: Unchanged Timeout reads back, stale conflict leaves no worker start, fresh approval retains exact queue occurrence in Stopped until Play. Each final host contains the same 15 CLI cases. Reviewer QBrain Codex-20261227T085051Z-plugin-session / req-20261227T084739Z-beetsman-58be1c9-hv. Verdict /mnt/Data/agent-work/beets-man-task1-3-qualification-20261226T175018/provider-settings-successor/xml-traceability-followup/hv-legion2/verdict.txt.)
- [ ] Run the CLI playback child-process lifecycle cases on Windows and Linux without competing test collections. Retain the production timeout, prove ordinary Play and explicit replacement Play succeed, and preserve separate negative controls for timeout, exit, malformed output, and cancellation. If a healthy Play returns a failure, record its actual outcome and error code.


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

**Acceptance Criteria:**
- [ ] Prove positive and negative controls for first-run picker visibility, wide and compact placement, the correct picker kind and target, draft selection and cancellation, and the existing explicit approval for a nonexistent database. Bind the same assertions to the first-run UI and replay on Omarchy and Legion2. At wide and compact sizes, reject a picker whose right edge enters the scrollbar area.


## TEST-DESKTOPNAV

### TEST-DESKTOPNAV-001

FR-DESKTOPNAV-001#ac-discoverable-assignment -> ShortcutCaptureOwnsInput. Settings offers a visible Assign action for the selected shortcut row, brings focus into capture, and supports save and cancel.
FR-DESKTOPNAV-001#ac-capture-owns-keys -> ShortcutCaptureOwnsInput. Ordinary and modified application shortcuts are suspended during capture and resume afterward. Cancel, conflict, or OS denial preserves accepted mappings.
FR-DESKTOPNAV-001#ac-latest-navigation -> RapidNavigationKeepsLatestResult. Rapid navigation, late reads, and recoverable query failures keep the process running and preserve the latest requested view. Failures appear in the scoped feedback and ILogger.

**Acceptance Criteria:**
- [x] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result. (evidence: Slice implementation-exit HV AGREE 99/100 at 6b65b6599095affb2e81beed59df06989005d473. Exact criterion and native test readback in .worktrees/beets-implementation/docs/receipts/hv/20261205T024922-beets-man-slice-002-implementation-exit-r09.verdict.md.
Task 1 Round 1 FAIL, candidate 37FF510FD60D336E50F4883A43C1729C610C406C445BABD0DCACDB7FD78ECC93. F02. DU mock and DI/NM mounted cases distinguish flat/Artist/Album modes and stale completions. DesktopNavigationContractMockTests:61-96 and DesktopNavigationBindingTests:98-115 never distinguish two ArtistId or AlbumId values within one destination; single-entity playback drill-down is not an equivalent sibling binding. Reviewer Codex-20261216T042855Z-beetsman-task1-independent-hv / req-20261216T042855Z-001-beetsman-task1-implementation-exit. Completed QBrain verdict /mnt/dev/beets-man-slice-003-external/task1-owner-scratch-review/task1-implementation-hv-20261215-r1/qbrain-verdict-checkpoint.md, readback req-20261216T050108Z-575e. Earlier evidence retained.
Independent Legion2 Codex AGREE for 58be1c9c1e6700cfc868110c0c1dbea11e54a668, accuracy 99/100, completeness 100/100, 82 PASS, 0 FAIL, 0 UNKNOWN. Witness: Prior discriminating mock and matching real bindings, with final native navigation 11/11 per host. Reviewer QBrain Codex-20261227T085051Z-plugin-session / req-20261227T084739Z-beetsman-58be1c9-hv. Verdict /mnt/Data/agent-work/beets-man-task1-3-qualification-20261226T175018/provider-settings-successor/xml-traceability-followup/hv-legion2/verdict.txt.)


## TEST-DESKTOPSTYLE

### TEST-DESKTOPSTYLE-001

Verify alternating surfaces on the actual grids and lists on Windows and Linux.

**Acceptance Criteria:**
- [ ] Inventory each grid and list presentation, including custom rows. Verify visible alternation and interaction states in light and dark themes, and prove that a missing or fixed-theme alternation is detected.
- [ ] Verify wide and compact layouts and show that the visible sequence remains correct after scrolling and applicable changes to order or grouping.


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

**Acceptance Criteria:**
- [x] With the registered host unavailable, selecting a downloaded track by itself or alongside a pending track starts only the downloaded item. The Now Playing view visibly shows that item title and retains available volume controls and audible local playback. The rendered title is independently observed after layout. (evidence: Accepted independent Task 5 implementation exit AGREE 100/100 overall, 29 PASS, zero FAIL/UNKNOWN, and 100/100 Task 5, 21 PASS, zero FAIL/UNKNOWN. Candidate aeafc7a1a21ae5824f4cde4cbdad9644c0bf6c7a. Reviewer Codex-20261229T053222Z-beetsman-task5-hv-aeafc7a / req-20261229T053222Z-beetsman-task5-hv-aeafc7a. Artifact /mnt/Data/agent-work/beets-task5-track-details-20261227T071331/follow-on.playback-accepted-implementation.json.)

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
- [x] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result. (evidence: Row 16 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.
Reopened after Windows native execution returned Conflict for a verified imported file. The pinned native probe confirmed the file kept its bytes and volume/index and acquired the reviewed predecessor creation time on publication. Four exact bound cases failed. Report /mnt/dev/beets-man-slice-003-external/task1-windows-prebuilt-verification/task1-windows-20261216-gate06/verified-prefix-desktop-integration-diagnostic.trx SHA-256 A06E4B7770935B0EA92D1160F9E919CCD87DB22E1980496033554EFDA0E02A90. Native file witness /mnt/dev/beets-man-slice-003-external/task1-windows-prebuilt-verification/task1-windows-20261216-gate06/task1-replica-rename-02.json SHA-256 39BD50AC3C9BB75F2D16C70B690FF61A2AC2C3C7E20A49A8F50BE9C2E0EAA146. Historical acceptance evidence is retained. The corrected replay and independent review are pending.
Independent Legion2 Codex AGREE for 58be1c9c1e6700cfc868110c0c1dbea11e54a668, accuracy 99/100, completeness 100/100, 82 PASS, 0 FAIL, 0 UNKNOWN. Witness: Discriminating original and approved corrective mock evidence, paired final Direct and registered binding. Reviewer QBrain Codex-20261227T085051Z-plugin-session / req-20261227T084739Z-beetsman-58be1c9-hv. Verdict /mnt/Data/agent-work/beets-man-task1-3-qualification-20261226T175018/provider-settings-successor/xml-traceability-followup/hv-legion2/verdict.txt.)


## TEST-MEDIAWORKFLOW

### TEST-MEDIAWORKFLOW-001

FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc -> RipDiscWithReviewedCompilationTags. Windows and Linux rip physical audio CDs, identify disc metadata, and write track number, title, track artist, album, and album artist before native beets import. Partial and ambiguous matches require review and preserve compilation artists.
FR-MEDIAWORKFLOW-001#ac-runtime-capabilities -> MediaCapabilitiesRejectInvalidSettings. The actual FFmpeg executable determines compatible formats, encoders, and quality settings. Missing or unsupported encoders are explained before starting.
FR-MEDIAWORKFLOW-001#ac-convert-extract -> TranscodeAndExtractPreservingSourceAndTags. Local audio transcoding and selected video-audio extraction preserve source bytes and supported tags. Compatible extraction offers stream copy. The extraction import toggle defaults on and off preserves the catalog.
FR-MEDIAWORKFLOW-001#ac-explicit-provider -> MetadataProviderIsExplicit. Settings defaults to MusicBrainz and lists configured providers with supported capabilities for CD identification, guided import and Track Details. The chosen provider is visible, and embedded-tags-only uses no network lookups.
FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg -> WixReusesOrProvisionsFfmpeg. A WiX-built Windows MSI preserves usable installed FFmpeg. Windows setup supports vetted bundled and verified download alternatives, and verifies usable encoder discovery after installation.

**Acceptance Criteria:**
- [x] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result. (evidence: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind passed. Task 4 implementation exit AGREE 99/100, 11 PASS, zero FAIL and UNKNOWN. Candidate 4A48F088C50502A5FD93A2A508D3B8B49987B53818429B50EF670F99770EFBBB, reviewer Codex-20261213T151930Z-plugin-session/req-20261213T151930Z-001-task4-round5-implementation-review, live readback req-20261213T154441Z-341a. Nuke 3639 passed, zero failed or skipped. Full pairing /mnt/dev/beets-man-slice-003-external/task4-r5-owner-scratch-review/qbrain-independent-verdict-pairing.json, request SHA256 1930978F85AECCD30146F089C459DDFD2F99EB14CF5393C7AD027C5B9E5B149F, response SHA256 E5C32BCAA20FFFA816F73E1EFEC1EB81B3E811F650747F14AABBA145D2E61E3D.)
- [x] On Windows, when setup rejects a published FFmpeg pair and a temporary filesystem denial interrupts rollback, restore both prior owned files byte-for-byte, return the original rejection, and support successful retry. If the denial persists, retain the prior pair for later recovery and return an actionable setup failure. (evidence: Accepted independent Task 5 implementation exit AGREE 100/100 overall, 29 PASS, zero FAIL/UNKNOWN, and 100/100 Task 5, 21 PASS, zero FAIL/UNKNOWN. Candidate aeafc7a1a21ae5824f4cde4cbdad9644c0bf6c7a. Reviewer Codex-20261229T053222Z-beetsman-task5-hv-aeafc7a / req-20261229T053222Z-beetsman-task5-hv-aeafc7a. Artifact /mnt/Data/agent-work/beets-task5-track-details-20261227T071331/follow-on.playback-accepted-implementation.json.)
- [ ] The mounted Library CD publication cases await the actual run and verified-publication operations with real FFmpeg and read back their exact interrupted or published states. If an assertion, operation or wait fails, release the pending workflow before deleting its isolated state. On Windows retain the original failure when cleanup encounters a transient store or publication lock. Preserve the full and interrupted output, tags, verified staging, and source-byte assertions.
- [ ] Launch the desktop through its normal composition and look up an available audio CD after saving Embedded tags only. The request uses the configured desktop listener and exact disc layout even when the media view has a different owner. Show the unsupported disc identification outcome and observe no metadata network calls. Prove with an independent negative control that submitting the view owner as the listener is rejected. (evidence: Candidate 212573e8c5012c9d1fb0f6b4c765003eb175960f failed the published Omarchy executable replay: /home/sharpninja/.codex/receipts/beets-man/omarchy-native-provider-failure-20261231T004942/provider-cd-observation.json)
- [ ] The mounted Library conversion test joins the actual review and FFmpeg command before checking publication and before disposing its isolated store. On failure or cancellation it settles pending work before cleanup and reports the original failure if cleanup also fails. The verified output, native title, source bytes, and exact history reopen assertions remain required.


## TEST-MUSICGRID

### TEST-MUSICGRID-001

FR-MUSICGRID-001#ac-continuous-scroll -> MusicGridContinuousScroll. Library, Search, playlists, and Queue present a single continuously scrollable result with no page actions. The listener can reach the last matching item beyond the old page limit.
FR-MUSICGRID-001#ac-shared-control -> MusicGridSharedBehaviors. Library, Search, saved and editable playlists, and all Queue layouts use the same grid control for sorting, manual resizing, double-click divider fit to heading and measured values, text wrapping with taller rows, selection, activation, ratings where enabled, and drag or reorder where enabled. Minimum column width follows font and spacing.
FR-MUSICGRID-001#ac-library-navigation-grouping -> MusicGridSharedBehaviors. Library navigation groups the complete filtered result by Artist, Album, Genre, or Year, with missing values under Unknown. The ungrouped Library view remains available. The Library toolbar has no group picker. Queue grouping is independent. Playback and saved playlist order are preserved.
FR-MUSICGRID-001#ac-select-drag-group -> MusicGridSelectsAndDragsCompleteGroup. Clicking a group header selects all its matching members, including unrealized rows. Dragging the header carries those exact rows in display order, preserving repeated occurrences.
FR-MUSICGRID-001#ac-rating -> MusicGridSharedBehaviors. Pointer and keyboard can set a one-to-five-star rating or clear the exact track rating. Accepted values survive restart. A failed or stale change preserves the accepted rating and exposes recovery. Ratings remain distinct from favorites and preserve media bytes.
FR-MUSICGRID-001#ac-rating-batch -> TrackRatingBatch_MatchesContract. Batch mode stages ratings locally for review and revert. A peer sees a rating only after approved commit, and standalone changes remain local.

**Acceptance Criteria:**
- [x] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result. (evidence: Task 1 final implementation-exit PASS, AGREE 99/100, candidate 6b65b6599095affb2e81beed59df06989005d473, paired receipts /home/sharpninja/github/beets-man/.worktrees/beets-implementation/docs/receipts/hv/20261205T024922-beets-man-slice-002-implementation-exit-r09, QBrain Codex-20261204T080142Z-plugin-session/req-20261204T210843Z-prompt-1b79. Later Task 2 final AGREE 100/100 expressly reconfirmed F15 NO_REGRESSION with three native owners and 145 occurrences, QBrain Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, paired receipt /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)

### TEST-MUSICGRID-002

Verify the trail and ancestor navigation with mock-first Toolkit and navigation checks and matching mounted Avalonia checks.

**Acceptance Criteria:**
- [ ] Prove root and grouped Library locations, exact ancestor routing, pointer and keyboard activation, and protection against a late older result. Use discriminating mocks first and bind the same expectations to the production Library workspace. Verify that the grouped result continues to contain tracks.


## TEST-MUSICVIDEO

### TEST-MUSICVIDEO-001

FR-MUSICVIDEO-001#ac-video-choice -> YouTubeVisualizationUsesOneAudioSource. The opt-in extension offers candidate choice and a saved or cleared preferred video for each exact recording, using the supported embedded player with its controls and branding.
FR-MUSICVIDEO-001#ac-single-source-fallback -> YouTubeVisualizationUsesOneAudioSource. Only one audio source plays. Dismissal or failure restores local playback, and unavailable and late results leave the current queue and recording unchanged. The extension does not download or import YouTube media.

**Acceptance Criteria:**
- [ ] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result.
- [ ] A native desktop browser loads a local document, delivers its scoped message through the bridge, and destroys the native adapter after the player surface is removed. The local document makes no provider requests. Bind this check on Linux and Windows.
- [ ] Observe the real SoundFlow mixer before the embed takes ownership, while the embed owns the audio lane, and after the same paused or playing recording resumes. Verify silent local samples before start and during stop, audible restoration only when previously playing, unchanged recording and position, and blocked playback recovery.
- [ ] An enabled extension offers direct reopen of the exact persisted video ID without a fresh metadata search. The same mounted Track Details dialog shows the saved title and None after Clear. A same-title recording or older revision cannot replace that readback. Clearing the preference preserves the paused occurrence and the other recording preference.
- [ ] A replacement preview transfers audio between exact embed attempts while the local mixer stays paused. A blocked replacement retains or restores the original embed identity and saved preference. The old attempt is silent before any replacement can play, and a retired callback does not release the current embed.
- [ ] VideoLookupRepeatsFailureThroughDoneAndReopenBeforeRecovery binds both offline and no-match outcomes. Dismiss the chooser, reopen to the same failure with candidates unavailable, and recover on the next successful lookup. Confirm the same recording, queue occurrence, position, local transport state and zero transport commands during both failures.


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
- [x] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result. (evidence: Row 14 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.
Round 3 T3-07 FAIL for Task 3 on E7EC796BA4B6BC9E317440E438EDB1DA8845FDC865D775CCCAF79FED9E344155. Required production binding missing. Evidence: NativeImportBatchHoldIntegrationTests.PrivateRevert.cs:55-58, 98-112, 129-149, LibraryBatchContracts.cs:14-22, LiteDbLibraryBatchStore.cs:235-241, DirectNativeCatalogViews.cs:50-59 and :93-117. Required verification: Retain the independent mock assertions and negative controls. Bind them through the desktop dispatcher with IsDirectPeer=true and actual direct/{agreement}/{origin} rows. Prove the exact retained review and operation opened through CQRS, zero withdrawals, and rejection for stale scope, cancellation and post-entry. Rerun the approved exact-candidate suite after correction. Independent reviewer Codex-20261215T234534Z-plugin-session / req-20261215T233904Z-001-beetsman-task3-implementation-exit, pairing SHA256 50978E51E4B5DDA30507D1EF7FE16E84443153FA78190DE62B87D009321C8055.
TEST-NATIVELIBRARY-001#ac-mock-then-bind Task 3 implementation exit AGREE 100/100, eight PASS, zero FAIL and UNKNOWN. Candidate 9BC80AF9E3A85274F196B9F7865A00B8CFD5F815B3A99E043C44F932DAFA9C5F. Original reviewer Codex-20261216T015450Z-beetsman-r4-independent/req-20261216T015450Z-001-beetsman-task3-implementation-exit. Canonical SHA256 D097EC4E0A1E26EBE0948E5A5F4E250C74A29404A6F8B5609AF9DD940117EA65. Request SHA256 1A2EFE03AC0EE44574BF999F92FAB1DF0C8C31BB7D60B3CB618C9957D78EE615. Exact qualifying Nuke gate task3-implementation-exit-09, 4002 passed.)


## TEST-PEERSYNC

### TEST-PEERSYNC-001

Use independent green mocks with deliberate negative controls before production code. Bind the same cases and assertions to production, then verify both native desktops on the same LAN without an HTTPS host or Syncthing. Cover the storage atomicity and recoverable audio journal with scoped fault injection.
DirectPeerSyncAcceptanceTests.Discovery_MatchesContract (FR-PEERSYNC-001#ac-discovery): When enabled, Windows and Linux Beets Man desktops on the same local link discover each other directly and distinguish duplicate names. Disappearance and address changes update the candidate list. Advertisements confer no authority to read or write library data.
DirectPeerSyncAcceptanceTests.MutualAgreement_MatchesContract (FR-PEERSYNC-001#ac-mutual-agreement): Both operators verify the two application identities and approve the exact library and record and audio directions before any exchange. Refusing, expiring or editing a proposal, a mismatched or replaced identity, and stale or replayed approval cannot grant access. An agreed identity and scope survive restart. Either operator can revoke the agreement, stopping new effects locally and denying stale sessions or retries once the other peer reconnects.
DirectPeerSyncAcceptanceTests.LibraryBaseline_MatchesContract (FR-PEERSYNC-001#ac-library-baseline): One selected library supplies the initial baseline. The receiving desktop uses an empty catalog or a separate shared catalog and preserves stable record identities. Interrupted transfer resumes, invalid content is rejected, and the verified baseline and its checkpoint become active together without replacing another catalog.
DirectPeerSyncAcceptanceTests.CommittedRecords_MatchesContract (FR-PEERSYNC-001#ac-committed-records): Both desktops exchange committed catalog, ordered playlist, favorite and listening-history changes. Uncommitted batches remain local. Offline changes replay or resume on reconnect without duplicate effects, and acknowledgments follow durable results. Competing edits retain both versions for explicit resolution and both desktops converge after resolution.
DirectPeerSyncAcceptanceTests.MissingAudio_MatchesContract (FR-PEERSYNC-001#ac-missing-audio): When both operators agree to the applicable audio direction, the receiving desktop retrieves only missing approved audio under its chosen local root. Matching content is reused. Interrupted transfers resume, modified bytes and unsafe paths are rejected, and an existing local file survives a failed or conflicting transfer. File removal stays separately reviewed.

**Acceptance Criteria:**
- [x] Every linked FR criterion passes with discriminating mocks and production-bound checks. Native Windows and Linux peers demonstrate discovery, reciprocal approval, shared baseline, offline replay and conflict resolution, approved missing audio, recovery and revocation without a separate host. (evidence: Phase 0 exit HV AGREE 99/98. Findings T62, T64A, T64B, T64C, T64D, U04. Discriminating mocks and the production-bound physical Windows/Linux peer review cover approval, baseline, replay, conflict, audio and revocation. Verdict: docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.json. Full QBrain verdict turn req-20261204T184530Z-prompt-ab6e.)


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
- [ ] NativeAudioCallbackReadsPreparedSamplesOnly binds the approved Task 5 no-I/O callback boundary to actual SoundFlow rendering. Verify that decoding, source reads and source seeks occur outside the render callback. Check normal delivery, a temporarily empty source buffer, seek with pending old samples, and true end of stream. Keep source position and queue occurrence correct during temporary starvation and commit the real end only after queued samples drain. Preserve native AAC pitch and gain on the first ready render following a seek, as exercised by AacMixerPreservesPitchAndRespondsToGain.
- [x] Mounted Track Details Save with revoked Direct tag-write permission retains the native draft and prevents changes to native catalog tags, embedded tags, native revision and publication effects. The independent local playback option commits once and leaves the paused occurrence unchanged. (evidence: MountedTrackDetailsPreservesNativeDraftWhenDirectWriteAuthorizationIsRevoked passed on both LAB-OMARCHY and PAYTON-LEGION2 at 95b7dd491715d36ded64b214d9407e293d37c378, and in the 37-case Omarchy mounted run. Independent Codex AGREE 99/100, req-20261229T175621Z-beetsman-pr10-hv-r3. https://github.com/sharpninja/beets-man/pull/10#pullrequestreview-6549311606)
- [x] Mounted Track Details with a successful native write and rejected stale playback options reloads live options without a write, then commits only the rejected options on the next explicit Save. It clears the option draft, preserves the paused occurrence, and makes exactly one native write over the full interaction. (evidence: MountedReloadThenSaveRetriesOnlyTheRejectedPlaybackOptions passed on both LAB-OMARCHY and PAYTON-LEGION2 at 95b7dd491715d36ded64b214d9407e293d37c378, and in the 37-case Omarchy mounted run. Independent Codex AGREE 99/100, req-20261229T175621Z-beetsman-pr10-hv-r3. https://github.com/sharpninja/beets-man/pull/10#pullrequestreview-6549311606)
- [ ] The mounted shared Track Details case observes the complete populated tag and playback control tree, preserves the rejected native draft and paused occurrence, and applies the independent app option. UI automation retains a bounded snapshot that can carry the populated tree on a native display.
- [ ] SavedShortSuccessorSurvivesDelayedPlaybackPoll and SavedFinalShortSuccessorSurvivesNativeEofBetweenPolls exercise a 120-second offset with a 12-second successor and a poll after natural end. Verify exact occurrence and continuation, with controls for a premature stop and duplicate progression.
- [ ] UnsavedSameAlbumSiblingUsesDefaultThroughDesktopOutput observes a missing prepared offset and the default 116-second start on a 120-second track, after its sibling alone is configured to start at 112 seconds. The mock negative control rejects inherited album timing.
- [ ] StopSuppressesCompletedFadeContinuationAfterCheckpointRetry rejects the first natural-end checkpoint, then acknowledges explicit Stop and observes two later playback polls. Both polls preserve the same stopped occurrence without another start. The no-Stop control repairs the checkpoint and starts the next occurrence exactly once. Use the same assertions against scripted mock receipts and the playback dispatcher.
- [ ] SavedEqProfileSupportsIndependentTrackAssignments binds the mock assertions to the persisted desktop EQ profile store and effective resolver. Assign a single named curve to two recordings in the same owned catalog, reopen both assignments, clear one, and reopen again. Verify album fallback on the cleared track, the sibling and owner still resolve the named curve, and both stored curves are unchanged. Independently hash the distinct source and generated media artifacts before and after.
- [ ] In the mounted Playback Settings page, verify the replacement output and deliver stale failure completions for a different backend, stream, or endpoint. Before any caller refresh, observe the unchanged independent owner and no stale UI publication. A failed proof for the current tuple and request revision produces one automatic Requested-with-advisory publication. Preserve the saved request, EQ and leveling. Negative controls reject a stale publication, a silent owner mutation and a missing current publication.
- [ ] Use the real Windows render-route owner with an initialized RAW client that fails to start on the selected capable endpoint. Ordinary app playback stays on the same mixer. Verify a negative proof for the actual current fallback stream and request revision, no proof for obsolete backend, stream, endpoint or request identities, and Unavailable for an endpoint that does not support RAW. Later verified RAW playback clears the failure and restores Active.
- [ ] Windows ordinary playback never initializes a RAW client to discover capability. If RAW support cannot be established or the selected endpoint has a known crashing RAW audio effect, honor the selected endpoint with ordinary playback and report bypass Unavailable even for a saved On preference. For an eligible endpoint, initialize RAW only when requested and report Active only for the started app stream. Verify mock negative controls, native ordinary playback with the affected Realtek endpoint and persisted On, no new driver crash during the replay, and RAW playback on the eligible Logitech endpoint. Preserve the Windows default during qualification.
- [ ] Windows normal and RAW playback starts through the selected WASAPI endpoint with the application mixer when the default MiniAudio device cannot initialize. Do not open a second device as a prerequisite to an available selected renderer. Exercise the production app stream with the default MiniAudio open forced to fail, verify the selected endpoint starts and emits real frames, and reject any unexpected MiniAudio open in the mock oracle. When the selected Windows default WASAPI renderer fails, retain ordinary MiniAudio fallback where available and report unavailable on a retryable failure.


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
- [ ] After the last checked queue occurrence stops playback, rechecking an earlier occurrence leaves transport stopped. A subsequent explicit Play starts that exact checked occurrence even if the formerly active occurrence was later in queue order. Verify order, stop and start counts, and the restored independent checks on reopen.
- [ ] SameSessionOpticalReopenIgnoresForeignRetainedManualCatalog uses one desktop store and playback session, retains Manual rows from native catalog A, saves Track 02 unchecked, restarts with admitted catalog B, and reopens the same layout in drive two. Verify the exact disc occurrence, unchecked choice, and absence of foreign Manual projections and starts. A different layout begins fully checked.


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

**Acceptance Criteria:**
- [ ] At Task 5 implementation exit, bind the approved desktopProfile, desktopPlaybackPolicy, desktopTrackOptions, desktopAlbumOptions and desktopRecordingRelation projection to the production LiteDB inventory. Verify each collection key, Task 5 fields, compatibility rules and referenced identities. Reject missing or extra collection rows and independently incorrect keys, fields and relationships. Keep the complete desktop and host inventory comparison at integrated validation-exit under the approved migration ledger.
- [ ] At integrated validation-exit, bind Direct native rating publication under FR-MUSICGRID-001#ac-rating-batch to the exact authored operation ID, accepted revision and owning recipient. Reopen the recipient receipt, verify its digest against the original delivery, reject a substituted recipient scope, and prove that favorites and stock media are unchanged.
- [ ] At integrated validation-exit, reopen a received native playlist and the recipient saved recording preference. Play two different occurrences of the same recording against two eligible same-mode choices. Verify order and occurrence IDs, Album match for explicit context and the saved preference for absent context, and the exact file for each output. Reject a dropped Album context and a bypassed saved preference.


## TEST-SETTINGS

### TEST-SETTINGS-001

xUnit v3, FR only. Use fade duration 0 built-in, 4 shared, and 2 local. Drop connectivity, clear the local override, and deny a synthetic global shortcut.
SETTINGSAcceptanceTests.Precedence_MatchesContract (FR-SETTINGS-001#ac-precedence): An explicit local override wins over a shared default, which wins over a built-in default. Clearing the override restores inheritance.
SETTINGSAcceptanceTests.Availability_MatchesContract (FR-SETTINGS-001#ac-availability): Offline operation uses the last valid shared defaults. Invalid values are rejected; credentials, local paths, plugin trust and OS registration stay local.
SETTINGSAcceptanceTests.Shortcuts_MatchesContract (FR-SETTINGS-001#ac-shortcuts): Contextual key mappings identify conflicts. Opt-in system playback shortcuts report OS denial and leave in-app mappings usable.
Run with an independent correct fake and reject a deliberate incorrect outcome for each case. Bind the same cases and assertions to production.

**Acceptance Criteria:**
- [x] WhitespacePreference_MatchesContract proves the three values, Normal fallback for absent and invalid stored values, idempotent application, persistence after reopening, stale or failed write recovery, local reset, and no shared publication in connected and standalone composition. (evidence: Phase 0 exit HV AGREE 99/98. Findings T51, U01, U03. The exact contract AC is identified in the Phase 0 requirement-to-change matrix and covered by the accepted preference and measured native whitespace evidence. Verdict: docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.json. Full QBrain verdict turn req-20261204T184530Z-prompt-ab6e.)

### TEST-SETTINGS-002

Propagate defaults between running desktops and exercise OS-level hotkey registrations and conflicts.

**Acceptance Criteria:**
- [x] WhitespaceLayout_MatchesContract proves the Appearance choices, promotion after Apply, failure and Reset outcomes, ordered spacing on open and newly opened desktop surfaces, restart startup spacing, theme independence, Normal parity, and representative wrapped-grid, font-relative minimum and hit-target behavior in narrow and normal layouts. (evidence: Row 21 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)
- [x] FluentSettingsLayout_MatchesContract verifies category navigation, order, action availability, keyboard focus and unclipped card controls at narrow and wide sizes on Windows and Linux. Verify both themes, existing draft, Apply and reset workflows, and standalone and connected Settings. Run discriminating mock cases before implementation and bind the same observations to the real Settings workspace. The native Metadata Sources journey verifies the actual client size after each requested resize before checking the retained provider draft, keyboard focus and unclipped actions. (evidence: Row 22 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.
Task 1 Round 1 UNKNOWN, candidate 37FF510FD60D336E50F4883A43C1729C610C406C445BABD0DCACDB7FD78ECC93. F05. Historical r09 both native hosts and connected/standalone runs. Current DU FluentSettingsLayoutMockTests, DI standalone FluentSettingsLayoutScreenTests and connected adaptive card checks pass their exercised paths. The named native connected/standalone class is absent and no Windows successor report proves the cross-platform contract. Reviewer Codex-20261216T042855Z-beetsman-task1-independent-hv / req-20261216T042855Z-001-beetsman-task1-implementation-exit. Completed QBrain verdict /mnt/dev/beets-man-slice-003-external/task1-owner-scratch-review/task1-implementation-hv-20261215-r1/qbrain-verdict-checkpoint.md, readback req-20261216T050108Z-575e. Earlier evidence retained.
Independent Legion2 Codex AGREE for 58be1c9c1e6700cfc868110c0c1dbea11e54a668, accuracy 99/100, completeness 100/100, 82 PASS, 0 FAIL, 0 UNKNOWN. Witness: Adaptive native Settings and actual Metadata Sources size, focus, retained draft and unclipped controls on both hosts. Reviewer QBrain Codex-20261227T085051Z-plugin-session / req-20261227T084739Z-beetsman-58be1c9-hv. Verdict /mnt/Data/agent-work/beets-man-task1-3-qualification-20261226T175018/provider-settings-successor/xml-traceability-followup/hv-legion2/verdict.txt.)
- [ ] Use independent positive and negative controls for the Settings width, browse, and display-only entry assertions. In the real Settings UI on Windows and Linux, verify that text boxes stretch at wide and compact widths, that every editable path presents a visible adjacent action with the correct folder or file picker and selection behavior, and that both standalone and connected Settings omit display-only path entries. Measure the leading gap after the actual rendered label as well as the editor right edge. Reject unused label space, overlap, a truncated editor and a compact editor that fails to stretch.
- [ ] Prove the right-edge assertion with aligned, offset and clipped mock observations. In the real Settings workspace, check the action slots and trailing controls in wide and compact layouts, including a control that moves below its description, and verify that each stays within its row. Measure the visible switch content separately from the hit area and compare footer actions to the inner right edge of their Settings cards.
- [ ] Native layout sampling must verify the effective theme and only invoke Apply when a different theme must be selected. An already active theme keeps Apply disabled and still permits the native route checks.
- [ ] Exercise the full Settings layout matrix headlessly with the actual controls and assertions, in both themes and across standalone and connected workspaces. Share one native app launch for the representative compact and wide checks within each native session. In each standalone or connected native ownership session, group Library import override and Metadata Sources against the same app process. Verify fresh-start persistence in headless tests, and record native process identities for the grouped checks.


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
- [x] Using the real reopened native catalog, preference store and playback adapter, confirm the same saved preference ID and revision while its file is physically absent and after it returns. Verify the missing-file disclosure, unchanged queue occurrence, and exact preferred output preparation on return without another preference save. Reject a wrong prepared file even when the recording ID is correct.


## TEST-UNATTENDED

### TEST-UNATTENDED-001

FR-UNATTENDED-001#ac-no-prompt -> UnattendedWindowsTestSelection. Default Windows unit and integration gates finish unattended without a Firewall or elevation prompt.
FR-UNATTENDED-001#ac-explicit-lan-lane -> UnattendedWindowsTestSelection. The prepared opt-in network lane still validates discovery and listeners, and test code leaves firewall configuration unchanged.

**Acceptance Criteria:**
- [x] Every referenced functional criterion has mock-first coverage with negative controls and an equivalent production-bound result. (evidence: Slice implementation-exit HV AGREE 99/100 at 6b65b6599095affb2e81beed59df06989005d473. Exact criterion and native test readback in .worktrees/beets-implementation/docs/receipts/hv/20261205T024922-beets-man-slice-002-implementation-exit-r09.verdict.md.
Task 1 Round 1 UNKNOWN, candidate 37FF510FD60D336E50F4883A43C1729C610C406C445BABD0DCACDB7FD78ECC93. F03/F04. Historical r09 absent/empty/0/true and unprepared-lane negatives plus prepared production success. Current DU UnattendedTestSelectionMockTests and LanTestPrerequisitesTests are green; successor reports lack equivalent production Windows and prepared LAN observations. Reviewer Codex-20261216T042855Z-beetsman-task1-independent-hv / req-20261216T042855Z-001-beetsman-task1-implementation-exit. Completed QBrain verdict /mnt/dev/beets-man-slice-003-external/task1-owner-scratch-review/task1-implementation-hv-20261215-r1/qbrain-verdict-checkpoint.md, readback req-20261216T050108Z-575e. Earlier evidence retained.
Independent Legion2 Codex AGREE for 58be1c9c1e6700cfc868110c0c1dbea11e54a668, accuracy 99/100, completeness 100/100, 82 PASS, 0 FAIL, 0 UNKNOWN. Witness: UnattendedWindowsTestSelection and two independent raw Windows rosters with prompt and firewall evidence. Reviewer QBrain Codex-20261227T085051Z-plugin-session / req-20261227T084739Z-beetsman-58be1c9-hv. Verdict /mnt/Data/agent-work/beets-man-task1-3-qualification-20261226T175018/provider-settings-successor/xml-traceability-followup/hv-legion2/verdict.txt.)
