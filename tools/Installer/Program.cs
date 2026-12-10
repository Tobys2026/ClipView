using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VideoSorter.Installer
{
    internal class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            bool uninstall = HasSwitch(args, "uninstall");
            bool silent = HasSwitch(args, "silent");
            string installDir = InstallEngine.DefaultInstallDir;

            if (uninstall || silent)
            {
                // This is a WinExe, so it has no console of its own. Attaching to the caller's lets
                // a deployment script or an admin running /silent by hand actually see the log.
                AttachConsole(ATTACH_PARENT_PROCESS);
            }

            // Silent and uninstall runs are driven by deployment tooling, so the transcript goes to
            // a file next to the app's own logs. Previously these paths reported nothing at all.
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VideoSorter", "logs", "installer.log");

            if (uninstall)
            {
                return Run(logPath, log => InstallEngine.Uninstall(installDir, log));
            }

            if (silent)
            {
                return Run(logPath, log => InstallEngine.Install(installDir, log, _ => { }));
            }

            var app = new System.Windows.Application();
            var window = new InstallerWindow();
            app.Run(window);
            // The wizard owns its own reporting; its result still becomes this process's exit code
            // so a scripted interactive run is not indistinguishable from a successful one.
            return window.ExitCode;
        }

        private static bool HasSwitch(string[] args, string name) =>
            Array.Exists(
                args,
                a => a.Equals("/" + name, StringComparison.OrdinalIgnoreCase)
                  || a.Equals("-" + name, StringComparison.OrdinalIgnoreCase)
                  || a.Equals("--" + name, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Runs an engine operation, writing a transcript and returning its exit code. Nothing here
        /// swallows a failure: the previous silent path wrapped every step in catch {} and always
        /// exited 0, so fleet tooling reported success on machines where nothing had installed.
        /// </summary>
        private static int Run(string logPath, Func<Action<string>, InstallResult> operation)
        {
            var transcript = new StringBuilder();
            void Log(string message)
            {
                transcript.AppendLine($"{DateTime.Now:HH:mm:ss} {message}");
                Console.WriteLine(message);
            }

            InstallResult result;
            try
            {
                result = operation(Log);
            }
            catch (Exception ex)
            {
                Log($"FATAL: {ex}");
                result = new InstallResult(ExitCodes.UnexpectedError, ex.Message);
            }

            Log($"Exit code {result.ExitCode}: {result.Message}");

            try
            {
                string? dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(logPath, transcript.ToString());
            }
            catch
            {
                // A missing transcript must not change the exit code the caller sees.
            }

            return result.ExitCode;
        }

        private const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachConsole(uint dwProcessId);
    }
}
