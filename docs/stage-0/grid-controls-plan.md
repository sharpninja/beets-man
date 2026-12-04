# Music grid controls

This is the Phase 0 grid design record. The [integrated follow-on grid task](README.md#1-shared-music-grid-and-desktop-stabilization) specifies the shared continuous-scroll control, Library navigation grouping, and full-group selection for current implementation. Its requirements supersede page-specific behavior for the follow-on.

The operator approved the rating work on 2026-11-27. The later approval “I approve all UI” covers column fit, wrapping, and grouping in this plan. QBrain tracks these behaviors in `FR-LIBRARY-003`, `TR-LIBRARY-GRID-001` and `TEST-LIBRARY-005`. [UI approval and evidence](ui-review-evidence.md)

## 1. Contracts and design

- `ac-fit-and-wrap` Double-click a header divider to fit the column to its heading and loaded values, including rows outside the viewport. Clamp the width to the column's bounds. Narrowing a column wraps text and grows its rows. Header sorting, manual resize and row double-click remain independently available.
- `ac-music-grouping` Offer one active grouping at a time: None, Artist, Album, Genre or Year. Show missing metadata together under an explicit Unknown heading. Carry Year in the catalog read model and group the filtered result across page boundaries. Within each group preserve the selected sort and stable tie-breaker. Group Queue by its displayed catalog metadata and retain each occurrence ID. Grouping leaves playback and playlist order intact. Queue reorder is available after returning to the underlying playback order.
- `ac-track-rating` Make the stars a keyboard-accessible control for setting one through five or clearing the rating. Pass the track ID, expected revision and nullable rating through a Toolkit command and typed CQRS handler. Use the existing catalog rating field. A failed or stale edit shows its outcome while keeping the last accepted rating. Favorites and audio files retain their existing semantics.
- `ac-rating-batch` Use the existing library batch for local staging, review, revert and approved commit. Standalone edits persist in the local catalog. Connected commits publish the accepted rating through the existing track feed. Preserve absent or null ratings in existing data, and document the command and batch routing in C4 before adding the UI.
- Update the affected Library and Queue wireframes and storyboard states for review before mounting controls. Preserve grid behavior in approved screen states outside this scope.

The rating work can be approved separately from column fit, wrapping and grouping. Its UI scope is the existing Library track Rating column, including Search results and saved playlist tracks. Every visible occurrence of a track shares the accepted rating. Activating a star sends only the rating command and leaves playback and playlist order intact. The stored nullable rating already supports existing catalogs, so this work needs no migration of stored values.

The [rating storyboard](../design/_manifest.md#stb03-rate-a-track) shows keyboard focus, a four-star edit, a rating menu with Clear rating, stale-edit recovery, and the existing batch review with a rating change. The keyboard can focus and activate a star or open the same rating menu. [Rating contracts and persistence](../architecture/track-ratings.md) define the write and recovery behavior.

## 2. Test design and implementation

- `GridFitAndWrap_MatchesContract` verifies divider input, loaded values outside the viewport, long wrapped text, unchanged neighboring widths, and no sort or playback action from the divider.
- `MusicGroups_MatchContract` verifies every grouping and None, missing metadata, filters across pagination, duplicate occurrences and unchanged playback and playlist order.
- `TrackRating_MatchesContract` verifies keyboard and pointer activation against the same track ID, set and clear, persistence, stale and rejected writes, and isolation from favorites and audio writes.
- `TrackRatingBatch_MatchesContract` verifies staging and review, restart and revert, approved publication and peer visibility, and persistence in standalone mode.

Run every case against independent correct fixtures and deliberately wrong outcomes. Retain passing mock and negative-control receipts before editing production. Implement C4 and contracts first, then repositories and handlers, then ViewModels and Toolkit commands, then the screens. Bind the same cases to production. Verify visible behavior using Avalonia RemoteControl. At the plan gate, supply the required test receipts for independent validation at 98 accuracy and 98 completeness. Deploy the verified Linux build through Nuke as self-contained ReadyToRun.
