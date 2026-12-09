using System;
using System.Collections.Generic;
using System.Linq;
using ReceiptGuardian.Core;
using ReceiptGuardian.Render;

namespace ReceiptGuardian.EscPos
{
    public class EscPosResult
    {
        public byte[] Output;
        public bool Changed;
        public bool ControlOnly;
        public readonly List<string> Changes = new List<string>();
        public readonly List<string> Findings = new List<string>();
    }

    /// <summary>
    /// Corrects RAW ESC/POS jobs in place: raster graphics are re-fitted to the printable width, excessive margins and
    /// paper feed are reduced, over-long text lines are switched to the narrow font. Every other command (cut, drawer,
    /// barcodes, code pages, status) is forwarded byte-for-byte and in its original order. When nothing needs fixing
    /// - or anything in the stream is not understood - the original bytes are returned untouched.
    /// </summary>
    public static class EscPosCorrector
    {
        public static EscPosResult Correct(byte[] data, Settings s, DestProfile dest)
        {
            var res = new EscPosResult { Output = data };
            if (!EscPosParser.Tokenize(data, out var toks, out int fail))
            {
                res.Findings.Add($"Unrecognised ESC/POS sequence at byte {fail}; job forwarded unchanged.");
                return res;
            }
            bool printable = toks.Any(t => t.Kind == TokKind.Text || t.Kind == TokKind.RasterGSv0 || t.Kind == TokKind.BitImageEsc
                                           || t.Kind == TokKind.GraphicsStore || t.Kind == TokKind.Barcode);
            if (!printable)
            {
                res.ControlOnly = true;
                var kinds = toks.Where(t => t.Kind == TokKind.Drawer || t.Kind == TokKind.Cut || t.Kind == TokKind.Status || t.Kind == TokKind.Init)
                                .Select(t => t.Kind == TokKind.Drawer ? "open drawer" : t.Kind == TokKind.Cut ? "cut" : t.Kind == TokKind.Init ? "initialise" : "status")
                                .Distinct();
                res.Findings.Add($"Control-only job ({string.Join(", ", kinds)}); forwarded unchanged.");
                return res;
            }
            var w = new Walker(data, toks, s, dest, res);
            w.Run();
            if (res.Changed) res.Output = w.Out.ToArray();
            else res.Findings.Add("ESC/POS receipt is correctly formatted - forwarded unchanged.");
            return res;
        }

        /// <summary>Wraps a rendered receipt as a complete ESC/POS raster job.</summary>
        public static byte[] BuildRasterJob(MonoImage img, Settings s)
        {
            var o = new List<byte> { 0x1B, 0x40 };
            if (s.RasterOpenDrawer) o.AddRange(new byte[] { 0x1B, 0x70, 0x00, 0x19, 0xFA });
            o.AddRange(img.ToGsV0());
            if (s.RasterCutPaper) o.AddRange(new byte[] { 0x1D, 0x56, 0x42, 0x00 });
            return o.ToArray();
        }

        private enum FlushReason { Print, CutNoFeed, CutWithFeed, End }

        private sealed class State
        {
            public bool FontB;
            public int ModeWidth = 1, SizeWidth = 1, RightSpacing;
            public State Copy() => (State)MemberwiseClone();
            public int CellWidth(bool forceB = false) => ((FontB || forceB) ? 9 : 12);
            public int WidthMul => Math.Max(ModeWidth, SizeWidth);
        }

        private sealed class Walker
        {
            private readonly byte[] _d;
            private readonly List<Token> _t;
            private readonly Settings _s;
            private readonly EscPosResult _r;
            public readonly List<byte> Out = new List<byte>();

            private readonly double _dpi, _dpm;
            private readonly int _printable;
            private double _lineSpacing;
            private int _leftMargin, _printWidth;
            private State _state = new State();

            private readonly List<int> _line = new List<int>();
            private State _lineState;
            private bool _lineHasText;

            private readonly List<int> _pending = new List<int>();
            private double _pendingDots;
            private bool _pendingSynthetic;
            private bool _printedAnything;

            private readonly Dictionary<int, byte[]> _replace = new Dictionary<int, byte[]>();
            private int _narrowedLines, _wrappingLines;
            private bool _edgeReported;
            private double _feedRemovedMm;

