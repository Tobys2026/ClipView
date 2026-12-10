using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace VideoSorter.Installer
{
    /// <summary>
    /// Process exit codes. Fleet deployment tooling (Intune, SCCM, PDQ) keys off these, so every
    /// failure path must return a distinct non-zero value rather than dying silently.
    /// </summary>
    internal static class ExitCodes
    {
        public const int Success = 0;
        public const int UnexpectedError = 1;
        public const int PayloadMissing = 2;
        public const int InstallDirPrepFailed = 3;
        public const int ExtractionFailed = 4;
        public const int VerificationFailed = 5;
        public const int ShortcutFailed = 6;
        public const int RegistryFailed = 7;
        public const int UnsupportedPlatform = 8;
        public const int AppStillRunning = 9;
    }

    /// <summary>Outcome of an install or uninstall run.</summary>
    internal sealed record InstallResult(int ExitCode, string Message)
    {
        public bool Succeeded => ExitCode == ExitCodes.Success;
        public static InstallResult Ok(string message = "Completed successfully.") =>
            new(ExitCodes.Success, message);
    }

    /// <summary>
    /// Coarse progress for the UI. Emitted often; consumers are expected to throttle. A class
    /// rather than a struct so the worker publishing it and the UI timer reading it exchange a
    /// single atomic reference - a multi-field struct can be read torn across threads.
    /// </summary>
    internal sealed record InstallProgress(string Component, string Detail, double Percent);

    /// <summary>
    /// All install and uninstall behaviour, shared by the GUI wizard (InstallerWindow) and the
    /// /silent and /uninstall command-line paths (Program). Both entry points previously carried
    /// their own copy of extraction, shortcut creation and uninstall-key registration; the copies
    /// had already begun to diverge.
    /// </summary>
    internal static class InstallEngine
    {
        public const string AppName = "ClipView";
        public const string ExecutableName = "VideoSorter.App.exe";
        public const string UninstallerName = "Uninstall.exe";
        public const string RegistryKeyName = "VideoSorter";
        private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";

        /// <summary>Per-user install root. Deliberately unelevated - the app never requires admin.</summary>
        public static string DefaultInstallDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "VideoSorter");

        // ---------------------------------------------------------------- install

        /// <summary>
        /// Installs the embedded payload into <paramref name="installDir"/>. Never throws: every
        /// failure is converted into a non-zero <see cref="InstallResult"/> so both the GUI and the
        /// silent path can report it accurately.
        /// </summary>
        public static InstallResult Install(
            string installDir,
            Action<string> log,
            Action<InstallProgress> progress)
        {
            try
            {
                return InstallCore(installDir, log, progress);
            }
            catch (Exception ex)
            {
                log($"FATAL: {ex.GetType().Name}: {ex.Message}");
                return new InstallResult(ExitCodes.UnexpectedError, ex.Message);
            }
        }

        private static InstallResult InstallCore(
            string installDir,
            Action<string> log,
            Action<InstallProgress> progress)
        {
            log($"{AppName} installer");
            log($"Target directory: {installDir}");

            foreach (string warning in GetEnvironmentWarnings())
            {
                log($"WARNING: {warning}");
            }

            string? previousVersion = ReadInstalledVersion();
            if (previousVersion != null)
            {
                log($"Existing installation detected (version {previousVersion}). It will be replaced.");
            }

            // [1/5] Close any running instance.
            progress(new InstallProgress("Preparing", "Closing running instances...", 0));
            log("[1/5] Closing any running ClipView instance...");
            if (!StopRunningApp(log))
            {
                return new InstallResult(
                    ExitCodes.AppStillRunning,
                    "ClipView is still running and could not be closed. Close it and run setup again.");
            }

            // [2/5] Prepare the directory. Unlike the previous version this failure is fatal:
            // extracting over a stale tree silently produces a mixed-version install.
            progress(new InstallProgress("Preparing", "Preparing installation folder...", 0));
            log("[2/5] Preparing installation directory...");
            try
            {
                if (Directory.Exists(installDir))
                {
                    Directory.Delete(installDir, recursive: true);
                }
                Directory.CreateDirectory(installDir);
            }
            catch (Exception ex)
            {
                log($"ERROR: could not prepare {installDir}: {ex.Message}");
                return new InstallResult(
                    ExitCodes.InstallDirPrepFailed,
                    $"Could not prepare the installation folder: {ex.Message}");
            }

            // [3/5] Extract.
            log("[3/5] Unpacking application components and dependencies...");
            Stream? payload = OpenPayload();
            if (payload == null)
            {
                log("ERROR: application payload (app.zip) not found in this executable.");
                return new InstallResult(
                    ExitCodes.PayloadMissing,
                    "Setup is corrupt: the application payload is missing. Re-download the installer.");
            }

            List<string> expectedFiles;
            long totalBytes;
            try
            {
                using (payload)
                using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
                {
                    (expectedFiles, totalBytes) = ExtractArchive(archive, installDir, log, progress);
                }
            }
            catch (Exception ex)
            {
                log($"ERROR: extraction failed: {ex.GetType().Name}: {ex.Message}");
                return new InstallResult(
                    ExitCodes.ExtractionFailed,
                    $"Extraction failed: {ex.Message}. Antivirus software may be blocking setup.");
            }

            log($"Extracted {expectedFiles.Count} files ({totalBytes / (1024 * 1024)} MB).");

            // Verify before claiming success. Previously setup reported success unconditionally.
            progress(new InstallProgress("Verifying", "Verifying installed files...", 97));
            log("Verifying extracted files...");
            var missing = expectedFiles.Where(p => !File.Exists(p)).Take(5).ToList();
            if (missing.Count > 0)
            {
                foreach (string m in missing) log($"ERROR: missing after extraction: {m}");
                return new InstallResult(
                    ExitCodes.VerificationFailed,
                    "Verification failed: some files are missing after extraction. "
                    + "Antivirus software may have quarantined them.");
            }

            string targetExePath = Path.Combine(installDir, ExecutableName);
            if (!File.Exists(targetExePath))
            {
                log($"ERROR: {ExecutableName} is missing from the completed install.");
                return new InstallResult(
                    ExitCodes.VerificationFailed,
                    $"Verification failed: {ExecutableName} was not installed.");
            }

            string version = ReadPayloadVersion(targetExePath);
            log($"Installed version: {version}");

            CopySelfAsUninstaller(installDir, log);

            // [4/5] Shortcuts.
            progress(new InstallProgress("Integrating", "Creating shortcuts...", 98));
            log("[4/5] Creating Start Menu and desktop shortcuts...");
            string startMenuShortcut = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", $"{AppName}.lnk");
            string desktopShortcut = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppName}.lnk");

            bool shortcutsOk = true;
            shortcutsOk &= TryCreateShortcut(startMenuShortcut, targetExePath, installDir, AppName, log);
            shortcutsOk &= TryCreateShortcut(desktopShortcut, targetExePath, installDir, AppName, log);
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);

            // [5/5] Add/Remove Programs.
            progress(new InstallProgress("Integrating", "Registering with Add/Remove Programs...", 99));
            log("[5/5] Registering Add/Remove Programs entry...");
            if (!TryRegisterUninstallKey(installDir, version, totalBytes, log))
            {
                return new InstallResult(
                    ExitCodes.RegistryFailed,
                    "The application was installed but could not be registered in Add/Remove Programs.");
            }

            progress(new InstallProgress("Done", "Installation complete", 100));

            if (!shortcutsOk)
            {
                // Non-fatal, but the user must be told: silently shipping an install with no way to
                // launch it is what the previous catch-all did.
                log("WARNING: installation completed, but one or more shortcuts could not be created.");
                return new InstallResult(
                    ExitCodes.ShortcutFailed,
                    $"Installed to {installDir}, but shortcuts could not be created. "
                    + $"Launch the app directly from {targetExePath}.");
            }

            log($"SUCCESS: {AppName} {version} installed.");
            return InstallResult.Ok($"{AppName} {version} installed successfully.");
        }

        /// <summary>
        /// Extracts every entry, rejecting any whose resolved path escapes <paramref name="installDir"/>.
        /// Returns the files written and their total size.
        /// </summary>
        private static (List<string> Files, long TotalBytes) ExtractArchive(
            ZipArchive archive,
            string installDir,
            Action<string> log,
            Action<InstallProgress> progress)
        {
            // Trailing separator matters: without it "C:\...\VideoSorter" also prefix-matches
            // "C:\...\VideoSorterEvil".
            string root = Path.GetFullPath(installDir);
            if (!root.EndsWith(Path.DirectorySeparatorChar))
            {
                root += Path.DirectorySeparatorChar;
            }

            var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
            var written = new List<string>(entries.Count);
            long totalBytes = 0;
            string currentComponent = "";

            for (int i = 0; i < entries.Count; i++)
            {
                ZipArchiveEntry entry = entries[i];

                // Zip-slip guard. The payload is built by our own script, so this is defence in
                // depth rather than a live hole - but the standing rule is that every destination
                // path is resolved and validated before anything is written to it.
                string targetFilePath = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!targetFilePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Archive entry '{entry.FullName}' resolves outside the installation folder. "
                        + "The installer payload is corrupt or has been tampered with.");
                }

                string? directoryName = Path.GetDirectoryName(targetFilePath);
                if (!string.IsNullOrEmpty(directoryName))
                {
                    Directory.CreateDirectory(directoryName);
                }

                entry.ExtractToFile(targetFilePath, overwrite: true);
                written.Add(targetFilePath);
                totalBytes += entry.Length;

                string component = ClassifyComponent(entry.FullName);
                if (component != currentComponent)
                {
                    currentComponent = component;
                    // One log line per component, not per file. The previous version logged every
                    // entry and force-scrolled the log box on each one, which on a payload of a few
                    // thousand files made setup look hung.
                    log($"Installing component: {component}");
                }

                // Extraction is 0-95%; verification and integration hold the remainder.
                double percent = (i + 1) / (double)entries.Count * 95.0;
                progress(new InstallProgress(component, $"{entry.Name} ({i + 1:N0} of {entries.Count:N0})", percent));
            }

            return (written, totalBytes);
        }

        /// <summary>Friendly component name for a payload path, used to group progress reporting.</summary>
        public static string ClassifyComponent(string path)
        {
            string lower = path.ToLowerInvariant();
            if (lower.Contains("libvlc")) return "LibVLC 3.0.18 Video Decoder Plugins";
            if (lower.Contains("microsoft.ui") || lower.Contains("winui") || lower.Contains("microsoft.windowsappruntime"))
                return "Windows App SDK & WinUI 3 Runtime";
            if (lower.Contains("sqlite")) return "SQLite 3 Database Storage Engine";
            if (lower.Contains("ffmpeg") || lower.Contains("avcodec") || lower.Contains("avformat"))
                return "FFmpeg Media Codecs & Probe Engine";
            if (lower.EndsWith(".png") || lower.EndsWith(".ico") || lower.Contains("assets"))
                return "Application Assets & Resources";
            if (lower.StartsWith("system.") || lower.StartsWith("microsoft.net")) return ".NET 10 Desktop Runtime";
            return "ClipView Core Binary";
        }

        // ---------------------------------------------------------------- uninstall

        /// <summary>Removes shortcuts, the uninstall key, and finally the install directory itself.</summary>
        public static InstallResult Uninstall(string installDir, Action<string> log)
        {
            try
            {
                log($"Uninstalling {AppName} from {installDir}...");

                if (!StopRunningApp(log))
                {
                    return new InstallResult(
                        ExitCodes.AppStillRunning,
                        "ClipView is still running and could not be closed.");
                }

                foreach (string shortcut in new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", $"{AppName}.lnk"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppName}.lnk"),
                })
                {
                    try
                    {
                        if (File.Exists(shortcut))
                        {
                            File.Delete(shortcut);
                            log($"Removed shortcut: {shortcut}");
                        }
                    }
                    catch (Exception ex)
                    {
                        log($"WARNING: could not remove {shortcut}: {ex.Message}");
                    }
                }

                SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);

                try
                {
                    using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, writable: true);
                    key?.DeleteSubKeyTree(RegistryKeyName, throwOnMissingSubKey: false);
                    log("Removed Add/Remove Programs entry.");
                }
                catch (Exception ex)
                {
                    log($"WARNING: could not remove the uninstall registry key: {ex.Message}");
                }

                ScheduleSelfDeletingCleanup(installDir, log);

                // User data under %LocalAppData%\VideoSorter (library.db, logs, thumbnail cache) is
                // deliberately left in place, so reinstalling keeps the user's library.
                log("Note: your library database and cache under %LocalAppData%\\VideoSorter were kept.");
                log("SUCCESS: uninstall complete.");
                return InstallResult.Ok("Uninstalled successfully.");
            }
            catch (Exception ex)
            {
                log($"FATAL: {ex.GetType().Name}: {ex.Message}");
                return new InstallResult(ExitCodes.UnexpectedError, ex.Message);
            }
        }

        /// <summary>
        /// The uninstaller runs from inside the directory it must delete, so the final rmdir is
        /// handed to a detached cmd that waits for this process to exit first.
        /// </summary>
        private static void ScheduleSelfDeletingCleanup(string installDir, Action<string> log)
        {
            try
            {
                string tempCmd = Path.Combine(Path.GetTempPath(), "cleanup_videosorter.bat");
                File.WriteAllText(
                    tempCmd,
                    "@echo off\r\n"
                    + "timeout /t 3 /nobreak > nul\r\n"
                    + $"rmdir /s /q \"{installDir}\"\r\n"
                    + "del \"%~f0\"\r\n");

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"{tempCmd}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
                log("Scheduled removal of the installation folder.");
            }
            catch (Exception ex)
            {
                log($"WARNING: could not schedule folder cleanup: {ex.Message}. "
                    + $"You can delete {installDir} manually.");
            }
        }

        // ---------------------------------------------------------------- process control

        /// <summary>
        /// Asks any running instance to close, and only force-kills if it refuses. The app performs
        /// journaled file operations; an unconditional Kill relied on crash recovery to clean up
        /// after a move that was already in flight.
        /// </summary>
        public static bool StopRunningApp(Action<string> log)
        {
            Process[] running;
            try
            {
                running = Process.GetProcessesByName("VideoSorter.App");
            }
            catch (Exception ex)
            {
                log($"WARNING: could not enumerate running processes: {ex.Message}");
                return true;
            }

            if (running.Length == 0) return true;

            log($"Found {running.Length} running instance(s); asking them to close...");

            foreach (Process proc in running)
            {
                using (proc)
                {
                    try
                    {
                        if (proc.CloseMainWindow())
                        {
                            // Generous: an in-flight move or an open journal transaction should be
                            // allowed to finish rather than be torn in half.
                            if (proc.WaitForExit(10000))
                            {
                                log("Instance closed gracefully.");
                                continue;
                            }
                        }

                        log("Instance did not close in time; terminating it.");
                        proc.Kill();
                        if (!proc.WaitForExit(5000))
                        {
                            log("ERROR: a ClipView process could not be terminated.");
                            return false;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Already exited between enumeration and here.
                    }
                    catch (Exception ex)
                    {
                        log($"ERROR: could not stop a running instance: {ex.Message}");
                        return false;
                    }
                }
            }

            return true;
        }

        // ---------------------------------------------------------------- payload & version

        /// <summary>Opens the embedded app.zip, falling back to one sitting next to the exe.</summary>
        private static Stream? OpenPayload()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            string? zipResourceName = Array.Find(
                assembly.GetManifestResourceNames(),
                r => r.EndsWith("app.zip", StringComparison.OrdinalIgnoreCase));

            Stream? stream = zipResourceName != null
                ? assembly.GetManifestResourceStream(zipResourceName)
                : null;

            if (stream != null) return stream;

            string localZip = Path.Combine(AppContext.BaseDirectory, "app.zip");
            return File.Exists(localZip) ? File.OpenRead(localZip) : null;
        }

        /// <summary>
        /// The installed app binary is the single source of truth for the version, so setup cannot
        /// drift from what it actually shipped the way a hardcoded literal did.
        /// </summary>
        public static string ReadPayloadVersion(string exePath)
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(exePath);
                string? version = info.ProductVersion ?? info.FileVersion;
                if (!string.IsNullOrWhiteSpace(version))
                {
                    // InformationalVersion can carry a "+<commit sha>" suffix; ARP wants just digits.
                    int plus = version.IndexOf('+');
                    return (plus >= 0 ? version[..plus] : version).Trim();
                }
            }
            catch
            {
                // Fall through to the unknown marker below.
            }
            return "0.0.0";
        }

        /// <summary>Version currently recorded in Add/Remove Programs, or null if not installed.</summary>
        public static string? ReadInstalledVersion()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath + RegistryKeyName);
                return key?.GetValue("DisplayVersion") as string;
            }
            catch
            {
                return null;
            }
        }

        private static void CopySelfAsUninstaller(string installDir, Action<string> log)
        {
            try
            {
                string selfPath = Environment.ProcessPath ?? "";
                if (!string.IsNullOrEmpty(selfPath) && File.Exists(selfPath))
                {
                    File.Copy(selfPath, Path.Combine(installDir, UninstallerName), overwrite: true);
                    log($"Created {UninstallerName}.");
                }
            }
            catch (Exception ex)
            {
                // Non-fatal: the app still works, only Add/Remove Programs is degraded.
                log($"WARNING: could not create {UninstallerName}: {ex.Message}");
            }
        }

        // ---------------------------------------------------------------- environment checks

        /// <summary>
        /// Machine-level conditions that do not stop the install but change how the app behaves.
        /// Surfaced in the log so a failed rollout can be diagnosed from the installer output.
        /// </summary>
        public static IEnumerable<string> GetEnvironmentWarnings()
        {
            if (RuntimeInformation.OSArchitecture != Architecture.X64)
            {
                yield return $"This build is x64-only; the detected OS architecture is "
                    + $"{RuntimeInformation.OSArchitecture}. On ARM64 the app runs under x64 emulation, "
                    + "which noticeably slows video decoding.";
            }

            if (!AreLongPathsEnabled())
            {
                yield return "Win32 long paths are disabled on this machine. Video files nested more "
                    + "than 260 characters deep may fail to probe or play. Enable "
                    + @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\LongPathsEnabled to fix this.";
            }
        }

        /// <summary>
        /// The app manifest opts into long paths, but that only takes effect where the machine
        /// policy is also on - and it is off by default on Windows 11.
        /// </summary>
        public static bool AreLongPathsEnabled()
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\FileSystem");
                return Convert.ToInt32(key?.GetValue("LongPathsEnabled", 0) ?? 0) == 1;
            }
            catch
            {
                return false;
            }
        }

        // ---------------------------------------------------------------- registry

        private static bool TryRegisterUninstallKey(string installDir, string version, long sizeBytes, Action<string> log)
        {
            try
            {
                string uninstallerPath = Path.Combine(installDir, UninstallerName);
                string targetExePath = Path.Combine(installDir, ExecutableName);

                using RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath + RegistryKeyName);
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayIcon", targetExePath);
                key.SetValue("DisplayVersion", version);
                key.SetValue("Publisher", "ClipView Team");
                key.SetValue("InstallLocation", installDir);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                key.SetValue("UninstallString", $"\"{uninstallerPath}\" /uninstall");
                // winget and Intune uninstall flows look for the quiet variant; without it they
                // fall back to the interactive string and the removal appears to hang.
                key.SetValue("QuietUninstallString", $"\"{uninstallerPath}\" /uninstall");
                key.SetValue("EstimatedSize", (int)(sizeBytes / 1024), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                return true;
            }
            catch (Exception ex)
            {
                log($"ERROR: could not write the uninstall registry key: {ex.Message}");
                return false;
            }
        }

        // ---------------------------------------------------------------- shortcuts

        private static bool TryCreateShortcut(
            string shortcutPath, string targetPath, string workingDir, string description, Action<string> log)
        {
            try
            {
                string? parent = Path.GetDirectoryName(shortcutPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                Exception? failure = null;
                // IShellLink is an apartment-threaded object and this runs from a thread-pool
                // thread, so marshal it onto a short-lived STA rather than going through a proxy.
                var thread = new Thread(() =>
                {
                    try
                    {
                        CreateShortcutCore(shortcutPath, targetPath, workingDir, description);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                thread.Join();

                if (failure != null) throw failure;

                log($"Created shortcut: {shortcutPath}");
                return true;
            }
            catch (Exception ex)
            {
                log($"WARNING: could not create shortcut {shortcutPath}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Writes a .lnk through IShellLink directly. This previously shelled out to
        /// "powershell.exe -ExecutionPolicy Bypass" with a WScript.Shell COM call, which fails
        /// outright under AppLocker, WDAC or Constrained Language Mode - and did so inside a
        /// catch-all, leaving managed machines with an install and no way to launch it.
        /// </summary>
        private static void CreateShortcutCore(string shortcutPath, string targetPath, string workingDir, string description)
        {
            var link = (IShellLinkW)new ShellLink();
            link.SetPath(targetPath);
            link.SetWorkingDirectory(workingDir);
            link.SetDescription(description);
            link.SetIconLocation(targetPath, 0);
            ((IPersistFile)link).Save(shortcutPath, true);
            Marshal.FinalReleaseComObject(link);
        }

        private const uint SHCNE_ASSOCCHANGED = 0x08000000;

        [DllImport("shell32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport, Guid("0000010B-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder ppszFileName);
        }
    }
}
