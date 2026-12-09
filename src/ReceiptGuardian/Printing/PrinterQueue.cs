using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using ReceiptGuardian.Native;
using ReceiptGuardian.Render;

namespace ReceiptGuardian.Printing
{
    public class QueueInfo
    {
        public string Name, Driver, Port, Datatype, PrintProcessor;
        public uint Attributes, Status, Jobs;
        public byte[] DevMode;
        public bool Paused => (Status & Winspool.PRINTER_STATUS_PAUSED) != 0;
        public bool RawOnly => (Attributes & Winspool.PRINTER_ATTRIBUTE_RAW_ONLY) != 0;
    }

    public class SpoolJob
    {
        public uint Id;
        public string Document, Datatype, User, Driver;
        public uint Status, Size, TotalPages;
        public DateTime Submitted;
        public bool Complete => (Status & (Winspool.JOB_STATUS_SPOOLING | Winspool.JOB_STATUS_DELETING | Winspool.JOB_STATUS_DELETED)) == 0;
    }

    /// <summary>Thin wrappers over the Windows spooler API.</summary>
    public static class PrinterQueue
    {
        public static List<string> InstalledPrinters()
        {
            var list = new List<string>();
            foreach (string p in System.Drawing.Printing.PrinterSettings.InstalledPrinters) list.Add(p);
            return list;
        }

