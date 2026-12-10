# ClipView — Build Prompt Playbook

*Companion to `VIDEO_SORTER_SPEC.md` (v2). Sequential prompts for Claude Code / Windsurf.*

---

## How to use this document

**One phase per session. Never combine phases.** The single biggest cause of AI-built projects collapsing is asking for too much at once — you get a shallow, half-wired skeleton across ten features instead of one solid, tested layer.

**Before your first session**, do the setup in §A. That is what stops the AI overwriting its own work later.

**Each phase follows the same loop:**
1. Paste the phase prompt.
2. Let it build.
3. Run the **Gate** checks yourself. Do not skip them.
4. Paste the **Closeout Prompt** (§C) to update the project state file.
5. Commit. Start a fresh session for the next phase.

**If a phase fails its gate**, use the Fix Prompt (§D) rather than restarting the phase — restarting invites a rewrite of working code.

### Why 23 phases and not the spec's 11 steps

The spec's §8 build order is correct about *sequence* but coarse about *session size*. Several of its steps bundle three or four subsystems into one unit of work — its step 3 alone contains the command layer, the journal, the transfer queue, drag-and-drop, right-click sorting, and conflict handling. Asking for that in one session is where scope creep and self-overwriting begin.

This playbook preserves the spec's order and dependencies exactly, but splits it into sessions small enough to verify. Three places are resequenced, each to remove rework rather than to disagree with the spec:

| Change | Reason |
|---|---|
| `FileSystemWatcher` moved to **after** the command layer | Self-initiated-event suppression (§4.2) must know which operations are in flight. Built earlier, it gets rewritten. |
| Left rail (pinned folders + tree) moved **before** drag-and-drop | It supplies the drop targets. Built after, DnD gets rewired. |
| Search/filter infrastructure built **with the grid**, extended for tags later | Otherwise the filter layer is built twice. |

Nothing here adds, removes, or alters a feature from the spec.

---

## A. One-time setup

### A.1 — Repo layout

```
/VideoSorter
  /docs
    VIDEO_SORTER_SPEC.md          ← the v2 spec
    VIDEO_SORTER_BUILD_PROMPTS.md ← this file
    PROJECT_STATE.md              ← created in A.2
  CLAUDE.md                       ← created in A.2
```

### A.2 — Setup prompt (paste before Phase 0)

> I'm starting a new Windows desktop app project. Before writing any application code, set up the project's guardrail documents.
>
> 1. Read `/docs/VIDEO_SORTER_SPEC.md` in full. It is the authoritative specification. Don't summarise it back to me — just read it.
>
> 2. Create `/CLAUDE.md` at the repo root with standing rules for every future session. Cover all of the following:
>
>    **Source of truth**
>    - The spec at `/docs/VIDEO_SORTER_SPEC.md` is authoritative. If a request conflicts with it, stop and flag the conflict rather than silently picking one.
>    - Never make an architectural decision that isn't already in the spec. If one is needed and the spec is silent, stop and ask.
>    - Never implement anything from the spec's §5 Non-Goals list.
>
>    **Scope discipline**
>    - Build only what the current phase prompt asks for. Do not scaffold, stub, or pre-build later phases.
>    - Never refactor, rewrite, or restructure code from a previous phase unless the current prompt explicitly says to. Adding to existing code is fine; rewriting it is not.
>    - Never delete or replace an existing file wholesale. Edit in place.
>    - If earlier-phase code genuinely must change, say what and why before changing it.
>
>    **Architecture invariants**
>    - `VideoSorter.Core` has no UI dependencies.
>    - All file operations go through command objects and the operation journal (spec §4.4). Never call `File.Move`/`File.Copy`/`File.Delete` directly from UI or view-model code.
>    - Every journal entry is written BEFORE the filesystem is touched, never after.
>    - All decode/hash/scan/probe work runs on background threads through a bounded queue (2–4 concurrent, tied to core count). Never one task per visible tile.
>    - Anything unmanaged (libVLC `MediaPlayer`/`Media`, FFmpeg contexts, file streams, `FileSystemWatcher`) is disposed deterministically via `using`/explicit lifecycle. Never rely on finalizers.
>    - Thumbnails and scrub strips are cached to disk, never held in RAM library-wide.
>    - All SQL goes through parameterised Dapper queries. Never string-concatenate SQL.
>    - `VideoLAN.LibVLC.Windows` is pinned to exactly 3.0.18. Never upgrade it, never float it on a version range.
>
>    **Safety**
>    - Destructive operations must be journaled and reversible, except Recycle Bin deletes which are explicitly outside the undo stack (spec §4.6).
>    - Never operate on a path outside the user's added source folders or chosen targets. Resolve and validate every destination path before writing.
>    - The app runs unelevated. Never request or require admin rights.
>
>    **Per-task discipline**
>    - Every public class and method gets a one-line comment stating which spec section it implements.
>    - Before finishing any task, re-read the spec's §5 Non-Goals and confirm nothing built violates it.
>
> 3. Create `/docs/PROJECT_STATE.md` with a section for each of Phases 0–23 (titles from this playbook), each marked `NOT STARTED`, plus empty "Known Issues" and "Interface Contracts" sections.
>
> Do not create any other files. Do not start building the application yet.

