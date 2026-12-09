using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text;
using ReceiptGuardian.Render;

namespace ReceiptGuardian.EscPos
{
    /// <summary>Approximate on-paper rendering of an ESC/POS job (text in printer cell sizes, raster graphics exact).</summary>
    public static class EscPosPreview
    {
        private class Cell { public char Ch; public bool B, Bold; public int WMul, HMul; }

        public static Bitmap Render(byte[] data, DestProfile dest, int verticalUnitsPerInch)
        {
            if (!EscPosParser.Tokenize(data, out var toks, out _))
                return Message(dest.WidthDots, "Unrecognised ESC/POS data - preview not available");

            int width = dest.WidthDots;
            double dpi = dest.DpiX;
            var ops = new List<Action<Graphics, int>>(); // draw at y offset
            double y = 0;
            double spacing = dpi / 6;
            bool fontB = false, bold = false;
            int wmul = 1, hmul = 1, modeW = 1, modeH = 1, align = 0, leftMargin = 0, x = 0;
            var line = new List<Cell>();
            MonoImage stored = null;
            var enc = Encoding.GetEncoding(437);

            void Flush(double advance)
            {
                if (line.Count > 0)
                {
                    // Wrap like the printer does.
                    var rows = new List<List<Cell>>();
                    var cur = new List<Cell>();
                    int cw = 0;
                    foreach (var c in line)
                    {
                        int w = (c.B ? 9 : 12) * c.WMul;
                        if (cw + w > width - leftMargin && cur.Count > 0) { rows.Add(cur); cur = new List<Cell>(); cw = 0; }
                        cur.Add(c); cw += w;
                    }
                    rows.Add(cur);
                    for (int r = 0; r < rows.Count; r++)
                    {
                        var row = rows[r];
                        int rw = 0, rh = 0;
                        foreach (var c in row) { rw += (c.B ? 9 : 12) * c.WMul; rh = Math.Max(rh, (c.B ? 17 : 24) * c.HMul); }
                        int x0 = leftMargin + (align == 1 ? (width - leftMargin - rw) / 2 : align == 2 ? width - rw : 0);
                        int yy = (int)y;
                        var rowCopy = row;
                        ops.Add((g, oy) => DrawRow(g, rowCopy, x0, yy + oy, rh));
                        y += Math.Max(spacing, rh);
                    }
                    line.Clear();
                    advance -= spacing;
                }
                if (advance > 0) y += advance;
                x = 0;
            }

            foreach (var t in toks)
            {
                int o = t.Offset;
                switch (t.Kind)
                {
                    case TokKind.Text:
                        foreach (char ch in enc.GetString(data, o, t.Length))
                            line.Add(new Cell { Ch = ch, B = fontB, Bold = bold, WMul = Math.Max(wmul, modeW), HMul = Math.Max(hmul, modeH) });
                        break;
                    case TokKind.LF: Flush(spacing); break;
                    case TokKind.FeedUnits: Flush(data[o + 2] * dpi / verticalUnitsPerInch); break;
                    case TokKind.FeedLines: Flush(data[o + 2] * spacing); break;
                    case TokKind.LineSpacing: spacing = data[o + 2] * dpi / verticalUnitsPerInch; break;
                    case TokKind.LineSpacingDefault: spacing = dpi / 6; break;
                    case TokKind.Init: fontB = bold = false; wmul = hmul = modeW = modeH = 1; align = 0; leftMargin = 0; spacing = dpi / 6; break;
                    case TokKind.FontSelect: fontB = (data[o + 2] & 1) == 1; break;
                    case TokKind.PrintMode:
                        fontB = (data[o + 2] & 1) != 0; bold = (data[o + 2] & 8) != 0;
                        modeW = (data[o + 2] & 0x20) != 0 ? 2 : 1; modeH = (data[o + 2] & 0x10) != 0 ? 2 : 1; break;
                    case TokKind.CharSize: wmul = ((data[o + 2] >> 4) & 7) + 1; hmul = (data[o + 2] & 7) + 1; break;
                    case TokKind.LeftMargin: leftMargin = data[o + 2] + data[o + 3] * 256; break;
                    case TokKind.Other:
                        if (data[o] == 0x1B && data[o + 1] == 'a') align = data[o + 2] % 48;
                        else if (data[o] == 0x1B && data[o + 1] == 'E') bold = (data[o + 2] & 1) != 0;
                        break;
                    case TokKind.RasterGSv0:
                        {
                            Flush(0);
                            var img = MonoImage.FromGsV0(data, o);
                            int yy = (int)y, xx = leftMargin;
                            ops.Add((g, oy) => DrawMono(g, img, xx, yy + oy));
                            y += img.H;
                            break;
                        }
                    case TokKind.BitImageEsc:
                        {
                            var img = MonoImage.FromEscStar(data, o);
                            int yy = (int)y, xx = leftMargin + x;
                            ops.Add((g, oy) => DrawMono(g, img, xx, yy + oy));
                            x += img.W;
                            break;
                        }
                    case TokKind.GraphicsStore: stored = MonoImage.FromGraphicsStore(data, o); break;
                    case TokKind.GraphicsPrint:
                        if (stored != null)
                        {
                            Flush(0);
                            var img = stored;
                            int yy = (int)y;
                            ops.Add((g, oy) => DrawMono(g, img, leftMargin, yy + oy));
                            y += img.H;
                            stored = null;
                        }
                        break;
                    case TokKind.Barcode:
                        {
                            Flush(0);
                            int yy = (int)y;
                            ops.Add((g, oy) => Marker(g, width, yy + oy, "[barcode]", Color.Black));
                            y += 60;
                            break;
                        }
                    case TokKind.Cut:
                        {
                            Flush(0);
                            int m = data[o + 2];
                            if (m == 65 || m == 66 || m >= 97) y += 0.7 * dpi; // feed to the cutter
                            int yy = (int)y;
                            ops.Add((g, oy) => CutLine(g, width, yy + oy));
                            y += 8;
                            break;
                        }
                    case TokKind.Drawer:
                        {
                            int yy = (int)y;
                            ops.Add((g, oy) => Marker(g, width, yy + oy, "[cash drawer kick]", Color.SeaGreen));
                            break;
                        }
                }
            }
            Flush(0);

            int h = Math.Max(40, (int)Math.Ceiling(y) + 30);
            h = Math.Min(h, 40000);
            var bmp = new Bitmap(width, h);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                foreach (var op in ops) op(g, 6);
            }
            return bmp;
        }

