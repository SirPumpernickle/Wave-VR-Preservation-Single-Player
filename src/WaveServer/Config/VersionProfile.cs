using System.Reflection;
using WaveServer.Schwifty;

namespace WaveServer.Config;

public sealed class VersionProfile
{
    public string Id { get; init; } = "2018Jun4";
    public string DisplayName { get; init; } = "2018-06-04 (v0.10.0.282beta)";
    public string GameVersion { get; init; } = "0.10.0.282beta prod";
    public string UnityVersion { get; init; } = "2017.3.0f3";
    public string Protocol { get; init; } = "Photon"; // "Photon" or "TonTon"
    public int DefaultMasterPort { get; init; } = 5055;
    public int DefaultGamePort { get; init; } = 5056;
    public int NetworkConfigVersion { get; init; } = 6;
    public string? Notes { get; init; }
    public Func<List<ShowDefinition>> CreateDefaultShows { get; init; } = () => new();

    public static string CompiledDefaultProfileId
    {
        get
        {
            var attrs = typeof(VersionProfile).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
            var match = attrs.FirstOrDefault(a => string.Equals(a.Key, "DefaultVersionProfile", StringComparison.OrdinalIgnoreCase));
            return !string.IsNullOrWhiteSpace(match?.Value) ? match.Value : "2018Jun4";
        }
    }

