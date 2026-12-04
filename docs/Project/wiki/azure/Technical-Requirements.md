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

## TR-DESKTOPNAV-ARCH-001

**Capture shortcuts and navigate safely during concurrent reads architecture** — Shortcut capture owns key handling and suppresses application shortcuts. A single cancellable navigation command applies only the latest accepted request on the Avalonia dispatcher and reports recoverable failures through ILogger.
**Covered by:** FR: FR-DESKTOPNAV-001; TEST: TEST-DESKTOPNAV-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [ ] Shortcut capture owns key handling and suppresses application shortcuts. A single cancellable navigation command applies only the latest accepted request on the Avalonia dispatcher and reports recoverable failures through ILogger.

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
- [ ] An approved beets API adapter owns metadata-only native item and album creation and replicated writes. Complete enrollment binds explicit library terms. A LiteDB apply journal and stable identity map coordinate durable native readback and checkpoints. No direct SQLite writes or new Python tooling.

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
- [ ] One Avalonia music-grid control binds the result and commands for Library, Search, playlists, and all Queue surfaces. A stable result identity supports virtual range reads and complete-result selection. The grid has no page cursor or page action.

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
- [ ] A shared typed beets port uses a supported API and native commands. The native database owns track, album, artist, and tag state. LiteDB holds only app state and references. Startup validates native configuration before activation and ordinary writes honor it.

## TR-PEERSYNC-ARCH-001

**Direct peer identity, agreement and replication** — Provide application-owned typed CQRS handlers and a versioned direct transport. Bind TLS identities, reciprocal decisions and revocations to the exact proposal and scope. Persist separate local library bindings, verified snapshots, scoped operations, receipts, conflicts, checkpoints and audio journals in desktop-owned repositories. Admit incoming effects only under the current agreement and preserve transaction and file recovery across restarts.
**Covered by:** FR: FR-PEERSYNC-001; TEST: TEST-PEERSYNC-001
**Status:** pending
Scope: layer-1..layer-1
**Acceptance Criteria:**
- [ ] Discovery remains separate from authority. Record effects, conflict receipts and checkpoints share the local database transaction. Audio uses verified staging and a recoverable publish journal under a validated receiving root. No peer opens the other desktop database.

## TR-PLAYBACKPROFILE-ARCH-001

**Configure track playback and edit native metadata in Track Details architecture** — Store gain, timing, EQ and assignments by native library identity. Evaluate selected local playback settings outside the real-time callback. App-stream output capabilities and native tag writes are separate from playback-state persistence.
**Covered by:** FR: FR-PLAYBACKPROFILE-001; TEST: TEST-PLAYBACKPROFILE-001
**Status:** pending
Scope: observations+
**Acceptance Criteria:**
- [ ] Store gain, timing, EQ and assignments by native library identity. Evaluate selected local playback settings outside the real-time callback. App-stream output capabilities and native tag writes are separate from playback-state persistence.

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
- [ ] The desktop and host use separate LiteDB files behind typed repository adapters. Each write transaction atomically commits the related records, operation receipts, and applicable revision or delivery state.
- [ ] The C4 workspace defines the desktop and host LiteDB collections, their document keys and fields, and their logical relationships. The entity views match the repository collection inventory.

## TR-SETTINGS-ARCH-001

**Set shared and local preferences architecture** — Typed, versioned registry and revisioned host settings with device-local storage
**Covered by:** FR: FR-SETTINGS-001; TEST: TEST-SETTINGS-001, TEST-SETTINGS-002
**Status:** pending
Scope: layer-1+
**Acceptance Criteria:**
- [x] Resolve a validated desktop-local whitespace preference through the typed preference CQRS contracts and existing local preference repository. Bind the accepted value to shared Avalonia spacing resources before mounting the configured desktop and on successful Toolkit Apply or Reset. Use effective font size and padding for grid minimums, preserving wrapping and usable control and resize targets. Preserve existing preference records and host defaults. (evidence: Frozen Phase 0 b57bb02 passed. Independent findings T51,U01,T5A in docs/receipts/hv/20261204T123826-beets-man-phase-zero-exit-r01.verdict.md and docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.md. Full verdict in QBrain req-20261204T184530Z-prompt-ab6e.)
- [x] The Avalonia Settings workspace uses reusable adaptive navigation, settings cards and one-level expanders for existing subordinate options. Keyboard focus, automation names, theme, whitespace and logical busy feedback work in both sizes. Bind the existing CommunityToolkit.Mvvm commands and CQRS contracts, keeping current settings persistence and local versus shared behavior. (evidence: Frozen Phase 0 b57bb02 passed. Independent findings F03C,T5A in docs/receipts/hv/20261204T123826-beets-man-phase-zero-exit-r01.verdict.md and docs/receipts/hv/20261204T131149-beets-man-phase-zero-exit-r02.verdict.md. Full verdict in QBrain req-20261204T184530Z-prompt-ab6e.)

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
- [ ] Nuke excludes NetworkIntegration from default lanes unless BEETSMAN_TEST_NETWORK=1. The lab prepares firewall access outside tests and runs the multicast and listener lane explicitly.

