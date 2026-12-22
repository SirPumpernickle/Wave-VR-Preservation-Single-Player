using System.Text.Json;
using WaveServer.Config;

namespace WaveServer.Schwifty;

public sealed class ShowDefinition
{
    public string Id { get; set; } = string.Empty;
    public string? OverridePerformanceId { get; set; }
    public string SceneName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Footnotes { get; set; } = string.Empty;
    public string PerformerAssetBundle { get; set; } = string.Empty;
    public string[] PerformingUserIds { get; set; } = Array.Empty<string>();
    public bool Featured { get; set; } = true;
    public int Priority { get; set; } = 1;
    public int DurationMinutes { get; set; } = 60;
    public string[] Tags { get; set; } = Array.Empty<string>();
}

public sealed class ShowCatalog
{
    // GameServiceManager.IsSceneOverrideEventId calls eventId.Substring(0, "CustomPerformance".Length)
    // without a length check, so every event PerformanceID MUST be at least 17 characters long.
    public const int MinimumEventIdLength = 17;

    private readonly object _lock = new();
    private readonly string _showsFile;
    private readonly VersionProfile _profile;
    private List<ShowDefinition> _shows = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public ShowCatalog(ServerConfig config)
    {
        _profile = config.GetEffectiveProfile();
        string dataDir = Path.GetFullPath(config.DataDirectory);
        Directory.CreateDirectory(dataDir);
        _showsFile = Path.Combine(dataDir, "shows.json");
        LoadOrCreate();
    }

    private void LoadOrCreate()
    {
        lock (_lock)
        {
            if (File.Exists(_showsFile))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<List<ShowDefinition>>(File.ReadAllText(_showsFile), JsonOptions);
                    if (loaded is not null && loaded.Count > 0)
                    {
                        bool migrated = NormalizeShowIds(loaded);
                        _shows = loaded;
                        if (migrated)
                        {
                            Console.WriteLine("[Shows] Migrated short show IDs to 24-character IDs for client compatibility.");
                            File.WriteAllText(_showsFile, JsonSerializer.Serialize(_shows, JsonOptions));
                        }
                        return;
                    }
                }
                catch { }
            }

