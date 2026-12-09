using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ReceiptGuardian.Render
{
    public static class PreviewMarks
    {
        /// <summary>Tints everything outside [left, right) red: content there is not printed by the printer (cut off).</summary>
        public static void MarkUnprintable(Bitmap bmp, int left, int right)
        {
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
            try
            {
                var row = new byte[bmp.Width * 4];
                for (int y = 0; y < bmp.Height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        if (x >= left && x < right) continue;
                        int i = x * 4;
                        int lum = (row[i] + row[i + 1] + row[i + 2]) / 3;
                        if (lum < 170) { row[i] = 30; row[i + 1] = 30; row[i + 2] = 220; }      // ink lost -> red
                        else { row[i] = 225; row[i + 1] = 225; row[i + 2] = 255; }             // off-paper -> pink
                    }
                    Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
                }
            }
            finally { bmp.UnlockBits(data); }
        }
    }
}
