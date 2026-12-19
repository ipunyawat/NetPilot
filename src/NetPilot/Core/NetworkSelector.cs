namespace NetPilot.Core;

/// <summary>A saved network in range, with its strongest access point.</summary>
public sealed record NetCandidate(string Ssid, string Profile, int Rssi, string Band);

/// <param name="Success">The new network works; otherwise it did not within the time allowed.</param>
/// <param name="GoBackTo">Profile to reconnect to after a failure, or null to leave things as they are.</param>
public sealed record SwitchOutcome(bool Success, string From, string To, string? GoBackTo);

/// <summary>
/// Decides when an adapter should move to another saved network with a better signal. Moving interrupts the
/// connection and scanning costs power, so it only looks around while the signal is mediocre, wants to see the
/// advantage twice, and goes back if the new network has no internet. Pure logic, no I/O.
/// </summary>
public sealed class NetworkSelector
{
    /// <summary>From here up a stronger signal brings nothing noticeable, so there is no reason to scan.</summary>
    public const int GoodRssi = -60;
    /// <summary>5 and 6 GHz are much faster at the same signal strength.</summary>
    private const double FastBandBonus = 8;
    private static readonly TimeSpan FirstScan = TimeSpan.FromSeconds(60), LongestScan = TimeSpan.FromMinutes(8),
        ConfirmScan = TimeSpan.FromSeconds(20), Rest = TimeSpan.FromMinutes(2), RestAfterOthers = TimeSpan.FromMinutes(10),
        Trial = TimeSpan.FromSeconds(40), Rejection = TimeSpan.FromMinutes(30);

    private sealed class State
    {
        public string Ssid = "";
        public DateTime NextScan, RestUntil;
        public TimeSpan Step;
        public int ScanRssi;
        public string? Seen;
    }
    private sealed record Attempt(Guid Adapter, string FromSsid, string FromProfile, NetCandidate To, DateTime Since);

    private readonly Dictionary<Guid, State> _states = [];
    private readonly Dictionary<(Guid Adapter, string Ssid), DateTime> _rejected = [];
    /// <summary>Networks the user picked in NetPilot: left alone for as long as they stay connected.</summary>
    private readonly Dictionary<Guid, (string Ssid, DateTime At)> _picked = [];
    private Attempt? _attempt;

    /// <summary>Waiting to see whether a new network works. Only one adapter moves at a time, so another can take over.</summary>
    public bool Busy => _attempt is not null;
    public Guid? BusyAdapter => _attempt?.Adapter;

    public static double Score(int rssi, string band) => rssi + (band is "5 GHz" or "6 GHz" ? FastBandBonus : 0);

    public void Reset()
    {
        _states.Clear();
        _attempt = null;
    }

    public void UserPicked(Guid adapter, string ssid, DateTime now)
    {
        _picked[adapter] = (ssid, now);
        if (_attempt?.Adapter == adapter) _attempt = null;
    }

    /// <summary>Call on every refresh with the adapter's current network.</summary>
    /// <returns>true when it is time to scan.</returns>
    public bool WantsScan(Guid adapter, string ssid, int rssi, DateTime now, bool onBattery)
    {
        var first = onBattery ? FirstScan * 2 : FirstScan;
        if (!_states.TryGetValue(adapter, out var s))
            _states[adapter] = s = new State { Ssid = ssid, NextScan = now, Step = first };
        if (s.Ssid != ssid)
        {
            // Somebody else changed the network, perhaps for a reason: do not undo it right away.
            (s.Ssid, s.Seen, s.Step) = (ssid, null, first);
            s.RestUntil = now + RestAfterOthers;
        }
        if (_picked.TryGetValue(adapter, out var picked))
        {
            // For a moment the old network is still there while the new one is being joined
            if (picked.Ssid == ssid || now - picked.At < TimeSpan.FromMinutes(1)) { s.Seen = null; return false; }
            _picked.Remove(adapter);
        }
        if (Busy || ssid.Length == 0 || now < s.RestUntil) return false;
        if (rssi >= GoodRssi) { s.Seen = null; return false; }
        // Moved further away since the last look: worth another one without waiting out the long interval.
        if (now < s.NextScan && !(rssi <= s.ScanRssi - 6 && s.Step > first)) return false;

        if (rssi <= s.ScanRssi - 6) s.Step = first;
        s.ScanRssi = rssi;
        s.NextScan = now + s.Step;
        s.Step = TimeSpan.FromTicks(Math.Min(s.Step.Ticks * 2, LongestScan.Ticks));
        return true;
    }

    /// <summary>Call once with the result of each scan.</summary>
    /// <returns>The network to move to, or null to stay.</returns>
    public NetCandidate? Evaluate(Guid adapter, int rssi, string band, IEnumerable<NetCandidate> candidates, DateTime now, double threshold)
    {
        if (Busy || _picked.ContainsKey(adapter) || !_states.TryGetValue(adapter, out var s) || now < s.RestUntil || rssi >= GoodRssi) return null;
        var best = candidates
            .Where(c => c.Ssid != s.Ssid && !(_rejected.TryGetValue((adapter, c.Ssid), out var until) && now < until))
            .MaxBy(c => Score(c.Rssi, c.Band));
        if (best is null || Score(best.Rssi, best.Band) - Score(rssi, band) < threshold) { s.Seen = null; return null; }
        if (s.Seen == best.Ssid) return best;
        s.Seen = best.Ssid;
        s.NextScan = now + ConfirmScan;
        return null;
    }

    public void Started(Guid adapter, string fromProfile, NetCandidate to, DateTime now)
    {
        var s = _states[adapter];
        _attempt = new(adapter, s.Ssid, fromProfile, to, now);
        s.Seen = null;
        s.Ssid = to.Ssid; // our own change, not somebody else's
        s.RestUntil = now + Rest;
    }

    /// <summary>The network could not even be asked to connect.</summary>
    public void Reject(Guid adapter, string ssid, DateTime now)
    {
        _rejected[(adapter, ssid)] = now + Rejection;
        if (_states.TryGetValue(adapter, out var s)) s.Seen = null;
    }

    /// <param name="ssid">What the adapter is connected to now, or null.</param>
    /// <param name="internet">It has an address and a ping over this network came back.</param>
    /// <returns>The outcome once it is known, otherwise null.</returns>
    public SwitchOutcome? Check(string? ssid, bool internet, DateTime now)
    {
        if (_attempt is not { } a) return null;
        var age = now - a.Since;
        if (ssid == a.To.Ssid && internet)
        {
            _attempt = null;
            return new(true, a.FromSsid, a.To.Ssid, null);
        }
        if (age < Trial) return null;

        _attempt = null;
        Reject(a.Adapter, a.To.Ssid, now);
        // After a long gap the PC has slept and may be somewhere else; on a third network, somebody chose that one.
        var goBack = age < Trial * 4 && ssid != a.FromSsid && (ssid is null || ssid == a.To.Ssid);
        if (_states.TryGetValue(a.Adapter, out var s))
        {
            s.Ssid = goBack ? a.FromSsid : ssid ?? "";
            s.RestUntil = now + Rest;
        }
        return new(false, a.FromSsid, a.To.Ssid, goBack ? a.FromProfile : null);
    }
}
