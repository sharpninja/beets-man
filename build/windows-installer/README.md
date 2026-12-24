# Windows MSI packaging

The installer runs for the current Windows user. It installs Beets Man under the user's Programs directory and adds a Start menu shortcut. The setup helper runs under that user's account, so it can check that user's FFmpeg without elevation. It reuses a usable FFmpeg before opening any payload. The installer and desktop independently probe the resolved file. Upgrade and repair run the same setup action. Uninstall removes the MSI's components and preserves existing FFmpeg and app settings.

## Prepare release inputs

Choose a vetted Windows x64 FFmpeg distribution and record its redistribution terms, exact archive identity, and the capability qualification for the target app. This repository supplies no default vendor archive. Prepare one UTF-8 JSON manifest with these fields.

| Field | Required content |
| --- | --- |
| `schemaVersion` | `1` |
| `distribution`, `version` | The exact reviewed distribution and version |
| `archiveBytes`, `archiveSha256` | The complete ZIP byte count and 64-digit SHA-256 |
| `downloadUri` | The reviewed HTTPS URI for the verified-download MSI. Use `null` for the bundled MSI. |
| `members` | One entry for `ffmpeg.exe`, and one for `ffprobe.exe` if that release requires it |

Each member has `archivePath` with the exact case-sensitive path in the ZIP, `fileName` with its installed name, `bytes` with the uncompressed byte count, and `sha256` for the selected bytes. Bundled packaging requires `--ffmpeg-bundle` and verifies the archive and each member. Hosted packaging carries a pinned manifest and acquires the archive during setup from its verified source. The published MSI action carries the manifest SHA-256 and refuses unauthorized bytes. Keep the approved WiX executable, its SHA-256, and the first token of its `--version` output with the release evidence. Use WiX 6 or later with per-user directory support.

## Build

Run the two managed compile targets on the Linux build host and transfer the named build artifacts directory to the Windows SDK host.

```powershell
./build.ps1 CompileWindowsDesktop CompileWindowsSetup --windows-artifacts <artifacts>
```

Publish the precompiled Windows output and create the installer on the Windows SDK host.

```powershell
./build.ps1 PublishWindows --windows-artifacts <artifacts> --windows-publish <desktop>
./build.ps1 PublishWindowsInstaller --windows-artifacts <artifacts> --windows-publish <desktop> `
    --windows-msi <BeetsMan.msi> --windows-msi-version <major.minor.build> `
    --ffmpeg-manifest <ffmpeg-manifest.json> --ffmpeg-manifest-sha256 <sha256> `
    --wix-tool <absolute-wix.exe> --wix-version <version> --wix-tool-sha256 <sha256>
```

For the bundled variant, add `--ffmpeg-bundle <verified-archive.zip>` to the installer command. The target writes an adjacent JSON receipt with the MSI hash, effective action, and exact staged input hashes. Keep the native MSI inspection and lifecycle test receipts with it. Setup failures are recorded in Windows Installer's execution result and in `%LOCALAPPDATA%\beets-man\logs\ffmpeg-setup.log` when writable. The Linux `PublishLinux` and `PublishAppImage` targets use the existing self-contained ReadyToRun profile.

