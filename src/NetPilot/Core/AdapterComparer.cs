namespace NetPilot.Core;

public enum CompareMetric { Download, Upload, LinkSpeed, Latency, Jitter, Loss, Signal }

/// <param name="Advantage">-1 (A far better) to +1 (B far better).</param>
public sealed record CompareRow(CompareMetric Metric, double? A, double? B, double Advantage, double Weight)
{
    /// <summary>-1 = A, 1 = B, 0 = about equal or not measured on both.</summary>
    public int Winner => Math.Abs(Advantage) < 0.1 ? 0 : Math.Sign(Advantage);
}

/// <param name="Winner">-1 = A, 1 = B, 0 = about equal, null = nothing to compare.</param>
/// <param name="Preliminary">No speed test on both sides against the same server yet, so link speed stands in for real throughput.</param>
/// <param name="OnlyOneOnline">The winner is simply the one that has internet.</param>
public sealed record CompareResult(IReadOnlyList<CompareRow> Rows, int? Winner, bool Preliminary, bool OnlyOneOnline);

/// <summary>Weighs two adapters against each other. Pure logic, no I/O.</summary>
public static class AdapterComparer
{
    private const double OverallTie = 0.08;

    public static CompareResult Compare(AdapterInfo a, SpeedState? speedA, AdapterInfo b, SpeedState? speedB)
    {
        var sa = speedA is { Phase: SpeedPhase.Done } ? speedA : null;
        var sb = speedB is { Phase: SpeedPhase.Done } ? speedB : null;
        // Different servers sit at different distances, so their numbers say nothing about the adapters.
        var tested = sa is not null && sb is not null && sa.Server == sb.Server;
        var mixed = sa is not null && sb is not null && !tested;
        Func<double, double, double> speed = mixed ? (_, _) => 0 : Ratio;

        CompareRow[] rows =
        [
            // Speeds compare by ratio: twice as fast is a full win.
            Row(CompareMetric.Download, sa?.DownMbps, sb?.DownMbps, mixed ? 0 : 35, speed),
            Row(CompareMetric.Upload, sa?.UpMbps, sb?.UpMbps, mixed ? 0 : 15, speed),
            // The negotiated rate says little once real throughput is known.
            Row(CompareMetric.LinkSpeed, Mbps(a.RxBps), Mbps(b.RxBps), tested ? 0 : 25, Ratio),
            // The rest compare by difference; the last number is the gap that counts as a full win.
            Row(CompareMetric.Latency, a.Ping?.AvgMs, b.Ping?.AvgMs, 20, (x, y) => (x - y) / 30),
            Row(CompareMetric.Jitter, a.Ping?.JitterMs, b.Ping?.JitterMs, 10, (x, y) => (x - y) / 20),
            Row(CompareMetric.Loss, a.Ping?.LossPercent, b.Ping?.LossPercent, 15, (x, y) => (x - y) / 10),
            Row(CompareMetric.Signal, a.Wifi?.Rssi, b.Wifi?.Rssi, 5, (x, y) => (y - x) / 15)
        ];

        if (a.Online != b.Online) return new(rows, a.Online ? -1 : 1, false, true);
        var used = rows.Where(r => r is { A: not null, B: not null, Weight: > 0 }).ToList();
        if (!a.Online || used.Count == 0) return new(rows, null, !tested, false);

        var total = used.Sum(r => r.Advantage * r.Weight) / used.Sum(r => r.Weight);
        return new(rows, Math.Abs(total) < OverallTie ? 0 : Math.Sign(total), !tested, false);
    }

    private static CompareRow Row(CompareMetric m, double? a, double? b, double weight, Func<double, double, double> advantage) =>
        new(m, a, b, a is { } x && b is { } y ? Math.Clamp(advantage(x, y), -1, 1) : 0, weight);

    private static double Ratio(double a, double b) => Math.Log2(Math.Max(b, 0.1) / Math.Max(a, 0.1));
    private static double? Mbps(ulong bps) => bps == 0 ? null : bps / 1e6;
}
