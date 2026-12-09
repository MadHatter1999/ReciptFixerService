using System;
using System.Collections.Generic;

namespace ReceiptGuardian.EscPos
{
    /// <summary>1-bit image, one byte per pixel (1 = printed dot).</summary>
    public class MonoImage
    {
        public int W, H;
        public byte[] Px;

        public MonoImage(int w, int h) { W = Math.Max(0, w); H = Math.Max(0, h); Px = new byte[W * H]; }

        public bool Get(int x, int y) => x >= 0 && y >= 0 && x < W && y < H && Px[y * W + x] != 0;

        public void Blit(MonoImage src, int dx, int dy)
        {
            for (int y = 0; y < src.H; y++)
            {
                int ty = y + dy;
                if (ty < 0 || ty >= H) continue;
                for (int x = 0; x < src.W; x++)
                {
                    int tx = x + dx;
                    if (tx < 0 || tx >= W) continue;
                    if (src.Px[y * src.W + x] != 0) Px[ty * W + tx] = 1;
                }
            }
        }

        public bool InkBounds(out int l, out int t, out int r, out int b)
        {
            l = int.MaxValue; t = int.MaxValue; r = -1; b = -1;
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    if (Px[y * W + x] != 0)
                    {
                        if (x < l) l = x;
                        if (x > r) r = x;
                        if (y < t) t = y;
                        b = y;
                    }
            return r >= 0;
        }

        public bool RowBlank(int y)
        {
            for (int x = 0; x < W; x++) if (Px[y * W + x] != 0) return false;
            return true;
        }

        public MonoImage Crop(int x0, int y0, int w, int h)
        {
            var o = new MonoImage(w, h);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (Get(x + x0, y + y0)) o.Px[y * w + x] = 1;
            return o;
        }

        /// <summary>Area-coverage downscale; a dot is printed when at least <paramref name="coverage"/> of its source area is ink.</summary>
        public MonoImage Scale(double s, double coverage = 0.34)
        {
            if (s >= 0.999) return this;
            int nw = Math.Max(1, (int)Math.Round(W * s)), nh = Math.Max(1, (int)Math.Round(H * s));
            var o = new MonoImage(nw, nh);
            double inv = 1 / s;
            for (int y = 0; y < nh; y++)
            {
                int sy0 = (int)(y * inv), sy1 = Math.Max(sy0 + 1, Math.Min(H, (int)Math.Ceiling((y + 1) * inv)));
                for (int x = 0; x < nw; x++)
                {
                    int sx0 = (int)(x * inv), sx1 = Math.Max(sx0 + 1, Math.Min(W, (int)Math.Ceiling((x + 1) * inv)));
                    int ink = 0, tot = 0;
                    for (int yy = sy0; yy < sy1; yy++)
                        for (int xx = sx0; xx < sx1; xx++) { tot++; if (Px[yy * W + xx] != 0) ink++; }
                    if (tot > 0 && ink >= coverage * tot) o.Px[y * nw + x] = 1;
                }
            }
            return o;
        }

        public static MonoImage FromLuminance(byte[] lum, int w, int h, int threshold)
        {
            var m = new MonoImage(w, h);
            for (int i = 0; i < m.Px.Length; i++) if (lum[i] < threshold) m.Px[i] = 1;
            return m;
        }

        /// <summary>Removes blank row runs longer than <paramref name="maxBlank"/> (shortened to maxBlank).</summary>
        public MonoImage CollapseBlankRows(int maxBlank, out int removedRows)
        {
            var keep = new List<int>(H);
            int run = 0;
            removedRows = 0;
            for (int y = 0; y < H; y++)
            {
                if (RowBlank(y)) { run++; if (run > maxBlank) { removedRows++; continue; } }
                else run = 0;
                keep.Add(y);
            }
            if (removedRows == 0) return this;
            var o = new MonoImage(W, keep.Count);
            for (int i = 0; i < keep.Count; i++) Buffer.BlockCopy(Px, keep[i] * W, o.Px, i * W, W);
            return o;
        }

        // ----------------------------------------------------------- ESC/POS codecs

