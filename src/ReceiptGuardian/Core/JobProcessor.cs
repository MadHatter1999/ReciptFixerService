using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using ReceiptGuardian.Emf;
using ReceiptGuardian.EscPos;
using ReceiptGuardian.Printing;
using ReceiptGuardian.Render;

namespace ReceiptGuardian.Core
{
    public enum JobFormat { Empty, EmfSpool, Emf, EscPos, Xps, Pdf, PostScript, Pcl, Unknown }

    public class JobResult
    {
        public JobFormat Format;
        public string Datatype = "";
        public string Document = "";
        public byte[] Original;
        public EmfJobAnalysis Emf;
        public EscPosResult EscPos;
        public bool Changed;
        public readonly List<string> Changes = new List<string>();
        public readonly List<string> Findings = new List<string>();
        public readonly List<string> Upstream = new List<string>();
        public DestProfile Dest;

        public string FormatName
        {
            get
            {
                switch (Format)
                {
                    case JobFormat.EmfSpool: return "EMF (Windows GDI spool, " + Datatype + ")";
                    case JobFormat.Emf: return "EMF";
                    case JobFormat.EscPos: return "RAW ESC/POS";
                    case JobFormat.Xps: return "XPS";
                    case JobFormat.Pdf: return "PDF";
                    case JobFormat.PostScript: return "PostScript";
                    case JobFormat.Pcl: return "PCL/PJL";
                    case JobFormat.Empty: return "empty";
                    default: return "unknown (" + Datatype + ")";
                }
            }
        }

