using System.Security.Cryptography;
using System.Text.Json;

namespace BClick.Core.Models;

public sealed class SavedPeerPlacement
{
    public string MachineName { get; set; } = string.Empty;
    public int GridX { get; set; } = 1;
    public int GridY { get; set; } = 0;
    public HotkeyBinding? SwitchHotkey { get; set; }
}

public sealed class AppSettings
{
    public AppMode Mode { get; set; } = AppMode.Host;
    public string MachineName { get; set; } = Environment.MachineName;
    public int TcpPort { get; set; } = 24800;
    public int DiscoveryPort { get; set; } = 24801;
    public string PairingCode { get; set; } = GenerateDefaultPairingCode();
    public string HostAddress { get; set; } = string.Empty;
    public bool AutoDiscoveryEnabled { get; set; } = true;
    public bool ClipboardSyncEnabled { get; set; } = true;
    public bool DragDropTransferEnabled { get; set; } = true;
    public bool SyncedLockEnabled { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public string TransfersFolder { get; set; } = DefaultTransfersFolder;

    /// <summary>True when a 'portable.txt' marker file sits next to BClick.exe.</summary>
    public static bool IsPortableMode =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));

    public static string DefaultTransfersFolder => IsPortableMode
        ? Path.Combine(AppContext.BaseDirectory, "Transfers")
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "BClick Transfers");

    /// <summary>Emergency hotkey to immediately return focus to the Host (default: Ctrl+Alt+Home).</summary>
    public HotkeyBinding ReturnToHostHotkey { get; set; } = new(KeyModifiers.Control | KeyModifiers.Alt, 0x24);

    /// <summary>Saved grid positions and hotkeys keyed by client machine name.</summary>
    public List<SavedPeerPlacement> SavedPeers { get; set; } = new();

    public static string GenerateDefaultPairingCode()
    {
        int code = RandomNumberGenerator.GetInt32(100000, 999999);
        return code.ToString();
    }

    public static string DefaultSettingsPath => IsPortableMode
        ? Path.Combine(AppContext.BaseDirectory, "Data", "settings.json")
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "BClick",
            "settings.json");

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultSettingsPath;
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.MachineName))
                        loaded.MachineName = Environment.MachineName;
                    if (string.IsNullOrWhiteSpace(loaded.PairingCode))
                        loaded.PairingCode = GenerateDefaultPairingCode();
                    if (string.IsNullOrWhiteSpace(loaded.TransfersFolder))
                        loaded.TransfersFolder = DefaultTransfersFolder;
                    loaded.ReturnToHostHotkey ??= new HotkeyBinding(KeyModifiers.Control | KeyModifiers.Alt, 0x24);
                    loaded.SavedPeers ??= new();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if settings file is corrupted
        }

        return new AppSettings();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultSettingsPath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };
}