---

## B. Standing preamble

Paste at the top of every phase prompt:

> Read `/CLAUDE.md` and `/docs/PROJECT_STATE.md` before starting. Build only what this phase asks for — nothing from later phases, no speculative scaffolding. If something in this phase conflicts with the spec, stop and tell me instead of guessing.

---

# THE PHASES

---

## Phase 0 — Project bootstrap

```
Set up the project skeleton only. No features.

1. Create a WinUI 3 (Windows App SDK) solution targeting Windows 11, C#, unpackaged:
   - WindowsPackageType=None
   - WindowsAppSDKSelfContained=true
   - longPathAware enabled in app.manifest
   Set these at project creation, not later — per spec §2 they affect behaviour
   throughout development.

2. Project structure:
   src/VideoSorter.App     (WinUI 3 UI)
   src/VideoSorter.Core    (domain: commands, models, services — no UI refs)
   src/VideoSorter.Data    (SQLite access)
   src/VideoSorter.Media   (FFmpeg + libVLC wrappers)
   tests/VideoSorter.Tests
   fixtures/               (gitignored)

3. Add CommunityToolkit.Mvvm, Microsoft.Data.Sqlite, Dapper, Serilog.
   Do NOT add EF Core — spec §2 explicitly drops it.
   Do NOT add libVLC or FFmpeg yet — Phase 1 and Phase 7 respectively.

4. Wire Serilog to a rolling file log under %LocalAppData%\VideoSorter\logs.

5. Set the root frame to ElementTheme.Default so the app follows the OS light/dark
   theme automatically (spec §4.2).

6. Initialise git, add a .gitignore covering bin/obj/fixtures, and make the first commit.
```

**Gate:** app launches; empty window; changing the Windows theme while it runs flips the app theme; a log file is being written.

---

## Phase 1 — GATE: libVLC-in-WinUI stability spike

**This phase can invalidate the architecture. Nothing else gets built until it passes.**

```
Per spec §8 step 0 and §9.1, build the gating spike. This is throwaway validation code —
put it in a separate scratch project, not in src/.

1. Add LibVLCSharp 3.7.0+ and VideoLAN.LibVLC.Windows pinned to EXACTLY 3.0.18.
   Pin the exact version in the csproj — no ranges, no floating.
   3.0.19 and 3.0.20 have documented access violations in libvlccore.dll when hosted
   in WinUI 3. Do not use them.

2. Build a throwaway WinUI 3 window that:
   - Opens a video in a SwapChainPanel-hosted libVLC view
   - Plays it
   - Closes and fully disposes the MediaPlayer, Media, and LibVLC instances
   - Repeats this cycle programmatically 50+ times

3. Instrument the loop: log process handle count and working set every 10 cycles.

4. Report results honestly. If it crashes, leaks handles, or leaks memory across cycles,
   say so plainly and do not attempt to work around it. That is a real finding.
```

