using System.Net.Http.Headers;
using System.Text.Json;
using NetPilot.Core;
using Xunit;

namespace NetPilot.Tests;

public class NetworkSelectorTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly DateTime T0 = new(2026, 1, 1);
    private static readonly NetCandidate Office = new("Office", "Office profile", -55, "5 GHz");
    private readonly NetworkSelector _n = new();

    private bool Scan(double s, string ssid = "Home", int rssi = -72) => _n.WantsScan(A, ssid, rssi, T0.AddSeconds(s), false);
    private NetCandidate? Eval(double s, params NetCandidate[] c) => _n.Evaluate(A, -72, "5 GHz", c, T0.AddSeconds(s), 6);
    private SwitchOutcome? Check(double s, string? ssid, bool internet) => _n.Check(ssid, internet, T0.AddSeconds(s));
    private void Move()
    {
        Assert.True(Scan(0));
        Assert.Null(Eval(5, Office)); // once could be a fluke
        Assert.False(Scan(10));
        Assert.True(Scan(26)); // looks again soon
        Assert.Equal(Office, Eval(31, Office));
        _n.Started(A, "Home profile", Office, T0.AddSeconds(31));
    }

    [Fact]
    public void Moves_after_two_scans_and_rests()
    {
        Move();
        Assert.True(_n.Busy);
        Assert.Null(Check(33, null, false)); // joining
        Assert.Equal(new SwitchOutcome(true, "Home", "Office", null), Check(38, "Office", true));
        Assert.False(_n.Busy);
        Assert.False(Scan(60, "Office")); // even if weak again
        Assert.True(Scan(200, "Office"));
    }

    [Fact]
    public void Goes_back_without_internet_and_does_not_retry()
    {
        Move();
        Assert.Null(Check(60, "Office", false));
        Assert.Equal(new SwitchOutcome(false, "Home", "Office", "Home profile"), Check(75, "Office", false));
        Assert.True(Scan(300));
        Assert.Null(Eval(305, Office));
        Assert.Null(Eval(330, Office));
    }

    [Theory]
    [InlineData("Home", 75)]  // Windows already went back
    [InlineData("Other", 75)] // somebody chose a third one
    [InlineData(null, 5000)]  // slept in between
    public void Failed_move_leaves_other_changes_alone(string? now, double at)
    {
        Move();
        Assert.Equal(new SwitchOutcome(false, "Home", "Office", null), Check(at, now, false));
    }

    [Fact]
    public void Good_signal_or_small_advantage_is_left_alone()
    {
        Assert.False(Scan(0, rssi: -58));
        Assert.True(Scan(1));
        // 2.4 GHz has to be much stronger to be worth it
        NetCandidate slow = new("Slow", "Slow", -60, "2.4 GHz"), close = new("Close", "Close", -67, "5 GHz");
        for (var i = 0; i < 3; i++) Assert.Null(Eval(5 + i, slow, close));
    }

    [Fact]
    public void Scans_get_rarer_until_the_signal_drops()
    {
        var times = Enumerable.Range(0, 3600).Where(t => Scan(t)).ToList();
        Assert.Equal([0, 60, 180, 420, 900], times.Take(5));
        Assert.InRange(times.Count, 9, 11);
        Assert.True(Scan(3600, rssi: -80));
    }

    [Fact]
    public void Choices_of_the_user_are_respected()
    {
        Assert.True(Scan(0));
        _n.UserPicked(A, "Cafe", T0.AddSeconds(1));
        Assert.False(Scan(30)); // still joining
        Assert.Null(Eval(31, Office));
        Assert.False(Scan(40, "Cafe"));
        Assert.False(Scan(9000, "Cafe"));
        // Left the place: back to normal after the rest that follows any outside change
        Assert.False(Scan(9100, "Home"));
        Assert.True(Scan(9800, "Home"));
    }
}

public class SignalSimTests
{
    private static readonly SimAp Ap = new(0, 2, 1, 20);
    private static readonly SimScene Empty = new() { Aps = [Ap] };
    private static SimLink At(SimScene s, double x, double z = 2, double height = 1) => SignalSim.Link(s, Ap, x, z, height);

    [Fact]
    public void Free_space_matches_the_textbook()
    {
        Assert.Equal(20 - 47.26, At(Empty, 1).Rssi, 1); // 5.5 GHz at 1 m
        Assert.Equal(6.02, At(Empty, 2).Rssi - At(Empty, 4).Rssi, 2); // twice as far
        Assert.True(At(Empty with { Band = SimBand.Ghz24 }, 4).Rssi > At(Empty, 4).Rssi);
    }

