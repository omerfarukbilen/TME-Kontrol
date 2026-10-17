using System.Text.Json;
using System.Text.Json.Serialization;
using Tme.Core.Sessions;

namespace Tme.App;

/// <summary>Kalıcı uygulama + host ayarları. %AppData%\TME-Kontrol\config.json.</summary>
public sealed class AppConfig
{
    public string RelayAddress { get; set; } = "";
    public string Theme { get; set; } = "system";
    public string DisplayName { get; set; } = Environment.MachineName;

    // Host ayarları (düz)
    public bool HostEnabled { get; set; } = true;
    public int HostPort { get; set; } = Tme.Core.Protocol.Wire.DefaultHostPort;
    public bool RequireConsent { get; set; } = true;
    public string? PermanentPassword { get; set; }
    public bool AllowLanDiscovery { get; set; } = true;
    public bool UseRelay { get; set; } = true;
    public bool PermView { get; set; } = true;
    public bool PermInput { get; set; } = true;
    public bool PermTunnel { get; set; } = true;
    public bool PermSerial { get; set; } = true;
    public bool PermEther { get; set; }   // varsayılan kapalı (açık rıza)
    public bool PermUsb { get; set; }     // varsayılan kapalı (açık rıza)

    /// <summary>Son bağlantılar (history.list): hedef, ad, son zaman, yol. Parola ASLA saklanmaz; en çok 12.</summary>
    public List<HistoryItem> History { get; set; } = new();

    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TME-Kontrol");
    private static string FilePath => Path.Combine(Dir, "config.json");

    /// <summary>Save'in yazacağı dosya. Load() ayarlar; elle oluşturulan (test) yapılandırmada null → Save diske yazmaz.</summary>
    [JsonIgnore] public string? SavePath { get; set; }

    public static AppConfig Load()
    {
        AppConfig? cfg = null;
        try
        {
            if (File.Exists(FilePath))
                cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath));
        }
        catch { }
        cfg ??= new AppConfig();
        cfg.SavePath = FilePath;
        return cfg;
    }

    public void Save()
    {
        if (SavePath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
            File.WriteAllText(SavePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public HostSettings ToHostSettings() => new()
    {
        Enabled = HostEnabled, Port = HostPort, RequireConsent = RequireConsent,
        PermanentPassword = PermanentPassword, AllowLanDiscovery = AllowLanDiscovery,
        UseRelay = UseRelay, RelayAddress = RelayAddress,
        DefaultPerms = new Perms(PermView, PermInput, PermTunnel, PermSerial, PermEther, PermUsb),
    };

    public void FromHostSettings(HostSettings s)
    {
        HostEnabled = s.Enabled; HostPort = s.Port; RequireConsent = s.RequireConsent;
        PermanentPassword = s.PermanentPassword; AllowLanDiscovery = s.AllowLanDiscovery;
        UseRelay = s.UseRelay; RelayAddress = s.RelayAddress;
        PermView = s.DefaultPerms.View; PermInput = s.DefaultPerms.Input;
        PermTunnel = s.DefaultPerms.Tunnel; PermSerial = s.DefaultPerms.Serial;
        PermEther = s.DefaultPerms.Ether; PermUsb = s.DefaultPerms.Usb;
    }
}