**Gate:** 50+ cycles, no crash, no unhandled exception, handle count and working set flat across cycles. **If this fails, stop and reassess the playback engine before building anything else.**

---

## Phase 2 — Synthetic fixture library

Built before the scanner so every later phase is perf-tested at target scale from day one (spec §9.2).

```
Per spec §9.2, create a re-runnable, idempotent script at tools/generate-fixtures
(PowerShell or a C# console tool) that uses FFmpeg to generate a throwaway test library
into fixtures/synthetic/:

- ~2000 short, valid, low-filesize video files
- Durations spread across all five duration buckets from spec §3
- Resolutions spread across 480p, 720p, 1080p, 4K
- Container/codec mix: mp4/h264, mkv/h265, webm/vp9, avi
- Spread across several nested subfolders
- Deliberate duplicates: exact byte-identical copies, PLUS same-size-but-different-
  content files, so the staged hash path in spec §4.8 can be properly exercised

Also create fixtures/edge-cases/ per spec §7 containing: a 0-byte file, a truncated
video, a VFR video, a 10-bit HDR clip, and an .mxf or .ogv file.

fixtures/ stays gitignored.
```

**Gate:** `fixtures/synthetic/` has ~2000 playable files with the stated variety; `fixtures/edge-cases/` has all six cases.

---

## Phase 3 — Data layer

```
Build the SQLite data layer in VideoSorter.Data. Schema and access code only — no
scanning, no UI.

1. Implement the schema exactly as in spec §3: Videos, SourceFolders, Tags, VideoTags,
   ThumbnailCache, ScrubStrips, OperationLog (with its child entries table).
   Include status values ok | corrupt | permission_denied | pending_probe, and both
   hash_partial and hash_full columns.

2. Database at %LocalAppData%\VideoSorter\library.db.

3. Add a versioned migration runner — a schema_version table plus ordered migration
   scripts. Do not use EF migrations.

4. Index the columns the app will actually query: source_folder_id, status, size_bytes,
   duration_seconds, resolution, date_modified, and a unique index on path.

5. Repository classes using Dapper, parameterised queries only.

6. Unit-test CRUD round-trips for every table and the migration runner.

Do not build the scanner, thumbnails, or UI in this phase.
```

**Gate:** tests pass; DB created on first run; schema matches spec §3 exactly.

---

## Phase 4 — Two-phase scanner

```
Implement the two-phase scanner from spec §4.1 in VideoSorter.Core. No UI — expose it
as a service with progress events, driven from a temporary test harness.

Phase 1 (fast): walk each source folder, insert Videos rows with filesystem data only
(path, filename, size, dates), status = pending_probe. Must complete in seconds against
the 2000-file synthetic fixture.

Phase 2 (background): a worker processing pending_probe rows. For now, STUB the media
probe behind an IMediaProbe interface that Phase 7 will implement with FFmpeg. Do not
add FFmpeg in this phase.

Requirements:
- Bounded concurrency via a fixed-size queue (2-4 workers, tied to core count)
- Cancellation support throughout
- Permission-denied folders/files: record status = permission_denied and surface them
  through a structured result the UI can later show. Do not silently skip and do not
  discard the reason (spec §4.1)
- Unreadable/corrupt files: status = corrupt
- Local paths only. Reject UNC/network paths with a clear message (spec §5)
- Never follow reparse points or junctions outside the source folder root

Benchmark phase 1 against fixtures/synthetic and report the timing.
```

**Gate:** phase 1 indexes 2000 files in seconds; permission-denied and corrupt cases recorded not swallowed; cancellation works mid-scan.

---

## Phase 5 — Virtualized grid & list