    [Fact]
    public void Only_walls_in_between_cost_signal()
    {
        var s = Empty with { Walls = [new(3, 0, 3, 8, SimMaterial.Concrete), new(6, 0, 6, 1, SimMaterial.Metal)] };
        Assert.Equal(0, At(s, 2).Crossed);
        var far = At(s, 8);
        Assert.Equal((1, SignalSim.LossDb(SimMaterial.Concrete, SimBand.Ghz5)), (far.Crossed, far.ObstacleDb));
        Assert.Equal(far.ObstacleDb, At(Empty, 8).Rssi - far.Rssi, 6);
    }

    [Fact]
    public void Signal_passes_over_low_furniture()
    {
        SimScene With(double height) => Empty with { Boxes = [new(3, 2, 1, 1, height, SimMaterial.Wood)] };
        Assert.Equal(0, At(With(0.8), 6).Crossed);
        Assert.Equal(1, At(With(1.8), 6).Crossed);
        Assert.Equal(0, At(With(1.8), 2).Crossed); // stops before it
    }

    [Fact]
    public void Client_is_located_along_the_line_by_signal()
    {
        var s = Empty with { Client = new(4, 2, 1) };
        var (x, z) = SignalSim.Locate(s, Ap, At(s, 7).Rssi);
        Assert.Equal((7, 2), (Math.Round(x, 2), Math.Round(z, 2)));
        Assert.Equal(s.Width, SignalSim.Locate(s, Ap, -120).X, 1); // weaker than anywhere: stays in the room
        // On the access point itself there is no direction, but a place is still found
        Assert.InRange(SignalSim.Locate(s with { Client = new(0, 2, 1) }, Ap, -40).X, 0.1, 10);

        // Behind a wall, not far off in the open, when the signal is too weak for this side of it
        var walled = s with { Walls = [new(5, 0, 5, 8, SimMaterial.Brick)] };
        Assert.Equal(6, SignalSim.Locate(walled, Ap, At(walled, 6).Rssi).X, 2);
    }

    [Theory]
    [InlineData(0.5, "50 cm")]
    [InlineData(0.994, "99 cm")]
    [InlineData(0.996, "1.0 m")]
    [InlineData(8.23, "8.2 m")]
    public void Distance_uses_centimetres_up_close(double metres, string text) => Assert.Equal(text, SignalSim.DistanceText(metres));

    [Fact]
    public void Broken_scene_is_repaired_and_survives_saving()
    {
        var s = new SimScene
        {
            Width = double.NaN, Depth = 5, Aps = [new(99, -1, 1, 500), null!], Walls = [new(1, 1, 1, 1, default)], Boxes = null!, Client = null!
        }.Normalize();
        Assert.Equal((SimScene.MinRoom, 0, 0), (s.Width, s.Walls.Count, s.Boxes.Count));
        Assert.Equal([new SimAp(3, 0, 1, 36)], s.Aps);
        Assert.NotNull(s.Client);

        var json = JsonSerializer.Serialize(SimScene.Example);
        var back = JsonSerializer.Deserialize<SimScene>(json)!;
        Assert.Equal(json, JsonSerializer.Serialize(back));
        Assert.Equal(SimScene.Example.Walls, back.Walls);
    }
}

