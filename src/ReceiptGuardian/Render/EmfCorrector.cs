using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using ReceiptGuardian.Core;
using ReceiptGuardian.Emf;
using ReceiptGuardian.Native;

namespace ReceiptGuardian.Render
{
    /// <summary>Measured content of one EMF page. All lengths are millimetres relative to the page frame origin.</summary>
    public class PageMeasure
    {
        public EmfInspector Emf;
        public bool HasContent;
        public double InkLeft = double.MaxValue, InkRight = double.MinValue, InkTop, InkBottom;
        public readonly List<(double Top, double Bottom)> Bands = new List<(double, double)>();
        public readonly List<TextRun> Verbatim = new List<TextRun>(); // control/barcode device-font runs
        public double FrameW => Emf.FrameWidthMm;
        public double FrameH => Emf.FrameHeightMm;
    }

    public class Segment
    {
        public int Page;
        public double SrcTop, SrcBottom, DestTop;
    }

    /// <summary>How source content is mapped onto the receipt: destX = DestLeft + (x - SrcLeft) * Scale; destY per segment.</summary>
    public class LayoutPlan
    {
        public bool Identity = true;
        public double Scale = 1, SrcLeft, DestLeft;
        public readonly List<Segment> Segments = new List<Segment>();
        public readonly List<double> BreakCandidates = new List<double>();
        public double HeightMm;
        public readonly List<string> Changes = new List<string>();
    }

    public class EmfJobAnalysis
    {
        public SpoolDocument Document;
        public readonly List<PageMeasure> Pages = new List<PageMeasure>();
        public LayoutPlan Plan;
        public DestProfile Dest;
        public readonly List<string> Findings = new List<string>();   // informational
        public readonly List<string> Upstream = new List<string>();   // content already lost before interception
        public bool Changed => Plan != null && !Plan.Identity;
    }

    /// <summary>Measures EMF receipts and renders them, corrected or as-is, onto any GDI device context.</summary>
    public static class EmfCorrector
    {
        private const double Pad = 0.4; // mm kept around content so anti-aliased edges are never clipped

        // ================================================================== analysis

        public static EmfJobAnalysis Analyze(SpoolDocument doc, Settings s, DestProfile dest, bool continuousOutput)
        {
            var job = new EmfJobAnalysis { Document = doc, Dest = dest };
            foreach (var page in doc.Pages)
                job.Pages.Add(MeasurePage(new EmfInspector(page), s));
            Diagnose(job);
            job.Plan = BuildPlan(job, s, dest, continuousOutput);
            return job;
        }

