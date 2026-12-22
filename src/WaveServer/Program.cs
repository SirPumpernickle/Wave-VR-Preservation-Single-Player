using System.Net;
using WaveServer.Blockbuster;
using WaveServer.Config;
using WaveServer.Photon;
using WaveServer.Poly;
using WaveServer.Schwifty;
using WaveServer.TonTon;

namespace WaveServer;

public sealed class WaveServerHost : IDisposable
{
    public ServerConfig Config { get; }
    public VersionProfile Profile { get; }
    public PersistenceStore Store { get; }
    public ShowCatalog Shows { get; }
    public KeyCatalog Keys { get; }
    public RoomManager Rooms { get; }
    public SchwiftyService Schwifty { get; }
    public PhotonUdpServer? MasterServer { get; }
    public PhotonUdpServer? GameServer { get; }
    public TonTonServer? TonTon { get; }
    public BlockbusterHttpServer Blockbuster { get; }
    public PolyCatalog? PolyCatalog { get; }
    public PolyHttpServer? PolyServer { get; }

    private Timer? _serverTimeTimer;

    public WaveServerHost(ServerConfig config)
    {
        config.ApplyProfileDefaults();
        Config = config;
        Profile = config.GetEffectiveProfile();
        Store = new PersistenceStore(config);
        Shows = new ShowCatalog(config);
        Keys = new KeyCatalog(config);
        Rooms = new RoomManager();
        Schwifty = new SchwiftyService(config, Store, Shows, Keys);
        if (config.EnablePolyServer)
        {
            PolyCatalog = new PolyCatalog(config);
            PolyServer = new PolyHttpServer(config, PolyCatalog);
        }

        Blockbuster = new BlockbusterHttpServer(config, Store, PolyCatalog, PolyServer);

        if (string.Equals(config.Protocol, "TonTon", StringComparison.OrdinalIgnoreCase))
        {
            TonTon = new TonTonServer(config, Schwifty);
        }
        else
        {
            var bindIp = IPAddress.Parse(config.BindAddress);
            var masterHandler = new PhotonServerHandler(isMasterServer: true, config, Rooms, Schwifty);
            var gameHandler = new PhotonServerHandler(isMasterServer: false, config, Rooms, Schwifty);

            MasterServer = new PhotonUdpServer("Master", bindIp, config.MasterPort, masterHandler, config.VerboseLogging);
            GameServer = new PhotonUdpServer("Game", bindIp, config.GamePort, gameHandler, config.VerboseLogging);
        }
    }

    public void Start()
    {
        if (TonTon is not null)
        {
            TonTon.Start();
        }
        else if (MasterServer is not null && GameServer is not null)
        {
            MasterServer.Start();
            GameServer.Start();

            // Periodically broadcast ServerTime (EventCode 223, Param 191) to GameServer peers
            _serverTimeTimer = new Timer(_ =>
            {
                foreach (var session in GameServer.Sessions)
                {
                    if (session.IsInitialized)
                    {
                        PhotonServerHandler.SendServerTimeEvent(session);
                    }
                }
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        }

        Blockbuster.Start();
        PolyServer?.Start();
    }

    public void Dispose()
    {
        _serverTimeTimer?.Dispose();
        PolyServer?.Dispose();
        Blockbuster.Dispose();
        TonTon?.Dispose();
        GameServer?.Dispose();
        MasterServer?.Dispose();
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Contains("--list-profiles", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("Available WaveServer version profiles:");
            foreach (var p in VersionProfile.All)
                Console.WriteLine($"  {p.Id,-12} | {p.DisplayName,-36} | {p.Protocol,-6} | Ports {p.DefaultMasterPort}/{p.DefaultGamePort}");
            return 0;
        }

        string baseDir = AppContext.BaseDirectory;
        string configPath = Path.Combine(baseDir, "server.json");
        bool verbose = args.Contains("--verbose", StringComparer.OrdinalIgnoreCase) || args.Contains("-v");
        string? profileOverride = null;

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase))
                configPath = Path.GetFullPath(args[i + 1]);
            else if (string.Equals(args[i], "--profile", StringComparison.OrdinalIgnoreCase))
                profileOverride = args[i + 1];
        }

        var config = ServerConfig.LoadOrCreate(configPath, profileOverride);
        if (verbose) config.VerboseLogging = true;

        var profile = config.GetEffectiveProfile();
        Console.Title = $"WaveServer - {profile.DisplayName} [{config.Protocol}]";

        // Resolve relative paths against the executable/config directory
        string configDir = Path.GetDirectoryName(configPath) ?? baseDir;
        if (!Path.IsPathRooted(config.DataDirectory))
            config.DataDirectory = Path.Combine(configDir, config.DataDirectory);
        if (!string.IsNullOrWhiteSpace(config.ModelsDirectory) && !Path.IsPathRooted(config.ModelsDirectory))
            config.ModelsDirectory = Path.Combine(configDir, config.ModelsDirectory);
        if (!string.IsNullOrWhiteSpace(config.PolyHttpsCertPath) && !Path.IsPathRooted(config.PolyHttpsCertPath))
            config.PolyHttpsCertPath = Path.Combine(configDir, config.PolyHttpsCertPath);

        Console.WriteLine("=====================================================================");
        Console.WriteLine($"  WaveServer - Local Preservation Emulator");
        Console.WriteLine($"  Target   : {profile.DisplayName} (Unity {profile.UnityVersion})");
        Console.WriteLine($"  Protocol : {config.Protocol} (Master={config.MasterPort}, Game={config.GamePort})");
        Console.WriteLine("=====================================================================");
        Console.WriteLine($"  Config   : {configPath}");
        Console.WriteLine($"  Data     : {config.DataDirectory}");
        Console.WriteLine($"  SoloTrips: {(config.SoloTrips ? "ON (single-player; set SoloTrips=false in server.json for 2-player LAN)" : "OFF (standard 2-player mode)")}");
        if (!string.IsNullOrEmpty(profile.Notes))
            Console.WriteLine($"  Note     : {profile.Notes}");
        Console.WriteLine();

        using var host = new WaveServerHost(config);
        try
        {
            host.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ERROR] Failed to start server: {ex.Message}");
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"  Loaded {host.Shows.GetAll().Count} local shows (edit data/shows.json to customize).");
        if (host.PolyCatalog is not null)
            Console.WriteLine($"  Local 3D Models folder: {host.PolyCatalog.ModelsDirectory} (drop .gltf or .glb files here).");
        Console.WriteLine("  Press Ctrl+C to stop.");
        Console.WriteLine();

        using var exitEvent = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\nShutting down WaveServer...");
            exitEvent.Set();
        };

        exitEvent.Wait();
        return 0;
    }
}
