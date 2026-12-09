using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using ReceiptGuardian.Emf;
using ReceiptGuardian.EscPos;
using ReceiptGuardian.Render;

namespace ReceiptGuardian.Core
{
    /// <summary>Built-in regression tests for the correction engine (ReceiptGuardian.exe --selftest).</summary>
    public static class SelfTest
    {
        private static int _pass, _fail;
        private static TextWriter _log;

        public static int Run(string dir)
        {
            Directory.CreateDirectory(dir);
            _pass = _fail = 0;
            using (_log = new StreamWriter(Path.Combine(dir, "selftest.txt")))
            {
                var s = new Settings { DestinationPrinter = "", AutoDetectWidth = false, ManualPrintableWidthMm = 72.25, ManualDpi = 180 };
                var dest = DestProfile.Manual(s.ManualPrintableWidthMm, s.ManualDpi);
                Say($"Destination profile: {dest}");

                Test("EMF spool container round-trip", () =>
                {
                    var spl = SampleReceipts.Build(SampleReceipts.Kind.Misformatted);
                    var doc = EmfSpool.Parse(spl);
                    Check(doc.Pages.Count == 1, "one page");
                    Check(doc.DocumentName.Contains("sample"), "document name");
                    Check(JobProcessor.Detect(spl, "NT EMF 1.008") == JobFormat.EmfSpool, "detected as EMF spool");
                });

                Test("Misformatted CounterPoint-style receipt is corrected", () =>
                {
                    var spl = SampleReceipts.Build(SampleReceipts.Kind.Misformatted);
                    var r = JobProcessor.Analyze(spl, "NT EMF 1.008", "sample", s, dest);
                    Say(r.Report());
                    Check(r.Changed, "job changed");
                    var plan = r.Emf.Plan;
                    Check(plan.Scale < 1 && plan.Scale > 0.85, $"scaled to fit ({plan.Scale:0.000})");
                    Check(plan.HeightMm < 160, $"footer gap collapsed (receipt {plan.HeightMm:0} mm long, was 297 mm page)");
                    using (var orig = JobProcessor.PreviewOriginal(r, s))
                    using (var corr = JobProcessor.PreviewCorrected(r, s))
                    {
                        Save(orig, dir, "1-misformatted-original.png");
                        Save(corr, dir, "1-misformatted-corrected.png");
                        Check(CountRed(orig) > 200, "original preview shows content beyond the printable width (cut off)");
                        Ink(corr, out int l, out int t, out int rr, out int b);
                        Check(l >= (int)(s.MarginLeftMm * dest.DotsPerMmX) - 2, $"corrected left edge {l} dots inside margin");
                        Check(rr <= dest.WidthDots - (int)(s.MarginRightMm * dest.DotsPerMmX) + 2, $"corrected right edge {rr} dots inside printable {dest.WidthDots}");
                        Check(rr >= dest.WidthDots - 30, "right-aligned amounts reach the right side (not lost)");
                        Check(t <= (int)((s.MaxLeadingBlankMm + 0.5) * dest.DotsPerMmY), $"no excessive top margin ({t / dest.DotsPerMmY:0.0} mm)");
                    }
                    var p = r.Emf.Pages[0];
                    Check(p.Verbatim.Count == 1 && p.Verbatim[0].Kind == FontKind.DeviceControl, "printer control-font run (cut) detected");
                    var ctrlTop = p.Verbatim[0].BoundsT / p.Emf.PxPerMmY;
                    Check(plan.Segments.Any(sg => sg.SrcTop <= ctrlTop && sg.SrcBottom > ctrlTop), "control-font run kept in the output (cut preserved)");
                });

                Test("Correctly formatted receipt passes unchanged", () =>
                {
                    var spl = SampleReceipts.Build(SampleReceipts.Kind.WellFormatted);
                    var r = JobProcessor.Analyze(spl, "NT EMF 1.008", "sample", s, dest);
                    Say(r.Report());
                    Check(!r.Changed && r.Emf.Plan.Identity, "identity plan");
                    Check(r.Upstream.Count == 0, "no upstream warnings on a clean receipt");
                    using (var corr = JobProcessor.PreviewCorrected(r, s)) Save(corr, dir, "2-wellformatted-output.png");
                });

                Test("Content missing upstream is reported, not guessed", () =>
                {
                    var spl = SampleReceipts.Build(SampleReceipts.Kind.UpstreamTruncated);
                    var r = JobProcessor.Analyze(spl, "NT EMF 1.008", "sample", s, dest);
                    Say(r.Report());
                    Check(r.Upstream.Any(u => u.Contains("#####")), "'#####' amount reported as upstream");
                    Check(r.Upstream.Any(u => u.Contains("clipped by its report field")), "clipped field reported as upstream");
                    Check(r.Upstream.Any(u => u.Contains("cut off vertically") && u.Contains("*102395429055*")), "vertically cut-off field reported as upstream");
                    Check(r.Upstream.Count(u => u.Contains("cut off vertically")) == 1, "no false vertical-clip reports for fields that fit");
                    using (var corr = JobProcessor.PreviewCorrected(r, s)) Save(corr, dir, "3-upstream-output.png");
                });

                Test("Raster output mode produces a 512-dot ESC/POS image", () =>
                {
                    var rs = s.Clone(); rs.OutputMode = OutputMode.EscPosRaster;
                    var spl = SampleReceipts.Build(SampleReceipts.Kind.Misformatted);
                    var r = JobProcessor.Analyze(spl, "NT EMF 1.008", "sample", rs, dest);
                    var lum = EmfCorrector.RenderLuminance(r.Emf, dest, rs, out int w, out int h);
                    var bytes = EscPosCorrector.BuildRasterJob(MonoImage.FromLuminance(lum, w, h, rs.InkThreshold), rs);
                    Check(EscPosParser.Tokenize(bytes, out var toks, out _), "output parses");
                    var img = toks.Where(t => t.Kind == TokKind.RasterGSv0).Select(t => MonoImage.FromGsV0(bytes, t.Offset)).ToList();
                    Check(img.Count > 0 && img.All(i => i.W <= dest.WidthDots), $"raster width {img.Max(i => i.W)} <= {dest.WidthDots}");
                    Check(toks.Last().Kind == TokKind.Cut, "ends with cut");
                    Check(h < 160 * dest.DotsPerMmY, $"raster length {h / dest.DotsPerMmY:0} mm (no excess feed)");
                    using (var bmp = EscPosPreview.Render(bytes, dest, rs.EscPosVerticalUnitsPerInch)) Save(bmp, dir, "4-raster-output.png");
                });

                Test("ESC/POS drawer kick (CounterPoint generic drawer) passes byte-for-byte", () =>
                {
                    var kick = new byte[] { 0x1B, 0x70, 0x00, 0x2C, 0x2C };
                    var r = JobProcessor.Analyze(kick, "RAW", "drawer", s, dest);
                    Check(r.Format == JobFormat.EscPos && r.EscPos.ControlOnly && !r.Changed, "control-only, unchanged");
                    Check(r.EscPos.Output.SequenceEqual(kick), "identical bytes");
                });

                Test("ESC/POS text receipt: margin, long lines and feed corrected", () =>
                {
                    var b = new List<byte> { 0x1B, 0x40, 0x1D, 0x4C, 120, 0, 0x1B, 0x61, 0x01 };
                    b.AddRange(Ascii("DARTMOUTH BOOK EXCHANGE\n"));
                    b.AddRange(new byte[] { 0x1B, 0x61, 0x00 });
                    b.AddRange(Ascii("PAPERBACK - THE OLD MAN AND THE SEA      12.99\n"));
                    b.AddRange(Ascii("HARDCOVER ATLAS                          45.00\n"));
                    b.AddRange(Enumerable.Repeat((byte)0x0A, 14));
                    b.AddRange(Ascii("TOTAL                                   133.37\n"));
                    b.AddRange(Enumerable.Repeat((byte)0x0A, 12));
                    b.AddRange(new byte[] { 0x1B, 0x70, 0x00, 0x19, 0xFA, 0x1D, 0x56, 0x42, 0x00 });
                    var data = b.ToArray();
                    var r = JobProcessor.Analyze(data, "RAW", "text", s, dest);
                    Say(r.Report());
                    Check(r.Changed, "changed");
                    var o = r.EscPos.Output;
                    Check(Contains(o, new byte[] { 0x1D, 0x4C, 7, 0 }), "GS L reduced to 1 mm");
                    Check(Contains(o, new byte[] { 0x1B, 0x4D, 0x01 }), "over-long lines switched to font B");
                    Check(Contains(o, new byte[] { 0x1B, 0x70, 0x00, 0x19, 0xFA }) && Contains(o, new byte[] { 0x1D, 0x56, 0x42, 0x00 }), "drawer and cut preserved");
                    Check(o.Count(x => x == 0x0A) < data.Count(x => x == 0x0A), "blank lines reduced");
                    using (var a = JobProcessor.PreviewOriginal(r, s)) Save(a, dir, "5-escpos-text-original.png");
                    using (var c = JobProcessor.PreviewCorrected(r, s)) Save(c, dir, "5-escpos-text-corrected.png");
                });

                Test("Well-formed ESC/POS receipt is forwarded byte-for-byte", () =>
                {
                    var b = new List<byte> { 0x1B, 0x40 };
                    b.AddRange(Ascii("ITEM ONE                          9.99\nTOTAL                             9.99\n\n\n"));
                    b.AddRange(new byte[] { 0x1D, 0x56, 0x42, 0x00 });
                    var data = b.ToArray();
                    var r = JobProcessor.Analyze(data, "RAW", "ok", s, dest);
                    Check(!r.Changed && r.EscPos.Output.SequenceEqual(data), "identical bytes");
                });

                Test("ESC/POS raster wider than the paper is re-fitted (APD-style bands)", () =>
                {
                    // 640-dot wide picture (wider than 512) sent as 24-row GS v 0 bands, then a huge feed and a cut.
                    var src = new MonoImage(640, 240);
                    for (int y = 10; y < 230; y++)
                        for (int x = 70; x < 630; x++)
                            if ((y / 20 % 2 == 0 && x % 7 < 4) || x > 600 || y > 220) src.Px[y * 640 + x] = 1;
                    var b = new List<byte> { 0x1B, 0x40 };
                    for (int y0 = 0; y0 < 240; y0 += 24) b.AddRange(src.Crop(0, y0, 640, 24).ToGsV0());
                    for (int i = 0; i < 6; i++) b.AddRange(new byte[] { 0x1B, 0x4A, 255 });
                    b.AddRange(new byte[] { 0x1D, 0x56, 0x41, 0x00 });
                    var data = b.ToArray();
                    var r = JobProcessor.Analyze(data, "RAW", "raster", s, dest);
                    Say(r.Report());
                    Check(r.Changed, "changed");
                    Check(EscPosParser.Tokenize(r.EscPos.Output, out var toks, out _), "output parses");
                    var imgs = toks.Where(t => t.Kind == TokKind.RasterGSv0).Select(t => MonoImage.FromGsV0(r.EscPos.Output, t.Offset)).ToList();
                    Check(imgs.All(i => i.W <= dest.WidthDots), "all graphics within printable width");
                    int ink = imgs.Sum(i => i.Px.Count(p => p != 0));
                    Check(ink > src.Px.Count(p => p != 0) * 0.5, "graphics content retained (scaled, not cropped)");
                    Check(toks.Last().Kind == TokKind.Cut, "cut preserved");
                    using (var a = JobProcessor.PreviewOriginal(r, s)) Save(a, dir, "6-escpos-raster-original.png");
                    using (var c = JobProcessor.PreviewCorrected(r, s)) Save(c, dir, "6-escpos-raster-corrected.png");
                });

                Test("Unknown / XPS data is forwarded unchanged", () =>
                {
                    var xps = new byte[] { (byte)'P', (byte)'K', 3, 4, 1, 2, 3 };
                    var r = JobProcessor.Analyze(xps, "XPS_PASS", "xps", s, dest);
                    Check(r.Format == JobFormat.Xps && !r.Changed, "XPS detected, unchanged");
                });

                Say($"\nRESULT: {_pass} passed, {_fail} failed");
            }
            System.Console.WriteLine(File.ReadAllText(Path.Combine(dir, "selftest.txt")));
            return _fail == 0 ? 0 : 2;
        }