        public string Report()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Format: {FormatName}");
            if (Dest != null) sb.AppendLine($"Printer: {Dest}");
            sb.AppendLine(Changed ? "Result: CORRECTED" : "Result: unchanged");
            foreach (var c in Changes) sb.AppendLine("  - " + c);
            if (Upstream.Count > 0)
            {
                sb.AppendLine("Content already missing before interception (fix upstream, not guessed):");
                foreach (var u in Upstream) sb.AppendLine("  ! " + u);
            }
            foreach (var f in Findings) sb.AppendLine("  i " + f);
            return sb.ToString();
        }
    }

    /// <summary>Format detection, correction and output for one print job.</summary>
    public static class JobProcessor
    {
        public static JobFormat Detect(byte[] d, string datatype)
        {
            if (d == null || d.Length == 0) return JobFormat.Empty;
            if (EmfSpool.IsEmfSpool(d)) return JobFormat.EmfSpool;
            if (EmfSpool.IsPlainEmf(d)) return JobFormat.Emf;
            if (d.Length > 4 && d[0] == 'P' && d[1] == 'K' && d[2] == 3 && d[3] == 4) return JobFormat.Xps;
            string head = Encoding.ASCII.GetString(d, 0, Math.Min(64, d.Length));
            if (head.StartsWith("%PDF")) return JobFormat.Pdf;
            if (head.StartsWith("%!") || head.StartsWith("\x04%!")) return JobFormat.PostScript;
            if (head.StartsWith("\x1B%-12345X")) return JobFormat.Pcl; // PJL wrapper (ESC E alone is also an ESC/POS command)
            if ((datatype ?? "").StartsWith("NT EMF", StringComparison.OrdinalIgnoreCase)) return JobFormat.Unknown;
            return JobFormat.EscPos;
        }

        public static DestProfile ResolveDest(Settings s, out string note)
        {
            note = null;
            if (s.AutoDetectWidth && PrinterQueue.Exists(s.DestinationPrinter))
            {
                try
                {
                    var p = PrinterQueue.DetectProfile(s.DestinationPrinter);
                    if (p.WidthDots > 0 && p.DpiX > 0) return p;
                }
                catch (Exception ex) { note = "Width detection failed (" + ex.Message + "); manual width used."; }
            }
            var m = DestProfile.Manual(s.ManualPrintableWidthMm, s.ManualDpi);
            m.PrinterName = s.DestinationPrinter;
            return m;
        }

        public static JobResult Analyze(byte[] data, string datatype, string document, Settings s, DestProfile dest)
        {
            var r = new JobResult { Original = data, Datatype = datatype ?? "", Document = document ?? "", Dest = dest };
            r.Format = Detect(data, datatype);
            switch (r.Format)
            {
                case JobFormat.EmfSpool:
                case JobFormat.Emf:
                    {
                        var doc = EmfSpool.Parse(data);
                        if (string.IsNullOrEmpty(r.Document)) r.Document = doc.DocumentName;
                        if (doc.Pages.Count == 0)
                        {
                            r.Findings.Add("EMF job has no pages.");
                            break;
                        }
                        r.Emf = EmfCorrector.Analyze(doc, s, dest, s.OutputMode == OutputMode.EscPosRaster);
                        if (!s.Enabled) ForceIdentity(r.Emf);
                        r.Changed = r.Emf.Changed;
                        r.Changes.AddRange(r.Emf.Plan.Changes);
                        r.Findings.AddRange(r.Emf.Findings);
                        r.Upstream.AddRange(r.Emf.Upstream.Distinct());
                        if (s.OutputMode == OutputMode.EscPosRaster)
                            r.Findings.Add("Output mode: direct ESC/POS raster" + (s.RasterCutPaper ? " with cut" : "") + (s.RasterOpenDrawer ? " and drawer kick" : "") + ".");
                        break;
                    }
                case JobFormat.EscPos:
                    if (!s.Enabled) { r.Findings.Add("Correction disabled - forwarded unchanged."); break; }
                    r.EscPos = EscPosCorrector.Correct(data, s, dest);
                    r.Changed = r.EscPos.Changed;
                    r.Changes.AddRange(r.EscPos.Changes.Distinct());
                    r.Findings.AddRange(r.EscPos.Findings.Where(f => !f.StartsWith("UPSTREAM: ")));
                    r.Upstream.AddRange(r.EscPos.Findings.Where(f => f.StartsWith("UPSTREAM: ")).Select(f => f.Substring(10)));
                    break;
                case JobFormat.Empty:
                    r.Findings.Add("Empty job.");
                    break;
                default:
                    r.Findings.Add($"{r.FormatName} jobs are forwarded unchanged (no receipt correction for this format). " +
                                   "If the source queue uses a v4/XPS driver, switch it to the printer's v3 (GDI) driver so EMF spooling is used.");
                    break;
            }
            if (!s.Enabled) r.Findings.Add("Correction is disabled in settings.");
            return r;
        }

        private static void ForceIdentity(EmfJobAnalysis job)
        {
            var plan = new LayoutPlan();
            double y = 0;
            for (int i = 0; i < job.Pages.Count; i++)
            {
                plan.Segments.Add(new Segment { Page = i, SrcTop = 0, SrcBottom = job.Pages[i].FrameH, DestTop = y });
                y += job.Pages[i].FrameH;
            }
            plan.HeightMm = y;
            job.Plan = plan;
        }

        /// <summary>Sends the job to the destination printer.</summary>
        public static string Output(JobResult r, Settings s, string printer)
        {
            string doc = string.IsNullOrEmpty(r.Document) ? "Receipt" : r.Document;
            switch (r.Format)
            {
                case JobFormat.EmfSpool:
                case JobFormat.Emf:
                    if (r.Emf == null) return "nothing to print";
                    int copies = Math.Max(1, r.Emf.Document.Copies);
                    if (s.OutputMode == OutputMode.EscPosRaster)
                    {
                        var lum = EmfCorrector.RenderLuminance(r.Emf, r.Dest, s, out int w, out int h);
                        var img = MonoImage.FromLuminance(lum, w, h, s.InkThreshold);
                        var bytes = EscPosCorrector.BuildRasterJob(img, s);
                        for (int c = 0; c < copies; c++) PrinterQueue.WriteRaw(printer, bytes, doc);
                        return $"sent as ESC/POS raster ({w}x{h} dots){(copies > 1 ? $" x{copies}" : "")}";
                    }
                    int pages = 0;
                    for (int c = 0; c < copies; c++) pages = GdiOutput.Print(r.Emf, s, printer, doc);
                    return $"printed through the Windows driver ({pages} page(s)){(copies > 1 ? $" x{copies}" : "")}";
                case JobFormat.EscPos:
                    PrinterQueue.WriteRaw(printer, r.EscPos?.Output ?? r.Original, doc);
                    return r.Changed ? "sent corrected ESC/POS" : "sent original ESC/POS bytes";
                case JobFormat.Empty:
                    return "empty job dropped";
                default:
                    PrinterQueue.WriteRaw(printer, r.Original, doc, string.IsNullOrEmpty(r.Datatype) ? "RAW" : r.Datatype);
                    return "forwarded unchanged";
            }
        }

        /// <summary>Last-resort forwarding of the untouched job, used when correction fails.</summary>
        public static string Fallback(byte[] data, string datatype, string document, Settings s, string printer)
        {
            var fmt = Detect(data, datatype);
            if (fmt == JobFormat.EmfSpool || fmt == JobFormat.Emf)
            {
                var safe = s.Clone();
                safe.Enabled = false;
                safe.OutputMode = OutputMode.WindowsDriver;
                var dest = ResolveDest(safe, out _);
                var r = Analyze(data, datatype, document, safe, dest);
                return Output(r, safe, printer) + " (uncorrected fallback)";
            }
            PrinterQueue.WriteRaw(printer, data, string.IsNullOrEmpty(document) ? "Receipt" : document,
                fmt == JobFormat.EscPos ? "RAW" : (string.IsNullOrEmpty(datatype) ? "RAW" : datatype));
            return "forwarded unchanged (fallback)";
        }

        // ------------------------------------------------------------------ previews

        public static Bitmap PreviewOriginal(JobResult r, Settings s)
        {
            switch (r.Format)
            {
                case JobFormat.EmfSpool:
                case JobFormat.Emf:
                    return r.Emf == null ? EscPosPreview.Message(r.Dest.WidthDots, "No pages") : EmfCorrector.PreviewOriginal(r.Emf, r.Dest);
                case JobFormat.EscPos:
                    return EscPosPreview.Render(r.Original, r.Dest, s.EscPosVerticalUnitsPerInch);
                default:
                    return EscPosPreview.Message(r.Dest.WidthDots, $"{r.FormatName}: no preview");
            }
        }

        public static Bitmap PreviewCorrected(JobResult r, Settings s)
        {
            switch (r.Format)
            {
                case JobFormat.EmfSpool:
                case JobFormat.Emf:
                    if (r.Emf == null) return EscPosPreview.Message(r.Dest.WidthDots, "No pages");
                    if (s.OutputMode == OutputMode.EscPosRaster)
                    {
                        var lum = EmfCorrector.RenderLuminance(r.Emf, r.Dest, s, out int w, out int h);
                        var img = MonoImage.FromLuminance(lum, w, h, s.InkThreshold);
                        return EscPosPreview.Render(EscPosCorrector.BuildRasterJob(img, s), r.Dest, s.EscPosVerticalUnitsPerInch);
                    }
                    return EmfCorrector.PreviewCorrected(r.Emf, r.Dest, s);
                case JobFormat.EscPos:
                    return EscPosPreview.Render(r.EscPos?.Output ?? r.Original, r.Dest, s.EscPosVerticalUnitsPerInch);
                default:
                    return EscPosPreview.Message(r.Dest.WidthDots, $"{r.FormatName}: forwarded unchanged");
            }
        }
    }
}
