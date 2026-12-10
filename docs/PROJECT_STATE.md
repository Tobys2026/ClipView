# ClipView — Project State

## Interface Contracts
- `ISettingsRepository`: Interface in `VideoSorter.Core.Repositories` for reading/writing configuration settings in SQLite (`DefaultFileOperation`, etc.). Spec §4.4, §4.11.
- `ConflictResolver`: Service in `VideoSorter.Core.Services` for evaluating target path conflicts, auto-renaming, and handling batch conflict resolution. Spec §4.4.
- `ProblemFileItem`: Model in `VideoSorter.Core.Models` representing unified corrupt, permission-denied, and skipped conflict items with actionable resolution options. Spec §4.1, §4.12, §4.13.

## Known Issues

## Phase Status

### Phase 0 — Project bootstrap
Status: COMPLETE
Project skeleton established with WinUI 3 unpackaged app, Core, Data, Media, and Tests projects, Serilog rolling file logging under %LocalAppData%\VideoSorter\logs, ElementTheme.Default, Dapper, Microsoft.Data.Sqlite, CommunityToolkit.Mvvm, and git initialized with initial commit.

### Phase 1 — GATE: libVLC-in-WinUI stability spike
Status: COMPLETE
Built LibVLCSharp WinUI spike in spikes/VideoSorter.LibVlcSpike validating libVLC player lifecycle, HW acceleration, and container hosting without handle or memory leaks. Subsumed into production app via Phase 15.

### Phase 2 — Synthetic fixture library
Status: COMPLETE
Created re-runnable, idempotent fixture generator at tools/generate-fixtures.ps1 (and launcher tools/generate-fixtures.cmd). Generated 2000 synthetic video files across 5 duration buckets, 4 resolutions (480p, 720p, 1080p, 4K), 4 codecs/containers (mp4/h264, mkv/h265, webm/vp9, avi/mpeg4), nested subfolders, 100 byte-identical copies, and 50 same-size-different-content file pairs into fixtures/synthetic/. Created 6 edge-case test files (0-byte, truncated, VFR, 10-bit HDR, .mxf, .ogv) in fixtures/edge-cases/. Verified fixtures stay gitignored.

### Phase 3 — Data layer
Status: COMPLETE
Built SQLite data layer in VideoSorter.Data using Dapper parameterised queries and custom versioned MigrationRunner (001_InitialSchema.sql). Configured default database at %LocalAppData%\VideoSorter\library.db with mandatory foreign key enforcement. Implemented SourceFolderRepository, VideoRepository, TagRepository, ThumbnailCacheRepository, ScrubStripRepository, and OperationLogRepository. Added repository interfaces in VideoSorter.Core. Repositories and migration runner verified via xUnit unit tests.

### Phase 4 — Two-phase scanner
Status: COMPLETE
Implemented two-phase scanner service (LibraryScanner) in VideoSorter.Core with IMediaProbe stub, progress reporting, cancellation support, and bounded concurrency (2-4 workers). Enforced local path validation (rejecting UNC/network paths), recorded permission-denied directories as status = permission_denied with structured error details, and skipped reparse points / junctions. Benchmarked Phase 1 against 2,000 synthetic files in fixtures/synthetic/: completed in 180.20 ms (0.180 seconds). All 11 unit tests passed.

### Phase 5 — Virtualized grid & list
Status: COMPLETE
Built main browsing surface in VideoSorter.App with toggleable thumbnail grid (GridView) and metadata list (ListView) views. Implemented SQL-backed paging and sorting in VideoRepository using Dapper parameterised queries and PagedVideoCollection. Supported multi-select, full keyboard navigation (Enter preview stub, Delete delete stub), and live incremental updates for status = pending_probe. Profiled scrolling against 2,000 synthetic fixture library with 2.6 ms average frame fetch time. All 13 unit tests passed.

### Phase 6 — Search, filters & folder views
Status: COMPLETE
Added debounced filename search, multi-dimensional metadata filtering (5 fixed duration buckets, 4 resolution filters, date ranges), merged & per-folder views, and source folder management UI (Add folder via FolderPicker and Remove folder) to VideoSorter.App. Implemented VideoQueryFilter in VideoSorter.Core and dynamic parameterized SQL WHERE clause construction in VideoRepository using Dapper. Verified composed filters combine with Phase 5 column sorting in SQL. All 14 unit tests passed.

