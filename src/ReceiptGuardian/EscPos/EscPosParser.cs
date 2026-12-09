using System;
using System.Collections.Generic;

namespace ReceiptGuardian.EscPos
{
    public enum TokKind
    {
        Text, LF, CR, Other,
        Init,          // ESC @
        FeedUnits,     // ESC J n
        FeedLines,     // ESC d n
        LineSpacing,   // ESC 3 n
        LineSpacingDefault, // ESC 2
        LeftMargin,    // GS L
        PrintWidth,    // GS W
        FontSelect,    // ESC M n
        PrintMode,     // ESC ! n
        CharSize,      // GS ! n
        RightSpacing,  // ESC SP n
        RasterGSv0,    // GS v 0
        BitImageEsc,   // ESC *
        GraphicsStore, // GS ( L / GS 8 L fn=112 (raster to buffer)
        GraphicsPrint, // GS ( L / GS 8 L fn=50 (print buffer)
        Cut,           // GS V
        Drawer,        // ESC p / DLE DC4 1
        Barcode, Status
    }

    public struct Token
    {
        public TokKind Kind;
        public int Offset, Length;
        public override string ToString() => $"{Kind}@{Offset}+{Length}";
    }

    /// <summary>Splits an ESC/POS byte stream into commands. Anything it does not understand makes Tokenize return false.</summary>
    public static class EscPosParser
    {
        public static bool Tokenize(byte[] d, out List<Token> tokens, out int failOffset)
        {
            tokens = new List<Token>();
            failOffset = -1;
            int i = 0;
            while (i < d.Length)
            {
                byte b = d[i];
                if (b >= 0x20 && b != 0x7F || b >= 0x80)
                {
                    int s = i;
                    while (i < d.Length && (d[i] >= 0x20 && d[i] != 0x7F || d[i] >= 0x80)) i++;
                    tokens.Add(new Token { Kind = TokKind.Text, Offset = s, Length = i - s });
                    continue;
                }
                int len = CommandLength(d, i, out var kind);
                if (len <= 0 || i + len > d.Length) { failOffset = i; return false; }
                tokens.Add(new Token { Kind = kind, Offset = i, Length = len });
                i += len;
            }
            return true;
        }

        private static int At(byte[] d, int i) => i < d.Length ? d[i] : -1;

        public static int CommandLength(byte[] d, int i, out TokKind kind)
        {
            kind = TokKind.Other;
            int b = d[i];
            switch (b)
            {
                case 0x0A: kind = TokKind.LF; return 1;
                case 0x0D: kind = TokKind.CR; return 1;
                case 0x10: return Dle(d, i, ref kind);
                case 0x1B: return Esc(d, i, ref kind);
                case 0x1C: return Fs(d, i);
                case 0x1D: return Gs(d, i, ref kind);
                default: return 1; // HT, FF, CAN, NUL and other single control bytes
            }
        }

        private static int Dle(byte[] d, int i, ref TokKind kind)
        {
            int c = At(d, i + 1);
            if (c == 0x04 || c == 0x05) { kind = TokKind.Status; return 3; }
            if (c == 0x14)
            {
                int fn = At(d, i + 2);
                if (fn == 1) { kind = TokKind.Drawer; return 5; }
                if (fn == 8) return 10;
                if (fn >= 2 && fn <= 7) return 5;
                return -1;
            }
            return 1;
        }

        private static int Esc(byte[] d, int i, ref TokKind kind)
        {
            int c = At(d, i + 1);
            switch (c)
            {
                case '@': kind = TokKind.Init; return 2;
                case '!': kind = TokKind.PrintMode; return 3;
                case ' ': kind = TokKind.RightSpacing; return 3;
                case '$': return 4;
                case '%': case '-': case '=': case '?': case 'E': case 'G': case 'R': case 'T': case 'U': case 'V':
                case 'a': case 'e': case 'r': case 't': case 'u': case '{': case 'K': case 'f':
                    return 3;
                case 'M': kind = TokKind.FontSelect; return 3;
                case 'J': kind = TokKind.FeedUnits; return 3;
                case 'd': kind = TokKind.FeedLines; return 3;
                case '3': kind = TokKind.LineSpacing; return 3;
                case '2': kind = TokKind.LineSpacingDefault; return 2;
                case 'L': case 'S': case 'i': case 'm': case 'v': case '<': return 2;
                case 'W': return 10;
                case '\\': return 4;
                case 'c': return 4;
                case 'p': kind = TokKind.Drawer; return 5;
                case '&':
                    {
                        int y = At(d, i + 2), c1 = At(d, i + 3), c2 = At(d, i + 4);
                        if (y < 0 || c1 < 0 || c2 < c1) return -1;
                        int p = i + 5;
                        for (int ch = c1; ch <= c2; ch++)
                        {
                            int x = At(d, p);
                            if (x < 0) return -1;
                            p += 1 + y * x;
                        }
                        return p - i;
                    }
                case '*':
                    {
                        int m = At(d, i + 2), nl = At(d, i + 3), nh = At(d, i + 4);
                        if (m < 0 || nh < 0) return -1;
                        int n = nl + nh * 256;
                        kind = TokKind.BitImageEsc;
                        return 5 + (m == 0 || m == 1 ? n : n * 3);
                    }
                case 'D':
                    {
                        int p = i + 2;
                        while (p < d.Length && d[p] != 0) p++;
                        return p < d.Length ? p - i + 1 : -1;
                    }
                case '(':
                    {
                        int pl = At(d, i + 3), ph = At(d, i + 4);
                        if (ph < 0) return -1;
                        return 5 + pl + ph * 256;
                    }
                default: return -1;
            }
        }