```
Build the main browsing surface in VideoSorter.App, wired to the Phase 4 scanner.
Placeholder thumbnails only — real thumbnails come in Phase 7.

Per spec §4.2:
- Toggleable thumbnail grid / metadata list (name, duration, resolution, size, date)
- Virtualized rendering (ItemsRepeater or virtualizing GridView) — mandatory, not
  optional, at 2000 items
- Sortable by name, date, size, duration, resolution, ascending/descending, both views
- Multi-select via ctrl/shift-click
- Full keyboard navigation: arrows move selection, Enter opens preview (stub for now),
  Delete triggers delete (stub for now — real delete lands in Phase 16)
- Rows with status = pending_probe render immediately with placeholder metadata and
  update incrementally as the background probe pass completes

Sorting and paging must be SQL against the index, not loading all rows into memory and
sorting client-side.

Profile scrolling against the full 2000-file fixture library and report frame timing.
Do not proceed if scrolling isn't smooth — this is the foundation everything else sits on.
```

**Gate:** smooth scrolling at 2000 items; both views work; sorting works; multi-select and keyboard nav work; RAM flat while scrolling.

---

## Phase 6 — Search, filters & folder views

```
Add search and filtering to the browsing surface (spec §4.2). All of it as SQL against
the existing index.

- Filename search, debounced as the user types
- Filters: resolution, duration bucket (the five fixed buckets from spec §3), date
- Merged view across all source folders by default, plus a per-folder filter
- Filters must compose with each other and with the Phase 5 sort order

Design the filter layer so an additional dimension can be added without restructuring —
tags get added to it in Phase 18. Do NOT build tag filtering now.

Add "Add folder" / "Remove folder" UI for managing source folders.
```

**Gate:** filters compose correctly; search responsive at 2000 items; merged and per-folder views both work.

---

## Phase 7 — FFmpeg thumbnail & scrub-strip pipeline

```
Implement the media pipeline in VideoSorter.Media, replacing the Phase 4 IMediaProbe
stub. Per spec §2, §4.1, §4.3, §7:

1. Bundle an LGPL-configured FFmpeg build (no GPL-only codecs — this is a licence
   requirement per spec §2). Use it IN-PROCESS via FFmpeg.AutoGen. Do not spawn one
   subprocess per file.

2. In a SINGLE open per file, the probe pass extracts:
   - duration, resolution, codec (updating the row to status = ok)
   - one thumbnail frame
   - a scrub strip of ~10 evenly-spaced frames
   Opening each file twice is a bug, not an optimisation opportunity.

3. Use -hwaccel d3d11va for GPU decode, with a clean CPU fallback if unavailable.

4. Cache thumbnails and scrub strips to disk as WebP/JPEG under
   %LocalAppData%\VideoSorter\cache, keyed by path+mtime+size. Record in the
   ThumbnailCache and ScrubStrips tables.

5. Implement cache eviction per spec §6: shared 5GB default budget across both caches,
   evicting the least-recently-accessed 20% when the limit is hit. Expose the limit as
   a setting value now; the settings UI comes in Phase 21.

6. Bounded concurrency (2-4 workers). Cancel pending work for tiles scrolled out of
   view. Dispose every FFmpeg context deterministically.

7. Run the entire fixtures/edge-cases/ folder through this pipeline. Corrupt, truncated
   and 0-byte files must be marked status = corrupt without crashing or hanging.

Report: full-library probe time for 2000 files, peak RAM, peak handle count.
```

**Gate:** all 2000 fixtures probed and thumbnailed; edge cases handled without crashes; RAM and handles flat; eviction verified by forcing the cache over budget.

---

## Phase 8 — Hover scrub preview

```
Implement hover preview per spec §4.3. This is pure image swapping — no video decode,
no libVLC, no player instances.

- On hover, after a 150-300ms debounce, cycle through that tile's cached scrub-strip
  frames as the cursor moves horizontally across it
- Frames come from the Phase 7 disk cache. If a tile has no strip yet (still
  pending_probe), show the placeholder and do nothing
- Hold NO file handle on the video at any point. This is the entire reason this design
  replaced live-decode hover — a held handle blocks the move the user is about to make
- Keep only the hovered strip plus a small prefetch in memory

Verify explicitly: hover a tile, then immediately move that same file on disk via
Explorer. The move must succeed.
```

**Gate:** hover scrubbing feels instant; the Explorer move test passes; RAM flat during rapid hover across many tiles.