public class AutoSelectorTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), Lan = Guid.NewGuid();
    private static readonly DateTime T0 = new(2026, 1, 1);
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(15);
    private readonly AutoSelector _s = new();

    private static Candidate Wifi(Guid id, double score, bool healthy = true, bool failing = false, bool online = true) =>
        new(id, false, online, healthy, failing, score);
    private static Candidate Cable(bool healthy = true, bool failing = false, bool online = true) =>
        new(Lan, true, online, healthy, failing, -100);
    private Decision At(double seconds, Guid? current, params Candidate[] c) => _s.Decide(c, current, T0.AddSeconds(seconds), 6, Hold);

    [Fact]
    public void Switches_only_after_advantage_held_long_enough()
    {
        Candidate[] c = [Wifi(A, -71), Wifi(B, -64)];
        Assert.Equal(A, At(0, A, c).Target);
        Assert.Equal(A, At(14, A, c).Target);
        Assert.Equal(new Decision(B, SwitchReason.BetterSignal), At(15, A, c));
    }

    [Fact]
    public void Dip_below_threshold_restarts_the_hold_timer()
    {
        At(0, A, Wifi(A, -71), Wifi(B, -64));
        At(10, A, Wifi(A, -66), Wifi(B, -64));
        Assert.Equal(A, At(16, A, Wifi(A, -71), Wifi(B, -64)).Target);
        Assert.Equal(B, At(31, A, Wifi(A, -71), Wifi(B, -64)).Target);
    }

    [Fact]
    public void Small_advantage_never_switches()
    {
        for (var t = 0; t < 300; t += 15) Assert.Equal(A, At(t, A, Wifi(A, -70), Wifi(B, -65)).Target);
    }

    [Fact]
    public void Lost_or_failing_adapter_is_replaced_at_once()
    {
        Assert.Equal(new Decision(B, SwitchReason.Lost), At(0, A, Wifi(A, -50, online: false), Wifi(B, -80)));
        Assert.Equal(new Decision(B, SwitchReason.PingFailed), At(0, A, Wifi(A, -50, false, true), Wifi(B, -80)));
    }

    [Fact]
    public void Stays_put_when_every_ping_fails() =>
        Assert.Equal(new Decision(A, SwitchReason.None), At(0, A, Wifi(A, -60, false, true), Wifi(B, -50, false, true)));

    [Fact]
    public void Keeps_target_when_everything_is_offline() =>
        Assert.Equal(new Decision(A, SwitchReason.None), At(0, A, Wifi(A, -60, online: false)));

    [Fact]
    public void Lan_wins_immediately_and_is_never_left_for_wifi()
    {
        Assert.Equal(new Decision(Lan, SwitchReason.LanAvailable), At(0, A, Wifi(A, -40), Cable()));
        Assert.Equal(Lan, At(60, Lan, Wifi(A, -40), Cable()).Target);
    }

    [Fact]
    public void Lan_that_just_failed_must_prove_itself()
    {
        Assert.Equal(A, At(0, Lan, Wifi(A, -60), Cable(false, true)).Target);
        Assert.Equal(A, At(5, A, Wifi(A, -60), Cable()).Target);
        Assert.Equal(A, At(19, A, Wifi(A, -60), Cable()).Target);
        Assert.Equal(Lan, At(20, A, Wifi(A, -60), Cable()).Target);
    }

    [Fact]
    public void Score_difference_equals_rssi_difference_when_the_rest_is_equal() =>
        Assert.Equal(6, AutoSelector.ScoreWifi(-60, 400, 10, 0) - AutoSelector.ScoreWifi(-66, 400, 10, 0), 6);
}

public class ComparerTests
{
    private static AdapterInfo Adapter(int rssi, double ping, bool online = true, ulong mbps = 200) => new()
    {
        Id = Guid.NewGuid(), Index = 1, Name = "x", Model = "x", Kind = AdapterKind.WifiInternal, IsPhysical = true,
        State = online ? LinkState.Connected : LinkState.Disconnected,
        IPv4 = online ? System.Net.IPAddress.Loopback : null, HasGateway = online, RxBps = mbps * 1_000_000,
        Wifi = new WifiInfo("", "", null, "", 50, rssi), Ping = new PingInfo((int)ping, ping, 1, 0)
    };
    private static SpeedState Speed(double down, double up) => new() { Phase = SpeedPhase.Done, DownMbps = down, UpMbps = up };

    [Fact]
    public void Speeds_from_different_servers_are_not_compared()
    {
        SpeedState fast = Speed(900, 900), slow = Speed(50, 50);
        (fast.Server, slow.Server) = ("Cloudflare", "Apple");
        var r = AdapterComparer.Compare(Adapter(-60, 20), fast, Adapter(-60, 20), slow);
        Assert.Equal(0, r.Winner);
        Assert.True(r.Preliminary);
        slow.Server = "Cloudflare";
        Assert.Equal(-1, AdapterComparer.Compare(Adapter(-60, 20), fast, Adapter(-60, 20), slow).Winner);
    }

    [Fact]
    public void Real_speed_beats_signal_strength()
    {
        AdapterInfo a = Adapter(-50, 20), b = Adapter(-70, 20);
        Assert.Equal(1, AdapterComparer.Compare(a, Speed(50, 50), b, Speed(100, 50)).Winner);
        Assert.Equal(-1, AdapterComparer.Compare(b, Speed(100, 50), a, Speed(50, 50)).Winner); // same answer swapped
    }

    [Fact]
    public void Equal_adapters_tie_and_untested_is_preliminary()
    {
        var r = AdapterComparer.Compare(Adapter(-60, 20), null, Adapter(-60, 21), Speed(100, 100));
        Assert.Equal(0, r.Winner);
        Assert.True(r.Preliminary);
    }

    [Fact]
    public void Online_adapter_wins_over_offline_one()
    {
        var r = AdapterComparer.Compare(Adapter(-40, 5, false), Speed(900, 900), Adapter(-80, 90), null);
        Assert.Equal(1, r.Winner);
        Assert.True(r.OnlyOneOnline);
        Assert.Null(AdapterComparer.Compare(Adapter(-40, 5, false), null, Adapter(-40, 5, false), null).Winner);
    }
}

