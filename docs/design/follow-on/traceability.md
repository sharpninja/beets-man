# Follow-on UI traceability

The titles in the Asset Review catalog identify visible application states. The QBrain use-case criteria and planned contract cases are defined in the [requirement inventory](../../stage-0/follow-on-requirements.json).

| QBrain use case | Storyboard | Frame | Step or branch | Functional criteria |
| --- | --- | --- | --- | --- |
| 20026 | `obs-music-grid` | [grid-library](frames/grid-library.svg) | Main 1 · Open Library | `FR-MUSICGRID-001#ac-shared-control` |
| 20026 | `obs-music-grid` | [grid-fit](frames/grid-fit.svg) | Main 2 · Fit Title to its heading and loaded cell values using the divider | `FR-MUSICGRID-001#ac-shared-control` |
| 20026 | `obs-music-grid` | [grid-wrap](frames/grid-wrap.svg) | Main 2 · Resize a column and wrap the cell at its allowed width | `FR-MUSICGRID-001#ac-shared-control` |
| 20026 | `obs-music-grid` | [grid-last](frames/grid-last.svg) | Main 2 · Reach the last result in one scrollable grid | `FR-MUSICGRID-001#ac-continuous-scroll` |
| 20026 | `obs-music-grid` | [grid-grouped](frames/grid-grouped.svg) | Main 2 · Group from the Library navigation | `FR-MUSICGRID-001#ac-library-navigation-grouping` |
| 20026 | `obs-music-grid` | [grid-group-selected](frames/grid-group-selected.svg) | Main 3 · Select all members via the group header | `FR-MUSICGRID-001#ac-select-drag-group` |
| 20026 | `obs-music-grid` | [grid-group-dropped](frames/grid-group-dropped.svg) | Main 3 · Drop the group into the playlist draft | `FR-MUSICGRID-001#ac-select-drag-group` |
| 20026 | `obs-music-grid` | [grid-search](frames/grid-search.svg) | Alternate · Open Search while Artists is loading | `FR-DESKTOPNAV-001#ac-latest-navigation`, `FR-MUSICGRID-001#ac-shared-control` |
| 20026 | `obs-music-grid` | [grid-search-after-stale](frames/grid-search-after-stale.svg) | Alternate · Retain the same search after the earlier Artists response | `FR-DESKTOPNAV-001#ac-latest-navigation`, `FR-MUSICGRID-001#ac-shared-control` |
| 20026 | `obs-music-grid` | [grid-playlist](frames/grid-playlist.svg) | Main 1 · Resolve the saved playlist with repeated occurrences | `FR-MUSICGRID-001#ac-shared-control` |
| 20026 | `obs-music-grid` | [grid-rating](frames/grid-rating.svg) | Main 3 · Set and show rating on the track | `FR-MUSICGRID-001#ac-rating` |
| 20026 | `obs-music-grid` | [grid-rating-stale](frames/grid-rating-stale.svg) | Alternate · Keep the last accepted rating and offer recovery | `FR-MUSICGRID-001#ac-rating` |
| 20026 | `obs-music-grid` | [grid-rating-review](frames/grid-rating-review.svg) | Main 3 · Review a local rating in the existing batch workflow | `FR-MUSICGRID-001#ac-rating-batch` |
| 20026 | `obs-music-grid` | [grid-queue](frames/grid-queue.svg) | Main 1 · Queue retains independent grouping | `FR-MUSICGRID-001#ac-shared-control`, `FR-MUSICGRID-001#ac-library-navigation-grouping` |
| 20027 | `obs-shortcuts` | [shortcuts-list](frames/shortcuts-list.svg) | Main 1 · Find Assign in the shortcut row | `FR-DESKTOPNAV-001#ac-discoverable-assignment` |
| 20027 | `obs-shortcuts` | [shortcuts-capture](frames/shortcuts-capture.svg) | Main 2 · Capture the gesture with focus | `FR-DESKTOPNAV-001#ac-capture-owns-keys` |
| 20027 | `obs-shortcuts` | [shortcuts-denied](frames/shortcuts-denied.svg) | Alternate · Keep accepted shortcut on conflict or denial | `FR-DESKTOPNAV-001#ac-capture-owns-keys` |
| 20027 | `obs-shortcuts` | [shortcuts-saved](frames/shortcuts-saved.svg) | Main 3 · Save and resume normal dispatch | `FR-DESKTOPNAV-001#ac-discoverable-assignment`, `FR-DESKTOPNAV-001#ac-capture-owns-keys` |
| 20027 | `obs-shortcuts` | [shortcuts-nav](frames/shortcuts-nav.svg) | Alternate · Keep the newest destination after fast navigation | `FR-DESKTOPNAV-001#ac-latest-navigation` |
| 20029 | `obs-native-library` | [native-splash](frames/native-splash.svg) | Main 1 · Show the app icon, brand, and clickable repository link | `FR-NATIVELIBRARY-001#ac-startup-experience` |
| 20029 | `obs-native-library` | [native-catalog-repair](frames/native-catalog-repair.svg) | Alternate · Recover the unavailable catalog identified at startup | `FR-NATIVELIBRARY-001#ac-startup-experience`, `FR-NATIVELIBRARY-001#ac-inspection` |
| 20029 | `obs-native-library` | [native-catalog-selected](frames/native-catalog-selected.svg) | Alternate · Verify the replacement catalog before opening it | `FR-NATIVELIBRARY-001#ac-startup-experience`, `FR-NATIVELIBRARY-001#ac-native-readonly-open` |
| 20029 | `obs-native-library` | [native-profile](frames/native-profile.svg) | Main 1 · Discover or select native paths in the light theme | `FR-NATIVELIBRARY-001#ac-native-readonly-open`, `FR-NATIVELIBRARY-001#ac-startup-experience` |
| 20029 | `obs-native-library` | [native-profile-hover](frames/native-profile-hover.svg) | Main 1 · Show the hovered action in the light theme | `FR-NATIVELIBRARY-001#ac-native-readonly-open`, `FR-NATIVELIBRARY-001#ac-startup-experience` |
| 20029 | `obs-native-library` | [native-profile-pressed](frames/native-profile-pressed.svg) | Main 1 · Show the pressed action in the light theme | `FR-NATIVELIBRARY-001#ac-native-readonly-open`, `FR-NATIVELIBRARY-001#ac-startup-experience` |
| 20029 | `obs-native-library` | [native-profile-dark](frames/native-profile-dark.svg) | Main 1 · Discover or select native paths in the dark theme | `FR-NATIVELIBRARY-001#ac-native-readonly-open`, `FR-NATIVELIBRARY-001#ac-startup-experience` |
| 20029 | `obs-native-library` | [native-profile-dark-hover](frames/native-profile-dark-hover.svg) | Main 1 · Show the hovered action in the dark theme | `FR-NATIVELIBRARY-001#ac-native-readonly-open`, `FR-NATIVELIBRARY-001#ac-startup-experience` |
| 20029 | `obs-native-library` | [native-profile-dark-pressed](frames/native-profile-dark-pressed.svg) | Main 1 · Show the pressed action in the dark theme | `FR-NATIVELIBRARY-001#ac-native-readonly-open`, `FR-NATIVELIBRARY-001#ac-startup-experience` |
| 20029 | `obs-native-library` | [native-repair](frames/native-repair.svg) | Alternate · Repair invalid configuration or unavailable catalog | `FR-NATIVELIBRARY-001#ac-startup-experience`, `FR-NATIVELIBRARY-001#ac-inspection` |
| 20029 | `obs-native-library` | [native-migrate](frames/native-migrate.svg) | Alternate · Select a native catalog and review uncertain references | `FR-NATIVELIBRARY-001#ac-legacy-selection` |
| 20029 | `obs-native-library` | [native-browse](frames/native-browse.svg) | Main 2 · Show native albums and singletons | `FR-NATIVELIBRARY-001#ac-native-readonly-open` |
| 20029 | `obs-native-library` | [native-settings](frames/native-settings.svg) | Main 2 · Inspect effective includes, provider and path settings | `FR-NATIVELIBRARY-001#ac-effective-config` |
| 20029 | `obs-native-library` | [native-query](frames/native-query.svg) | Main 3 · Select the full native query result | `FR-NATIVELIBRARY-001#ac-native-query` |
| 20029 | `obs-native-library` | [native-bulk-review](frames/native-bulk-review.svg) | Main 3 · Review the exact targets and chosen write direction | `FR-NATIVELIBRARY-001#ac-bulk-review`, `FR-NATIVELIBRARY-001#ac-native-update-write` |
| 20029 | `obs-native-library` | [native-bulk-paths-a](frames/native-bulk-paths-a.svg) | Main 3 · Inspect the first reviewed file paths | `FR-NATIVELIBRARY-001#ac-bulk-review` |
| 20029 | `obs-native-library` | [native-bulk-paths-b](frames/native-bulk-paths-b.svg) | Main 3 · Scroll through the same approved set | `FR-NATIVELIBRARY-001#ac-bulk-review` |
| 20029 | `obs-native-library` | [native-bulk-paths-c](frames/native-bulk-paths-c.svg) | Main 3 · Inspect the last reviewed file paths | `FR-NATIVELIBRARY-001#ac-bulk-review` |
| 20029 | `obs-native-library` | [native-stale](frames/native-stale.svg) | Alternate · Reject a stale native write | `FR-NATIVELIBRARY-001#ac-bulk-review`, `FR-NATIVELIBRARY-001#ac-native-update-write` |
| 20029 | `obs-native-library` | [native-organize](frames/native-organize.svg) | Main 3 · Distinguish organization, catalog removal, and audio deletion | `FR-NATIVELIBRARY-001#ac-organize-remove` |
| 20029 | `obs-native-library` | [native-delete-review](frames/native-delete-review.svg) | Alternate · Confirm the exact audio deletion | `FR-NATIVELIBRARY-001#ac-organize-remove` |
| 20029 | `obs-native-library` | [native-delete-result](frames/native-delete-result.svg) | Alternate · Report exact catalog and file effects | `FR-NATIVELIBRARY-001#ac-organize-remove` |
| 20029 | `obs-native-library` | [native-after-delete](frames/native-after-delete.svg) | Alternate · Open Water and the Library reflect the committed removal | `FR-NATIVELIBRARY-001#ac-organize-remove` |
| 20029 | `obs-native-library` | [native-import](frames/native-import.svg) | Main 3 · Choose import, retagging and match behavior | `FR-NATIVELIBRARY-001#ac-import-retag`, `FR-NATIVELIBRARY-001#ac-effective-config` |
| 20029 | `obs-native-library` | [native-import-provider](frames/native-import-provider.svg) | Alternate · Recover an unsupported guided-import provider | `FR-NATIVELIBRARY-001#ac-import-retag`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20029 | `obs-native-library` | [native-import-provider-match](frames/native-import-provider-match.svg) | Alternate · Review the chosen provider and exact proposed album | `FR-NATIVELIBRARY-001#ac-import-retag`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20029 | `obs-native-library` | [native-import-matched-result](frames/native-import-matched-result.svg) | Alternate · Show only the selected album match and files | `FR-NATIVELIBRARY-001#ac-import-retag`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20029 | `obs-native-library` | [native-import-embedded](frames/native-import-embedded.svg) | Alternate · Review retained embedded tags without a lookup | `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20029 | `obs-native-library` | [native-import-embedded-result](frames/native-import-embedded-result.svg) | Alternate · Report only the selected folder and embedded metadata | `FR-NATIVELIBRARY-001#ac-import-retag`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20029 | `obs-native-library` | [native-import-result](frames/native-import-result.svg) | Main 3 · Report imported, retagged, skipped and failed items | `FR-NATIVELIBRARY-001#ac-import-retag` |
| 20029 | `obs-native-library` | [native-inspect](frames/native-inspect.svg) | Main 3 · Read statistics, native fields and refresh state | `FR-NATIVELIBRARY-001#ac-inspection`, `FR-NATIVELIBRARY-001#ac-native-update-write` |
| 20030 | `obs-replicas` | [replica-discovery](frames/replica-discovery.svg) | Main 1 · Discover and distinguish desktops | `FR-LIBRARYREPLICA-001#ac-direct-discovery` |
| 20030 | `obs-replicas` | [replica-agree](frames/replica-agree.svg) | Main 1 · Approve the exact identities, library, and permissions | `FR-LIBRARYREPLICA-001#ac-mutual-enrollment` |
| 20030 | `obs-replicas` | [replica-host](frames/replica-host.svg) | Main 1 · Enroll the same complete copy through a registered host | `FR-LIBRARYREPLICA-001#ac-full-replica`, `FR-LIBRARYREPLICA-001#ac-mutual-enrollment` |
| 20030 | `obs-replicas` | [replica-host-pending](frames/replica-host-pending.svg) | Main 2 · Show native records before their audio is verified | `FR-LIBRARYREPLICA-001#ac-native-pending-track`, `FR-LIBRARYREPLICA-001#ac-baseline-resume` |
| 20030 | `obs-replicas` | [replica-host-local](frames/replica-host-local.svg) | Main 3 · Edit and play from the complete local replica offline | `FR-LIBRARYREPLICA-001#ac-full-replica`, `FR-LIBRARYREPLICA-001#ac-durable-reconciliation` |
| 20030 | `obs-replicas` | [replica-host-revoke](frames/replica-host-revoke.svg) | Alternate · Revoke the enrolled registered host and retain accepted local data | `FR-LIBRARYREPLICA-001#ac-mutual-enrollment` |
| 20030 | `obs-replicas` | [replica-denied](frames/replica-denied.svg) | Alternate · Prevent stale or incomplete agreement from granting access | `FR-LIBRARYREPLICA-001#ac-mutual-enrollment` |
| 20030 | `obs-replicas` | [replica-pending](frames/replica-pending.svg) | Main 2 · Show native records before their audio is verified | `FR-LIBRARYREPLICA-001#ac-native-pending-track`, `FR-LIBRARYREPLICA-001#ac-baseline-resume` |
| 20030 | `obs-replicas` | [replica-retry](frames/replica-retry.svg) | Alternate · Resume transfer without replacing local content | `FR-LIBRARYREPLICA-001#ac-baseline-resume` |
| 20030 | `obs-replicas` | [replica-local](frames/replica-local.svg) | Main 3 · Edit and play from the complete local replica offline | `FR-LIBRARYREPLICA-001#ac-full-replica`, `FR-LIBRARYREPLICA-001#ac-durable-reconciliation` |
| 20030 | `obs-replicas` | [replica-batch](frames/replica-batch.svg) | Main 3 · Review local changes before sending them | `FR-LIBRARYREPLICA-001#ac-local-review` |
| 20030 | `obs-replicas` | [replica-batch-committed](frames/replica-batch-committed.svg) | Main 3 · Show the accepted local value and pending delivery | `FR-LIBRARYREPLICA-001#ac-local-review` |
| 20030 | `obs-replicas` | [replica-batch-reverted](frames/replica-batch-reverted.svg) | Alternate · Show the original value after reverting the batch | `FR-LIBRARYREPLICA-001#ac-local-review` |
| 20030 | `obs-replicas` | [replica-conflict](frames/replica-conflict.svg) | Main 3 · Preserve both variants and reconcile reviewed edits | `FR-LIBRARYREPLICA-001#ac-durable-reconciliation` |
| 20030 | `obs-replicas` | [replica-resolved](frames/replica-resolved.svg) | Main 3 · Show convergence after the resolution is verified | `FR-LIBRARYREPLICA-001#ac-durable-reconciliation` |
| 20030 | `obs-replicas` | [replica-resolved-peer](frames/replica-resolved-peer.svg) | Main 3 · Show convergence after keeping the peer genre | `FR-LIBRARYREPLICA-001#ac-durable-reconciliation` |
| 20030 | `obs-replicas` | [replica-conflict-deferred](frames/replica-conflict-deferred.svg) | Alternate · Preserve both variants for later review | `FR-LIBRARYREPLICA-001#ac-durable-reconciliation` |
| 20030 | `obs-replicas` | [replica-revoke](frames/replica-revoke.svg) | Alternate · Stop exchange and retain accepted local data | `FR-LIBRARYREPLICA-001#ac-mutual-enrollment` |
| 20030 | `obs-replicas` | [replica-revoked-local](frames/replica-revoked-local.svg) | Main 3 · Keep the local library available after revocation | `FR-LIBRARYREPLICA-001#ac-full-replica`, `FR-LIBRARYREPLICA-001#ac-mutual-enrollment` |
| 20030 | `obs-replicas` | [replica-snapshot](frames/replica-snapshot.svg) | Alternate · Use the separate read-only recovery snapshot | `FR-LIBRARYREPLICA-001#ac-recovery-snapshot` |
| 20031 | `obs-media` | [media-jobs](frames/media-jobs.svg) | Main 1 · Select disc or local media | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-cd](frames/media-cd.svg) | Main 2 · Review disc match and compilation metadata | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20031 | `obs-media` | [media-provider-unsupported](frames/media-provider-unsupported.svg) | Alternate · Disclose unsupported CD lookup and offer recovery | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20031 | `obs-media` | [media-manual-tags](frames/media-manual-tags.svg) | Alternate · Enter local disc tags and resume verification | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20031 | `obs-media` | [media-audio](frames/media-audio.svg) | Main 1 · Choose an audio file and discovered conversion settings | `FR-MEDIAWORKFLOW-001#ac-convert-extract`, `FR-MEDIAWORKFLOW-001#ac-runtime-capabilities` |
| 20031 | `obs-media` | [media-converted](frames/media-converted.svg) | Main 3 · Verify the converted audio and preserved source | `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-video](frames/media-video.svg) | Main 1 · Choose a specific stream and import option | `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-extraction-ready](frames/media-extraction-ready.svg) | Main 3 · Hand off the extracted stream to beets | `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-native-review](frames/media-native-review.svg) | Main 3 · Receive the exact verified output in regular beets import | `FR-MEDIAWORKFLOW-001#ac-convert-extract`, `FR-NATIVELIBRARY-001#ac-import-retag` |
| 20031 | `obs-media` | [media-native-result](frames/media-native-result.svg) | Main 3 · Show the native import result for the selected stream | `FR-MEDIAWORKFLOW-001#ac-convert-extract`, `FR-NATIVELIBRARY-001#ac-import-retag` |
| 20031 | `obs-media` | [media-match](frames/media-match.svg) | Alternate · Correct incomplete provider metadata | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20031 | `obs-media` | [media-provider](frames/media-provider.svg) | Main 2 · Select a provider and show available capabilities | `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20031 | `obs-media` | [media-encoding](frames/media-encoding.svg) | Main 2 · Verify discovered encoding capabilities before starting | `FR-MEDIAWORKFLOW-001#ac-runtime-capabilities`, `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-file-only](frames/media-file-only.svg) | Main 3 · Disable import and save the audio file only | `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-saved](frames/media-saved.svg) | Main 3 · Show completion for the file-only extraction | `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-imported](frames/media-imported.svg) | Main 3 · Hand off a verified tagged output to native import | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-media` | [media-cd-native-review](frames/media-cd-native-review.svg) | Main 3 · Review the two verified CD files in regular native import | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-NATIVELIBRARY-001#ac-import-retag` |
| 20031 | `obs-media` | [media-cd-native-result](frames/media-cd-native-result.svg) | Main 3 · Report the two selected CD tracks and preserve their artists | `FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc`, `FR-NATIVELIBRARY-001#ac-import-retag` |
| 20031 | `obs-media` | [media-error](frames/media-error.svg) | Alternate · Keep the input and offer a meaningful retry | `FR-MEDIAWORKFLOW-001#ac-runtime-capabilities`, `FR-MEDIAWORKFLOW-001#ac-convert-extract` |
| 20031 | `obs-windows-setup` | [ffmpeg-check](frames/ffmpeg-check.svg) | Windows setup · Check installed capability before provisioning | `FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg` |
| 20031 | `obs-windows-setup` | [ffmpeg-reuse](frames/ffmpeg-reuse.svg) | Windows setup · Preserve a usable local installation | `FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg` |
| 20031 | `obs-windows-setup` | [ffmpeg-bundle](frames/ffmpeg-bundle.svg) | Windows setup · Verify the pinned offline payload | `FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg` |
| 20031 | `obs-windows-setup` | [ffmpeg-download](frames/ffmpeg-download.svg) | Windows setup · Verify the downloaded payload | `FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg` |
| 20031 | `obs-windows-setup` | [ffmpeg-ready](frames/ffmpeg-ready.svg) | Windows setup · Verify encoder availability after installation | `FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg` |
| 20032 | `obs-track-details` | [track-tags](frames/track-tags.svg) | Main 1–2 · Inspect native and embedded values for the exact file | `FR-PLAYBACKPROFILE-001#ac-track-details` |
| 20032 | `obs-track-details` | [track-versions](frames/version-links.svg) | Main 2 · Open the same confirmed exact-recording Versions list | `FR-PLAYBACKPROFILE-001#ac-track-details`, `FR-TRACKVERSION-001#ac-confirmed-versions` |
| 20032 | `obs-track-details` | [track-provider](frames/track-provider.svg) | Alternate · Recover an unsupported Track Details lookup | `FR-PLAYBACKPROFILE-001#ac-track-details`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20032 | `obs-track-details` | [track-provider-match](frames/track-provider-match.svg) | Alternate · Show the provider and proposed match for the same recording | `FR-PLAYBACKPROFILE-001#ac-track-details`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20032 | `obs-track-details` | [track-provider-draft](frames/track-provider-draft.svg) | Alternate · Place the accepted provider match in the draft | `FR-PLAYBACKPROFILE-001#ac-track-details`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20032 | `obs-track-details` | [track-provider-embedded](frames/track-provider-embedded.svg) | Alternate · Show local embedded tags for the exact recording | `FR-PLAYBACKPROFILE-001#ac-track-details`, `FR-MEDIAWORKFLOW-001#ac-explicit-provider` |
| 20032 | `obs-track-details` | [track-overrides](frames/track-overrides.svg) | Main 2 · Review measured gain, timing and inherited EQ | `FR-PLAYBACKPROFILE-001#ac-loudness`, `FR-PLAYBACKPROFILE-001#ac-crossfade-offset`, `FR-PLAYBACKPROFILE-001#ac-eq-profiles` |
| 20032 | `obs-track-details` | [track-eq](frames/track-eq.svg) | Main 3 · Apply or clear assigned EQ and inspect precedence | `FR-PLAYBACKPROFILE-001#ac-eq-profiles`, `FR-PLAYBACKPROFILE-001#ac-genre-eq` |
| 20032 | `obs-track-details` | [track-video-preference](frames/track-video-preference.svg) | Main 2 · Show the enabled extension preference for the exact recording | `FR-PLAYBACKPROFILE-001#ac-track-details`, `FR-MUSICVIDEO-001#ac-video-choice` |
| 20032 | `obs-track-details` | [track-genre](frames/track-genre.svg) | Main 3 · Control genre priority and mapping | `FR-PLAYBACKPROFILE-001#ac-genre-eq` |
| 20032 | `obs-track-details` | [track-device](frames/track-device.svg) | Alternate · Disclose actual output processing capability | `FR-PLAYBACKPROFILE-001#ac-system-processing` |
| 20032 | `obs-track-details` | [track-device-active](frames/track-device-active.svg) | Main 3 · Report verified app-stream bypass on a supported endpoint | `FR-PLAYBACKPROFILE-001#ac-system-processing` |
| 20032 | `obs-track-details` | [track-saved](frames/track-saved.svg) | Main 3 · Show accepted native and app-owned results | `FR-PLAYBACKPROFILE-001#ac-track-details`, `FR-PLAYBACKPROFILE-001#ac-loudness`, `FR-PLAYBACKPROFILE-001#ac-crossfade-offset` |
| 20032 | `obs-track-details` | [track-partial](frames/track-partial.svg) | Alternate · Keep a failed native draft and report partial success | `FR-PLAYBACKPROFILE-001#ac-track-details` |
| 20033 | `obs-versions` | [version-links](frames/version-links.svg) | Main 1 · Inspect distinct confirmed native recordings | `FR-TRACKVERSION-001#ac-confirmed-versions` |
| 20033 | `obs-versions` | [version-link-review](frames/version-link-review.svg) | Main 1 · Classify and confirm the distinct recording | `FR-TRACKVERSION-001#ac-confirmed-versions`, `FR-TRACKVERSION-001#ac-verified-modes` |
| 20033 | `obs-versions` | [version-linked](frames/version-linked.svg) | Main 1 · Show the classified recording in the confirmed set | `FR-TRACKVERSION-001#ac-confirmed-versions`, `FR-TRACKVERSION-001#ac-verified-modes` |
| 20033 | `obs-versions` | [version-preferred](frames/version-preferred.svg) | Main 1 · Show the accepted preference for the selected exact file | `FR-TRACKVERSION-001#ac-confirmed-versions`, `FR-TRACKVERSION-001#ac-verified-modes` |
| 20033 | `obs-versions` | [version-mode](frames/version-mode.svg) | Main 2 · Choose a verified mode or exact version | `FR-TRACKVERSION-001#ac-verified-modes`, `FR-TRACKVERSION-001#ac-album-precedence` |
| 20033 | `obs-versions` | [version-playing](frames/version-playing.svg) | Main 3 · Show the resolved recording while retaining repeats | `FR-TRACKVERSION-001#ac-album-precedence`, `FR-TRACKVERSION-001#ac-verified-modes` |
| 20033 | `obs-versions` | [version-fallback](frames/version-fallback.svg) | Alternate · Disclose fallback without changing preference or queue | `FR-TRACKVERSION-001#ac-confirmed-versions`, `FR-TRACKVERSION-001#ac-verified-modes` |
| 20034 | `obs-queue` | [queue-source](frames/queue-source.svg) | Main 1 · Select a mode and source | `FR-PLAYQUEUE-001#ac-mode-order` |
| 20034 | `obs-queue` | [queue-album](frames/queue-album.svg) | Main 2 · Restore per-album checkbox choices | `FR-PLAYQUEUE-001#ac-mode-order`, `FR-PLAYQUEUE-001#ac-checked-occurrence`, `FR-PLAYQUEUE-001#ac-check-persistence` |
| 20034 | `obs-queue` | [queue-playlist](frames/queue-playlist.svg) | Main 2 · Start a saved playlist with every occurrence checked | `FR-PLAYQUEUE-001#ac-check-persistence`, `FR-PLAYQUEUE-001#ac-mode-order` |
| 20034 | `obs-queue` | [queue-playlist-full](frames/queue-playlist-full.svg) | Main 3 · Keep queue control visible in full-screen Now Playing | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-playlist-full-shown](frames/queue-playlist-full-shown.svg) | Main 3 · Show current playback checks without exiting full screen | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-playlist-visualizer](frames/queue-playlist-visualizer.svg) | Main 3 · Continue playing in the full-screen visualizer | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-playlist-visualizer-shown](frames/queue-playlist-visualizer-shown.svg) | Main 3 · Show the same queue and occurrence checks in the visualizer | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-manual](frames/queue-manual.svg) | Main 2 · Check repeated occurrences independently | `FR-PLAYQUEUE-001#ac-checked-occurrence`, `FR-PLAYQUEUE-001#ac-mode-order` |
| 20034 | `obs-queue` | [queue-manual-full](frames/queue-manual-full.svg) | Main 3 · Keep queue control visible in full-screen Now Playing | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-manual-full-shown](frames/queue-manual-full-shown.svg) | Main 3 · Show current playback checks without exiting full screen | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-manual-visualizer](frames/queue-manual-visualizer.svg) | Main 3 · Continue playing in the full-screen visualizer | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-manual-visualizer-shown](frames/queue-manual-visualizer-shown.svg) | Main 3 · Show the same queue and occurrence checks in the visualizer | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-disc](frames/queue-disc.svg) | Main 2 · Switch to Album mode when playing a physical disc | `FR-PLAYQUEUE-001#ac-cd-album-mode`, `FR-PLAYQUEUE-001#ac-check-persistence` |
| 20034 | `obs-queue` | [queue-empty](frames/queue-empty.svg) | Alternate · Stop when there are no checked occurrences | `FR-PLAYQUEUE-001#ac-checked-occurrence` |
| 20034 | `obs-queue` | [queue-full-hidden](frames/queue-full-hidden.svg) | Main 3 · Keep queue control visible in full-screen Now Playing | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-full-shown](frames/queue-full-shown.svg) | Main 3 · Show current playback checks without exiting full screen | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-visualizer](frames/queue-visualizer.svg) | Main 3 · Continue playing in the full-screen visualizer | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20034 | `obs-queue` | [queue-visualizer-shown](frames/queue-visualizer-shown.svg) | Main 3 · Show the same queue and occurrence checks in the visualizer | `FR-PLAYQUEUE-001#ac-fullscreen-queue` |
| 20035 | `obs-video` | [video-opt-in](frames/video-opt-in.svg) | Main 1 · Opt into the video extension | `FR-MUSICVIDEO-001#ac-video-choice` |
| 20035 | `obs-video` | [video-choose](frames/video-choose.svg) | Main 1 · Select a match for the exact recording | `FR-MUSICVIDEO-001#ac-video-choice` |
| 20035 | `obs-video` | [video-playing](frames/video-playing.svg) | Main 2 · Play embedded video as the single active audio source | `FR-MUSICVIDEO-001#ac-video-choice`, `FR-MUSICVIDEO-001#ac-single-source-fallback` |
| 20035 | `obs-video` | [video-preferred](frames/video-preferred.svg) | Main 2 · Save this match while the controlled embed keeps playing | `FR-MUSICVIDEO-001#ac-video-choice`, `FR-MUSICVIDEO-001#ac-single-source-fallback` |
| 20035 | `obs-video` | [video-return-unsaved](frames/video-return-unsaved.svg) | Main 3 · Return to local playback without saving a preference | `FR-MUSICVIDEO-001#ac-video-choice`, `FR-MUSICVIDEO-001#ac-single-source-fallback` |
| 20035 | `obs-video` | [video-return](frames/video-return.svg) | Main 3 · Save preference and return to local playback | `FR-MUSICVIDEO-001#ac-video-choice`, `FR-MUSICVIDEO-001#ac-single-source-fallback` |
| 20035 | `obs-video` | [video-fallback](frames/video-fallback.svg) | Alternate · Retain current local playback when the embed is unavailable | `FR-MUSICVIDEO-001#ac-single-source-fallback` |
| 20035 | `obs-video` | [video-next-occurrence](frames/video-next-occurrence.svg) | Alternate · Switch playback to Grey Streets while the prior match is pending | `FR-MUSICVIDEO-001#ac-single-source-fallback` |
| 20035 | `obs-video` | [video-response-stale](frames/video-response-stale.svg) | Alternate · The late Night Drive match leaves newer Grey Streets audio playing | `FR-MUSICVIDEO-001#ac-single-source-fallback` |

Use case 20028 is an operator verification workflow. Its Windows unattended and opt-in LAN checks are covered by TEST-UNATTENDED-001.

Track Details opens the same [Versions list](frames/version-links.svg) that starts the alternate-recording workflow. After verified media output, the [guided import review](frames/media-native-review.svg) hands its inspected file to the [native import workflow](frames/native-import.svg).
