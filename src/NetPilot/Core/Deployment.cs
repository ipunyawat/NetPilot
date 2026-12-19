using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace NetPilot.Core;

/// <summary>
/// Start-with-Windows (Task Scheduler, highest privileges) and install/uninstall.
/// The scheduled task always runs the copy in Program Files: an elevated task pointing at a user-writable
/// folder would let any program replace the exe and gain admin rights without a UAC prompt.
/// </summary>
public static class Deployment
{
    private const string TaskName = "NetPilot";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NetPilot";
    public static string InstallFolder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NetPilot");
    public static string InstalledExe { get; } = Path.Combine(InstallFolder, "NetPilot.exe");
    private static string Shortcut { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "NetPilot.lnk");
    private static string SystemFolder => Environment.SystemDirectory;

    public static bool StartupEnabled => Run("schtasks.exe", "/Query", "/TN", TaskName) == 0;

    public static bool SetStartup(bool on)
    {
        if (!on) return !StartupEnabled || Run("schtasks.exe", "/Delete", "/F", "/TN", TaskName) == 0;
        Install();
        var xml = Path.Combine(InstallFolder, "task.xml"); // admin-only folder, so nobody can swap it before it is read
        try
        {
            File.WriteAllText(xml, TaskXml(), Encoding.Unicode);
            return Run("schtasks.exe", "/Create", "/F", "/TN", TaskName, "/XML", xml) == 0;
        }
        finally { File.Delete(xml); }
    }

    private static string TaskXml()
    {
        var user = WindowsIdentity.GetCurrent().User!.Value;
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts NetPilot in the tray at sign-in.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(InstalledExe)}</Command></Exec></Actions>
            </Task>
            """;
    }

    /// <summary>Copies the exe to Program Files and registers it in Installed apps and the Start menu.</summary>
    public static void Install()
    {
        var self = Environment.ProcessPath!;
        if (!string.Equals(self, InstalledExe, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(InstallFolder);
            CopyWithRetry(self);
        }
        using (var k = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", "NetPilot");
            k.SetValue("DisplayVersion", typeof(Deployment).Assembly.GetName().Version!.ToString(3));
            k.SetValue("DisplayIcon", InstalledExe);
            k.SetValue("Publisher", "NetPilot");
            k.SetValue("InstallLocation", InstallFolder);
            k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
            k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        var link = shell.CreateShortcut(Shortcut);
        link.TargetPath = InstalledExe;
        link.Save();
        Log.Info("Installed to " + InstallFolder);
    }

    /// <summary>When upgrading, the old process can hold its exe for a moment after it has signalled its exit.</summary>
    private static void CopyWithRetry(string source)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { File.Copy(source, InstalledExe, true); return; }
            catch (IOException) when (attempt < 20) { Thread.Sleep(250); }
        }
    }

    /// <summary>Restores automatic metrics first, then removes everything NetPilot created on the machine.</summary>
    public static bool Uninstall(bool removeUserData)
    {
        var settings = Settings.Load();
        var ok = MetricService.Reset(settings);
        settings.Mode = SelectionMode.Windows;
        settings.SelectedAdapter = null;
        settings.Save();
        ok &= SetStartup(false);
        File.Delete(Shortcut);
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
        Log.Info("Uninstalled");
        if (removeUserData && Directory.Exists(Settings.Folder)) Directory.Delete(Settings.Folder, true);
        if (File.Exists(InstalledExe))
        {
            // A running exe cannot delete itself: a detached cmd does it after this process has exited.
            Process.Start(new ProcessStartInfo(Path.Combine(SystemFolder, "cmd.exe"),
                $"/d /c ping -n 4 127.0.0.1 >nul & del /q \"{InstalledExe}\" & rmdir \"{InstallFolder}\"")
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = SystemFolder });
        }
        return ok;
    }

    private static int Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(SystemFolder, exe)) { CreateNoWindow = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }
}