public class MiscTests
{
    [Theory]
    [InlineData(2412, 1, "2.4 GHz")]
    [InlineData(2472, 13, "2.4 GHz")]
    [InlineData(2484, 14, "2.4 GHz")]
    [InlineData(5180, 36, "5 GHz")]
    [InlineData(5885, 177, "5 GHz")]
    [InlineData(5955, 1, "6 GHz")]
    [InlineData(7115, 233, "6 GHz")]
    public void Frequency_maps_to_channel_and_band(int mhz, int channel, string band)
    {
        Assert.Equal(channel, WifiText.Channel(mhz));
        Assert.Equal(band, WifiText.Band(mhz, channel));
    }

    [Theory]
    [InlineData(0u, 0u, 50u)]
    [InlineData(256u, 0u, 271u)] // static gateway on the target: the others must rise above 5 + 256
    [InlineData(0u, 256u, 50u)]
    public void Other_metric_always_loses_to_target(uint targetRoute, uint otherRoute, uint expected)
    {
        var m = MetricService.OtherMetric(new Settings(), targetRoute, otherRoute);
        Assert.Equal(expected, m);
        Assert.True(m + otherRoute > 5 + targetRoute);
    }

    [Fact]
    public void Ping_stats()
    {
        var p = new PingStats();
        foreach (var v in new int?[] { 10, 14, null, 12 }) p.Add(v);
        Assert.Equal(12, p.Info!.AvgMs);
        Assert.Equal(3, p.Info.JitterMs);
        Assert.Equal(25, p.Info.LossPercent);
        Assert.Equal(0, p.ConsecutiveFails);
    }

    [Fact]
    public void Speed_average_ignores_warmup_and_live_uses_last_second()
    {
        var m = new SpeedMeter();
        long bytes = 0;
        for (var i = 1; i <= 20; i++) // 0.5 s steps: slow for 2 s, 80 Mbps until 9 s, then 160 Mbps
        {
            bytes += i <= 4 ? 100_000 : i <= 18 ? 5_000_000 : 10_000_000;
            m.Add(i * 0.5, bytes);
        }
        Assert.Equal(160, m.LiveMbps, 3);
        Assert.Equal(90, m.AverageMbps, 3);
    }

    [Fact]
    public void Retry_delay_follows_the_server_within_limits()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        double Seconds(RetryConditionHeaderValue? h) => SpeedTest.RetryDelay(h, now).TotalSeconds;
        Assert.Equal(60, Seconds(null));
        Assert.Equal(90, Seconds(new(TimeSpan.FromSeconds(90))));
        Assert.Equal(120, Seconds(new(now.AddSeconds(120))));
        Assert.Equal(5, Seconds(new(now.AddSeconds(-10))));
        Assert.Equal(3600, Seconds(new(TimeSpan.FromDays(1))));
    }

    [Fact]
    public void Pings_stay_paused_while_the_line_settles_after_a_speed_test()
    {
        var m = new NetMonitor(new Settings());
        m.SpeedTesting = false;
        Assert.False(m.PingsPaused); // no test has run
        m.SpeedTesting = true;
        Assert.True(m.PingsPaused);
        m.SpeedTesting = false;
        Assert.True(m.PingsPaused);
    }

    [Theory]
    //          auto   window battery screen off
    [InlineData(true, false, false, false, 15)]
    [InlineData(true, false, true, false, 60)]
    [InlineData(true, false, false, true, 60)]
    [InlineData(true, false, true, true, 300)]
    [InlineData(false, false, false, false, 60)]
    [InlineData(true, true, true, false, 2)]
    [InlineData(true, true, true, true, 300)] // a window nobody can see
    public void Refreshes_are_rare_when_nobody_is_looking(bool auto, bool window, bool battery, bool displayOff, int seconds)
    {
        var s = new Settings { Mode = auto ? SelectionMode.Auto : SelectionMode.Manual };
        Assert.Equal(seconds, NetMonitor.RefreshInterval(s, window, battery, displayOff).TotalSeconds);
        s.TrayRefreshSeconds = 300; // a slower choice of the user is never shortened
        if (!window) Assert.Equal(300, NetMonitor.RefreshInterval(s, window, battery, displayOff).TotalSeconds);
    }

    [Fact]
    public void Bad_settings_are_clamped()
    {
        var s = new Settings { Language = "xx", UiRefreshSeconds = 0, PreferredMetric = 60, OtherMetric = 50 };
        s.Normalize();
        Assert.Equal(("en", 1), (s.Language, s.UiRefreshSeconds));
        Assert.True(s.OtherMetric > s.PreferredMetric);
    }
}
