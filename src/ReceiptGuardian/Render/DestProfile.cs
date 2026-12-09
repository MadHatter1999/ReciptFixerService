using System;

namespace ReceiptGuardian.Render
{
    /// <summary>Geometry of the destination printer: printable width/height in dots and resolution.</summary>
    public class DestProfile
    {
        public string PrinterName = "";
        public string DriverName = "";
        public string PortName = "";
        public int WidthDots;          // printable width (HORZRES)
        public int PageHeightDots;     // printable page height (VERTRES); 0 = continuous (raster output)
        public int DpiX, DpiY;
        public double PhysicalWidthMm;
        public double PhysicalOffsetXMm;
        public bool FromDriver;        // false = manual/fallback values

        public double WidthMm => WidthDots * 25.4 / DpiX;
        public double PageHeightMm => PageHeightDots <= 0 ? 0 : PageHeightDots * 25.4 / DpiY;
        public double DotsPerMmX => DpiX / 25.4;
        public double DotsPerMmY => DpiY / 25.4;

        public static DestProfile Manual(double widthMm, int dpi) => new DestProfile
        {
            WidthDots = (int)Math.Round(widthMm * dpi / 25.4),
            DpiX = dpi,
            DpiY = dpi,
            PhysicalWidthMm = widthMm + 8,
            PhysicalOffsetXMm = 4,
            FromDriver = false
        };

        public override string ToString() =>
            $"{WidthMm:0.0} mm printable ({WidthDots} dots @ {DpiX} dpi){(FromDriver ? " from driver" : " (manual)")}";
    }
}
