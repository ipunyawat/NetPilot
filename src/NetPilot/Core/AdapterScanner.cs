using System.ComponentModel;
using Microsoft.Win32;
using NetPilot.Native;

namespace NetPilot.Core;

/// <summary>Enumerates adapters and reads their Wi-Fi state. Never changes anything.</summary>
public sealed class AdapterScanner(WlanClient wlan)
{
    private const string ClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string NetworkKey = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    private const uint IfTypeEthernet = 6, IfTypeWifi = 71, IfTypeLoopback = 24;
    private const uint OperUp = 1, OperNotPresent = 6;
    private const uint MediumBluetooth = 10;

    private readonly Dictionary<Guid, (string Pnp, bool Hidden)> _device = [];
    private readonly Dictionary<Guid, DateTime> _noDriverKey = [];
    private readonly Dictionary<string, int> _bssFrequency = [];

    /// <summary>True when Windows refused Wi-Fi details because location access is off.</summary>
    public bool LocationBlocked { get; private set; }

    public List<AdapterInfo> Scan()
    {
        LocationBlocked = false;
        var ip = IpHelper.GetIpInterfaces().ToLookup(r => r.Index);
        var addresses = IpHelper.GetIPv4Addresses();
        var gateways = IpHelper.GetDefaultRoutes().Where(r => r.Family == IpHelper.AF_INET).Select(r => r.Index).ToHashSet();

        var result = new List<AdapterInfo>();
        foreach (var row in IpHelper.GetInterfaces())
        {
            if (row.Type == IfTypeLoopback || row.Guid == Guid.Empty) continue;
            var candidate = row.Hardware && row.ConnectorPresent && row.Type is (IfTypeEthernet or IfTypeWifi)
                && row.PhysicalMedium != MediumBluetooth && row.OperStatus != OperNotPresent;
            var (pnp, hidden) = candidate ? Device(row.Guid) : ("", true);
            var bus = pnp.Split('\\')[0].ToUpperInvariant();
            var present = !candidate || hidden || IpHelper.IsDevicePresent(pnp);
            var physical = candidate && present && !hidden && bus is not ("BTH" or "ROOT" or "SWD" or "VMBUS" or "");
            var usb = bus == "USB";
            var kind = !physical ? AdapterKind.Other : row.Type switch
            {
                IfTypeWifi => usb ? AdapterKind.WifiUsb : AdapterKind.WifiInternal,
                IfTypeEthernet => usb ? AdapterKind.LanUsb : AdapterKind.Lan,
                _ => AdapterKind.Other
            };
            var state = row.OperStatus switch
            {
                OperUp => LinkState.Connected,
                OperNotPresent => LinkState.NotPresent,
                _ when !present => LinkState.NotPresent,
                _ => LinkState.Disconnected
            };
            var v4 = ip[row.Index].FirstOrDefault(r => r.Family == IpHelper.AF_INET);
            var info = new AdapterInfo
            {
                Id = row.Guid, Index = row.Index, Name = row.Alias, Model = row.Description,
                Kind = kind, IsPhysical = physical, State = state,
                IPv4 = addresses.GetValueOrDefault(row.Index),
                HasGateway = gateways.Contains(row.Index),
                RxBps = Speed(row.RxBps), TxBps = Speed(row.TxBps),
                Metric = v4?.Metric, AutoMetric = ip[row.Index].All(r => r.AutoMetric)
            };
            if (info.IsWifi && physical && state == LinkState.Connected) info = WithWifi(info);
            result.Add(info);
        }
        return [.. result.OrderByDescending(a => a.IsPhysical).ThenBy(a => a.Kind).ThenBy(a => a.Name, StringComparer.CurrentCulture)];
    }

    private static ulong Speed(ulong bps) => bps == ulong.MaxValue ? 0 : bps;