---

## Phase 9 — Command layer & operation journal

**The architectural spine. Everything destructive from here routes through this.**

```
Implement the command/journal system from spec §4.4 in VideoSorter.Core. No UI wiring
beyond a test harness.

1. Command objects: Move, Copy, Rename, Delete, Tag, SmartSort. Each implements a
   common interface with Execute and Undo.

2. Execution order is fixed and non-negotiable:
   a. Write intended source->dest mappings to OperationLog with status = pending
   b. Perform the real filesystem operation
   c. Mark committed (or per-file partially committed if some entries fail)
   The journal write ALWAYS precedes the filesystem touch.

3. One journal entry per batch, so a bulk operation is a single atomic undo
   (spec §4.4, §4.10).

4. Crash recovery: on startup, if the journal holds a pending operation from an unclean
   shutdown, offer the user resume / roll back / leave as-is (spec §4.4).

5. Path safety: before any write, resolve the destination and verify it is inside the
   intended target folder. Reject traversal attempts. Honour long paths.

6. Use File.Move for same-volume moves. Detect cross-volume moves and handle them as
   copy+delete, since they aren't atomic — the journal must reflect this accurately.

Unit-test: successful batch, partial failure, crash mid-operation (simulate by killing
between journal write and filesystem op), and undo of every command type.
```

**Gate:** all command types execute and undo correctly; simulated mid-operation crash is recoverable on next launch; path traversal attempts rejected.

---

## Phase 10 — Transfer queue

```
Implement the transfer queue from spec §4.4 on top of the Phase 9 command layer.

- Visible queue UI with per-file and overall progress for move/copy operations
- Cancellation support
- On cancel: files already transferred stay transferred and stay journaled/undoable;
  only the remainder is abandoned. Never leave a half-copied file at the destination —
  copy to a temp name and rename on completion
- Same-volume moves are near-instant and shouldn't flash progress UI unnecessarily;
  cross-volume copies are where this matters

Test against a cross-volume batch of several hundred fixture files, cancelling midway.
```

**Gate:** cross-volume batch shows real progress, cancels cleanly, leaves no partial files, and the completed portion is still undoable.

---

## Phase 11 — Left rail: pinned folders & tree view

*Built before drag-and-drop because it supplies the drop targets.*

```
Build the left rail per spec §4.2:
- Quick-access list of pinned target folders, user-managed (add/remove/reorder)
- Optional collapsible full filesystem tree browser
- The pinned list persists in SQLite. This is app configuration, not session state —
  it is not covered by the "no session persistence" non-goal, which concerns window
  size, view mode and last-open state

Both the pinned list and tree nodes must be able to act as drop targets in Phase 12.
Build them with that in mind, but do not implement drop handling yet.
```

**Gate:** pinned folders persist across restarts; tree browses correctly; neither blocks the UI thread on large directories.

---

## Phase 12 — Drag-and-drop & right-click sorting

```
Wire sorting into the UI per spec §4.4. Every operation routes through the Phase 9
command layer — no direct File.Move calls anywhere in UI or view-model code.

- Drag one or more selected videos onto a pinned folder or tree node
- Right-click context menu with "Add to folder" (recent/pinned list + browse), equal
  priority to drag-and-drop
- Bulk: multi-selected videos drag or right-click together as ONE journal entry
- Move by default; a settings value (UI in Phase 21) switches the default to copy
- Filename conflicts: prompt overwrite / skip / rename, with an apply-to-all option so
  a 50-file batch with clashes doesn't produce 50 dialogs

Verify a bulk move of 200 fixture files: single undo entry, progress via the transfer
queue, correct conflict handling.
```

**Gate:** drag and right-click both sort correctly; bulk operations are one undo entry; conflict prompt's apply-to-all works.

---

## Phase 13 — FileSystemWatcher & reconciliation

*Deliberately after the command layer, because suppression needs to know what the app itself is doing.*