            _shows = _profile.CreateDefaultShows();
            File.WriteAllText(_showsFile, JsonSerializer.Serialize(_shows, JsonOptions));
        }
    }

    private static bool NormalizeShowIds(List<ShowDefinition> shows)
    {
        bool changed = false;
        int seq = 1;
        foreach (var s in shows)
        {
            if (string.IsNullOrEmpty(s.Id) || s.Id.Length < MinimumEventIdLength)
            {
                s.Id = $"5a000000000000000000{seq:x4}";
                changed = true;
            }
            if (!string.IsNullOrEmpty(s.OverridePerformanceId) && s.OverridePerformanceId.Length < MinimumEventIdLength)
            {
                s.OverridePerformanceId = string.Empty;
                changed = true;
            }
            seq++;
        }
        return changed;
    }

    public static List<ShowDefinition> CreateDefaultShows() => new()
    {
        new ShowDefinition
        {
            Id = "5a0000000000000000000001",
            SceneName = "GlitchMob",
            DisplayName = "The Glitch Mob",
            Description = "The Glitch Mob - See Without Eyes VR Experience (Local Archive)",
            Footnotes = "Starts from the beginning when you enter.",
            Featured = true,
            Priority = 100,
            DurationMinutes = 60
        },
        new ShowDefinition
        {
            Id = "5a0000000000000000000002",
            SceneName = "GratefulDead",
            DisplayName = "Grateful Dead",
            Description = "Grateful Dead VR Experience (Local Archive)",
            Footnotes = "Starts from the beginning when you enter.",
            Featured = true,
            Priority = 95,
            DurationMinutes = 60
        },
        new ShowDefinition
        {
            Id = "5a0000000000000000000003",
            SceneName = "RP1",
            DisplayName = "Ready Player One - Distracted Globe",
            Description = "The Distracted Globe zero-gravity club (Local Archive)",
            Footnotes = "Always open.",
            Featured = true,
            Priority = 90,
            DurationMinutes = 120
        },
        new ShowDefinition
        {
            Id = "5a0000000000000000000004",
            SceneName = "RP1Robo",
            DisplayName = "Ready Player One - Robo",
            Description = "Ready Player One Robo Experience (Local Archive)",
            Footnotes = "Starts from the beginning when you enter.",
            Featured = true,
            Priority = 85,
            DurationMinutes = 60
        },
        new ShowDefinition
        {
            Id = "5a0000000000000000000005",
            SceneName = "TokiLand",
            DisplayName = "TOKiMONSTA",
            Description = "TOKiMONSTA - TokiLand VR Show (Local Archive)",
            Footnotes = "Starts from the beginning when you enter.",
            Featured = true,
            Priority = 80,
            DurationMinutes = 60
        },
        new ShowDefinition
        {
            Id = "5a0000000000000000000006",
            SceneName = "AshKoosha",
            DisplayName = "Ash Koosha",
            Description = "Ash Koosha VR Experience (Local Archive)",
            Footnotes = "Starts from the beginning when you enter.",
            Featured = true,
            Priority = 75,
            DurationMinutes = 60
        },
        new ShowDefinition
        {
            Id = "5a0000000000000000000007",
            SceneName = "SLVR",
            DisplayName = "N-Fold (SLVR)",
            Description = "N-Fold / SLVR Audio-Visual Experience (Local Archive)",
            Footnotes = "Starts from the beginning when you enter.",
            Featured = true,
            Priority = 70,
            DurationMinutes = 60
        },
        new ShowDefinition
        {
            Id = "5a0000000000000000000008",
            SceneName = "DevHub",
            DisplayName = "Dev Hub",
            Description = "Developer Hub Space (Local Archive)",
            Footnotes = "Always open.",
            Featured = false,
            Priority = 10,
            DurationMinutes = 120
        }
    };

    public List<ShowDefinition> GetAll()
    {
        lock (_lock)
            return _shows.ToList();
    }

    public ShowDefinition? FindByIdOrPerformanceId(string idOrPerfId)
    {
        lock (_lock)
        {
            return _shows.FirstOrDefault(s =>
                string.Equals(s.Id, idOrPerfId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.OverridePerformanceId, idOrPerfId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.SceneName, idOrPerfId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void AddCustomShow(ShowDefinition show)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(show.Id) || show.Id.Length < MinimumEventIdLength)
                show.Id = Guid.NewGuid().ToString("N")[..24];
            if (!string.IsNullOrEmpty(show.OverridePerformanceId) && show.OverridePerformanceId.Length < MinimumEventIdLength)
                show.OverridePerformanceId = string.Empty;
            _shows.Add(show);
            File.WriteAllText(_showsFile, JsonSerializer.Serialize(_shows, JsonOptions));
        }
    }

    private static readonly HashSet<string> DjVenueScenes = new(StringComparer.OrdinalIgnoreCase)
    {
        "RP1",
        "DarkRockRoom",
        "CubeRoom",
        "TiltBlocksVenue",
        "PresentationRoom"
    };

    /// <summary>
    /// Converts a ShowDefinition into the JSON dictionary expected by SchwiftyEvent.
    /// When forEntryStart is true, openingTime is set 1 second before UtcNow so
    /// ScheduledShowSceneController starts the Slate cutscene cleanly from the beginning.
    /// For live DJ venues (such as Ready Player One - Distracted Globe), assigns the local
    /// player as performer when PerformingUserIds is empty so the DJ booth unlocks and loads tracks.
    /// </summary>
    public static Dictionary<string, object?> ToSchwiftyEventJson(ShowDefinition show, bool forEntryStart, string? currentUserId = null)
    {
        DateTime openingTime = forEntryStart
            ? DateTime.UtcNow.AddSeconds(-1)
            : DateTime.UtcNow.AddSeconds(-2);

        int hours = Math.Max(1, show.DurationMinutes / 60);
        int mins = show.DurationMinutes % 60;

        string[] performingUserIds = show.PerformingUserIds ?? Array.Empty<string>();
        if (performingUserIds.Length == 0 &&
            !string.IsNullOrEmpty(currentUserId) &&
            DjVenueScenes.Contains(show.SceneName))
        {
            performingUserIds = new[] { currentUserId };
        }

        return new Dictionary<string, object?>
        {
            ["id"] = show.Id,
            ["overridePerformanceId"] = show.OverridePerformanceId ?? string.Empty,
            ["performingUserIds"] = performingUserIds,
            ["sceneName"] = show.SceneName,
            ["performerAssetBundle"] = show.PerformerAssetBundle ?? string.Empty,
            ["streamUrl"] = string.Empty,
            ["streamMode"] = 0, // Nonstreaming
            ["openingTime"] = openingTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            ["duration"] = new[] { 0, 0, 0, hours, mins, 0 },
            ["repeating"] = false,
            ["featured"] = show.Featured,
            ["displayName"] = show.DisplayName,
            ["description"] = show.Description,
            ["footnotes"] = show.Footnotes,
            ["priority"] = show.Priority,
            ["tags"] = show.Tags ?? Array.Empty<string>()
        };
    }
}
