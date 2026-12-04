# Beets Man follow-on design review

Follow-on workflows for the observations requirement layer. Select a choice or a return to see the UI state after that action.

### Sequence: Browse and select music in the shared grid {#obs-music-grid}

- `frames/grid-library.svg` {#grid-library}
  - Branch: Scroll to the end -> grid-last
  - Branch: Double-click the Title divider -> grid-fit
  - Branch: Select Artists -> grid-grouped
  - Branch: Search the library -> grid-search
  - Branch: Open the saved playlist -> grid-playlist
  - Branch: Open Queue -> grid-queue
- `frames/grid-fit.svg` {#grid-fit}
  - Next: grid-wrap
- `frames/grid-wrap.svg` {#grid-wrap}
  - Loop: Double-click to restore content fit -> grid-fit
- `frames/grid-last.svg` {#grid-last}
  - Loop: Return to the start -> grid-library
- `frames/grid-grouped.svg` {#grid-grouped}
  - Branch: Select the artist group header -> grid-group-selected
  - Branch: Return an older navigation result -> grid-search
- `frames/grid-group-selected.svg` {#grid-group-selected}
  - Next: grid-group-dropped
- `frames/grid-group-dropped.svg` {#grid-group-dropped}
  - Loop: Return to Artists -> grid-grouped
- `frames/grid-search.svg` {#grid-search}
  - Loop: Clear search -> grid-library
- `frames/grid-playlist.svg` {#grid-playlist}
  - Branch: Set a new star rating -> grid-rating
  - Branch: Review a staged rating -> grid-rating-review
- `frames/grid-rating.svg` {#grid-rating}
  - Branch: Change arrives against a stale revision -> grid-rating-stale
  - Loop: Back to playlist -> grid-playlist
- `frames/grid-rating-stale.svg` {#grid-rating-stale}
  - Loop: Refresh accepted rating -> grid-rating
- `frames/grid-rating-review.svg` {#grid-rating-review}
  - Loop: Revert the staged value -> grid-playlist
  - Next: grid-rating
- `frames/grid-queue.svg` {#grid-queue}
  - Loop: Return to Library -> grid-library

### Sequence: Assign a shortcut and switch Library views {#obs-shortcuts}

- `frames/shortcuts-list.svg` {#shortcuts-list}
  - Next: shortcuts-capture
- `frames/shortcuts-capture.svg` {#shortcuts-capture}
  - Branch: Save an available binding -> shortcuts-saved
  - Branch: Enter an assigned or denied gesture -> shortcuts-denied
  - Loop: Cancel capture -> shortcuts-list
- `frames/shortcuts-denied.svg` {#shortcuts-denied}
  - Loop: Choose another shortcut -> shortcuts-capture
- `frames/shortcuts-saved.svg` {#shortcuts-saved}
  - Next: shortcuts-nav
- `frames/shortcuts-nav.svg` {#shortcuts-nav}

### Sequence: Open and maintain a native beets library {#obs-native-library}

- `frames/native-profile.svg` {#native-profile}
  - Branch: Open the selected native catalog -> native-browse
  - Branch: Migrate a folder-index profile -> native-migrate
  - Branch: Configuration needs repair -> native-repair
- `frames/native-repair.svg` {#native-repair}
  - Loop: Return to location selection -> native-profile
- `frames/native-migrate.svg` {#native-migrate}
  - Next: native-browse
- `frames/native-browse.svg` {#native-browse}
  - Branch: Inspect effective settings -> native-settings
  - Branch: Search native album fields -> native-query
  - Branch: Prepare an import -> native-import
  - Branch: Inspect native fields -> native-inspect
- `frames/native-settings.svg` {#native-settings}
  - Loop: Return to Library -> native-browse
- `frames/native-query.svg` {#native-query}
  - Next: native-bulk-review
- `frames/native-bulk-review.svg` {#native-bulk-review}
  - Branch: Target changed after review -> native-stale
  - Branch: Review organize and removal options -> native-organize
  - Loop: Apply and return to query -> native-query
- `frames/native-stale.svg` {#native-stale}
  - Loop: Refresh query and selection -> native-query
- `frames/native-organize.svg` {#native-organize}
  - Loop: Return to bulk review -> native-bulk-review
- `frames/native-import.svg` {#native-import}
  - Next: native-import-result
- `frames/native-import-result.svg` {#native-import-result}
  - Loop: Done -> native-browse
- `frames/native-inspect.svg` {#native-inspect}
  - Loop: Return to Library -> native-browse

### Sequence: Enroll and reconcile complete writable libraries {#obs-replicas}

- `frames/replica-discovery.svg` {#replica-discovery}
  - Branch: Review pair agreement -> replica-agree
  - Branch: Review registered-host replica -> replica-host
  - Branch: Open a recovery snapshot -> replica-snapshot
- `frames/replica-agree.svg` {#replica-agree}
  - Branch: Both parties approve -> replica-pending
  - Branch: Approval expires or is refused -> replica-denied
- `frames/replica-host.svg` {#replica-host}
  - Next: replica-pending
- `frames/replica-denied.svg` {#replica-denied}
  - Loop: Review again -> replica-agree
- `frames/replica-pending.svg` {#replica-pending}
  - Branch: All bytes verify -> replica-local
  - Branch: Transfer is interrupted -> replica-retry
- `frames/replica-retry.svg` {#replica-retry}
  - Loop: Resume -> replica-pending
- `frames/replica-local.svg` {#replica-local}
  - Branch: Review local batch -> replica-batch
  - Branch: Reconnect with competing edits -> replica-conflict
  - Branch: Revoke this agreement -> replica-revoke
- `frames/replica-batch.svg` {#replica-batch}
  - Loop: Revert batch or commit locally -> replica-local
- `frames/replica-conflict.svg` {#replica-conflict}
  - Next: replica-resolved
- `frames/replica-resolved.svg` {#replica-resolved}
- `frames/replica-revoke.svg` {#replica-revoke}
  - Loop: Return to local replica -> replica-local
- `frames/replica-snapshot.svg` {#replica-snapshot}
  - Loop: Close snapshot -> replica-discovery

### Sequence: Rip or convert audio and optionally import it into beets {#obs-media}

- `frames/media-jobs.svg` {#media-jobs}
  - Branch: Rip the audio CD -> media-cd
  - Branch: Convert local audio -> media-audio
  - Branch: Extract a video audio stream -> media-video
  - Branch: Configure metadata sources -> media-provider
- `frames/media-cd.svg` {#media-cd}
  - Branch: Accept the disc tags -> media-encoding
  - Branch: The match is partial -> media-match
- `frames/media-audio.svg` {#media-audio}
  - Next: media-converted
- `frames/media-converted.svg` {#media-converted}
- `frames/media-video.svg` {#media-video}
  - Branch: Keep default import on -> media-extraction-ready
  - Branch: Turn import off -> media-file-only
  - Branch: Audio stream is unavailable -> media-error
- `frames/media-extraction-ready.svg` {#media-extraction-ready}
- `frames/media-match.svg` {#media-match}
  - Loop: Review corrected CD tags -> media-cd
- `frames/media-provider.svg` {#media-provider}
  - Loop: Return to media source selection -> media-jobs
- `frames/media-encoding.svg` {#media-encoding}
  - Branch: Run and verify output -> media-imported
  - Branch: Encoder becomes unavailable -> media-error
- `frames/media-file-only.svg` {#media-file-only}
  - Next: media-saved
- `frames/media-saved.svg` {#media-saved}
- `frames/media-imported.svg` {#media-imported}
- `frames/media-error.svg` {#media-error}
  - Loop: Review the selected disc output -> media-encoding
  - Loop: Review the selected video stream -> media-video

### Sequence: Install or reuse FFmpeg on Windows {#obs-windows-setup}

- `frames/ffmpeg-check.svg` {#ffmpeg-check}
  - Branch: A usable copy is already installed -> ffmpeg-reuse
  - Branch: Provision a vetted bundled build -> ffmpeg-bundle
  - Branch: Provision a verified download -> ffmpeg-download
- `frames/ffmpeg-reuse.svg` {#ffmpeg-reuse}
  - Next: ffmpeg-ready
- `frames/ffmpeg-bundle.svg` {#ffmpeg-bundle}
  - Next: ffmpeg-ready
- `frames/ffmpeg-download.svg` {#ffmpeg-download}
  - Next: ffmpeg-ready
- `frames/ffmpeg-ready.svg` {#ffmpeg-ready}

### Sequence: Review Track Details and apply playback overrides {#obs-track-details}

- `frames/track-tags.svg` {#track-tags}
  - Branch: Edit playback options -> track-overrides
  - Branch: Save tags and local settings -> track-saved
  - Branch: A native write fails -> track-partial
- `frames/track-overrides.svg` {#track-overrides}
  - Branch: Choose a named EQ profile -> track-eq
  - Branch: Save playback options -> track-saved
  - Branch: Change audio output processing -> track-device
- `frames/track-eq.svg` {#track-eq}
  - Branch: Edit genre priorities -> track-genre
  - Loop: Return to playback options -> track-overrides
- `frames/track-genre.svg` {#track-genre}
  - Loop: Return to active track profile -> track-eq
- `frames/track-device.svg` {#track-device}
  - Loop: Return to playback options -> track-overrides
- `frames/track-saved.svg` {#track-saved}
  - Loop: Edit details again -> track-tags
- `frames/track-partial.svg` {#track-partial}
  - Loop: Review the latest tags -> track-tags

### Sequence: Choose an alternate recording or playback mode {#obs-versions}

- `frames/version-links.svg` {#version-links}
  - Next: version-mode
- `frames/version-mode.svg` {#version-mode}
  - Branch: Play in the current album context -> version-playing
  - Branch: No verified playable match -> version-fallback
- `frames/version-playing.svg` {#version-playing}
  - Loop: Restore or change the playback mode -> version-mode
- `frames/version-fallback.svg` {#version-fallback}
  - Loop: Review recording modes -> version-mode

### Sequence: Play selected queue occurrences and show the queue full-screen {#obs-queue}

- `frames/queue-source.svg` {#queue-source}
  - Branch: Open Album mode -> queue-album
  - Branch: Load the saved playlist -> queue-playlist
  - Branch: Open manual Queue mode -> queue-manual
  - Branch: Play physical CD -> queue-disc
- `frames/queue-album.svg` {#queue-album}
  - Next: queue-full-hidden
- `frames/queue-playlist.svg` {#queue-playlist}
  - Loop: Switch source -> queue-source
- `frames/queue-manual.svg` {#queue-manual}
  - Branch: Uncheck the remaining occurrence -> queue-empty
  - Loop: Switch source -> queue-source
- `frames/queue-disc.svg` {#queue-disc}
  - Loop: Switch source -> queue-source
- `frames/queue-empty.svg` {#queue-empty}
  - Loop: Recheck an occurrence -> queue-manual
- `frames/queue-full-hidden.svg` {#queue-full-hidden}
  - Branch: Show queue in Now Playing -> queue-full-shown
  - Branch: Open full-screen visualizer -> queue-visualizer
- `frames/queue-full-shown.svg` {#queue-full-shown}
  - Loop: Hide the queue -> queue-full-hidden
- `frames/queue-visualizer.svg` {#queue-visualizer}
  - Next: queue-visualizer-shown
- `frames/queue-visualizer-shown.svg` {#queue-visualizer-shown}
  - Loop: Hide the queue -> queue-visualizer

### Sequence: Watch a matching video for the current recording {#obs-video}

- `frames/video-opt-in.svg` {#video-opt-in}
  - Next: video-choose
- `frames/video-choose.svg` {#video-choose}
  - Branch: Open the supported embed -> video-playing
  - Branch: Embed is unavailable or response is stale -> video-fallback
- `frames/video-playing.svg` {#video-playing}
  - Next: video-return
- `frames/video-return.svg` {#video-return}
  - Loop: Choose a different video -> video-choose
- `frames/video-fallback.svg` {#video-fallback}
  - Loop: Choose another available match -> video-choose

