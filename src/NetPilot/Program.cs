using System.Diagnostics;
using System.IO;
using System.Windows;
using NetPilot.Core;
using NetPilot.UI;

namespace NetPilot;

/// <summary>
/// NetPilot.exe              run in the tray (a second start opens the window of the first)
/// NetPilot.exe --install    install to Program Files (--quiet: no prompts; --startup: also start with Windows).
///                           An exe with "Setup" in its name does this when started without arguments.
/// NetPilot.exe --show       run in the tray and open the window
/// NetPilot.exe --reset     restore automatic metrics and exit
/// NetPilot.exe --uninstall  restore metrics, remove the task, shortcut and program files
///                           (--quiet: no prompts, keeps settings and logs)
/// </summary>
public static class Program
{
    public const string ShowEvent = @"Local\NetPilot.Show", ExitEvent = @"Local\NetPilot.Exit", ResetEvent = @"Local\NetPilot.Reset";
    private const string MutexName = @"Local\NetPilot.Instance";

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Fatal", e.ExceptionObject as Exception);
        using var mutex = new Mutex(false, MutexName);

        if (args.Contains("--uninstall")) return Uninstall(mutex, args.Contains("--quiet"));
        var isSetup = Path.GetFileName(Environment.ProcessPath)!.Contains("Setup", StringComparison.OrdinalIgnoreCase);
        if (args.Contains("--install") || isSetup && args.Length == 0)
            return Install(mutex, args.Contains("--quiet"), args.Contains("--startup"));

        var first = Acquire(mutex, TimeSpan.Zero);
        try
        {
            if (args.Contains("--reset"))
            {
                if (!first) { Signal(ResetEvent); return 0; } // the running instance owns the settings
                var s = Settings.Load();
                s.Mode = SelectionMode.Windows;
                s.SelectedAdapter = null;
                var ok = MetricService.Reset(s);
                s.Save();
                return ok ? 0 : 1;
            }
            if (!first) { Signal(ShowEvent); return 0; }

            var app = new App { ShowWindowAtStart = args.Contains("--show") };
            app.InitializeComponent();
            return app.Run();
        }
        finally { if (first) mutex.ReleaseMutex(); }
    }

    private static int Install(Mutex mutex, bool quiet, bool startup)
    {
        L.Apply(Settings.Load().Language);
        // An upgrade keeps the current Start with Windows choice; a first install asks.
        var upgrade = File.Exists(Deployment.InstalledExe);
        startup |= upgrade && Deployment.StartupEnabled;
        if (!quiet)
        {
            var version = typeof(Program).Assembly.GetName().Version!.ToString(3);
            var answer = upgrade
                ? MessageBox.Show(L.F("in.upgrade", version), L.T("in.title"), MessageBoxButton.OKCancel, MessageBoxImage.Question)
                : MessageBox.Show(L.F("in.ask", version), L.T("in.title"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return 2;
            startup |= answer == MessageBoxResult.Yes;
        }
        Signal(ExitEvent);
        var ok = Acquire(mutex, TimeSpan.FromSeconds(15));
        if (ok)
        {
            try
            {
                if (startup) ok = Deployment.SetStartup(true);
                else Deployment.Install();
            }
            catch (Exception e) { Log.Error("Install failed", e); ok = false; }
            finally { mutex.ReleaseMutex(); }
        }
        if (!ok)
        {
            if (!quiet) MessageBox.Show(L.F("in.failed", Log.Folder), L.T("in.title"), MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
        if (!quiet) Process.Start(Deployment.InstalledExe, "--show");
        return 0;
    }

    private static int Uninstall(Mutex mutex, bool quiet)
    {
        L.Apply(Settings.Load().Language);
        var removeData = false;
        if (!quiet)
        {
            var answer = MessageBox.Show(L.T("un.ask"), L.T("un.title"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel) return 2;
            removeData = answer == MessageBoxResult.Yes;
        }
        Signal(ExitEvent);
        if (!Acquire(mutex, TimeSpan.FromSeconds(15))) { Log.Error("Uninstall: running instance did not exit"); return 1; }
        try
        {
            var ok = Deployment.Uninstall(removeData);
            if (!quiet) MessageBox.Show(L.T(ok ? "un.done" : "un.partial"), L.T("un.title"));
            return ok ? 0 : 1;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool Acquire(Mutex m, TimeSpan wait)
    {
        try { return m.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; } // previous instance crashed; we own it now
    }

    private static void Signal(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(name, out var e)) return;
        using (e) e.Set();
    }

    public static void Listen(string name, Action action)
    {
        var e = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        ThreadPool.RegisterWaitForSingleObject(e, (_, _) => action(), null, Timeout.Infinite, false);
    }
}