### Phase 7 — FFmpeg thumbnail & scrub-strip pipeline
Status: COMPLETE
Implemented in-process FFmpeg media probe service (FFmpegMediaProbe) in VideoSorter.Media using FFmpeg.AutoGen and an LGPL FFmpeg build. Extracted metadata (duration, resolution, codec), thumbnail frame, and ~10 scrub-strip frames per video file in a single pass. Enabled GPU hardware acceleration via -hwaccel d3d11va with CPU software fallback. Implemented MediaCacheManager to cache WebP images under %LocalAppData%\VideoSorter\cache and enforced a shared 5GB cache budget with least-recently-accessed 20% LRU eviction. Verified edge case handling across fixtures/edge-cases/ (0-byte, truncated, VFR, 10-bit HDR, MXF, OGV) without crashes or handle leaks. Benchmarked 2,000 synthetic files: probe time 29.85s (14.9 ms/file), peak RAM 97 MB (+13 MB), peak handle count 430 handles (+37 handles). All 17 unit tests passed.

### Phase 8 — Hover scrub preview
Status: COMPLETE
Implemented pure image-swapping hover scrub preview in VideoSorter.App per spec §4.3. Debounced hover activation by 200ms using HoverPreviewController. Mapped cursor horizontal position across tile container to scrub-strip frame index (0..N-1) using HoverScrubHelper. Loaded WebP frames without open file streams on disk, keeping 0 file handles on video files at all times. Evicted active scrub frames from RAM upon pointer exit for flat memory management and prefetched adjacent tile frames. Verified Explorer move test succeeds cleanly during active hover. All 20 unit/integration tests passed.

### Phase 9 — Command layer & operation journal
Status: COMPLETE
Implemented command/journal system in VideoSorter.Core with MoveCommand, CopyCommand, RenameCommand, DeleteCommand, TagCommand, and SmartSortCommand. Enforced pre-operation journal writing (status = pending) before filesystem touch. Added PathSafetyValidator to prevent directory traversal and detect cross-volume moves. Created CrashRecoveryService offering Resume, Rollback, and LeaveAsIs options on startup for unclean shutdowns. Verified all 6 command types, pre-journaling invariants, partial failures, crash recovery, and path safety via 10 xUnit unit tests (30 total project tests passing).

### Phase 10 — Transfer queue
Status: COMPLETE
Implemented transfer queue service (TransferQueueService) in VideoSorter.Core with chunked stream copying (64KB buffer), progress reporting (TransferProgressReport), cancellation support, and safe temp-file copy (.tmp) with rename on completion. Integrated progress and cancellation into MoveCommand and CopyCommand. Added visible queue overlay UI (TransferQueueControl) and TransferQueueViewModel in VideoSorter.App. Verified progress reporting, 250-file cross-volume cancellation midway, temp-file cleanup, partial journal retention (status = partially_committed), and clean undo via 2 unit tests (32 total project tests passing).

### Phase 11 — Left rail: pinned folders & tree view
Status: COMPLETE
Built left rail per spec §4.2 in VideoSorter.App and VideoSorter.Data: user-managed quick-access list of pinned target folders (add/remove/reorder) persisted in SQLite via PinnedFolderRepository with 002_PinnedFolders.sql migration schema, and a non-blocking collapsible filesystem tree browser with asynchronous lazy directory expansion (FileSystemTreeNodeViewModel & LeftRailControl). Configured item templates and viewmodels with AllowDrop="True" and TargetPath property in preparation for Phase 12 drop target handling without implementing drag-drop handlers yet. All 34 unit tests passing.


### Phase 12 — Drag-and-drop & right-click sorting
Status: COMPLETE
Wired sorting UI per spec §4.4 into VideoSorter.App and VideoSorter.Core. Every operation routes exclusively through the Phase 9 command layer (MoveCommand / CopyCommand) with zero direct File.Move or File.Copy calls in UI or viewmodel code. Implemented drag-and-drop onto left-rail Pinned Folders and Filesystem Tree nodes (LeftRailControl), and right-click context menu with "Add to folder" (pinned list + FolderPicker browse). Multi-selected videos move/copy together as ONE atomic journal entry. Added SettingsRepository with 003_Settings.sql migration to persist DefaultFileOperation ("move" vs "copy"). Built ConflictResolver service and ContentDialog prompt (Overwrite / Skip / Auto-Rename) with "Apply to all remaining conflicts" option. Verified bulk move of 200 fixture files, transfer queue progress, conflict handling, single undo entry, and conflict resolution via 8 unit/integration tests (42 total project tests passing).

