using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace ReceiptGuardian.UI
{
    /// <summary>printer.ico, embedded in the exe.</summary>
    internal static class AppIcon
    {
        private static Icon _icon;

        public static Icon Main
        {
            get
            {
                if (_icon != null) return _icon;
                using (var s = typeof(AppIcon).Assembly.GetManifestResourceStream("printer.ico"))
                    _icon = s != null ? new Icon(s) : SystemIcons.Application;
                return _icon;
            }
        }

        /// <summary>Tray-sized icon; greyed out when the service is not running.</summary>
        public static Icon Tray(bool active)
        {
            var size = SystemInformation.SmallIconSize;
            using (var src = new Icon(Main, size))
            {
                if (active) return (Icon)src.Clone();
                using (var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    using (var ia = new ImageAttributes())
                    {
                        // Greyscale at 45% opacity.
                        ia.SetColorMatrix(new ColorMatrix(new[]
                        {
                            new[] { .30f, .30f, .30f, 0, 0 },
                            new[] { .59f, .59f, .59f, 0, 0 },
                            new[] { .11f, .11f, .11f, 0, 0 },
                            new[] { 0f, 0, 0, .45f, 0 },
                            new[] { 0f, 0, 0, 0, 1 }
                        }));
                        using (var full = src.ToBitmap())
                            g.DrawImage(full, new Rectangle(0, 0, size.Width, size.Height), 0, 0, full.Width, full.Height, GraphicsUnit.Pixel, ia);
                    }
                    var h = bmp.GetHicon();
                    var icon = (Icon)Icon.FromHandle(h).Clone();
                    Native.User.DestroyIcon(h);
                    return icon;
                }
            }
        }
    }
}
