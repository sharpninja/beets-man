# Beets Man WinUI 3 Asset Review

The screen inventory and storyboards are the WinUI 3 design review. Each frame shows the UI state at that point in the workflow. Choices, retries and return paths appear below their source frames.

Use `.asset-review/winui-feedback.jsonl` for this review. Earlier screenshots and review feedback remain in their original locations.
The [UI coverage inventory](../testing/ui/coverage.md) describes the actions and visible results.

- `winui/SCR01.svg`
- `winui/SCR02.svg`
- `winui/SCR03.svg`
- `winui/SCR04.svg`
- `winui/SCR05.svg`
- `winui/SCR06.svg`
- `winui/SCR07.svg`
- `winui/SCR08.svg`
- `winui/SCR09.svg`
- `winui/SCR10.svg`
- `winui/SCR11.svg`
- `winui/SCR12.svg`
- `winui/SCR13.svg`
- `winui/SCR14.svg`
- `winui/SCR15.svg`
- `winui/SCR16.svg`
- `winui/SCR17.svg`
- `winui/SCR18.svg`
- `winui/SCR19.svg`
- `winui/SCR20.svg`
- `winui/SCR21.svg`
- `winui/SCR22.svg`
- `winui/SCR23.svg`
- `winui/SCR24.svg`
- `winui/SCR25.svg`
- `winui/SCR26.svg`
- `winui/SCR27.svg`
- `winui/SCR28.svg`
- `winui/SCR29.svg`
- `winui/SCR30.svg`
- `winui/SCR31.svg`
- `winui/SCR32.svg`
- `winui/SCR33.svg`
- `winui/SCR34.svg`
- `winui/SCR35.svg`
- `winui/SCR36.svg`
- `winui/SCR37.svg`
- `winui/SCR38.svg`
- `winui/SCR39.svg`
- `winui/SCR40.svg`
- `winui/SCR41.svg`
- `winui/SCR42.svg`
- `winui/SCR43.svg`
- `winui/SCR44.svg`
- `winui/SCR45.svg`
- `winui/SCR46.svg`
- `winui/SCR47.svg`
- `winui/SCR48.svg`
- `winui/SCR49.svg`
- `winui/SCR50.svg`
- `winui/SCR51.svg`
- `winui/SCR52.svg`
- `winui/SCR53.svg`
- `winui/SCR54.svg`
- `winui/SCR55.svg`
- `winui/SCR56.svg`

### Sequence: STB01 First run and applied override {#stb01-first-run-and-applied-override}

