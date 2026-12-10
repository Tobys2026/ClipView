using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.UI.Xaml;
using Serilog;

namespace VideoSorter.App;

/// <summary>
/// Custom application entry point for unpackaged WinUI 3 executable. Spec §2, §4.2.
/// </summary>
public static class Program
{
    private const string MainWindowTitle = "ClipView";

    // Held for the lifetime of the process. Releasing or disposing this early would let a second
    // instance start while this one is still running.
    private static Mutex? _singleInstanceMutex;

    // Tracked separately from the handle: if creating the mutex fails we still start the app, and
    // calling ReleaseMutex on a mutex this thread does not own throws on the way out.
    private static bool _ownsSingleInstanceMutex;

    /// <summary>
    /// Program Main entry point initializing WinRT ComWrappers and WinUI Application loop. Spec §2, §4.2.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
    [STAThread]
    public static void Main(string[] args)
    {
        if (!TryAcquireSingleInstance())
        {
            // A second process would run its own folder watcher, probe queue and undo stack against
            // the same library.db and thumbnail cache. WAL keeps that from corrupting the file, but
            // the duplicated scanning and the two divergent undo stacks are still wrong.
            FocusExistingInstance();
            return;
        }

        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start((p) =>
            {
                var context = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                System.Threading.SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }
        catch (Exception ex)
        {
            // Serilog is configured in the App constructor, so a failure before that point leaves
            // Log as a silent no-op sink. Write an unbuffered breadcrumb first, then tell the user:
            // a process that dies with no window and no message is the most expensive possible
            // support ticket once this is on a lot of machines.
            WriteStartupBreadcrumb(ex);
            Log.Fatal(ex, "Unhandled exception in Program.Main entry point.");
            Log.CloseAndFlush();
            ShowStartupFailure(ex);
        }
        finally
        {
            if (_ownsSingleInstanceMutex)
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            _singleInstanceMutex?.Dispose();
        }
    }

    /// <summary>
    /// Claims the single-instance mutex for this user's data directory. Spec §4.2.
    /// </summary>
    private static bool TryAcquireSingleInstance()
    {
        try
        {
            // The contended resource is the library under %LocalAppData%, so the mutex is keyed on
            // that path: two different users each get their own instance, as they should. Session
            // scope ("Local\") avoids needing SeCreateGlobalPrivilege, which standard users do not
            // reliably have; the rarer same-user-two-sessions case is still held safe by SQLite's
            // own locking and the busy_timeout in DatabaseConnectionFactory.
            string dataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoSorter");
            string key = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(dataRoot.ToLowerInvariant())))[..16];

            _singleInstanceMutex = new Mutex(initiallyOwned: false, $"Local\\VideoSorter.SingleInstance.{key}");
            _ownsSingleInstanceMutex = _singleInstanceMutex.WaitOne(TimeSpan.Zero, exitContext: false);
            return _ownsSingleInstanceMutex;
        }
        catch (AbandonedMutexException)
        {
            // The previous owner crashed without releasing. WaitOne has still granted it to us.
            _ownsSingleInstanceMutex = true;
            return true;
        }
        catch (Exception ex)
        {
            // Never let the guard itself stop the app from starting. Ownership stays false, so the
            // finally block will not try to release a mutex this thread never acquired.
            WriteStartupBreadcrumb(ex, "single-instance check failed; starting anyway");
            return true;
        }
    }

    /// <summary>
    /// Restores and foregrounds the window of the instance that is already running. Spec §4.2.
    /// </summary>
    private static void FocusExistingInstance()
    {
        try
        {
            var currentProcess = Process.GetCurrentProcess();
            var otherProcess = Process.GetProcessesByName(currentProcess.ProcessName)
                .FirstOrDefault(p => p.Id != currentProcess.Id);

            if (otherProcess == null) return;

            IntPtr hwnd = otherProcess.MainWindowHandle;
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                hwnd = FindWindowForProcess(otherProcess.Id, MainWindowTitle);
            }

            if (hwnd == IntPtr.Zero) return;

            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }
            SetForegroundWindow(hwnd);
        }
        catch
        {
            // Best effort. Failing to focus the other window must not produce an error dialog.
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private static IntPtr FindWindowForProcess(int processId, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, lParam) =>
        {
            if (IsWindowVisible(hWnd))
            {
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == (uint)processId)
                {
                    var sb = new StringBuilder(256);
                    GetWindowText(hWnd, sb, sb.Capacity);
                    if (sb.ToString() == title)
                    {
                        found = hWnd;
                        return false;
                    }
                    if (found == IntPtr.Zero)
                    {
                        found = hWnd;
                    }
                }
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    /// <summary>
    /// Appends an unbuffered startup-failure breadcrumb. Spec §4.13. Serilog's file sink buffers
    /// and loses its final entries when the process fail-fasts, so this is written directly.
    /// </summary>
    private static void WriteStartupBreadcrumb(Exception ex, string? note = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StartupErrorLogPath)!);
            File.AppendAllText(
                StartupErrorLogPath,
                $"[{DateTime.Now:O}] {note ?? "startup failed"}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Nothing useful is left to do if even this fails.
        }
    }

    private static string StartupErrorLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VideoSorter", "logs", "startup-error.log");

    /// <summary>
    /// Shows a native message box describing a fatal startup failure. Spec §4.13. Uses MessageBoxW
    /// directly because the XAML stack is exactly what has just failed to come up.
    /// </summary>
    private static void ShowStartupFailure(Exception ex)
    {
        try
        {
            MessageBox(
                IntPtr.Zero,
                $"ClipView could not start.\n\n{ex.GetType().Name}: {ex.Message}\n\n"
                + $"Details were written to:\n{StartupErrorLogPath}",
                "ClipView",
                MB_OK | MB_ICONERROR);
        }
        catch
        {
            // A missing dialog must not itself throw on the way out.
        }
    }

    private const int SW_RESTORE = 9;
    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr hWnd, string lpText, string lpCaption, uint uType);
}
