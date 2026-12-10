<p align="center">
  <img src="docs/images/logo.png" alt="ClipView logo" width="140">
</p>

<h1 align="center">ClipView</h1>

<p align="center">
  A fast, native Windows video organizer for sorting large local libraries into folders.<br>
  Browse, hover-preview, drag to sort, undo anything.
</p>

<p align="center">
  <a href="https://github.com/Tobys2026/ClipView/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/Tobys2026/ClipView/actions/workflows/ci.yml/badge.svg"></a>
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%2011-0078D4?logo=windows11&logoColor=white">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white">
  <img alt="UI" src="https://img.shields.io/badge/UI-WinUI%203-5C2D91">
  <img alt="Playback" src="https://img.shields.io/badge/playback-libVLC%203.0.18-FF8800?logo=vlcmediaplayer&logoColor=white">
</p>

---

## Overview

ClipView works on your **real files**. There is no import step and no virtual library. Every move, copy and rename is a normal filesystem operation, so the result shows up in Windows Explorer straight away.

The core loop is: browse a merged or per-folder view, hover a tile to preview it, drag or right-click to sort it into a target folder, and repeat across 2,000+ videos without slowdown.

## Why this exists

Sorting thousands of videos with Explorer means opening files one at a time, with no preview and no undo. Library managers solve that by importing everything into a private database, which leaves your folders out of sync with what the app shows. ClipView takes a different approach. It indexes your folders in place, previews instantly on hover, and makes every move reversible.

<!--
## Screenshots
Add images to docs/images/ and reference them here, for example:
![Browsing grid](docs/images/grid.png)
-->

## Engineering highlights

- **Journal-first, reversible file operations.** A command pattern plus a write-ahead operation journal gives atomic multi-file undo and crash recovery after a power loss mid-move.
- **Hover preview without file locks.** Scrub strips are pre-generated and image-swapped, so no player holds a handle on a file you're about to drag. The first design used live decoding, and it was dropped for this reason.
- **Responsive at scale.** SQL-backed paging keeps 2,000 items smooth, with a 2.6 ms average frame fetch. A 2,000-file index scan takes 0.18 s, and the FFmpeg probe pass takes 14.9 ms per file.
- **Bounded concurrency and deterministic cleanup.** Work runs through bounded queues, and unmanaged libVLC, FFmpeg and watcher resources are disposed explicitly. Peak handle growth was measured while processing 2,000 files.
- **Race-free live watching.** The app's own filesystem events are suppressed, and a reconciliation scan covers `FileSystemWatcher` buffer overflows.
- **Spec-driven development.** The project follows a written specification with a phase log, spike-first risk validation, and 50+ automated tests.

## Features

| Area | What you get |
| --- | --- |
| **Browsing** | Virtualized thumbnail grid or metadata list. Sort by name, date, size, duration or resolution. Merged or per-folder views. Follows the Windows light/dark theme. |
| **Search & filter** | Debounced filename search. Filter by resolution, duration bucket, date and tags. All of it runs as SQL against a local index. |
| **Hover preview** | Pre-generated scrub strips (about 10 frames per video) are swapped as the cursor moves across a tile. No player is created and no file handle is held, so the file you're hovering can always be moved. |
| **Playback** | libVLC-powered inline player in the browsing pane, with a pop-out window for multi-monitor setups. Scrub, volume, speed and fullscreen. |
| **Sorting** | Drag onto pinned folders or the folder tree, or use right-click "Add to folder". Choose move or copy by default. Conflict prompts with Overwrite, Skip or Auto-Rename. |
| **Safe by design** | Every file operation is a command written to a persistent **operation journal before** the disk is touched. Undo/redo (`Ctrl+Z` / `Ctrl+Y`) and crash recovery (Resume, Rollback or Leave as is) work from that journal. |
| **File management** | Rename, create folders, and delete to the Recycle Bin (permanent delete is opt-in with confirmation). |
| **Live library** | `FileSystemWatcher` on every source folder with debouncing, suppression of the app's own changes, and a reconciliation scan as a backstop. |
| **Organization** | Tagging with preset tags, duplicate detection (staged partial then full hashing), smart-sort by metadata, library stats, and a problem-files panel for corrupt or unreadable media. |

## Tech stack

| Layer | Choice |
| --- | --- |
| UI | WinUI 3 (Windows App SDK), unpackaged, MVVM with CommunityToolkit.Mvvm |
| Language / runtime | C# on .NET 10 |
| Playback | LibVLCSharp, `VideoLAN.LibVLC.Windows` **pinned to 3.0.18** |
| Thumbnails & scrub strips | FFmpeg in-process via FFmpeg.AutoGen (LGPL build), D3D11 hardware decode with CPU fallback |
| Data | SQLite with Microsoft.Data.Sqlite and Dapper (parameterised queries only), versioned SQL migrations |
| Logging | Serilog rolling file log in `%LocalAppData%\VideoSorter\logs` |
| Tests | xUnit |

## Architecture

```
src/
├── VideoSorter.App     WinUI 3 front end: views, view models, playback
├── VideoSorter.Core    Commands, journal, scanner, undo, services (no UI dependencies)
├── VideoSorter.Data    SQLite repositories and migration runner
└── VideoSorter.Media   FFmpeg probe, thumbnail / scrub-strip cache
tests/                  xUnit unit and integration tests
tools/                  Installer, synthetic fixture generator
spikes/                 libVLC-in-WinUI stability spikes
docs/                   Spec, build prompts, project state, deployment notes
```

Key invariants, enforced by project convention:

- All file operations go through command objects and the journal. There are no direct `File.Move`, `File.Copy` or `File.Delete` calls from UI code.
- Journal entries are written **before** the filesystem is touched.
- Decode, hash and scan work runs on a bounded background queue and never spawns one task per tile.
- Unmanaged resources (libVLC, FFmpeg, watchers) are disposed deterministically.
- The app runs **unelevated** and validates every destination path.

## Getting started

### Requirements

- Windows 11 (Windows 10 1809+ x64 also works)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Windows App SDK runtime (installed with Visual Studio's WinUI workload)

### Build and run

```powershell
git clone https://github.com/Tobys2026/ClipView.git
cd ClipView

.\run.ps1          # build and launch
.\run.ps1 -NoBuild # launch the last build
```

`run.bat` does the same from `cmd`.

### Test

```powershell
dotnet test tests\VideoSorter.Tests

.\smoke.ps1        # builds, launches, and verifies a real window appears
```

To generate a synthetic library (2,000 videos plus edge cases) for testing, run `tools\generate-fixtures.cmd`. It needs FFmpeg on your `PATH`.

### Build the installer

```powershell
.\build-installer.bat
```

This produces a per-user, unelevated `dist\VideoSorterSetup.exe`. See [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) for supported platforms and install behaviour.

## Documentation

- [Project specification](docs/VIDEO_SORTER_SPEC_Main.md)
- [Project state and phase log](docs/PROJECT_STATE.md)
- [Deployment notes](docs/DEPLOYMENT.md)
- [Changelog](CHANGELOG.md)

## Status

Phases 0 to 22 are complete: scanning, browsing, hover preview, playback, sorting, undo/redo, watching, duplicates, tagging, smart-sort, stats, settings and first-run handling. Phase 23 (installer and release validation) is in progress. Windows on ARM64 is not supported, because libVLC 3.0.18 ships no ARM64 build.

> The codebase predates the ClipView name, so namespaces and projects are still called `VideoSorter`.

## Licensing notes

libVLC and FFmpeg are LGPL and are linked dynamically. The bundled FFmpeg build must stay LGPL-configured.