        private static PageMeasure MeasurePage(EmfInspector emf, Settings s)
        {
            var m = new PageMeasure { Emf = emf };
            double frameW = emf.FrameWidthMm, frameH = emf.FrameHeightMm;
            double ppm = Math.Max(4, Math.Min(8, emf.PxPerMmX));
            if (frameH > 1000) ppm = Math.Min(ppm, 5);

            // Device-font runs are measured from their recorded bounds instead of being rasterised:
            // the analysis bitmap has no access to printer-resident fonts.
            var deviceRuns = emf.Texts.Where(t => t.Kind != FontKind.TrueType && t.HasBounds).ToList();
            m.Verbatim.AddRange(emf.Texts.Where(t => t.Kind == FontKind.DeviceControl || t.Kind == FontKind.DeviceBarcode));
            var analysisBytes = deviceRuns.Count > 0 ? emf.WithoutRecords(deviceRuns.Select(r => r.RecordOffset)) : emf.Bytes;

            int padL = (int)(frameW * 0.25 * ppm), padR = (int)(frameW * 0.75 * ppm), padT = (int)(2 * ppm), padB = (int)(2 * ppm);
            int pageW = (int)Math.Ceiling(frameW * ppm), pageH = (int)Math.Ceiling(frameH * ppm);
            int cw = padL + pageW + padR, ch = padT + pageH + padB;

            var rowInk = new bool[ch];
            var mustKeep = new bool[ch];
            int minX = int.MaxValue, maxX = int.MinValue;

            using (var canvas = new GdiCanvas(cw, ch))
            {
                var hemf = Gdi.SetEnhMetaFileBits((uint)analysisBytes.Length, analysisBytes);
                if (hemf != IntPtr.Zero)
                {
                    try
                    {
                        var r = new RECT(padL, padT, padL + pageW, padT + pageH);
                        Gdi.PlayEnhMetaFile(canvas.Hdc, hemf, ref r);
                    }
                    finally { Gdi.DeleteEnhMetaFile(hemf); }
                }
                var lum = canvas.Luminance();
                int thr = s.InkThreshold;
                for (int y = 0; y < ch; y++)
                {
                    int row = y * cw;
                    for (int x = 0; x < cw; x++)
                    {
                        if (lum[row + x] < thr)
                        {
                            rowInk[y] = true;
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                        }
                    }
                }
            }

            // Fold in device-font runs (bounds are reference-device pixels).
            foreach (var run in deviceRuns)
            {
                double l = run.BoundsL / emf.PxPerMmX - emf.FrameLeftMm, r = (run.BoundsR + 1) / emf.PxPerMmX - emf.FrameLeftMm;
                double t = run.BoundsT / emf.PxPerMmY - emf.FrameTopMm, b = (run.BoundsB + 1) / emf.PxPerMmY - emf.FrameTopMm;
                int y0 = Clamp((int)(padT + t * ppm), 0, ch - 1), y1 = Clamp((int)Math.Ceiling(padT + b * ppm), 0, ch - 1);
                for (int y = y0; y <= y1; y++) { if (run.Kind == FontKind.DeviceControl) mustKeep[y] = true; else rowInk[y] = true; }
                if (run.Kind != FontKind.DeviceControl)
                {
                    minX = Math.Min(minX, (int)(padL + l * ppm));
                    maxX = Math.Max(maxX, (int)(padL + r * ppm));
                }
            }

            // Rows -> bands
            int start = -1;
            for (int y = 0; y <= ch; y++)
            {
                bool on = y < ch && (rowInk[y] || mustKeep[y]);
                if (on && start < 0) start = y;
                else if (!on && start >= 0)
                {
                    m.Bands.Add(((start - padT) / ppm, (y - padT) / ppm));
                    start = -1;
                }
            }
            if (m.Bands.Count > 0)
            {
                m.HasContent = true;
                m.InkTop = m.Bands[0].Top;
                m.InkBottom = m.Bands[m.Bands.Count - 1].Bottom;
                if (maxX >= minX)
                {
                    m.InkLeft = (minX - padL) / ppm;
                    m.InkRight = (maxX + 1 - padL) / ppm;
                }
            }
            return m;
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

        private static void Diagnose(EmfJobAnalysis job)
        {
            int pageNo = 0;
            foreach (var p in job.Pages)
            {
                pageNo++;
                foreach (var t in p.Emf.Texts)
                {
                    var txt = (t.Text ?? "").Trim();
                    if (txt.Length >= 2 && txt.All(c => c == '#'))
                        job.Upstream.Add($"Page {pageNo}: a numeric field printed as \"{txt}\". The report replaced the value with '#' because its field is too narrow " +
                                         "in the CounterPoint receipt form (.rpt). The amount is not in the print job; widen the field in the form.");
                    if (t.Clipped && t.VisibleChars >= 0 && t.VisibleChars < (t.Text ?? "").Length)
                    {
                        var hidden = t.Text.Substring(Math.Max(0, t.VisibleChars));
                        if (hidden.Trim().Length > 0)
                            job.Upstream.Add($"Page {pageNo}: \"{t.Text.Trim()}\" is clipped by its report field box (only {t.VisibleChars} of {t.Text.Length} characters fit). " +
                                             "This happens in the receipt form before the job reaches the printer; enlarge the field or enable 'Can Grow' in the form.");
                    }
                    if (t.VisibleHeight >= 0 && t.VisibleHeight < 0.9 && txt.Length > 0 && txt.Any(c => !char.IsWhiteSpace(c)))
                        job.Upstream.Add($"Page {pageNo}: \"{txt}\" ({t.Face}) is cut off vertically by its report field box (about {Math.Round(t.VisibleHeight * 100)}% of the character height fits). " +
                                         "This happens in the receipt form before the job reaches the printer; make the field taller or the font smaller in the form.");
                }
                var dev = p.Emf.Texts.Where(t => t.Kind != FontKind.TrueType).Select(t => t.Face).Distinct().ToList();
                if (dev.Count > 0) job.Findings.Add($"Page {pageNo}: printer-resident fonts used: {string.Join(", ", dev)}.");
            }
            if (job.Document.EmbeddedFontRecords > 0)
                job.Findings.Add($"Spool file carries {job.Document.EmbeddedFontRecords} embedded font record(s).");
        }

        // ================================================================== planning

        private static LayoutPlan BuildPlan(EmfJobAnalysis job, Settings s, DestProfile dest, bool continuous)
        {
            var plan = new LayoutPlan();
            var pages = job.Pages;
            var content = pages.Where(p => p.HasContent).ToList();
            if (content.Count == 0)
            {
                job.Findings.Add("The job contains no printable content.");
                return IdentityPlan(plan, pages);
            }

            double tol = s.ToleranceMm;
            double destW = dest.WidthMm;
            double L = content.Where(p => p.InkRight > p.InkLeft).Select(p => p.InkLeft).DefaultIfEmpty(0).Min();
            double R = content.Where(p => p.InkRight > p.InkLeft).Select(p => p.InkRight).DefaultIfEmpty(0).Max();
            double cw = Math.Max(0.1, R - L);
            double avail = Math.Max(5, destW - s.MarginLeftMm - s.MarginRightMm);

            job.Findings.Add($"Content spans {L:0.0} to {R:0.0} mm ({cw:0.0} mm wide); printer prints {destW:0.0} mm.");

            // ---- horizontal
            bool overflowRight = R > destW + 0.2;
            bool overflowLeft = L < -0.2;
            double scale = cw > avail ? avail / cw : 1.0;
            double newLeft = s.Alignment == HorizontalAlignment.Center
                ? s.MarginLeftMm + (avail - cw * scale) / 2
                : s.MarginLeftMm;
            bool excessiveLeft = L > s.MaxLeftMarginMm && Math.Abs(newLeft - L) > tol;
            bool horizontal = overflowRight || overflowLeft || excessiveLeft;
            if (horizontal)
            {
                if (overflowRight) plan.Changes.Add($"content extended {R - destW:0.0} mm past the printable edge and would have been cut off");
                if (overflowLeft) plan.Changes.Add($"content started {-L:0.0} mm left of the printable area");
                if (excessiveLeft) plan.Changes.Add($"left margin of {L:0.0} mm reduced");
                if (scale < 0.999) plan.Changes.Add($"scaled to {scale:P0} to fit {avail:0.0} mm");
                if (scale < s.WarnScaleBelow)
                    job.Findings.Add($"WARNING: receipt had to be reduced to {scale:P0}. The receipt form is much wider than the paper; " +
                                     "use the narrow form variant (e.g. the TM-T88 form) in CounterPoint for best legibility.");
            }
            else
            {
                scale = 1;
                newLeft = L;
            }

            // ---- vertical
            var first = content[0];
            bool excessiveTop = first.InkTop > s.MaxLeadingBlankMm;
            int collapsed = 0;
            double removed = 0;
            for (int i = 0; i < pages.Count; i++)
            {
                var b = pages[i].Bands;
                for (int j = 1; j < b.Count; j++)
                {
                    double g = b[j].Top - b[j - 1].Bottom;
                    if (g > s.MaxGapMm) { collapsed++; removed += g - s.MaxGapMm; }
                }
            }
            for (int i = 0; i + 1 < content.Count; i++)
            {
                double g = (content[i].FrameH - content[i].InkBottom) + content[i + 1].InkTop;
                if (g > s.MaxGapMm) { collapsed++; removed += g - s.MaxGapMm; }
            }
            var last = content[content.Count - 1];
            double trailing = last.FrameH - last.InkBottom;
            bool excessiveTrailing = continuous && trailing > s.MaxGapMm + s.MarginBottomMm;

            if (excessiveTop) plan.Changes.Add($"{first.InkTop:0.0} mm blank at the top removed");
            if (collapsed > 0) plan.Changes.Add($"{collapsed} oversized blank gap(s) reduced to {s.MaxGapMm:0} mm ({removed:0} mm of paper saved)");
            if (excessiveTrailing) plan.Changes.Add($"{trailing:0} mm blank feed at the end removed");

            if (!horizontal && !excessiveTop && collapsed == 0 && !excessiveTrailing)
            {
                job.Findings.Add("Receipt is correctly formatted - passed through unchanged.");
                return IdentityPlan(plan, pages);
            }

            plan.Identity = false;
            plan.Scale = scale;
            plan.SrcLeft = L;
            plan.DestLeft = newLeft;

            // ---- segments
            double destY = excessiveTop ? s.MarginTopMm : first.InkTop * scale;
            Segment seg = null;
            int curPage = -1;
            double curBottom = 0;
            foreach (var (page, band) in pages.SelectMany((p, i) => p.Bands.Select(b => (i, b))))
            {
                if (seg == null)
                {
                    seg = new Segment { Page = page, SrcTop = band.Top - Pad, DestTop = destY - Pad * scale };
                    curPage = page; curBottom = band.Bottom;
                    continue;
                }
                if (page == curPage)
                {
                    double gap = band.Top - curBottom;
                    if (gap <= s.MaxGapMm)
                    {
                        plan.BreakCandidates.Add(seg.DestTop + ((curBottom + gap / 2) - seg.SrcTop) * scale);
                        curBottom = band.Bottom;
                        continue;
                    }
                    double keep = s.MaxGapMm;
                    seg.SrcBottom = curBottom + keep / 2;
                    destY = Close(plan, seg, scale);
                    seg = new Segment { Page = page, SrcTop = band.Top - keep / 2, DestTop = destY };
                }
                else
                {
                    double frameH = pages[curPage].FrameH;
                    double gap = (frameH - curBottom) + band.Top;
                    double keep = Math.Min(gap, s.MaxGapMm);
                    double endExtra = Math.Min(keep / 2, frameH - curBottom);
                    double startExtra = Math.Min(keep - endExtra, band.Top);
                    endExtra = Math.Min(keep - startExtra, frameH - curBottom);
                    seg.SrcBottom = curBottom + endExtra;
                    destY = Close(plan, seg, scale);
                    seg = new Segment { Page = page, SrcTop = band.Top - startExtra, DestTop = destY };
                }
                curPage = page;
                curBottom = band.Bottom;
            }
            seg.SrcBottom = curBottom + Pad;
            destY = Close(plan, seg, scale);

            if (continuous || excessiveTrailing) plan.HeightMm = destY + s.MarginBottomMm;
            else plan.HeightMm = destY + Math.Min(trailing, s.MaxGapMm + s.MarginBottomMm);
            return plan;
        }

        private static double Close(LayoutPlan plan, Segment seg, double scale)
        {
            plan.Segments.Add(seg);
            double end = seg.DestTop + (seg.SrcBottom - seg.SrcTop) * scale;
            plan.BreakCandidates.Add(end);
            return end;
        }

        private static LayoutPlan IdentityPlan(LayoutPlan plan, List<PageMeasure> pages)
        {
            plan.Identity = true;
            plan.Changes.Clear();
            double y = 0;
            for (int i = 0; i < pages.Count; i++)
            {
                plan.Segments.Add(new Segment { Page = i, SrcTop = 0, SrcBottom = pages[i].FrameH, DestTop = y });
                y += pages[i].FrameH;
                plan.BreakCandidates.Add(y);
            }
            plan.HeightMm = y;
            return plan;
        }

        // ================================================================== output pages

        /// <summary>Splits the plan into output pages [top, bottom) in mm, preferring blank rows as break points.</summary>
        public static List<(double Top, double Bottom)> Paginate(EmfJobAnalysis job, double pageHeightMm)
        {
            var plan = job.Plan;
            var result = new List<(double, double)>();
            if (plan.Identity)
            {
                foreach (var seg in plan.Segments) result.Add((seg.DestTop, seg.DestTop + (seg.SrcBottom - seg.SrcTop)));
                return result;
            }
            if (pageHeightMm <= 0 || plan.HeightMm <= pageHeightMm + 0.01)
            {
                result.Add((0, plan.HeightMm));
                return result;
            }
            var cands = plan.BreakCandidates.OrderBy(c => c).ToList();
            double top = 0;
            while (top < plan.HeightMm - 0.01)
            {
                double limit = top + pageHeightMm;
                if (limit >= plan.HeightMm) { result.Add((top, plan.HeightMm)); break; }
                double brk = cands.Where(c => c > top + pageHeightMm * 0.4 && c <= limit).DefaultIfEmpty(limit).Max();
                result.Add((top, brk));
                top = brk;
            }
            return result;
        }

        // ================================================================== rendering

        /// <summary>Per-job GDI metafile handles: original pages and (when scaling) a font-substituted variant without verbatim runs.</summary>
        public sealed class RenderSet : IDisposable
        {
            internal readonly List<IntPtr> Original = new List<IntPtr>();
            internal readonly List<IntPtr> Scaled = new List<IntPtr>();
            internal readonly Dictionary<int, IntPtr> VerbatimCache = new Dictionary<int, IntPtr>();
            private readonly List<IntPtr> _all = new List<IntPtr>();
            public readonly bool SplitVerbatim;

            public RenderSet(EmfJobAnalysis job, Settings s)
            {
                SplitVerbatim = !job.Plan.Identity && Math.Abs(job.Plan.Scale - 1) > 0.01;
                foreach (var p in job.Pages)
                {
                    Original.Add(Load(p.Emf.Bytes));
                    if (SplitVerbatim)
                    {
                        var bytes = p.Verbatim.Count > 0 ? p.Emf.WithoutRecords(p.Verbatim.Select(v => v.RecordOffset)) : p.Emf.Bytes;
                        bytes = p.Emf.WithDeviceTextFontsReplaced(bytes, s.DeviceFontSubstitute);
                        Scaled.Add(Load(bytes));
                    }
                    else Scaled.Add(Original[Original.Count - 1]);
                }
            }

            internal IntPtr Load(byte[] b)
            {
                var h = Gdi.SetEnhMetaFileBits((uint)b.Length, b);
                if (h == IntPtr.Zero) throw new InvalidOperationException("Windows could not load an EMF page of the job.");
                _all.Add(h);
                return h;
            }

            public void Dispose()
            {
                foreach (var h in _all.Distinct()) Gdi.DeleteEnhMetaFile(h);
                _all.Clear();
            }
        }

        /// <summary>
        /// Draws the part [pageTop, pageBottom) mm of the planned receipt onto <paramref name="hdc"/>.
        /// originX is added to every x position (device units) - used for preview paper borders.
        /// </summary>
        public static void RenderPage(IntPtr hdc, EmfJobAnalysis job, RenderSet set, double dpmX, double dpmY,
                                      double pageTop, double pageBottom, int clipWidthDots, int originX = 0)
        {
            var plan = job.Plan;
            double scale = plan.Scale;
            int pageHeightDots = (int)Math.Ceiling((pageBottom - pageTop) * dpmY);

            foreach (var seg in plan.Segments)
            {
                double segBottom = seg.DestTop + (seg.SrcBottom - seg.SrcTop) * scale;
                if (segBottom <= pageTop || seg.DestTop >= pageBottom) continue;
                var pm = job.Pages[seg.Page];

                int clipT = Math.Max(0, (int)Math.Floor((seg.DestTop - pageTop) * dpmY));
                int clipB = Math.Min(pageHeightDots, (int)Math.Ceiling((segBottom - pageTop) * dpmY));
                if (clipB <= clipT) continue;

                var r = new RECT
                {
                    Left = originX + (int)Math.Round((plan.DestLeft - plan.SrcLeft * scale) * dpmX),
                    Top = (int)Math.Round((seg.DestTop - seg.SrcTop * scale - pageTop) * dpmY)
                };
                r.Right = r.Left + (int)Math.Round(pm.FrameW * scale * dpmX);
                r.Bottom = r.Top + (int)Math.Round(pm.FrameH * scale * dpmY);

                int saved = Gdi.SaveDC(hdc);
                Gdi.IntersectClipRect(hdc, originX, clipT, originX + clipWidthDots, clipB);
                Gdi.PlayEnhMetaFile(hdc, set.Scaled[seg.Page], ref r);
                Gdi.RestoreDC(hdc, saved);

                if (!set.SplitVerbatim) continue;

                // Control and barcode runs: unscaled, at their mapped position, so the driver still recognises them.
                foreach (var run in pm.Verbatim)
                {
                    if (!run.HasBounds) continue;
                    double l = run.BoundsL / pm.Emf.PxPerMmX - pm.Emf.FrameLeftMm, rr = (run.BoundsR + 1) / pm.Emf.PxPerMmX - pm.Emf.FrameLeftMm;
                    double t = run.BoundsT / pm.Emf.PxPerMmY - pm.Emf.FrameTopMm;
                    if (t < seg.SrcTop || t >= seg.SrcBottom) continue;
                    double w = rr - l;
                    double centre = plan.DestLeft + ((l + rr) / 2 - plan.SrcLeft) * scale;
                    double destL = Math.Max(0, Math.Min(clipWidthDots / dpmX - w, centre - w / 2));
                    double destT = seg.DestTop + (t - seg.SrcTop) * scale;
                    if (destT < pageTop || destT >= pageBottom) continue;

                    if (!set.VerbatimCache.TryGetValue(run.RecordOffset * 1000 + seg.Page, out var h))
                    {
                        h = set.Load(pm.Emf.OnlyRecord(run.RecordOffset));
                        set.VerbatimCache[run.RecordOffset * 1000 + seg.Page] = h;
                    }
                    var vr = new RECT
                    {
                        Left = originX + (int)Math.Round((destL - l) * dpmX),
                        Top = (int)Math.Round((destT - t - pageTop) * dpmY)
                    };
                    vr.Right = vr.Left + (int)Math.Round(pm.FrameW * dpmX);
                    vr.Bottom = vr.Top + (int)Math.Round(pm.FrameH * dpmY);
                    Gdi.PlayEnhMetaFile(hdc, h, ref vr);
                }
            }
        }

        // ================================================================== previews

        /// <summary>The receipt as the printer would produce it without correction. Anything outside the printable width is tinted red.</summary>
        public static Bitmap PreviewOriginal(EmfJobAnalysis job, DestProfile dest)
        {
            double dpmX = dest.DotsPerMmX, dpmY = dest.DotsPerMmY;
            double maxRight = Math.Max(dest.WidthMm, job.Pages.Select(p => Math.Max(p.FrameW, p.HasContent ? p.InkRight : 0)).DefaultIfEmpty(0).Max());
            double minLeft = Math.Min(0, job.Pages.Where(p => p.HasContent).Select(p => p.InkLeft).DefaultIfEmpty(0).Min());
            int origin = (int)Math.Ceiling(-minLeft * dpmX) + 2;
            int w = origin + (int)Math.Ceiling(maxRight * dpmX) + 8;
            double totalH = job.Pages.Sum(p => p.FrameH);
            int h = Math.Max(1, (int)Math.Ceiling(totalH * dpmY));
            using (var canvas = new GdiCanvas(w, h))
            {
                double y = 0;
                foreach (var p in job.Pages)
                {
                    var hemf = Gdi.SetEnhMetaFileBits((uint)p.Emf.Bytes.Length, p.Emf.Bytes);
                    var r = new RECT(origin, (int)(y * dpmY), origin + (int)Math.Round(p.FrameW * dpmX), (int)((y + p.FrameH) * dpmY));
                    Gdi.PlayEnhMetaFile(canvas.Hdc, hemf, ref r);
                    Gdi.DeleteEnhMetaFile(hemf);
                    y += p.FrameH;
                }
                var bmp = canvas.ToBitmap();
                PreviewMarks.MarkUnprintable(bmp, origin, origin + dest.WidthDots);
                return bmp;
            }
        }

        public static Bitmap PreviewCorrected(EmfJobAnalysis job, DestProfile dest, Settings s)
        {
            double dpmX = dest.DotsPerMmX, dpmY = dest.DotsPerMmY;
            int h = Math.Max(1, (int)Math.Ceiling(job.Plan.HeightMm * dpmY));
            using (var set = new RenderSet(job, s))
            using (var canvas = new GdiCanvas(dest.WidthDots, h))
            {
                RenderPage(canvas.Hdc, job, set, dpmX, dpmY, 0, job.Plan.HeightMm, dest.WidthDots);
                return canvas.ToBitmap();
            }
        }

        /// <summary>Corrected receipt rendered at printer resolution as a luminance buffer (for ESC/POS raster output).</summary>
        public static byte[] RenderLuminance(EmfJobAnalysis job, DestProfile dest, Settings s, out int width, out int height)
        {
            width = dest.WidthDots;
            height = Math.Max(1, (int)Math.Ceiling(job.Plan.HeightMm * dest.DotsPerMmY));
            using (var set = new RenderSet(job, s))
            using (var canvas = new GdiCanvas(width, height))
            {
                RenderPage(canvas.Hdc, job, set, dest.DotsPerMmX, dest.DotsPerMmY, 0, job.Plan.HeightMm, width);
                return canvas.Luminance();
            }
        }
    }
}
