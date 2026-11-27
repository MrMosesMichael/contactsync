using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ContactSync.Hosting;

namespace ContactSync.Tray;

/// <summary>Draws the app icon (a contact card) with a coloured status dot, so there are no image assets to keep in sync.</summary>
internal static class TrayIcons
{
    private static readonly Dictionary<StatusLevel, Icon> Cache = [];

    public static Icon App { get; } = Draw(null);

    public static Icon For(StatusLevel level)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(level, out var icon))
                Cache[level] = icon = Draw(level);
            return icon;
        }
    }

    private static Color DotColor(StatusLevel level) => level switch
    {
        StatusLevel.Ok => Color.FromArgb(0x2F, 0xA8, 0x4F),        // green
        StatusLevel.Syncing => Color.FromArgb(0x1E, 0x88, 0xE5),   // blue
        StatusLevel.Attention => Color.FromArgb(0xF5, 0xA6, 0x23), // amber
        StatusLevel.Paused => Color.FromArgb(0x8A, 0x8F, 0x98),    // grey
        _ => Color.FromArgb(0xD9, 0x3B, 0x3B),                     // red
    };

    private static Icon Draw(StatusLevel? level)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Card
            using (var card = RoundedRect(new RectangleF(2, 3, 26, 26), 5))
            using (var fill = new SolidBrush(Color.FromArgb(0x2B, 0x5C, 0xA8)))
                g.FillPath(fill, card);

            // Person
            using (var white = new SolidBrush(Color.White))
            {
                g.FillEllipse(white, 10, 7, 10, 10);
                g.SetClip(new RectangleF(2, 3, 26, 24));
                g.FillEllipse(white, 6, 18, 18, 16);
                g.ResetClip();
            }

            // Status dot
            if (level is { } l)
            {
                using var ring = new SolidBrush(Color.White);
                using var dot = new SolidBrush(DotColor(l));
                g.FillEllipse(ring, 17, 17, 15, 15);
                g.FillEllipse(dot, 19, 19, 11, 11);
            }
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