            public Walker(byte[] d, List<Token> t, Settings s, DestProfile dest, EscPosResult r)
            {
                _d = d; _t = t; _s = s; _r = r;
                _dpi = dest.DpiX; _dpm = _dpi / 25.4;
                _printable = dest.WidthDots;
                _printWidth = _printable;
                _lineSpacing = _dpi / 6.0;
            }

            private double UnitsToDots(int n) => n * _dpi / _s.EscPosVerticalUnitsPerInch;

            public void Run()
            {
                for (int i = 0; i < _t.Count; i++)
                {
                    var t = _t[i];
                    switch (t.Kind)
                    {
                        case TokKind.Text:
                            FlushPending(FlushReason.Print);
                            if (_line.Count == 0) _lineState = _state.Copy();
                            _line.Add(i);
                            _lineHasText = true;
                            break;
                        case TokKind.LF:
                            if (_lineHasText) EndLine(i); else AddFeed(i, _lineSpacing);
                            break;
                        case TokKind.FeedUnits:
                            if (_lineHasText) EndLine(i); else AddFeed(i, UnitsToDots(_d[t.Offset + 2]));
                            break;
                        case TokKind.FeedLines:
                            if (_lineHasText) EndLine(i); else AddFeed(i, _d[t.Offset + 2] * _lineSpacing);
                            break;
                        case TokKind.RasterGSv0:
                        case TokKind.BitImageEsc:
                        case TokKind.GraphicsStore:
                            i = RasterGroup(i);
                            break;
                        case TokKind.Cut:
                            FlushLine();
                            int m = _d[t.Offset + 2];
                            FlushPending(m == 65 || m == 66 || m >= 97 ? FlushReason.CutWithFeed : FlushReason.CutNoFeed);
                            Emit(i);
                            break;
                        case TokKind.Barcode:
                            FlushLine();
                            FlushPending(FlushReason.Print);
                            Emit(i);
                            _printedAnything = true;
                            break;
                        default:
                            StateToken(i);
                            break;
                    }
                }
                FlushLine();
                FlushPending(FlushReason.End);

                if (_narrowedLines > 0) Change($"{_narrowedLines} over-long line(s) switched to the narrow font so amounts are not wrapped");
                if (_wrappingLines > 0) _r.Findings.Add($"{_wrappingLines} line(s) are wider than the paper even in the narrow font; the printer will wrap them. " +
                                                        "The text layout comes from the POS application (upstream).");
                if (_feedRemovedMm >= 1) Change($"{_feedRemovedMm:0} mm of excess paper feed removed");
            }

            private void Change(string msg) { _r.Changed = true; _r.Changes.Add(msg); }

            private void StateToken(int i)
            {
                UpdateState(i);
                if (_line.Count > 0) _line.Add(i);
                else if (_pending.Count > 0) _pending.Add(i);
                else Emit(i);
            }

            private void UpdateState(int i)
            {
                var t = _t[i];
                int o = t.Offset;
                switch (t.Kind)
                {
                    case TokKind.Init:
                        _state = new State(); _lineSpacing = _dpi / 6.0; _leftMargin = 0; _printWidth = _printable;
                        break;
                    case TokKind.FontSelect: _state.FontB = (_d[o + 2] & 1) == 1; break;
                    case TokKind.PrintMode:
                        _state.FontB = (_d[o + 2] & 1) != 0;
                        _state.ModeWidth = (_d[o + 2] & 0x20) != 0 ? 2 : 1;
                        break;
                    case TokKind.CharSize: _state.SizeWidth = ((_d[o + 2] >> 4) & 7) + 1; break;
                    case TokKind.RightSpacing: _state.RightSpacing = _d[o + 2]; break;
                    case TokKind.LineSpacing: _lineSpacing = UnitsToDots(_d[o + 2]); break;
                    case TokKind.LineSpacingDefault: _lineSpacing = _dpi / 6.0; break;
                    case TokKind.LeftMargin:
                        {
                            int n = _d[o + 2] + _d[o + 3] * 256;
                            if (n > _s.MaxLeftMarginMm * _dpm)
                            {
                                int nn = (int)Math.Round(_s.MarginLeftMm * _dpm);
                                _replace[i] = new byte[] { 0x1D, 0x4C, (byte)(nn & 0xFF), (byte)(nn >> 8) };
                                Change($"left margin {n / _dpm:0.0} mm reduced to {nn / _dpm:0.0} mm");
                                n = nn;
                            }
                            _leftMargin = n;
                        }
                        break;
                    case TokKind.PrintWidth:
                        {
                            int n = _d[o + 2] + _d[o + 3] * 256;
                            if (_leftMargin + n > _printable)
                            {
                                int nn = Math.Max(8, _printable - _leftMargin);
                                _replace[i] = new byte[] { 0x1D, 0x57, (byte)(nn & 0xFF), (byte)(nn >> 8) };
                                Change($"print area width {n / _dpm:0.0} mm limited to the printable {nn / _dpm:0.0} mm");
                                n = nn;
                            }
                            _printWidth = n;
                        }
                        break;
                }
            }