- `winui/frames/STB01/01-first-run.svg` {#stb01-1}
  - Branch: Use defaults -> stb01-2
  - Branch: Choose locations -> stb01-5
  - Branch: Pick a local database folder, an existing database file, or a music folder -> stb01-5
- `winui/frames/STB01/02-creating-configuration.svg` {#stb01-2}
  - Next: stb01-3
- `winui/frames/STB01/03-default-settings-applied.svg` {#stb01-3}
  - Next: stb01-4
- `winui/frames/STB01/04-music-root-after-restart.svg` {#stb01-4}
- `winui/frames/STB01/05-choose-custom-locations.svg` {#stb01-5}
  - Branch: Enter custom paths and approve database creation -> stb01-6
  - Loop: Back -> stb01-1
- `winui/frames/STB01/06-custom-database-approved.svg` {#stb01-6}
  - Branch: Use these locations -> stb01-7
  - Loop: Back -> stb01-1
- `winui/frames/STB01/07-custom-locations-applied.svg` {#stb01-7}

### Sequence: STB02 Dispatch and validation result {#stb02-dispatch-and-validation-result}

- `winui/frames/STB02/01-library-open.svg` {#stb02-1}
  - Branch: Open Playlists to submit a draft -> stb02-2
  - Branch: Inspect a running import -> stb02-6
- `winui/frames/STB02/02-playlist-ready.svg` {#stb02-2}
  - Next: stb02-3
- `winui/frames/STB02/03-invalid-playlist-draft.svg` {#stb02-3}
  - Next: stb02-4
- `winui/frames/STB02/04-submitting-playlist.svg` {#stb02-4}
  - Next: stb02-5
- `winui/frames/STB02/05-validation-displayed.svg` {#stb02-5}
  - Branch: Dismiss and return to the draft -> stb02-9
  - Loop: Retry with the same invalid draft -> stb02-4
- `winui/frames/STB02/06-long-import-running.svg` {#stb02-6}
  - Next: stb02-7
- `winui/frames/STB02/07-search-during-import.svg` {#stb02-7}
  - Next: stb02-8
- `winui/frames/STB02/08-import-ready-for-review.svg` {#stb02-8}

- `winui/frames/STB02/09-validation-dismissed-draft-retained.svg` {#stb02-9}

### Sequence: STB02 Navigate while an import runs

- `winui/frames/STB02/06-long-import-running.svg`
- `winui/frames/STB02/07-search-during-import.svg`
- `winui/frames/STB02/08-import-ready-for-review.svg`

### Sequence: STB02 Search while import copies are verified {#stb02-search-during-copy-verification}

- `winui/frames/STB02/10-copy-progress-before-admission.svg` {#stb02-10}
  - Branch: Open Search while copies are pending -> stb02-12
  - Branch: Stay in Library Jobs until Match review is ready -> stb02-11
- `winui/frames/STB02/12-search-while-copying.svg` {#stb02-12}
  - Loop: Return to Library Jobs while copying continues -> stb02-10
  - Branch: Return to Library Jobs after Match review is ready -> stb02-11
- `winui/frames/STB02/11-verified-import-ready.svg` {#stb02-11}

### Sequence: STB03 Build a playlist or queue tracks in Library {#stb03-browse-and-play-a-catalog-track}

- `winui/frames/STB03/01-library-overview.svg` {#stb03-1}
  - Branch: Open Tracks and select two tracks -> stb03-5
  - Branch: Browse by artist, album, or search -> stb03-2
- `winui/frames/STB03/02-artist-selected.svg` {#stb03-2}
  - Next: stb03-3
- `winui/frames/STB03/03-album-selected.svg` {#stb03-3}
  - Next: stb03-4
- `winui/frames/STB03/04-matching-results.svg` {#stb03-4}
  - Next: stb03-5
- `winui/frames/STB03/05-local-track-selected.svg` {#stb03-5}
  - Branch: Build a playlist -> stb03-7
  - Branch: Add to queue -> stb03-12
  - Branch: Play Harbor Lights -> stb03-6
- `winui/frames/STB03/06-selected-track-playing.svg` {#stb03-6}
- `winui/frames/STB03/07-save-to-playlist.svg` {#stb03-7}
  - Branch: Drag selected tracks -> stb03-9
  - Branch: Add selected -> stb03-8
- `winui/frames/STB03/09-playlist-tracks-dragging.svg` {#stb03-9}
  - Next: stb03-8
- `winui/frames/STB03/08-playlist-draft.svg` {#stb03-8}
  - Next: stb03-10
- `winui/frames/STB03/10-playlist-order-changed.svg` {#stb03-10}
  - Next: stb03-11
- `winui/frames/STB03/11-playlist-saved-inline.svg` {#stb03-11}
- `winui/frames/STB03/12-tracks-added-to-queue.svg` {#stb03-12}
  - Next: stb03-13
- `winui/frames/STB03/13-queue-as-playlist-draft.svg` {#stb03-13}
  - Next: stb03-14
- `winui/frames/STB03/14-queue-saved-as-playlist.svg` {#stb03-14}

### Sequence: STB03 Rate a track in the Library grid {#stb03-rate-a-track}

- `winui/frames/STB03/15-rating-ready.svg` {#stb03-15}
  - Branch: Activate the fourth star -> stb03-16
  - Branch: Rating rejected because the track changed -> stb03-18
  - Branch: Turn on Batch mode -> stb03-19
- `winui/frames/STB03/16-rating-saved.svg` {#stb03-16}
  - Branch: Open the rating menu -> stb03-17
- `winui/frames/STB03/17-rating-clear-menu.svg` {#stb03-17}
  - Loop: Clear rating -> stb03-15
  - Loop: Dismiss the menu -> stb03-16
- `winui/frames/STB03/18-rating-stale.svg` {#stb03-18}
  - Loop: Reload track -> stb03-15
- `winui/frames/STB03/19-rating-batch-ready.svg` {#stb03-19}
  - Branch: Activate the fourth star in Batch mode -> stb03-20
- `winui/frames/STB03/20-rating-batch-local.svg` {#stb03-20}
  - Branch: Review changes -> stb03-21
- `winui/frames/STB03/21-rating-batch-review.svg` {#stb03-21}
  - Branch: Commit batch -> stb03-22
  - Loop: Cancel and keep the pending rating -> stb03-20
  - Loop: Revert batch -> stb03-19
- `winui/frames/STB03/22-rating-batch-committing.svg` {#stb03-22}
  - Next: stb03-23
- `winui/frames/STB03/23-rating-batch-committed.svg` {#stb03-23}

### Sequence: STB03 Group tracks in Library {#stb03-library-grouping}

- `winui/frames/STB03/24-library-group-none.svg` {#stb03-24}
  - Branch: Open Group by -> stb03-25
- `winui/frames/STB03/25-library-group-menu.svg` {#stb03-25}
  - Branch: Choose Artist -> stb03-26
  - Branch: Choose Album -> stb03-27
  - Branch: Choose Genre -> stb03-28
  - Branch: Choose Year -> stb03-29
  - Loop: Choose None or dismiss -> stb03-24
- `winui/frames/STB03/26-library-group-artist.svg` {#stb03-26}
  - Loop: Choose None -> stb03-24
- `winui/frames/STB03/27-library-group-album.svg` {#stb03-27}
  - Loop: Choose None -> stb03-24
- `winui/frames/STB03/28-library-group-genre.svg` {#stb03-28}
  - Loop: Choose None -> stb03-24
- `winui/frames/STB03/29-library-group-year.svg` {#stb03-29}
  - Branch: Next page -> stb03-30
  - Loop: Choose None -> stb03-24
- `winui/frames/STB03/30-library-group-later.svg` {#stb03-30}
  - Loop: Choose None -> stb03-24

### Sequence: STB03 Fit a column and wrap text in Library {#stb03-library-column-fit-wrap}

- `winui/frames/STB03/31-library-column-ready.svg`
- `winui/frames/STB03/32-library-column-fitted.svg`
- `winui/frames/STB03/33-library-column-wrapped.svg`

### Sequence: STB04 Queue, mix, and change presentation {#stb04-queue-mix-and-change-presentation}

- `winui/frames/STB04/01-transport-playing.svg` {#stb04-1}
  - Next: stb04-2
- `winui/frames/STB04/02-queue-reordered.svg` {#stb04-2}
  - Branch: Load Evening Queue from Saved playlists -> stb04-10
  - Branch: Continue to the mixer -> stb04-3
- `winui/frames/STB04/03-two-decks-cued.svg` {#stb04-3}
  - Next: stb04-4
- `winui/frames/STB04/04-manual-blend.svg` {#stb04-4}
  - Next: stb04-5
- `winui/frames/STB04/05-master-eq.svg` {#stb04-5}
  - Next: stb04-6
- `winui/frames/STB04/06-bounded-visualization.svg` {#stb04-6}
  - Next: stb04-7
- `winui/frames/STB04/07-full-visualization.svg` {#stb04-7}
  - Next: stb04-8
- `winui/frames/STB04/08-visualization-restored.svg` {#stb04-8}
- `winui/frames/STB04/09-shared-player-track-seek.svg` {#stb04-9}
  - Branch: Turn on Auto-save playlist -> stb04-11
- `winui/frames/STB04/10-playlist-queue-loaded.svg` {#stb04-10}
  - Branch: Drag the shared seek thumb to 2:45 -> stb04-9
- `winui/frames/STB04/11-playlist-queue-auto-save-enabled.svg` {#stb04-11}
  - Loop: Turn off Auto-save playlist -> stb04-9

### Sequence: STB04 Adjust volume in full visualization {#stb04-live-fullscreen-volume}

- `winui/frames/STB04/06-bounded-visualization.svg`
- `winui/frames/STB04/12-fullscreen-volume-inherited.svg`
- `winui/frames/STB04/13-fullscreen-volume-adjusted.svg`
- `winui/frames/STB04/08-visualization-restored.svg`

### Sequence: STB04 Auto-save edits to a playlist-backed queue {#stb04-playlist-backed-queue-auto-save}

- `winui/frames/STB04/14-ordinary-queue-before-loading-playlist.svg` {#stb04-14}
  - Next: stb04-15
- `winui/frames/STB04/15-playlist-loaded-auto-save-off.svg` {#stb04-15}
  - Next: stb04-16
- `winui/frames/STB04/16-playlist-playing-auto-save-off.svg` {#stb04-16}
  - Next: stb04-17
- `winui/frames/STB04/17-playlist-seek-auto-save-off.svg` {#stb04-17}
  - Branch: Turn on Auto-save playlist -> stb04-18
- `winui/frames/STB04/18-playlist-auto-save-on.svg` {#stb04-18}
  - Loop: Turn off Auto-save playlist without editing -> stb04-17
  - Branch: Move the last Harbor Lights entry to the top -> stb04-19
- `winui/frames/STB04/19-reordered-queue-saved-to-playlist.svg` {#stb04-19}
  - Next: stb04-20
- `winui/frames/STB04/20-playlist-seek-auto-save-on.svg` {#stb04-20}
  - Next: stb04-21
- `winui/frames/STB04/21-published-order-auto-save-off.svg` {#stb04-21}
  - Next: stb04-22
- `winui/frames/STB04/22-queue-item-removed-locally.svg` {#stb04-22}

### Sequence: STB04 Group tracks in Queue {#stb04-queue-grouping}

- `winui/frames/STB04/23-queue-group-none.svg` {#stb04-23}
  - Branch: Open Group by -> stb04-24
- `winui/frames/STB04/24-queue-group-menu.svg` {#stb04-24}
  - Branch: Choose Artist -> stb04-25
  - Branch: Choose Album -> stb04-26
  - Branch: Choose Genre -> stb04-27
  - Branch: Choose Year -> stb04-28
  - Loop: Choose None or dismiss -> stb04-23
- `winui/frames/STB04/25-queue-group-artist.svg` {#stb04-25}
  - Loop: Choose None -> stb04-23
- `winui/frames/STB04/26-queue-group-album.svg` {#stb04-26}
  - Loop: Choose None -> stb04-23
- `winui/frames/STB04/27-queue-group-genre.svg` {#stb04-27}
  - Loop: Choose None -> stb04-23
- `winui/frames/STB04/28-queue-group-year.svg` {#stb04-28}
  - Loop: Choose None -> stb04-23

### Sequence: STB04 Fit a column and wrap text in Queue {#stb04-queue-column-fit-wrap}

- `winui/frames/STB04/29-queue-column-ready.svg`
- `winui/frames/STB04/30-queue-column-fitted.svg`
- `winui/frames/STB04/31-queue-column-wrapped.svg`

### Sequence: STB05 Validate and activate the CLI engine

- `winui/SCR19.svg`
- `winui/frames/STB05/01-built-in-engine.svg`
- `winui/frames/STB05/02-cli-profile-draft.svg`
- `winui/frames/STB05/03-cli-profile-validated.svg`
- `winui/frames/STB05/04-switch-preview.svg`
- `winui/frames/STB05/05-cli-engine-awaits-play.svg`
- `winui/frames/STB05/06-cli-transport-playing.svg`

### Sequence: STB06 Install, trust and use an extension

- `winui/frames/STB06/01-package-selected.svg`
- `winui/frames/STB06/02-package-trust-review.svg`
- `winui/frames/STB06/03-plugin-enabled.svg`
- `winui/frames/STB06/04-approved-extension-panel.svg`
- `winui/frames/STB06/05-extension-command-complete.svg`

### Sequence: STB07 Override a shared preference and inherit it again {#stb07-override-a-shared-preference-and-inherit-it-again}

- `winui/frames/STB07/01-settings-categories.svg` {#stb07-1}
  - Branch: Open Appearance -> stb07-2
  - Branch: Open Notifications -> stb07-6
- `winui/frames/STB07/02-theme-inherited.svg` {#stb07-2}
  - Next: stb07-3
- `winui/frames/STB07/03-theme-draft.svg` {#stb07-3}
  - Next: stb07-4
- `winui/frames/STB07/04-theme-local-override.svg` {#stb07-4}
  - Next: stb07-5
- `winui/frames/STB07/05-theme-inherited-again.svg` {#stb07-5}
  - Loop: Choose Dark again -> stb07-3
- `winui/frames/STB07/06-notifications-settings.svg` {#stb07-6}
  - Next: stb07-7
- `winui/frames/STB07/07-reset-preview.svg` {#stb07-7}
  - Next: stb07-8
- `winui/frames/STB07/08-notification-defaults-restored.svg` {#stb07-8}

### Sequence: STB07 Reset local notification preferences

- `winui/frames/STB07/06-notifications-settings.svg`
- `winui/frames/STB07/07-reset-preview.svg`
- `winui/frames/STB07/08-notification-defaults-restored.svg`

### Sequence: STB07 Navigate Settings at minimum width {#stb07-navigate-settings-at-minimum-width}

- `winui/frames/STB07/09-compact-appearance.svg`
- `winui/frames/STB07/10-compact-categories-open.svg`
- `winui/frames/STB07/11-compact-playback-selected.svg`
- `winui/frames/STB07/12-compact-library-paths.svg`

### Sequence: STB08 Open the host and import an album {#stb08-open-the-host-and-import-an-album}

- `winui/frames/STB08/01-host-settings.svg` {#stb08-1}
  - Next: stb08-2
  - Branch: Edit import defaults -> stb08-12
- `winui/frames/STB08/02-existing-library.svg` {#stb08-2}
  - Branch: Open library and import an album -> stb08-3
  - Branch: Open library and edit an existing track -> stb08-7
- `winui/frames/STB08/03-select-import-files.svg` {#stb08-3}
  - Next: stb08-4
- `winui/frames/STB08/04-upload-copies.svg` {#stb08-4}
  - Next: stb08-5
- `winui/frames/STB08/05-review-autotag.svg` {#stb08-5}
  - Branch: Use match -> stb08-6
  - Branch: Keep tags -> stb08-10
  - Branch: Skip -> stb08-11
- `winui/frames/STB08/06-import-published.svg` {#stb08-6}
- `winui/frames/STB08/07-edit-existing-tags.svg` {#stb08-7}
  - Next: stb08-8
- `winui/frames/STB08/08-tag-draft-changed.svg` {#stb08-8}
  - Next: stb08-9
- `winui/frames/STB08/09-tag-edit-published.svg` {#stb08-9}

- `winui/frames/STB08/10-original-tags-imported.svg` {#stb08-10}
- `winui/frames/STB08/11-album-import-skipped.svg` {#stb08-11}
- `winui/frames/STB08/12-import-defaults-editor.svg` {#stb08-12}
  - Branch: Choose Keep existing tags -> stb08-13
  - Loop: Cancel edit -> stb08-1
- `winui/frames/STB08/13-import-defaults-draft.svg` {#stb08-13}
  - Branch: Save import defaults -> stb08-14
  - Loop: Cancel edit -> stb08-1
- `winui/frames/STB08/14-import-defaults-saved.svg` {#stb08-14}
  - Branch: View configuration -> stb08-2

### Sequence: STB08 Edit an existing track

- `winui/frames/STB08/07-edit-existing-tags.svg`
- `winui/frames/STB08/08-tag-draft-changed.svg`
- `winui/frames/STB08/09-tag-edit-published.svg`

### Sequence: STB09 Register, replicate and resolve a conflict {#stb09-register-replicate-and-resolve-a-conflict}

- `winui/frames/STB09/01-first-desktop-registered.svg` {#stb09-1}
  - Next: stb09-2
- `winui/frames/STB09/02-register-travel-laptop.svg` {#stb09-2}
  - Next: stb09-3
- `winui/frames/STB09/03-desktop-registered.svg` {#stb09-3}
  - Branch: Continue to offline replication -> stb09-4
  - Branch: Manage Travel laptop access -> stb09-8
- `winui/frames/STB09/04-offline-playlist-edited.svg` {#stb09-4}
  - Next: stb09-5
- `winui/frames/STB09/05-records-catching-up.svg` {#stb09-5}
  - Next: stb09-6
- `winui/frames/STB09/06-compare-offline-draft.svg` {#stb09-6}
  - Branch: Keep host -> stb09-11
  - Branch: Reapply local -> stb09-7
- `winui/frames/STB09/07-local-draft-reapplied.svg` {#stb09-7}
- `winui/frames/STB09/08-select-travel-laptop.svg` {#stb09-8}
  - Next: stb09-9
- `winui/frames/STB09/09-review-revocation.svg` {#stb09-9}
  - Branch: Confirm Revoke -> stb09-10
  - Loop: Cancel revocation -> stb09-8
- `winui/frames/STB09/10-desktop-revoked.svg` {#stb09-10}

- `winui/frames/STB09/11-host-playlist-kept-after-catch-up.svg` {#stb09-11}

### Sequence: STB09 Revoke a registered desktop

- `winui/frames/STB09/08-select-travel-laptop.svg`
- `winui/frames/STB09/09-review-revocation.svg`
- `winui/frames/STB09/10-desktop-revoked.svg`

### Sequence: STB10 Build a sync list or manage device sync {#stb10-pair-and-sync-an-android-device}

- `winui/frames/STB10/15-sync-list-open.svg` {#stb10-15}
  - Branch: Drag selected tracks -> stb10-16
  - Branch: Drag a saved playlist -> stb10-21
  - Branch: Add selected -> stb10-17
  - Branch: Manage devices and shares -> stb10-1
- `winui/frames/STB10/16-sync-tracks-dragging.svg` {#stb10-16}
  - Next: stb10-17
- `winui/frames/STB10/17-sync-list-populated.svg` {#stb10-17}
  - Next: stb10-18
- `winui/frames/STB10/18-sync-list-export-preview.svg` {#stb10-18}
  - Branch: Start sync -> stb10-19
  - Loop: Cancel preview and edit the list -> stb10-17
- `winui/frames/STB10/19-sync-list-transferring.svg` {#stb10-19}
  - Next: stb10-20
- `winui/frames/STB10/20-sync-list-complete.svg` {#stb10-20}

- `winui/frames/STB10/21-playlist-dragging-to-sync.svg` {#stb10-21}
  - Next: stb10-22
- `winui/frames/STB10/22-playlist-staged-for-sync.svg` {#stb10-22}
  - Next: stb10-23
- `winui/frames/STB10/23-playlist-sync-export-preview.svg` {#stb10-23}
  - Branch: Start playlist sync -> stb10-24
  - Loop: Cancel preview and edit the list -> stb10-22
- `winui/frames/STB10/24-playlist-sync-transferring.svg` {#stb10-24}
  - Next: stb10-25
- `winui/frames/STB10/25-playlist-sync-complete.svg` {#stb10-25}

- `winui/frames/STB10/01-sync-overview.svg` {#stb10-1}
  - Branch: Pair an Android peer -> stb10-2
  - Branch: Open PC Mirrors -> stb10-10
  - Branch: Inspect a transfer error already reported for Pixel 6 -> stb10-13
  - Loop: Edit the sync list and select tracks -> stb10-15
- `winui/frames/STB10/02-pair-android-peer.svg` {#stb10-2}
  - Next: stb10-3
- `winui/frames/STB10/03-choose-android-layout.svg` {#stb10-3}
  - Next: stb10-4
- `winui/frames/STB10/04-publishable-export.svg` {#stb10-4}
  - Next: stb10-5
- `winui/frames/STB10/05-confirm-owned-removal.svg` {#stb10-5}
  - Next: stb10-6
- `winui/frames/STB10/06-owned-removal-approved.svg` {#stb10-6}
  - Next: stb10-7
- `winui/frames/STB10/07-android-transferring.svg` {#stb10-7}
  - Branch: Transfer completes -> stb10-8
  - Branch: Receiving folder becomes unavailable -> stb10-13
- `winui/frames/STB10/08-android-transfer-complete.svg` {#stb10-8}
- `winui/frames/STB10/10-mirror-transferring.svg` {#stb10-10}
  - Next: stb10-11
- `winui/frames/STB10/11-mirror-paused.svg` {#stb10-11}
  - Next: stb10-12
- `winui/frames/STB10/12-mirror-resumed.svg` {#stb10-12}
- `winui/frames/STB10/13-receiving-folder-error.svg` {#stb10-13}
  - Next: stb10-14
- `winui/frames/STB10/14-receiving-folder-restored.svg` {#stb10-14}
  - Next: stb10-8

### Sequence: STB10 Pause and resume a PC mirror

- `winui/frames/STB10/09-sync-defaults.svg`
- `winui/frames/STB10/01-sync-overview.svg`
- `winui/frames/STB10/10-mirror-transferring.svg`
- `winui/frames/STB10/11-mirror-paused.svg`
- `winui/frames/STB10/12-mirror-resumed.svg`

### Sequence: STB10 Diagnose and retry a failed transfer

- `winui/frames/STB10/01-sync-overview.svg`
- `winui/frames/STB10/13-receiving-folder-error.svg`
- `winui/frames/STB10/14-receiving-folder-restored.svg`

### Sequence: STB11 Repair a malformed configuration {#stb11-repair-a-malformed-configuration}

- `winui/frames/STB11/01-malformed-config.svg` {#stb11-1}
  - Next: stb11-2
  - Loop: Retry while the JSON is still malformed -> stb11-1
- `winui/frames/STB11/02-config-repaired-retry-pending.svg` {#stb11-2}
  - Next: stb11-3
- `winui/frames/STB11/03-existing-catalog-restored.svg` {#stb11-3}

### Sequence: STB12 Keep the newest search result

- `winui/frames/STB12/01-search-query-a.svg`
- `winui/frames/STB12/02-search-query-b.svg`
- `winui/frames/STB12/03-newest-search-results.svg`
- `winui/frames/STB12/04-late-response-ignored.svg`

### Sequence: STB13 Browse offline and play a downloaded track {#stb13-browse-offline-and-play-a-downloaded-track}

- `winui/frames/STB13/01-cache-open-offline.svg` {#stb13-1}
  - Branch: Inspect the pending track -> stb13-2
  - Branch: Play the selected downloaded track -> stb13-4
- `winui/frames/STB13/02-pending-track-disabled.svg` {#stb13-2}
  - Next: stb13-3
- `winui/frames/STB13/03-downloaded-track-enabled.svg` {#stb13-3}
  - Next: stb13-4
- `winui/frames/STB13/04-downloaded-track-playing.svg` {#stb13-4}

### Sequence: STB13 Play downloaded audio from the cached catalog {#stb13-cached-tracks-to-now-playing}

- `winui/frames/STB13/05-tracks-host-connected.svg` {#stb13-5}
  - Next: stb13-6
- `winui/frames/STB13/06-tracks-using-cached-catalog.svg` {#stb13-6}
  - Branch: Select Night Crossing only -> stb13-7
  - Branch: Play the mixed selection -> stb13-9
  - Loop: Reconnect to the host -> stb13-5
- `winui/frames/STB13/07-pending-track-play-disabled.svg` {#stb13-7}
  - Branch: Select Harbor Lights only -> stb13-8
- `winui/frames/STB13/08-downloaded-track-ready-to-play.svg` {#stb13-8}
  - Branch: Play Harbor Lights -> stb13-9
- `winui/frames/STB13/09-downloaded-track-in-now-playing.svg` {#stb13-9}

### Sequence: STB14 Incoming deck failure {#stb14-incoming-deck-failure}

- `winui/frames/STB14/01-automatic-fade-ready.svg` {#stb14-1}
  - Next: stb14-2
- `winui/frames/STB14/02-automatic-fade-active.svg` {#stb14-2}
  - Branch: Deck B reports a read error -> stb14-3
  - Branch: Move the crossfader by hand -> stb14-4
- `winui/frames/STB14/03-deck-b-failed.svg` {#stb14-3}
- `winui/frames/STB14/04-manual-fader-takeover.svg` {#stb14-4}

### Sequence: STB14 Manual takeover

- `winui/frames/STB14/01-automatic-fade-ready.svg`
- `winui/frames/STB14/02-automatic-fade-active.svg`
- `winui/frames/STB14/04-manual-fader-takeover.svg`

### Sequence: STB15 Cancel a backend switch {#stb15-cancel-a-backend-switch}

- `winui/frames/STB15/01-switch-preview.svg` {#stb15-1}
  - Branch: Cancel -> stb15-2
  - Branch: Switch to Studio CLI -> stb15-3
- `winui/frames/STB15/02-switch-canceled.svg` {#stb15-2}
- `winui/frames/STB15/03-switch-starting.svg` {#stb15-3}
  - Branch: The CLI process exits before it is ready -> stb15-4
  - Branch: The CLI session starts successfully -> stb05-5
- `winui/frames/STB15/04-switch-process-failed.svg` {#stb15-4}
  - Branch: Cancel and leave playback stopped -> stb15-5
  - Loop: Try Switch again -> stb15-3
- `winui/frames/STB15/05-failed-switch-canceled.svg` {#stb15-5}
- `winui/frames/STB05/05-cli-engine-awaits-play.svg` {#stb05-5}
  - Next: stb05-6
- `winui/frames/STB05/06-cli-transport-playing.svg` {#stb05-6}

### Sequence: STB15 Recover from a CLI process failure

- `winui/frames/STB15/01-switch-preview.svg`
- `winui/frames/STB15/03-switch-starting.svg`
- `winui/frames/STB15/04-switch-process-failed.svg`

### Sequence: STB15 Recover after explicit Play fails {#stb15-recover-after-explicit-play}

- `winui/frames/STB05/05-cli-engine-awaits-play.svg` {#stb05-5}
  - Next: stb15-6
- `winui/frames/STB15/06-cli-now-playing-ready.svg` {#stb15-6}
  - Branch: Play and the worker exits -> stb15-7
  - Branch: Play and the worker starts playback -> stb15-8
- `winui/frames/STB15/07-cli-playback-worker-exited.svg` {#stb15-7}
  - Branch: Play again and the new worker starts playback -> stb15-8
- `winui/frames/STB15/08-cli-playback-recovered.svg` {#stb15-8}

### Sequence: STB16 Detach a stopped worker and keep playback

- `winui/frames/STB16/01-built-in-visualization-selected.svg`
- `winui/frames/STB16/02-plugin-visualization-selected.svg`
- `winui/frames/STB16/03-plugin-visualization-playing.svg`
- `winui/frames/STB16/04-plugin-visualization-detached.svg`
- `winui/frames/STB16/05-worker-timeout-details.svg`
- `winui/frames/STB16/06-worker-restarting.svg`
- `winui/frames/STB16/07-worker-restart-complete.svg`

### Sequence: STB17 Cancel conflicting reassignment {#stb17-cancel-conflicting-reassignment}

- `winui/frames/STB17/01-existing-gesture-conflict.svg` {#stb17-1}
  - Branch: Cancel and retain the old binding -> stb17-2
  - Branch: Choose another gesture -> stb17-3
- `winui/frames/STB17/02-old-binding-retained.svg` {#stb17-2}
- `winui/frames/STB17/03-capture-replacement.svg` {#stb17-3}
  - Branch: Enter Ctrl+Shift+F -> stb17-4
  - Loop: Enter the conflicting Space gesture again -> stb17-1
- `winui/frames/STB17/04-replacement-assigned.svg` {#stb17-4}

### Sequence: STB17 Choose a valid gesture

- `winui/frames/STB17/01-existing-gesture-conflict.svg`
- `winui/frames/STB17/03-capture-replacement.svg`
- `winui/frames/STB17/04-replacement-assigned.svg`

### Sequence: STB17 Handle system registration denial

- `winui/frames/STB17/05-system-shortcuts-off.svg`
- `winui/frames/STB17/06-system-shortcut-denied.svg`

### Sequence: STB18 Organize or remove selected tracks {#stb18-cancel-an-organize-preview}

- `winui/frames/STB18/05-online-tracks-selected.svg` {#stb18-5}
  - Branch: Organize files -> stb18-1
  - Branch: Remove music -> stb18-3
- `winui/frames/STB18/01-moves-ready.svg` {#stb18-1}
  - Branch: Cancel -> stb18-2
  - Branch: Confirm moves -> stb18-6
- `winui/frames/STB18/02-organize-canceled.svg` {#stb18-2}
  - Branch: Remove music -> stb18-3
  - Loop: Reopen Organize Preview -> stb18-1
- `winui/frames/STB18/03-catalog-only-removal.svg` {#stb18-3}
  - Next: stb18-4
- `winui/frames/STB18/04-catalog-records-removed.svg` {#stb18-4}
- `winui/frames/STB18/06-moves-confirmed.svg` {#stb18-6}

### Sequence: STB18 Remove the catalog records and retain audio

- `winui/frames/STB18/03-catalog-only-removal.svg`
- `winui/frames/STB18/04-catalog-records-removed.svg`

### Sequence: STB19 Rebuild the snapshot and preserve the draft {#stb19-rebuild-the-snapshot-and-preserve-the-draft}

- `winui/frames/STB19/01-expired-cursor.svg` {#stb19-1}
  - Next: stb19-2
- `winui/frames/STB19/02-snapshot-downloading.svg` {#stb19-2}
  - Next: stb19-3
- `winui/frames/STB19/03-conflict-after-snapshot.svg` {#stb19-3}
  - Branch: Keep host -> stb19-4
  - Branch: Reapply local -> stb09-7
- `winui/frames/STB19/04-host-version-kept.svg` {#stb19-4}
- `winui/frames/STB09/07-local-draft-reapplied.svg` {#stb09-7}

### Sequence: STB20 Review layout and cancel removal {#stb20-review-layout-and-cancel-removal}

- `winui/frames/STB20/01-changed-android-profile.svg` {#stb20-1}
  - Next: stb20-2
- `winui/frames/STB20/02-layout-collision-preview.svg` {#stb20-2}
  - Next: stb20-3
- `winui/frames/STB20/03-layout-changes-validated.svg` {#stb20-3}
  - Next: stb20-4
- `winui/frames/STB20/04-owned-path-confirmation.svg` {#stb20-4}
  - Branch: Cancel removal -> stb20-5
  - Branch: Acknowledge the owned path removal -> stb20-6
- `winui/frames/STB20/05-previous-export-retained.svg` {#stb20-5}
  - Loop: Select layout and choose the proposed profile again -> stb20-1
- `winui/frames/STB20/06-approve-owned-removal.svg` {#stb20-6}
  - Branch: Confirm and finish publishing -> stb20-9
  - Branch: Publication is interrupted -> stb20-7
- `winui/frames/STB20/07-publication-interrupted.svg` {#stb20-7}
  - Next: stb20-8
- `winui/frames/STB20/08-owned-paths-reconciled.svg` {#stb20-8}

- `winui/frames/STB20/09-export-published.svg` {#stb20-9}

### Sequence: STB20 Recover an interrupted publication

- `winui/frames/STB20/03-layout-changes-validated.svg`
- `winui/frames/STB20/04-owned-path-confirmation.svg`
- `winui/frames/STB20/06-approve-owned-removal.svg`
- `winui/frames/STB20/07-publication-interrupted.svg`
- `winui/frames/STB20/08-owned-paths-reconciled.svg`

### Sequence: STB21 Enter Sync from each player presentation {#stb21-arrive-from-normal}

- `winui/frames/STB21/10-player-presentation-chooser.svg` {#stb21-10}
  - Branch: Choose Normal -> stb21-1
  - Branch: Choose Minimum -> stb21-4
  - Branch: Choose Bounded Visualization -> stb21-5
  - Branch: Choose Full Visualization -> stb21-6
  - Branch: Open Library and edit a playlist draft -> stb21-7
- `winui/frames/STB21/01-normal-before-arrival.svg` {#stb21-1}
  - Next: stb21-2
- `winui/frames/STB21/02-android-arrival-sync.svg` {#stb21-2}
  - Next: stb21-3
- `winui/frames/STB21/03-android-arrival-playback-continues.svg` {#stb21-3}
- `winui/frames/STB21/04-minimum-before-arrival.svg` {#stb21-4}
  - Next: stb21-2
- `winui/frames/STB21/05-bounded-before-arrival.svg` {#stb21-5}
  - Next: stb21-2
- `winui/frames/STB21/06-full-before-arrival.svg` {#stb21-6}
  - Next: stb21-2
- `winui/frames/STB21/07-draft-before-android-arrival.svg` {#stb21-7}
  - Next: stb21-8
- `winui/frames/STB21/08-arrival-keeps-window-owned-draft.svg` {#stb21-8}
  - Next: stb21-9
- `winui/frames/STB21/09-sync-visible-after-draft-saved.svg` {#stb21-9}
  - Next: stb21-3

### Sequence: STB21 Arrive from Minimum

- `winui/frames/STB21/04-minimum-before-arrival.svg`
- `winui/frames/STB21/02-android-arrival-sync.svg`
- `winui/frames/STB21/03-android-arrival-playback-continues.svg`

### Sequence: STB21 Arrive from Bounded Visualization

- `winui/frames/STB21/05-bounded-before-arrival.svg`
- `winui/frames/STB21/02-android-arrival-sync.svg`
- `winui/frames/STB21/03-android-arrival-playback-continues.svg`

### Sequence: STB21 Arrive from Full Visualization

- `winui/frames/STB21/06-full-before-arrival.svg`
- `winui/frames/STB21/02-android-arrival-sync.svg`
- `winui/frames/STB21/03-android-arrival-playback-continues.svg`

### Sequence: STB21 Arrive with an open playlist draft

- `winui/frames/STB21/07-draft-before-android-arrival.svg`
- `winui/frames/STB21/08-arrival-keeps-window-owned-draft.svg`
- `winui/frames/STB21/09-sync-visible-after-draft-saved.svg`

### Sequence: STB21 Android reconnect opens the Library Sync list {#stb21-arrive-in-library-sync-list}

- `winui/frames/STB21/11-presentation-chooser.svg` {#stb21-11}
  - Branch: Choose Normal -> stb21-12
  - Branch: Choose Minimum -> stb21-13
  - Branch: Choose Bounded Visualization -> stb21-14
  - Branch: Choose Full Visualization -> stb21-15
- `winui/frames/STB21/12-normal-before-reconnect.svg` {#stb21-12}
  - Next: stb21-16
- `winui/frames/STB21/13-minimum-before-reconnect.svg` {#stb21-13}
  - Next: stb21-16
- `winui/frames/STB21/14-bounded-before-reconnect.svg` {#stb21-14}
  - Next: stb21-16
- `winui/frames/STB21/15-full-before-reconnect.svg` {#stb21-15}
  - Next: stb21-16
- `winui/frames/STB21/16-library-sync-peer-selected.svg` {#stb21-16}
  - Next: stb21-17
- `winui/frames/STB21/17-library-sync-playback-continues.svg` {#stb21-17}

### Sequence: STB21 Android reconnect during a playlist edit {#stb21-reconnect-with-retained-draft}

- `winui/frames/STB21/18-inline-draft-before-reconnect.svg`
- `winui/frames/STB21/19-library-sync-with-focused-draft.svg`
- `winui/frames/STB21/20-library-sync-after-saving-draft.svg`
- `winui/frames/STB21/21-library-sync-saved-playlist-and-playback.svg`

### Sequence: STB22 Review and resolve a local library edit batch {#stb22-review-and-resolve-library-batch}

- `winui/frames/STB22/01-batch-mode-off.svg` {#stb22-1}
  - Next: stb22-2
- `winui/frames/STB22/02-batch-mode-on.svg` {#stb22-2}
  - Next: stb22-3
  - Loop: Turn batch mode off with no pending edits -> stb22-1
- `winui/frames/STB22/03-local-edits-staged.svg` {#stb22-3}
  - Branch: Review changes -> stb22-4
  - Branch: Turn batch mode off -> stb22-5
- `winui/frames/STB22/04-review-library-changes.svg` {#stb22-4}
  - Branch: Commit batch -> stb22-6
  - Loop: Revert batch and keep batch mode on -> stb22-2
  - Loop: Cancel and keep the pending changes -> stb22-3
- `winui/frames/STB22/05-review-before-turning-off.svg` {#stb22-5}
  - Branch: Commit batch -> stb22-10
  - Branch: Revert batch -> stb22-9
  - Loop: Cancel and keep the pending changes -> stb22-3
- `winui/frames/STB22/06-commit-in-progress.svg` {#stb22-6}
  - Next: stb22-7
- `winui/frames/STB22/07-committed-mode-on.svg` {#stb22-7}
- `winui/frames/STB22/08-committed-mode-off.svg` {#stb22-8}
- `winui/frames/STB22/09-reverted-mode-off.svg` {#stb22-9}
- `winui/frames/STB22/10-approve-and-exit-pending.svg` {#stb22-10}
  - Next: stb22-8

### Sequence: STB22 Resume an approved batch with a guided import {#stb22-resume-approved-library-batch}

- `winui/frames/STB22/11-approved-batch-pending.svg` {#stb22-11}
  - Next: stb22-12
- `winui/frames/STB22/12-review-approved-batch.svg` {#stb22-12}
  - Branch: Review import choices -> stb22-13
  - Loop: Cancel and keep the approved batch pending -> stb22-11
- `winui/frames/STB22/13-choose-import-action.svg` {#stb22-13}
  - Branch: Use this match -> stb22-14
  - Branch: Keep existing tags -> stb22-15
  - Branch: Skip this import -> stb22-16
  - Loop: Refresh import choices -> stb22-13
  - Loop: Cancel and keep the approved batch pending -> stb22-11
- `winui/frames/STB22/14-import-match-selected.svg` {#stb22-14}
  - Branch: Resume commit -> stb22-8
- `winui/frames/STB22/15-import-keep-tags.svg` {#stb22-15}
  - Branch: Resume commit -> stb22-8
- `winui/frames/STB22/16-import-skipped.svg` {#stb22-16}
  - Branch: Resume commit -> stb22-8
- `winui/frames/STB22/08-committed-mode-off.svg` {#stb22-8}

### Sequence: STB22 Review and publish two playlist changes {#stb22-review-and-publish-playlists}

- `winui/frames/STB22/17-playlist-batch-disabled.svg` {#stb22-17}
  - Next: stb22-18
- `winui/frames/STB22/18-playlist-batch-enabled.svg` {#stb22-18}
  - Next: stb22-19
- `winui/frames/STB22/19-two-playlists-staged.svg` {#stb22-19}
  - Branch: Review changes and keep batch mode on -> stb22-20
  - Branch: Turn batch mode off -> stb22-22
- `winui/frames/STB22/20-playlist-batch-review.svg` {#stb22-20}
  - Loop: Cancel and keep both changes staged -> stb22-19
  - Branch: Revert batch -> stb22-21
- `winui/frames/STB22/21-playlist-batch-reverted.svg` {#stb22-21}
- `winui/frames/STB22/22-playlist-review-before-turning-off.svg` {#stb22-22}
  - Branch: Commit batch -> stb22-23
- `winui/frames/STB22/23-playlist-approval-pending.svg` {#stb22-23}
  - Next: stb22-24
- `winui/frames/STB22/24-playlist-batch-committed.svg` {#stb22-24}
  - Next: stb22-25
- `winui/frames/STB22/25-committed-playlists-in-library.svg` {#stb22-25}

