# Desktop Settings

Open **Settings** from the desktop. Use the category navigation to find the preferences for appearance, playback, keyboard shortcuts and metadata sources. In a compact window, use **Settings categories** to switch pages.

## Edit paths and choose storage

When initial storage setup asks for a directory, use the folder picker beside its text box. In Settings, **Browse** opens a folder picker for a directory field and a file picker for a file field. Choose a location to fill the corresponding field. Use the page's **Apply** action when it presents one. Settings shows preferences you can change. Read-only library locations do not appear as Settings entries.

## Use a compact or wide window

At wide sizes, text boxes extend across the available value area. Discrete controls and actions align to the right. At compact sizes, labels and controls can stack. Open **Appearance** to choose the theme and UI spacing. Desktop data grids and lists alternate row surfaces using the active theme, including in dialogs.

## Verification

The native Settings tests check wide and compact layouts at 1280 × 800 and 700 × 480. The reusable native session checks route changes and waits for the actual client size after a resize. The headless suite covers the larger layout matrix. `FR-SETTINGS-001`, `TR-SETTINGS-ARCH-001` and `TEST-SETTINGS-002` record the behavior and test coverage.

[Release verification](https://github.com/sharpninja/beets-man/blob/codex/beets-plan-hv/docs/plans/evidence/20270101-Beets-Man-Release-Exit.json)