            private void Emit(int i)
            {
                if (_replace.TryGetValue(i, out var rep)) { Out.AddRange(rep); return; }
                var t = _t[i];
                for (int k = 0; k < t.Length; k++) Out.Add(_d[t.Offset + k]);
            }

            private void EmitBytes(params byte[] b) => Out.AddRange(b);

            // ---------------------------------------------------------- text lines

            private void EndLine(int terminator)
            {
                var st = _lineState.Copy();
                double width = 0, widthIfB = 0;
                bool anyB = false, anyWide = false;
                foreach (int k in _line)
                {
                    var t = _t[k];
                    if (t.Kind == TokKind.Text)
                    {
                        int mul = st.WidthMul;
                        width += t.Length * (st.CellWidth() + st.RightSpacing) * mul;
                        widthIfB += t.Length * (9 + st.RightSpacing) * mul;
                        anyB |= st.FontB;
                        anyWide |= mul > 1;
                    }
                    else ApplyToCopy(st, t);
                }
                int avail = Math.Min(_printWidth, _printable - _leftMargin);
                bool narrow = false;
                if (width > avail + 0.5)
                {
                    if (!anyB && widthIfB <= avail + 0.5) { narrow = true; _narrowedLines++; }
                    else _wrappingLines++;
                }

                if (narrow) EmitBytes(0x1B, 0x4D, 0x01);
                foreach (int k in _line) Emit(k);
                if (_t[terminator].Kind == TokKind.FeedLines && _d[_t[terminator].Offset + 2] > 1)
                {
                    // ESC d n after text: printing the line plus (n-1) blank lines.
                    int n = _d[_t[terminator].Offset + 2];
                    int maxLines = Math.Max(1, (int)(_s.MaxGapMm * _dpm / _lineSpacing)) + 1;
                    if (n > maxLines)
                    {
                        EmitBytes(0x1B, 0x64, (byte)maxLines);
                        _feedRemovedMm += (n - maxLines) * _lineSpacing / _dpm;
                        _r.Changed = true;
                    }
                    else Emit(terminator);
                }
                else Emit(terminator);
                if (narrow) EmitBytes(0x1B, 0x4D, (byte)(_state.FontB ? 1 : 0));

                _line.Clear();
                _lineHasText = false;
                _printedAnything = true;
            }

            private void ApplyToCopy(State st, Token t)
            {
                int o = t.Offset;
                switch (t.Kind)
                {
                    case TokKind.FontSelect: st.FontB = (_d[o + 2] & 1) == 1; break;
                    case TokKind.PrintMode: st.FontB = (_d[o + 2] & 1) != 0; st.ModeWidth = (_d[o + 2] & 0x20) != 0 ? 2 : 1; break;
                    case TokKind.CharSize: st.SizeWidth = ((_d[o + 2] >> 4) & 7) + 1; break;
                    case TokKind.RightSpacing: st.RightSpacing = _d[o + 2]; break;
                    case TokKind.Init: st.FontB = false; st.ModeWidth = st.SizeWidth = 1; st.RightSpacing = 0; break;
                }
            }

            private void FlushLine()
            {
                if (_line.Count == 0) return;
                foreach (int k in _line) Emit(k);
                if (_lineHasText) _printedAnything = true;
                _line.Clear();
                _lineHasText = false;
            }

            // ---------------------------------------------------------- vertical whitespace

            private void AddFeed(int i, double dots)
            {
                _pending.Add(i);
                _pendingDots += dots;
            }

            private void AddSyntheticFeed(double dots)
            {
                if (dots <= 0) return;
                _pendingDots += dots;
                _pendingSynthetic = true;
            }

