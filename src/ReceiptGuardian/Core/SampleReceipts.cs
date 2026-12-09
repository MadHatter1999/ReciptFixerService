using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ReceiptGuardian.Emf;
using ReceiptGuardian.Native;

namespace ReceiptGuardian.Core
{
    /// <summary>
    /// Builds EMF spool jobs that behave like CounterPoint Crystal receipts printed through an Epson APD driver
    /// (72.25 mm printable width). Used by the self-test and the "Sample" button in the settings window.
    /// </summary>
    public static class SampleReceipts
    {
        public enum Kind
        {
            /// <summary>Form wider than the paper, 9 mm left margin, page footer at the bottom of a 297 mm page (the reported fault).</summary>
            Misformatted,
            /// <summary>A receipt that already fits - must pass through unchanged.</summary>
            WellFormatted,
            /// <summary>Content lost inside the report itself: '#####' amount and a clipped description.</summary>
            UpstreamTruncated
        }

        private const double FrameW = 72.25, FrameH = 297;

        public static byte[] Build(Kind kind)
        {
            var frame = new RECT(0, 0, (int)(FrameW * 100), (int)(FrameH * 100));
            var refDc = IntPtr.Zero;
            var hdc = Gdi.CreateEnhMetaFile(refDc, null, ref frame, "ReceiptGuardian sample\0\0");
            if (hdc == IntPtr.Zero) throw new InvalidOperationException("CreateEnhMetaFile failed");

            // 1 logical unit = 0.1 mm
            var screen = Gdi.CreateIC("DISPLAY", null, null, IntPtr.Zero);
            double pxPerMmX = (double)Gdi.GetDeviceCaps(screen, Gdi.HORZRES) / Gdi.GetDeviceCaps(screen, Gdi.HORZSIZE);
            double pxPerMmY = (double)Gdi.GetDeviceCaps(screen, Gdi.VERTRES) / Gdi.GetDeviceCaps(screen, Gdi.VERTSIZE);
            Gdi.DeleteDC(screen);
            Gdi.SetMapMode(hdc, Gdi.MM_ANISOTROPIC);
            Gdi.SetWindowExtEx(hdc, 10000, 10000, IntPtr.Zero);
            Gdi.SetViewportExtEx(hdc, (int)Math.Round(pxPerMmX * 1000), (int)Math.Round(pxPerMmY * 1000), IntPtr.Zero);
            Gdi.SetBkMode(hdc, Gdi.TRANSPARENT);

            var r = new Drawer(hdc);
            switch (kind)
            {
                case Kind.Misformatted: DrawReceipt(r, left: 9, right: 81, footerAt: 280, upstream: false, control: true); break;
                case Kind.WellFormatted: DrawReceipt(r, left: 2, right: 70, footerAt: -1, upstream: false, control: false); break;
                case Kind.UpstreamTruncated: DrawReceipt(r, left: 2, right: 70, footerAt: -1, upstream: true, control: false); break;
            }
            r.Dispose();

            var hemf = Gdi.CloseEnhMetaFile(hdc);
            uint size = Gdi.GetEnhMetaFileBits(hemf, 0, null);
            var bytes = new byte[size];
            Gdi.GetEnhMetaFileBits(hemf, size, bytes);
            Gdi.DeleteEnhMetaFile(hemf);
            return EmfSpool.Build("CounterPoint Receipt (sample " + kind + ")", new List<byte[]> { bytes });
        }

        private static void DrawReceipt(Drawer d, double left, double right, double footerAt, bool upstream, bool control)
        {
            double centre = (left + right) / 2, y = 3;
            d.Logo(centre - 18, y, 36, 11); y += 14;
            d.Text("DARTMOUTH BOOK EXCHANGE", centre, y, 4.2, "Arial", bold: true, align: 1); y += 5.5;
            d.Text("33 Main Street, Dartmouth NS  B2Y 1A1", centre, y, 3.0, "Arial", align: 1); y += 4;
            d.Text("Tel 902-555-0142   HST# 81234 5678", centre, y, 3.0, "Arial", align: 1); y += 7;
            d.Text("Ticket 102395429055", left, y, 3.2, "Courier New");
            d.Text("Stn 2  Drw 2", right, y, 3.2, "Courier New", align: 2); y += 4;
            d.Text("2026-12-04 10:17   Cashier: 999", left, y, 3.2, "Courier New"); y += 5;
            d.Line(left, y, right, y); y += 2;

            var items = new[]
            {
                ("OLD MAN AND THE SEA (PB)", "1", "12.99"),
                ("ATLAS OF NOVA SCOTIA HC", "1", "45.00"),
                ("BOOKMARK LEATHER", "2", "7.98"),
                ("GIFT CARD RELOAD", "1", "50.00")
            };
            foreach (var (desc, qty, amt) in items)
            {
                if (upstream && desc.StartsWith("OLD MAN"))
                    d.ClippedText(desc, left, y, 3.2, "Courier New", left + 26); // report field too narrow
                else
                    d.Text(desc, left, y, 3.2, "Courier New");
                d.Text(qty, right - 22, y, 3.2, "Courier New", align: 2);
                d.Text(upstream && amt == "45.00" ? "#####" : amt, right, y, 3.2, "Courier New", align: 2);
                y += 4.2;
            }
            y += 3;
            d.Line(left + (right - left) * 0.5, y, right, y); y += 2;
            foreach (var (label, amt, big) in new[] { ("Subtotal", "115.97", false), ("HST 15%", "17.40", false), ("TOTAL", "$133.37", true) })
            {
                d.Text(label, right - 40, y, big ? 4.2 : 3.2, big ? "Arial" : "Courier New", bold: big);
                d.Text(amt, right, y, big ? 4.2 : 3.2, big ? "Arial" : "Courier New", bold: big, align: 2);
                y += big ? 6 : 4.2;
            }
            d.Text("VISA ****4417", left, y, 3.2, "Courier New");
            d.Text("133.37", right, y, 3.2, "Courier New", align: 2); y += 4.2;
            d.Text("Change", left, y, 3.2, "Courier New");
            d.Text("0.00", right, y, 3.2, "Courier New", align: 2); y += 8;

            d.Barcode(centre - 25, y, 50, 10); y += 11.5;
            d.Text("102395429055", centre, y, 3.0, "Courier New", align: 1); y += 7;
            if (upstream) { d.ClippedText("*102395429055*", left + 10, y, 6.0, "Arial", right, clipHeight: 0.75); y += 7; } // field box too short

            double fy = footerAt > 0 ? footerAt : y;
            d.Text("Thank you for shopping with us!", centre, fy, 3.4, "Arial", bold: true, align: 1); fy += 5;
            d.Text("Returns within 30 days with receipt", centre, fy, 3.0, "Arial", align: 1); fy += 6;
            if (control) d.Text("F", left, fy, 3.0, "Control"); // Epson APD control font: feed & cut
        }

