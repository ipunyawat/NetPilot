using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NetPilot.Core;
using SelectionMode = NetPilot.Core.SelectionMode;
using NetPilot.Native;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace NetPilot.UI;

public sealed record AdapterChoice(Guid Id, string Name);

public sealed class ProfileChoice(string name)
{
    public string Name { get; } = name;
    public bool Checked { get; set; }
}

public sealed record NetworkRow(string Title, string Detail, int Rssi, string Others, string StateText, string? Profile, string Ssid = "")
{
    public string RssiText => $"{Rssi} dBm";
    public Brush Brush => Signal.BrushFor(Rssi);
    public Visibility ConnectVisibility => Profile is null ? Visibility.Collapsed : Visibility.Visible;
}

public partial class MainWindow
{
    private readonly NetMonitor _monitor;
    private readonly Settings _settings;
    private readonly TrayController _tray;
    private readonly ObservableCollection<AdapterViewModel> _adapters = [];
    private List<AdapterChoice> _wifi = [];
    private readonly bool _ready;
    private int _networkRequest;
    /// <summary>Set while code, not the user, moves a switch. Checked/Unchecked is used rather than Click because
    /// assistive technology toggles switches without raising Click.</summary>
    private bool _syncing;

    public MainWindow(NetMonitor monitor, Settings settings, TrayController tray)
    {
        _monitor = monitor;
        _settings = settings;
        _tray = tray;
        ApplicationThemeManager.ApplySystemTheme();
        InitializeComponent();
        SystemThemeWatcher.Watch(this);
        AdapterItems.ItemsSource = _adapters;

        ShowAll.IsChecked = settings.ShowAllAdapters;
        LanguageBox.SelectedIndex = settings.Language == "en" ? 1 : 0;
        VersionText.Text = "NetPilot " + typeof(App).Assembly.GetName().Version!.ToString(3);
        AddNumber("set.ui", 1, 30, () => settings.UiRefreshSeconds, (s, v) => s.UiRefreshSeconds = (int)v);
        AddNumber("set.tray", 5, 300, () => settings.TrayRefreshSeconds, (s, v) => s.TrayRefreshSeconds = (int)v);
        AddNumber("set.threshold", 1, 30, () => settings.SwitchThresholdDb, (s, v) => s.SwitchThresholdDb = v);
        AddNumber("set.hold", 0, 300, () => settings.SwitchHoldSeconds, (s, v) => s.SwitchHoldSeconds = (int)v);
        AddNumber("set.low", 1, 1000, () => settings.PreferredMetric, (s, v) => s.PreferredMetric = (uint)v);
        AddNumber("set.high", 2, 9000, () => settings.OtherMetric, (s, v) => s.OtherMetric = (uint)v);
        if (Settings.Portable)
        {
            Startup.IsEnabled = false;
            StartupInfo.SetResourceReference(TextBlock.TextProperty, "S.set.startup.portable");
        }
        else RefreshStartup();
        _ready = true;

        monitor.Wlan.ScanCompleted += OnScanCompleted;
        Closed += (_, _) =>
        {
            monitor.Wlan.ScanCompleted -= OnScanCompleted;
            _speedCancel?.Cancel();
            _countdown.Stop();
            SaveScene();
        };
        Simulation.Load(settings.Simulation);
        Simulation.SceneChanged += scene =>
        {
            _unsavedScene = scene;
            _sceneSave.Stop();
            _sceneSave.Start();
        };
        _sceneSave.Tick += (_, _) => SaveScene();
        _countdown.Tick += (_, _) => RefreshSpeed();
    }

