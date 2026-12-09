using System;
using System.IO;
using System.Xml.Serialization;

namespace ReceiptGuardian.Core
{
    public enum OutputMode
    {
        /// <summary>Replay the corrected job through the destination's Windows driver (keeps the driver's cut/drawer/font behaviour).</summary>
        WindowsDriver,
        /// <summary>Render the corrected job to a bitmap and send it as ESC/POS raster (exact control over width and paper feed).</summary>
        EscPosRaster
    }

    public enum HorizontalAlignment { Center, Left }

    /// <summary>All user-adjustable settings. Stored as XML in %ProgramData%\ReceiptGuardian\settings.xml.</summary>
    public class Settings
    {
        public bool Enabled { get; set; } = true;

        /// <summary>The queue CounterPoint prints to. Receipt Guardian holds it paused and drains it.</summary>
        public string SourcePrinter { get; set; } = "Receipt Guardian";

        /// <summary>The real receipt printer queue.</summary>
        public string DestinationPrinter { get; set; } = "";

        public OutputMode OutputMode { get; set; } = OutputMode.WindowsDriver;

        /// <summary>Read the printable width from the destination driver. When off (or no driver is reachable) the manual values below are used.</summary>
        public bool AutoDetectWidth { get; set; } = true;
        public double ManualPrintableWidthMm { get; set; } = 72.25; // 512 dots @ 180 dpi (Epson TM-T88 on 80 mm paper)
        public int ManualDpi { get; set; } = 180;

        public double MarginLeftMm { get; set; } = 1.0;
        public double MarginRightMm { get; set; } = 1.0;
        public double MarginTopMm { get; set; } = 1.0;
        public double MarginBottomMm { get; set; } = 3.0;

        public HorizontalAlignment Alignment { get; set; } = HorizontalAlignment.Center;

        /// <summary>Blank gaps up to this height are treated as intentional section spacing and kept. Larger gaps are reduced to this.</summary>
        public double MaxGapMm { get; set; } = 8.0;

        /// <summary>A left margin above this is considered excessive and the receipt is re-aligned.</summary>
        public double MaxLeftMarginMm { get; set; } = 4.0;

        /// <summary>A blank area at the top of the receipt above this is considered excessive.</summary>
        public double MaxLeadingBlankMm { get; set; } = 5.0;

        /// <summary>Changes smaller than this are ignored, so correctly formatted receipts pass through unchanged.</summary>
        public double ToleranceMm { get; set; } = 1.5;

        /// <summary>Below this shrink factor a warning is logged (text may become small); the receipt is still fitted, never cut off.</summary>
        public double WarnScaleBelow { get; set; } = 0.80;

        /// <summary>TrueType face used for printer-resident fonts (e.g. Epson FontA11) when a receipt has to be scaled.</summary>
        public string DeviceFontSubstitute { get; set; } = "Consolas";

        /// <summary>0-255 luminance; darker pixels count as printed content.</summary>
        public int InkThreshold { get; set; } = 170;

        // ESC/POS specifics
        public int EscPosVerticalUnitsPerInch { get; set; } = 360;
        public int EscPosMaxBlankLines { get; set; } = 2;
        public bool RasterCutPaper { get; set; } = true;
        public bool RasterOpenDrawer { get; set; } = false;
        /// <summary>Minimum feed (mm) kept before a cut command that does not feed by itself, so the last line clears the cutter.</summary>
        public double CutterClearanceMm { get; set; } = 18.0;

        /// <summary>Resume the source queue when the service stops, so receipts still print (uncorrected) if Receipt Guardian is not running.</summary>
        public bool ResumeSourceOnStop { get; set; } = true;

        public int KeepJobHistory { get; set; } = 25;

        // ---------------------------------------------------------------

        public static string DataDir
        {
            get
            {
                var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReceiptGuardian");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string SettingsPath => Path.Combine(DataDir, "settings.xml");
        public static string JobsDir { get { var d = Path.Combine(DataDir, "jobs"); Directory.CreateDirectory(d); return d; } }
        public static string LogDir { get { var d = Path.Combine(DataDir, "logs"); Directory.CreateDirectory(d); return d; } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    using (var fs = File.OpenRead(SettingsPath))
                        return (Settings)new XmlSerializer(typeof(Settings)).Deserialize(fs);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Settings could not be read, defaults used: " + ex.Message);
            }
            return new Settings();
        }

        public void Save()
        {
            var tmp = SettingsPath + ".tmp";
            using (var fs = File.Create(tmp))
                new XmlSerializer(typeof(Settings)).Serialize(fs, this);
            if (File.Exists(SettingsPath)) File.Replace(tmp, SettingsPath, null);
            else File.Move(tmp, SettingsPath);
        }

        public Settings Clone()
        {
            using (var ms = new MemoryStream())
            {
                var xs = new XmlSerializer(typeof(Settings));
                xs.Serialize(ms, this);
                ms.Position = 0;
                return (Settings)xs.Deserialize(ms);
            }
        }
    }
}
