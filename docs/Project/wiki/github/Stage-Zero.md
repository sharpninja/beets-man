# Beets Man v1 Stage 0

This workspace contains the requirements, design, and implementation for the Beets Man v1 Stage 0 checkpoint. The .NET projects include a library host, typed desktop application boundaries, and the Avalonia player and library manager. The [desktop screen tasks](#desktop-screen-tasks) define the scope of the checkpoint. The current WinUI storyboards are approved and the [Phase 0 evidence packet](ui-review-evidence.md) is ready for independent HV. Stage acceptance follows that review.

- [QBrain requirements payload and proposed mappings](requirements-candidate.json)
- [Structurizr workspace and architecture decisions](../architecture/README.md)
- [Rendered use-case diagrams and PlantUML sources](../use-cases/README.md)
- [Wireframe and storyboard traceability manifest](../ui-asset-manifest.json)
- [Asset Review catalog](../design/_manifest.md)
- [Test specifications](../testing/ui/index.md) and [asset traceability inventory](../testing/ui/coverage.md)
- [Local appsettings template contract](appsettings.template.json)
- [Interface and recovery decisions](contracts.md)
- [QBrain and design verification receipts](readback.md)

## Baseline and acceptance

The QBrain baseline uses effective layer `layer-1`. See the [requirement source payload](requirements-candidate.json) for current records and the [readback](readback.md) for historical counts and verification. TEST records ending in 001 identify isolated xUnit v3 cases. Those ending in 002 are Windows/Linux integration obligations. macOS is a target with authored-only tests and no release or HV gate.

Asset Review presents linear and branching storyboards using full-size wireframes. Each frame shows the UI state after the preceding action, and branching storyboards show the available choices and returns. Open the review catalog from the repository root.

```powershell
asset-review --asset-root docs/design --feedback-file .asset-review/winui-feedback.jsonl
```

The [storyboard index](../testing/ui/coverage.md#storyboards) lists the action and visible result for each step. The [use-case index](../use-cases/README.md) connects all ten use cases to their wireframes and storyboard paths.

Library keeps collection navigation, the Details grid, and the Queue, Playlist, or Sync list in one window. Library, Tracks, Search, and saved playlists show the same default song columns in order: #, Title, Length, Rating, Contributing artist, Album, and Genre. Artists and Albums use album rows. Users can drag tracks or use **Add selected**, reorder a playlist, and save it beside the catalog. Dragging a saved playlist to Sync stages its playlist file in the selected player's format and any missing audio together. The preview shows all playlist entries in order and which audio files will transfer. Device preview and PC mirror management remain available from Sync.

Edit the [screen sources](../wireframes/screens/) for screen-specific changes and the [shared SVGs](../wireframes/shared/) for headers, navigation, transport, Library panels, dialog backdrops, and icons. The screen sources reference shared groups with `<use href="../shared/transport.svg#desktop-transport" />`. Group children inherit the screen’s font. Put any transforms or appearance unique to a component on its children.

Run `pwsh -NoProfile -NonInteractive -File docs/design/Publish-StoryboardWireframes.ps1` to publish authored states from [wireframes/frames](../wireframes/frames/). The publisher resolves their shared SVG components into self-contained frames. Existing review snapshots that have no authored frame stay at their current paths in `docs/design/frames`. Keep routing changes in the [Asset Review manifest](../design/_manifest.md) and the [UI traceability inventory](../ui-asset-manifest.json).

After changing the shared Library grid, run `pwsh -NoProfile -NonInteractive -File docs/design/Update-LibraryGrids.ps1`. It applies the grid to exported Track, Search, and Playlist states while carrying over each state's rows, selection, and cache status.

The stage remains open until branch-specific coverage is accepted, the proposed architecture and versioned interfaces are locked, and the independent review and operator approval are obtained.

Accept a criterion at the CQRS boundary when production handler evidence establishes its full behavior. A screen, dialog, or other visible behavior that the criterion explicitly requires still needs evidence from that surface. The separate desktop screen tasks continue to verify the approved Asset Review states.

## Implementation gate sequence

Start with [C4 and CQRS interfaces](../architecture/cqrs.md). Define [ViewModels](../architecture/presentation.md) and [UI commands](../architecture/ui-commands.md) against those contracts next. Implement screens last, using the approved Asset Review states for screen acceptance. The [code structure](../architecture/code-structure.md) assigns the corresponding project and state boundaries.

### Application capability order

1. Bootstrap configuration, rolling logs, typed Unit of Work dispatch, playback strategies, and the read-only catalog.
2. Playback presentation state, settings inheritance, command registry, shortcuts, and process-isolated extensions.
3. Authenticated beets operations and guided import with durable job recovery.
4. Record snapshots and changes, registration, offline replay, settings propagation, and durable notification fan-out.
5. PC mirroring, Android layouts and automatic Sync navigation, Windows/Linux binary validation, and Android output and transfer verification.

Tasks 1 through 3 cleared independent review `pre-ui-hv-20261126T084609` with 99% accuracy and 99% completeness each. Tasks 4 and 5 cleared review `pre-ui-hv-20261126T104724` with the same scores, and the regression check cleared Tasks 1 through 3. The pre-UI implementation checkpoint is complete. The [review readback](readback.md#independent-review-remediation) records the receipts and findings.

For each slice, implement the named FR-only tests first. Use independent fakes and prove deliberate negative controls fail the expected assertions inside the green mock harness. Bind the same assertions to production. Use Nuke TestGroups after relevant edits and the full applicable gates at phase exit. Retain reports and paired review JSONL with the complete review in QBrain. A per-task and overall AGREE with at least 98% on both scores is required before marking work complete.

### Desktop screen tasks

The [desktop UI evidence index](ui-review-evidence.md) links the storyboard families to the tasks, passing test reports, captured states, and open review decisions.

Use the approved storyboard states together with the [test inventory](../testing/ui/coverage.md). Exercise real Avalonia controls by automation ID with SharpNinja.Avalonia.RemoteControl and remote input disabled. Verify that each action changes the visible state of the actual view and sends the documented request through its existing Toolkit command. Run each scenario against a green mock harness with negative controls before binding it to production. The evidence records the scope of the operator-approved historical test-order exceptions.

1. First run, configuration repair, startup handoff, and diagnostics. Verify explicit defaults and path approval, recovery, restart behavior, redacted diagnostics, and the system wait pointer on the affected UI scope. Use STB01 and STB11 and trace to `FR-CONFIG-001`, `FR-DISPATCH-001` and `FR-STARTUP-001`.
2. Normal Library, playlists, and the shared player. Verify the Details grid, category navigation and search, cached availability, multi-selection, in-place playlist creation, drag and reorder, the queue, and the shared seek slider. Use STB02–STB04, STB12 and STB13 and trace to `FR-LIBRARY-001`, `FR-LIBRARY-003`, `FR-PLAYER-001` and `FR-DISPATCH-001`.
3. Local batch review and the Sync list. Verify review, commit, revert, saved-playlist drops, existing audio exclusion, layout format, preview, publication, and Android arrival. Use STB10, STB21 and [STB22](../testing/ui/coverage.md#stb22-review-and-resolve-a-local-library-edit-batch) and trace to `FR-LIBRARY-002`, `FR-FILESYNC-001` and `FR-RECORDS-001`. Verify preservation of the active playlist draft while Sync opens.
4. Player presentations, external engines, and extensions. Verify the approved mode changes and shared playback, mixer and equalizer, capability changes, CLI switch confirmation, and extension trust, contribution and recovery. Use STB04–STB06 and the related recovery storyboards and trace to `FR-PLAYER-001`, `FR-CLI-001`, and `FR-PLUGINS-001`.
5. Settings, host library and registered peers. Verify effective preferences, opt-in playback resume and shortcuts, guided imports and recovery, catalog maintenance, and registration and conflict feedback. Use STB07–STB09 and each related settings, host, and replication path in the inventory. Trace to `FR-SETTINGS-001`, `FR-PLAYER-001`, `FR-BEETS-001` and `FR-RECORDS-001`.

At the screen phase exit, use the normal application entry point on Linux and on Windows with Linux-built artifacts. Include the applicable Nuke unit and integration TRXs, automation results, visible-state captures, and the approved source frames in the independent review. Supply the tested revision and commands so the reviewer can judge the results from retained evidence. Record each task verdict and the overall verdict in QBrain before checking off the screen phase.

### Windows validation from Linux-built binaries

Run `./build.ps1 CompileWindows --windows-artifacts <output>` on Linux. For the initial Windows stage, bundle the `bin/<project>/debug_win-x64` contents of `BeetsMan.Build`, `BeetsMan.Host`, and the four test projects under their project names. For a scoped run, start from the current files in the selected projects' output directories so newly added test dependencies enter the manifest. Compare with the staged hashes and transfer only new or changed contents. Verify the transfer and Windows copies by checksum, retaining previous versions. The bundled programs use the installed Windows .NET 10 runtime.

From the Windows Nuke workspace root, execute the bundled `BeetsMan.Build.dll` with `dotnet`, the normal `Test` or `MigrationIntegrationTests` target, and `--test-binaries <bundle>`. Nuke runs the copied test assemblies directly. Keep the Windows `BEETSMAN_TEST_BEETS` and `BEETSMAN_TEST_FFMPEG` fixtures configured, use an isolated `BEETSDIR`, and run the native hotkey test in an interactive Windows session.
