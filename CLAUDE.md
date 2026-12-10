# Standing Rules for ClipView Development

## Source of truth
- The spec at `/docs/VIDEO_SORTER_SPEC.md` is authoritative. If a request conflicts with it, stop and flag the conflict rather than silently picking one.
- Never make an architectural decision that isn't already in the spec. If one is needed and the spec is silent, stop and ask.
- Never implement anything from the spec's §5 Non-Goals list.

## Scope discipline
- Build only what the current phase prompt asks for. Do not scaffold, stub, or pre-build later phases.
- Never refactor, rewrite, or restructure code from a previous phase unless the current prompt explicitly says to. Adding to existing code is fine; rewriting it is not.
- Never delete or replace an existing file wholesale. Edit in place.
- If earlier-phase code genuinely must change, say what and why before changing it.

## Architecture invariants
- `VideoSorter.Core` has no UI dependencies.
- All file operations go through command objects and the operation journal (spec §4.4). Never call `File.Move`/`File.Copy`/`File.Delete` directly from UI or view-model code.
- Every journal entry is written BEFORE the filesystem is touched, never after.
- All decode/hash/scan/probe work runs on background threads through a bounded queue (2–4 concurrent, tied to core count). Never one task per visible tile.
- Anything unmanaged (libVLC `MediaPlayer`/`Media`, FFmpeg contexts, file streams, `FileSystemWatcher`) is disposed deterministically via `using`/explicit lifecycle. Never rely on finalizers.
- Thumbnails and scrub strips are cached to disk, never held in RAM library-wide.
- All SQL goes through parameterised Dapper queries. Never string-concatenate SQL.
- `VideoLAN.LibVLC.Windows` is pinned to exactly 3.0.18. Never upgrade it, never float it on a version range.

## Safety
- Destructive operations must be journaled and reversible, except Recycle Bin deletes which are explicitly outside the undo stack (spec §4.6).
- Never operate on a path outside the user's added source folders or chosen targets. Resolve and validate every destination path before writing.
- Every disk deletion driven by a database-sourced path — not just command-layer file moves — must be contained-path-validated.
- The app runs unelevated. Never request or require admin rights.

## Debugging discipline
- Before finishing any task that touched a package reference, XAML, or app startup, run `.\smoke.ps1` and paste the result. "It builds" is not "it runs" — a WinUI app compiles cleanly and still fail-fasts at startup.
- Never diagnose from symptoms alone. Capture the actual error first. If the process dies silently, add unbuffered breadcrumbs (`File.AppendAllText`) — Serilog's file sink buffers and loses the final entries when the process fail-fasts, and WinUI native fail-fasts bypass managed exception handlers entirely.
- **Never flip-flop.** If fix A produces a new error and reverting A restores the old error, then A was correct and there is a *second* fault underneath. Stack the fixes; do not undo A. Two faults masking each other is the normal case, not a rare one.
- Isolate suspected framework, SDK, or NuGet faults in a minimal throwaway project before changing app code. A 20-line repro settles in one build what guessing settles in ten.
- When adding a NuGet package, check whether it already contains a package you reference separately. Two packages shipping the same assembly name silently break WinRT/WinUI activation — that is what `LibVLCSharp` + `LibVLCSharp.WinUI` did (see the comment in `VideoSorter.App.csproj`).

## Checkpointing
- Commit after every verified-working phase or feature, once `.\smoke.ps1` passes. A long-lived pile of uncommitted work makes "when did this break?" unanswerable and turns a one-line regression into an archaeology dig.

## Per-task discipline
- Every public class and method gets a one-line comment stating which spec section it implements.
- Before finishing any task, re-read the spec's §5 Non-Goals and confirm nothing built violates it.
