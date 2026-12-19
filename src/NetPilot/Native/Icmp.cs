using System.Net;
using System.Runtime.InteropServices;

namespace NetPilot.Native;

/// <summary>ICMP echo with an explicit source address. Windows' strong host model sends a packet
/// with a bound source address out of the interface that owns it, regardless of metric.</summary>
public static unsafe class Icmp
{
    [DllImport("iphlpapi.dll")] private static extern IntPtr IcmpCreateFile();
    [DllImport("iphlpapi.dll")] private static extern bool IcmpCloseHandle(IntPtr h);
    [DllImport("iphlpapi.dll")]
    private static extern uint IcmpSendEcho2Ex(IntPtr h, IntPtr ev, IntPtr apc, IntPtr ctx, uint src, uint dst,
        byte* data, ushort size, IntPtr options, byte* reply, uint replySize, uint timeout);

    /// <summary>Round-trip time in ms, or null on timeout/error. Blocks up to the timeout.</summary>
    public static int? Ping(IPAddress source, IPAddress dest, int timeoutMs = 1000)
    {
        var h = IcmpCreateFile();
        if (h == new IntPtr(-1)) return null;
        try
        {
            const int size = 32, replySize = 256;
            var data = stackalloc byte[size];
            var reply = stackalloc byte[replySize];
            new Span<byte>(data, size).Fill((byte)'n');
            var n = IcmpSendEcho2Ex(h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ToUInt(source), ToUInt(dest),
                data, size, IntPtr.Zero, reply, replySize, (uint)timeoutMs);
            return n > 0 && *(uint*)(reply + 4) == 0 ? (int)*(uint*)(reply + 8) : null;
        }
        finally { IcmpCloseHandle(h); }
    }

    private static uint ToUInt(IPAddress a) => BitConverter.ToUInt32(a.GetAddressBytes());
}
