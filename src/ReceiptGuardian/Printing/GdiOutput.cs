using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using ReceiptGuardian.Core;
using ReceiptGuardian.Native;
using ReceiptGuardian.Render;

namespace ReceiptGuardian.Printing
{
    /// <summary>Prints a (corrected) EMF job through the destination's own Windows driver.</summary>
    public static class GdiOutput
    {
        /// <summary>Test hook: when set, every output job is paused immediately after StartDoc so it never reaches paper.</summary>
        internal static Action<uint> HoldJob;

        public static int Print(EmfJobAnalysis job, Settings s, string printer, string docName)
        {
            var dm = PrinterQueue.DefaultDevMode(printer);
            var dmPtr = IntPtr.Zero;
            var hdc = IntPtr.Zero;
            try
            {
                if (dm != null) { dmPtr = Marshal.AllocHGlobal(dm.Length); Marshal.Copy(dm, 0, dmPtr, dm.Length); }
                hdc = Gdi.CreateDC(null, printer, null, dmPtr);
                if (hdc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot open printer '{printer}' for drawing");

                int dpiX = Gdi.GetDeviceCaps(hdc, Gdi.LOGPIXELSX), dpiY = Gdi.GetDeviceCaps(hdc, Gdi.LOGPIXELSY);
                int width = Gdi.GetDeviceCaps(hdc, Gdi.HORZRES), height = Gdi.GetDeviceCaps(hdc, Gdi.VERTRES);
                double dpmX = dpiX / 25.4, dpmY = dpiY / 25.4;
                var pages = EmfCorrector.Paginate(job, height / dpmY);

                var di = new DOCINFO { cbSize = Marshal.SizeOf(typeof(DOCINFO)), lpszDocName = docName };
                int jobId = Gdi.StartDoc(hdc, ref di);
                if (jobId <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "StartDoc failed");
                HoldJob?.Invoke((uint)jobId);
                bool ok = false;
                try
                {
                    using (var set = new EmfCorrector.RenderSet(job, s))
                    {
                        foreach (var (top, bottom) in pages)
                        {
                            if (Gdi.StartPage(hdc) <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "StartPage failed");
                            EmfCorrector.RenderPage(hdc, job, set, dpmX, dpmY, top, bottom, width);
                            if (Gdi.EndPage(hdc) <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "EndPage failed");
                        }
                    }
                    ok = true;
                }
                finally
                {
                    if (ok) Gdi.EndDoc(hdc); else Gdi.AbortDoc(hdc);
                }
                return pages.Count;
            }
            finally
            {
                if (hdc != IntPtr.Zero) Gdi.DeleteDC(hdc);
                if (dmPtr != IntPtr.Zero) Marshal.FreeHGlobal(dmPtr);
            }
        }
    }
}