        private static readonly Dictionary<int, Font> Fonts = new Dictionary<int, Font>();

        private static Font FontFor(int px, bool bold)
        {
            int key = px * 2 + (bold ? 1 : 0);
            if (!Fonts.TryGetValue(key, out var f))
                Fonts[key] = f = new Font("Consolas", Math.Max(4, px), bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            return f;
        }

        private static void DrawRow(Graphics g, List<Cell> row, int x, int y, int rowH)
        {
            foreach (var c in row)
            {
                int cw = (c.B ? 9 : 12) * c.WMul, chh = (c.B ? 17 : 24) * c.HMul;
                if (c.Ch != ' ')
                {
                    var f = FontFor((int)((c.B ? 17 : 24) * 0.8), c.Bold);
                    var state = g.Save();
                    g.TranslateTransform(x, y + rowH - chh);
                    g.ScaleTransform(c.WMul, c.HMul);
                    g.DrawString(c.Ch.ToString(), f, Brushes.Black, -2, 0);
                    g.Restore(state);
                }
                x += cw;
            }
        }

        private static void DrawMono(Graphics g, MonoImage img, int x, int y)
        {
            using (var b = new Bitmap(Math.Max(1, img.W), Math.Max(1, img.H)))
            {
                for (int yy = 0; yy < img.H; yy++)
                    for (int xx = 0; xx < img.W; xx++)
                        b.SetPixel(xx, yy, img.Px[yy * img.W + xx] != 0 ? Color.Black : Color.White);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.DrawImageUnscaled(b, x, y);
            }
        }

        private static void CutLine(Graphics g, int width, int y)
        {
            using (var p = new Pen(Color.Firebrick, 2) { DashStyle = DashStyle.Dash })
                g.DrawLine(p, 0, y, width, y);
            g.DrawString("✂ cut", SystemFonts.DefaultFont, Brushes.Firebrick, width - 40, y - 14);
        }

        private static void Marker(Graphics g, int width, int y, string text, Color c)
        {
            using (var b = new SolidBrush(c))
                g.DrawString(text, SystemFonts.DefaultFont, b, 2, y);
        }

        public static Bitmap Message(int width, string text)
        {
            var bmp = new Bitmap(Math.Max(200, width), 60);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.DrawString(text, SystemFonts.DefaultFont, Brushes.DimGray, new RectangleF(4, 4, bmp.Width - 8, 52));
            }
            return bmp;
        }
    }
}
