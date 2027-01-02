# Beets Man

Beets Man is a .NET 10 desktop music player and library manager for Windows and Linux. It can index an existing music folder into a local catalog or connect to a configured beets library host. The desktop uses Avalonia and CommunityToolkit.Mvvm. The screen designs are available in Asset Review.

The native desktop launcher opens First Run and the Library Details grid. It can use a standalone local profile or an [existing host registration](docs/architecture/code-structure.md#connect-a-provisioned-desktop). Drag selected tracks into the inline playlist editor and move individual entries to change their order. A saved playlist can open in Queue, where you can control auto-save, or be dragged to Sync to stage the selected Android player's playlist file and any missing audio. The Library batch toggle keeps edits local while you review, commit, or revert the pending changes.

The application services support these workflows.

- Browse a local LiteDB catalog, edit playlists and queues, seek during playback, and opt in to resume a playlist after restart.
- Sort, resize, and auto-fit columns, wrap cell text, group Library and Queue tracks, and edit ratings in the grid. Open Settings > Appearance to choose Minimal, Normal, or Spacious UI spacing.
- Batch library edits locally, review the staged changes, and commit them for peer synchronization or revert the batch.
- Run guided imports with existing tags or an approved MusicBrainz match, edit track tags, and recover interrupted host jobs.
- Mirror media to registered PCs and stage Android playlists in the selected player's format with only the audio missing from the device.
- Use [Direct Sync](docs/architecture/direct-peer-sync.md) to discover another Beets Man desktop on the local network. Both desktops approve the shared library and its permissions before exchanging records or transferring allowed audio.

The December 4 Phase 0 checkpoint passed independent hostile validation (HV) at 99% accuracy and 98% completeness. The frozen desktop suites passed 1,594 tests on Linux and 1,589 on Windows with zero failures or skips. The two-machine Direct Sync run verified reconnect, conflict resolution, approved audio transfer, and revocation. [Phase 0 evidence](docs/stage-0/ui-review-evidence.md)

The Beets Man v1 lab release was qualified on Windows and Omarchy. The approved packages use the native beets 2.14.1 adapter and passed catalog, playback and two-machine Direct Sync verification. [Plan closeout](https://github.com/sharpninja/beets-man/blob/codex/beets-plan-hv/docs/plans/PLAN-BEETSMAN-001.migration.md#final-plan-and-lab-release) · [Release evidence and package hashes](https://github.com/sharpninja/beets-man/blob/codex/beets-plan-hv/docs/plans/evidence/20270101-Beets-Man-Release-Exit.json)

The shared music grid supports continuous scrolling and theme-appropriate alternating rows. [Desktop Settings](https://github.com/sharpninja/beets-man/blob/codex/beets-plan-hv/docs/user/settings.md) covers wide and compact layouts, editable paths and initial storage setup.

## Review the design

With Asset Review installed, run this from the repository root.

```powershell
asset-review --asset-root docs/design --feedback-file .asset-review/winui-feedback.jsonl
```

To open the separate follow-on storyboards, use their asset root and feedback file.

```powershell
asset-review --asset-root docs/design/follow-on --feedback-file .asset-review/follow-on-feedback.jsonl
```

- [Implementation plan and Phase 0 checkpoint](docs/stage-0/README.md)
- [Architecture and C4 views](docs/architecture/README.md)
- [CQRS interfaces](docs/architecture/cqrs.md) and [LiteDB repositories](docs/architecture/persistence.md)
- [Toolkit ViewModels](docs/architecture/presentation.md) and [UI command catalog](docs/architecture/ui-commands.md)
- [Asset Review storyboard manifest](docs/design/_manifest.md)
- [Use cases](docs/use-cases/README.md) and [UI test specifications](docs/testing/ui/index.md)

## Build and run from a source checkout

From the repository root with .NET 10 and PowerShell installed, compile the projects and run the unit and integration suites through Nuke.

```powershell
pwsh -NoProfile -NonInteractive -File ./build.ps1 Compile
pwsh -NoProfile -NonInteractive -File ./build.ps1 Test
pwsh -NoProfile -NonInteractive -File ./build.ps1 MigrationIntegrationTests
```

Launch the desktop on a machine with a graphical session.

```powershell
dotnet run --project src/BeetsMan.Desktop
```

On Windows, open the qualified per-user MSI and follow the installer, then start Beets Man from the Start menu. The qualified installer is version 1.0.1. Check the SHA-256 against the release evidence before running a copy of the package.

On Omarchy, use Nuke to publish and install the single-file, self-contained ReadyToRun Linux desktop for the current account. The Linux desktop uses native Wayland with X11 fallback. Open **Beets Man** from the application launcher afterward.

```powershell
pwsh -NoProfile -NonInteractive -File ./build.ps1 DeployOmarchy
```

On Linux, `PublishAppImage` packages the same self-contained x86-64 ReadyToRun build as `BeetsMan-x86_64.AppImage`. Put [`appimagetool`](https://github.com/AppImage/appimagetool/releases/latest) on `PATH` or pass its executable path with `--appimage-tool`.

```powershell
pwsh -NoProfile -NonInteractive -File ./build.ps1 PublishAppImage --linux-artifacts ./artifacts/linux
```

Configure the host's local storage, TLS listener, and OS credential references before starting it. The [library host configuration guide](docs/architecture/code-structure.md#standalone-host) documents the launch command and the Android and PC share settings. The [UI command catalog](docs/architecture/ui-commands.md) maps desktop commands to their CQRS requests and results.