        /// <summary>
        /// Prints the misformatted sample into <paramref name="printer"/> as a held (paused) job, reads the spool data back
        /// exactly as the service does, analyses it and deletes the job. Nothing reaches paper.
        /// </summary>
        public static int SpoolTest(string printer, string dir)
        {
            Directory.CreateDirectory(dir);
            var log = new System.Text.StringBuilder();
            void W(string m) { log.AppendLine(m); System.Console.WriteLine(m); }
            try
            {
                var info = Printing.PrinterQueue.GetInfo(printer);
                W($"Queue '{printer}': driver '{info.Driver}', port '{info.Port}', datatype '{info.Datatype}', processor '{info.PrintProcessor}', " +
                  $"{(info.RawOnly ? "RAW-only" : "advanced printing features on (EMF possible)")}, {(info.Paused ? "paused" : "not paused")}.");

                var emf = EmfSpool.Parse(SampleReceipts.Build(SampleReceipts.Kind.Misformatted)).Pages[0];
                var hdc = Native.Gdi.CreateDC(null, printer, null, IntPtr.Zero);
                if (hdc == IntPtr.Zero) throw new InvalidOperationException("CreateDC failed");
                uint jobId;
                try
                {
                    int dpiX = Native.Gdi.GetDeviceCaps(hdc, Native.Gdi.LOGPIXELSX), dpiY = Native.Gdi.GetDeviceCaps(hdc, Native.Gdi.LOGPIXELSY);
                    W($"Driver page: {Native.Gdi.GetDeviceCaps(hdc, Native.Gdi.HORZRES)} x {Native.Gdi.GetDeviceCaps(hdc, Native.Gdi.VERTRES)} dots at {dpiX} x {dpiY} dpi.");
                    var di = new Native.DOCINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.DOCINFO)), lpszDocName = Housekeeping.TestJobName };
                    if ((info.Port ?? "").IndexOf("PROMPT", StringComparison.OrdinalIgnoreCase) >= 0 || (info.Port ?? "").StartsWith("FILE:", StringComparison.OrdinalIgnoreCase))
                        di.lpszOutput = Path.Combine(dir, "spooltest-port-output.bin"); // file ports would otherwise ask for a name
                    int id = Native.Gdi.StartDoc(hdc, ref di);
                    if (id <= 0) throw new InvalidOperationException("StartDoc failed");
                    jobId = (uint)id;
                    try { Printing.PrinterQueue.SetJobCommand(printer, jobId, Native.Winspool.JOB_CONTROL_PAUSE); }
                    catch (Exception ex) { Native.Gdi.AbortDoc(hdc); throw new InvalidOperationException("Could not hold the test job (" + ex.Message + "); aborted, nothing printed."); }
                    Native.Gdi.StartPage(hdc);
                    var hemf = Native.Gdi.SetEnhMetaFileBits((uint)emf.Length, emf);
                    var r = new Native.RECT(0, 0, (int)Math.Round(72.25 / 25.4 * dpiX), (int)Math.Round(297 / 25.4 * dpiY));
                    Native.Gdi.PlayEnhMetaFile(hdc, hemf, ref r);
                    Native.Gdi.DeleteEnhMetaFile(hemf);
                    Native.Gdi.EndPage(hdc);
                    Native.Gdi.EndDoc(hdc);
                }
                finally { Native.Gdi.DeleteDC(hdc); }

