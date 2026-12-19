using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using NetPilot.Native;

namespace NetPilot.Core;

/// <summary>
/// One background loop owns all state. It sleeps until the refresh interval elapses or Windows signals a change
/// (interface, route or WLAN notification); UI commands are queued into the same loop, so nothing needs locking.
/// </summary>
public sealed class NetMonitor : IDisposable
{
    public static readonly IPAddress PingTarget = IPAddress.Parse("1.1.1.1");
    private const int FailsToCondemn = 3;
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromSeconds(60);

    private readonly Settings _settings;
    private readonly AdapterScanner _scanner;
    private readonly AutoSelector _selector = new();
    private readonly NetworkSelector _networks = new();
    /// <summary>Scans started for <see cref="_networks"/> whose results have not been looked at yet.</summary>
    private readonly Dictionary<Guid, DateTime> _scans = [];
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<Guid, PingStats> _pings = [];
    private readonly Dictionary<Guid, List<Sample>> _history = [];
    private HashSet<Guid>? _known;
    private DateTime _lastTick, _quietUntil;
    private TimeSpan _interval;
    private Guid? _autoTarget;
    private IDisposable? _watch;
    private Task? _loop;
    private volatile bool _uiVisible, _refreshNow;
    private string _topology = "";

    public WlanClient Wlan { get; } = new();
    public Snapshot? Latest { get; private set; }

    /// <summary>Results since the app started, so they survive closing the window. UI thread only.</summary>
    public Dictionary<Guid, SpeedState> SpeedResults { get; } = [];
    private volatile bool _speedTesting;
    /// <summary>While set, pings pause: a saturated link looks slow and lossy, and Auto mode must not switch
    /// because of the test itself. A dropped link is still noticed.</summary>
    public bool SpeedTesting
    {
        get => _speedTesting;
        set
        {
            // The line stays congested for a few seconds after the last byte; pings right then still fail.
            if (_speedTesting && !value) Volatile.Write(ref _settledAt, Environment.TickCount64 + SettleMs);
            _speedTesting = value;
        }
    }
    private const int SettleMs = 10_000;
    private long _settledAt;
    public bool PingsPaused => _speedTesting || Environment.TickCount64 < Volatile.Read(ref _settledAt);

    public event Action<Snapshot>? Updated;
    public event Action<AdapterInfo?, AdapterInfo, SwitchReason>? AutoSwitched;
    public event Action<AdapterInfo>? AdapterArrived;
    /// <summary>An adapter moved to another Wi-Fi network, or tried to and went back.</summary>
    public event Action<AdapterInfo, SwitchOutcome>? NetworkSwitched;

    public NetMonitor(Settings settings)
    {
        _settings = settings;
        _scanner = new AdapterScanner(Wlan);
    }

    public void Start()
    {
        _watch = IpHelper.WatchChanges(Signal);
        Wlan.Changed += Wake;
        Power.WatchDisplay(Wake);
        _loop = Task.Run(Loop);
    }

    /// <summary>True while the window or flyout is open: fast refresh, and every adapter is pinged.</summary>
    public bool UiVisible
    {
        get => _uiVisible;
        set { if (_uiVisible != value) { _uiVisible = value; Wake(); } }
    }

    public void Select(Guid id) => Post(() =>
    {
        Log.Info($"User selected {id}");
        _settings.Mode = SelectionMode.Manual;
        _settings.SelectedAdapter = id;
        _autoTarget = null;
        _settings.Save();
    });

    public void SetAuto(bool on) => Post(() =>
    {
        Log.Info($"Auto mode {(on ? "on" : "off")}");
        // Turning Auto off keeps whatever adapter is in use as the manual choice.
        if (!on && _autoTarget is { } t) _settings.SelectedAdapter = t;
        _settings.Mode = on ? SelectionMode.Auto
            : _settings.SelectedAdapter is null ? SelectionMode.Windows : SelectionMode.Manual;
        _autoTarget = null;
        _selector.Reset();
        _networks.Reset();
        _settings.Save();
    });

    public void SetAutoNetwork(bool on) => Post(() =>
    {
        Log.Info($"Automatic network switching {(on ? "on" : "off")}");
        _settings.AutoNetwork = on;
        _networks.Reset();
        _settings.Save();
    });

    /// <summary>The user chose a network by hand; automatic switching leaves it alone.</summary>
    public void UserPickedNetwork(Guid adapter, string ssid) => Post(() => _networks.UserPicked(adapter, ssid, DateTime.UtcNow));