    public static readonly IReadOnlyList<VersionProfile> All = new List<VersionProfile>
    {
        new VersionProfile
        {
            Id = "2017Dec21",
            DisplayName = "2017-12-21 (v0.7.4.196beta)",
            GameVersion = "0.7.4.196beta prod",
            UnityVersion = "5.6.1f1",
            Protocol = "Photon",
            DefaultMasterPort = 5055,
            DefaultGamePort = 5056,
            NetworkConfigVersion = 5,
            Notes = "Note: If launching from H:\\WaveVersionBackups\\2017Dec21, ensure Assembly-CSharp.dll is present in TheWaveVR_Data\\Managed.",
            CreateDefaultShows = () => new List<ShowDefinition>
            {
                MakeShow("5a0000000000000000000701", "TokiLand", "TOKiMONSTA", "TOKiMONSTA - TokiLand VR Show (2017 Archive)", 100),
                MakeShow("5a0000000000000000000702", "AshKoosha", "Ash Koosha", "Ash Koosha VR Experience (2017 Archive)", 95),
                MakeShow("5a0000000000000000000703", "HeavyGrinder", "HeavyGrinder", "HeavyGrinder VR Show (2017 Archive)", 90),
                MakeShow("5a0000000000000000000704", "SLVR", "N-Fold (SLVR)", "N-Fold / SLVR Audio-Visual Experience (2017 Archive)", 85),
                MakeShow("5a0000000000000000000705", "DarkRockRoom", "Dark Rock Room", "Dark Rock Room Venue (2017 Archive)", 80),
                MakeShow("5a0000000000000000000706", "CubeRoom", "Cube Room", "Cube Room Venue (2017 Archive)", 75),
                MakeShow("5a0000000000000000000707", "TiltBlocksVenue", "Tilt Blocks Venue", "Tilt Brush / Blocks Venue (2017 Archive)", 70),
                MakeShow("5a0000000000000000000708", "PresentationRoom", "Presentation Room", "Presentation Room (2017 Archive)", 60),
                MakeShow("5a0000000000000000000709", "DevHub", "Dev Hub", "Developer Hub Space (2017 Archive)", 10, featured: false)
            }
        },
        new VersionProfile
        {
            Id = "2018Jun4",
            DisplayName = "2018-06-04 (v0.10.0.282beta)",
            GameVersion = "0.10.0.282beta prod",
            UnityVersion = "2017.3.0f3",
            Protocol = "Photon",
            DefaultMasterPort = 5055,
            DefaultGamePort = 5056,
            NetworkConfigVersion = 6,
            CreateDefaultShows = () => new List<ShowDefinition>
            {
                MakeShow("5a0000000000000000000001", "GlitchMob", "The Glitch Mob", "The Glitch Mob - See Without Eyes VR Experience (Local Archive)", 100),
                MakeShow("5a0000000000000000000002", "GratefulDead", "Grateful Dead", "Grateful Dead VR Experience (Local Archive)", 95),
                MakeShow("5a0000000000000000000003", "RP1", "Ready Player One - Distracted Globe", "The Distracted Globe zero-gravity club (Local Archive)", 90, durationMinutes: 120),
                MakeShow("5a0000000000000000000004", "RP1Robo", "Ready Player One - Robo", "Ready Player One Robo Experience (Local Archive)", 85),
                MakeShow("5a0000000000000000000005", "TokiLand", "TOKiMONSTA", "TOKiMONSTA - TokiLand VR Show (Local Archive)", 80),
                MakeShow("5a0000000000000000000006", "AshKoosha", "Ash Koosha", "Ash Koosha VR Experience (Local Archive)", 75),
                MakeShow("5a0000000000000000000007", "SLVR", "N-Fold (SLVR)", "N-Fold / SLVR Audio-Visual Experience (Local Archive)", 70),
                MakeShow("5a0000000000000000000008", "DevHub", "Dev Hub", "Developer Hub Space (Local Archive)", 10, featured: false, durationMinutes: 120)
            }
        },
        new VersionProfile
        {
            Id = "2018Aug30",
            DisplayName = "2018-08-30 (v0.12.0.331steam)",
            GameVersion = "0.12.0.331steam",
            UnityVersion = "2017.3.0f3",
            Protocol = "Photon",
            DefaultMasterPort = 5055,
            DefaultGamePort = 5056,
            NetworkConfigVersion = 6,
            CreateDefaultShows = () => new List<ShowDefinition>
            {
                MakeShow("5a0000000000000000001201", "Imogen", "Imogen Heap", "Imogen Heap VR Experience (Local Archive)", 100),
                MakeShow("5a0000000000000000001202", "GlitchMob", "The Glitch Mob", "The Glitch Mob - See Without Eyes VR Experience (Local Archive)", 95),
                MakeShow("5a0000000000000000001203", "RP1", "Ready Player One - Distracted Globe", "The Distracted Globe zero-gravity club (Local Archive)", 90, durationMinutes: 120),
                MakeShow("5a0000000000000000001204", "TokiLand", "TOKiMONSTA", "TOKiMONSTA - TokiLand VR Show (Local Archive)", 85),
                MakeShow("5a0000000000000000001205", "AshKoosha", "Ash Koosha", "Ash Koosha VR Experience (Local Archive)", 80),
                MakeShow("5a0000000000000000001206", "SLVR", "N-Fold (SLVR)", "N-Fold / SLVR Audio-Visual Experience (Local Archive)", 75),
                MakeShow("5a0000000000000000001207", "SocialLobbyNext", "Social Lobby (Next)", "Updated Social Lobby Prototype (Local Archive)", 60, durationMinutes: 120),
                MakeShow("5a0000000000000000001208", "DevHub", "Dev Hub", "Developer Hub Space (Local Archive)", 10, featured: false, durationMinutes: 120)
            }
        },
        new VersionProfile
        {
            Id = "2018Nov1",
            DisplayName = "2018-11-01 (v0.13.0.344steam)",
            GameVersion = "0.13.0.344steam",
            UnityVersion = "2017.3.0f3",
            Protocol = "Photon",
            DefaultMasterPort = 5055,
            DefaultGamePort = 5056,
            NetworkConfigVersion = 8,
            CreateDefaultShows = () => new List<ShowDefinition>
            {
                MakeShow("5a0000000000000000001301", "Imogen", "Imogen Heap", "Imogen Heap VR Experience (Local Archive)", 100),
                MakeShow("5a0000000000000000001302", "GlitchMob", "The Glitch Mob", "The Glitch Mob - See Without Eyes VR Experience (Local Archive)", 95),
                MakeShow("5a0000000000000000001303", "RP1", "Ready Player One - Distracted Globe", "The Distracted Globe zero-gravity club (Local Archive)", 90, durationMinutes: 120),
                MakeShow("5a0000000000000000001304", "TokiLand", "TOKiMONSTA", "TOKiMONSTA - TokiLand VR Show (Local Archive)", 85),
                MakeShow("5a0000000000000000001305", "AshKoosha", "Ash Koosha", "Ash Koosha VR Experience (Local Archive)", 80),
                MakeShow("5a0000000000000000001306", "SLVR", "N-Fold (SLVR)", "N-Fold / SLVR Audio-Visual Experience (Local Archive)", 75),
                MakeShow("5a0000000000000000001307", "SocialLobbyNext", "Social Lobby (Next)", "Updated Social Lobby Prototype (Local Archive)", 60, durationMinutes: 120),
                MakeShow("5a0000000000000000001308", "WM_UI_Prototype_Master", "WaveMaker UI Prototype", "WaveMaker Builder Prototype (Local Archive)", 50, featured: false, durationMinutes: 120),
                MakeShow("5a0000000000000000001309", "DevHub", "Dev Hub", "Developer Hub Space (Local Archive)", 10, featured: false, durationMinutes: 120)
            }
        },
        new VersionProfile
        {
            Id = "2019Dec13",
            DisplayName = "2019-12-13 (v0.23.2.x.27steam)",
            GameVersion = "0.23.2.x.27steam",
            UnityVersion = "2019.1.14f1",
            Protocol = "TonTon",
            DefaultMasterPort = 6055,
            DefaultGamePort = 6056,
            NetworkConfigVersion = 8,
            Notes = "Uses MasterPort 6055 (6000-range selects TonTon/Lidgren in ComputeServiceTypesFromPort).",
            CreateDefaultShows = () => new List<ShowDefinition>
            {
                MakeShow("5a0000000000000000002301", "Imogen", "Imogen Heap", "Imogen Heap VR Experience (Local Archive)", 100),
                MakeShow("5a0000000000000000002302", "GlitchMob", "The Glitch Mob", "The Glitch Mob - See Without Eyes VR Experience (Local Archive)", 95),
                MakeShow("5a0000000000000000002303", "SLVR", "N-Fold (SLVR)", "N-Fold / SLVR Audio-Visual Experience (Local Archive)", 85)
            }
        },
        new VersionProfile
        {
            Id = "2020CWave",
            DisplayName = "2020 CWaveBackup (v0.25.0.x.46steam)",
            GameVersion = "0.25.0.x.46steam",
            UnityVersion = "2019.1.14f1",
            Protocol = "TonTon",
            DefaultMasterPort = 6001,
            DefaultGamePort = 6002,
            NetworkConfigVersion = 8,
            Notes = "Pre-configured on MasterPort 6001 / GamePort 6002 to match CWaveBackup's NetworkManager settings.",
            CreateDefaultShows = () => new List<ShowDefinition>
            {
                MakeShow("5a0000000000000000002501", "Imogen", "Imogen Heap", "Imogen Heap VR Experience (Local Archive)", 100),
                MakeShow("5a0000000000000000002502", "GlitchMob", "The Glitch Mob", "The Glitch Mob - See Without Eyes VR Experience (Local Archive)", 95),
                MakeShow("5a0000000000000000002503", "SLVR", "N-Fold (SLVR)", "N-Fold / SLVR Audio-Visual Experience (Local Archive)", 85)
            }
        }
    };

    public static VersionProfile Resolve(string? profileId)
    {
        string target = string.IsNullOrWhiteSpace(profileId) ? CompiledDefaultProfileId : profileId.Trim();
        return All.FirstOrDefault(p => string.Equals(p.Id, target, StringComparison.OrdinalIgnoreCase))
            ?? All.First(p => p.Id == "2018Jun4");
    }

    private static ShowDefinition MakeShow(string id, string sceneName, string displayName, string description, int priority, bool featured = true, int durationMinutes = 60) => new()
    {
        Id = id,
        SceneName = sceneName,
        DisplayName = displayName,
        Description = description,
        Footnotes = "Starts from the beginning when you enter.",
        Featured = featured,
        Priority = priority,
        DurationMinutes = durationMinutes
    };
}
