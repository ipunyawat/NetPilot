using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace NetPilot.Native;

public sealed record WlanConnection(string Ssid, string Profile, string Bssid, uint PhyType, int Quality, uint RxKbps, uint TxKbps);
public sealed record WlanBss(string Ssid, string Bssid, uint PhyType, int Rssi, int FrequencyMhz);
public sealed record WlanNetwork(string Ssid, string Profile, bool HasProfile, bool Connected, bool Secured, bool Connectable);
public sealed record WlanProfile(string Name, uint Flags)
{
    public bool IsGroupPolicy => (Flags & 1) != 0;
}

/// <summary>Native Wifi API (wlanapi.dll). Location-gated calls on Windows 11 24H2+ fail with
/// ERROR_ACCESS_DENIED when location access is off; that surfaces as Win32Exception code 5.</summary>
public sealed unsafe class WlanClient : IDisposable
{
    public const int ACCESS_DENIED = 5;
    private const int ALREADY_EXISTS = 183;
    private const uint SourceAcm = 0x8;

    [DllImport("wlanapi.dll")] private static extern int WlanOpenHandle(uint ver, IntPtr r, out uint negotiated, out IntPtr h);
    [DllImport("wlanapi.dll")] private static extern int WlanCloseHandle(IntPtr h, IntPtr r);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(void* p);
    [DllImport("wlanapi.dll")] private static extern int WlanEnumInterfaces(IntPtr h, IntPtr r, out byte* list);
    [DllImport("wlanapi.dll")] private static extern int WlanQueryInterface(IntPtr h, in Guid id, uint op, IntPtr r, out uint size, out byte* data, IntPtr type);
    [DllImport("wlanapi.dll")] private static extern int WlanScan(IntPtr h, in Guid id, IntPtr ssid, IntPtr ie, IntPtr r);
    [DllImport("wlanapi.dll")] private static extern int WlanGetNetworkBssList(IntPtr h, in Guid id, IntPtr ssid, int bssType, int sec, IntPtr r, out byte* list);
    [DllImport("wlanapi.dll")] private static extern int WlanGetAvailableNetworkList(IntPtr h, in Guid id, uint flags, IntPtr r, out byte* list);
    [DllImport("wlanapi.dll")] private static extern int WlanGetProfileList(IntPtr h, in Guid id, IntPtr r, out byte* list);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern int WlanGetProfile(IntPtr h, in Guid id, string name, IntPtr r, out char* xml, ref uint flags, IntPtr access);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern int WlanSetProfile(IntPtr h, in Guid id, uint flags, string xml, string? security, int overwrite, IntPtr r, out uint reason);
    [DllImport("wlanapi.dll")] private static extern int WlanConnect(IntPtr h, in Guid id, in ConnectParams p, IntPtr r);

    private delegate void NotifyCallback(byte* data, IntPtr ctx);
    [DllImport("wlanapi.dll")] private static extern int WlanRegisterNotification(IntPtr h, uint source, int ignoreDup, NotifyCallback? cb, IntPtr ctx, IntPtr r, out uint prev);

    [StructLayout(LayoutKind.Sequential)]
    private struct ConnectParams { public int Mode; public char* Profile; public IntPtr Ssid; public IntPtr Bssids; public int BssType; public uint Flags; }

    private readonly object _gate = new();
    private readonly NotifyCallback _cb;
    private IntPtr _handle;

    /// <summary>Connection state or interface list changed.</summary>
    public event Action? Changed;
    /// <summary>A scan finished on the given interface.</summary>
    public event Action<Guid>? ScanCompleted;

    public WlanClient() => _cb = OnNotify;

    private void OnNotify(byte* d, IntPtr ctx)
    {
        // WLAN_NOTIFICATION_DATA: source u32, code u32, InterfaceGuid
        if (*(uint*)d != SourceAcm) return;
        var code = *(uint*)(d + 4);
        switch (code)
        {
            case 7 or 8 or 26: ScanCompleted?.Invoke(*(Guid*)(d + 8)); break;  // scan complete / fail / list refresh
            case 10 or 11 or 13 or 14 or 21: Changed?.Invoke(); break;         // connected, attempt failed, arrival, removal, disconnected
        }
    }

    /// <summary>Opens the handle on first use and again after the WLAN service was restarted.</summary>
    private T Call<T>(Func<IntPtr, T> f)
    {
        IntPtr h;
        lock (_gate)
        {
            if (_handle == IntPtr.Zero)
            {
                Check(WlanOpenHandle(2, IntPtr.Zero, out _, out _handle));
                WlanRegisterNotification(_handle, SourceAcm, 1, _cb, IntPtr.Zero, IntPtr.Zero, out _);
            }
            h = _handle;
        }
        try { return f(h); }
        catch (Win32Exception e) when (e.NativeErrorCode is 6 or 1062 or 1722 or 1726)
        {
            lock (_gate)
            {
                if (_handle == h) { WlanCloseHandle(h, IntPtr.Zero); _handle = IntPtr.Zero; }
            }
            throw;
        }
    }

    private static void Check(int err) { if (err != 0) throw new Win32Exception(err); }

    /// <summary>SSIDs are raw bytes, normally UTF-8. Leading/trailing spaces are significant.</summary>
    private static string Ssid(byte* p) => Encoding.UTF8.GetString(p + 4, (int)Math.Min(*(uint*)p, 32));
    private static string Mac(byte* p) => Convert.ToHexString(new ReadOnlySpan<byte>(p, 6));

    public List<Guid> GetInterfaces() => Call(h =>
    {
        Check(WlanEnumInterfaces(h, IntPtr.Zero, out var p));
        try
        {
            var list = new List<Guid>();
            for (var i = 0; i < *(int*)p; i++) list.Add(*(Guid*)(p + 8 + i * 532));
            return list;
        }
        finally { WlanFreeMemory(p); }
    });

