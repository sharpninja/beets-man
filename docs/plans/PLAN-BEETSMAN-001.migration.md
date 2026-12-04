# Beets Man plan migration ledger

The source is the [integrated Markdown plan at 12b6a8c](https://github.com/sharpninja/beets-man/blob/12b6a8c9bf030e364d28acd155b5b2f04453d705/docs/stage-0/README.md). Its two baselines are the frozen Phase 0 candidate at `b57bb022da88806f4f9b5a433540e0eabcb9a8ff` and the observations and target design at `12b6a8c9bf030e364d28acd155b5b2f04453d705`. The new [BDPv4 v0.8 draft](PLAN-BEETSMAN-001.yaml) has revision `migration-draft-001`. The [matching schema](BDPv4-QBrain-Implementation-Plan.schema.json) is the toolkit copy. The Markdown plan remains the readable source for the exact product definitions. The YAML organizes delivery, traceability, and gate timing.

## Scope and bindings

The migration lookup in `/home/sharpninja/github/beets-man` returned zero TODOs. Payton authorized the eight proposed TODOs during HV preparation. All eight now have exact QBrain readback for the owning plan, source anchor, requirement links, and recorded dependencies. The phase and artifact references use these verified TODO IDs. The source Task 2 remains P0. The TODO service stores it as High and records P0 explicitly in its charter.

| Source | Phase and plan location | Verified TODO | Charter, QBrain refs, and design refs | Predecessor and timing |
| --- | --- | --- | --- | --- |
| [Integrated plan](https://github.com/sharpninja/beets-man/blob/12b6a8c9bf030e364d28acd155b5b2f04453d705/docs/stage-0/README.md) | `metadata.umbrellaTodoId` | `PLAN-BEETSMAN-001` | Coordinate Phase 0 review and the six observation tasks through lab release. Section Beets Man v1, high priority. | Umbrella conveys ownership. |
| [Phase 0 checkpoint](../stage-0/README.md#phase-0-checkpoint) | `PHASE-BEETSMAN-000`, `delivery.phases[0].defaultSlice` | `SLICE-BEETSMAN-001` | Independently review frozen Phase 0 on the original `layer-1` scope. The YAML links its 53 requirements, 10 use-case IDs, versioned model and UI evidence. Section Phase 0, high priority. | Verification only. Review the historical candidate under its original scope. |
| [Task 1](../stage-0/README.md#1-shared-music-grid-and-desktop-stabilization) | `PHASE-BEETSMAN-001`, `delivery.slices[0]` | `SLICE-BEETSMAN-002` | Shared grid, keyboard capture and navigation, and the unattended Windows default. FR/TR pairs `MUSICGRID`, `DESKTOPNAV`, `UNATTENDED`. C4 `musicGrid`, `viewModels`, `dispatch`. Section Observations, high priority. | May begin after the plan and design gates. |
| [Task 2](../stage-0/README.md#2-open-native-beets-libraries-and-reconcile-complete-desktop-replicas) | `PHASE-BEETSMAN-001`, `delivery.slices[1]` | `SLICE-BEETSMAN-003` | Native profile opening, migration and complete replica enrollment and reconciliation. FR/TR pairs `NATIVELIBRARY`, `LIBRARYREPLICA`. C4 `library`, `adapter`, `replica`, `replicaRepositories`, native stores, `host` and `peer`. Section Observations, P0 in the source charter and High in QBrain. | Prove adapter capability at the start. The approved, exact adapter is a prerequisite for native writes and cutover. |
| [Task 3](../stage-0/README.md#3-complete-native-library-management) | `PHASE-BEETSMAN-001`, `delivery.slices[2]` | `SLICE-BEETSMAN-004` | Complete native queries, bulk review, imports, maintenance, organization and removal. FR/TR pair `NATIVELIBRARY`. C4 `musicGrid`, `library`, `adapter`, `catalog`, `listenerRepositories`. Section Observations, high priority. | Task 1 supplies grid selection and Task 2 supplies native commands. Apply these dependencies when the real bindings are needed. |
| [Task 4](../stage-0/README.md#4-deliver-cd-intake-local-conversion-and-windows-setup) | `PHASE-BEETSMAN-001`, `delivery.slices[3]` | `SLICE-BEETSMAN-005` | CD ripping, local audio conversion and video extraction, metadata sources, and WiX plus FFmpeg capability and setup. FR/TR pair `MEDIAWORKFLOW`. C4 `jobs`, `disc`, `ffmpeg`, `providers`, `library`, `package`. Section Observations, high priority. | Design and test with independent ports while Task 2 is pending. Native import acceptance depends on Tasks 2 and 3. Task 6 verifies direct CD playback using the optical source. |
| [Task 5](../stage-0/README.md#5-deliver-track-details-playback-profiles-and-recording-versions) | `PHASE-BEETSMAN-001`, `delivery.slices[4]` | `SLICE-BEETSMAN-006` | Track Details, leveling and crossfade, EQ and output processing, and exact recording selection. FR/TR pairs `PLAYBACKPROFILE`, `TRACKVERSION`. C4 `library`, `adapter`, `player`, `listenerRepositories`, `state`. Section Observations, high priority. | Mock audio and identity logic independently. Tasks 1–3 supply production persistence and Track Details acceptance inputs. |
| [Task 6](../stage-0/README.md#6-complete-queue-modes-and-now-playing) | `PHASE-BEETSMAN-001`, `delivery.slices[5]` | `SLICE-BEETSMAN-007` | Queue modes, checked occurrences, full-screen queue and embedded video. FR/TR pairs `PLAYQUEUE`, `MUSICVIDEO`. C4 `musicGrid`, `player`, `disc`, `video`, `youtube`. Section Observations, high priority. | Tasks 1 and 5 supply the real grid and version identity. The Task 4 optical source is needed for native CD playback validation. |

The table uses the owning requirement areas. The YAML contains the exact requirement and test IDs. Keep the six Task numbers from the follow-on source and the two separate Phase 0 rosters, each numbered 1 to 5. Independent design and mock work can proceed in parallel when its inputs are available.

## Source reconciliation

| Source item | Canonical destination | Disposition and authority |
| --- | --- | --- |
| [Phase 0 baseline and gates](../stage-0/README.md#baseline-and-acceptance) | `PHASE-BEETSMAN-000`, frozen C4 and UI artifacts, checkpoint gates | **Preserved.** Phase 0 remains the original checkpoint. Its app and screen task ordering, requirements, and receipts remain attributable to the original plan and candidate. |
| [Application tasks 1–5](../stage-0/README.md#application-capability-order) | Historical verification scope | **Linked.** Preserve bootstrap/dispatch/playback, state/shortcuts/extensions, native host jobs, records/notifications, and PC/Android sync in that order. The cited 99/99 pre-UI task results remain history for their original candidates. |
| [Screen tasks 1–5](../stage-0/README.md#desktop-screen-tasks) | Historical verification scope and original UI trace | **Linked.** Preserve setup/repair, Library/playlists/player, batching/Sync, presentation/engines/extensions, and Settings/host/peers. Preserve the original STB and FR associations from the source coverage. |
| [Windows validation](../stage-0/README.md#windows-validation-from-linux-built-binaries) and [follow-on acceptance](../stage-0/README.md#follow-on-acceptance-and-release) | Compatibility constraints and verification gates | **Preserved.** Cross-build on Linux, execute on native Windows, scope fixtures and hashes, use Nuke, keep UI automation action-only and check an unused display when needed. CQRS or service evidence can satisfy a non-UI criterion when it covers the entire behavior. |
| [Observation successor scope](../stage-0/README.md#follow-on-implementation) | `authority.requirementBaseline`, both phases and slice requirements | **Superseded with authority.** The Library paging, folder-index Startup, and optional-audio Direct Sync families end at `layer-1`. Nine FR/TR/TEST scope endings were confirmed. `observations` adds their successor families. No Phase 0 statuses changed. |
| [Follow-on requirements, ACs and tests](../stage-0/follow-on-requirements.json) | Six `delivery.slices` and `acceptanceTrace` | **Representation-only.** The 50 functional criteria each map to one planned contract case and a TEST ID. The 10 technical and 10 TEST criteria remain linked by their own IDs and mappings. The Native Library FR is shared. Task 2 carries the four opening/configuration/migration/startup criteria, and Task 3 carries the six management criteria. The shared technical and TEST contracts apply to both. |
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
| 18 | 4, 5 | Explicit configured metadata source used for supported disc, import, and Track Details lookups. |
| 19 | 5 | Verified Karaoke selection and visible original-track fallback. |
| 20 | 5, 6 | Album-aware resolution, separate Album/Playlist/Queue modes, and per-occurrence checks. |
| 21 | 6 | Same live queue shown or hidden from either full-screen view without interrupting playback. |

## Versioned artifact edges

The YAML registers stable artifact and version IDs and their verified TODO bindings. Gate labels identify when each consumer needs an input. Independent mock work can start once its own inputs are ready.

| Version | Planned producer or exact baseline | Planned consumers and gate |
| --- | --- | --- |
| `phase0.evidence`, `phase0.c4`, `phase0.wireframes`, `phase0.storyboards` | Frozen Phase 0 commit. | Historical slice at `phase-zero-evidence-exit`. Follow-on design consumes the prior wireframes and storyboard graph when revising affected states. |
| `follow-on.plan`, `follow-on.requirements`, `follow-on.c4`, `follow-on.contracts`, `follow-on.usecases` | Pinned integrated source at `12b6a8c`. Use-case IDs were verified for the same workspace. | Tasks 1–6 at `slice-entry`, as applicable to each scope and tests. |
| `follow-on.wireframes`, `follow-on.storyboards` | Exact follow-on review baseline at SHA-256 `C2FCD58F646005F9A3D5991EA6378F37D79F75ECE16C4E4E2C868E3FF499CD1B`. | Changed UI in Tasks 1–6 at `slice-entry`. Review approved states and preserve existing Phase 0 frame paths. |
| `follow-on.adapter-proof` | Task 2 design and capability proof due before native implementation. Exact adapter, version and approval are external prerequisites. | Task 2 at `execution-entry` for native writes. Carry the proof to native cutover validation. |
| `follow-on.grid` | Task 1 at `implementation-exit`. | Tasks 3, 5, and 6 at `execution-entry` for integrations that consume real grid selection and occurrences. |
| `follow-on.native` | Task 2 at `implementation-exit`. | Task 3 at `execution-entry`. Task 4 at `implementation-exit` for native import acceptance. Task 5 at `execution-entry` for persistence binding. |
| `follow-on.maintenance` | Task 3 at `implementation-exit`. | Task 4 at `implementation-exit` for import acceptance. Task 5 at `execution-entry` for real Track Details tag operations. |
| `follow-on.media` | Task 4 at `implementation-exit`. | Task 6 at `implementation-exit` for native optical playback validation. Mock queue tests consume deterministic disc fixtures earlier. |
| `follow-on.playback` | Task 5 at `implementation-exit`. | Task 6 at `execution-entry` for exact recording resolution. |
| `follow-on.queue` | Task 6 at `implementation-exit`. | Integrated validation at `validation-exit`. |
| `follow-on.packages` | Task 4 delivers packaging and setup checks. The release gate pins the combined candidate. | Integrated lab release at `release-exit` after applicable phase and validation exits. |

Phase 0 C4, wireframes and storyboards remain separate pinned versions. The follow-on entries supersede those versions for the scoped changes. Each planned code version has one named producer. Task 4 verifies optical intake, output, and import. Task 6 uses that optical input to verify that live CD playback enters Album mode.

## Design evidence

- **Phase 0.** The operator approved the WinUI frames for the original manifest at the frozen checkpoint. The source evidence index records 262 distinct frames and 53 storyboards. The existing coverage and use-case indices retain original paths and scope. The 1,594 Linux and 1,589 Windows passes and 38 satisfied criteria are historical evidence for that candidate. [Phase 0 evidence](https://github.com/sharpninja/beets-man/blob/b57bb022da88806f4f9b5a433540e0eabcb9a8ff/docs/stage-0/ui-review-evidence.md)
- **Follow-on C4.** Verified the DSL at the integrated source revision using `structurizr/structurizr:2026.09.19-noble`. It validated and exported the exact view keys `FollowOnContext`, `FollowOnContainers`, `FollowOnDesktopComponents`, `ContinuousMusicGrid`, and `NativeReplicaApply`. The five SVG views are linked to the plan and in the review scope. [Rendered C4 views](../architecture/follow-on-views/README.md)
- **Follow-on UI.** Use case IDs resolve in QBrain. The exact review baseline contains 86 SVG frames, 10 Asset Review storyboards and 125 transitions. The API reports zero graph diagnostics. Each source entry, frame path, transition kind, label and destination matched the authored inventory. Payton approved design revision `C2FCD58F646005F9A3D5991EA6378F37D79F75ECE16C4E4E2C868E3FF499CD1B` for plan-ready review. QBrain recorded the decision in session `Codex-20261204T080142Z-plugin-session`, turn `req-20261204T095846Z-plan-hv-ui-approval`. [Review manifest](../design/follow-on/_manifest.md) · [Use-case and criterion trace](../design/follow-on/traceability.md)

## Release handoff

The integrated plan calls for Windows installer validation and Linux self-contained ReadyToRun, followed by Nuke lab deployment. Pin the accepted combined package hashes and tested hosts at the release gate. Use a representative copy or backup of the native catalog and app state to verify cutover first. Keep the prior binaries, configuration, catalog, and app-state references accessible.

Before rollout, record the release owner's go/no-go for the exact package hashes, compatible previous-state snapshot, approved adapter, and applicable verification. For a failed rollout, stop further sync, restore the prior package and compatible configuration where verified, and preserve any newer catalogs or unreplicated edits for reviewed reconciliation before resuming. Verify rollback on separate fixture data before the real deployment.

After rollout, run desktop launch, native catalog and offline playback smoke checks including the active Library and Queue workflows. Verify registered-host and Direct Sync reconciliation with both intended replicas. Record the device, package hash, exact commands, affected scope, results, fallback location, and owner in the release handoff. [Source acceptance and release](../stage-0/README.md#follow-on-acceptance-and-release)

## Transformation inventory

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

## Readiness

The migration initially lacked an umbrella and seven slice identities. The operator-authorized TODO provisioning resolved that blocker and the phase and typed artifact edges now use the verified identities. The Phase 0 slice is verification-only and keeps its own evidence exit.

The preflight parsed one YAML mapping, rejected a duplicate-key control, and checked unique IDs, version lineage, gate and proposed execution order, case mappings, and pinned C4 and source artifacts. Both requirement layers and the 20 use-case identities resolved. Exact readback verified all 10 follow-on draft cases, their FR links, and their main and alternate steps. The persisted requirements keep three historical FR/TR/TEST families scoped to Phase 0.

The C4 views are rendered and linked. Payton confirmed the exact UI revision and assigned Codex as implementation and validation owner and Payton as release owner in the QBrain turn cited above. GPT-6.2-Astra at xhigh on PAYTON-LEGION2 is the selected independent reviewer. Native adapter validation and the other implementation, validation and release receipts are due at their declared gates.
