# Beets Man plan migration ledger

The source is the [integrated Markdown plan at 12b6a8c](https://github.com/sharpninja/beets-man/blob/12b6a8c9bf030e364d28acd155b5b2f04453d705/docs/stage-0/README.md). Its two baselines are the frozen Phase 0 candidate at `b57bb022da88806f4f9b5a433540e0eabcb9a8ff` and the observations at `12b6a8c9bf030e364d28acd155b5b2f04453d705`. The current [BDPv4 v0.8 candidate](PLAN-BEETSMAN-001.yaml) is `hv-candidate-draft-004` for Round 3. The migration and first two reviews retain their previous revisions and exact receipts. The [matching schema](BDPv4-QBrain-Implementation-Plan.schema.json) is the toolkit copy. The Markdown plan remains the readable source for the exact product definitions. The YAML organizes delivery, traceability, and gate timing.

## Scope and bindings

The migration lookup in `/home/sharpninja/github/beets-man` returned zero TODOs. Payton authorized the eight proposed TODOs during HV preparation. All eight now have exact QBrain readback for the owning plan, source anchor, requirement links, and recorded dependencies. The phase and artifact references use these verified TODO IDs. The source Task 2 remains P0. The TODO service stores it as High and records P0 explicitly in its charter.

| Source | Phase and plan location | Verified TODO | Charter, QBrain refs, and design refs | Predecessor and timing |
| --- | --- | --- | --- | --- |
| [Integrated plan](https://github.com/sharpninja/beets-man/blob/12b6a8c9bf030e364d28acd155b5b2f04453d705/docs/stage-0/README.md) | `metadata.umbrellaTodoId` | `PLAN-BEETSMAN-001` | Coordinate Phase 0 review and the six observation tasks through lab release. Section Beets Man v1, high priority. | Umbrella conveys ownership. |
| [Phase 0 checkpoint](../stage-0/README.md#phase-0-checkpoint) | `PHASE-BEETSMAN-000`, `delivery.phases[0].defaultSlice` | `SLICE-BEETSMAN-001` | Independently review frozen Phase 0 on the original `layer-1` scope. The YAML links its 53 requirements, 10 use-case IDs, versioned model and UI evidence. Section Phase 0, high priority. | Verification only. Review the historical candidate under its original scope. |
| [Task 1](../stage-0/README.md#1-shared-music-grid-and-desktop-stabilization) | `PHASE-BEETSMAN-001`, `delivery.slices[0]` | `SLICE-BEETSMAN-002` | Shared grid, keyboard capture and navigation, and the unattended Windows default. FR/TR pairs `MUSICGRID`, `DESKTOPNAV`, `UNATTENDED`. C4 `musicGrid`, `viewModels`, `dispatch`. Section Observations, high priority. | May begin after the plan and design gates. |
| [Task 2](../stage-0/README.md#2-open-native-beets-libraries-and-reconcile-complete-desktop-replicas) | `PHASE-BEETSMAN-001`, `delivery.slices[1]` | `SLICE-BEETSMAN-003` | Native profile opening, migration and complete replica enrollment and reconciliation. FR/TR pairs `NATIVELIBRARY`, `LIBRARYREPLICA`. C4 `library`, `adapter`, `replica`, `replicaRepositories`, native stores, `host` and `peer`. Section Observations, P0 in the source charter and High in QBrain. | Prove adapter capability at the start. The approved, exact adapter is a prerequisite for native writes and cutover. |
| [Task 3](../stage-0/README.md#3-complete-native-library-management) | `PHASE-BEETSMAN-001`, `delivery.slices[2]` | `SLICE-BEETSMAN-004` | Complete native queries, bulk review, imports, maintenance, organization and removal. FR/TR pair `NATIVELIBRARY`. C4 `musicGrid`, `library`, `adapter`, `catalog`, `listenerRepositories`. Section Observations, high priority. | Tasks 1 and 2 supply the grid and native commands. Task 4 supplies the provider implementation at execution entry. |
| [Task 4](../stage-0/README.md#4-deliver-cd-intake-local-conversion-and-windows-setup) | `PHASE-BEETSMAN-001`, `delivery.slices[3]` | `SLICE-BEETSMAN-005` | CD ripping, local audio conversion and video extraction, metadata sources, and WiX plus FFmpeg capability and setup. FR/TR pair `MEDIAWORKFLOW`. C4 `jobs`, `disc`, `ffmpeg`, `providers`, `library`, `package`. Section Observations, high priority. | Design and test with independent ports while Task 2 is pending. The integrated native import and provider acceptance uses Tasks 2, 3, and 5 after implementation exits. Task 6 verifies direct CD playback using the optical source. |
| [Task 5](../stage-0/README.md#5-deliver-track-details-playback-profiles-and-recording-versions) | `PHASE-BEETSMAN-001`, `delivery.slices[4]` | `SLICE-BEETSMAN-006` | Track Details, leveling and crossfade, EQ and output processing, and exact recording selection. FR/TR pairs `PLAYBACKPROFILE`, `TRACKVERSION`. C4 `library`, `adapter`, `player`, `listenerRepositories`, `state`. Section Observations, high priority. | Mock audio and identity logic independently. Tasks 1–3 supply production persistence and track tag inputs. Task 4 supplies the provider implementation. |
| [Task 6](../stage-0/README.md#6-complete-queue-modes-and-now-playing) | `PHASE-BEETSMAN-001`, `delivery.slices[5]` | `SLICE-BEETSMAN-007` | Queue modes, checked occurrences, full-screen queue and embedded video. FR/TR pairs `PLAYQUEUE`, `MUSICVIDEO`. C4 `musicGrid`, `player`, `disc`, `video`, `youtube`. Section Observations, high priority. | Tasks 1 and 5 supply the real grid and version identity. The Task 4 optical source is needed for native CD playback validation. |

The table uses the owning requirement areas. The YAML contains the exact requirement and test IDs. Keep the six Task numbers from the follow-on source and the two separate Phase 0 rosters, each numbered 1 to 5. Independent design and mock work can proceed in parallel when its inputs are available.

## Source reconciliation

| Source item | Canonical destination | Disposition and authority |
| --- | --- | --- |
| [Phase 0 baseline and gates](../stage-0/README.md#baseline-and-acceptance) | `PHASE-BEETSMAN-000`, frozen C4 and UI artifacts, checkpoint gates | **Preserved.** Phase 0 remains the original checkpoint. Its app and screen task ordering, requirements, and receipts remain attributable to the original plan and candidate. |
| [Application tasks 1–5](../stage-0/README.md#application-capability-order) | Historical verification scope | **Linked.** Preserve bootstrap/dispatch/playback, state/shortcuts/extensions, native host jobs, records/notifications, and PC/Android sync in that order. The cited 99/99 pre-UI task results remain history for their original candidates. |
| [Screen tasks 1–5](../stage-0/README.md#desktop-screen-tasks) | Historical verification scope and original UI trace | **Linked.** Preserve setup/repair, Library/playlists/player, batching/Sync, presentation/engines/extensions, and Settings/host/peers. Preserve the original STB and FR associations from the source coverage. |
| [Windows validation](../stage-0/README.md#windows-validation-from-linux-built-binaries) and [follow-on acceptance](../stage-0/README.md#follow-on-acceptance-and-release) | Compatibility constraints and verification gates | **Preserved.** Cross-build on Linux, execute on native Windows, scope fixtures and hashes, use Nuke, keep UI automation action-only and check an unused display when needed. CQRS or service evidence can satisfy a non-UI criterion when it covers the entire behavior. |
| [Observation successor scope](../stage-0/README.md#follow-on-implementation) | `authority.requirementBaseline`, both phases and slice requirements | **Superseded with authority.** The Library paging, folder-index Startup, and optional-audio Direct Sync families end at `layer-1`. Eleven FR/TR/TEST scope endings preserve Phase 0 proof, including both inherited LiteDB browsing records. `observations` uses the native and shared-grid successors. No Phase 0 criteria or statuses changed. |
| [Follow-on requirements, ACs and tests](../stage-0/follow-on-requirements.json) | Six `delivery.slices` and `acceptanceTrace` | **Representation-only.** The 50 functional criteria each map to one planned contract case and a TEST ID. The 10 technical and 10 TEST criteria have criterion-level rows that cite architecture or the exact mock-harness version and its real binding. The shared Native Library criteria have distinct Task 2 and Task 3 case subsets. The Native Library FR is shared. Task 2 carries the four opening/configuration/migration/startup criteria, and Task 3 carries the six management criteria. The shared technical and TEST contracts apply to both. |
| [Use cases](../use-cases/README.md#follow-on-use-cases) | `authority.uiDesign`, relevant `requirementRefs.useCases` | **Preserved.** QBrain IDs 20026–20035 are the follow-on catalog. ID 20028 concerns unattended verification and has no UI gate. The other nine need new or revised storyboard trace. |
| [Target architecture](../architecture/follow-on-design.md) and [C4 DSL](../architecture/follow-on.dsl) | `authority.architectureBaseline`, `authority.c4Model`, per-slice C4 identifiers | **Preserved.** Keep the native store and app-owned LiteDB responsibilities, adapter boundary, journal, shared grid, media worker, and playback ownership. Preserve C4 and CQRS interfaces before ViewModels and UI commands, with screens last. |
| [CD, conversion and installer commitments](../stage-0/README.md#4-deliver-cd-intake-local-conversion-and-windows-setup) and [lab release](../stage-0/README.md#follow-on-acceptance-and-release) | `intent.shipBoundary`, media slice, `transition` | **Preserved.** The source includes packaging and Linux/Windows lab deployment. The exact combined release candidate and its approval, rollback and handoff records remain open. |
| [Recorded Phase 0 approval and exceptions](../stage-0/ui-review-evidence.md#current-phase-0-checkpoint) | Historical evidence only | **Linked.** Retain the WinUI frame approval, corrective mock-first dispositions, and physical audio-output measurement exclusion for the original checkpoint. Require follow-on approvals against their own revisions. |

### Observation crosswalk

All rows carry the scope from the [pinned observations](https://github.com/sharpninja/beets-man/blob/12b6a8c9bf030e364d28acd155b5b2f04453d705/observations.md) through the integrated plan and catalog. The YAML references the owning requirements and exact case identifiers.

| Observation | Task | Carried behavior |
| --- | --- | --- |
| 1 | 1 | Discoverable shortcut assignment with scoped key capture and cancel or denial recovery. |
| 2 | 1 | Full-result Artist, Album, Genre, and Year grouping from Library navigation. |
| 3 | 1 | Latest-request navigation and recoverable failures with scoped logging. |
| 4 | 1 | Unattended Windows default lanes and separate prepared LAN opt-in. |
| 5 | 1 | Select or drag every group member across the virtual result in display order. |
| 6 | 4, 6 | Rip physical CDs with reviewed metadata, and play CD tracks directly in Album mode. |
| 7 | 2, 3 | Open native beets read-only, preserve effective configuration, support native maintenance, and reconcile complete writable replicas. |
| 8 | 4 | Local FFmpeg conversion and selected-stream extraction with verified tags and default import. |
| 9 | 5 | Measured playback-only gain toward a configurable global target and headroom limit. |
| 10 | 5 | Optional per-track crossfade start offset from the outgoing track end. |
| 11 | 5 | Named persistent track and album EQ assignments with visible inheritance. |
| 12 | 5 | Exact V1 genre curves, one resolved preset, and mapping priorities. |
| 13 | 5 | App-stream output-processing choice with verified endpoint support. |
| 14 | 5 | Distinct native records for alternate encodings and recordings with confirmed preferences. |
| 15 | 5 | Verified Live Performance and Studio classifications and mode-specific fallback. |
| 16 | 6 | Optional supported YouTube embed, one audio source, and stale-result protection. |
| 17 | 2, 5 | Native record ownership, one Track Details dialog, exact editable values, and partial-save recovery. |
| 18 | 3, 4, 5 | Explicit configured metadata source used for supported disc, import, and Track Details lookups. |
| 19 | 5 | Verified Karaoke selection and visible original-track fallback. |
| 20 | 5, 6 | Album-aware resolution, separate Album/Playlist/Queue modes, and per-occurrence checks. |
| 21 | 6 | Same live queue shown or hidden from either full-screen view without interrupting playback. |

## Versioned artifact edges

The YAML registers stable artifact and version IDs and their verified TODO bindings. Gate labels identify when each consumer needs an input. Independent mock work can start once its own inputs are ready.

| Version | Planned producer or exact baseline | Planned consumers and gate |
| --- | --- | --- |
| `phase0.evidence`, `phase0.c4`, `phase0.wireframes`, `phase0.storyboards` | Frozen Phase 0 commit. | Historical slice at `phase-zero-evidence-exit`. Follow-on design consumes the prior wireframes and storyboard graph when revising affected states. |
| `follow-on.plan`, `follow-on.requirements` | Original integrated source and requirement inventory at `12b6a8c`. The current layer readbacks are pinned separately in the effective requirement index. | Tasks 1–6 at `slice-entry`. |
| `follow-on.c4`, `follow-on.contracts`, `follow-on.usecases` | Exact current C4 model and entity definitions, the target contract digest, and detailed QBrain flow receipt, as pinned in the YAML registry. | Tasks 1–6 at `slice-entry`, as applicable. |
| `follow-on.wireframes`, `follow-on.storyboards` | Exact follow-on review baseline at SHA-256 `A556589EB4CCB6ABD62DBE58A9180C0CA9A455DC6D45BA4D1C25EDA8AD771D88`. | Changed UI in Tasks 1–6 at `slice-entry`. Review approved states and preserve existing Phase 0 frame paths. |
| `follow-on.adapter-proof` | Task 2 design and capability proof due before native implementation. Exact adapter, version and approval are external prerequisites. | Task 2 at `execution-entry` for native writes. Carry the proof to native cutover validation. |
| `follow-on.grid` | Task 1 at `implementation-exit`. | Tasks 3, 5, and 6 at `execution-entry` for integrations that consume real grid selection and occurrences. |
| `follow-on.native` | Task 2 at `implementation-exit`. | Tasks 3 and 5 at `execution-entry`. Task 4 uses the accepted output to build the combined package at `phase-exit` and verify native import at `validation-exit`. |
| `follow-on.maintenance` | Task 3 at `implementation-exit`. | Task 5 at `execution-entry`. Task 4 uses the accepted output to build the combined package at `phase-exit` and verify native import at `validation-exit`. |
| `follow-on.media` | Task 4 at `implementation-exit`. | Task 6 at `implementation-exit` for native optical playback validation. Mock queue tests consume deterministic disc fixtures earlier. |
| `follow-on.playback` | Task 5 at `implementation-exit`. | Task 6 at `execution-entry` for exact recording resolution. |
| `follow-on.queue` | Task 6 at `implementation-exit`. | Task 4 combines the verified Queue output with the other five slice outputs at `phase-exit`. |
| `follow-on.packaging-capability`, `follow-on.packages` | Task 4 provides tooling at `implementation-exit` and builds the combined package after all six slice outputs pass at `phase-exit`. | Integrated validation and release use the same platform package hashes. |

Phase 0 C4, wireframes and storyboards remain separate pinned versions. The follow-on entries supersede those versions for the scoped changes. Each planned code version has one named producer. Task 4 verifies optical intake, output, and import. Task 6 uses that optical input to verify that live CD playback enters Album mode.

## Design evidence

- **Phase 0.** The operator approved the WinUI frames for the original manifest at the frozen checkpoint. The source evidence index records 262 distinct frames and 53 storyboards. The existing coverage and use-case indices retain original paths and scope. The 1,594 Linux and 1,589 Windows passes and 38 satisfied criteria are historical evidence for that candidate. [Phase 0 evidence](https://github.com/sharpninja/beets-man/blob/b57bb022da88806f4f9b5a433540e0eabcb9a8ff/docs/stage-0/ui-review-evidence.md)
- **Follow-on C4.** Structurizr validated the exact model and includes. PlantUML rendered 13 keyed views covering both replica routes, 67 retained or planned LiteDB collections, 100 entity relationships, shared metadata selection, and the video worker lifecycle. [Exact execution receipt](../architecture/follow-on-views/validation.json) · [Rendered C4 views](../architecture/follow-on-views/README.md)
- **Follow-on UI.** Payton approved the revised follow-on design for Round 2 in QBrain session `Codex-20261204T080142Z-plugin-session`, turn `req-20261204T105342Z-plan-hv-r02-ui-approval`. In `req-20261204T120534Z-plan-hv-r03-ui-approval`, Payton directed that existing approval to carry through the in-scope fixes, including the verified Round 3 digest above. Asset Review returned 141 SVGs, 142 file-linked nodes, 232 ordered transitions, and zero diagnostics across 10 storyboards. The author verified 992 cell values and eight sets of visible action invariants. QBrain use case 20028 is non-UI. [Exact Asset Review nodes and edges](evidence/AssetReview-Readback.json) · [Visible action checks](evidence/Storyboard-Action-Readback.json) · [QBrain case steps and FR links](evidence/Use-Case-Detail-Readback.json) · [Use-case and criterion trace](../design/follow-on/traceability.md)


## Effective requirement snapshots

The [QBrain snapshot index](evidence/requirements.json) pins the two live readbacks separately by SHA-256. The effective [Phase 0 layer](evidence/layer-1.json) retains 53 requirements and 38 previously satisfied criteria. The [observations layer](evidence/observations.json) contains 72 effective requirements, including the 30 observation entries. Both retain the original [source inventory](../stage-0/follow-on-requirements.json) and use-case identifiers.

## Inherited regression scope

- `FR-LIBRARY-001#ac-browse` and `#ac-offline` remain effective. Preserve `LIBRARYAcceptanceTests.Browse_MatchesContract` and `Offline_MatchesContract` from `TEST-LIBRARY-001`. Bind their offline semantics to a native catalog fixture containing locally verified and pending media. The observed layer maps the same FR to the shared grid and native library TR and TEST pairs. `TR-LIBRARY-ARCH-001` and `TEST-LIBRARY-002` end at `layer-1`; the frozen LiteDB read-projection and cache checks remain applicable to Phase 0. [Effective mapping](evidence/observations.json)
- `GridGroupingScreenTests.LibraryGroupingRetainsFilterSortAndOccurrenceOnTheNextPage` remains a Phase 0 assertion. Replace its Library grouping picker and Next Page actions at the follow-on gate with Library navigation and continuous scrolling. The successor retains filter, sort, selection and occurrence assertions through `MusicGridContinuousScroll`, `MusicGridSharedBehaviors`, and `MusicGridSelectsAndDragsCompleteGroup`. Keep the independent Queue grouping, playback and saved-order case, the rating cases and restart-resume behavior. [Frozen integration source](../../tests/BeetsMan.Desktop.IntegrationTests/GridGroupingScreenTests.cs)
- Preserve the frozen `LibraryScreenIntegrationTests.ColumnGesturesPreserveTheFilterAndWidthAcrossPages` and `DISPATCHAcceptanceTests.GroupCatalog_KeepsTheAcceptedFilterAndSort` receipts. Their follow-on successors `MusicGridContinuousScroll` and `MusicGridSharedBehaviors` preserve the active filter, title sort, explicit width and rating access across the next visible row range. A test-owned range source records the same result identity, offset and sort and rejects a different query, narrowed group or reset width. The older `Library.NextPage` action and `title-page-2` or `next-cursor` assertions apply to the frozen case. Keep stale-navigation cancellation and all unaffected operations. Legacy paginated repository and administrative histories are outside the music-grid presentation change. [Frozen screen case](../../tests/BeetsMan.Desktop.IntegrationTests/LibraryScreenIntegrationTests.cs) · [Frozen dispatch case](../../tests/BeetsMan.Desktop.Tests/DISPATCHAcceptanceTests.cs)
- `FR-BEETS-001#ac-recover` still requires reconciliation before publishing or retrying an interrupted host operation, and a disconnected client cannot issue a host-only write. An enrolled desktop can apply an approved write to its own native catalog while disconnected, and reconcile that local operation after reconnection. Use `CompleteReplicaWorksOfflineAndReconciles`, `ReplicaRestartsWithoutDuplicateEffects`, and the existing host recovery checks. [Native and host boundaries](../architecture/follow-on-design.md#host-and-direct-sync-transport)
- The Phase 0 operator disposition excludes physical-output measurement from that checkpoint's evidence. Existing `TEST-PLAYER-002` stays in the Windows and Linux native validation scope where applicable, including codec, mixer and EQ, output, window transitions, and `PlaybackRestartIntegrationTests.RestartResume_MatchesContract`. Qualify with the available approved lab fixture and report the separate result at follow-on `validation-exit`. Creating an audio-measurement setup is outside this plan. If the fixture is unavailable, the receipt must identify the missing proof and seek a disposition for that gate. [Original Phase 0 disposition](../stage-0/ui-review-evidence.md#current-phase-0-checkpoint)

## Mock-first handoffs

Each follow-on slice owns a test artifact keyed by its TODO. At `mocks-validated`, record the case roster, independent inputs, fixtures, expected values, interaction assertions and negative controls with hashes, test commands and pass counts. Both `execution-entry` and `implementation-exit` consume that same version. At real binding, change only dependency wiring and retain the expected values and assertions. Rerun mocks and update the artifact version if the harness or contract changes. The Task 2 and Task 3 traces qualify the shared native technical and TEST records against their own case subsets.

### Entity and audio boundaries

Apply the existing `TEST-RECORDS-002` repository parity checks to the exact follow-on C4 entity inventory for Task 2. The existing comparator witnesses collection names, compound keys, scoped BSON field writes and reads, backward-compatible defaults, and every declared relationship. Use the retained and planned inventory as the independent fixture, with a wrong role or key, mismatched field, and incorrect relationship as negative controls. Real binding inspects the final desktop and host repository inventories. Keep the frozen Phase 0 model and parity receipt with the original candidate. [Target entity inventory](../architecture/follow-on-litedb-inventory.json)

The Task 5 `PlaybackProfilesPersistAndAvoidClipping` case asserts that the callback rendered the bounded resolved gain, EQ and crossfade without invoking profile selection, repository, provider, logging or dispatcher work on its observed callback context. Its deliberately wrong fake attempts the forbidden evaluation and must fail the same callback assertion later bound to the real engine. [Playback contract](../architecture/follow-on-design.md#playback-policy-and-the-shared-queue)

Task 6 retains `PLUGINSAcceptanceTests.Visualize_MatchesContract` and `Recovery_MatchesContract` and includes the video contribution at the existing supervisor and worker IPC seam. Reject a descriptor for a retired activation or stale occurrence. Simulate disablement and worker exit after opening an embed and verify that the embed releases playback authority and the current local recording and position remain usable. [Video extension recovery view](../architecture/follow-on-views/VideoExtensionRecovery.svg)

## Integrated provider and package qualification

Task 4 owns the shared metadata source and capability contract and its implementation. Tasks 3, 4 and 5 use the pinned contract for independent mocks. Task 3 guided import and Task 5 Track Details consume the Task 4 implementation at execution entry. Task 4 can verify its own provider and job logic before native maintenance is ready. The integrated validation check `MetadataProviderIsExplicit` observes the selected provider from CD identification, guided import and Track Details. It exercises unsupported choices in each, embedded-only with zero outbound requests, and the verified audio output handed to the regular native import result. [Shared contract](../architecture/follow-on-design.md#media-jobs-metadata-and-distribution)

Task 4 makes installer and Nuke packaging capability available after its implementation gate. At `phase-exit`, after all six slice implementation exits, Task 4 packages the combined candidate and records the source revision, package version and content hashes. Integrated validation consumes those exact Windows and Linux bytes. Release reuses the qualified bytes and hashes. If a package input changes, publish a new version and invalidate the old validation for the changed package.

## Release handoff

The integrated plan calls for Windows installer validation and Linux self-contained ReadyToRun, followed by Nuke lab deployment. Pin the accepted combined package hashes and tested hosts at the release gate. Use a representative copy or backup of the native catalog and app state to verify cutover first. Keep the prior binaries, configuration, catalog, and app-state references accessible.

Before rollout, record the release owner's go/no-go for the exact package hashes, compatible previous-state snapshot, approved adapter, and applicable verification. For a failed rollout, stop further sync, restore the prior package and compatible configuration where verified, and preserve any newer catalogs or unreplicated edits for reviewed reconciliation before resuming. Verify rollback on separate fixture data before the real deployment.

After rollout, run desktop launch, native catalog and offline playback smoke checks including the active Library and Queue workflows. Verify registered-host and Direct Sync reconciliation with both intended replicas. Record the device, package hash, exact commands, affected scope, results, fallback location, and owner in the release handoff. [Source acceptance and release](../stage-0/README.md#follow-on-acceptance-and-release)

## Historical transformation inventory

This inventory records the initial migration, including gaps subsequently resolved. The current authority and design receipts appear above.

| BDPv4 section family | Classification | Reconciliation |
| --- | --- | --- |
| Format, identity, source location | Representation-only | Select v0.8 and allocate stable plan, phase, and artifact IDs. Keep the verified source commits and record the read-back umbrella and child identities. |
| Intent, ship boundary, roles, transition | Preserved and unresolved | Preserve affected users, Windows/Linux lab release, exclusions and scope. Payton is accountable. Delivery roles and release candidate handoff remain open. |
| Authority and ownership | Preserved | Pin the BDP reference, source requirements, C4 and contracts. Keep canonical requirement and use-case ownership in QBrain and the named model in Git. |
| C4 and architecture tailoring | Representation-only | Map established CQRS and app-state boundaries to existing DSL identifiers. Preserve exact old and new models and distinguish exported diagrams from independently reviewed renders. |
| UI impact and evidence | Preserved and unresolved | Keep Phase 0 approval scoped. Represent changes as UI-impacting and keep follow-on SVG, storyboard and review gaps explicit. |
| Phases, slices, acceptance | Representation-only and unresolved | Retain historical work in Phase 0 and all six observation charters with exact FR/AC/test links. Bind verified identities and leave completion with its original receipts. |
| Versioned artifact dependencies | Representation-only | Register source pins and planned versions. Preserve real dependency timing and bind typed edges after exact TODO readback. |
| Gates, test proof, review | Preserved | Retain passing test-owned fakes, rejected wrong fakes, real binding and full unit regression as distinct requirements. Keep independent JSONL HV with per-task and overall AGREE and both scores at least 98. |
| QBrain workflow | Preserved | The verified TODOs own membership, dependency and status. The approved provisioning selected ordinary TODOs for this plan. |
| Risks, decisions, exceptions, change control | Preserved | Keep the approved adapter, unresolved owners and bindings, and versioned evidence as explicit conditions. Historical test-order and hardware-scope decisions retain original scope. No current exception is assumed. |
| Completion and receipts | Preserved | Keep the canonical status snapshot null and receipt index empty. Link original recorded results in this ledger. |
| Template examples and handoff | Representation-only | Remove example identities. Hand off locally for binding and design reconciliation. |

## Historical preflight and current review

The migration initially lacked an umbrella and seven slice identities. The operator-authorized TODO provisioning resolved that blocker and the phase and typed artifact edges now use the verified identities. The Phase 0 slice is verification-only and keeps its own evidence exit.

The initial migration preflight parsed one YAML mapping, rejected a duplicate-key control, and checked unique IDs, version lineage, gate and proposed execution order, case mappings, and pinned C4 and source artifacts. Both requirement layers and the 20 use-case identities resolved. Exact readback verified all 10 follow-on draft cases, their FR links, and their main and alternate steps. The persisted requirements keep three historical FR/TR/TEST families scoped to Phase 0.

## Delivery owners

Payton assigned Codex as implementation and validation owner and Payton as release owner in QBrain session `Codex-20261204T080142Z-plugin-session`, turn `req-20261204T095846Z-plan-hv-ui-approval`. The operator reaffirmed GPT-6.2-Astra xhigh on PAYTON-LEGION2 for this plan review and its C4 and UI prerequisites in `req-20261204T104216Z-beets-approved-commit-sync`. Later reviewer appointments verify independence against the actual implementers. Adapter and downstream proof remain due at their specified gates. [Round 1 verdict](../receipts/hv/20261204T040400-beets-man-plan-ready-r01.verdict.md) · [Round 2 verdict](../receipts/hv/20261204T050448-beets-man-plan-ready-r02.verdict.md)
