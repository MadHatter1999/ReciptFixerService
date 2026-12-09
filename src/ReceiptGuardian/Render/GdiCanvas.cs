using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ReceiptGuardian.Native;

namespace ReceiptGuardian.Render
{
    /// <summary>A white 32-bpp top-down DIB with a GDI device context, used to rasterise EMF pages for analysis and preview.</summary>
    public sealed class GdiCanvas : IDisposable
    {
        public readonly int Width, Height;
        public IntPtr Hdc { get; private set; }
        private IntPtr _bitmap, _old, _bits;

        public GdiCanvas(int width, int height)
        {
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            if ((long)Width * Height > 120_000_000) throw new InvalidOperationException("Canvas too large.");
            Hdc = Gdi.CreateCompatibleDC(IntPtr.Zero);
            var bih = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = Width,
                biHeight = -Height, // top-down
                biPlanes = 1,
                biBitCount = 32
            };
            _bitmap = Gdi.CreateDIBSection(Hdc, ref bih, 0, out _bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero) throw new OutOfMemoryException("CreateDIBSection failed.");
            _old = Gdi.SelectObject(Hdc, _bitmap);
            Gdi.PatBlt(Hdc, 0, 0, Width, Height, Gdi.WHITENESS);
        }

        /// <summary>Luminance (0 = black) of every pixel, row-major.</summary>
        public byte[] Luminance()
        {
            var raw = new byte[Width * Height * 4];
            Marshal.Copy(_bits, raw, 0, raw.Length);
            var lum = new byte[Width * Height];
            for (int i = 0, j = 0; i < lum.Length; i++, j += 4)
                lum[i] = (byte)((raw[j] * 29 + raw[j + 1] * 150 + raw[j + 2] * 77) >> 8);
            return lum;
        }

        public Bitmap ToBitmap()
        {
            var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
            var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                var row = new byte[Width * 4];
                for (int y = 0; y < Height; y++)
                {
                    Marshal.Copy(_bits + y * Width * 4, row, 0, row.Length);
                    Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }

        public void Dispose()
        {
            if (Hdc != IntPtr.Zero)
            {
                Gdi.SelectObject(Hdc, _old);
                Gdi.DeleteObject(_bitmap);
                Gdi.DeleteDC(Hdc);
                Hdc = IntPtr.Zero;
            }
        }
    }
}
