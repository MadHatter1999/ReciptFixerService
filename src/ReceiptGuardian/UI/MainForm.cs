using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Windows.Forms;
using ReceiptGuardian.Core;
using ReceiptGuardian.Printing;
using ReceiptGuardian.Render;
using HorizontalAlignment = ReceiptGuardian.Core.HorizontalAlignment;

namespace ReceiptGuardian.UI
{
    /// <summary>Printer selection, margins, service control and before/after preview.</summary>
    public class MainForm : Form
    {
        private readonly Settings _s = Settings.Load();
        private DestProfile _dest;

        // settings controls
        private readonly CheckBox _enabled = new CheckBox { Text = "Correction enabled", AutoSize = true };
        private readonly ComboBox _source = Combo(), _destination = Combo();
        private readonly ComboBox _mode = Combo(true), _align = Combo(true);
        private readonly CheckBox _autoWidth = new CheckBox { Text = "Detect printable width from driver", AutoSize = true };
        private readonly NumericUpDown _manualWidth = Num(30, 120, 2), _manualDpi = Num(96, 600, 0);
        private readonly Label _detected = new Label { AutoSize = true, ForeColor = Color.DarkGreen, MaximumSize = new Size(340, 0) };
        private readonly NumericUpDown _mL = Num(0, 20, 1), _mR = Num(0, 20, 1), _mT = Num(0, 30, 1), _mB = Num(0, 30, 1);
        private readonly NumericUpDown _maxGap = Num(2, 60, 1), _maxLeft = Num(0, 30, 1), _tol = Num(0, 10, 1);
        private readonly CheckBox _rasterCut = new CheckBox { Text = "Cut paper (raster mode)", AutoSize = true };
        private readonly CheckBox _rasterDrawer = new CheckBox { Text = "Open drawer (raster mode)", AutoSize = true };
        private readonly Label _service = new Label { AutoSize = true, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };

