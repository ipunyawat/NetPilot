using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NetPilot.Core;
using NetPilot.UI;
using Wpf.Ui.Appearance;

namespace NetPilot;

public partial class App : Application
{
    public bool ShowWindowAtStart { get; init; }
    private Settings _settings = null!;
    private NetMonitor _monitor = null!;
    private TrayController _tray = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Small, mostly static UI: software rendering avoids loading the GPU driver into a background app.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        DispatcherUnhandledException += (_, a) => { Log.Error("UI error", a.Exception); a.Handled = true; };

        _settings = Settings.Load();
        L.Apply(_settings.Language);
        ApplicationThemeManager.ApplySystemTheme();

        _monitor = new NetMonitor(_settings);
        _tray = new TrayController(_monitor, _settings);
        _monitor.Start();
        if (ShowWindowAtStart) _tray.ShowMainWindow();

        Program.Listen(Program.ShowEvent, () => Dispatcher.BeginInvoke(_tray.ShowMainWindow));
        Program.Listen(Program.ExitEvent, () => Dispatcher.BeginInvoke(() => Shutdown()));
        Program.Listen(Program.ResetEvent, () => _ = _monitor.ResetMetrics());
        Log.Info($"Started {Environment.ProcessPath}, mode {_settings.Mode}");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray.Dispose();
        _monitor.Dispose();
        Log.Info("Exited");
        base.OnExit(e);
    }
}
