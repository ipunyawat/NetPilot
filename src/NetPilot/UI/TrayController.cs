using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using NetPilot.Core;
using NetPilot.Native;
using SelectionMode = NetPilot.Core.SelectionMode;

namespace NetPilot.UI;

/// <summary>Owns the tray icon, menu and notifications, and creates windows only while they are needed.</summary>
public sealed class TrayController : IDisposable
{
    [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    private readonly NetMonitor _monitor;
    private readonly Settings _settings;
    private readonly TaskbarIcon _icon;
    private readonly System.Windows.Threading.DispatcherTimer _trim;
    private MainWindow? _main;
    private FlyoutWindow? _flyout;
    private DateTime _flyoutClosed;

    public TrayController(NetMonitor monitor, Settings settings)
    {
        _monitor = monitor;
        _settings = settings;
        _icon = new TaskbarIcon
        {
            ToolTipText = "NetPilot",
            NoLeftClickDelay = true,
            Icon = TrayIconRenderer.For(null),
            ContextMenu = new ContextMenu()
        };
        _icon.TrayLeftMouseUp += (_, _) => ToggleFlyout();
        _icon.ContextMenu.Opened += (_, _) => FillMenu(_icon.ContextMenu);
        FillMenu(_icon.ContextMenu);
        _icon.ForceCreate(enablesEfficiencyMode: false);

        _trim = new() { Interval = TimeSpan.FromSeconds(5) };
        _trim.Tick += (_, _) => { _trim.Stop(); ReleaseMemory(); };
        _trim.Start();
        Power.SetEfficient(true);

        monitor.Updated += s => _icon.Dispatcher.BeginInvoke(() => OnUpdated(s));
        monitor.AutoSwitched += (from, to, why) => _icon.Dispatcher.BeginInvoke(() =>
            Toast(L.F("toast.switched", to.Name), L.F("why." + why, from?.Name ?? "")));
        monitor.NetworkSwitched += (a, r) => _icon.Dispatcher.BeginInvoke(() =>
            Toast(a.Name, r.Success ? L.F("toast.network", r.To.Trim()) : L.F("toast.network.failed", r.To.Trim(), r.From.Trim())));
        monitor.AdapterArrived += a => _icon.Dispatcher.BeginInvoke(() =>
            Toast(L.F("toast.arrived", a.Name), $"{L.T("kind." + a.Kind)} · {a.Model}"));
    }

    private void OnUpdated(Snapshot s)
    {
        var a = s.Active;
        _icon.Icon = TrayIconRenderer.For(a);
        var tip = a is null ? L.T("none") : string.Join(" · ", new[]
        {
            a.Name, a.Wifi is { } w ? $"{w.Rssi} dBm" : "", a.Ping?.LastMs is { } ms ? $"{ms} ms" : ""
        }.Where(x => x.Length > 0));
        _icon.ToolTipText = tip.Length > 120 ? tip[..120] : tip;
        _flyout?.Render(s);
        if (_main is { WindowState: not WindowState.Minimized }) _main.Render(s);
    }

    private void FillMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        void Add(string key, Action click, bool? check = null)
        {
            var item = new MenuItem { Header = L.T(key), IsCheckable = check is not null, IsChecked = check ?? false };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        Add("menu.open", ShowMainWindow);
        menu.Items.Add(new Separator());
        var auto = _settings.Mode == SelectionMode.Auto;
        Add("auto", () => _monitor.SetAuto(!auto), auto);
        Add("menu.reset", ResetMetrics);
        if (!Settings.Portable)
        {
            var startup = Deployment.StartupEnabled;
            Add("set.startup", () => SetStartup(!startup), startup);
        }
        menu.Items.Add(new Separator());
        Add("menu.exit", () => Application.Current.Shutdown());
    }

    public async void ResetMetrics() =>
        Toast("NetPilot", L.T(await _monitor.ResetMetrics() ? "reset.ok" : "reset.fail"));

    public async void SetStartup(bool on)
    {
        bool ok;
        try { ok = await Task.Run(() => Deployment.SetStartup(on)); }
        catch (Exception e) { Log.Error("Start with Windows failed", e); ok = false; }
        if (!ok) Toast("NetPilot", L.T("set.startup.fail"));
        _main?.RefreshStartup();
    }

    private void Toast(string title, string text) => _icon.ShowNotification(title, text, NotificationIcon.Info);

    private void ToggleFlyout()
    {
        // Clicking the icon first deactivates (closes) an open flyout; don't reopen it with the same click.
        if (_flyout is not null || DateTime.UtcNow - _flyoutClosed < TimeSpan.FromMilliseconds(300)) return;
        _flyout = new FlyoutWindow(_monitor, ShowMainWindow);
        _flyout.Closed += (_, _) => { _flyout = null; _flyoutClosed = DateTime.UtcNow; WindowsChanged(); };
        if (_monitor.Latest is { } s) _flyout.Render(s);
        _flyout.Show();
        _flyout.Activate();
        WindowsChanged();
    }

    public void ShowMainWindow()
    {
        if (_main is null)
        {
            _main = new MainWindow(_monitor, _settings, this);
            _main.Closed += (_, _) => { _main = null; WindowsChanged(); };
            _main.StateChanged += (_, _) => WindowsChanged();
            if (_monitor.Latest is { } s) _main.Render(s);
            _main.Show();
        }
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
        WindowsChanged();
    }

    private void WindowsChanged()
    {
        var visible = _flyout is not null || _main is { WindowState: not WindowState.Minimized };
        Power.SetEfficient(!visible);
        _monitor.UiVisible = visible;
        _trim.Stop();
        if (!visible) _trim.Start();
    }

    /// <summary>Back in the tray: drop the closed window's memory instead of holding it until the next GC.</summary>
    private static void ReleaseMemory()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        EmptyWorkingSet(GetCurrentProcess());
    }

    public void Dispose() => _icon.Dispose();
}