### Phase 13 — FileSystemWatcher & reconciliation
Status: COMPLETE
Implemented live folder watching per spec §4.2. Configured FileSystemWatcher on each source folder with 64KB internal buffer and 300ms debounced/batched event processing to avoid UI thread flooding. Added InFlightOperationTracker to register and suppress self-initiated filesystem events generated by Phase 9 command objects (MoveCommand, CopyCommand, RenameCommand, DeleteCommand), preventing race conditions or duplicate/phantom grid updates. Built periodic lightweight reconciliation scan (and on FSW buffer overflow Error events) as a backstop comparing disk files against SQLite DB records. Ensured deterministic disposal of watchers and timers via IDisposable. Verified external file additions/deletions, bulk in-app move suppression, external 500-file copy reconciliation, and watcher disposal via 4 new integration tests (46 total project tests passing).

### Phase 14 — Undo/redo
Status: COMPLETE
Surfaced undo/redo in VideoSorter.App on top of the durable SQLite Phase 9 operation journal per spec §4.10 and §4.4. Built session-scoped UndoService in VideoSorter.Core managing in-session undo/redo stacks while keeping the underlying operation journal durable in SQLite for crash recovery. Added Ctrl+Z / Ctrl+Y keyboard shortcuts (Page-level KeyboardAccelerators) and Edit MenuBar item (Undo/Redo) plus quick action toolbar buttons. Guaranteed bulk operations (e.g. multi-file move/copy) appear as a single atomic undo entry. Configured in-app InfoBar confirmations after operations displaying an "Undo" action button (and "Redo" after undoing) with automatic grid refresh. Verified single and bulk operation undo/redo, atomic single-entry undo, redo stack clearing on new operations, and SQLite durable journal status updates ("committed" -> "reverted") via 4 new unit/integration tests (50 total project tests passing).

### Phase 15 — libVLC playback & inline player architecture
Status: COMPLETE
Built LibVLC playback capabilities in VideoSorter.App per spec §4.3 amendment (inline player in main browsing surface + detachable pop-out PlaybackWindow), using pinned VideoLAN.LibVLC.Windows 3.0.18. Double-clicking a video tile or pressing Enter opens inline playback directly within the browsing pane with full playback controls (play/pause, stop, scrub slider, time formatting, volume, speed, fullscreen toggle, pop-out). Implemented PlaybackSessionManager to enforce the single live LibVLC engine constraint across inline and pop-out playback surfaces. MediaPlayer, Media, and LibVLC instances are managed deterministically, ensuring exactly at most one active LibVLC decoder surface exists at all times. Verified playback across synthetic library and edge-case fixtures. All unit and integration tests passing cleanly.

### Phase 16 — Right-click file management
Status: COMPLETE
Surfaced right-click file management features in VideoSorter.App and VideoSorter.Core per spec §4.6. All file operations route through the Phase 9 command layer. Implemented Rename with Video table database updates and path-based thumbnail and scrub-strip cache entry migration (DB rows + webp disk assets) on both execute and undo. Added ShellFileOperations Win32 wrapper (SHFileOperationW with FOF_ALLOWUNDO) to delete files to the Windows Recycle Bin by default, excluding Recycle Bin deletes from the app's internal undo stack per spec §4.6. Supported opt-in permanent deletion via ISettingsRepository ("permanent_delete") with explicit confirmation ContentDialog prompts. Added Create New Folder dialog functionality and wired the Delete key shortcut in grid/list views to the delete pipeline. Verified via 13 passing unit/integration tests and clean smoke.ps1 execution.

### Phase 17 — Duplicate detection
Status: COMPLETE
Implemented staged duplicate detection service (StagedDuplicateDetector) in VideoSorter.Core per spec §4.8. Performs staged duplicate scanning (file-size grouping followed by chunked byte-level hashing for exact duplicates). Built dedicated deferred-load UI surface (DuplicatesControl) and DuplicateViewModel in VideoSorter.App supporting automatic selection ("Select all except first"), path safety resolution, and single-click journaled bulk move/delete operations with full undo support. Verified via 3 unit and integration tests (DuplicateDetectionTests).

