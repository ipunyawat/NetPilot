using System.Net;

namespace NetPilot.Core;

public enum AdapterKind { WifiInternal, WifiUsb, Lan, LanUsb, Other }
public enum LinkState { Connected, Disconnected, NotPresent }
/// <summary>Windows = NetPilot leaves metrics alone; Manual = user's pick; Auto = scored automatically.</summary>
public enum SelectionMode { Windows, Manual, Auto }

public sealed record WifiInfo(string Ssid, string Band, int? Channel, string Standard, int Quality, int Rssi);
public sealed record PingInfo(int? LastMs, double? AvgMs, double? JitterMs, double LossPercent);
public readonly record struct Sample(DateTime Time, int Value);

public sealed record AdapterInfo
{
    public required Guid Id { get; init; }
    public required uint Index { get; init; }
    public required string Name { get; init; }
    public required string Model { get; init; }
    public required AdapterKind Kind { get; init; }
    /// <summary>A real, user-facing card: the only adapters NetPilot changes metrics on.</summary>
    public required bool IsPhysical { get; init; }
    public required LinkState State { get; init; }
    public IPAddress? IPv4 { get; init; }
    public bool HasGateway { get; init; }
    public ulong RxBps { get; init; }
    public ulong TxBps { get; init; }
    public uint? Metric { get; init; }
    public bool AutoMetric { get; init; }
    public WifiInfo? Wifi { get; init; }
    public PingInfo? Ping { get; init; }
    public double? Score { get; init; }
    public bool IsActive { get; init; }
    public IReadOnlyList<Sample> RssiHistory { get; init; } = [];

    public bool IsWifi => Kind is AdapterKind.WifiInternal or AdapterKind.WifiUsb;
    public bool IsLan => Kind is AdapterKind.Lan or AdapterKind.LanUsb;
    public bool Online => State == LinkState.Connected && IPv4 is not null && HasGateway;
}

public sealed record Snapshot(
    IReadOnlyList<AdapterInfo> Adapters, SelectionMode Mode, Guid? Target,
    string? TunnelName, bool LocationBlocked)
{
    public AdapterInfo? Active => Adapters.FirstOrDefault(a => a.IsActive);
}
