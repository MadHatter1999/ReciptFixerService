using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using ReceiptGuardian.Core;

namespace ReceiptGuardian.UI
{
    /// <summary>
    /// Notification-area icon for the logged-on user. The correction itself runs in the Windows service (which starts at
    /// boot without a logon); the tray only shows its state, warns when receipts stop being corrected, and gives quick access.
    /// </summary>
    internal sealed class TrayApp : ApplicationContext
    {
        private readonly NotifyIcon _icon;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly ToolStripMenuItem _status, _start, _stop;
        private Icon _activeIcon, _idleIcon;
        private ServiceControllerStatus? _lastState;
        private bool _first = true;
        private string _lastJob;
        private string _lastJobSummary = "";
        private MainForm _form;

        public static int Run()
        {
            using (var single = new Mutex(true, @"Local\ReceiptGuardianTray", out bool mine))
            {
                if (!mine) return 0; // already in this user's tray
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
                return 0;
            }
        }

        private TrayApp()
        {
            _activeIcon = AppIcon.Tray(true);
            _idleIcon = AppIcon.Tray(false);

            _status = new ToolStripMenuItem("Receipt Guardian") { Enabled = false };
            var open = new ToolStripMenuItem("Open Receipt Guardian", null, (s, e) => OpenWindow()) { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) };
            _start = new ToolStripMenuItem("Start correcting receipts", null, (s, e) => ServiceCommand("--start-service"));
            _stop = new ToolStripMenuItem("Stop correcting receipts", null, (s, e) => ServiceCommand("--stop-service"));
            var jobs = new ToolStripMenuItem("Recent receipts folder", null, (s, e) => Explore(Settings.JobsDir));
            var logs = new ToolStripMenuItem("Log folder", null, (s, e) => Explore(Settings.LogDir));
            var exit = new ToolStripMenuItem("Hide tray icon", null, (s, e) => ExitThread());

            var menu = new ContextMenuStrip();
            menu.Items.AddRange(new ToolStripItem[] { _status, new ToolStripSeparator(), open, _start, _stop, new ToolStripSeparator(), jobs, logs, new ToolStripSeparator(), exit });

            _icon = new NotifyIcon { Icon = _idleIcon, Text = "Receipt Guardian", ContextMenuStrip = menu, Visible = true };
            _icon.DoubleClick += (s, e) => OpenWindow();

            _timer = new System.Windows.Forms.Timer { Interval = 3000 };
            _timer.Tick += (s, e) => Poll();
            _timer.Start();
            Poll();
            // Logoff, shutdown, or the installer's Restart Manager asking us to close so the exe can be replaced.
            Microsoft.Win32.SystemEvents.SessionEnded += (s, e) => ExitThread();
        }

        private void Poll()
        {
            var state = Installer.ServiceStatus();
            bool running = state == ServiceControllerStatus.Running;
            _icon.Icon = running ? _activeIcon : _idleIcon;

            string stateText = state == null ? "not installed"
                : running ? "running"
                : state == ServiceControllerStatus.Stopped ? "stopped - receipts print uncorrected"
                : state.ToString().ToLowerInvariant();
            _status.Text = "Receipt Guardian: " + stateText;
            _start.Enabled = state != null && !running;
            _stop.Enabled = running;

            if (!_first && _lastState == ServiceControllerStatus.Running && !running)
                _icon.ShowBalloonTip(8000, "Receipt Guardian stopped", "Receipts now print without correction.", ToolTipIcon.Warning);
            _lastState = state;

            CheckLatestJob();
            var tip = "Receipt Guardian: " + (running ? "running" : state == null ? "not installed" : "stopped");
            if (_lastJobSummary.Length > 0) tip += "\n" + _lastJobSummary;
            _icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            _first = false;
        }

        /// <summary>Shows the latest receipt in the tooltip and pops a warning when the receipt form itself lost content.</summary>
        private void CheckLatestJob()
        {
            try
            {
                var latest = new DirectoryInfo(Settings.JobsDir).GetFiles("*.txt").OrderByDescending(f => f.Name).FirstOrDefault();
                if (latest == null || latest.Name == _lastJob) return;
                bool isNew = _lastJob != null || !_first;
                _lastJob = latest.Name;
                var lines = File.ReadAllLines(latest.FullName);
                var result = lines.FirstOrDefault(l => l.StartsWith("Result: "))?.Substring(8) ?? (lines.Any(l => l.StartsWith("Correction failed")) ? "printed uncorrected" : "");
                _lastJobSummary = $"Last receipt {latest.LastWriteTime:HH:mm}: {result.ToLowerInvariant()}";
                if (!isNew) return;
                int i = Array.FindIndex(lines, l => l.StartsWith("Content already missing"));
                if (i >= 0 && i + 1 < lines.Length)
                    _icon.ShowBalloonTip(10000, "Receipt form problem", lines[i + 1].Trim().TrimStart('!', ' '), ToolTipIcon.Warning);
                else if (lines.Any(l => l.StartsWith("Correction failed")))
                    _icon.ShowBalloonTip(10000, "Receipt printed uncorrected", "See the log for details.", ToolTipIcon.Warning);
            }
            catch { }
        }

        private void OpenWindow()
        {
            if (_form == null || _form.IsDisposed)
            {
                _form = new MainForm();
                _form.FormClosed += (s, e) => { _form = null; Housekeeping.CompactMemory(); };
            }
            _form.Show();
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
            _form.Activate();
        }

        private void ServiceCommand(string arg)
        {
            int rc = Installer.RunElevated(arg);
            if (rc > 0) _icon.ShowBalloonTip(5000, "Receipt Guardian", "The service did not respond - see the log.", ToolTipIcon.Error);
            Poll();
        }

        private static void Explore(string dir)
        {
            try { Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        protected override void ExitThreadCore()
        {
            _timer.Stop();
            _icon.Visible = false;
            _icon.Dispose();
            _form?.Close();
            _activeIcon.Dispose();
            _idleIcon.Dispose();
            base.ExitThreadCore();
        }
    }
}