        private static int Fs(byte[] d, int i)
        {
            int c = At(d, i + 1);
            switch (c)
            {
                case 'p': return 4;
                case '.': case '&': return 2;
                case '-': case 'C': case '!': case 'W': return 3;
                case 'S': return 4;
                case '2': return 76;
                case '(':
                    {
                        int pl = At(d, i + 3), ph = At(d, i + 4);
                        if (ph < 0) return -1;
                        return 5 + pl + ph * 256;
                    }
                case 'q':
                    {
                        int n = At(d, i + 2);
                        if (n < 0) return -1;
                        int p = i + 3;
                        for (int k = 0; k < n; k++)
                        {
                            if (p + 3 >= d.Length) return -1;
                            int x = d[p] + d[p + 1] * 256, y = d[p + 2] + d[p + 3] * 256;
                            p += 4 + x * y * 8;
                        }
                        return p - i;
                    }
                default: return -1;
            }
        }

        private static int Gs(byte[] d, int i, ref TokKind kind)
        {
            int c = At(d, i + 1);
            switch (c)
            {
                case '!': kind = TokKind.CharSize; return 3;
                case '$': case '\\': case 'P': return 4;
                case 'L': kind = TokKind.LeftMargin; return 4;
                case 'W': kind = TokKind.PrintWidth; return 4;
                case '/': case 'B': case 'H': case 'I': case 'T': case 'a': case 'b': case 'f': case 'h': case 'r': case 'w': case 'E':
                    return 3;
                case ':': case 'c': return 2;
                case '^': return 5;
                case 'g': return 6;
                case 'V':
                    {
                        int m = At(d, i + 2);
                        kind = TokKind.Cut;
                        return m == 0 || m == 1 || m == 48 || m == 49 ? 3 : m < 0 ? -1 : 4;
                    }
                case '*':
                    {
                        int x = At(d, i + 2), y = At(d, i + 3);
                        if (y < 0) return -1;
                        return 4 + x * y * 8;
                    }
                case 'k':
                    {
                        kind = TokKind.Barcode;
                        int m = At(d, i + 2);
                        if (m < 0) return -1;
                        if (m <= 6)
                        {
                            int p = i + 3;
                            while (p < d.Length && d[p] != 0) p++;
                            return p < d.Length ? p - i + 1 : -1;
                        }
                        int n = At(d, i + 3);
                        return n < 0 ? -1 : 4 + n;
                    }
                case 'v':
                    {
                        if (At(d, i + 2) != '0') return -1;
                        int xl = At(d, i + 4), xh = At(d, i + 5), yl = At(d, i + 6), yh = At(d, i + 7);
                        if (yh < 0) return -1;
                        kind = TokKind.RasterGSv0;
                        return 8 + (xl + xh * 256) * (yl + yh * 256);
                    }
                case '(':
                    {
                        int pl = At(d, i + 3), ph = At(d, i + 4);
                        if (ph < 0) return -1;
                        if (At(d, i + 2) == 'L' && pl + ph * 256 >= 2)
                        {
                            int fn = At(d, i + 6);
                            if (fn == 112) kind = TokKind.GraphicsStore;
                            else if (fn == 50) kind = TokKind.GraphicsPrint;
                        }
                        if (At(d, i + 2) == 'k') kind = TokKind.Barcode;
                        return 5 + pl + ph * 256;
                    }
                case '8':
                    {
                        if (At(d, i + 2) != 'L') return -1;
                        int p1 = At(d, i + 3), p2 = At(d, i + 4), p3 = At(d, i + 5), p4 = At(d, i + 6);
                        if (p4 < 0) return -1;
                        long len = p1 + ((long)p2 << 8) + ((long)p3 << 16) + ((long)p4 << 24);
                        if (len > int.MaxValue - 16) return -1;
                        int fn = At(d, i + 8);
                        if (fn == 112) kind = TokKind.GraphicsStore;
                        else if (fn == 50) kind = TokKind.GraphicsPrint;
                        return 7 + (int)len;
                    }
                default: return -1;
            }
        }
    }
}
