# Technical Requirements (QBrain.AI)

## TR-BEETS-ARCH-001

**Manage the host music library architecture** — Authenticated host service, serialized journaled beets adapter, catalog reconciliation
**Covered by:** FR: FR-BEETS-001; TEST: TEST-BEETS-001, TEST-BEETS-002
**Status:** pending
Scope: layer-1+

## TR-CLI-ARCH-001

**Use an external playback strategy architecture** — Versioned YAML, direct process arguments, per-command and session strategies
**Covered by:** FR: FR-CLI-001; TEST: TEST-CLI-001, TEST-CLI-002
**Status:** pending
Scope: layer-1+

## TR-CONFIG-ARCH-001

**Configure this desktop architecture** — Typed JSON bootstrap, platform path resolver, and filtered ILogger providers
**Covered by:** FR: FR-CONFIG-001; TEST: TEST-CONFIG-001, TEST-CONFIG-002
**Status:** pending
Scope: layer-1+
**Acceptance Criteria:**
- [ ] The first-run Avalonia storage view presents accessible native folder actions beside both selectable paths at wide and compact widths. A successful local selection uses the existing location draft and approval flow. The existing database file picker remains reachable and the fixed configuration path is informational. Keep the scroll track outside the edge shared by the location actions and the footer.

## TR-DESKTOPNAV-ARCH-001

**Capture shortcuts and navigate safely during concurrent reads architecture** — Shortcut capture owns key handling and suppresses application shortcuts. A single cancellable navigation command applies only the latest accepted request on the Avalonia dispatcher and reports recoverable failures through ILogger.
**Covered by:** FR: FR-DESKTOPNAV-001; TEST: TEST-DESKTOPNAV-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [x] Shortcut capture owns key handling and suppresses application shortcuts. A single cancellable navigation command applies only the latest accepted request on the Avalonia dispatcher and reports recoverable failures through ILogger. (evidence: Slice implementation-exit HV AGREE 99/100 at 6b65b6599095affb2e81beed59df06989005d473. Exact criterion and native test readback in .worktrees/beets-implementation/docs/receipts/hv/20261205T024922-beets-man-slice-002-implementation-exit-r09.verdict.md.
Task 1 Round 1 FAIL, candidate 37FF510FD60D336E50F4883A43C1729C610C406C445BABD0DCACDB7FD78ECC93. F01. Shared cancellable slot, dispatcher fence and shortcut capture work. LibraryMusicGrid.cs:293 applies retained rows from another exact selection outside that fence; latest request identity is enforced for completions but not for cache projection. Reviewer Codex-20261216T042855Z-beetsman-task1-independent-hv / req-20261216T042855Z-001-beetsman-task1-implementation-exit. Completed QBrain verdict /mnt/dev/beets-man-slice-003-external/task1-owner-scratch-review/task1-implementation-hv-20261215-r1/qbrain-verdict-checkpoint.md, readback req-20261216T050108Z-575e. Earlier evidence retained.
Independent Legion2 Codex AGREE for 58be1c9c1e6700cfc868110c0c1dbea11e54a668, accuracy 99/100, completeness 100/100, 82 PASS, 0 FAIL, 0 UNKNOWN. Witness: Shortcut ownership, one cancellable latest-wins route, dispatcher, logger and actionable retry. Reviewer QBrain Codex-20261227T085051Z-plugin-session / req-20261227T084739Z-beetsman-58be1c9-hv. Verdict /mnt/Data/agent-work/beets-man-task1-3-qualification-20261226T175018/provider-settings-successor/xml-traceability-followup/hv-legion2/verdict.txt.)

## TR-DESKTOPSTYLE-ARCH-001

**Apply shared theme resources to alternating desktop rows** — Use shared theme-aware row styling for Avalonia grids, lists and custom data-row presentations.
**Covered by:** FR: FR-DESKTOPSTYLE-001; TEST: TEST-DESKTOPSTYLE-001
**Status:** pending
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Both row surfaces use theme resources and update when the theme changes. Theme styling preserves the interaction states of each control.
- [ ] Derive alternation from the displayed row order. Sorting, filtering, grouping, reordering and recycled containers show the correct sequence in views that support those operations.

## TR-DISPATCH-ARCH-001

