using System.Text.Json;

namespace WaveServer.Config;

public sealed class ServerConfig
{
    public string VersionProfile { get; set; } = Config.VersionProfile.CompiledDefaultProfileId;
    public string Protocol { get; set; } = string.Empty; // Empty = auto from VersionProfile ("Photon" or "TonTon")
    public string BindAddress { get; set; } = "127.0.0.1";
    public string AdvertisedAddress { get; set; } = "127.0.0.1";
    public int MasterPort { get; set; } = 0; // 0 = auto from VersionProfile
    public int GamePort { get; set; } = 0;   // 0 = auto from VersionProfile
    public int BlockbusterPort { get; set; } = 4546;

    // Local Google Poly 3D model server settings
    public bool EnablePolyServer { get; set; } = true;
    public int PolyHttpPort { get; set; } = 4547;
    public bool EnablePolyHttps { get; set; } = true;
    public int PolyHttpsPort { get; set; } = 443;
    public string PolyHttpsCertPath { get; set; } = string.Empty; // Empty = <DataDirectory>/poly-cert.pfx
    public string PolyHttpsCertPassword { get; set; } = "wave-local-poly";
    public string ModelsDirectory { get; set; } = string.Empty;   // Empty = <DataDirectory>/models

    // TonTon / Lidgren settings (empty accepts any client hail message)
    public string TonTonHailMessage { get; set; } = string.Empty;

    public string DataDirectory { get; set; } = "data";
    public string DefaultCountryCode { get; set; } = "US";
    public int StartingMoney { get; set; } = 99999;
    public string[] DefaultUserTags { get; set; } = new[] { "LocalSongLoading" };
    // Allow single-player activation of 2-player Trips (hold Trip + trigger in one hand, touch & trigger with your other hand).
    // Set to false to require a second player (standard 2-player LAN behavior).
    public bool SoloTrips { get; set; } = true;
    public bool VerboseLogging { get; set; } = false;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public VersionProfile GetEffectiveProfile() => Config.VersionProfile.Resolve(VersionProfile);

    public void ApplyProfileDefaults()
    {
        var profile = GetEffectiveProfile();
        VersionProfile = profile.Id;
        if (string.IsNullOrWhiteSpace(Protocol))
            Protocol = profile.Protocol;
        if (MasterPort <= 0)
            MasterPort = profile.DefaultMasterPort;
        if (GamePort <= 0)
            GamePort = profile.DefaultGamePort;
    }

    public static ServerConfig LoadOrCreate(string path, string? overrideProfile = null)
    {
        ServerConfig cfg;
        if (File.Exists(path))
        {
            var json = File.ReadAllText(path);
            cfg = JsonSerializer.Deserialize<ServerConfig>(json, JsonOptions) ?? new ServerConfig();
            if (!string.IsNullOrWhiteSpace(overrideProfile))
                cfg.VersionProfile = overrideProfile;
            cfg.ApplyProfileDefaults();
            return cfg;
        }

        cfg = new ServerConfig();
        if (!string.IsNullOrWhiteSpace(overrideProfile))
            cfg.VersionProfile = overrideProfile;
        cfg.ApplyProfileDefaults();

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonOptions));
        return cfg;
    }
}
