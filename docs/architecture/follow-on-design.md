# Follow-on target architecture

This target applies to the `observations` requirement layer. The implementation plan defines the order and acceptance tests. The Phase 0 C4 model and its evidence describe the frozen checkpoint. The target C4 model covers the planned containers, components, runtime flows, and document entities. Names in this document are intended interfaces for implementation. [Implementation plan](../plans/PLAN-BEETSMAN-001.yaml) · [Phase 0 C4 model](https://github.com/sharpninja/beets-man/blob/b57bb022da88806f4f9b5a433540e0eabcb9a8ff/docs/architecture/workspace.dsl) · [Target C4 model](follow-on.dsl)

## Shared music grid and desktop actions

One Avalonia `MusicGridControl` owns music rows, virtual scrolling, columns, wrapping, minimum width measurement, sorting gestures, grouping presentation, selection, focus, row activation, stars, and drag and reorder gestures. Library, Search, saved playlists, the playlist editor, and each Queue view supply column descriptors and supported actions through the same binding. Album and disc presentations use the same control. Administrative grids keep their own views. Sync and playlist destinations consume the same music selection contract.

`OpenMusicGrid(query)` establishes a result identity, count, ordered group boundaries, and initial row range. Its query carries the library scope, selection of view, filter, sort and grouping. `ReadMusicGridRange(resultId, start, count)` loads virtualized rows of that result. `ResolveMusicGridSelection(resultId, rowOrGroupIds)` returns the ordered keys for an action across the complete result. Keys identify the native catalog entity and the occurrence when the view represents a playlist or queue. A changed query or invalidated revision replaces the result identity. Older responses and actions on stale results are rejected. The viewport projects the full result as one continuous scrollable view, and the data source has no user-facing next-page or previous-page command.

Grid commands reuse the typed browse, playback, draft, Sync, and rating boundaries. Selection and drag membership are exact even when some rows have not been realized. Moving within one surface keeps focus, selected keys and relevant scroll position. Group layout cannot change the underlying queue or playlist order. A sort click, divider drag, rating action, row activation and group drag each enter only their own typed action. Ratings keep the existing nullable value, expected revision and batch semantics.

The shell owns one active, cancellable Workspace navigation request. The dispatcher projects only matching completion into the control. Shortcut Capture owns both character and modified gestures until it closes, then leaves keyboard dispatch to the active application scope. Recoverable failures use the existing typed outcome and `ILogger` boundary. Nuke's Windows default lanes select no tests tagged `NetworkIntegration`; the dedicated opt-in lane takes its lab prerequisites as inputs.

## Native library and complete replicas

### Catalog access and state ownership

`ResolveNativeLibrary` returns a local profile identity, verified native catalog and configuration paths, music root, effective redacted options and adapter capabilities. Opening an existing catalog is read-only and produces no native writes. The application uses the installed beets program for supported native operations and an approved adapter to the documented Library API for metadata-only creation and replication. Both use the same configured catalog and scope. A legacy folder-index profile requires a native selection. Preserve the original data and stage a reviewed reference-migration mapping for uniquely verified matches. Preserve unmatched app state for later resolution.

The beets database owns tracks, albums, their computed artists and catalog metadata. Each enrolled replica has this writable local database and an approved local media root. An optional separate read-only snapshot supports setup or recovery. LiteDB has these app-owned records:

| Record | Identity and contents |
| --- | --- |
| Native library binding | App profile and library identity, native catalog, configuration and music root, adapter compatibility, and migration decision. |
| Native entity mapping | Shared library and stable entity ID, destination native entity key, and the information required to detect replacement or stale mappings. |
| Replica agreement | Library and peer identities, exact approved terms, revocation and scope version. |
| Outbox and apply journal | Agreement, origin, operation ID, target identity, reviewed base revision, intent digest, state, and durable readback. |
| Receipt and checkpoint | Per-peer accepted operation outcome and position, recorded once native application has been verified. |
| Batch and conflicts | Pending local changes, exact review identity, competing revisions, and accepted resolution intent. |
| App preferences and playback | Playlist and queue occurrences, favorites and history where app-owned, gain, timing, EQ, preferred versions and videos, and queue mode state. |

The catalog state belongs to native beets on both the registered host and each enrolled desktop. The Phase 0 `catalog_artists`, `catalog_albums`, and `catalog_tracks` collections are historical catalog projections. The [follow-on entity definitions](follow-on-litedb-entities.dsl) and [collection inventory](follow-on-litedb-inventory.json) specify the target document keys, fields and relationships, including retained collections and planned native identities, apply outcomes and playback preferences. The four storage views expose those definitions. Task 2 binds its native replica mapper projection at its implementation exit. Integrated native validation binds the full desktop and host inventory after Tasks 5 and 6 deliver their playback collections. [Parity scope and gates](../plans/PLAN-BEETSMAN-001.migration.md#entity-and-audio-boundaries)

| Scope | Entities and ownership | Verification |
| --- | --- | --- |
| Desktop native beets | Native track and album records, computed artist views, and media references. Typed catalog operations and native file effects share the approved scope. | Read the changed native item or album and verify tags, paths or bytes when the operation affects a file. |
| Desktop listener repositories | Ordered playlist occurrences, favorites, listening history, playback profiles, queue, drafts and metadata provider preference. | Read the owning persisted playlist order, favorite revision, or play identity before acknowledging the operation. |
| Desktop replica repositories | Profile binding, native identity mappings, agreements, outbox, apply intent, receipts, conflicts and checkpoints. | Verify scope and identity, recover a lost acknowledgment, and advance checkpoints only after owning-store readback. |
| Registered host native beets | Host-owned native items and albums, configuration, and approved file effects in its own music root. | Verify host scope, native transaction and required file effects before publishing the revision. |
| Registered host record repositories | Authenticated recipient scope, `saved_playlists`, `listening_records`, shared preferences, `operation_receipts`, native-operation journal, conflict outcomes and delivery checkpoints. | Read applicable owning mutations and advance the authenticated feed only after durable outcome. Retain existing registration, replay and delivery responsibilities. |
| Setup and recovery snapshot | Separate read-only projection under the selected library scope. | Verify disposal, enrollment isolation and absence of catalog writes through the snapshot. |

### Host and Direct Sync transport

Reconcile both registered-host and direct paths into the same native adapter contract. Direct discovery uses the current local-link transport and candidate identity. Discovery contributes no authorization. Extend mutual consent and capability negotiation with a versioned complete-replica mode. The scope includes writable native metadata and all audio for the approved library. Use an isolated destination native catalog when the receiving desktop has another library. Require fresh approval for different terms or identity. Revocation disables future reads and effects under the revoked agreement, with previously accepted local files and unrelated catalogs preserved.

Stage a pinned metadata baseline, apply native records, read them back, and make the verified baseline and starting checkpoint available together. Treat catalog readiness and audio completeness as separate signals. Native item and album records can be visible while audio is unavailable. Transfer every missing agreed file using identity, safe relative path, expected size and digest, with resumable progress. A resident file with matching content can be reused. A competing local file remains untouched pending review. Routine synchronization preserves media; physical removal is explicit and separately reviewed.

### Approved beets API adapter boundary

Before native cutover, demonstrate an operator-approved adapter on Windows and Linux that uses the documented beets Library API. `InspectCapabilities` must identify supported beets versions and the ability to read and create native album and item records whose media file is absent. `ApplyNativeChange` takes the library identity, origin and operation ID, approved operation digest, expected native values or revision, and intended native changes. `ReadNativeOutcome` returns assigned native identities and accepted values or a typed stale, unavailable, or conflict outcome. The adapter handles native transactions and exposes enough readback to resolve a lost acknowledgment without a duplicate native item.

Verify the adapter on independent preexisting libraries in both labs. Its API-mediated writes are the prerequisite for metadata-only native records and replica cutover. An unapproved, unavailable, or incompatible adapter leaves the earlier checkpoint usable and the cutover blocked. Direct writes to the beets SQLite schema and new Python tooling are outside this design. [beets Library Database API](https://beets.readthedocs.io/en/stable/dev/library.html)

### Apply and recovery

Before requesting a mutation, retain exact approved intent in the journal. Use native beets and verify required file effects for native records. Use the app-owned listener repository for playlists, favorites and history, and verify the accepted occurrence order or value from that store. Persist the verified outcome and checkpoint before acknowledging either kind. Use the same rule for Direct Sync and the registered host's publication coordinator. After interruption, read the owning state to distinguish an unapplied, applied, or competing change and reuse the same operation identity. Compare external beets changes against the last accepted revision or observed field state before committing an exact preview.

Each LiteDB repository transaction commits its related app-owned records, receipts, and applicable revision or delivery state together. Native beets and file effects have their own commit and readback boundary. The apply journal and verified outcome link those effects by the original operation ID so a crash between stores is recoverable before an acknowledgement.

## Media jobs, metadata, and distribution

Use a typed optical-disc port and an FFmpeg capability and job port. Disc identity, track sectors, assigned metadata, input stream, selected container and encoder, and import choice are part of the reviewed job. The FFmpeg worker uses the resolved executable and verifies its supported combinations. Use case-owned staged output and verify tags and output files before publication or an optional native import. Progress and cancellation run outside the UI dispatcher. Report partial publication explicitly and preserve source bytes. Task 4 owns the common metadata capability, preference and selection contract. It serves CD identification, Task 3 guided import, and Task 5 Track Details. Design and mock each consumer against the common contract. At integrated validation observe the selected provider and required capability across all three consumers. Embedded-tags-only issues zero remote calls. An unsupported provider offers another source or manual tags.

Nuke produces the ReadyToRun app packages and a WiX MSI. Windows setup checks for a usable installed FFmpeg first and can provision a vetted bundled build or a verified download. Pin the setup payload and verify it before installing. The app independently discovers runtime encoder and container capability afterward. Linux keeps the existing ReadyToRun/AppImage build path.

## Playback policy and the shared queue

`GetTrackDetails` resolves one exact native track and its embedded and catalog tags, app options, inherited values and versions. Saving sends native and app changes to their owners with explicit outcomes and preconditions. Occurrence resolution consumes a native track key, album context, confirmed linked versions, active mode and local availability. Capture the resolved file or disc track in the active playback state. Expose why it was chosen and preserve the source queue entry.

Resolve volume gain, crossfade offset, and the selected EQ profile before handing work to the playback path. The callback consumes bounded resolved state and does no I/O or provider lookups. `PlaybackProfilesPersistAndAvoidClipping` runs the rendering boundary with an independently observed callback context, failing if profile evaluation, provider, repository, logger, or dispatcher work runs inside the callback. A deliberately wrong fake evaluates a profile from inside the callback and must be rejected before implementation. The real-bound test retains the same callback sentinel and rejects work there while observing the expected gain, EQ, and crossfade output from a pre-resolved state. An app-stream processing capability exposes supported and verified system bypass separately from app EQ. Queue state contains the active mode, source and ordered occurrences. The selected states for Album mode are scoped by native album or disc, Playlist mode checks live with the load, and manual Queue checks live with the current session. Full-screen surfaces bind to the same queue and visibility change is local presentation state.

Task 5 persists a scalar `GainOffsetDb` per exact native track with its `GainTargetRevision` in LiteDB. A missing offset applies neutral gain. Recompute for a changed target revision off the callback before using the new resolved gain and headroom limits. Task 6 persists Album checks by native album ID or the physical disc layout digest from ordered track ordinals, start sectors, and final lead-out. The same disc restores its checks when loaded from another drive. A source with no saved choices starts with every track checked. Each queue entry has its own occurrence ID and points to either a native track key or a disc digest and track number. On restart, resolve disc availability before playback and keep Playlist checks scoped to the current load.

The YouTube visualization uses the desktop's existing trusted plugin supervisor and versioned worker IPC. The worker contributes a bounded source descriptor for the exact ready activation and recording occurrence. The desktop owns the validated embed and the handoff to the single active audio source. Disablement, worker exit, unavailable embedding, and superseded occurrences remove the contribution and preserve or recover local playback for the current occurrence. A late worker result cannot acquire playback authority. `TR-PLUGINS-ARCH-001` and `TEST-PLUGINS-002` apply to the new contribution through real worker IPC, termination and recovery on both native hosts at integrated validation. [Frozen plugin components and IPC](workspace.dsl)

An opted-in video extension keys matches and preferences to the exact native recording and binds asynchronously to the current occurrence. A playback handoff pauses local audio before starting embedded video audio and restores the prior local playback path on dismissal or failure. A stale result has no authority to change the current source. Keep the supported embedded player's controls and branding, and use a locally available track for fallback. [YouTube IFrame Player API](https://developers.google.com/youtube/iframe_api_reference)

### V1 genre EQ curves

The gains below are in dB. Observation 12 derives these initial curves from VLC 3.0.21 by interpolating the published bands on a logarithmic frequency axis, holding the lowest endpoint below 60 Hz, halving the gain, and rounding to 0.5 dB. The independent fixture for `GenreEqPrecedenceUsesOneProfile` compares all ten band centers and gains for all nine presets against the pinned observation. Use a neutral preamp and verify peak headroom with leveling and crossfade active. [Observation 12 at source revision](https://github.com/sharpninja/beets-man/blob/12b6a8c9bf030e364d28acd155b5b2f04453d705/observations.md#12-historical-genre-eq-presets-and-genre-mapping) · [VLC 3.0.21 equalizer presets](https://github.com/videolan/vlc/blob/3.0.21/modules/audio_filter/equalizer_presets.h)

| Preset | 31.25 Hz | 62.5 Hz | 125 Hz | 250 Hz | 500 Hz | 1 kHz | 2 kHz | 4 kHz | 8 kHz | 16 kHz |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Flat | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 |
| Classical | 0 | 0 | 0 | 0 | 0 | 0 | 0 | -1.5 | -3.5 | -5 |
| Dance | 5 | 5 | 4 | 2 | 0.5 | 0 | -2 | -3 | -3.5 | 0 |
| Pop | -1 | -0.5 | 1.5 | 3 | 4 | 3 | 1 | -0.5 | -1 | -1 |
| Reggae | 0 | 0 | 0 | 0 | -2 | 0 | 2 | 3 | 2 | 0 |
| Rock | 4 | 4 | 3 | -1 | -3.5 | -1.5 | 0.5 | 3 | 5 | 5.5 |
| Ska | -1 | -1 | -2 | -2 | -0.5 | 2 | 2.5 | 3.5 | 4.5 | 5 |
| Soft Rock | 2 | 2 | 2 | 1.5 | 0.5 | -2 | -2.5 | -2.5 | -1 | 4.5 |
| Techno | 4 | 4 | 3 | 1 | -2 | -2.5 | -1 | 1.5 | 4.5 | 4.5 |
