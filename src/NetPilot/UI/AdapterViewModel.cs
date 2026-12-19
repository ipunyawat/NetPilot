using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using NetPilot.Core;
using Wpf.Ui.Controls;

namespace NetPilot.UI;

public sealed class AdapterViewModel(AdapterInfo info, bool selected) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public AdapterInfo Info { get; private set; } = info;
    private bool _selected = selected;

    public void Update(AdapterInfo info, bool selected)
    {
        Info = info;
        _selected = selected;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // null = every property
    }

    private SpeedState? _speed;
    private bool _speedBusy;

    /// <param name="busy">A test is running on some adapter; only one may run at a time.</param>
    public void SetSpeed(SpeedState? speed, bool busy)
    {
        if (speed is null && _speed is null && busy == _speedBusy) return;
        _speed = speed;
        _speedBusy = busy;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private bool SpeedRunning => _speed is { Running: true };
    public Visibility SpeedVisibility => Show(Info.IsPhysical && (Info.Online || SpeedRunning));
    public Visibility SpeedResultVisibility => Show(_speed is not null);
    public bool CanTestSpeed => SpeedRunning || (!_speedBusy && SpeedTest.BlockedUntil is null);
    public string SpeedButton => L.T(SpeedRunning ? "speedtest.stop" : "speedtest.run");
    public string SpeedButtonName => $"{SpeedButton} {Info.Name}";
    public string DownText => Mbps(_speed?.DownMbps);
    public string UpText => Mbps(_speed?.UpMbps);
    public IReadOnlyList<double>? SpeedPoints => _speed?.Points;
    public string SpeedStatus => _speed switch
    {
        null => L.T("speedtest.hint"),
        { Phase: SpeedPhase.Done } s => L.F("speedtest.done", s.FinishedAt.ToString("HH:mm"), s.BytesUsed / 1e6, s.Server),
        { RetryAt: { } at } => LimitedText(at),
        { } s => L.T("speedtest." + s.Phase)
    };
    public static string LimitedText(DateTime retryAt) => retryAt - DateTime.Now is { Ticks: > 0 } left
        ? L.F("speedtest.Limited", $"{(int)left.TotalMinutes}:{left.Seconds:00}") : L.T("speedtest.retry");
    private static string Mbps(double? v) => v switch { null => "–", < 10 => $"{v:0.0}", _ => $"{v:0}" };

    public Guid Id => Info.Id;
    public string Name => Info.Name;
    public string Subtitle => $"{L.T("kind." + Info.Kind)} · {Info.Model}";
    public SymbolRegular Icon => Info.Kind switch
    {
        AdapterKind.WifiInternal => SymbolRegular.Wifi124,
        AdapterKind.WifiUsb => SymbolRegular.UsbStick24,
        AdapterKind.Lan or AdapterKind.LanUsb => SymbolRegular.PlugConnected24,
        _ => SymbolRegular.VirtualNetwork20
    };

    public string Status
    {
        get
        {
            if (Info.State != LinkState.Connected) return L.T("state." + Info.State);
            if (Info.IsPhysical && !Info.Online) return L.T("noGateway");
            if (Info.Wifi is not { } w) return L.T("state.Connected");
            var parts = new[] { w.Ssid, w.Band, w.Channel is { } c ? $"ch {c}" : "", w.Standard };
            return string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
        }
    }

    public Visibility ActiveVisibility => Show(Info.IsActive);
    public Visibility SelectedVisibility => Show(_selected && !Info.IsActive);
    public Visibility StatsVisibility => Show(Info.IsPhysical && Info.State == LinkState.Connected);
    public Visibility WifiVisibility => Show(Info.Wifi is not null);
    public Visibility UseVisibility => Show(Info.IsPhysical && !(_selected && Info.IsActive));
    public bool CanUse => Info.Online;
    public string UseName => L.F("use.named", Info.Name);

    public double Quality => Info.Wifi?.Quality ?? 0;
    public string SignalText => Info.Wifi is { } w ? $"{w.Quality}% · {w.Rssi} dBm" : "";
    public Brush SignalBrush => Signal.BrushFor(Info.Wifi?.Rssi);
    public IReadOnlyList<Sample> History => Info.RssiHistory;

    public string SpeedText => $"{Speed(Info.RxBps)} / {Speed(Info.TxBps)}";
    public string PingText => Info.Ping switch
    {
        null => "–",
        { LastMs: null } => L.T("ping.fail"),
        { } p => $"{p.LastMs} ms / {(p.JitterMs is { } j ? $"{j:0.0} ms" : "–")}"
            + (p.LossPercent > 0 ? " · " + L.F("loss", p.LossPercent) : "")
    };
    public string MetricText => Info.Metric is not { } m ? "–" : Info.AutoMetric ? L.F("metric.auto", m) : m.ToString();

    public string FlyoutText => !Info.Online ? Status
        : string.Join(" · ", new[]
        {
            Info.Wifi is { } w ? $"{w.Rssi} dBm" : Speed(Info.RxBps),
            Info.Ping?.LastMs is { } ms ? $"{ms} ms" : "",
            Info.Wifi?.Ssid.Trim() ?? ""
        }.Where(s => s.Length > 0));

    private static Visibility Show(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
    private static string Speed(ulong bps) => bps switch
    {
        0 => "–",
        >= 1_000_000_000 => $"{bps / 1e9:0.##} Gbps",
        _ => $"{bps / 1e6:0} Mbps"
    };
}

public static class Signal
{
    private static readonly Brush Good = Frozen(0x2E, 0xA0, 0x43), Fair = Frozen(0xD9, 0x8E, 0x04), Weak = Frozen(0xD1, 0x3B, 0x3B);
    public static Brush BrushFor(int? rssi) => rssi switch { >= -62 => Good, >= -73 => Fair, _ => Weak };
    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }
}

public static class AdapterList
{
    /// <summary>Keeps the list in step with a snapshot without recreating rows, so focus and hover survive a refresh.</summary>
    public static void Sync(ObservableCollection<AdapterViewModel> list, IEnumerable<AdapterInfo> adapters, Guid? target)
    {
        var want = adapters.ToList();
        for (var i = 0; i < want.Count; i++)
        {
            var old = -1;
            for (var j = i; j < list.Count; j++)
                if (list[j].Id == want[i].Id) { old = j; break; }
            if (old < 0) { list.Insert(i, new AdapterViewModel(want[i], want[i].Id == target)); continue; }
            if (old != i) list.Move(old, i);
            list[i].Update(want[i], want[i].Id == target);
        }
        while (list.Count > want.Count) list.RemoveAt(list.Count - 1);
    }
}
