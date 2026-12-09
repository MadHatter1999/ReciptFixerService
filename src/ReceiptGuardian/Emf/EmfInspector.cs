using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReceiptGuardian.Emf
{
    public enum FontKind
    {
        TrueType,       // ordinary Windows font - scales freely
        DeviceText,     // printer-resident text font (Epson FontA11 etc.) - substituted when scaling
        DeviceControl,  // printer control font (Epson "Control"): characters trigger cut / drawer - must reach the driver verbatim
        DeviceBarcode   // printer barcode font - must reach the driver verbatim and unscaled
    }

    public class TextRun
    {
        public int RecordOffset;
        public string Text;
        public string Face;
        public FontKind Kind;
        public int BoundsL, BoundsT, BoundsR, BoundsB; // device pixels of the reference device (rclBounds)
        public bool HasBounds => BoundsR > BoundsL && BoundsB > BoundsT;
        public bool Clipped;            // ETO_CLIPPED with a clip box
        public int VisibleChars = -1;   // characters inside the clip box, -1 = not clipped
        public double VisibleHeight = -1; // fraction (0..1) of the glyph height inside the clip box, -1 = not measured
        public bool ClipAtPageEdge;
    }

    /// <summary>Lightweight reader for an EMF page: header geometry, fonts and text runs, plus byte-level patching helpers.</summary>
    public class EmfInspector
    {
        public const int EMR_HEADER = 1, EMR_EOF = 14, EMR_SETTEXTALIGN = 22, EMR_SAVEDC = 33, EMR_RESTOREDC = 34,
            EMR_SELECTOBJECT = 37, EMR_DELETEOBJECT = 40, EMR_GDICOMMENT = 70, EMR_EXTCREATEFONTINDIRECTW = 82,
            EMR_EXTTEXTOUTA = 83, EMR_EXTTEXTOUTW = 84, EMR_POLYTEXTOUTA = 96, EMR_POLYTEXTOUTW = 97, EMR_SMALLTEXTOUT = 108;

        private static readonly HashSet<int> DrawingRecords = new HashSet<int>
        {
            2,3,4,5,6,7,8,41,42,43,44,45,46,47,54,55,56,62,63,64,71,72,73,74,76,77,78,79,80,81,83,84,
            85,86,87,88,89,90,91,92,96,97,108,114,116,118
        };

        public readonly byte[] Bytes;
        public RectI BoundsPx;            // rclBounds - union of everything drawn
        public RectI FrameHiMetric;       // rclFrame in 0.01 mm
        public double PxPerMmX, PxPerMmY; // reference device resolution
        public readonly List<TextRun> Texts = new List<TextRun>();
        public readonly Dictionary<int, string> FontFaces = new Dictionary<int, string>();
        public readonly Dictionary<int, int> FontHeights = new Dictionary<int, int>(); // |lfHeight| in logical units
        public readonly Dictionary<int, int> FontRecordOffsets = new Dictionary<int, int>();

        public double FrameLeftMm => FrameHiMetric.L / 100.0;
        public double FrameTopMm => FrameHiMetric.T / 100.0;
        public double FrameWidthMm => (FrameHiMetric.R - FrameHiMetric.L) / 100.0;
        public double FrameHeightMm => (FrameHiMetric.B - FrameHiMetric.T) / 100.0;
        public double DpiX => PxPerMmX * 25.4;

        public bool UsesDeviceFonts => Texts.Any(t => t.Kind != FontKind.TrueType);

        public EmfInspector(byte[] emf)
        {
            Bytes = emf;
            ParseHeader();
            Walk();
        }

        public struct RectI
        {
            public int L, T, R, B;
            public RectI(int l, int t, int r, int b) { L = l; T = t; R = r; B = b; }
            public bool IsEmpty => R <= L || B <= T;
        }

        private int I32(int o) => BitConverter.ToInt32(Bytes, o);

        private void ParseHeader()
        {
            if (Bytes.Length < 88 || I32(0) != EMR_HEADER) throw new FormatException("Invalid EMF header.");
            BoundsPx = new RectI(I32(8), I32(12), I32(16), I32(20));
            FrameHiMetric = new RectI(I32(24), I32(28), I32(32), I32(36));
            int devCx = I32(72), devCy = I32(76), mmCx = I32(80), mmCy = I32(84);
            int hdrSize = I32(4);
            // Prefer the micrometre size (EMF extension 2) - the millimetre size is rounded to whole mm.
            if (hdrSize >= 108 && Bytes.Length >= 108)
            {
                int umCx = I32(100), umCy = I32(104);
                if (umCx > 0 && umCy > 0) { PxPerMmX = devCx * 1000.0 / umCx; PxPerMmY = devCy * 1000.0 / umCy; }
            }
            if (PxPerMmX <= 0 && mmCx > 0) { PxPerMmX = (double)devCx / mmCx; PxPerMmY = (double)devCy / mmCy; }
            if (PxPerMmX <= 0) { PxPerMmX = PxPerMmY = 96 / 25.4; }
            if (FrameHiMetric.IsEmpty)
            {
                // Some writers leave the frame empty - derive it from the bounds.
                FrameHiMetric = new RectI(0, 0, (int)(BoundsPx.R / PxPerMmX * 100), (int)(BoundsPx.B / PxPerMmY * 100));
            }
        }

        private void Walk()
        {
            var fontStack = new Stack<string>();
            var heightStack = new Stack<int>();
            var alignStack = new Stack<int>();
            string curFace = "";
            int curHeight = 0;
            int textAlign = 0;
            int pos = 0;
            while (pos + 8 <= Bytes.Length)
            {
                int type = I32(pos), size = I32(pos + 4);
                if (size < 8 || pos + size > Bytes.Length) break;
                switch (type)
                {
                    case EMR_EXTCREATEFONTINDIRECTW:
                        if (size >= 12 + 92)
                        {
                            int ih = I32(pos + 8);
                            FontFaces[ih] = ReadFixedW(pos + 40, 32);
                            FontHeights[ih] = Math.Abs(I32(pos + 12));
                            FontRecordOffsets[ih] = pos;
                        }
                        break;
                    case EMR_SELECTOBJECT:
                        {
                            uint ih = (uint)I32(pos + 8);
                            if ((ih & 0x80000000) == 0 && FontFaces.TryGetValue((int)ih, out var f))
                            {
                                curFace = f;
                                curHeight = FontHeights.TryGetValue((int)ih, out var fh) ? fh : 0;
                            }
                            else if ((ih & 0x80000000) != 0 && (ih & 0xFF) >= 10 && (ih & 0xFF) <= 17) { curFace = "(stock)"; curHeight = 0; }
                        }
                        break;
                    case EMR_SETTEXTALIGN:
                        textAlign = I32(pos + 8);
                        break;
                    case EMR_SAVEDC:
                        fontStack.Push(curFace); heightStack.Push(curHeight); alignStack.Push(textAlign);
                        break;
                    case EMR_RESTOREDC:
                        {
                            int rel = I32(pos + 8);
                            for (int i = 0; i < -rel - 1 && fontStack.Count > 1; i++) { fontStack.Pop(); heightStack.Pop(); alignStack.Pop(); }
                            if (fontStack.Count > 0) { curFace = fontStack.Pop(); curHeight = heightStack.Pop(); textAlign = alignStack.Pop(); }
                        }
                        break;
                    case EMR_EXTTEXTOUTW:
                    case EMR_EXTTEXTOUTA:
                        ReadText(pos, size, type == EMR_EXTTEXTOUTW, curFace, curHeight, textAlign);
                        break;
                }
                if (type == EMR_EOF) break;
                pos += size;
            }
        }

        private void ReadText(int pos, int size, bool wide, string face, int emHeight, int align)
        {
            if (size < 76) return;
            var run = new TextRun
            {
                RecordOffset = pos,
                Face = face,
                Kind = Classify(face),
                BoundsL = I32(pos + 8), BoundsT = I32(pos + 12), BoundsR = I32(pos + 16), BoundsB = I32(pos + 20)
            };
            int refX = I32(pos + 36);
            int nChars = I32(pos + 44), offStr = I32(pos + 48), opts = I32(pos + 52);
            int refY = I32(pos + 40);
            int clipL = I32(pos + 56), clipT = I32(pos + 60), clipR = I32(pos + 64), clipB = I32(pos + 68);
            int offDx = I32(pos + 72);
            if (nChars <= 0 || nChars > 4096 || offStr <= 0 || pos + offStr + nChars * (wide ? 2 : 1) > pos + size) { run.Text = ""; Texts.Add(run); return; }
            run.Text = wide ? Encoding.Unicode.GetString(Bytes, pos + offStr, nChars * 2) : Encoding.Default.GetString(Bytes, pos + offStr, nChars);

            // Vertical clipping: estimate where the glyphs' ink sits (cap height above the baseline) and how much of it
            // lies inside the field's clip box. Typical faces have ascent ~0.9 em and cap height ~0.7 em.
            if ((opts & 0x4) != 0 && clipB > clipT && emHeight > 0)
            {
                int v = align & 24; // TA_TOP 0, TA_BOTTOM 8, TA_BASELINE 24
                double baseline = v == 24 ? refY : v == 8 ? refY - 0.2 * emHeight : refY + 0.9 * emHeight;
                double inkTop = baseline - 0.7 * emHeight, inkBottom = baseline;
                double shown = Math.Min(inkBottom, clipB) - Math.Max(inkTop, clipT);
                run.VisibleHeight = Math.Max(0, Math.Min(1, shown / (inkBottom - inkTop)));
            }

            if ((opts & 0x4) != 0 && clipR > clipL && offDx > 0)
            {
                bool pdy = (opts & 0x2000) != 0;
                int stride = pdy ? 8 : 4;
                if (pos + offDx + nChars * stride <= pos + size)
                {
                    var dx = new int[nChars];
                    long total = 0;
                    for (int i = 0; i < nChars; i++) { dx[i] = I32(pos + offDx + i * stride); total += dx[i]; }
                    long start = refX;
                    int h = align & 6;
                    if (h == 2) start = refX - total;          // TA_RIGHT
                    else if (h == 6) start = refX - total / 2; // TA_CENTER
                    int visible = 0;
                    long x = start;
                    for (int i = 0; i < nChars; i++)
                    {
                        long mid = x + dx[i] / 2;
                        if (mid >= clipL && mid <= clipR) visible++;
                        x += dx[i];
                    }
                    run.Clipped = true;
                    run.VisibleChars = visible;
                }
            }
            Texts.Add(run);
        }

        private static readonly Regex DeviceTextFace = new Regex(@"^Font\s?[A-L]\d{2}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ControlFace = new Regex(@"^(Font)?\s?Control", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex BarcodeFace = new Regex(@"^(UPC|JAN|EAN|CODE\s?(39|93|128)|ITF|CODABAR|NW-?7|GS1|PDF\s?417|QR|MAXI|DATAMATRIX|AZTEC|BARCODE)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static FontKind Classify(string face)
        {
            if (string.IsNullOrEmpty(face)) return FontKind.TrueType;
            if (ControlFace.IsMatch(face)) return FontKind.DeviceControl;
            if (DeviceTextFace.IsMatch(face)) return FontKind.DeviceText;
            if (BarcodeFace.IsMatch(face)) return FontKind.DeviceBarcode;
            return FontKind.TrueType;
        }

        private string ReadFixedW(int off, int chars)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < chars && off + i * 2 + 1 < Bytes.Length; i++)
            {
                char c = (char)BitConverter.ToUInt16(Bytes, off + i * 2);
                if (c == 0) break;
                sb.Append(c);
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ patching

        /// <summary>Returns a copy with the given records turned into harmless GDI comments.</summary>
        public byte[] WithoutRecords(IEnumerable<int> recordOffsets)
        {
            var copy = (byte[])Bytes.Clone();
            foreach (var off in recordOffsets) Neutralize(copy, off);
            return copy;
        }

        /// <summary>Returns a copy that draws only the given record (state records are kept so fonts/mapping stay correct).</summary>
        public byte[] OnlyRecord(int keepOffset)
        {
            var copy = (byte[])Bytes.Clone();
            int pos = 0;
            while (pos + 8 <= copy.Length)
            {
                int type = BitConverter.ToInt32(copy, pos), size = BitConverter.ToInt32(copy, pos + 4);
                if (size < 8 || pos + size > copy.Length) break;
                if (pos != keepOffset && DrawingRecords.Contains(type)) Neutralize(copy, pos);
                if (type == EMR_EOF) break;
                pos += size;
            }
            return copy;
        }

        private static void Neutralize(byte[] b, int off)
        {
            int size = BitConverter.ToInt32(b, off + 4);
            if (size < 12) return;
            Array.Copy(BitConverter.GetBytes(EMR_GDICOMMENT), 0, b, off, 4);
            Array.Copy(BitConverter.GetBytes(size - 12), 0, b, off + 8, 4);
        }

        /// <summary>Copy of <paramref name="emf"/> with printer-resident text fonts replaced by a TrueType face (needed when scaling).</summary>
        public byte[] WithDeviceTextFontsReplaced(byte[] emf, string substitute)
        {
            var copy = (byte[])emf.Clone();
            foreach (var kv in FontFaces)
            {
                if (Classify(kv.Value) != FontKind.DeviceText) continue;
                int off = FontRecordOffsets[kv.Key];
                int lf = off + 12;
                var name = Encoding.Unicode.GetBytes(substitute.Length > 31 ? substitute.Substring(0, 31) : substitute);
                for (int i = 0; i < 64; i++) copy[lf + 28 + i] = 0;
                Buffer.BlockCopy(name, 0, copy, lf + 28, name.Length);
                copy[lf + 23] = 1;  // lfCharSet = DEFAULT_CHARSET (device fonts are often OEM)
                copy[lf + 24] = 7;  // lfOutPrecision = OUT_TT_ONLY_PRECIS
                copy[lf + 27] = 0x31; // FIXED_PITCH | FF_MODERN
            }
            return copy;
        }
    }
}
