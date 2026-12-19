namespace NetPilot.Core;

/// <param name="Online">Connected with an address and a default gateway.</param>
/// <param name="Healthy">The latest ping succeeded.</param>
/// <param name="Failing">Several pings in a row failed.</param>
public sealed record Candidate(Guid Id, bool IsLan, bool Online, bool Healthy, bool Failing, double Score);

public enum SwitchReason { None, Initial, Lost, PingFailed, LanAvailable, BetterSignal }
public readonly record struct Decision(Guid? Target, SwitchReason Reason);

/// <summary>Pure decision logic for Auto mode; no I/O, so it can be unit tested.</summary>
public sealed class AutoSelector
{
    /// <summary>LAN is taken immediately, unless it failed this recently; then it must prove itself for the hold time.</summary>
    private static readonly TimeSpan FailureMemory = TimeSpan.FromSeconds(60);
    private readonly Dictionary<Guid, DateTime> _lastFail = [];
    private Guid? _challenger;
    private DateTime _challengerSince;

    public void Reset() { _challenger = null; _lastFail.Clear(); }

    /// <summary>
    /// Score in dB-equivalents, so the threshold setting means the same thing as an RSSI difference:
    /// with equal speed, latency and loss, a 6 dB better signal scores exactly 6 higher.
    /// </summary>
    public static double ScoreWifi(int rssi, double linkMbps, double? avgPingMs, double lossPercent)
    {
        var signal = Math.Clamp(rssi, -95, -45);
        var speed = linkMbps <= 0 ? -6 : Math.Clamp(2 * Math.Log2(linkMbps / 200), -6, 6);
        var latency = avgPingMs is { } ms ? Math.Clamp(ms / 20, 0, 10) : 0;
        var loss = Math.Clamp(lossPercent * 0.5, 0, 25);
        return signal + speed - latency - loss;
    }

    public Decision Decide(IReadOnlyList<Candidate> all, Guid? current, DateTime now, double threshold, TimeSpan hold)
    {
        var online = all.Where(c => c.Online).ToList();
        foreach (var f in online.Where(c => c.Failing)) _lastFail[f.Id] = now;

        var cur = online.FirstOrDefault(c => c.Id == current);
        if (cur is null)
        {
            _challenger = null;
            if (current is { } lost) _lastFail[lost] = now;
            var pick = Best(online.Where(c => c.Healthy)) ?? Best(online.Where(c => !c.Failing)) ?? Best(online);
            return pick is null ? new(current, SwitchReason.None)
                : new(pick.Id, current is null ? SwitchReason.Initial : SwitchReason.Lost);
        }

        var best = Best(online.Where(c => c.Healthy && c.Id != cur.Id));
        if (cur.Failing && best is not null)
        {
            _challenger = null;
            return new(best.Id, SwitchReason.PingFailed);
        }

        var lanUpgrade = best is { IsLan: true } && !cur.IsLan;
        var better = best is not null && (lanUpgrade || !cur.IsLan && best.Score - cur.Score >= threshold);
        if (!better)
        {
            _challenger = null;
            return new(cur.Id, SwitchReason.None);
        }

        if (_challenger != best!.Id) { _challenger = best.Id; _challengerSince = now; }
        var recentlyFailed = _lastFail.TryGetValue(best.Id, out var t) && now - t < FailureMemory;
        if ((!lanUpgrade || recentlyFailed) && now - _challengerSince < hold) return new(cur.Id, SwitchReason.None);

        _challenger = null;
        return new(best.Id, lanUpgrade ? SwitchReason.LanAvailable : SwitchReason.BetterSignal);
    }

    private static Candidate? Best(IEnumerable<Candidate> c) =>
        c.OrderByDescending(x => x.IsLan).ThenByDescending(x => x.Score).FirstOrDefault();
}