    private void AddNumber(string key, double min, double max, Func<double> get, Action<Settings, double> set)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        var label = new TextBlock { Style = (Style)FindResource("SettingLabel") };
        label.SetResourceReference(TextBlock.TextProperty, "S." + key);
        var box = new NumberBox { Minimum = min, Maximum = max, Value = get(), SmallChange = 1, MaxDecimalPlaces = 0, ClearButtonEnabled = false };
        box.SetResourceReference(AutomationProperties.NameProperty, "S." + key);
        box.ValueChanged += (_, _) =>
        {
            if (_ready && box.Value is { } v && v != get()) _monitor.UpdateSettings(s => set(s, v));
        };
        Grid.SetColumn(box, 1);
        row.Children.Add(label);
        row.Children.Add(box);
        Numbers.Children.Add(row);
    }

    public void Render(Snapshot s)
    {
        AdapterList.Sync(_adapters, s.Adapters.Where(a => a.IsPhysical || ShowAll.IsChecked == true), s.Target);
        RefreshSpeed();
        _syncing = true;
        Auto.IsChecked = s.Mode == SelectionMode.Auto;
        AutoNetwork.IsChecked = _settings.AutoNetwork;
        AutoNetwork.IsEnabled = s.Mode == SelectionMode.Auto;
        _syncing = false;
        Tunnel.Message = s.TunnelName is { } t ? L.F("tunnel", t) : "";
        Tunnel.IsOpen = s.TunnelName is not null;
        LocationRow.Visibility = s.LocationBlocked ? Visibility.Visible : Visibility.Collapsed;

        var wifi = s.Adapters.Where(a => a.IsPhysical && a.IsWifi).Select(a => new AdapterChoice(a.Id, a.Name)).ToList();
        if (!wifi.SequenceEqual(_wifi)) SetWifiAdapters(wifi);
        SetComparable([.. s.Adapters.Where(a => a.IsPhysical).Select(a => new AdapterChoice(a.Id, a.Name))]);
        RenderCompare();
        var real = s.Adapters.Where(a => a.IsPhysical && a.Wifi is not null).OrderByDescending(a => a.IsActive).FirstOrDefault();
        Simulation.SetMeasured(real?.Name ?? "", real?.Wifi);
    }

    /// <summary>Dragging changes the scene many times a second; it is written once things have settled.</summary>
    private readonly DispatcherTimer _sceneSave = new() { Interval = TimeSpan.FromSeconds(1) };
    private SimScene? _unsavedScene;

    private void SaveScene()
    {
        _sceneSave.Stop();
        if (_unsavedScene is not { } scene) return;
        _unsavedScene = null;
        _monitor.UpdateSettings(s => s.Simulation = scene);
    }

    private CancellationTokenSource? _speedCancel;
    /// <summary>Runs only while every speed test server is refusing, to count down to the next try.</summary>
    private readonly DispatcherTimer _countdown = new() { Interval = TimeSpan.FromSeconds(1) };

    private void RefreshSpeed()
    {
        foreach (var a in _adapters) a.SetSpeed(_monitor.SpeedResults.GetValueOrDefault(a.Id), _speedCancel is not null);
        _countdown.IsEnabled = SpeedTest.BlockedUntil is not null && IsLoaded;
        RenderCompare();
    }

    private async void OnSpeedTest(object sender, RoutedEventArgs e)
    {
        if (_speedCancel is { } running) { running.Cancel(); return; }
        await RunSpeedTest((Guid)((FrameworkElement)sender).Tag);
    }

    /// <returns>false when the test was cancelled or could not start.</returns>
    private async Task<bool> RunSpeedTest(Guid id, string? server = null)
    {
        if (_adapters.FirstOrDefault(a => a.Id == id)?.Info is not { IPv4: { } source } info) return false;

        var previous = _monitor.SpeedResults.GetValueOrDefault(id);
        var state = _monitor.SpeedResults[id] = new SpeedState();
        using var cancel = _speedCancel = new CancellationTokenSource();
        _monitor.SpeedTesting = true;
        RefreshSpeed();
        try
        {
            await SpeedTest.Run(source, info.Index, state, RefreshSpeed, server, cancel.Token);
            Log.Info($"Speed test {info.Name} ({state.Server}): down {state.DownMbps:0.0} Mbps, up {state.UpMbps:0.0} Mbps, {state.BytesUsed / 1e6:0} MB used");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (previous is null) _monitor.SpeedResults.Remove(id);
            else _monitor.SpeedResults[id] = previous;
            return false;
        }
        catch (Exception ex)
        {
            state.Phase = SpeedPhase.Failed;
            state.RetryAt = (ex as RateLimitedException)?.RetryAt;
            state.DownMbps = state.UpMbps = null;
            state.Points = [];
            Log.Error($"Speed test on {info.Name} failed", ex);
        }
        finally
        {
            _speedCancel = null;
            _monitor.SpeedTesting = false;
            RefreshSpeed();
        }
        return true;
    }

    private void OnSelect(object sender, RoutedEventArgs e) => _monitor.Select((Guid)((FrameworkElement)sender).Tag);
    private void OnAuto(object sender, RoutedEventArgs e) { if (!_syncing) _monitor.SetAuto(Auto.IsChecked == true); }

    private void OnAutoNetwork(object sender, RoutedEventArgs e) { if (!_syncing) _monitor.SetAutoNetwork(AutoNetwork.IsChecked == true); }

    private void OnShowAll(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var on = ShowAll.IsChecked == true;
        _monitor.UpdateSettings(s => s.ShowAllAdapters = on);
    }

    private async void OnReset(object sender, RoutedEventArgs e)
    {
        var ok = await _monitor.ResetMetrics();
        Notify(L.T(ok ? "reset.ok" : "reset.fail"), ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private void Notify(string message, InfoBarSeverity severity)
    {
        Notice.Message = message;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    // ---- Wi-Fi networks and profiles ----

    private Guid? NetId => (NetAdapter.SelectedItem as AdapterChoice)?.Id;

    private void SetWifiAdapters(List<AdapterChoice> wifi)
    {
        var keep = NetId;
        _wifi = wifi;
        NetAdapter.ItemsSource = wifi;
        NetAdapter.SelectedItem = wifi.FirstOrDefault(w => w.Id == keep) ?? wifi.FirstOrDefault();
        if (wifi.Count > 0) return;
        NetItems.ItemsSource = null;
        ShowNetEmpty("net.noWifi");
        FillCopySources();
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || e.OriginalSource != Tabs) return;
        if (Tabs.SelectedIndex == 1) StartScan();
        else RenderCompare();
    }

    private void OnNetAdapterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NetId is null) return;
        FillCopySources();
        _ = LoadNetworks();
    }

    private void OnScan(object sender, RoutedEventArgs e) => StartScan();

    /// <summary>Scans on every Wi-Fi adapter, so the comparison column is equally fresh.</summary>
    private async void StartScan()
    {
        if (_wifi.Count == 0 || !ScanButton.IsEnabled) return;
        ScanButton.IsEnabled = false;
        ScanButton.Content = L.T("net.scanning");
        _ = LoadNetworks();
        var ids = _wifi.Select(w => w.Id).ToList();
        await Task.Run(() =>
        {
            foreach (var id in ids)
                try { _monitor.Wlan.Scan(id); }
                catch (Win32Exception e) { Log.Error("Scan failed", e); }
        });
        await Task.Delay(4500); // drivers must finish a scan within 4 seconds
        ScanButton.SetResourceReference(ContentProperty, "S.net.scan");
        ScanButton.IsEnabled = true;
        await LoadNetworks();
    }

    private void OnScanCompleted(Guid id) => Dispatcher.BeginInvoke(() => { if (Tabs.SelectedIndex == 1) _ = LoadNetworks(); });

    private async Task LoadNetworks()
    {
        if (NetId is not { } id) return;
        var request = ++_networkRequest;
        var wifi = _wifi;
        try
        {
            var rows = await Task.Run(() => BuildRows(id, wifi));
            if (request != _networkRequest) return; // a newer request is already running
            NetItems.ItemsSource = rows;
            if (rows.Count == 0) ShowNetEmpty("net.empty");
            else NetEmpty.Visibility = Visibility.Collapsed;
        }
        catch (Win32Exception e)
        {
            Log.Error("Reading networks failed", e);
            if (request != _networkRequest) return;
            NetItems.ItemsSource = null;
            ShowNetEmpty(e.NativeErrorCode == WlanClient.ACCESS_DENIED ? "location" : "net.empty");
        }
    }

    private void ShowNetEmpty(string key)
    {
        NetEmpty.SetResourceReference(TextBlock.TextProperty, "S." + key);
        NetEmpty.Visibility = Visibility.Visible;
    }

    private static Dictionary<(string Ssid, string Band), WlanBss> Strongest(List<WlanBss> list) => list
        .GroupBy(b => (b.Ssid, WifiText.Band(b.FrequencyMhz, null)))
        .ToDictionary(g => g.Key, g => g.MaxBy(b => b.Rssi)!);

    /// <summary>One row per SSID and band, with the same network's signal on the other adapters alongside.</summary>
    private List<NetworkRow> BuildRows(Guid id, List<AdapterChoice> wifi)
    {
        var wlan = _monitor.Wlan;
        var mine = Strongest(wlan.GetBssList(id));
        var others = new List<(string Name, Dictionary<(string Ssid, string Band), WlanBss> Seen)>();
        foreach (var w in wifi.Where(w => w.Id != id))
            try { others.Add((w.Name, Strongest(wlan.GetBssList(w.Id)))); }
            catch (Win32Exception e) { Log.Error($"Reading networks on {w.Name} failed", e); }
        var known = wlan.GetNetworks(id).Where(n => n.HasProfile || n.Connected).GroupBy(n => n.Ssid)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(n => n.Connected).First());

        return [.. mine.OrderByDescending(x => x.Value.Rssi).Select(x =>
        {
            var b = x.Value;
            var hidden = x.Key.Ssid.Trim('\0').Length == 0;
            var n = hidden ? null : known.GetValueOrDefault(x.Key.Ssid);
            return new NetworkRow(
                hidden ? L.T("net.hidden") : x.Key.Ssid.Trim(),
                $"{x.Key.Band} · ch {WifiText.Channel(b.FrequencyMhz)} · {WifiText.Standard(b.PhyType)}", b.Rssi,
                string.Join("\n", others.Select(o => o.Seen.TryGetValue(x.Key, out var ob)
                    ? $"{o.Name}: {ob.Rssi} dBm" : L.F("net.notSeen", o.Name))),
                n is null ? L.T("net.noProfile") : n.Connected ? L.T("net.connected") : "",
                n is { Connected: false } ? n.Profile : null, x.Key.Ssid);
        })];
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (NetId is not { } id || ((FrameworkElement)sender).Tag is not NetworkRow { Profile: { } profile, Ssid: var ssid }) return;
        try
        {
            _monitor.UserPickedNetwork(id, ssid);
            await Task.Run(() => _monitor.Wlan.Connect(id, profile));
            Notify(L.F("net.connecting", profile.Trim()), InfoBarSeverity.Informational);
            await Task.Delay(5000);
            await LoadNetworks();
        }
        catch (Win32Exception ex)
        {
            Log.Error("Connect failed", ex);
            Notify(L.F("error", ex.Message), InfoBarSeverity.Error);
        }
    }

    private void FillCopySources()
    {
        var sources = _wifi.Where(w => w.Id != NetId).ToList();
        var keep = (CopySource.SelectedItem as AdapterChoice)?.Id;
        CopySource.ItemsSource = sources;
        CopySource.SelectedItem = sources.FirstOrDefault(s => s.Id == keep) ?? sources.FirstOrDefault();
        CopyPanel.Visibility = sources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (sources.Count == 0) ShowCopyInfo("copy.needTwo");
        else LoadProfiles();
    }

    private void ShowCopyInfo(string? key)
    {
        if (key is not null) CopyInfo.SetResourceReference(TextBlock.TextProperty, "S." + key);
        CopyInfo.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCopySourceChanged(object sender, SelectionChangedEventArgs e) => LoadProfiles();

    private async void LoadProfiles()
    {
        if (NetId is not { } to || (CopySource.SelectedItem as AdapterChoice)?.Id is not { } from) return;
        try
        {
            var missing = await Task.Run(() =>
            {
                var have = _monitor.Wlan.GetProfiles(to).Select(p => p.Name).ToHashSet();
                return _monitor.Wlan.GetProfiles(from).Where(p => !p.IsGroupPolicy && !have.Contains(p.Name))
                    .Select(p => new ProfileChoice(p.Name)).ToList();
            });
            if (NetId != to) return;
            ProfileItems.ItemsSource = missing;
            CopyButton.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowCopyInfo(missing.Count > 0 ? null : "copy.nothing");
        }
        catch (Win32Exception ex) { Log.Error("Reading profiles failed", ex); }
    }

    private async void OnCopy(object sender, RoutedEventArgs e)
    {
        if (NetId is not { } to || (CopySource.SelectedItem as AdapterChoice)?.Id is not { } from) return;
        if (ProfileItems.ItemsSource is not IEnumerable<ProfileChoice> choices) return;
        var names = choices.Where(p => p.Checked).Select(p => p.Name).ToList();
        if (names.Count == 0) return;
        var copied = 0;
        var failed = new List<string>();
        await Task.Run(() =>
        {
            foreach (var name in names)
                try { if (_monitor.Wlan.CopyProfile(from, to, name)) copied++; }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    failed.Add(name.Trim());
                    Log.Error("Copying a Wi-Fi profile failed", ex);
                }
        });
        Log.Info($"Copied {copied} Wi-Fi profile(s), {failed.Count} failed");
        if (failed.Count == 0) Notify(L.F("copy.done", copied), InfoBarSeverity.Success);
        else Notify(L.F("copy.failed", copied, string.Join(", ", failed)), InfoBarSeverity.Error);
        LoadProfiles();
        _ = LoadNetworks();
    }

    // ---- Settings ----

    public async void RefreshStartup()
    {
        var on = await Task.Run(() => Deployment.StartupEnabled);
        _syncing = true;
        Startup.IsChecked = on;
        _syncing = false;
    }

    private void OnStartup(object sender, RoutedEventArgs e) { if (!_syncing) _tray.SetStartup(Startup.IsChecked == true); }

    private void OnLanguage(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || (LanguageBox.SelectedItem as ComboBoxItem)?.Tag is not string lang) return;
        L.Apply(lang);
        _monitor.UpdateSettings(s => s.Language = lang);
        if (_monitor.Latest is { } snapshot) Render(snapshot);
        Simulation.Refresh();
    }

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Log.Folder);
        Process.Start(new ProcessStartInfo(Log.Folder) { UseShellExecute = true });
    }

    private void OnOpenLocation(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("ms-settings:privacy-location") { UseShellExecute = true });
}
