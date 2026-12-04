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
**Covered by:** FR: FR-LIBRARY-001; TEST: TEST-LIBRARY-001, TEST-LIBRARY-002
**Status:** pending
Scope: layer-1+

## TR-LIBRARY-ARCH-002

**Isolate and publish reviewed library edit batches** — Route every library-changing intent through the same desktop-local batch boundary while its toggle is enabled. Cover scheduled and plugin-originated library writes, keeping files and records separate from the authoritative catalog and active shares until approval. Bind commit approval to an exact reviewed batch revision and publish through the authoritative library change feed.
**Covered by:** FR: FR-LIBRARY-002; TEST: TEST-LIBRARY-003, TEST-LIBRARY-004
**Status:** pending
Scope: layer-1+

## TR-LIBRARY-GRID-001

**Grid presentation and revision-safe rating edits** — Use shared Avalonia column behavior. Group through deterministic paged catalog queries and a local Queue projection. Carry Year through the catalog read model. Route ratings through Toolkit and typed CQRS, library batching and the existing track replication feed. Reuse the nullable catalog rating field and preserve existing rows.
**Covered by:** FR: FR-LIBRARY-003; TEST: TEST-LIBRARY-005
**Status:** pending
Scope: layer-1+

## TR-PEERSYNC-ARCH-001

**Direct peer identity, agreement and replication** — Provide application-owned typed CQRS handlers and a versioned direct transport. Bind TLS identities, reciprocal decisions and revocations to the exact proposal and scope. Persist separate local library bindings, verified snapshots, scoped operations, receipts, conflicts, checkpoints and audio journals in desktop-owned repositories. Admit incoming effects only under the current agreement and preserve transaction and file recovery across restarts.
**Covered by:** FR: FR-PEERSYNC-001; TEST: TEST-PEERSYNC-001
**Status:** pending
Scope: layer-1+
**Acceptance Criteria:**
- [ ] Discovery remains separate from authority. Record effects, conflict receipts and checkpoints share the local database transaction. Audio uses verified staging and a recoverable publish journal under a validated receiving root. No peer opens the other desktop database.

## TR-PLAYER-ARCH-001

**Play and mix music architecture** — SoundFlow, MiniAudio, FFmpeg, independent deck state, and one playback session
**Covered by:** FR: FR-PLAYER-001; TEST: TEST-PLAYER-001, TEST-PLAYER-002
**Status:** pending
Scope: layer-1+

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
- [ ] Resolve a validated desktop-local whitespace preference through the typed preference CQRS contracts and existing local preference repository. Bind the accepted value to shared Avalonia spacing resources before mounting the configured desktop and on successful Toolkit Apply or Reset. Use effective font size and padding for grid minimums, preserving wrapping and usable control and resize targets. Preserve existing preference records and host defaults.
- [ ] The Avalonia Settings workspace uses reusable adaptive navigation, settings cards and one-level expanders for existing subordinate options. Keyboard focus, automation names, theme, whitespace and logical busy feedback work in both sizes. Bind the existing CommunityToolkit.Mvvm commands and CQRS contracts, keeping current settings persistence and local versus shared behavior.

## TR-STARTUP-DESKTOP-001

**Desktop startup branding and standalone index** — Use packaged desktop icon assets, keep the startup view until the next screen is ready, and index read-only media into the standalone LiteDB projection.
**Covered by:** FR: FR-STARTUP-001; TEST: TEST-STARTUP-001
**Status:** pending
Scope: layer-1+

