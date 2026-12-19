using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetPilot.Core;

public sealed class Settings
{
    public string Language { get; set; } = "en";
    public int UiRefreshSeconds { get; set; } = 2;
    public int TrayRefreshSeconds { get; set; } = 15;
    public double SwitchThresholdDb { get; set; } = 6;
    public int SwitchHoldSeconds { get; set; } = 15;
    public uint PreferredMetric { get; set; } = 5;
    public uint OtherMetric { get; set; } = 50;
    public bool ShowAllAdapters { get; set; }
    public SelectionMode Mode { get; set; } = SelectionMode.Windows;
    public Guid? SelectedAdapter { get; set; }
    /// <summary>In Auto mode, also move Wi-Fi adapters to a stronger saved network.</summary>
    public bool AutoNetwork { get; set; }
    /// <summary>Adapters whose metric NetPilot changed, so an unplugged one can still be restored later.</summary>
    public HashSet<Guid> TouchedAdapters { get; set; } = [];

    /// <summary>Room drawn in the Simulation tab; null = never changed from the example.</summary>
    public SimScene? Simulation { get; set; }

    private static string ExeFolder => Path.GetDirectoryName(Environment.ProcessPath)!;
    /// <summary>A portable.txt next to the exe keeps settings and logs beside it instead of in the user profile.</summary>
    [JsonIgnore]
    public static bool Portable { get; } = File.Exists(Path.Combine(ExeFolder, "portable.txt"));
    [JsonIgnore]
    public static string Folder { get; } = Portable ? Path.Combine(ExeFolder, "data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetPilot");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static Settings Load()
    {
        Settings s;
        try
        {
            s = File.Exists(FilePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.Settings) ?? new()
                : new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Error("settings.json unreadable, using defaults", e);
            s = new();
        }
        s.Normalize();
        return s;
    }

    public void Normalize()
    {
        if (Language is not ("th" or "en")) Language = "en";
        UiRefreshSeconds = Math.Clamp(UiRefreshSeconds, 1, 30);
        TrayRefreshSeconds = Math.Clamp(TrayRefreshSeconds, 5, 300);
        SwitchThresholdDb = Math.Clamp(SwitchThresholdDb, 1, 30);
        SwitchHoldSeconds = Math.Clamp(SwitchHoldSeconds, 0, 300);
        PreferredMetric = Math.Clamp(PreferredMetric, 1, 1000);
        OtherMetric = Math.Clamp(OtherMetric, PreferredMetric + 1, 9000);
        TouchedAdapters ??= [];
        Simulation = Simulation?.Normalize();
    }

    private static readonly object Gate = new();
    public void Save()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, SettingsJson.Default.Settings));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("Saving settings failed", e); }
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
