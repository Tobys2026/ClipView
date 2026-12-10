# ClipView — Deployment Notes

Operational reference for rolling ClipView out to Windows 11 machines. This covers what the
installer does, what it supports, and how to read a failed rollout. It does not restate the spec.

## Artifact

`dist\VideoSorterSetup.exe`, produced by `build-installer.bat` (which runs
`tools\build-installer.ps1`). It is a single self-contained executable carrying the whole published
app as an embedded `app.zip`.

Not committed to the repository — `dist/` is gitignored. Rebuild it per release.

## Supported platforms

| Platform | Status |
| --- | --- |
| Windows 11 x64 | Supported |
| Windows 10 1809+ x64 | Supported (`TargetPlatformMinVersion` 10.0.17763) |
| Windows on ARM64 | **Not supported.** Installs and runs under x64 emulation only. |
| Windows x86 (32-bit) | Not shipped. |

### Why ARM64 is not supported

`VideoLAN.LibVLC.Windows` is pinned to exactly 3.0.18 by standing project rule, and that package
ships `build\x64` and `build\x86` native trees only — there is no ARM64 payload. A native ARM64
build is therefore not possible without breaking the pin.

On an ARM64 machine the installer proceeds but logs a warning, and the app logs a second warning at
startup when it detects it is running emulated. Video decoding is noticeably slower there. Exclude
ARM64 devices from the deployment ring, or accept the performance cost explicitly.

## Install behaviour

- **Per-user and unelevated.** Installs to `%LocalAppData%\Programs\VideoSorter`. The app never
  requires admin rights, and the setup binary carries an `asInvoker` manifest so Windows' installer
  filename heuristic does not silently prompt for elevation (which would install into the wrong
  profile).
- **Registers** a Start Menu shortcut, a desktop shortcut, and an Add/Remove Programs entry under
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\VideoSorter`.
- **Upgrades** by removing the install directory and re-extracting. The previously installed version
  is read from the registry and logged first.
- **User data is never touched by install or uninstall.** The library database, logs and thumbnail
  cache live under `%LocalAppData%\VideoSorter` and survive both.

### Command line

| Command | Behaviour |
| --- | --- |
| `VideoSorterSetup.exe` | Interactive wizard. |
| `VideoSorterSetup.exe /silent` | Unattended install, no UI. |
| `VideoSorterSetup.exe /uninstall` | Unattended uninstall. |

`/silent` and `/uninstall` attach to the calling console and write a transcript to
`%LocalAppData%\VideoSorter\logs\installer.log`.

### Exit codes

Deployment tooling should treat anything non-zero as a failure. These are defined in
`tools\Installer\InstallEngine.cs`.

| Code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | Unexpected error — see the transcript |
| 2 | Payload missing (the setup binary is corrupt or truncated) |
| 3 | Could not prepare the install directory |
| 4 | Extraction failed — most often antivirus interference |
| 5 | Post-install verification failed — files missing after extraction |
| 6 | Installed, but shortcuts could not be created (AppLocker/WDAC environments) |
| 7 | Installed, but the Add/Remove Programs entry could not be written |
| 8 | Unsupported platform |
| 9 | A running instance could not be closed |

Code 6 means the app *is* installed and launchable from
`%LocalAppData%\Programs\VideoSorter\VideoSorter.App.exe`; only the shortcuts are missing.

### Detection rule

For Intune or SCCM, detect on the registry value:

```
HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\VideoSorter\DisplayVersion
```

`DisplayVersion` is read at install time off the published `VideoSorter.App.exe` via
`FileVersionInfo`, so it always matches what actually shipped. The single source is `<Version>` in
`src\VideoSorter.App\VideoSorter.App.csproj` — bump that and nothing else.

## Known deployment considerations

**Code signing.** The setup binary and the app binary are currently unsigned. Unsigned, SmartScreen
will warn on first run on every machine, and the installer's behavioural profile (self-extracting,
writes to LocalAppData, kills processes, writes registry keys) is a plausible antivirus heuristic
match. Sign both before any broad rollout.

**Uninstaller size.** `Uninstall.exe` is a copy of the setup binary, so it carries the embedded
payload — roughly 300 MB sits in the install directory purely to support uninstall. Splitting out a
small standalone uninstaller would reclaim it.

**Long paths.** The app manifest opts into Win32 long paths, but that only takes effect where
`HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\LongPathsEnabled` is 1 — off by default on
Windows 11. Without it, files nested deeper than 260 characters fail inside the FFmpeg and libVLC
native calls, which surfaces as "corrupt file" rather than as a configuration problem. Both the
installer and the app log a warning when the policy is off. Setting it requires admin, so it belongs
in machine policy, not in the installer.

**Single instance.** The app allows one instance per user data directory, guarded by a
session-scoped mutex keyed on the `%LocalAppData%` path. Launching a second copy focuses the
existing window and exits 0. The same user in two concurrent sessions is not covered by the mutex;
SQLite's own locking and the `busy_timeout` in `DatabaseConnectionFactory` keep that safe from
corruption, but the duplicated background scanning is not prevented.

## Diagnosing a failed rollout

Collect these from an affected machine:

| Path | Contents |
| --- | --- |
| `%LocalAppData%\VideoSorter\logs\installer.log` | Install/uninstall transcript |
| `%LocalAppData%\VideoSorter\logs\startup-error.log` | Unbuffered fatal startup breadcrumbs |
| `%LocalAppData%\VideoSorter\logs\log-<date>.txt` | Rolling application log |

The application log records version, process and OS architecture, OS version, whether the process is
running emulated, and whether long paths are enabled — enough to characterise the machine without a
round trip.

If a schema migration fails, the library is snapshotted first to
`%LocalAppData%\VideoSorter\library.db.v<N>.bak`, where `<N>` is the schema version before the
attempted upgrade.