        public static bool Exists(string name) =>
            !string.IsNullOrEmpty(name) && InstalledPrinters().Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));

        private static IntPtr Open(string name, int access)
        {
            var pd = new PRINTER_DEFAULTS { DesiredAccess = access };
            if (!Winspool.OpenPrinter(name, out var h, ref pd))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot open printer '{name}'");
            return h;
        }

        public static QueueInfo GetInfo(string name)
        {
            var h = Open(name, Winspool.PRINTER_ACCESS_USE);
            try
            {
                Winspool.GetPrinter(h, 2, IntPtr.Zero, 0, out int need);
                var buf = Marshal.AllocHGlobal(need);
                try
                {
                    if (!Winspool.GetPrinter(h, 2, buf, need, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    var pi = Marshal.PtrToStructure<PRINTER_INFO_2>(buf);
                    return new QueueInfo
                    {
                        Name = pi.pPrinterName, Driver = pi.pDriverName, Port = pi.pPortName, Datatype = pi.pDatatype,
                        PrintProcessor = pi.pPrintProcessor, Attributes = pi.Attributes, Status = pi.Status, Jobs = pi.cJobs,
                        DevMode = CopyDevMode(pi.pDevMode)
                    };
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Winspool.ClosePrinter(h); }
        }

        internal static byte[] CopyDevMode(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            int size = Marshal.ReadInt16(p, 68) + Marshal.ReadInt16(p, 70);
            if (size <= 0 || size > 65536) return null;
            var b = new byte[size];
            Marshal.Copy(p, b, 0, size);
            return b;
        }

        /// <summary>The printer's default DEVMODE (driver defaults merged with the queue's printing preferences).</summary>
        public static byte[] DefaultDevMode(string name)
        {
            var h = Open(name, Winspool.PRINTER_ACCESS_USE);
            try
            {
                int size = Winspool.DocumentProperties(IntPtr.Zero, h, name, IntPtr.Zero, IntPtr.Zero, 0);
                if (size <= 0) return null;
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (Winspool.DocumentProperties(IntPtr.Zero, h, name, buf, IntPtr.Zero, Winspool.DM_OUT_BUFFER) < 0) return null;
                    var b = new byte[size];
                    Marshal.Copy(buf, b, 0, size);
                    return b;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Winspool.ClosePrinter(h); }
        }

        /// <summary>Reads the printable area of a printer from its driver.</summary>
        public static DestProfile DetectProfile(string name)
        {
            var info = GetInfo(name);
            var dm = DefaultDevMode(name);
            var p = dm == null ? IntPtr.Zero : Marshal.AllocHGlobal(dm.Length);
            try
            {
                if (dm != null) Marshal.Copy(dm, 0, p, dm.Length);
                var ic = Gdi.CreateIC(null, name, null, p);
                if (ic == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot query printer '{name}'");
                try
                {
                    int dpiX = Gdi.GetDeviceCaps(ic, Gdi.LOGPIXELSX), dpiY = Gdi.GetDeviceCaps(ic, Gdi.LOGPIXELSY);
                    return new DestProfile
                    {
                        PrinterName = name,
                        DriverName = info.Driver,
                        PortName = info.Port,
                        DpiX = dpiX,
                        DpiY = dpiY,
                        WidthDots = Gdi.GetDeviceCaps(ic, Gdi.HORZRES),
                        PageHeightDots = Gdi.GetDeviceCaps(ic, Gdi.VERTRES),
                        PhysicalWidthMm = Gdi.GetDeviceCaps(ic, Gdi.PHYSICALWIDTH) * 25.4 / dpiX,
                        PhysicalOffsetXMm = Gdi.GetDeviceCaps(ic, Gdi.PHYSICALOFFSETX) * 25.4 / dpiX,
                        FromDriver = true
                    };
                }
                finally { Gdi.DeleteDC(ic); }
            }
            finally { if (p != IntPtr.Zero) Marshal.FreeHGlobal(p); }
        }

        public static void Pause(string name) => Control(name, Winspool.PRINTER_CONTROL_PAUSE);
        public static void Resume(string name) => Control(name, Winspool.PRINTER_CONTROL_RESUME);

        private static void Control(string name, int cmd)
        {
            var h = Open(name, Winspool.PRINTER_ACCESS_ADMINISTER);
            try
            {
                if (!Winspool.SetPrinter(h, 0, IntPtr.Zero, cmd)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Winspool.ClosePrinter(h); }
        }

        public static List<SpoolJob> Jobs(string name)
        {
            var result = new List<SpoolJob>();
            var h = Open(name, Winspool.PRINTER_ACCESS_USE);
            try
            {
                Winspool.EnumJobs(h, 0, 999, 2, IntPtr.Zero, 0, out int need, out _);
                if (need <= 0) return result;
                var buf = Marshal.AllocHGlobal(need);
                try
                {
                    if (!Winspool.EnumJobs(h, 0, 999, 2, buf, need, out _, out int count)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    int sz = Marshal.SizeOf(typeof(JOB_INFO_2));
                    for (int i = 0; i < count; i++)
                    {
                        var j = Marshal.PtrToStructure<JOB_INFO_2>(buf + i * sz);
                        var st = j.Submitted;
                        DateTime submitted;
                        try { submitted = new DateTime(st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, DateTimeKind.Utc).ToLocalTime(); }
                        catch { submitted = DateTime.Now; }
                        result.Add(new SpoolJob
                        {
                            Id = j.JobId, Document = j.pDocument ?? "", Datatype = j.pDatatype ?? "", User = j.pUserName ?? "",
                            Driver = j.pDriverName ?? "", Status = j.Status, Size = j.Size, TotalPages = j.TotalPages, Submitted = submitted
                        });
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Winspool.ClosePrinter(h); }
            return result.OrderBy(j => j.Id).ToList();
        }

        /// <summary>Reads the complete spool data of a job ("PrinterName,Job N" handle + ReadPrinter).</summary>
        public static byte[] ReadJob(string printer, uint jobId)
        {
            if (!Winspool.OpenPrinterNoDefaults($"{printer},Job {jobId}", out var h, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot open job {jobId} on '{printer}'");
            try
            {
                var ms = new System.IO.MemoryStream();
                var chunk = new byte[256 * 1024];
                while (Winspool.ReadPrinter(h, chunk, chunk.Length, out int read) && read > 0)
                    ms.Write(chunk, 0, read);
                return ms.ToArray();
            }
            finally { Winspool.ClosePrinter(h); }
        }

        public static void SetJobCommand(string printer, uint jobId, int command)
        {
            var h = Open(printer, Winspool.PRINTER_ACCESS_USE);
            try
            {
                if (!Winspool.SetJob(h, jobId, 0, IntPtr.Zero, command)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Winspool.ClosePrinter(h); }
        }

        public static void DeleteJob(string printer, uint jobId) => SetJobCommand(printer, jobId, Winspool.JOB_CONTROL_DELETE);

        /// <summary>Sends bytes to a queue unchanged (RAW bypasses the driver; other datatypes go to the print processor).</summary>
        public static void WriteRaw(string printer, byte[] data, string docName, string datatype = "RAW")
        {
            var h = Open(printer, Winspool.PRINTER_ACCESS_USE);
            try
            {
                var di = new DOC_INFO_1 { pDocName = docName, pDatatype = string.IsNullOrEmpty(datatype) ? "RAW" : datatype };
                int jobId = Winspool.StartDocPrinter(h, 1, ref di);
                if (jobId == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), $"StartDocPrinter failed on '{printer}'");
                GdiOutput.HoldJob?.Invoke((uint)jobId);
                try
                {
                    Winspool.StartPagePrinter(h);
                    int off = 0;
                    while (off < data.Length)
                    {
                        int n = Math.Min(64 * 1024, data.Length - off);
                        var part = new byte[n];
                        Buffer.BlockCopy(data, off, part, 0, n);
                        if (!Winspool.WritePrinter(h, part, n, out int written) || written <= 0)
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "WritePrinter failed");
                        off += written;
                    }
                    Winspool.EndPagePrinter(h);
                }
                finally { Winspool.EndDocPrinter(h); }
            }
            finally { Winspool.ClosePrinter(h); }
        }

        /// <summary>
        /// Creates (or repairs) the interception queue: same driver and port as the destination, EMF spooling enabled,
        /// "start printing after last page is spooled", the destination's preferences copied, and paused.
        /// Requires administrator rights.
        /// </summary>
        public static string CreateOrRepairInterceptQueue(string sourceName, string destName)
        {
            var dest = GetInfo(destName);
            var dm = DefaultDevMode(destName) ?? dest.DevMode;
            var dmPtr = IntPtr.Zero;
            try
            {
                if (dm != null) { dmPtr = Marshal.AllocHGlobal(dm.Length); Marshal.Copy(dm, 0, dmPtr, dm.Length); }
                uint attrs = Winspool.PRINTER_ATTRIBUTE_QUEUED | Winspool.PRINTER_ATTRIBUTE_DO_COMPLETE_FIRST;
                if (!Exists(sourceName))
                {
                    var pi = new PRINTER_INFO_2
                    {
                        pPrinterName = sourceName,
                        pPortName = dest.Port,
                        pDriverName = dest.Driver,
                        pPrintProcessor = "winprint",
                        pDatatype = "NT EMF 1.008",
                        pComment = $"Receipt Guardian - corrects receipts, then prints them on '{destName}'.",
                        pDevMode = dmPtr,
                        Attributes = attrs
                    };
                    var h = Winspool.AddPrinter(null, 2, ref pi);
                    if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not create printer '{sourceName}'");
                    Winspool.ClosePrinter(h);
                }
                else
                {
                    var h = Open(sourceName, Winspool.PRINTER_ALL_ACCESS);
                    try
                    {
                        Winspool.GetPrinter(h, 2, IntPtr.Zero, 0, out int need);
                        var buf = Marshal.AllocHGlobal(need);
                        try
                        {
                            if (!Winspool.GetPrinter(h, 2, buf, need, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
                            var pi = Marshal.PtrToStructure<PRINTER_INFO_2>(buf);
                            pi.Attributes = (pi.Attributes & ~Winspool.PRINTER_ATTRIBUTE_RAW_ONLY) | attrs;
                            pi.pDatatype = "NT EMF 1.008";
                            pi.pPrintProcessor = "winprint";
                            pi.pSecurityDescriptor = IntPtr.Zero;
                            var outBuf = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(PRINTER_INFO_2)));
                            try
                            {
                                Marshal.StructureToPtr(pi, outBuf, false);
                                if (!Winspool.SetPrinter(h, 2, outBuf, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not update '{sourceName}'");
                            }
                            finally { Marshal.DestroyStructure<PRINTER_INFO_2>(outBuf); Marshal.FreeHGlobal(outBuf); }
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                    finally { Winspool.ClosePrinter(h); }
                }
                Pause(sourceName);
                var check = GetInfo(sourceName);
                return $"'{sourceName}' ready: driver {check.Driver}, port {check.Port}, datatype {check.Datatype}, " +
                       $"{(check.RawOnly ? "RAW only (driver refuses EMF spooling - ESC/POS correction will be used)" : "EMF spooling enabled")}, " +
                       $"{(check.Paused ? "held for Receipt Guardian" : "NOT paused")}.";
            }
            finally { if (dmPtr != IntPtr.Zero) Marshal.FreeHGlobal(dmPtr); }
        }

        public static string DefaultPrinter()
        {
            var sb = new System.Text.StringBuilder(260);
            int n = sb.Capacity;
            return Winspool.GetDefaultPrinter(sb, ref n) ? sb.ToString() : "";
        }
    }
}
