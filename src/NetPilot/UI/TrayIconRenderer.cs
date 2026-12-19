using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using NetPilot.Core;

namespace NetPilot.UI;

/// <summary>Draws the tray glyph: a blue navigation arrow, unlike Windows' own Wi-Fi fan, above a strip with 1-4 lit
/// segments for Wi-Fi (plus a small stick for USB) or a solid line for LAN. Grey with a red cross when nothing is connected.</summary>
public static class TrayIconRenderer
{
    private const string ThemeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static readonly Dictionary<string, Icon> Cache = [];

    public static Icon For(AdapterInfo? active)
    {
        var light = Registry.GetValue(ThemeKey, "SystemUsesLightTheme", 0) is 1;
        var kind = active is null ? "none" : active.IsLan ? "lan" : active.Kind == AdapterKind.WifiUsb ? "usb" : "wifi";
        var bars = active?.Wifi?.Rssi switch { null => 0, >= -55 => 4, >= -65 => 3, >= -74 => 2, _ => 1 };
        var key = $"{kind}{bars}{light}";
        return Cache.TryGetValue(key, out var icon) ? icon
            : Cache[key] = Draw(kind, bars, light);
    }

    private static Icon Draw(string kind, int bars, bool light)
    {
        var text = light ? Color.FromArgb(30, 30, 30) : Color.White;
        var blue = light ? Color.FromArgb(0, 95, 190) : Color.FromArgb(76, 176, 255);
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var on = new SolidBrush(text);
            using var off = new SolidBrush(Color.FromArgb(90, text));
            using var arrow = new SolidBrush(kind == "none" ? Color.FromArgb(140, text) : blue);
            g.FillPolygon(arrow, new PointF[] { new(15, 0), new(26, 24), new(15, 18.5f), new(4, 24) });
            // Even coordinates only: at 100% scaling Windows shrinks this to 16 x 16, and the strip stays sharp.
            switch (kind)
            {
                case "wifi" or "usb":
                    for (var i = 0; i < 4; i++) g.FillRectangle(i < bars ? on : off, i * 8, 26, 6, 6);
                    if (kind == "usb") g.FillRectangle(on, 24, 0, 6, 10);
                    break;
                case "lan":
                    g.FillRectangle(on, 0, 26, 30, 6);
                    break;
                default:
                    using (var cross = new Pen(Color.FromArgb(232, 60, 60), 4))
                    {
                        g.DrawLine(cross, 21, 21, 30, 30);
                        g.DrawLine(cross, 30, 21, 21, 30);
                    }
                    break;
            }
        }
        // FromHandle does not own the handle; the few cached icons live as long as the process.
        return Icon.FromHandle(bmp.GetHicon());
    }
}