                Printing.SpoolJob job = null;
                for (int i = 0; i < 100; i++)
                {
                    job = Printing.PrinterQueue.Jobs(printer).FirstOrDefault(j => j.Id == jobId);
                    if (job != null && job.Complete) break;
                    System.Threading.Thread.Sleep(100);
                }
                if (job == null) throw new InvalidOperationException("Test job disappeared from the queue.");
                byte[] data;
                try { data = Printing.PrinterQueue.ReadJob(printer, jobId); }
                finally { Printing.PrinterQueue.DeleteJob(printer, jobId); }
                File.WriteAllBytes(Path.Combine(dir, "spooltest.spl"), data);
                W($"Job {jobId}: datatype '{job.Datatype}', {data.Length:N0} bytes read back with ReadPrinter, job deleted.");

                var s = Settings.Load();
                var dest = JobProcessor.ResolveDest(s, out var note);
                if (note != null) W(note);
                var res = JobProcessor.Analyze(data, job.Datatype, job.Document, s, dest);
                W(res.Report());
                using (var a = JobProcessor.PreviewOriginal(res, s)) Save(a, dir, "spooltest-original.png");
                using (var c = JobProcessor.PreviewCorrected(res, s)) Save(c, dir, "spooltest-corrected.png");

                // Output path: send the corrected sample back into the same queue (held, read back, deleted) in both modes.
                var outDest = Printing.PrinterQueue.DetectProfile(printer);
                W($"Auto-detected printable area of '{printer}': {outDest}.");
                var held = new List<uint>();
                Printing.GdiOutput.HoldJob = id => { Printing.PrinterQueue.SetJobCommand(printer, id, Native.Winspool.JOB_CONTROL_PAUSE); held.Add(id); };
                try
                {
                    foreach (var mode in new[] { OutputMode.WindowsDriver, OutputMode.EscPosRaster })
                    {
                        var so = s.Clone();
                        so.OutputMode = mode;
                        var sample = JobProcessor.Analyze(SampleReceipts.Build(SampleReceipts.Kind.Misformatted), "NT EMF 1.008", Housekeeping.TestJobName, so, outDest);
                        var how = JobProcessor.Output(sample, so, printer);
                        W($"Output test ({mode}): {how}.");
                    }
                }
                finally
                {
                    Printing.GdiOutput.HoldJob = null;
                    foreach (var id in held)
                    {
                        for (int i = 0; i < 100; i++)
                        {
                            var j = Printing.PrinterQueue.Jobs(printer).FirstOrDefault(x => x.Id == id);
                            if (j == null || j.Complete) break;
                            System.Threading.Thread.Sleep(100);
                        }
                        try
                        {
                            var bytes = Printing.PrinterQueue.ReadJob(printer, id);
                            W($"  held output job {id}: {bytes.Length:N0} bytes spooled ({JobProcessor.Detect(bytes, "")}), deleted.");
                        }
                        finally { Printing.PrinterQueue.DeleteJob(printer, id); }
                    }
                }
                File.WriteAllText(Path.Combine(dir, "spooltest.txt"), log.ToString());
                return res.Format == JobFormat.EmfSpool ? 0 : 3;
            }
            catch (Exception ex)
            {
                W("Spool test failed: " + ex.Message);
                File.WriteAllText(Path.Combine(dir, "spooltest.txt"), log.ToString());
                return 1;
            }
        }

        public static int ProcessFile(string file, string dir)
        {
            Directory.CreateDirectory(dir);
            var s = Settings.Load();
            var dest = JobProcessor.ResolveDest(s, out var note);
            var data = File.ReadAllBytes(file);
            var r = JobProcessor.Analyze(data, "", Path.GetFileName(file), s, dest);
            var name = Path.GetFileNameWithoutExtension(file);
            using (var a = JobProcessor.PreviewOriginal(r, s)) Save(a, dir, name + "-original.png");
            using (var c = JobProcessor.PreviewCorrected(r, s)) Save(c, dir, name + "-corrected.png");
            var report = (note != null ? note + Environment.NewLine : "") + r.Report();
            File.WriteAllText(Path.Combine(dir, name + "-report.txt"), report);
            System.Console.WriteLine(report);
            return 0;
        }

        // ---------------------------------------------------------------- helpers

        private static void Test(string name, Action body)
        {
            Say($"\n== {name}");
            try { body(); }
            catch (Exception ex) { _fail++; Say("  FAIL exception: " + ex); }
        }

        private static void Check(bool ok, string what)
        {
            if (ok) _pass++; else _fail++;
            Say($"  {(ok ? "ok  " : "FAIL")} {what}");
        }

        private static void Say(string s) { _log.WriteLine(s); _log.Flush(); }

        private static byte[] Ascii(string s) => System.Text.Encoding.ASCII.GetBytes(s);

        private static bool Contains(byte[] hay, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= hay.Length; i++)
            {
                int k = 0;
                while (k < needle.Length && hay[i + k] == needle[k]) k++;
                if (k == needle.Length) return true;
            }
            return false;
        }

        private static void Save(Bitmap b, string dir, string name) => b.Save(Path.Combine(dir, name), ImageFormat.Png);

        private static int CountRed(Bitmap b)
        {
            int n = 0;
            for (int y = 0; y < b.Height; y += 2)
                for (int x = 0; x < b.Width; x++)
                {
                    var c = b.GetPixel(x, y);
                    if (c.R > 200 && c.G < 60 && c.B < 60) n++;
                }
            return n;
        }

        private static void Ink(Bitmap b, out int l, out int t, out int r, out int bot)
        {
            l = int.MaxValue; t = int.MaxValue; r = -1; bot = -1;
            for (int y = 0; y < b.Height; y++)
                for (int x = 0; x < b.Width; x++)
                {
                    var c = b.GetPixel(x, y);
                    if (c.R + c.G + c.B < 3 * 170)
                    {
                        if (x < l) l = x;
                        if (x > r) r = x;
                        if (y < t) t = y;
                        bot = y;
                    }
                }
        }
    }
}