```
Implement live folder watching per spec §4.2.

- FileSystemWatcher on each source folder, with debounced/batched event handling so a
  large external copy doesn't flood the UI thread
- Self-initiated event suppression: track in-flight operations from the Phase 9 command
  layer and filter out the FSW events they generate, so the app's own moves don't race
  the DB update or get misread as external changes
- Periodic lightweight reconciliation scan as a backstop, because FSW silently drops
  events on internal buffer overflow during large external changes
- Dispose watchers deterministically

Test: (a) add/remove files externally via Explorer, confirm the grid updates;
(b) perform a large in-app bulk move, confirm no duplicate or phantom grid updates;
(c) copy 500 files in externally at once, confirm reconciliation catches what FSW dropped.
```

**Gate:** all three tests pass; no phantom entries after in-app bulk operations.

---

## Phase 14 — Undo/redo

```
Surface undo/redo in the UI on top of the Phase 9 journal.

- Ctrl+Z / Ctrl+Y plus menu items
- Displayed undo history is scoped to the current session (spec §4.10) while the
  underlying journal stays durable in SQLite for crash recovery. These are deliberately
  different scopes — do not "simplify" by making the journal in-memory
- Bulk operations appear as a single undo entry
- After each operation show an in-app InfoBar confirmation with an Undo action
  (in-app InfoBar, NOT a Windows system notification — the app is unpackaged)
```

**Gate:** undo correctly reverses single and bulk operations; journal survives a force-kill and offers recovery on relaunch.

---

## Phase 15 — libVLC full-playback window

*The only place in the app a live libVLC instance exists.*

```
Build the full playback window per spec §4.3, using the pinned LibVLC 3.0.18 validated
in Phase 1.

- Double-click a video opens it with full controls: scrub bar, volume, playback speed,
  fullscreen
- libVLC's own hardware decode path
- Bundle the same libVLC plugin set VLC ships rather than relying on anything installed
  on the OS (spec §7)
- MediaPlayer/Media/LibVLC instances are created when the window opens and disposed
  deterministically when it closes. This is the only live-decode surface in the app.

Run every file in fixtures/edge-cases/ plus a sample of the synthetic library through
this window. Then repeat the Phase 1 stability loop against the REAL playback window:
open and close it 50+ times, confirming flat handles and memory.
```

**Gate:** all edge-case formats play; 50+ open/close cycles leak nothing; closing the window releases the file handle immediately.

---

## Phase 16 — Right-click file management

```
Add file management to the existing context menu per spec §4.6. All operations route
through the Phase 9 command layer.

- Rename — must update the Videos row AND migrate the cache entries rather than
  orphaning them, since cache keys are path-based
- Create new folder
- Delete: Recycle Bin by default via the Shell API (IFileOperation with FOF_ALLOWUNDO).
  Do NOT use File.Delete — it does not support the Recycle Bin
- Permanent delete as an opt-in setting value (UI in Phase 21), with explicit confirmation
- Recycle Bin deletes are EXCLUDED from the app's undo stack (spec §4.6) — Explorer's
  own restore is the v1 recovery path. Do not implement programmatic restore; it's a
  §5 non-goal
- Wire the Phase 5 Delete key stub to this
```

**Gate:** deleted files land in the Recycle Bin; rename preserves cached thumbnails; permanent delete requires explicit confirmation.

---

## Phase 17 — Duplicate detection

```
Implement staged duplicate detection per spec §4.8. Exact matching only — no
perceptual/near-duplicate detection, which is a non-goal.

Stages, in order, so full hashing only ever touches genuine candidates:
1. Size match — group by identical byte size, free from the existing index
2. Partial hash — within each size group, hash first + last 4MB
3. Full hash — only for files whose partial hash also matches

Store results in hash_partial and hash_full. Background, bounded concurrency, cancellable.

UI: a separate panel/mode, not mixed into the main browse view. Actions: delete
duplicates, or move them into a chosen folder — both through the Phase 9 command layer,
both undoable.

Validate against the deliberate duplicates AND the same-size-different-content files
seeded in Phase 2. Report how many files reached stage 3.
```

**Gate:** exact duplicates found; same-size-different-content files correctly rejected at stage 2 or 3; only a small fraction of the library reaches full hashing.

