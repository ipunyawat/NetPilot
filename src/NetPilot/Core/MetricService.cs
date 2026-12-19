using System.ComponentModel;
using Microsoft.Win32;
using NetPilot.Native;

namespace NetPilot.Core;

/// <summary>The only place that changes system state: interface metrics. Adapters are never disabled.</summary>
public static class MetricService
{
    /// <summary>Gives the target the low metric and every other physical adapter the high one, for IPv4 and IPv6.
    /// Only writes values that differ. Returns true if anything changed.</summary>
    public static bool Apply(IReadOnlyList<AdapterInfo> adapters, Guid target, Settings s)
    {
        var physical = adapters.Where(a => a.IsPhysical).ToDictionary(a => a.Index);
        if (physical.Values.All(a => a.Id != target)) return false;

        var routes = IpHelper.GetDefaultRoutes();
        var changed = false;
        foreach (var row in IpHelper.GetIpInterfaces())
        {
            if (!physical.TryGetValue(row.Index, out var a)) continue;
            var want = a.Id == target ? s.PreferredMetric
                : OtherMetric(s, RouteMetric(routes, row.Family, physical.Values.First(x => x.Id == target).Index),
                    RouteMetric(routes, row.Family, row.Index));
            if (!row.AutoMetric && row.Metric == want) continue;
            try
            {
                if (!IpHelper.SetMetric(row.Index, row.Family, want)) continue;
                changed = true;
                if (s.TouchedAdapters.Add(a.Id)) s.Save();
                Log.Info($"Metric {a.Name} {Family(row.Family)}: {(row.AutoMetric ? "auto" : "")}{row.Metric} -> {want}");
            }
            catch (Win32Exception e) { Log.Error($"Setting metric on {a.Name} {Family(row.Family)} failed", e); }
        }
        return changed;
    }

    /// <summary>Windows compares route metric + interface metric. If the target's own gateway route carries a
    /// high route metric (static gateways often do), the others are raised enough that the target still wins.</summary>
    public static uint OtherMetric(Settings s, uint? targetRoute, uint? otherRoute)
    {
        if (targetRoute is not { } t || otherRoute is not { } o) return s.OtherMetric;
        var needed = (long)s.PreferredMetric + t - o + 10;
        return (uint)Math.Max(s.OtherMetric, needed);
    }

    private static uint? RouteMetric(List<DefaultRoute> routes, ushort family, uint index) =>
        routes.Where(r => r.Family == family && r.Index == index).Select(r => (uint?)r.RouteMetric).Min();

    /// <summary>Turns automatic metric back on for every physical adapter and everything NetPilot ever touched.</summary>
    /// <returns>false if at least one adapter could not be restored.</returns>
    public static bool Reset(Settings s)
    {
        var ok = true;
        var interfaces = IpHelper.GetInterfaces().DistinctBy(i => i.Index).ToDictionary(i => i.Index);
        using var wlan = new WlanClient();
        var physical = new AdapterScanner(wlan).Scan().Where(a => a.IsPhysical).Select(a => a.Id).ToHashSet();
        foreach (var row in IpHelper.GetIpInterfaces())
        {
            if (row.AutoMetric || !interfaces.TryGetValue(row.Index, out var i)) continue;
            if (!physical.Contains(i.Guid) && !s.TouchedAdapters.Contains(i.Guid)) continue;
            try
            {
                IpHelper.SetMetric(row.Index, row.Family, null);
                Log.Info($"Metric {i.Alias} {Family(row.Family)}: {row.Metric} -> auto");
            }
            catch (Win32Exception e) { ok = false; Log.Error($"Reset metric on {i.Alias} failed", e); }
        }
        // Adapters that are unplugged right now have no live interface; clear their stored value instead.
        foreach (var id in s.TouchedAdapters)
            foreach (var proto in new[] { "Tcpip", "Tcpip6" })
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{proto}\Parameters\Interfaces\{id:B}", true);
                if (interfaces.Values.All(i => i.Guid != id)) k?.DeleteValue("InterfaceMetric", false);
            }
        if (ok) s.TouchedAdapters.Clear();
        return ok;
    }

    private static string Family(ushort f) => f == IpHelper.AF_INET ? "IPv4" : "IPv6";
}