            private void FlushPending(FlushReason why)
            {
                if (_pending.Count == 0 && _pendingDots <= 0) return;
                double gap = _s.MaxGapMm * _dpm;
                double allowed;
                switch (why)
                {
                    case FlushReason.Print:
                        allowed = _printedAnything ? Math.Min(_pendingDots, gap) : Math.Min(_pendingDots, _s.MaxLeadingBlankMm * _dpm);
                        break;
                    case FlushReason.CutNoFeed:
                        allowed = Math.Min(_pendingDots, Math.Max(gap, _s.CutterClearanceMm * _dpm));
                        break;
                    default:
                        allowed = Math.Min(_pendingDots, gap);
                        break;
                }

                // Small differences are left alone so correctly formatted receipts stay byte-identical.
                bool reduce = _pendingDots - allowed > Math.Max(1, _s.ToleranceMm * _dpm);
                if (!reduce) allowed = _pendingDots;
                if (!reduce && !_pendingSynthetic)
                {
                    foreach (int k in _pending) Emit(k);
                }
                else
                {
                    foreach (int k in _pending)
                    {
                        var kind = _t[k].Kind;
                        if (kind == TokKind.LF || kind == TokKind.FeedUnits || kind == TokKind.FeedLines) continue;
                        Emit(k);
                    }
                    int units = (int)Math.Round(allowed * _s.EscPosVerticalUnitsPerInch / _dpi);
                    while (units > 0)
                    {
                        int c = Math.Min(255, units);
                        EmitBytes(0x1B, 0x4A, (byte)c);
                        units -= c;
                    }
                    _feedRemovedMm += (_pendingDots - allowed) / _dpm;
                    _r.Changed = true;
                }
                _pending.Clear();
                _pendingDots = 0;
                _pendingSynthetic = false;
            }

            // ---------------------------------------------------------- raster graphics

            private static bool IsRaster(TokKind k) => k == TokKind.RasterGSv0 || k == TokKind.BitImageEsc || k == TokKind.GraphicsStore;

            private static bool IsSeparator(TokKind k) =>
                k == TokKind.LF || k == TokKind.CR || k == TokKind.FeedUnits || k == TokKind.FeedLines ||
                k == TokKind.LineSpacing || k == TokKind.LineSpacingDefault || k == TokKind.GraphicsPrint;

