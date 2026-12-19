using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace NetPilot.Native;

public sealed record IfRow(
    ulong Luid, uint Index, Guid Guid, string Alias, string Description,
    uint Type, uint PhysicalMedium, byte Flags, uint OperStatus, uint MediaConnectState,
    ulong TxBps, ulong RxBps)
{
    public bool Hardware => (Flags & 0x01) != 0;
    public bool Filter => (Flags & 0x02) != 0;
    public bool ConnectorPresent => (Flags & 0x04) != 0;
}

public sealed record IpIfRow(ushort Family, uint Index, bool AutoMetric, uint Metric, bool Connected);
public sealed record DefaultRoute(ushort Family, uint Index, uint RouteMetric);

/// <summary>
/// IP Helper API (iphlpapi.dll). Rows are read from raw buffers at the x64 offsets in netioapi.h,
/// so only the fields needed are touched.
/// </summary>
public static unsafe class IpHelper
{
    public const ushort AF_INET = 2, AF_INET6 = 23;
    private const int ERROR_NOT_FOUND = 1168;
    private const int IfRowSize = 1352, IpIfRowSize = 168, RouteRowSize = 104, UnicastRowSize = 80;

    [DllImport("iphlpapi.dll")] private static extern int GetIfTable2(out byte* table);
    [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(byte* table);
    [DllImport("iphlpapi.dll")] private static extern int GetIpInterfaceTable(ushort family, out byte* table);
    [DllImport("iphlpapi.dll")] private static extern int GetIpInterfaceEntry(byte* row);
    [DllImport("iphlpapi.dll")] private static extern int SetIpInterfaceEntry(byte* row);
    [DllImport("iphlpapi.dll")] private static extern int GetIpForwardTable2(ushort family, out byte* table);
    [DllImport("iphlpapi.dll")] private static extern int GetUnicastIpAddressTable(ushort family, out byte* table);
    [DllImport("iphlpapi.dll")] private static extern int GetBestInterfaceEx(byte* sockaddr, out uint index);

    public delegate void ChangeCallback(IntPtr context, IntPtr row, int type);
    [DllImport("iphlpapi.dll")] private static extern int NotifyIpInterfaceChange(ushort family, ChangeCallback cb, IntPtr ctx, byte initial, out IntPtr handle);
    [DllImport("iphlpapi.dll")] private static extern int NotifyRouteChange2(ushort family, ChangeCallback cb, IntPtr ctx, byte initial, out IntPtr handle);
    [DllImport("iphlpapi.dll")] private static extern int CancelMibChangeNotify2(IntPtr handle);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);

    /// <summary>False for a device Windows remembers but that is not plugged in. The interface table alone is not
    /// enough: some unplugged USB adapters stay listed there as merely "down".</summary>
    public static bool IsDevicePresent(string instanceId) => CM_Locate_DevNodeW(out _, instanceId, 0) == 0;

    private static void Check(int err) { if (err != 0) throw new Win32Exception(err); }

    public static List<IfRow> GetInterfaces()
    {
        Check(GetIfTable2(out var t));
        try
        {
            var n = *(int*)t;
            var list = new List<IfRow>();
            for (var i = 0; i < n; i++)
            {
                var r = t + 8 + (long)i * IfRowSize;
                var flags = r[1152];
                if ((flags & 0x02) != 0) continue; // NDIS filter pseudo-interface
                list.Add(new IfRow(
                    *(ulong*)r, *(uint*)(r + 8), *(Guid*)(r + 12),
                    new string((char*)(r + 28)), new string((char*)(r + 542)),
                    *(uint*)(r + 1128), *(uint*)(r + 1140), flags,
                    *(uint*)(r + 1156), *(uint*)(r + 1164),
                    *(ulong*)(r + 1192), *(ulong*)(r + 1200)));
            }
            return list;
        }
        finally { FreeMibTable(t); }
    }

