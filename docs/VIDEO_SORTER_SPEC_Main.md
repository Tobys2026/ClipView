# ClipView — Project Specification (v2 — amended)

*App title: ClipView. Windows 11, WinUI 3, C#.*

*v2 changes: removed EF Core, removed Media Foundation from the thumbnail path, replaced live-decode hover preview with pre-generated scrub strips, made the file-operation/undo model journal-backed and command-based from the start, added transfer queue, two-phase scan, staged duplicate hashing, and reordered the build/spike sequence. See §10 for a full changelog.*

---

## 1. Vision

A fast, native Windows video organizer for sorting large local video libraries into folders. VLC is the baseline for playback responsiveness and format support — if VLC can open it, this app can open it. The app operates on real files with standard move/rename operations, so results are immediately visible in Windows Explorer — no virtual library, no import step.

Core loop: browse a merged or per-folder view of videos → preview by hovering → drag or right-click to sort into a target folder → repeat across up to 2000 videos without slowdown.

---

## 2. Tech Stack

| Layer | Choice | Why |
|---|---|---|
| UI framework | WinUI 3 (Windows App SDK), **unpackaged** | Native Windows 11 look, Mica, system theming; unpackaged avoids MSIX sandboxing friction with libVLC/FFmpeg native libs |
| Language | C#, MVVM (CommunityToolkit.Mvvm) | Standard WinUI pattern |
| Playback engine | libVLCSharp (wraps libVLC), **pinned to LibVLC.Windows 3.0.18** | VLC's own engine — full codec/container coverage by construction. **3.0.19/3.0.20 are known to crash WinUI 3 hosts; do not upgrade past 3.0.18 without re-validating the spike in §9.1** |
| Thumbnail/frame + scrub-strip extraction | **FFmpeg only** (bundled LGPL build, in-proc via FFmpeg.AutoGen, `-hwaccel d3d11va` for GPU decode) | Single media stack for thumbnails instead of two; avoids Media Foundation's dependency on Store-installed HEVC/AV1/VP9 extensions, which are not guaranteed present on a clean Windows 11 install |
| Local database | SQLite via **Microsoft.Data.Sqlite + Dapper** (or sqlite-net-pcl) | Index, thumbnail/scrub-strip cache metadata, tags, **persistent operation journal**. EF Core dropped — no benefit at this scale, adds startup/trimming overhead |
| Logging | File-based (e.g. Serilog), rolling log in `%LocalAppData%` | Persistent troubleshooting log |
| Installer | Inno Setup (or WiX) producing a traditional installable .exe | Registers Start Menu, desktop shortcut, Windows Search — no MSIX sandbox, full file-system access |

**OS target:** Windows 11 only for v1.

**Project config:** `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, set at project creation — not deferred to the installer phase, since packaged vs. unpackaged affects deployment and some API behavior throughout development.

**Manifest:** enable `longPathAware` — video libraries routinely hit 260-character paths; without this, bulk moves fail unpredictably mid-operation.

**Licensing note:** libVLC is LGPL. Dynamic linking (the libVLCSharp NuGet default) keeps this compliant even for commercial distribution. The bundled FFmpeg build must also be LGPL-configured (no GPL-only codecs enabled) to keep distribution compliant.

---

## 3. Data Model (SQLite)

```
Videos
  id, path, filename, size_bytes, date_modified, date_created,
  duration_seconds, resolution_width, resolution_height, codec,
  hash_partial (nullable), hash_full (nullable, computed lazily),
  status (ok | corrupt | permission_denied | pending_probe),
  source_folder_id

SourceFolders
  id, path, added_date

Tags
  id, name, color, is_preset (bool)

VideoTags
  video_id, tag_id

ThumbnailCache (disk-based, indexed by path+mtime+size)
  cache_key, file_path, last_accessed, size_bytes

ScrubStrips (disk-based, indexed by path+mtime+size)
  cache_key, file_path, frame_count, last_accessed, size_bytes