---

## Phase 18 — Tagging

```
Implement tagging per spec §4.7 using the Phase 3 Tags/VideoTags tables.

- Preset colour labels (Explorer-style) plus custom free-text tags — one uniform
  mechanism, distinguished by the is_preset flag
- Apply/remove via context menu
- Bulk tagging across a multi-selection as a single journaled operation
- Tag colour shown on grid tiles and list rows
- EXTEND the Phase 6 filter layer with tag filtering. Extend it — do not rebuild it
```

**Gate:** tags persist; bulk tagging is one undo entry; tag filters compose with existing filters and sort order.

---

## Phase 19 — Smart-sort by metadata

```
Implement smart-sort per spec §4.5, built entirely on the Phase 9 command
infrastructure — it is a bulk move with computed destinations, not a new subsystem.

Group the current filtered/selected set by one of:
- Resolution
- Duration bucket (the five fixed buckets from spec §3)
- File date (month or week)
- File size

Auto-create target folders with clear names (e.g. "1920x1080", "2026-08", "Under 5 min").

- Executes immediately with no preview step, relying on journaled undo (spec §4.5)
- Afterwards show an InfoBar: "Sorted N videos into M folders — Undo"
- ONE journal entry for the whole operation
- Label the date option "File date", NOT "Date captured" (spec §9.3): Windows resets
  creation date on copy, so this is file-date accurate, not capture-date accurate.
  Do not attempt to read container capture metadata — that's a post-v1 item
```

**Gate:** each grouping dimension produces correct folders; the whole operation undoes in one step; the date option is labelled per §9.3.

---

## Phase 20 — Library stats

```
Implement the stats view per spec §4.9 as aggregate SQL over the existing index —
COUNT, SUM(size_bytes), GROUP BY resolution and codec. No separate tracking or counters.

Show total video count, total library size, and breakdowns by resolution and format.
A panel or dialog, not a full page.
```

**Gate:** figures match the fixture library; the view opens instantly at 2000 items.

---

## Phase 21 — Settings panel

```
Build the settings UI per spec §4.11, backing the setting values already consumed by
earlier phases. Sections:

- File operations: move vs copy default (used by Phase 12)
- Cache: size limit, default 5GB, user-adjustable, shared across thumbnail and
  scrub-strip caches; show current usage; manual clear button (used by Phase 7)
- Deletion: Recycle Bin vs permanent delete (used by Phase 16)
- Tags: manage the preset colour palette (used by Phase 18)

Settings persist in SQLite. Lowering the cache limit must trigger eviction immediately.

Do not add settings that aren't in spec §4.11. In particular there is NO theme toggle —
theming follows the OS (spec §4.2).
```

**Gate:** every setting takes effect immediately and persists across restart; lowering the cache limit evicts on the spot.

---

## Phase 22 — First-run, problem files & error surfacing

```
Complete the remaining UX per spec §4.1, §4.12, §4.13.

1. First-run / empty state: when zero source folders exist, show a guided prompt to add
   the first folder rather than an empty grid.

2. Problem files panel: ONE unified view of files with status = corrupt or
   permission_denied, plus files skipped due to conflicts. One panel, not three
   surfaces. For permission-denied items, tell the user what happened and what their
   options are — don't just list paths.

3. Confirm Serilog is capturing unhandled exceptions, FFmpeg probe failures and libVLC
   errors, and that the problem files panel is fed by the same data.

4. Add an "open log folder" action in settings.

5. Non-goals audit: confirm nothing from spec §5 has crept in — no session persistence
   of window state or view mode, no multi-window, no Explorer shell integration, no
   editing features, no network path support, no auto-update, no tag export/import.
```

**Gate:** first run is guided; problem files panel shows all three categories with actionable messaging; the non-goals audit comes back clean.

---

## Phase 23 — Installer & release validation