    public static List<IpIfRow> GetIpInterfaces()
    {
        var list = new List<IpIfRow>();
        Check(GetIpInterfaceTable(0, out var t));
        try
        {
            var n = *(int*)t;
            for (var i = 0; i < n; i++)
            {
                var r = t + 8 + (long)i * IpIfRowSize;
                list.Add(new IpIfRow(*(ushort*)r, *(uint*)(r + 16), r[44] != 0, *(uint*)(r + 148), r[156] != 0));
            }
        }
        finally { FreeMibTable(t); }
        return list;
    }

    /// <summary>Sets a fixed metric, or automatic metric when <paramref name="metric"/> is null.
    /// Returns false when the protocol is not bound to that interface.</summary>
    public static bool SetMetric(uint index, ushort family, uint? metric)
    {
        var r = stackalloc byte[IpIfRowSize];
        new Span<byte>(r, IpIfRowSize).Clear();
        *(ushort*)r = family;
        *(uint*)(r + 16) = index;
        var err = GetIpInterfaceEntry(r);
        if (err == ERROR_NOT_FOUND) return false;
        Check(err);
        r[44] = metric is null ? (byte)1 : (byte)0;
        if (metric is { } m) *(uint*)(r + 148) = m;
        *(uint*)(r + 144) = 0; // SitePrefixLength must be 0, otherwise Set fails for IPv4
        Check(SetIpInterfaceEntry(r));
        return true;
    }

    public static List<DefaultRoute> GetDefaultRoutes()
    {
        var list = new List<DefaultRoute>();
        Check(GetIpForwardTable2(0, out var t));
        try
        {
            var n = *(int*)t;
            for (var i = 0; i < n; i++)
            {
                var r = t + 8 + (long)i * RouteRowSize;
                if (r[40] != 0 || r[92] != 0) continue; // prefix length 0, not loopback
                list.Add(new DefaultRoute(*(ushort*)(r + 12), *(uint*)(r + 8), *(uint*)(r + 84)));
            }
        }
        finally { FreeMibTable(t); }
        return list;
    }

    /// <summary>Preferred IPv4 address per interface index (link-local 169.254/16 skipped).</summary>
    public static Dictionary<uint, IPAddress> GetIPv4Addresses()
    {
        var map = new Dictionary<uint, IPAddress>();
        Check(GetUnicastIpAddressTable(AF_INET, out var t));
        try
        {
            var n = *(int*)t;
            for (var i = 0; i < n; i++)
            {
                var r = t + 8 + (long)i * UnicastRowSize;
                if (r[4] == 169 && r[5] == 254) continue;
                if (*(int*)(r + 64) != 4) continue; // IpDadStatePreferred
                map.TryAdd(*(uint*)(r + 40), new IPAddress(new ReadOnlySpan<byte>(r + 4, 4)));
            }
        }
        finally { FreeMibTable(t); }
        return map;
    }

    /// <summary>The interface Windows would use right now for a new connection to <paramref name="dest"/>.</summary>
    public static uint? GetBestInterface(IPAddress dest)
    {
        var sa = stackalloc byte[16];
        new Span<byte>(sa, 16).Clear();
        *(ushort*)sa = AF_INET;
        dest.TryWriteBytes(new Span<byte>(sa + 4, 4), out _);
        return GetBestInterfaceEx(sa, out var idx) == 0 ? idx : null;
    }

    /// <summary>Raises <paramref name="onChange"/> for interface arrival/removal/link changes and route changes.</summary>
    public static IDisposable WatchChanges(Action onChange)
    {
        ChangeCallback cb = (_, _, _) => onChange();
        Check(NotifyIpInterfaceChange(0, cb, IntPtr.Zero, 0, out var h1));
        var err = NotifyRouteChange2(0, cb, IntPtr.Zero, 0, out var h2);
        if (err != 0) { CancelMibChangeNotify2(h1); throw new Win32Exception(err); }
        return new Subscription(cb, h1, h2);
    }

    private sealed class Subscription(ChangeCallback cb, IntPtr h1, IntPtr h2) : IDisposable
    {
        private readonly ChangeCallback _keepAlive = cb;
        public void Dispose()
        {
            CancelMibChangeNotify2(h1);
            CancelMibChangeNotify2(h2);
            GC.KeepAlive(_keepAlive);
        }
    }
}