OperationLog
  id, operation_type (move | copy | rename | delete | tag | smart_sort),
  timestamp, status (pending | committed | reverted),
  entries (child table: video_id, source_path, dest_path)
```

Filtering (filename, resolution, duration bucket, date, tags) is implemented as SQL queries against this index — no separate filter engine needed.

**`status = pending_probe`**: set when a file is indexed by the filesystem scan (phase 1) but its media metadata hasn't been read yet (phase 2 — see §4.1). The grid renders these rows immediately with placeholder metadata.

**Duration buckets (fixed, used for both filtering and smart-sort):**
- Under 5 min
- 5–20 min
- 20–40 min
- 40 min – 1 hour
- 1 hour+

---

## 4. Core Features

### 4.1 Scanning & Indexing — two-phase

**Phase 1 (fast, blocking-visible):** Scanner walks each added folder and populates SQLite with filesystem-only data: path, filename, size, dates. Rows are inserted with `status = pending_probe`. The grid becomes usable within seconds even for large libraries, using placeholder thumbnails.

**Phase 2 (background):** A worker pass opens each `pending_probe` file via FFmpeg (in-proc, not one subprocess spawn per file) to read duration, resolution, codec, and generate the thumbnail + scrub strip in the same pass (avoids opening each file twice). Rows update to `status = ok` as they complete; the grid updates incrementally.

- Corrupt/unreadable files are flagged `status = corrupt` and shown in a "problem files" panel rather than blocking the scan.
- Permission-denied files/folders: the user is informed of the issue and given options — not silently skipped.
- If the app is closed mid-scan, it simply rescans from scratch next launch (no resume state, consistent with no session persistence). Phase 1 re-establishes rows quickly; phase 2 re-probes only what's still `pending_probe`.
- Local drives only for v1 — no network/NAS support.

### 4.2 Browsing
- Theming follows the Windows system theme automatically (light/dark) — no manual toggle.
- Toggleable view: thumbnail grid or metadata list (name, duration, resolution, size, date).
- **Sortable by name, date, size, duration, and resolution**, ascending/descending, in both grid and list views.
- Multiple source folders shown as a merged view by default, with a per-folder filter option.
- Left rail: quick-access pinned folder list + optional full tree view.
- Filename search plus filters by resolution, duration bucket, date, and tags.
- Multi-select via ctrl/shift-click.
- Full keyboard navigation: arrow keys move selection, Enter opens preview, Delete key deletes.
- Live folder watching: `FileSystemWatcher` on all added source folders, debounced, auto-updates the grid when files change externally. **Self-initiated changes are suppressed**: in-flight app operations are tracked and their resulting FSW events are filtered out, so the app's own moves/renames don't race the DB update or get misread as external changes. A periodic lightweight reconciliation scan runs as a backstop, since FSW silently drops events on buffer overflow during large external changes.
- Virtualized rendering (GridView/ItemsRepeater) — required to stay smooth at up to 2000 items per folder.

### 4.3 Preview

- **Hover preview: pre-generated scrub strips, not live decode.** During the phase-2 background pass, FFmpeg extracts ~10 evenly-spaced frames per video and stores them in the `ScrubStrips` disk cache alongside the regular thumbnail. On hover (after a ~150–300ms debounce), the tile cycles/scrubs through these static frames as the cursor moves across it. This is pure image-swapping — no player instantiation, no decode latency, no pooling logic needed.
  - **Why this replaces live-decode hover:** a live libVLC player holds an open file handle on whatever it's previewing — which is exactly the file the user is most likely to drag next, causing the move to fail while the handle is held. Static frames hold no file handle. This also removes the highest-latency-risk subsystem in the original design and the player-pool lifecycle management it required.
- **Full playback:** double-click opens full playback **inline, in the same pane the grid occupies**, with complete controls — scrub bar, volume, speed, fullscreen. Powered by libVLC's MediaPlayer API. The left rail, toolbar, filter bar and status bar stay visible and usable while a video plays, so watching a file and sorting it are the same screen rather than two. Escape (or the close button) returns the pane to the grid.
  - **Pop-out:** a pop-out control detaches playback into a separate window, for multi-monitor use. Inline and pop-out are the *only* places a live libVLC player instance is created, and only one is ever live at a time — popping out releases the inline session first. Each is disposed deterministically when its surface closes.
  - **Fullscreen** collapses the surrounding browsing chrome and switches the main window's presenter; it does not open a new window.
  - **Engine binding (implementation constraint, not a preference):** the WinUI `VideoView` creates its own D3D11 device and swapchain when it loads and returns `--winrt-d3ddevice=` / `--winrt-swapchain=` arguments that libVLC accepts *only* through the `LibVLC` constructor. An engine therefore cannot be created before its view exists, and cannot be shared across two views owning different swapchains — so the engine is created per playback surface, from that surface's own options, and disposed with it.
  - Unplayable, missing and audio-only files resolve to an explicit state in the player rather than an unexplained black frame (§4.12).
- GPU hardware-accelerated decode (`-hwaccel d3d11va`) used for scrub-strip/thumbnail generation; libVLC's own hardware decode path used for full playback.

### 4.4 Sorting — command-based with journaled undo

File operations are implemented as **command objects** (Move, Copy, Rename, Delete, Tag, SmartSort) from the start, not added after the fact. Each command:

1. Records its intended source→dest mapping(s) to the `OperationLog` (status `pending`) *before* touching the filesystem.
2. Performs the real OS-level operation (`File.Move`, etc. — immediately visible in Explorer).
3. Marks the log entry `committed` once all files in the batch succeed (or partially committed, per-file, if some fail).

This makes undo a replay of the journal rather than bolted-on state tracking, and gives crash recovery for free: on launch, if the log shows a `pending` operation from an unclean shutdown, the app offers to resume, roll back, or leave as-is.

- **Drag-and-drop:** drag one or more selected videos onto a pinned folder or tree node.
- **Right-click:** context menu with "add to folder" (recent/pinned list + browse), equal priority to drag-and-drop.
- Bulk operations: multi-selected videos can be dragged or right-clicked together; **one journal entry per batch**, so a bulk operation is a single atomic undo, not one per file.
- **Move vs copy:** moves by default; a settings toggle switches the default to copy.
- **Filename conflicts:** on a naming collision at the destination, prompt to overwrite/skip/rename, with an apply-to-all option for bulk operations.
- **Transfer queue:** any move/copy operation runs through a visible queue with per-file and overall progress, and supports cancellation. Same-volume moves are near-instant; cross-volume moves are copy+delete under the hood and can take significant time for large batches — the queue makes this visible instead of the UI appearing to hang. On cancellation, files already transferred stay transferred and stay journaled/undoable; only the remainder is abandoned.
- File operations use standard managed file APIs (`File.Move`, etc.) — real OS-level operations. No Explorer shell/right-click integration and no registry-level setup.

### 4.5 Smart-Sort by Metadata
- One-click action to auto-create folders and sort the current filtered/selected set by:
  - Resolution
  - Duration bucket (see fixed buckets above)
  - **File date** (month/week — see note in §8 on why this is labeled "file date" rather than "captured date")
  - File size
- Executes immediately (no preview/confirm step) — relies on the journaled undo stack for recovery (§4.4), which is why the journal must be persistent and not purely in-memory. Shows a confirmation toast (in-app InfoBar, not a Windows system notification — see §2 unpackaged note) after running ("Sorted N videos into M folders — Undo").
- Reuses the same command/journal infrastructure as manual bulk sorting.

### 4.6 Right-Click File Management
- Rename, delete, create new folder, and View Info — available directly from the same context menu used for sorting.
- **View Info:** Single-selection context menu option below Delete that opens a `VideoInfoControl` dialog displaying technical media metadata (bitrate, framerate, container, pixel format, capture date, audio tracks) queried via `IExtendedMediaProbe`.
- Delete sends to Recycle Bin by default via the Shell API (`IFileOperation`/`FOF_ALLOWUNDO`, not `File.Delete`, which does not support the Recycle Bin); permanent delete is available as an opt-in setting.
- **Recycle Bin deletes are excluded from the app's own undo stack for v1** — the Recycle Bin itself is the recovery path (restore via Explorer). Programmatic restore-from-Recycle-Bin requires Shell namespace enumeration and is deferred; scoping it out avoids a fragile reimplementation of functionality Explorer already provides.

### 4.7 Tagging
- Both preset color labels (Explorer-style) and custom free-text tags.
- Tags are filterable/searchable alongside resolution, duration, and date filters.
- Bulk tagging: apply a tag to all selected videos at once.

### 4.8 Duplicate Detection — staged, to bound I/O
Exact-match only (no near-duplicate/similarity detection), computed in stages so full-file hashing is only ever done on genuine candidates:

1. **Size match** (free — from the existing index): group files by identical byte size.
2. **Partial hash**: within each size group, hash the first + last 4MB of each file.
3. **Full hash**: only for files whose partial hash also matches, compute a full hash to confirm.

This keeps hashing lazy/background as originally specified, but avoids hashing the entire library up front — in practice only a small fraction of files ever reach step 3.

- Presented as a separate panel/mode from the main browsing view.
- Handling: delete or move duplicates into a separate folder.

### 4.9 Library Stats
- Simple stats view: total video count, total size, breakdown by resolution/format.
- Backed by aggregate SQL queries (`COUNT`, `SUM`, `GROUP BY`) over the existing index — no separate tracking needed.

### 4.10 Undo/Redo
- Every sorting action (manual or smart-sort), rename, and bulk tag is undoable via the journal described in §4.4. (Recycle Bin deletes are the one exception — see §4.6.)
- A bulk operation on multiple files counts as a single atomic undo entry, not one per file.
- **The operation journal persists in SQLite** (not purely in-memory) so a crash or accidental close doesn't strand an in-flight bulk operation with no recovery path. The *displayed* undo history/UI can still be scoped to the current session for simplicity — the durability requirement is about crash recovery, not about offering multi-session undo as a user-facing feature.

### 4.11 Settings Panel
Full settings UI for v1, covering:
- File operations: move vs copy default
- Cache: size limit (default 5GB, user-adjustable, shared across thumbnail + scrub-strip caches), current usage, manual clear (clearing cache triggers bounded on-demand regeneration via `ThumbnailRegenerationService` as tiles enter the viewport, with retry-limit protection)
- Deletion: Recycle Bin vs permanent delete
- Tags: manage preset color palette

### 4.12 First-Run Experience
- Guided: on first launch (or whenever zero folders are added), the app prompts the user to add their first folder immediately rather than showing an empty grid.

### 4.13 Error Logging
- Persistent file-based logging (rolling log file) for unhandled exceptions and decode failures, feeding into the "problem files" / issues panel.

---

## 5. Explicit Non-Goals (v1)

- No video editing (trim, rotate, etc.) — organizing only.
- No network/NAS drive support.
- No session persistence (window state, last-open folders, view mode) — always starts fresh.
- No multi-window support — one browsing window only. The optional playback pop-out (§4.3) is the sole exception: it hosts nothing but a player, carries no browsing or sorting UI, and cannot be opened without a video already playing inline. Playback's default and primary home is the inline pane, not a window.
- No app auto-update mechanism.
- No Windows Explorer shell/right-click ("Send to app") integration.
- No export/import of tags/pinned folders (planned for later, not v1).
- No scan-resume after an interrupted scan (phase-1/phase-2 re-probing on relaunch, per §4.1, is not the same as true resume — it's a cheap side effect of the two-phase design, not a dedicated resume feature).
- No programmatic Recycle Bin restore (§4.6) — Explorer's own restore is the recovery path for v1.

---

## 6. Performance & Stability Strategy

The three things that most commonly cause "sluggish sorter" or "memory grows forever" bugs in this category of app, and how each is addressed:

1. **Bounded concurrency, not unbounded parallelism.** Thumbnail/scrub-strip/probe work runs through a fixed-size task queue (e.g. 2–4 concurrent decodes tied to core count) — never one decode task per visible tile.
2. **Explicit disposal of everything libVLC/FFmpeg touches.** MediaPlayer and Media objects (libVLC) and any FFmpeg.AutoGen contexts are unmanaged-backed; disposal must be deterministic (`using`/explicit lifecycle), not left to GC finalizers. Since a live libVLC instance now exists only in the full-playback window (§4.3), the disposal surface area is much smaller than a pooled-hover-preview design would require.
3. **Disk-backed cache, not RAM-resident thumbnails or scrub strips.** Decoded thumbnails and scrub-strip frames are cached to disk (WebP/JPEG); in-memory working set is only what's currently visible plus a small prefetch buffer, keeping RAM flat regardless of library size.

Supporting practices:
- Cancel pending decode/thumbnail/probe tasks immediately when a tile scrolls out of the virtualized viewport.
- Debounce hover intent (~150–300ms) before starting scrub-strip cycling (no decode involved, but still avoids redundant work on fast mouse movement).
- All decode/hash/scan/probe work happens on background threads; only final UI updates are marshaled to the UI thread.
- Watch for file-handle leaks (FileSystemWatcher, hash streams, FFmpeg contexts) via explicit `Dispose`/`using` — handle leaks show up as "can't move/delete this file" bugs before they show up as measurable memory leakage.
- Profile with real and synthetic libraries (up to 2000 files, see §9.2) early in development — specifically after the thumbnail/scrub-strip pipeline milestone, not just at the end.

**Cache eviction policy:** default 5GB cache, user-adjustable in settings; when the limit is reached, the oldest (least-recently-accessed) 20% is evicted. Applies jointly to thumbnails and scrub strips.

---

## 7. Format Coverage Strategy

- Playback goes through libVLC exclusively, so format/container/codec support matches VLC's own coverage — not an approximation of it.
- The app ships/bundles the same libVLC plugin set VLC itself uses, rather than relying on whatever's installed on the OS.
- **Thumbnails and scrub strips go through a single bundled FFmpeg build** (in-proc via FFmpeg.AutoGen), rather than Media Foundation with an FFmpeg fallback. This avoids relying on Windows Store-installed codec extensions (HEVC, AV1, VP9) that are not guaranteed present on a clean install, and means only one media stack needs validating against the fixture folder below — not two.
- Recommended ongoing practice: maintain a test fixture folder of edge cases (VFR video, unusual pixel formats, obscure containers like MXF/OGV/3GP, corrupt/truncated files, 0-byte files, HDR/10-bit) and run it through both the FFmpeg thumbnail/probe path and the libVLC playback path each build.

---

## 8. Suggested Build Order

0. **Spike: libVLC-in-WinUI render + dispose stability**, pinned to `VideoLAN.LibVLC.Windows` 3.0.18 and `LibVLCSharp` 3.7.0+. Build a throwaway window that opens a video in a SwapChain-hosted view and survives 50+ open/close/dispose cycles without crashing or leaking handles. **Gate everything else on this passing** — this is the one piece of the stack with documented version-specific instability (see §9.1), and confirming it early avoids restructuring later.
1. Scanner (two-phase, §4.1) + SQLite index + virtualized grid with placeholder thumbnails, validated against a synthetic 2000-file library (§9.2) from the start — prove the empty shell is smooth before adding decode work.
2. FFmpeg thumbnail + scrub-strip pipeline (in-proc, GPU-accelerated) + disk cache. This single step absorbs what was previously three separate stages (MF thumbnails, pooled libVLC hover, FFmpeg fallback).
3. Sorting, designed command-first: Move/Copy/Rename/Delete/Tag command objects + persistent operation journal (§4.4) + transfer queue UI + drag-and-drop + right-click + move/copy toggle + filename conflict handling. Undo is a property of this design, not a later addition.
4. libVLC full playback, hosted inline in the browsing pane with an optional pop-out window (the only live-decode surface in the app).
5. Duplicate detection pass (staged: size → partial hash → full hash, §4.8).
6. Tagging (preset + custom, bulk apply, filtering).
7. Smart-sort by metadata (resolution/duration/date/size buckets), built on the step-3 command infrastructure.
8. Library stats view.
9. Settings panel.
10. Polish: tree view, per-folder filter, rename/delete, first-run flow, error logging, installer.

---

## 9. Validation & Risk Notes

### 9.1 libVLC/WinUI version pinning
`VideoLAN.LibVLC.Windows` 3.0.19 and 3.0.20 have documented crashes when hosted in WinUI 3 (native `libvlccore.dll` access violation); 3.0.18 is stable. Pin to 3.0.18 explicitly in the project file (don't float on a version range), and re-run the §9.1/step-0 spike before ever bumping this dependency.

### 9.2 Synthetic fixture library
Alongside the format-edge-case fixture folder (§7), generate a throwaway library of ~2000 short, valid, low-size video files via a one-off FFmpeg script. This lets scanning, indexing, virtualization, and the thumbnail/scrub-strip pipeline be perf-tested against the full v1 scale target from week one, without needing a real 2000-file personal library on hand.

### 9.3 File date caveat for smart-sort
Copy operations reset a file's creation date on Windows, so "sort by month/week captured" will mis-bucket any file that reached the library via a copy rather than its original capture. For v1 this is accepted and the feature is labeled by its real behavior ("sort by file date," not "captured date") rather than implying camera-metadata accuracy. Reading embedded `encoded_date`/creation metadata from the media container itself is a possible post-v1 improvement.

---

## 10. Changelog from v1 spec

- Removed Media Foundation from the thumbnail pipeline; FFmpeg is now the sole thumbnail/scrub-strip engine (§2, §4.1, §7).
- Removed EF Core in favor of Microsoft.Data.Sqlite + Dapper (§2).
- Replaced live pooled-libVLC hover preview with pre-generated scrub-strip frames (§4.3) — removes player-pool lifecycle management and the file-handle-lock-during-hover hazard.
- Made file operations command-object-based with a persistent (SQLite-backed) operation journal from the start, resolving the contradiction between "undo log in the data model" and "undo is in-session only" (§4.4, §4.10).
- Added a transfer queue with progress/cancellation for move/copy operations (§4.4).
- Added sort-by-column controls to browsing (§4.2), previously unspecified.
- Split scanning into two phases: fast filesystem-only pass, then background media-probe pass (§4.1), instead of implying synchronous per-file probing during the initial scan.
- Corrected Recycle Bin deletion to use the Shell API rather than `File.Delete`, and scoped programmatic Recycle Bin restore out of v1 (§4.6, §5).
- Staged duplicate hashing (size → partial hash → full hash) to bound I/O on large libraries (§4.8).
- Added self-initiated-event suppression and a reconciliation-scan backstop to the FileSystemWatcher design (§4.2).
- Reordered the build sequence so the libVLC/WinUI spike is step 0 (gating) rather than step 3, and added a synthetic 2000-file fixture library used from step 1 onward (§8, §9.2).
- Pinned `VideoLAN.LibVLC.Windows` to 3.0.18 with an explicit note not to upgrade without re-validating (§2, §9.1).
- Moved full playback from a dedicated window to the browsing pane itself, keeping the separate window as an explicit pop-out (§4.3). Watching and sorting now share one screen; the window is no longer the unit of player lifetime, the playback *surface* is.
- Recorded the libVLC/WinUI engine-binding constraint in §4.3: the engine must be constructed from the `VideoView`'s swapchain options and cannot be process-shared. The previous shared-engine design created the engine without those arguments, which left libVLC with no swapchain to render into.
- Clarified that "sort by month/week captured" is file-date-based, not camera-capture-date-based, and labeled accordingly (§4.5, §9.3).
- Added "View Info" context menu dialog for single selections backed by `IExtendedMediaProbe` (§4.6).
- Added `ThumbnailRegenerationService` to handle bounded, on-demand thumbnail rebuilding when cache is cleared in Settings (§4.11).