        // preview controls
        private readonly ComboBox _jobs = Combo(true);
        private readonly PictureBox _before = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom };
        private readonly PictureBox _after = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom };
        private readonly TextBox _report = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9) };
        private readonly Timer _debounce = new Timer { Interval = 350 };

        private byte[] _jobData;
        private string _jobDatatype = "", _jobName = "";
        private bool _loading;

        public MainForm()
        {
            Text = "Receipt Guardian";
            Size = new Size(1280, 860);
            MinimumSize = new Size(1000, 600);
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;
            Icon = AppIcon.Main;

            var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterDistance = 380 };
            Controls.Add(split);
            split.Panel1.Controls.Add(BuildSettingsPanel());
            split.Panel2.Controls.Add(BuildPreviewPanel());
            Load += (o, e) => { split.SplitterDistance = 390; };
            Shown += (o, e) => FitPreviews();

            _mode.Items.AddRange(new object[] { "Windows driver (recommended)", "Direct ESC/POS raster" });
            _align.Items.AddRange(new object[] { "Centre", "Left" });
            LoadPrinters();
            LoadSettingsToControls();
            HookChanges();
            RefreshService();
            RefreshJobs();
            if (_jobs.Items.Count > 0) _jobs.SelectedIndex = 0; else LoadSample(SampleReceipts.Kind.Misformatted);

            var svcTimer = new Timer { Interval = 3000 };
            svcTimer.Tick += (o, e) => RefreshService();
            svcTimer.Start();
            _debounce.Tick += (o, e) => { _debounce.Stop(); UpdatePreview(); };
        }

        // ================================================================== layout

        private Control BuildSettingsPanel()
        {
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(6) };

            var printers = Group(flow, "Printers");
            AddRow(printers, "CounterPoint prints to (source):", _source);
            var create = new Button { Text = "Create / repair interception printer…", AutoSize = true };
            create.Click += (o, e) => CreateQueue();
            printers.Controls.Add(create);
            AddRow(printers, "Real receipt printer (destination):", _destination);
            AddRow(printers, "Output:", _mode);
            printers.Controls.Add(_autoWidth);
            AddPair(printers, "Manual width (mm):", _manualWidth, "dpi:", _manualDpi);
            printers.Controls.Add(_detected);

            var fmt = Group(flow, "Formatting");
            fmt.Controls.Add(_enabled);
            AddPair(fmt, "Margin left (mm):", _mL, "right:", _mR);
            AddPair(fmt, "Margin top (mm):", _mT, "bottom:", _mB);
            AddPair(fmt, "Max blank gap (mm):", _maxGap, "max left margin:", _maxLeft);
            AddPair(fmt, "Tolerance (mm):", _tol, "", null);
            AddRow(fmt, "Horizontal alignment:", _align);
            fmt.Controls.Add(_rasterCut);
            fmt.Controls.Add(_rasterDrawer);
            var save = new Button { Text = "Save settings", AutoSize = true, Font = new Font(Font, FontStyle.Bold) };
            save.Click += (o, e) => SaveSettings();
            fmt.Controls.Add(save);

            var svc = Group(flow, "Background service");
            svc.Controls.Add(_service);
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Width = 350 };
            foreach (var (text, args) in new[] { ("Install && start", "--install"), ("Start", "--start-service"), ("Stop", "--stop-service"), ("Uninstall", "--uninstall") })
            {
                var b = new Button { Text = text, AutoSize = true };
                b.Click += (o, e) => { SaveSettings(); Elevated(args); RefreshService(); };
                row.Controls.Add(b);
            }
            svc.Controls.Add(row);
            var logs = new LinkLabel { Text = "Open log folder", AutoSize = true };
            logs.Click += (o, e) => System.Diagnostics.Process.Start(Settings.LogDir);
            svc.Controls.Add(logs);
            return flow;
        }

        private Control BuildPreviewPanel()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 75));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 25));

            var bar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            bar.Controls.Add(new Label { Text = "Intercepted job:", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
            _jobs.Width = 380;
            _jobs.SelectedIndexChanged += (o, e) => LoadHistoryJob();
            bar.Controls.Add(_jobs);
            AddButton(bar, "Refresh", () => RefreshJobs());
            AddButton(bar, "Open file…", OpenFile);
            AddButton(bar, "Sample: misformatted", () => LoadSample(SampleReceipts.Kind.Misformatted));
            AddButton(bar, "Sample: correct", () => LoadSample(SampleReceipts.Kind.WellFormatted));
            AddButton(bar, "Sample: upstream loss", () => LoadSample(SampleReceipts.Kind.UpstreamTruncated));
            AddButton(bar, "Print corrected to destination", PrintCurrent);
            root.Controls.Add(bar, 0, 0);

            var pics = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
            pics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            pics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            pics.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            pics.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            pics.Controls.Add(new Label { Text = "As the printer would print it now (red = cut off)", AutoSize = true, Font = new Font(Font, FontStyle.Bold) }, 0, 0);
            pics.Controls.Add(new Label { Text = "After Receipt Guardian", AutoSize = true, Font = new Font(Font, FontStyle.Bold) }, 1, 0);
            pics.Controls.Add(Scroller(_before), 0, 1);
            pics.Controls.Add(Scroller(_after), 1, 1);
            root.Controls.Add(pics, 0, 1);
            root.Controls.Add(_report, 0, 2);
            return root;
        }

        private static Panel Scroller(PictureBox pb)
        {
            var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.FromArgb(90, 90, 90), Padding = new Padding(12) };
            pb.Location = new Point(12, 12);
            pb.BorderStyle = BorderStyle.FixedSingle;
            p.Controls.Add(pb);
            return p;
        }

        /// <summary>Adds a titled group to <paramref name="parent"/> and returns its (top-down) content panel.</summary>
        private static FlowLayoutPanel Group(Control parent, string title)
        {
            var box = new GroupBox { Text = title, Width = 360, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6) };
            var inner = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
            box.Controls.Add(inner);
            parent.Controls.Add(box);
            return inner;
        }

        private static void AddRow(Control g, string label, Control c)
        {
            c.Width = 330;
            g.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 6, 3, 0) });
            g.Controls.Add(c);
        }

        private static void AddPair(Control g, string l1, Control c1, string l2, Control c2)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            row.Controls.Add(new Label { Text = l1, Width = 130, Margin = new Padding(3, 6, 3, 0) });
            c1.Width = 60; row.Controls.Add(c1);
            if (c2 != null)
            {
                row.Controls.Add(new Label { Text = l2, AutoSize = true, Margin = new Padding(8, 6, 3, 0) });
                c2.Width = 60; row.Controls.Add(c2);
            }
            g.Controls.Add(row);
        }

        private static void AddButton(Control parent, string text, Action a)
        {
            var b = new Button { Text = text, AutoSize = true };
            b.Click += (o, e) => a();
            parent.Controls.Add(b);
        }

        private static ComboBox Combo(bool list = false) =>
            new ComboBox { DropDownStyle = list ? ComboBoxStyle.DropDownList : ComboBoxStyle.DropDown, Width = 330 };

        private static NumericUpDown Num(decimal min, decimal max, int decimals) =>
            new NumericUpDown { Minimum = min, Maximum = max, DecimalPlaces = decimals, Increment = decimals > 0 ? 0.5m : 1m, Width = 60 };

        // ================================================================== settings

        private void LoadPrinters()
        {
            var list = PrinterQueue.InstalledPrinters().ToArray();
            _source.Items.Clear(); _source.Items.AddRange(list);
            _destination.Items.Clear(); _destination.Items.AddRange(list);
        }

        private void LoadSettingsToControls()
        {
            _loading = true;
            _enabled.Checked = _s.Enabled;
            _source.Text = _s.SourcePrinter;
            _destination.Text = _s.DestinationPrinter;
            _mode.SelectedIndex = _s.OutputMode == OutputMode.EscPosRaster ? 1 : 0;
            _align.SelectedIndex = _s.Alignment == HorizontalAlignment.Left ? 1 : 0;
            _autoWidth.Checked = _s.AutoDetectWidth;
            _manualWidth.Value = (decimal)Math.Max(30, Math.Min(120, _s.ManualPrintableWidthMm));
            _manualDpi.Value = Math.Max(96, Math.Min(600, _s.ManualDpi));
            _mL.Value = (decimal)_s.MarginLeftMm; _mR.Value = (decimal)_s.MarginRightMm;
            _mT.Value = (decimal)_s.MarginTopMm; _mB.Value = (decimal)_s.MarginBottomMm;
            _maxGap.Value = (decimal)_s.MaxGapMm; _maxLeft.Value = (decimal)_s.MaxLeftMarginMm; _tol.Value = (decimal)_s.ToleranceMm;
            _rasterCut.Checked = _s.RasterCutPaper; _rasterDrawer.Checked = _s.RasterOpenDrawer;
            _loading = false;
        }

        private Settings Working()
        {
            var w = _s.Clone();
            w.Enabled = _enabled.Checked;
            w.SourcePrinter = _source.Text.Trim();
            w.DestinationPrinter = _destination.Text.Trim();
            w.OutputMode = _mode.SelectedIndex == 1 ? OutputMode.EscPosRaster : OutputMode.WindowsDriver;
            w.Alignment = _align.SelectedIndex == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            w.AutoDetectWidth = _autoWidth.Checked;
            w.ManualPrintableWidthMm = (double)_manualWidth.Value;
            w.ManualDpi = (int)_manualDpi.Value;
            w.MarginLeftMm = (double)_mL.Value; w.MarginRightMm = (double)_mR.Value;
            w.MarginTopMm = (double)_mT.Value; w.MarginBottomMm = (double)_mB.Value;
            w.MaxGapMm = (double)_maxGap.Value; w.MaxLeftMarginMm = (double)_maxLeft.Value; w.ToleranceMm = (double)_tol.Value;
            w.RasterCutPaper = _rasterCut.Checked; w.RasterOpenDrawer = _rasterDrawer.Checked;
            return w;
        }

        private void HookChanges()
        {
            EventHandler changed = (o, e) => { if (!_loading) { _dest = null; _debounce.Stop(); _debounce.Start(); } };
            foreach (var c in new Control[] { _source, _destination, _mode, _align })
            {
                c.TextChanged += changed;
                if (c is ComboBox cb) cb.SelectedIndexChanged += changed;
            }
            foreach (var n in new[] { _manualWidth, _manualDpi, _mL, _mR, _mT, _mB, _maxGap, _maxLeft, _tol }) n.ValueChanged += changed;
            foreach (var cb in new[] { _enabled, _autoWidth, _rasterCut, _rasterDrawer }) cb.CheckedChanged += changed;
        }

        private void SaveSettings()
        {
            var w = Working();
            if (!string.IsNullOrEmpty(w.SourcePrinter) && string.Equals(w.SourcePrinter, w.DestinationPrinter, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "Source and destination must be different printers.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                w.Save();
                foreach (var p in typeof(Settings).GetProperties()) p.SetValue(_s, p.GetValue(w));
            }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show(this, "Settings could not be saved (no write access to " + Settings.DataDir + "). Install the service once as administrator.", Text);
            }
        }

        private void CreateQueue()
        {
            var w = Working();
            if (string.IsNullOrWhiteSpace(w.DestinationPrinter) || !PrinterQueue.Exists(w.DestinationPrinter))
            {
                MessageBox.Show(this, "Choose the real receipt printer (destination) first.", Text);
                return;
            }
            var name = string.IsNullOrWhiteSpace(w.SourcePrinter) || PrinterQueue.Exists(w.SourcePrinter) && w.SourcePrinter != "Receipt Guardian" ? "Receipt Guardian" : w.SourcePrinter;
            if (MessageBox.Show(this, $"Create the printer '{name}' using the driver and port of '{w.DestinationPrinter}'?\n\n" +
                                      $"Then select '{name}' as the receipt printer in CounterPoint (Setup > Point of Sale > Devices / workstation).",
                    Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            SaveSettings();
            int rc = Elevated($"--create-queue \"{w.DestinationPrinter}\" \"{name}\"");
            var msgFile = Path.Combine(Settings.DataDir, "last-setup.txt");
            LoadPrinters();
            var fresh = Settings.Load();
            foreach (var p in typeof(Settings).GetProperties()) p.SetValue(_s, p.GetValue(fresh));
            LoadSettingsToControls();
            MessageBox.Show(this, rc == 0 && File.Exists(msgFile) ? File.ReadAllText(msgFile) : "Printer setup failed - see the log.", Text);
        }

        private int Elevated(string args)
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                int rc = Installer.IsAdmin()
                    ? RunInline(args)
                    : Installer.RunElevated(args);
                if (rc != 0) MessageBox.Show(this, rc == -1 ? "Administrator rights are required." : "The operation failed - see the log folder.", Text);
                return rc;
            }
            finally { Cursor = Cursors.Default; }
        }

        private static int RunInline(string args)
        {
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, args) { UseShellExecute = false, CreateNoWindow = true });
            p.WaitForExit();
            return p.ExitCode;
        }

        private void RefreshService()
        {
            var st = Installer.ServiceStatus();
            _service.Text = st == null ? "Service: not installed" : "Service: " + st;
            _service.ForeColor = st == ServiceControllerStatus.Running ? Color.DarkGreen : Color.DarkRed;
        }

        // ================================================================== preview

        private void RefreshJobs()
        {
            _jobs.Items.Clear();
            foreach (var e in JobHistory.List()) _jobs.Items.Add(e);
        }

        private void LoadHistoryJob()
        {
            if (!(_jobs.SelectedItem is JobHistory.Entry e)) return;
            _jobData = File.ReadAllBytes(e.DataPath);
            _jobDatatype = e.Datatype;
            _jobName = e.Document;
            UpdatePreview();
        }

        private void LoadSample(SampleReceipts.Kind kind)
        {
            _jobData = SampleReceipts.Build(kind);
            _jobDatatype = "NT EMF 1.008";
            _jobName = "Sample " + kind;
            UpdatePreview();
        }

        private void OpenFile()
        {
            using (var dlg = new OpenFileDialog { Filter = "Print jobs (*.spl;*.emf;*.bin;*.prn)|*.spl;*.emf;*.bin;*.prn|All files|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _jobData = File.ReadAllBytes(dlg.FileName);
                _jobDatatype = "";
                _jobName = Path.GetFileName(dlg.FileName);
                UpdatePreview();
            }
        }

        private JobResult Analyze(Settings w)
        {
            if (_dest == null)
            {
                _dest = JobProcessor.ResolveDest(w, out var note);
                _detected.Text = (_dest.FromDriver ? "Detected: " : "Using: ") + _dest + (note != null ? "\n" + note : "");
            }
            return JobProcessor.Analyze(_jobData, _jobDatatype, _jobName, w, _dest);
        }

        private void UpdatePreview()
        {
            if (_jobData == null) return;
            Cursor = Cursors.WaitCursor;
            try
            {
                var w = Working();
                var r = Analyze(w);
                Swap(_before, JobProcessor.PreviewOriginal(r, w));
                Swap(_after, JobProcessor.PreviewCorrected(r, w));
                FitPreviews();
                _report.Text = $"Job: {_jobName}\r\n" + r.Report().Replace("\n", "\r\n").Replace("\r\r", "\r");
            }
            catch (Exception ex)
            {
                _report.Text = "Preview failed: " + ex;
            }
            finally { Cursor = Cursors.Default; }
        }

        /// <summary>Both previews at the same scale (printer dots per screen pixel), fitted to the panel width.</summary>
        private void FitPreviews()
        {
            if (_before.Image == null || _after.Image == null) return;
            int avail = Math.Max(100, Math.Min(_before.Parent.ClientSize.Width, _after.Parent.ClientSize.Width) - 40);
            int widest = Math.Max(_before.Image.Width, _after.Image.Width);
            double scale = Math.Min(1.5, (double)avail / widest);
            foreach (var pb in new[] { _before, _after })
                pb.Size = new Size((int)(pb.Image.Width * scale), (int)(pb.Image.Height * scale));
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            FitPreviews();
        }

        private static void Swap(PictureBox pb, Image img)
        {
            var old = pb.Image;
            pb.Image = img;
            old?.Dispose();
        }

        private void PrintCurrent()
        {
            if (_jobData == null) return;
            var w = Working();
            if (!PrinterQueue.Exists(w.DestinationPrinter)) { MessageBox.Show(this, "Destination printer not found.", Text); return; }
            if (MessageBox.Show(this, $"Print this receipt (corrected) on '{w.DestinationPrinter}'?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            try
            {
                var r = Analyze(w);
                var how = JobProcessor.Output(r, w, w.DestinationPrinter);
                MessageBox.Show(this, "Done: " + how, Text);
            }
            catch (Exception ex) { MessageBox.Show(this, "Printing failed: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }
}