**Execute a desktop action architecture** — Typed internal CQRS dispatcher, read projections, transaction ownership, and one Avalonia UIThread adapter
**Covered by:** FR: FR-DISPATCH-001; TEST: TEST-DISPATCH-001, TEST-DISPATCH-002
**Status:** pending
Scope: layer-1+

## TR-FILESYNC-ARCH-001

**Mirror media to PCs and Android architecture** — Syncthing REST/events and per-device send-only export trees
**Covered by:** FR: FR-FILESYNC-001; TEST: TEST-FILESYNC-001, TEST-FILESYNC-002
**Status:** pending
Scope: layer-1+

## TR-LIBRARY-ARCH-001

**Browse the music catalog architecture** — Indexed LiteDB read projections and path mapping under the configured local root
**Covered by:** FR: FR-LIBRARY-001; TEST: TEST-LIBRARY-001, TEST-LIBRARY-002, TEST-MUSICGRID-001, TEST-NATIVELIBRARY-001
**Status:** pending
Scope: layer-1..layer-1

## TR-LIBRARY-ARCH-002

**Isolate and publish reviewed library edit batches** — Route every library-changing intent through the same desktop-local batch boundary while its toggle is enabled. Cover scheduled and plugin-originated library writes, keeping files and records separate from the authoritative catalog and active shares until approval. Bind commit approval to an exact reviewed batch revision and publish through the authoritative library change feed.
**Covered by:** FR: FR-LIBRARY-002; TEST: TEST-LIBRARY-003, TEST-LIBRARY-004
**Status:** pending
Scope: layer-1+

## TR-LIBRARY-GRID-001

**Grid presentation and revision-safe rating edits** — Use shared Avalonia column behavior. Group through deterministic paged catalog queries and a local Queue projection. Carry Year through the catalog read model. Route ratings through Toolkit and typed CQRS, library batching and the existing track replication feed. Reuse the nullable catalog rating field and preserve existing rows.
**Covered by:** FR: FR-LIBRARY-003; TEST: TEST-LIBRARY-005
**Status:** pending
Scope: layer-1..layer-1

## TR-LIBRARYREPLICA-ARCH-001

**Reconcile complete writable native beets desktop replicas architecture** — An approved beets API adapter owns metadata-only native item and album creation and replicated writes. Complete enrollment binds explicit library terms. A LiteDB apply journal and stable identity map coordinate durable native readback and checkpoints. No direct SQLite writes or new Python tooling.
**Covered by:** FR: FR-LIBRARYREPLICA-001; TEST: TEST-LIBRARYREPLICA-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [x] An approved beets API adapter owns metadata-only native item and album creation and replicated writes. Complete enrollment binds explicit library terms. A LiteDB apply journal and stable identity map coordinate durable native readback and checkpoints. No direct SQLite writes or new Python tooling. (evidence: Row 15 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)

## TR-MEDIAWORKFLOW-ARCH-001

**Rip CDs, convert local media, and configure metadata sources architecture** — Disposable optical read and FFmpeg worker ports expose discovered capabilities, progress, and failure. The metadata lookup port exposes supported workflows per provider. Nuke packages the Windows MSI with verified FFmpeg setup paths.
**Covered by:** FR: FR-MEDIAWORKFLOW-001; TEST: TEST-MEDIAWORKFLOW-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [ ] Disposable optical read and FFmpeg worker ports expose discovered capabilities, progress, and failure. The metadata lookup port exposes supported workflows per provider. Nuke packages the Windows MSI with verified FFmpeg setup paths.

## TR-MUSICGRID-ARCH-001

**Browse and act on music in one continuous grid architecture** — One Avalonia music-grid control binds the result and commands for Library, Search, playlists, and all Queue surfaces. A stable result identity supports virtual range reads and complete-result selection. The grid has no page cursor or page action.
**Covered by:** FR: FR-LIBRARY-001, FR-MUSICGRID-001; TEST: TEST-LIBRARY-001, TEST-LIBRARY-002, TEST-MUSICGRID-001, TEST-NATIVELIBRARY-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [x] One Avalonia music-grid control binds the result and commands for Library, Search, playlists, and all Queue surfaces. A stable result identity supports virtual range reads and complete-result selection. The grid has no page cursor or page action. (evidence: Task 1 final implementation-exit PASS, AGREE 99/100, candidate 6b65b6599095affb2e81beed59df06989005d473, paired receipts /home/sharpninja/github/beets-man/.worktrees/beets-implementation/docs/receipts/hv/20261205T024922-beets-man-slice-002-implementation-exit-r09, QBrain Codex-20261204T080142Z-plugin-session/req-20261204T210843Z-prompt-1b79. Later Task 2 final AGREE 100/100 expressly reconfirmed F15 NO_REGRESSION with three native owners and 145 occurrences, QBrain Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, paired receipt /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)

