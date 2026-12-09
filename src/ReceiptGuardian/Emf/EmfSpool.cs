using System;
using System.Collections.Generic;
using System.Text;

namespace ReceiptGuardian.Emf
{
    /// <summary>A GDI print job as stored by the Windows spooler ("NT EMF 1.00x" datatype, [MS-EMFSPOOL]).</summary>
    public class SpoolDocument
    {
        public string DocumentName = "";
        public readonly List<byte[]> Pages = new List<byte[]>();
        public byte[] DevMode;           // DEVMODEW the application printed with (may be null)
        public int EmbeddedFontRecords;  // fonts shipped with the job (only matters for remote spooling)

        public int Copies
        {
            get
            {
                if (DevMode == null || DevMode.Length < 88) return 1;
                const int DM_COPIES = 0x100;
                int fields = BitConverter.ToInt32(DevMode, 72);
                if ((fields & DM_COPIES) == 0) return 1;
                int c = BitConverter.ToInt16(DevMode, 86);
                return c < 1 ? 1 : Math.Min(c, 20);
            }
        }
    }

    public static class EmfSpool
    {
        private const uint EMRI_METAFILE = 1, EMRI_ENGINE_FONT = 2, EMRI_DEVMODE = 3, EMRI_TYPE1_FONT = 4,
            EMRI_FORM_METAFILE = 9, EMRI_BW_METAFILE = 10, EMRI_BW_FORM_METAFILE = 11, EMRI_METAFILE_DATA = 12,
            EMRI_SUBSET_FONT = 7, EMRI_DELTA_FONT = 8, EMRI_ENGINE_FONT_EXT = 15, EMRI_TYPE1_FONT_EXT = 16,
            EMRI_SUBSET_FONT_EXT = 18, EMRI_DELTA_FONT_EXT = 19, EMRI_EMBED_FONT_EXT = 21;

        public static bool IsEmfSpool(byte[] d) => d != null && d.Length >= 16 && BitConverter.ToUInt32(d, 0) == 0x00010000;

        public static bool IsPlainEmf(byte[] d) =>
            d != null && d.Length >= 88 && BitConverter.ToUInt32(d, 0) == 1 && BitConverter.ToUInt32(d, 40) == 0x464D4520;

        public static SpoolDocument Parse(byte[] d)
        {
            var doc = new SpoolDocument();
            if (IsPlainEmf(d))
            {
                doc.Pages.Add(d);
                return doc;
            }
            if (!IsEmfSpool(d)) throw new FormatException("Not an EMF spool file.");

            uint hdrSize = BitConverter.ToUInt32(d, 4);
            uint docNameOff = BitConverter.ToUInt32(d, 8);
            if (docNameOff > 0 && docNameOff < hdrSize && docNameOff < d.Length) doc.DocumentName = ReadWz(d, (int)docNameOff, (int)hdrSize);

            long pos = hdrSize;
            while (pos + 8 <= d.Length)
            {
                if (!LooksLikeRecord(d, pos))
                {
                    long a = (pos + 3) & ~3L;
                    if (a != pos && a + 8 <= d.Length && LooksLikeRecord(d, a)) pos = a;
                }
                uint id = BitConverter.ToUInt32(d, (int)pos);
                uint size = BitConverter.ToUInt32(d, (int)pos + 4);
                long data = pos + 8;
                if (id == 0 || id > 64 || data + size > d.Length) break; // corrupt or end padding

                switch (id)
                {
                    case EMRI_METAFILE:
                    case EMRI_METAFILE_DATA:
                    case EMRI_FORM_METAFILE:
                    case EMRI_BW_METAFILE:
                    case EMRI_BW_FORM_METAFILE:
                        var emf = SliceEmf(d, (int)data, (int)size);
                        if (emf != null) doc.Pages.Add(emf);
                        break;
                    case EMRI_DEVMODE:
                        doc.DevMode = new byte[size];
                        Buffer.BlockCopy(d, (int)data, doc.DevMode, 0, (int)size);
                        break;
                    case EMRI_ENGINE_FONT: case EMRI_TYPE1_FONT: case EMRI_SUBSET_FONT: case EMRI_DELTA_FONT:
                    case EMRI_ENGINE_FONT_EXT: case EMRI_TYPE1_FONT_EXT: case EMRI_SUBSET_FONT_EXT: case EMRI_DELTA_FONT_EXT:
                    case EMRI_EMBED_FONT_EXT:
                        doc.EmbeddedFontRecords++;
                        break;
                }

                long next = data + size;
                // Records are normally DWORD aligned; tolerate writers that do not pad.
                long aligned = (next + 3) & ~3L;
                if (aligned != next && aligned + 8 <= d.Length && LooksLikeRecord(d, aligned)) next = aligned;
                pos = next;
            }
            return doc;
        }

        private static bool LooksLikeRecord(byte[] d, long p)
        {
            uint id = BitConverter.ToUInt32(d, (int)p);
            uint size = BitConverter.ToUInt32(d, (int)p + 4);
            return id >= 1 && id <= 32 && p + 8 + size <= d.Length;
        }

        private static byte[] SliceEmf(byte[] d, int off, int size)
        {
            if (size < 88 || BitConverter.ToUInt32(d, off) != 1 || BitConverter.ToUInt32(d, off + 40) != 0x464D4520) return null;
            int nBytes = (int)BitConverter.ToUInt32(d, off + 48);
            if (nBytes <= 0 || nBytes > size) nBytes = size;
            var emf = new byte[nBytes];
            Buffer.BlockCopy(d, off, emf, 0, nBytes);
            return emf;
        }

        private static string ReadWz(byte[] d, int off, int limit)
        {
            var sb = new StringBuilder();
            for (int i = off; i + 1 < Math.Min(limit, d.Length); i += 2)
            {
                char c = (char)BitConverter.ToUInt16(d, i);
                if (c == 0) break;
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Wraps EMF pages in a minimal spool container (used for saved jobs and tests).</summary>
        public static byte[] Build(string docName, IList<byte[]> pages, byte[] devMode = null)
        {
            var name = Encoding.Unicode.GetBytes((docName ?? "") + "\0");
            int hdr = 16 + name.Length;
            hdr = (hdr + 3) & ~3;
            var list = new List<byte>();
            list.AddRange(BitConverter.GetBytes(0x00010000u));
            list.AddRange(BitConverter.GetBytes((uint)hdr));
            list.AddRange(BitConverter.GetBytes(16u));
            list.AddRange(BitConverter.GetBytes(0u));
            list.AddRange(name);
            while (list.Count < hdr) list.Add(0);
            if (devMode != null) AddRec(list, EMRI_DEVMODE, devMode);
            foreach (var p in pages) AddRec(list, EMRI_METAFILE_DATA, p);
            return list.ToArray();
        }

        private static void AddRec(List<byte> list, uint id, byte[] data)
        {
            int padded = (data.Length + 3) & ~3;
            list.AddRange(BitConverter.GetBytes(id));
            list.AddRange(BitConverter.GetBytes((uint)padded));
            list.AddRange(data);
            for (int i = data.Length; i < padded; i++) list.Add(0);
        }
    }
}