```
Produce the shippable deliverable.

1. Inno Setup (or WiX) script producing an installable .exe that:
   - Installs the unpackaged app with its self-contained Windows App SDK runtime
   - Bundles the libVLC 3.0.18 binaries and plugin set, and the LGPL FFmpeg build
   - Creates a Start Menu entry and a desktop shortcut
   - Registers in Add/Remove Programs so it appears in Windows Search
   - Adds NO registry keys beyond standard install/uninstall entries — there is no
     shell integration in v1
   - Uninstalls cleanly, leaving %LocalAppData%\VideoSorter intact but offering removal

2. Licence compliance: include the LGPL texts and written offer for libVLC and FFmpeg.
   Confirm both are dynamically linked and user-replaceable, and that the FFmpeg build
   has no GPL-only codecs enabled (spec §2).

3. Full release validation on a CLEAN Windows 11 machine or VM with no dev tools, no
   VLC and no Store codec extensions installed:
   - Install, launch, add a folder, scan 2000 files
   - Play every file in fixtures/edge-cases/
   - Bulk move 200 files, cancel midway, undo the completed portion
   - Force-kill mid-operation, relaunch, confirm crash recovery offers correctly
   - Run 30 minutes of active use, confirm memory and handles flat
   - Uninstall cleanly

Report any failures rather than patching around them.
```

**Gate:** clean-machine install works with no external dependencies; every validation step passes; uninstall is clean. **This is v1.**

---

# SUPPORTING PROMPTS

## C. Closeout prompt (after every phase passes its gate)

> The phase passed its gate checks. Update `/docs/PROJECT_STATE.md`:
>
> 1. Mark this phase `COMPLETE` with a one-paragraph summary of what was built.
> 2. Under "Interface Contracts", record any public interface, service, or schema element other phases will depend on — name, purpose, and the spec section it implements.
> 3. Under "Known Issues", record anything deliberately deferred, any workaround applied, and anything that felt fragile.
> 4. Do not change any application code in this task.
>
> Then give me a one-line git commit message for this phase.

---

## D. Fix prompt (when a phase fails its gate)

> The phase didn't pass its gate: [describe exactly what failed].
>
> Diagnose and fix the specific failure. Constraints:
> - Do not restructure or rewrite working code from this or earlier phases.
> - Do not add features while fixing.
> - If the root cause is an earlier phase's design rather than this phase's code, stop and tell me before changing anything.
> - If the fix requires a decision the spec doesn't cover, stop and ask.
>
> Explain the root cause before showing the fix.

---

## E. Drift check (run after Phases 7, 12, 15 and 17)

> Audit the codebase against `/docs/VIDEO_SORTER_SPEC.md`. Don't change any code — report only.
>
> 1. Anything built that isn't in the spec?
> 2. Anything in the spec's §5 Non-Goals that has crept in?
> 3. Any direct `File.Move`/`File.Copy`/`File.Delete` call outside the command layer?
> 4. Any journal write happening after a filesystem operation rather than before?
> 5. Any unmanaged resource (libVLC, FFmpeg context, file stream, watcher) without deterministic disposal?
> 6. Any unbounded parallelism in decode, hash, scan, or probe work?
> 7. Any string-concatenated SQL?
> 8. Any spec decision quietly contradicted by the implementation?
>
> For each finding, cite the file and the spec section it violates.

Then re-run the performance baseline: 2000-file scroll smoothness, peak RAM, peak handle count. These four phases add decode, bulk I/O, live playback and hashing respectively — each is a plausible regression point.

---

## F. Ongoing rules

- **One phase per session.** Long sessions are where scope creep and self-overwriting start.
- **Commit at every gate.** A failed phase should cost you one revert, not a week.
- **If it proposes changing earlier-phase code, ask why before agreeing.** Sometimes it's genuine (a Phase 3 schema gap surfacing in Phase 9); often it's drift.
- **Never let a gate slide.** The whole risk model depends on Phases 1 and 5 being solid before anything is layered on top.

---

## G. Post-v1 backlog — do not build during the phases above

- Export/import of tags and pinned folders
- Reading embedded container capture metadata for true capture-date sorting (§9.3)
- Network/NAS support
- Windows Explorer shell integration
- Auto-update