    private AdapterInfo WithWifi(AdapterInfo a)
    {
        try
        {
            if (wlan.GetConnection(a.Id) is not { } c) return a;
            var channel = wlan.GetChannel(a.Id);
            var mhz = Frequency(a.Id, c, channel);
            var rssi = wlan.GetRssi(a.Id) ?? c.Quality / 2 - 100;
            return a with
            {
                RxBps = c.RxKbps * 1000UL, TxBps = c.TxKbps * 1000UL,
                Wifi = new WifiInfo(c.Ssid, WifiText.Band(mhz, channel), WifiText.Channel(mhz) ?? channel,
                    WifiText.Standard(c.PhyType), c.Quality, rssi)
            };
        }
        catch (Win32Exception e)
        {
            if (e.NativeErrorCode == WlanClient.ACCESS_DENIED) LocationBlocked = true;
            else Log.Error($"Wi-Fi query failed on {a.Name}", e);
            // RSSI stays readable without location access
            try
            {
                if (wlan.GetRssi(a.Id) is { } rssi)
                    return a with { Wifi = new WifiInfo("", "", wlan.GetChannel(a.Id), "", Math.Clamp(2 * (rssi + 100), 0, 100), rssi) };
            }
            catch (Win32Exception) { }
            return a;
        }
    }

    /// <summary>The BSS list is only fetched when the access point or channel changes.</summary>
    private int? Frequency(Guid id, WlanConnection c, int? channel)
    {
        var key = $"{id}/{c.Bssid}/{channel}";
        if (_bssFrequency.TryGetValue(key, out var mhz)) return mhz;
        var bss = wlan.GetBssList(id).FirstOrDefault(b => b.Bssid == c.Bssid);
        if (bss is null) return null;
        if (_bssFrequency.Count > 100) _bssFrequency.Clear();
        return _bssFrequency[key] = bss.FrequencyMhz;
    }

    /// <summary>
    /// A card's main interface is the one its driver key names in NetCfgInstanceId. Wi-Fi 7 drivers also register
    /// secondary interfaces on the same PCI device ("Wi-Fi 3", "Wi-Fi 5" on an Intel BE201); those look like real,
    /// disconnected cards in every other respect but have no driver key, so they count as hidden.
    /// </summary>
    private (string Pnp, bool Hidden) Device(Guid id)
    {
        if (_device.TryGetValue(id, out var d)) return d;
        // The key may still be being written for a card that was just plugged in, so keep looking for a minute.
        if (!_noDriverKey.TryGetValue(id, out var since)) _noDriverKey[id] = since = DateTime.UtcNow;
        if (DateTime.UtcNow - since > TimeSpan.FromMinutes(1)) return ("", true);
        using var cls = Registry.LocalMachine.OpenSubKey(ClassKey);
        foreach (var name in cls?.GetSubKeyNames() ?? [])
        {
            if (name.Length != 4) continue; // skips the protected "Properties" key
            using var k = cls!.OpenSubKey(name);
            if (!Guid.TryParse(k?.GetValue("NetCfgInstanceId") as string, out var g) || g != id) continue;
            using var con = Registry.LocalMachine.OpenSubKey($@"{NetworkKey}\{id:B}\Connection");
            var pnp = con?.GetValue("PnPInstanceId") as string ?? k!.GetValue("DeviceInstanceID") as string ?? "";
            var hidden = k!.GetValue("Characteristics") is int ch && (ch & 0x8) != 0; // NCF_HIDDEN
            return _device[id] = (pnp, hidden);
        }
        return ("", true);
    }
}
public static class WifiText
{
    public static string Band(int? mhz, int? channel) => mhz switch
    {
        > 0 and < 3000 => "2.4 GHz",
        >= 5925 => "6 GHz",
        >= 4900 => "5 GHz",
        _ => channel is >= 1 and <= 14 ? "2.4 GHz" : channel is >= 36 ? "5 GHz" : ""
    };

    public static int? Channel(int? mhz) => mhz switch
    {
        2484 => 14,
        >= 2412 and < 2484 => (mhz - 2407) / 5,
        5935 => 2,
        >= 5955 => (mhz - 5950) / 5,
        >= 5000 and < 5925 => (mhz - 5000) / 5,
        _ => null
    };

    public static string Standard(uint phy) => phy switch
    {
        11 => "802.11be", 10 => "802.11ax", 9 => "802.11ad", 8 => "802.11ac", 7 => "802.11n",
        6 => "802.11g", 5 => "802.11b", 4 => "802.11a", _ => ""
    };
}