    public Task<bool> ResetMetrics()
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                Log.Info("Reset metrics requested");
                _settings.Mode = SelectionMode.Windows;
                _settings.SelectedAdapter = null;
                _autoTarget = null;
                var ok = MetricService.Reset(_settings);
                _settings.Save();
                done.SetResult(ok);
            }
            catch (Exception e) { Log.Error("Reset failed", e); done.SetResult(false); }
        });
        return done.Task;
    }

    public void UpdateSettings(Action<Settings> change) => Post(() =>
    {
        change(_settings);
        _settings.Normalize();
        _settings.Save();
    });

    private void Post(Action a) { _commands.Enqueue(a); Wake(); }

    private void Wake() { _refreshNow = true; Signal(); }

    private void Signal()
    {
        try { _wake.Release(); }
        catch (Exception e) when (e is SemaphoreFullException or ObjectDisposedException) { /* already pending / shutting down */ }
    }

    private async Task Loop()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            while (_commands.TryDequeue(out var c))
            {
                try { c(); } catch (Exception e) { Log.Error("Command failed", e); }
            }
            try { await Tick(); }
            catch (Exception e) when (!ct.IsCancellationRequested) { Log.Error("Refresh failed", e); }

            try { await WaitForWork(ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Time to the next refresh. Every one wakes the PC and the Wi-Fi radio, so they are rare when nobody is
    /// looking; a lost link is reported by Windows at once and does not depend on this.</summary>
    public static TimeSpan RefreshInterval(Settings s, bool uiVisible, bool onBattery, bool displayOff) => TimeSpan.FromSeconds(
        displayOff ? Math.Max(s.TrayRefreshSeconds, onBattery ? 300 : 60)
        : uiVisible ? s.UiRefreshSeconds
        // Outside Auto mode a refresh only updates the tray icon.
        : onBattery || s.Mode != SelectionMode.Auto ? Math.Max(s.TrayRefreshSeconds, 60)
        : s.TrayRefreshSeconds);

    private async Task WaitForWork(CancellationToken ct)
    {
        _interval = RefreshInterval(_settings, _uiVisible, Power.OnBattery, Power.DisplayOff);
        // Results of a scan or a network change are due shortly.
        if (_networks.Busy || _scans.Count > 0) _interval = TimeSpan.FromSeconds(Math.Min(_interval.TotalSeconds, 5));
        var due = DateTime.UtcNow + _interval;
        while (due - DateTime.UtcNow is { Ticks: > 0 } left)
        {
            if (!await _wake.WaitAsync(left, ct)) return;
            // One change raises a burst of notifications; let it settle briefly and handle it once.
            if (_commands.IsEmpty) await Task.Delay(250, ct);
            // Windows also notifies whenever it retunes an automatic metric to the current Wi-Fi rate, which is
            // often. Only a change in what is connected is worth an early refresh.
            if (_refreshNow || Topology() != _topology) return;
        }
    }

    private static string Topology() => string.Join(';',
        IpHelper.GetIpInterfaces().Select(r => $"{r.Family}/{r.Index}/{r.Connected}")
            .Concat(IpHelper.GetDefaultRoutes().Select(r => $"{r.Family}>{r.Index}>{r.RouteMetric}")).Order(StringComparer.Ordinal));

    private async Task Tick()
    {
        _refreshNow = false;
        _topology = Topology();
        var now = DateTime.UtcNow;
        // A long gap means the PC slept: adapters reappearing then are not newly plugged in.
        if (_lastTick != default && now - _lastTick > _interval + TimeSpan.FromSeconds(30)) _quietUntil = now.AddSeconds(60);

        var adapters = _scanner.Scan();
        DetectArrivals(adapters, now);
        var (active, tunnel) = FindActive(adapters);

        var auto = _settings.Mode == SelectionMode.Auto;
        var paused = PingsPaused;
        var current = auto ? _autoTarget ?? active : active;
        var toPing = adapters.Where(a => !paused && a.IsPhysical && a.Online && (_uiVisible || auto)).ToList();
        await Task.WhenAll(toPing.Select(a => Ping(a, confirmFailure: auto && a.Id == current)));
        // Old results would pass for current ones, so they go as soon as an adapter is no longer pinged.
        foreach (var gone in _pings.Keys.Except((paused ? adapters.Where(a => a.Online) : toPing).Select(a => a.Id)).ToList()) _pings.Remove(gone);

        adapters = [.. adapters.Select(a => WithStats(a, now))];

        Guid? target = _settings.Mode == SelectionMode.Manual ? _settings.SelectedAdapter : null;
        if (auto)
        {
            var d = _selector.Decide(
                [.. adapters.Where(a => a.IsPhysical).Select(ToCandidate)], current, DateTime.UtcNow,
                _settings.SwitchThresholdDb, TimeSpan.FromSeconds(_settings.SwitchHoldSeconds));
            target = d.Target;
            if (d.Target is { } t && d.Target != current)
            {
                var from = adapters.FirstOrDefault(a => a.Id == current);
                var to = adapters.First(a => a.Id == t);
                Log.Info($"Auto: {from?.Name ?? "-"} -> {to.Name} ({d.Reason}, score {from?.Score:0.0} -> {to.Score:0.0})");
                if (d.Reason != SwitchReason.Initial) AutoSwitched?.Invoke(from, to, d.Reason);
            }
            _autoTarget = target;
        }

        if (!auto || !_settings.AutoNetwork)
        {
            _scans.Clear();
            if (_networks.Busy) _networks.Reset();
        }
        else if (!paused) SwitchNetworks(adapters, active);

        if (target is { } id && MetricService.Apply(adapters, id, _settings))
        {
            (active, tunnel) = FindActive(adapters);
            var metrics = IpHelper.GetIpInterfaces().Where(r => r.Family == IpHelper.AF_INET).ToDictionary(r => r.Index);
            adapters = [.. adapters.Select(a => metrics.TryGetValue(a.Index, out var m) ? a with { Metric = m.Metric, AutoMetric = m.AutoMetric } : a)];
        }
        else if (_settings.Mode == SelectionMode.Windows && _settings.TouchedAdapters.Count > 0)
        {
            // An adapter that failed to restore earlier (e.g. was unplugged) is restored once it is back.
            if (MetricService.Reset(_settings)) _settings.Save();
        }

        Latest = new Snapshot([.. adapters.Select(a => a with { IsActive = a.Id == active })],
            _settings.Mode, target, tunnel, _scanner.LocationBlocked);
        _lastTick = DateTime.UtcNow;
        Updated?.Invoke(Latest);
    }

    /// <summary>Moves a Wi-Fi adapter to a stronger saved network; see <see cref="NetworkSelector"/> for when.</summary>
    private void SwitchNetworks(List<AdapterInfo> adapters, Guid? active)
    {
        var now = DateTime.UtcNow;
        if (_networks.BusyAdapter is { } moving)
        {
            var a = adapters.FirstOrDefault(x => x.Id == moving);
            var working = a is { Online: true } && _pings.GetValueOrDefault(moving) is { HasSamples: true, ConsecutiveFails: 0 };
            if (_networks.Check(a?.Wifi?.Ssid, working, now) is { } outcome)
            {
                Log.Info($"Network change on {a?.Name ?? "a removed adapter"} {(outcome.Success ? "succeeded" : "failed: no internet")}");
                if (a is not null)
                {
                    if (outcome.GoBackTo is { } profile) TryConnect(a, profile);
                    NetworkSwitched?.Invoke(a, outcome);
                }
            }
            return;
        }

        // With the cable in use nobody benefits, and with the screen off nobody is waiting.
        if (Power.DisplayOff || adapters.FirstOrDefault(a => a.Id == active) is { IsLan: true }) { _scans.Clear(); return; }

        // The adapter in use comes last: if an idle one can be improved, no connection has to be interrupted.
        foreach (var a in adapters.Where(a => a is { IsPhysical: true, Online: true, Wifi.Ssid.Length: > 0 }).OrderBy(a => a.Id == active))
        {
            var wifi = a.Wifi!;
            try
            {
                if (_networks.WantsScan(a.Id, wifi.Ssid, wifi.Rssi, now, Power.OnBattery))
                {
                    _scans[a.Id] = now;
                    Wlan.Scan(a.Id);
                }
                // Drivers must finish a scan within 4 seconds
                else if (_scans.TryGetValue(a.Id, out var started) && now - started > TimeSpan.FromSeconds(4.5))
                {
                    _scans.Remove(a.Id);
                    var to = _networks.Evaluate(a.Id, wifi.Rssi, wifi.Band, SavedNetworks(a.Id), now, _settings.SwitchThresholdDb);
                    if (to is null || Wlan.GetConnection(a.Id) is not { } c) continue;
                    if (!Wlan.ConnectsAutomatically(a.Id, to.Profile)) { _networks.Reject(a.Id, to.Ssid, now); continue; }
                    Log.Info($"Network change on {a.Name}: {wifi.Rssi} dBm {wifi.Band} -> {to.Rssi} dBm {to.Band}");
                    if (!TryConnect(a, to.Profile)) { _networks.Reject(a.Id, to.Ssid, now); continue; }
                    _networks.Started(a.Id, c.Profile, to, now);
                    _pings.Remove(a.Id); // they say nothing about the new network
                    _scans.Clear();
                    return;
                }
            }
            catch (Win32Exception e)
            {
                _scans.Remove(a.Id);
                // Without location access Windows hides the list; the window already tells the user.
                if (e.NativeErrorCode != WlanClient.ACCESS_DENIED) Log.Error($"Looking for networks on {a.Name} failed", e);
            }
        }
        foreach (var gone in _scans.Where(s => now - s.Value > TimeSpan.FromMinutes(1)).Select(s => s.Key).ToList()) _scans.Remove(gone);
    }

    /// <summary>Networks in range with a saved profile. Open ones are left out: anyone can set up a strong access point
    /// with the name of a known open network, and the adapter would move to it.</summary>
    private List<NetCandidate> SavedNetworks(Guid id)
    {
        var saved = Wlan.GetNetworks(id).Where(n => n is { HasProfile: true, Secured: true, Connectable: true, Connected: false })
            .GroupBy(n => n.Ssid).ToDictionary(g => g.Key, g => g.First().Profile);
        return [.. Wlan.GetBssList(id).Where(b => saved.ContainsKey(b.Ssid))
            .Select(b => new NetCandidate(b.Ssid, saved[b.Ssid], b.Rssi, WifiText.Band(b.FrequencyMhz, null)))];
    }

    private bool TryConnect(AdapterInfo a, string profile)
    {
        try { Wlan.Connect(a.Id, profile); return true; }
        catch (Win32Exception e) { Log.Error($"Connecting {a.Name} failed", e); return false; }
    }

    private void DetectArrivals(List<AdapterInfo> adapters, DateTime now)
    {
        var present = adapters.Where(a => a.IsPhysical).ToList();
        if (_known is not null && now > _quietUntil)
            foreach (var a in present.Where(a => !_known.Contains(a.Id)))
            {
                Log.Info($"Adapter arrived: {a.Name} ({a.Model})");
                AdapterArrived?.Invoke(a);
            }
        _known = [.. present.Select(a => a.Id)];
    }

    /// <summary>The physical adapter carrying internet traffic. When a VPN owns the route, its name is returned
    /// too, and the physical adapter with the lowest total metric underneath it is the active one.</summary>
    private static (Guid? Active, string? Tunnel) FindActive(IReadOnlyList<AdapterInfo> adapters)
    {
        var best = adapters.FirstOrDefault(a => a.Index == IpHelper.GetBestInterface(PingTarget));
        if (best is { IsPhysical: true }) return (best.Id, null);

        var metric = IpHelper.GetIpInterfaces().ToDictionary(r => (r.Family, r.Index), r => r.Metric);
        var under = IpHelper.GetDefaultRoutes()
            .Select(r => (Route: r, Adapter: adapters.FirstOrDefault(a => a.IsPhysical && a.State == LinkState.Connected && a.Index == r.Index)))
            .Where(x => x.Adapter is not null)
            .OrderBy(x => x.Route.Family)
            .ThenBy(x => x.Route.RouteMetric + metric.GetValueOrDefault((x.Route.Family, x.Route.Index)))
            .Select(x => x.Adapter!.Id).Cast<Guid?>().FirstOrDefault();
        return (under, best?.Name);
    }

    private async Task Ping(AdapterInfo a, bool confirmFailure)
    {
        PingStats? stats;
        lock (_pings) if (!_pings.TryGetValue(a.Id, out stats)) _pings[a.Id] = stats = new PingStats();
        stats.Add(await Task.Run(() => Icmp.Ping(a.IPv4!, PingTarget)));
        // Don't wait for the next cycle to find out whether the adapter in use is really dead.
        while (confirmFailure && stats.ConsecutiveFails is > 0 and < FailsToCondemn)
        {
            await Task.Delay(200);
            stats.Add(await Task.Run(() => Icmp.Ping(a.IPv4!, PingTarget)));
        }
    }

    private AdapterInfo WithStats(AdapterInfo a, DateTime now)
    {
        if (!a.IsPhysical) return a;
        var ping = _pings.GetValueOrDefault(a.Id)?.Info;
        if (!_history.TryGetValue(a.Id, out var h)) _history[a.Id] = h = [];
        h.RemoveAll(s => now - s.Time > HistoryWindow);
        if (a.Wifi is { } w) h.Add(new Sample(now, w.Rssi));
        return a with
        {
            Ping = ping,
            RssiHistory = [.. h],
            Score = a.Wifi is { } wifi
                ? AutoSelector.ScoreWifi(wifi.Rssi, a.RxBps / 1e6, ping?.AvgMs, ping?.LossPercent ?? 0) : null
        };
    }

    private Candidate ToCandidate(AdapterInfo a)
    {
        var p = _pings.GetValueOrDefault(a.Id);
        return new Candidate(a.Id, a.IsLan, a.Online, p is { HasSamples: true, ConsecutiveFails: 0 },
            p?.ConsecutiveFails >= FailsToCondemn, a.Score ?? -100);
    }

    public void Dispose()
    {
        _watch?.Dispose();
        _cts.Cancel();
        try { _loop?.Wait(3000); } catch (AggregateException) { }
        Wlan.Dispose();
    }
}
