using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using NetPilot.Core;

namespace NetPilot.UI;

/// <summary>Draws the tray glyph: a Wi-Fi fan with 1-4 lit bars (plus a small stick for USB), a LAN monitor,
/// or a dimmed circle with a cross when nothing is connected.</summary>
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
            : Cache[key] = Draw(kind, bars, light ? Color.FromArgb(30, 30, 30) : Color.White);
    }

    private static Icon Draw(string kind, int bars, Color color)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var dim = Color.FromArgb(80, color);
            using var on = new Pen(color, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var off = new Pen(dim, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var fill = new SolidBrush(color);
            using var dimFill = new SolidBrush(dim);
            switch (kind)
            {
                case "wifi" or "usb":
                    g.FillEllipse(bars >= 1 ? fill : dimFill, 13, 23, 6, 6);
                    for (var i = 1; i <= 3; i++)
                    {
                        var r = 3 + i * 6;
                        g.DrawArc(bars > i ? on : off, 16 - r, 26 - r, 2 * r, 2 * r, 225, 90);
                    }
                    if (kind == "usb") g.FillRectangle(fill, 25, 22, 6, 9);
                    break;
                case "lan":
                    g.DrawRectangle(on, 5, 4, 22, 16);
                    g.DrawLine(on, 16, 20, 16, 28);
                    g.DrawLine(on, 9, 28, 23, 28);
                    break;
                default:
                    g.DrawEllipse(off, 3, 3, 25, 25);
                    g.DrawLine(on, 11, 11, 20, 20);
                    g.DrawLine(on, 20, 11, 11, 20);
                    break;
            }
        }
        // FromHandle does not own the handle; the few cached icons live as long as the process.
        return Icon.FromHandle(bmp.GetHicon());
    }
}