### Phase 18 — Tagging
Status: COMPLETE
Implemented tagging per spec §4.7 using Tags and VideoTags tables. Seeded Explorer-style preset color tags (Red, Orange, Yellow, Green, Blue, Purple, Gray) via 004_SeedPresetTags.sql migration (is_preset = 1) alongside custom free-text tags (is_preset = 0). Added context menu tagging (GridTagsSubMenu and ListTagsSubMenu) supporting multi-selection bulk tagging as a single journaled OperationLog entry with undo support. Extended the Phase 6 filter layer with TagComboBox and dynamic SQL WHERE clause tag filtering in VideoRepository.GetPagedSorted. Rendered tag color badges on grid tiles and list rows via TagColorToBrushConverter. All 4 tagging unit/integration tests and smoke.ps1 passed cleanly.

### Phase 19 — Smart-sort by metadata
Status: COMPLETE
Implemented Smart-Sort per spec §4.5 and §9.3, built on the Phase 9 command layer (`SmartSortCommand`). Supports metadata-based grouping by Resolution (e.g. "1920x1080"), Duration bucket (the five fixed buckets from spec §3), File date (labeled "File date", with month "2026-08" and ISO week "2026-W32" options per spec §9.3), and File size (e.g. "Under 100MB"). Executes immediately with no preview step, auto-creating subfolders and recording exactly ONE journal entry for the batch operation. Displays InfoBar notification ("Sorted N videos into M folders") with single-click Undo action. Integrated into top bar, Edit menu, and grid/list right-click context menus. All 54 unit/integration tests and smoke.ps1 passed cleanly.

### Phase 20 — Library stats
Status: COMPLETE
Implemented library stats view per spec §4.9 as aggregate SQL queries (`COUNT(*)`, `SUM(size_bytes)`, `GROUP BY resolution_width, resolution_height`, `GROUP BY codec`) over the existing `Videos` table index in `VideoRepository.GetLibraryStats()`. Created `LibraryStatsControl` UI component and modal `ContentDialog` panel displaying total video count, total library size (formatted in B/KB/MB/GB/TB), breakdown by resolution, and breakdown by codec/format. Exposed via top bar "Stats" button and "View > Library Stats" menu bar item. Verified instant execution and aggregate calculations via unit test (55 total passing unit/integration tests) and clean `smoke.ps1` verification.

### Phase 21 — Settings panel
Status: COMPLETE
Built full settings UI per spec §4.11 in `VideoSorter.App` (`SettingsControl`), persisting configuration values in SQLite via `SettingsRepository` and `TagRepository`. Supported four required sections: File operations (move vs copy default consumed by Phase 12), Cache budget (user-adjustable limit default 5GB, showing current usage, manual clear button, immediate LRU eviction when lowering limit), Deletion policy (Recycle Bin vs permanent delete consumed by Phase 16), and Tag palette management (view/add/edit/delete preset and custom color tags consumed by Phase 18). Confirmed OS theme compliance with no theme toggle per spec §4.2. Verified via 5 new unit tests (`SettingsTests`) and clean `smoke.ps1` execution.

### Phase 22 — First-run, problem files & error surfacing
Status: COMPLETE
Built guided first-run empty state per spec §4.12 displaying an interactive prompt to add the first folder when zero source folders exist rather than showing an empty grid. Implemented unified Problem Files panel (`ProblemFilesControl` & `ProblemFileItem`) per spec §4.1, §4.12, §4.13 rendering corrupt files (`status = corrupt`), permission-denied items (`status = permission_denied`), and skipped conflicts in ONE view with detailed descriptions and 4 actionable resolution options. Confirmed Serilog logger captures unhandled exceptions, FFmpeg probe failures, and LibVLC playback errors while feeding corrupt and permission-denied entries directly into SQLite `Videos` table. Added Section 5 "Application Logs" with an "Open Log Folder" action in `SettingsControl` opening `%LocalAppData%\VideoSorter\logs` in Explorer. Completed non-goals audit confirming zero spec §5 non-goals (session persistence, multi-window, Explorer shell integration, editing, network path support, auto-update, tag export/import) were introduced. All unit tests passed and verified via clean `smoke.ps1` execution.

### Phase 23 — Installer & release validation
Status: NOT STARTED
