using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace VideoSorter.Installer
{
    public partial class InstallerWindow : Window
    {
        private readonly string _installDir;
        private readonly StringBuilder _transcript = new();

        // The engine runs on a worker thread and reports far faster than the UI can usefully
        // repaint. Rather than marshalling per file, progress lands in these fields and the log in
        // this queue; a timer on the UI thread drains both at a fixed rate.
        private readonly ConcurrentQueue<string> _pendingLog = new();
        private InstallProgress? _latestProgress;
        private DispatcherTimer? _uiTimer;
        private int _logLineCount;

        private const int MaxLogLines = 500;

        /// <summary>Exit code for the wizard run, surfaced by Program so scripted runs can read it.</summary>
        public int ExitCode { get; private set; } = ExitCodes.UnexpectedError;

        public InstallerWindow()
        {
            InitializeComponent();

            _installDir = InstallEngine.DefaultInstallDir;
            FooterStatusText.Text = $"Target folder: {_installDir}";

            Loaded += InstallerWindow_Loaded;
        }

        private async void InstallerWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(100),
            };
            _uiTimer.Tick += (_, _) => DrainToUi();
            _uiTimer.Start();

            InstallResult result;
            try
            {
                result = await Task.Run(() => InstallEngine.Install(_installDir, EnqueueLog, ReportProgress));
            }
            catch (Exception ex)
            {
                // The engine is written not to throw, but an install that dies must never take the
                // window down with it - that used to leave a half-written install and no message.
                EnqueueLog($"FATAL: {ex}");
                result = new InstallResult(ExitCodes.UnexpectedError, ex.Message);
            }

            _uiTimer.Stop();
            DrainToUi();

            ExitCode = result.ExitCode;
            WriteTranscript();
            ShowOutcome(result);
        }

        private void EnqueueLog(string message) => _pendingLog.Enqueue(message);

        private void ReportProgress(InstallProgress progress) =>
            Interlocked.Exchange(ref _latestProgress, progress);

        /// <summary>Applies whatever the worker has produced since the last tick. UI thread only.</summary>
        private void DrainToUi()
        {
            bool appended = false;
            while (_pendingLog.TryDequeue(out string? line))
            {
                _transcript.AppendLine(line);
                LogTextBox.AppendText(line + "\n");
                _logLineCount++;
                appended = true;
            }

            if (appended)
            {
                TrimLogIfNeeded();
                LogTextBox.ScrollToEnd();
            }

            // Take whatever the worker published last and clear the slot, so an unchanged screen
            // costs nothing on the next tick.
            InstallProgress? p = Interlocked.Exchange(ref _latestProgress, null);
            if (p != null)
            {
                ComponentTitleText.Text = p.Component;
                ComponentSubtitleText.Text = p.Detail;
                InstallProgressBar.Value = p.Percent;
                PercentText.Text = $"{(int)p.Percent}%";
            }
        }

        /// <summary>Keeps the log box bounded so a long run cannot degrade into quadratic relayout.</summary>
        private void TrimLogIfNeeded()
        {
            if (_logLineCount <= MaxLogLines) return;

            string[] lines = LogTextBox.Text.Split('\n');
            int drop = lines.Length - MaxLogLines;
            if (drop <= 0) return;

            LogTextBox.Text = string.Join("\n", lines[drop..]);
            _logLineCount = MaxLogLines;
        }

        private void ShowOutcome(InstallResult result)
        {
            InstallingPanel.Visibility = Visibility.Collapsed;

            if (result.Succeeded)
            {
                FinishedPanel.Visibility = Visibility.Visible;
                LaunchButton.Visibility = Visibility.Visible;
                FooterStatusText.Text = "Ready to launch!";
                return;
            }

            FailedPanel.Visibility = Visibility.Visible;
            FailureMessageText.Text = result.Message;
            FailureCodeText.Text = $"Error code {result.ExitCode}. A transcript was saved to:\n{TranscriptPath}";
            FooterStatusText.Text = "Installation failed.";
            CloseButton.Visibility = Visibility.Visible;
        }

        private static string TranscriptPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VideoSorter", "logs", "installer.log");

        private void WriteTranscript()
        {
            try
            {
                string? dir = Path.GetDirectoryName(TranscriptPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(TranscriptPath, _transcript.ToString());
            }
            catch
            {
                // Losing the transcript must not turn a successful install into a failed one.
            }
        }

        private void LaunchButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(_installDir, InstallEngine.ExecutableName),
                    WorkingDirectory = _installDir,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not launch app: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Close();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    }
}