    /// <summary>Current association, or null when not connected.</summary>
    public WlanConnection? GetConnection(Guid id) => Call(h =>
    {
        var err = WlanQueryInterface(h, id, 7, IntPtr.Zero, out _, out var p, IntPtr.Zero);
        if (err == 5023) return null; // ERROR_INVALID_STATE
        Check(err);
        try
        {
            return *(int*)p != 1 ? null : new WlanConnection(
                Ssid(p + 520), new string((char*)(p + 8)), Mac(p + 560), *(uint*)(p + 568),
                (int)*(uint*)(p + 576), *(uint*)(p + 580), *(uint*)(p + 584));
        }
        finally { WlanFreeMemory(p); }
    });

    private int? QueryInt(Guid id, uint opcode) => Call<int?>(h =>
    {
        if (WlanQueryInterface(h, id, opcode, IntPtr.Zero, out var size, out var p, IntPtr.Zero) != 0) return null;
        try { return size >= 4 ? *(int*)p : null; }
        finally { WlanFreeMemory(p); }
    });

    public int? GetRssi(Guid id) => QueryInt(id, 0x10000102) is < 0 and var v ? v : null;
    public int? GetChannel(Guid id) => QueryInt(id, 8) is > 0 and var v ? v : null;

    public void Scan(Guid id) => Call(h => { Check(WlanScan(h, id, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero)); return 0; });

    public List<WlanBss> GetBssList(Guid id) => Call(h =>
    {
        Check(WlanGetNetworkBssList(h, id, IntPtr.Zero, 3, 0, IntPtr.Zero, out var p));
        try
        {
            var list = new List<WlanBss>();
            for (var i = 0; i < *(int*)(p + 4); i++)
            {
                var b = p + 8 + (long)i * 360;
                list.Add(new WlanBss(Ssid(b), Mac(b + 40), *(uint*)(b + 52), *(int*)(b + 56), (int)(*(uint*)(b + 92) / 1000)));
            }
            return list;
        }
        finally { WlanFreeMemory(p); }
    });

    public List<WlanNetwork> GetNetworks(Guid id) => Call(h =>
    {
        Check(WlanGetAvailableNetworkList(h, id, 0, IntPtr.Zero, out var p));
        try
        {
            var list = new List<WlanNetwork>();
            for (var i = 0; i < *(int*)p; i++)
            {
                var n = p + 8 + (long)i * 628;
                var flags = *(uint*)(n + 620);
                list.Add(new WlanNetwork(Ssid(n + 512), new string((char*)n), (flags & 2) != 0, (flags & 1) != 0,
                    *(int*)(n + 608) != 0, *(int*)(n + 556) != 0));
            }
            return list;
        }
        finally { WlanFreeMemory(p); }
    });

    public List<WlanProfile> GetProfiles(Guid id) => Call(h =>
    {
        Check(WlanGetProfileList(h, id, IntPtr.Zero, out var p));
        try
        {
            var list = new List<WlanProfile>();
            for (var i = 0; i < *(int*)p; i++)
            {
                var n = p + 8 + (long)i * 516;
                list.Add(new WlanProfile(new string((char*)n), *(uint*)(n + 512)));
            }
            return list;
        }
        finally { WlanFreeMemory(p); }
    });

    /// <summary>Copies a saved profile between adapters. The key stays encrypted end to end:
    /// WLAN_PROFILE_GET_PLAINTEXT_KEY is never requested, and the XML only lives in memory.</summary>
    /// <returns>false when the target already has a profile with that name (it is left untouched).</returns>
    public bool CopyProfile(Guid from, Guid to, string name) => Call(h =>
    {
        uint flags = 0;
        Check(WlanGetProfile(h, from, name, IntPtr.Zero, out var p, ref flags, IntPtr.Zero));
        string xml;
        try
        {
            xml = new string(p);
        }
        finally
        {
            for (var c = p; *c != 0; c++) *c = '\0';
            WlanFreeMemory(p);
        }
        if (xml.Contains("<keyMaterial>", StringComparison.Ordinal) && !xml.Contains("<protected>true</protected>", StringComparison.Ordinal))
            throw new InvalidOperationException("Profile key is not encrypted; refusing to copy.");
        var err = WlanSetProfile(h, to, flags & 2, xml, null, 0, IntPtr.Zero, out var reason);
        if (err == ALREADY_EXISTS) return false;
        if (err != 0) throw new Win32Exception(err, $"WlanSetProfile error {err}, reason 0x{reason:X}");
        return true;
    });

    /// <summary>Whether "Connect automatically" is on for a saved network. As in <see cref="CopyProfile"/>, the key
    /// stays encrypted and the buffer is cleared.</summary>
    public bool ConnectsAutomatically(Guid id, string profile) => Call(h =>
    {
        uint flags = 0;
        Check(WlanGetProfile(h, id, profile, IntPtr.Zero, out var p, ref flags, IntPtr.Zero));
        try { return new ReadOnlySpan<char>(p, new string(p).Length).Contains("<connectionMode>auto</connectionMode>", StringComparison.Ordinal); }
        finally
        {
            for (var c = p; *c != 0; c++) *c = '\0';
            WlanFreeMemory(p);
        }
    });

    public void Connect(Guid id, string profile) => Call(h =>
    {
        fixed (char* name = profile)
        {
            var p = new ConnectParams { Mode = 0, Profile = name, BssType = 1 };
            Check(WlanConnect(h, id, p, IntPtr.Zero));
        }
        return 0;
    });

    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return;
            WlanCloseHandle(_handle, IntPtr.Zero);
            _handle = IntPtr.Zero;
        }
    }
}