        /// <summary>GS v 0 raster bit image(s), split into bands of at most <paramref name="band"/> rows.</summary>
        public byte[] ToGsV0(int band = 256)
        {
            var o = new List<byte>();
            int xb = (W + 7) / 8;
            for (int y0 = 0; y0 < H; y0 += band)
            {
                int h = Math.Min(band, H - y0);
                o.AddRange(new byte[] { 0x1D, 0x76, 0x30, 0, (byte)(xb & 0xFF), (byte)(xb >> 8), (byte)(h & 0xFF), (byte)(h >> 8) });
                for (int y = y0; y < y0 + h; y++)
                    for (int bx = 0; bx < xb; bx++)
                    {
                        int v = 0;
                        for (int bit = 0; bit < 8; bit++)
                        {
                            int x = bx * 8 + bit;
                            if (x < W && Px[y * W + x] != 0) v |= 0x80 >> bit;
                        }
                        o.Add((byte)v);
                    }
            }
            return o.ToArray();
        }

        public static MonoImage FromGsV0(byte[] d, int off)
        {
            int m = d[off + 3] & 3;
            int xb = d[off + 4] + d[off + 5] * 256, h = d[off + 6] + d[off + 7] * 256;
            int dw = (m & 1) != 0 ? 2 : 1, dh = (m & 2) != 0 ? 2 : 1;
            var img = new MonoImage(xb * 8 * dw, h * dh);
            int p = off + 8;
            for (int y = 0; y < h; y++)
                for (int bx = 0; bx < xb; bx++, p++)
                {
                    int v = d[p];
                    if (v == 0) continue;
                    for (int bit = 0; bit < 8; bit++)
                        if ((v & (0x80 >> bit)) != 0)
                            for (int yy = 0; yy < dh; yy++)
                                for (int xx = 0; xx < dw; xx++)
                                    img.Px[(y * dh + yy) * img.W + (bx * 8 + bit) * dw + xx] = 1;
                }
            return img;
        }

        /// <summary>ESC * bit image band. 8-dot modes are expanded 3x vertically (they print at a third of the vertical density).</summary>
        public static MonoImage FromEscStar(byte[] d, int off)
        {
            int m = d[off + 2], n = d[off + 3] + d[off + 4] * 256;
            bool tall = m >= 32;
            int dw = (m == 0 || m == 32) ? 2 : 1;
            int rows = tall ? 24 : 8, dh = tall ? 1 : 3, bpc = tall ? 3 : 1;
            var img = new MonoImage(n * dw, rows * dh);
            int p = off + 5;
            for (int col = 0; col < n; col++)
                for (int k = 0; k < bpc; k++, p++)
                {
                    int v = d[p];
                    for (int bit = 0; bit < 8; bit++)
                    {
                        if ((v & (0x80 >> bit)) == 0) continue;
                        int y = k * 8 + bit;
                        for (int yy = 0; yy < dh; yy++)
                            for (int xx = 0; xx < dw; xx++)
                                img.Px[(y * dh + yy) * img.W + col * dw + xx] = 1;
                    }
                }
            return img;
        }

        /// <summary>GS ( L / GS 8 L function 112 (monochrome raster to print buffer). Returns null for colour/unsupported variants.</summary>
        public static MonoImage FromGraphicsStore(byte[] d, int off)
        {
            int body = d[off + 1] == '8' ? off + 7 : off + 5; // first byte after the length field: m
            if (d[body + 1] != 112) return null;
            int a = d[body + 2], bx = d[body + 3], by = d[body + 4], c = d[body + 5];
            if (a != 48 || (c != 49 && c != 50 && c != 51)) return null;
            int x = d[body + 6] + d[body + 7] * 256, y = d[body + 8] + d[body + 9] * 256;
            int xb = (x + 7) / 8;
            int sw = bx == 2 ? 2 : 1, sh = by == 2 ? 2 : 1;
            var img = new MonoImage(x * sw, y * sh);
            int p = body + 10;
            for (int row = 0; row < y; row++)
                for (int b = 0; b < xb; b++, p++)
                {
                    int v = d[p];
                    if (v == 0) continue;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        int px = b * 8 + bit;
                        if (px >= x || (v & (0x80 >> bit)) == 0) continue;
                        for (int yy = 0; yy < sh; yy++)
                            for (int xx = 0; xx < sw; xx++)
                                img.Px[(row * sh + yy) * img.W + px * sw + xx] = 1;
                    }
                }
            return img;
        }
    }
}