            /// <summary>Processes a run of raster images (and the feeds between them) as one picture. Returns the last token index consumed.</summary>
            private int RasterGroup(int start)
            {
                int end = start;
                for (int k = start; k < _t.Count; k++)
                {
                    var kind = _t[k].Kind;
                    if (IsRaster(kind) || kind == TokKind.GraphicsPrint) end = k;
                    else if (!IsSeparator(kind)) break;
                }
                // ESC * bands are printed by the LF that follows them.
                if (_t[end].Kind == TokKind.BitImageEsc && end + 1 < _t.Count && _t[end + 1].Kind == TokKind.LF) end++;

                FlushLine();

                // Lay the group out on a composite canvas.
                double spacing = _lineSpacing;
                double y = 0;
                int x = 0;
                bool bandOpen = false;
                MonoImage stored = null;
                var placed = new List<(MonoImage img, int x, int y)>();
                int lastSpacingTok = -1;
                bool unsupported = false;
                for (int k = start; k <= end; k++)
                {
                    var t = _t[k];
                    switch (t.Kind)
                    {
                        case TokKind.RasterGSv0:
                            {
                                var img = MonoImage.FromGsV0(_d, t.Offset);
                                placed.Add((img, 0, (int)Math.Round(y)));
                                y += img.H;
                                break;
                            }
                        case TokKind.BitImageEsc:
                            {
                                var img = MonoImage.FromEscStar(_d, t.Offset);
                                placed.Add((img, x, (int)Math.Round(y)));
                                x += img.W;
                                bandOpen = true;
                                break;
                            }
                        case TokKind.GraphicsStore:
                            stored = MonoImage.FromGraphicsStore(_d, t.Offset);
                            if (stored == null) unsupported = true;
                            break;
                        case TokKind.GraphicsPrint:
                            if (stored != null) { placed.Add((stored, 0, (int)Math.Round(y))); y += stored.H; stored = null; }
                            break;
                        case TokKind.LF: y += spacing; x = 0; bandOpen = false; break;
                        case TokKind.FeedUnits: y += UnitsToDots(_d[t.Offset + 2]); x = 0; bandOpen = false; break;
                        case TokKind.FeedLines: y += _d[t.Offset + 2] * spacing; x = 0; bandOpen = false; break;
                        case TokKind.LineSpacing: spacing = UnitsToDots(_d[t.Offset + 2]); lastSpacingTok = k; break;
                        case TokKind.LineSpacingDefault: spacing = _dpi / 6.0; lastSpacingTok = k; break;
                    }
                }
                if (bandOpen) y += spacing;

                int cw = placed.Count == 0 ? 0 : placed.Max(p => p.x + p.img.W);
                int ch = Math.Max((int)Math.Ceiling(y), placed.Count == 0 ? 0 : placed.Max(p => p.y + p.img.H));
                if (unsupported || cw == 0 || ch == 0)
                {
                    FlushPending(FlushReason.Print);
                    for (int k = start; k <= end; k++) { UpdateState(k); Emit(k); }
                    if (unsupported) _r.Findings.Add("Colour/unsupported graphics in the job were forwarded unchanged.");
                    _printedAnything = true;
                    return end;
                }

                var comp = new MonoImage(cw, ch);
                foreach (var p in placed) comp.Blit(p.img, p.x, p.y);

                if (!comp.InkBounds(out int L, out int T, out int R, out int B))
                {
                    // Entirely blank graphics are just paper feed.
                    AddSyntheticFeed(ch);
                    _lineSpacing = spacing;
                    _r.Changed = true;
                    return end;
                }

                int avail = Math.Max(16, ((_printable - _leftMargin) / 8) * 8);
                if (!_edgeReported && R >= cw - 2 && cw >= avail - 8 && cw <= _printable + 8)
                {
                    _edgeReported = true;
                    _r.Findings.Add("UPSTREAM: graphics are printed right up to the edge of the printable width. Anything beyond it was probably " +
                                    "clipped by the printer driver before the job was spooled and cannot be recovered. Enable EMF spooling on the " +
                                    "source queue (Create / repair interception printer) so the full receipt reaches Receipt Guardian.");
                }
                int marginL = (int)Math.Round(_s.MarginLeftMm * _dpm), marginR = (int)Math.Round(_s.MarginRightMm * _dpm);
                int usable = Math.Max(16, avail - marginL - marginR);
                int contentW = R - L + 1;
                double scale = contentW > usable ? (double)usable / contentW : 1.0;
                int newW = (int)Math.Round(contentW * scale);
                int newLeft = _s.Alignment == HorizontalAlignment.Center ? marginL + (usable - newW) / 2 : marginL;

                bool overflow = R >= avail || cw > avail;
                bool excessiveLeft = L > _s.MaxLeftMarginMm * _dpm && Math.Abs(newLeft - L) > _s.ToleranceMm * _dpm;
                int maxGapDots = (int)Math.Round(_s.MaxGapMm * _dpm);
                var rowsOnly = comp.Crop(0, T, cw, B - T + 1);
                var collapsed = rowsOnly.CollapseBlankRows(maxGapDots, out int removedRows);
                bool leadingExcess = T > maxGapDots;

                if (!overflow && !excessiveLeft && removedRows == 0 && !leadingExcess)
                {
                    FlushPending(FlushReason.Print);
                    for (int k = start; k <= end; k++) { UpdateState(k); Emit(k); }
                    _printedAnything = true;
                    return end;
                }

                // Rebuild: crop -> scale -> collapse gaps -> position -> GS v 0.
                var body = comp.Crop(L, T, contentW, B - T + 1).CollapseBlankRows(maxGapDots, out _).Scale(scale);
                var outImg = new MonoImage(Math.Min(avail, ((newLeft + body.W + 7) / 8) * 8), body.H);
                outImg.Blit(body, newLeft, 0);

                AddSyntheticFeed(Math.Min(T, maxGapDots));
                FlushPending(FlushReason.Print);
                Out.AddRange(outImg.ToGsV0());
                if (lastSpacingTok >= 0) Emit(lastSpacingTok);
                _lineSpacing = spacing;
                AddSyntheticFeed(ch - (B + 1));
                _printedAnything = true;

                if (overflow) Change($"graphics {cw / _dpm:0.0} mm wide re-fitted to the {avail / _dpm:0.0} mm printable width" + (scale < 0.999 ? $" ({scale:P0})" : ""));
                else if (excessiveLeft) Change($"graphics left margin {L / _dpm:0.0} mm corrected");
                if (removedRows > 0 || leadingExcess) Change($"{(removedRows + Math.Max(0, T - maxGapDots)) / _dpm:0} mm of blank space inside graphics removed");
                return end;
            }
        }
    }
}