        private sealed class Drawer : IDisposable
        {
            private readonly IntPtr _hdc;
            private readonly List<IntPtr> _objects = new List<IntPtr>();
            public Drawer(IntPtr hdc) { _hdc = hdc; }

            private static int U(double mm) => (int)Math.Round(mm * 10);

            private IntPtr Font(double heightMm, string face, bool bold)
            {
                var lf = new LOGFONT { lfHeight = -U(heightMm), lfWeight = bold ? 700 : 400, lfFaceName = face, lfCharSet = 1, lfQuality = 3 };
                var f = Gdi.CreateFontIndirect(ref lf);
                _objects.Add(f);
                return f;
            }

            /// <summary>align: 0 left, 1 centre, 2 right (x is the reference point).</summary>
            public void Text(string s, double x, double y, double size, string face, bool bold = false, int align = 0)
            {
                Gdi.SelectObject(_hdc, Font(size, face, bold));
                Gdi.SetTextAlign(_hdc, (uint)(align == 1 ? Gdi.TA_CENTER : align == 2 ? Gdi.TA_RIGHT : Gdi.TA_LEFT));
                Gdi.ExtTextOutNoRect(_hdc, U(x), U(y), 0, IntPtr.Zero, s, (uint)s.Length, null);
            }

            public void ClippedText(string s, double x, double y, double size, string face, double clipRight, double clipHeight = 1.3)
            {
                Gdi.SelectObject(_hdc, Font(size, face, false));
                Gdi.SetTextAlign(_hdc, Gdi.TA_LEFT);
                var rc = new RECT(U(x), U(y), U(clipRight), U(y + size * clipHeight));
                Gdi.ExtTextOut(_hdc, U(x), U(y), Gdi.ETO_CLIPPED, ref rc, s, (uint)s.Length, null);
            }

            public void Line(double x0, double y0, double x1, double y1)
            {
                var pen = Gdi.CreatePen(0, 3, 0);
                _objects.Add(pen);
                Gdi.SelectObject(_hdc, pen);
                Gdi.MoveToEx(_hdc, U(x0), U(y0), IntPtr.Zero);
                Gdi.LineTo(_hdc, U(x1), U(y1));
            }

            public void Barcode(double x, double y, double w, double h)
            {
                var rnd = new Random(42);
                double cx = x;
                var brush = Gdi.GetStockObject(Gdi.BLACK_BRUSH);
                while (cx < x + w)
                {
                    double bar = 0.25 * (1 + rnd.Next(3));
                    var rc = new RECT(U(cx), U(y), U(Math.Min(x + w, cx + bar)), U(y + h));
                    Gdi.FillRect(_hdc, ref rc, brush);
                    cx += bar + 0.25 * (1 + rnd.Next(2));
                }
            }

            public void Logo(double x, double y, double w, double h)
            {
                int pw = 288, ph = 88;
                using (var bmp = new Bitmap(pw, ph, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.White);
                        g.FillEllipse(Brushes.Black, 4, 4, 80, 80);
                        g.FillEllipse(Brushes.White, 18, 18, 52, 52);
                        g.DrawString("DBX", new System.Drawing.Font("Arial Black", 40, FontStyle.Bold, GraphicsUnit.Pixel), Brushes.Black, 96, 14);
                    }
                    var data = bmp.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                    int stride = data.Stride;
                    var bits = new byte[stride * ph];
                    Marshal.Copy(data.Scan0, bits, 0, bits.Length);
                    bmp.UnlockBits(data);
                    var bih = new byte[40];
                    BitConverter.GetBytes(40).CopyTo(bih, 0);
                    BitConverter.GetBytes(pw).CopyTo(bih, 4);
                    BitConverter.GetBytes(-ph).CopyTo(bih, 8);
                    BitConverter.GetBytes((short)1).CopyTo(bih, 12);
                    BitConverter.GetBytes((short)24).CopyTo(bih, 14);
                    Gdi.StretchDIBits(_hdc, U(x), U(y), U(w), U(h), 0, 0, pw, ph, bits, bih, Gdi.DIB_RGB_COLORS, Gdi.SRCCOPY);
                }
            }

            public void Dispose()
            {
                foreach (var o in _objects) Gdi.DeleteObject(o);
            }
        }
    }
}