## TR-MUSICGRID-ARCH-002

**Project Library breadcrumbs from active navigation** — Use the existing Library navigation state as the source for the breadcrumb trail and existing Toolkit commands to navigate. Keep the breadcrumb presentation in the Library workspace and preserve the shared grid control.
**Covered by:** FR: FR-MUSICGRID-002; TEST: TEST-MUSICGRID-002
**Status:** pending
Scope: layer-1+
**Acceptance Criteria:**
- [ ] The active Library navigation owner projects the ordered trail and navigable ancestor targets. Activation uses the existing scoped navigation command and its latest-request rules. The shared grid keeps its existing result and range interfaces.

## TR-MUSICVIDEO-ARCH-001

**Play a matching YouTube video in the Now Playing extension architecture** — The opt-in extension uses the supported embedded player. A selection token binds results to the active occurrence and an audio handoff allows one active source.
**Covered by:** FR: FR-MUSICVIDEO-001; TEST: TEST-MUSICVIDEO-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [ ] The opt-in extension uses the supported embedded player. A selection token binds results to the active occurrence and an audio handoff allows one active source.

## TR-NATIVELIBRARY-ARCH-001

**Open and manage a native beets library architecture** — A shared typed beets port uses a supported API and native commands. The native database owns track, album, artist, and tag state. LiteDB holds only app state and references. Startup validates native configuration before activation and ordinary writes honor it.
**Covered by:** FR: FR-LIBRARY-001, FR-NATIVELIBRARY-001; TEST: TEST-LIBRARY-001, TEST-LIBRARY-002, TEST-MUSICGRID-001, TEST-NATIVELIBRARY-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [x] A shared typed beets port uses a supported API and native commands. The native database owns track, album, artist, and tag state. LiteDB holds only app state and references. Startup validates native configuration before activation and ordinary writes honor it. (evidence: Row 13 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.
Round 3 T3-06 FAIL for Task 3 on E7EC796BA4B6BC9E317440E438EDB1DA8845FDC865D775CCCAF79FED9E344155. Product behavior derived from sealed source. Evidence: DirectPeerCatalogDispatcher.cs:54-81, DirectNativeCatalogViews.cs:23-44 and :132-140, NativeWorkspaceCatalog.cs:21-29, LiteDbDirectNativeCatalog.cs:14-66, LibraryBatchViewModel.cs:50, 68-70, 94-96, 114-129. Required verification: Enter through the production Direct dispatcher with a genuinely enrolled exact replica and a sealed mixed batch stopped by retryable preflight. Reopen the desktop composition and hold a real retryable stock read lock. Open the same mode/review and Revert the exact version before native entry. Assert zero transport and publication calls, unchanged stock and audio, only exact private state and eligible copies released, stable child receipts, and foreign/stale/cancelled and post-entry requests fenced. Independent reviewer Codex-20261215T234534Z-plugin-session / req-20261215T233904Z-001-beetsman-task3-implementation-exit, pairing SHA256 50978E51E4B5DDA30507D1EF7FE16E84443153FA78190DE62B87D009321C8055.
TR-NATIVELIBRARY-ARCH-001#ac-contract Task 3 implementation exit AGREE 100/100, eight PASS, zero FAIL and UNKNOWN. Candidate 9BC80AF9E3A85274F196B9F7865A00B8CFD5F815B3A99E043C44F932DAFA9C5F. Original reviewer Codex-20261216T015450Z-beetsman-r4-independent/req-20261216T015450Z-001-beetsman-task3-implementation-exit. Canonical SHA256 D097EC4E0A1E26EBE0948E5A5F4E250C74A29404A6F8B5609AF9DD940117EA65. Request SHA256 1A2EFE03AC0EE44574BF999F92FAB1DF0C8C31BB7D60B3CB618C9957D78EE615. Exact qualifying Nuke gate task3-implementation-exit-09, 4002 passed.)

## TR-PEERSYNC-ARCH-001

**Direct peer identity, agreement and replication** — Provide application-owned typed CQRS handlers and a versioned direct transport. Bind TLS identities, reciprocal decisions and revocations to the exact proposal and scope. Persist separate local library bindings, verified snapshots, scoped operations, receipts, conflicts, checkpoints and audio journals in desktop-owned repositories. Admit incoming effects only under the current agreement and preserve transaction and file recovery across restarts.
**Covered by:** FR: FR-PEERSYNC-001; TEST: TEST-PEERSYNC-001
**Status:** pending
Scope: layer-1..layer-1
**Acceptance Criteria:**
- [x] Discovery remains separate from authority. Record effects, conflict receipts and checkpoints share the local database transaction. Audio uses verified staging and a recoverable publish journal under a validated receiving root. No peer opens the other desktop database. (evidence: Phase 0 exit HV AGREE 99/98. Findings T61, T64B, T64C, T64D. Real scoped local repositories verify isolated receiving ownership, shared transaction boundaries and exact staged audio. Verdict: docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.json. Full QBrain verdict turn req-20261204T184530Z-prompt-ab6e.)

## TR-PLAYBACKPROFILE-ARCH-001

**Configure track playback and edit native metadata in Track Details architecture** — Store gain, timing, EQ and assignments by native library identity. Evaluate selected local playback settings outside the real-time callback. App-stream output capabilities and native tag writes are separate from playback-state persistence.
**Covered by:** FR: FR-PLAYBACKPROFILE-001; TEST: TEST-PLAYBACKPROFILE-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [ ] Store gain, timing, EQ and assignments by native library identity. Evaluate selected local playback settings outside the real-time callback. App-stream output capabilities and native tag writes are separate from playback-state persistence.
- [ ] Use the exact prepared track policy and an identity-checked audio clock. Promote a naturally completed incoming occurrence and persist it before starting its following occurrence. Ignore premature or failed transport receipts as end-of-stream evidence.
- [ ] Serialize player transport and automatic fade progression. After repairing the checkpoint for an exhausted successor, explicit Stop clears its pending automatic continuation before later polls can act on it.

## TR-PLAYER-ARCH-001

**Play and mix music architecture** — SoundFlow, MiniAudio, FFmpeg, independent deck state, and one playback session
**Covered by:** FR: FR-PLAYER-001; TEST: TEST-PLAYER-001, TEST-PLAYER-002
**Status:** pending
Scope: layer-1+

## TR-PLAYQUEUE-ARCH-001

**Play checked occurrences in Album, Playlist and Queue modes architecture** — Use the shared music grid and one live queue session. Persist album and disc checks by source identity and queue checks by occurrence. Playlist checks are transient within the current load.
**Covered by:** FR: FR-PLAYQUEUE-001; TEST: TEST-PLAYQUEUE-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [ ] Use the shared music grid and one live queue session. Persist album and disc checks by source identity and queue checks by occurrence. Playlist checks are transient within the current load.
- [ ] Restore the optical checkpoint by its layout after a native catalog switch, independently of a foreign retained Manual queue. Preserve the Manual catalog fence and the checkpoint revision for the original desktop session.

## TR-PLUGINS-ARCH-001

**Install and run extensions architecture** — Versioned worker IPC, declarative host rendering, local trust, ILoggerFactory SDK
**Covered by:** FR: FR-PLUGINS-001; TEST: TEST-PLUGINS-001, TEST-PLUGINS-002
**Status:** pending
Scope: layer-1+

## TR-RECORDS-ARCH-001

**Sync catalog, listening records and defaults architecture** — Host and local LiteDB, consistent snapshots, cursor checkpoints, and durable notification delivery
**Covered by:** FR: FR-RECORDS-001; TEST: TEST-RECORDS-001, TEST-RECORDS-002
**Status:** pending
Scope: layer-1+
**Acceptance Criteria:**
- [x] The desktop and host use separate LiteDB files behind typed repository adapters. Each write transaction atomically commits the related records, operation receipts, and applicable revision or delivery state. (evidence: Row 17 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)
- [x] The C4 workspace defines the desktop and host LiteDB collections, their document keys and fields, and their logical relationships. The entity views match the repository collection inventory. (evidence: Row 18 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)

## TR-SETTINGS-ARCH-001

**Set shared and local preferences architecture** — Typed, versioned registry and revisioned host settings with device-local storage
**Covered by:** FR: FR-SETTINGS-001; TEST: TEST-SETTINGS-001, TEST-SETTINGS-002
**Status:** pending
Scope: layer-1+
**Acceptance Criteria:**
- [x] Resolve a validated desktop-local whitespace preference through the typed preference CQRS contracts and existing local preference repository. Bind the accepted value to shared Avalonia spacing resources before mounting the configured desktop and on successful Toolkit Apply or Reset. Use effective font size and padding for grid minimums, preserving wrapping and usable control and resize targets. Preserve existing preference records and host defaults. (evidence: Row 19 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)
- [x] The Avalonia Settings workspace uses reusable adaptive navigation, settings cards and one-level expanders for existing subordinate options. Keyboard focus, automation names, theme, whitespace and logical busy feedback work in both sizes. Bind the existing CommunityToolkit.Mvvm commands and CQRS contracts, keeping current settings persistence and local versus shared behavior. (evidence: Row 20 PASS. Task 2 implementation-exit AGREE 100/100, verified on candidate 8FD86CFDD3DAF6C303855B491D2F4C8B74990D2F12C36810B59B2B9678C1D472. QBrain verdict Codex-20261212T161955Z-plugin-session/req-20261212T161919Z-beetsman-task-2-round-two-review, final readback req-20261212T164338Z-00d8. Full verdict and paired byte receipts: /mnt/dev/beets-man-slice-003-external/task2-review-receipts/independent-review-round-two/qbrain-verdict-pairing.json.)
- [ ] The Avalonia Settings layout provides a stretching editor area that spans the card when stacked. Editable path rows reserve space for a field-specific accessible browse action and pass the selection from the matching platform picker to the associated editor. Settings excludes display-only entries. Size wide editor rows to the rendered label with a normal control gap and give the rest of the row to the editor. Bound long labels so they can wrap.
- [ ] Use consistent right alignment for Settings action slots and keep their right edges aligned to the inner row boundary in both the column and stacked layouts. Stretch text editors to the same boundary and retain usable controls at compact widths. Align the visible Fluent switch content inside its existing hit target, and account for the card padding and border when aligning a footer.

## TR-STARTUP-DESKTOP-001

**Desktop startup branding and standalone index** — Use packaged desktop icon assets, keep the startup view until the next screen is ready, and index read-only media into the standalone LiteDB projection.
**Covered by:** FR: FR-STARTUP-001; TEST: TEST-STARTUP-001
**Status:** pending
Scope: layer-1..layer-1

## TR-TRACKVERSION-ARCH-001

**Choose album-aware preferred and alternate recordings architecture** — Store only confirmed relationships and preferences against distinct native records. Resolve exact playback from occurrence context, verified classification and local availability. Preserve album membership and ordering.
**Covered by:** FR: FR-TRACKVERSION-001; TEST: TEST-TRACKVERSION-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [ ] Store only confirmed relationships and preferences against distinct native records. Resolve exact playback from occurrence context, verified classification and local availability. Preserve album membership and ordering.

## TR-UNATTENDED-ARCH-001

**Run default Windows unit and integration gates unattended architecture** — Nuke excludes NetworkIntegration from default lanes unless BEETSMAN_TEST_NETWORK=1. The lab prepares firewall access outside tests and runs the multicast and listener lane explicitly.
**Covered by:** FR: FR-UNATTENDED-001; TEST: TEST-UNATTENDED-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [x] Nuke excludes NetworkIntegration from default lanes unless BEETSMAN_TEST_NETWORK=1. The lab prepares firewall access outside tests and runs the multicast and listener lane explicitly. (evidence: Slice implementation-exit HV AGREE 99/100 at 6b65b6599095affb2e81beed59df06989005d473. Exact criterion and native test readback in .worktrees/beets-implementation/docs/receipts/hv/20261205T024922-beets-man-slice-002-implementation-exit-r09.verdict.md.)

