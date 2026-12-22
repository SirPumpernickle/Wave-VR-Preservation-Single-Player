using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WaveServer.Config;

namespace WaveServer.Schwifty;

public sealed class StoredUser
{
    public string UserId { get; set; } = string.Empty;
    public string PlatformId { get; set; } = string.Empty;
    public string PlatformUserId { get; set; } = string.Empty;
    public string UserName { get; set; } = "WavePlayer";
    public int BanLevel { get; set; } = 0;
    public string[] Tags { get; set; } = Array.Empty<string>();
    public StoredProfile Profile { get; set; } = new();
    public List<StoredItem> Inventory { get; set; } = new();
    public List<string> Friends { get; set; } = new();
}

public sealed class StoredProfile
{
    public int Experience { get; set; } = 0;
    public float[] TotemValues { get; set; } = new float[] { 0.5f, 0.5f, 0.5f, 0.5f };
    public int Money { get; set; } = 99999;
    public List<int> CompletedObjectives { get; set; } = new();
    public List<string> EquippedItemIds { get; set; } = new();
    public bool IsSpecialPlayer { get; set; } = false;
}

public sealed class StoredItem
{
    [JsonPropertyName("ID")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("InfoID")]
    public string InfoId { get; set; } = string.Empty;

    [JsonPropertyName("Quantity")]
    public int Quantity { get; set; } = 1;

    [JsonPropertyName("Slot")]
    public int Slot { get; set; } = 0;
}

public sealed class StoredRoomState
{
    public string RoomId { get; set; } = string.Empty;
    public string PartyId { get; set; } = string.Empty;
    public string RoomAccessType { get; set; } = "Public";
    public string ProjectId { get; set; } = string.Empty;
}

public sealed class StoredProject
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string CreatorUserId { get; set; } = string.Empty;
    public string TemplateProjectId { get; set; } = string.Empty;
    public bool IsTutorial { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class StoredScene
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string CreatorUserId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public bool IsPersistent { get; set; }
    public string ContentsHash { get; set; } = string.Empty;
    public string Contents { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class StoredDocument
{
    public string EncodedHash { get; set; } = string.Empty;
    public string Data { get; set; } = string.Empty;
}

public sealed class PersistenceStore
{
    private readonly object _lock = new();
    private readonly string _dataDir;
    private readonly string _usersFile;
    private readonly string _roomsFile;
    private readonly string _docsDir;
    private readonly string _projectsFile;
    private readonly string _scenesDir;
    private readonly ServerConfig _config;

    private Dictionary<string, StoredUser> _users = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, StoredRoomState> _roomStates = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, StoredProject> _projects = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public PersistenceStore(ServerConfig config)
    {
        _config = config;
        _dataDir = Path.GetFullPath(config.DataDirectory);
        _usersFile = Path.Combine(_dataDir, "users.json");
        _roomsFile = Path.Combine(_dataDir, "rooms.json");
        _docsDir = Path.Combine(_dataDir, "documents");
        _projectsFile = Path.Combine(_dataDir, "projects.json");
        _scenesDir = Path.Combine(_dataDir, "scenes");

        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_docsDir);
        Directory.CreateDirectory(_scenesDir);
        Load();
        EnsureDefaultTutorialProjects();
    }

    private void Load()
    {
        lock (_lock)
        {
            if (File.Exists(_usersFile))
            {
                try
                {
                    _users = JsonSerializer.Deserialize<Dictionary<string, StoredUser>>(File.ReadAllText(_usersFile), JsonOptions)
                             ?? new(StringComparer.OrdinalIgnoreCase);
                }
                catch
                {
                    _users = new(StringComparer.OrdinalIgnoreCase);
                }
            }

            if (File.Exists(_roomsFile))
            {
                try
                {
                    _roomStates = JsonSerializer.Deserialize<Dictionary<string, StoredRoomState>>(File.ReadAllText(_roomsFile), JsonOptions)
                                  ?? new(StringComparer.OrdinalIgnoreCase);
                }
                catch
                {
                    _roomStates = new(StringComparer.OrdinalIgnoreCase);
                }
            }

            if (File.Exists(_projectsFile))
            {
                try
                {
                    _projects = JsonSerializer.Deserialize<Dictionary<string, StoredProject>>(File.ReadAllText(_projectsFile), JsonOptions)
                                ?? new(StringComparer.OrdinalIgnoreCase);
                }
                catch
                {
                    _projects = new(StringComparer.OrdinalIgnoreCase);
                }
            }
        }
    }

    private void SaveProjectsLocked()
    {
        File.WriteAllText(_projectsFile, JsonSerializer.Serialize(_projects, JsonOptions));
    }

    private void SaveUsersLocked()
    {
        File.WriteAllText(_usersFile, JsonSerializer.Serialize(_users, JsonOptions));
    }

    private void SaveRoomsLocked()
    {
        File.WriteAllText(_roomsFile, JsonSerializer.Serialize(_roomStates, JsonOptions));
    }

    public StoredUser GetOrCreateUser(string platformId, string platformUserId, string username)
    {
        lock (_lock)
        {
            var existing = _users.Values.FirstOrDefault(u =>
                string.Equals(u.PlatformId, platformId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(u.PlatformUserId, platformUserId, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(existing.UserName))
                {
                    existing.UserName = username;
                    SaveUsersLocked();
                }
                return existing;
            }

            // Deterministic 24-character hex ID (required by TWNet ValidationUtility.IsValidUserID and MongoDB ObjectId format)
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"wave-user:{platformId.ToUpperInvariant()}:{platformUserId}"));
            string userId = Convert.ToHexString(hash)[..24].ToLowerInvariant();
            if (userId == "000000000000000000000000") userId = "000000000000000000000001";
            var user = new StoredUser
            {
                UserId = userId,
                PlatformId = platformId,
                PlatformUserId = platformUserId,
                UserName = string.IsNullOrWhiteSpace(username) ? "WavePlayer" : username,
                Profile = new StoredProfile { Money = _config.StartingMoney }
            };
            _users[userId] = user;
            SaveUsersLocked();
            return user;
        }
    }

    public StoredUser? GetUser(string userId)
    {
        lock (_lock)
        {
            return _users.TryGetValue(userId, out var u) ? u : null;
        }
    }

    public void MutateUser(string userId, Action<StoredUser> mutator)
    {
        lock (_lock)
        {
            if (!_users.TryGetValue(userId, out var u))
            {
                u = new StoredUser
                {
                    UserId = userId,
                    UserName = userId,
                    Profile = new StoredProfile { Money = _config.StartingMoney }
                };
                _users[userId] = u;
            }
            mutator(u);
            SaveUsersLocked();
        }
    }

    public StoredRoomState GetOrCreateRoomState(string roomId)
    {
        lock (_lock)
        {
            if (!_roomStates.TryGetValue(roomId, out var state))
            {
                state = new StoredRoomState
                {
                    RoomId = roomId,
                    PartyId = string.Empty,
                    RoomAccessType = "Public"
                };
                _roomStates[roomId] = state;
                SaveRoomsLocked();
            }
            return state;
        }
    }

    public void MutateRoomState(string roomId, Action<StoredRoomState> mutator)
    {
        lock (_lock)
        {
            if (!_roomStates.TryGetValue(roomId, out var state))
            {
                state = new StoredRoomState { RoomId = roomId, RoomAccessType = "Public" };
                _roomStates[roomId] = state;
            }
            mutator(state);
            SaveRoomsLocked();
        }
    }

    public StoredDocument? LoadDocument(string userId, string virtualPath)
    {
        string path = GetDocFilePath(userId, virtualPath);
        lock (_lock)
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<StoredDocument>(File.ReadAllText(path), JsonOptions);
        }
    }

    public void SaveDocument(string userId, string virtualPath, string encodedHash, string data)
    {
        string path = GetDocFilePath(userId, virtualPath);
        lock (_lock)
        {
            var doc = new StoredDocument { EncodedHash = encodedHash, Data = data };
            File.WriteAllText(path, JsonSerializer.Serialize(doc, JsonOptions));
        }
    }

    // ---- WaveMaker Projects & Scenes (Blockbuster v1) ----

    public const string DefaultStarterTemplateId = "5b0000000000000000010000";

    private void EnsureDefaultTutorialProjects()
    {
        lock (_lock)
        {
            var templates = new (string Id, string Name, string PersistentSkybox, (string SceneName, string[] Prefabs)[] Scenes)[]
            {
                (
                    "5b0000000000000000010000",
                    "Classic Wave",
                    "MacroBuilder/Articles/GradientSkybox.prefab",
                    new[]
                    {
                        ("Hyper Tunnel", new[] { "MacroBuilder/Articles/SpinningHyperTunnel.prefab", "MacroBuilder/Articles/AmbientBlueParticles.prefab" }),
                        ("Double Tunnel", new[] { "MacroBuilder/Articles/DoubleTunnel.prefab", "MacroBuilder/Articles/BlueGalaxySpray.prefab" })
                    }
                ),
                (
                    "5b0000000000000000020000",
                    "Andromeda Dome",
                    "MacroBuilder/Articles/RaymarchedSkyboxes/FractalRaymarch.prefab",
                    new[]
                    {
                        ("Spiral Nebula", new[] { "MacroBuilder/Articles/BlueSpiral.prefab", "MacroBuilder/Articles/SymmetryTrails.prefab" }),
                        ("Cosmic Rings", new[] { "MacroBuilder/Articles/GiantDisc.prefab", "MacroBuilder/Articles/FlowingParticleTrails.prefab" })
                    }
                ),
                (
                    "5b0000000000000000030000",
                    "Neon Grid",
                    "MacroBuilder/Articles/RaymarchedSkyboxes/GridRaymarch.prefab",
                    new[]
                    {
                        ("Laser Grid", new[] { "MacroBuilder/Articles/LaserTek.prefab", "MacroBuilder/Articles/LightStreaks.prefab" }),
                        ("Cube Wave", new[] { "MacroBuilder/Articles/GreenLineWall.prefab", "MacroBuilder/Articles/TriangleTunnel.prefab" })
                    }
                )
            };

            // Remove legacy colliding tutorial IDs from earlier builds if present
            foreach (var oldId in new[] { "5b0000000000000000000001", "5b0000000000000000000002", "5b0000000000000000000003" })
            {
                if (_projects.Remove(oldId))
                {
                    foreach (var s in GetScenesForProjectLocked(oldId))
                    {
                        string p = GetSceneFilePath(s.Id);
                        if (File.Exists(p)) File.Delete(p);
                    }
                }
            }

            bool changed = false;
            var now = DateTime.UtcNow;

            foreach (var (id, name, persistentSkybox, sceneDefs) in templates)
            {
                if (!_projects.TryGetValue(id, out var proj))
                {
                    proj = new StoredProject
                    {
                        Id = id,
                        Name = name,
                        CreatorUserId = "system",
                        TemplateProjectId = string.Empty,
                        IsTutorial = true,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    };
                    _projects[id] = proj;
                    changed = true;
                }
                else
                {
                    if (!proj.IsTutorial) { proj.IsTutorial = true; changed = true; }
                    if (proj.Name != name) { proj.Name = name; changed = true; }
                }

                var existingScenes = GetScenesForProjectLocked(id);
                var existingPersistent = existingScenes.FirstOrDefault(s => s.IsPersistent);
                if (existingPersistent is null || IsEmptyMacroSceneJson(existingPersistent.Contents))
                {
                    var (contents, hash) = CreateMacroSceneJson(persistentSkybox, Array.Empty<string>());
                    SaveSceneLocked(new StoredScene
                    {
                        Id = existingPersistent?.Id ?? $"{id[..20]}0001",
                        Name = "Persistent",
                        CreatorUserId = "system",
                        ProjectId = id,
                        IsPersistent = true,
                        ContentsHash = hash,
                        Contents = contents,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    });
                }

                var existingNormals = existingScenes.Where(s => !s.IsPersistent).OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList();
                for (int i = 0; i < sceneDefs.Length; i++)
                {
                    var (sceneName, prefabs) = sceneDefs[i];
                    var existing = i < existingNormals.Count ? existingNormals[i] : null;
                    if (existing is null || IsEmptyMacroSceneJson(existing.Contents))
                    {
                        var (contents, hash) = CreateMacroSceneJson(null, prefabs);
                        SaveSceneLocked(new StoredScene
                        {
                            Id = existing?.Id ?? $"{id[..20]}{(i + 2):x4}",
                            Name = sceneName,
                            CreatorUserId = "system",
                            ProjectId = id,
                            IsPersistent = false,
                            ContentsHash = hash,
                            Contents = contents,
                            CreatedAtUtc = now,
                            UpdatedAtUtc = now
                        });
                    }
                }
            }

            if (changed)
                SaveProjectsLocked();
        }
    }

    private static bool IsEmptyMacroSceneJson(string? contents) =>
        string.IsNullOrWhiteSpace(contents) ||
        (contents.Contains("\"$values\":[]", StringComparison.Ordinal) &&
         contents.Contains("\"Skybox\":null", StringComparison.Ordinal));

    public static (string Contents, string ContentsHash) CreateEmptyMacroSceneJson() =>
        CreateMacroSceneJson(null, Array.Empty<string>());

    public static (string Contents, string ContentsHash) CreateMacroSceneJson(string? skyboxResourcePath, string[] prefabResourcePaths)
    {
        string macroId = Guid.NewGuid().ToString();
        string containerId = Guid.NewGuid().ToString();

        var itemJsons = new List<string>();
        for (int i = 0; i < prefabResourcePaths.Length; i++)
        {
            string prefabPath = prefabResourcePaths[i];
            float yPos = i == 0 ? 3.0f : 5.0f;
            float zPos = i == 0 ? 0.0f : 6.0f;
            string articleJson = BuildPrefabArticleModelJson(prefabPath);
            itemJsons.Add(
                "{" +
                "\"$type\":\"MacroContent.TransformLayoutModel, Assembly-CSharp\"," +
                $"\"Entity\":{articleJson}," +
                $"\"Position\":[0.0,{yPos.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)},{zPos.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}]," +
                "\"Rotation\":[0.0,0.0,0.0,1.0]," +
                "\"LocalScale\":[1.0,1.0,1.0]," +
                $"\"Id\":\"{Guid.NewGuid()}\"," +
                "\"Version\":1" +
                "}");
        }

        string skyboxJson = string.IsNullOrWhiteSpace(skyboxResourcePath)
            ? "null"
            : BuildPrefabArticleModelJson(skyboxResourcePath);

        string json =
            "{" +
            "\"$type\":\"MacroContent.MacroModel, Assembly-CSharp\"," +
            "\"EntityContainer\":{" +
            "\"$type\":\"MacroContent.ContainerLayoutModel, Assembly-CSharp\"," +
            "\"Contents\":{" +
            "\"$type\":\"System.Collections.Generic.List`1[[MacroContent.EntityModel, Assembly-CSharp]], mscorlib\"," +
            $"\"$values\":[{string.Join(",", itemJsons)}]" +
            "}," +
            $"\"Id\":\"{containerId}\"," +
            "\"ComplexityPoints\":0," +
            "\"Version\":1" +
            "}," +
            $"\"Skybox\":{skyboxJson}," +
            "\"Bookmarked\":false," +
            "\"MixerSliders\":{" +
            "\"$type\":\"List[MacroContent.WaveMakerEffect], MacroContent\"," +
            "\"$values\":[]" +
            "}," +
            $"\"Id\":\"{macroId}\"," +
            "\"Version\":2" +
            "}";

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        return (json, hash);
    }

    private static string BuildPrefabArticleModelJson(string resourcePath)
    {
        string escapedPath = JsonSerializer.Serialize(resourcePath);
        return
            "{" +
            "\"$type\":\"MacroContent.PrefabArticleModel, Assembly-CSharp\"," +
            $"\"ResourcePath\":{escapedPath}," +
            "\"LocalPosition\":[0.0,0.0,0.0]," +
            "\"LocalRotation\":[0.0,0.0,0.0,1.0]," +
            "\"LocalScale\":[1.0,1.0,1.0]," +
            "\"EventValues\":{" +
            "\"$type\":\"System.Collections.Generic.Dictionary`2[[System.String, mscorlib],[System.Single, mscorlib]], mscorlib\"," +
            "\"Active\":0.5," +
            "\"Passive\":1.0" +
            "}," +
            $"\"Id\":\"{Guid.NewGuid()}\"," +
            "\"Version\":1" +
            "}";
    }

    private static bool IsValidHexHash(string? hash)
    {
        if (string.IsNullOrEmpty(hash) || (hash.Length & 1) != 0)
            return false;
        foreach (char c in hash)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    public List<StoredProject> GetTutorialProjects()
    {
        lock (_lock)
            return _projects.Values
                .Where(p => p.IsTutorial)
                .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }

    public StoredProject EnsureUserHasDefaultProject(string userId)
    {
        lock (_lock)
        {
            var existing = _projects.Values
                .Where(p => !p.IsTutorial && string.Equals(p.CreatorUserId, userId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.UpdatedAtUtc)
                .FirstOrDefault();
            if (existing is not null && GetScenesForProjectLocked(existing.Id).Count > 0)
                return existing;
        }

        return DuplicateProject(DefaultStarterTemplateId, userId)
            ?? CreateProject("Starter Wave", userId);
    }

    public StoredProject CreateProject(string name, string creatorUserId, string templateProjectId = "")
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var proj = new StoredProject
            {
                Id = Guid.NewGuid().ToString("N")[..24],
                Name = name,
                CreatorUserId = creatorUserId,
                TemplateProjectId = templateProjectId,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            _projects[proj.Id] = proj;
            SaveProjectsLocked();
            return proj;
        }
    }

    public bool UpdateProject(string projectId, string name)
    {
        lock (_lock)
        {
            if (!_projects.TryGetValue(projectId, out var proj))
                return false;
            proj.Name = name;
            proj.UpdatedAtUtc = DateTime.UtcNow;
            SaveProjectsLocked();
            return true;
        }
    }

    public StoredProject? GetProject(string projectId)
    {
        lock (_lock)
            return _projects.TryGetValue(projectId, out var p) ? p : null;
    }

    public List<StoredProject> GetProjectsByCreator(string creatorUserId)
    {
        lock (_lock)
            return _projects.Values
                .Where(p => !p.IsTutorial && string.Equals(p.CreatorUserId, creatorUserId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.UpdatedAtUtc)
                .ToList();
    }

    public StoredProject? DuplicateProject(string sourceProjectId, string? newCreatorUserId)
    {
        lock (_lock)
        {
            if (!_projects.TryGetValue(sourceProjectId, out var src))
                return null;

            var now = DateTime.UtcNow;
            var copy = new StoredProject
            {
                Id = Guid.NewGuid().ToString("N")[..24],
                Name = src.IsTutorial ? src.Name : $"{src.Name} (Copy)",
                CreatorUserId = string.IsNullOrEmpty(newCreatorUserId) ? src.CreatorUserId : newCreatorUserId,
                TemplateProjectId = src.IsTutorial ? src.Id : src.TemplateProjectId,
                IsTutorial = false,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            _projects[copy.Id] = copy;
            SaveProjectsLocked();

            foreach (var scene in GetScenesForProjectLocked(sourceProjectId))
            {
                string contents = scene.Contents;
                if (string.IsNullOrWhiteSpace(contents))
                {
                    (contents, _) = CreateEmptyMacroSceneJson();
                }
                else
                {
                    // Regenerate entity GUIDs so duplicated scenes have unique MacroModel / EntityModel Ids
                    // while preserving all skyboxes and visual prefabs from the source template.
                    contents = System.Text.RegularExpressions.Regex.Replace(
                        contents,
                        "\"Id\":\"[0-9a-fA-F-]{36}\"",
                        _ => $"\"Id\":\"{Guid.NewGuid()}\"");
                }
                string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contents)));

                var dupScene = new StoredScene
                {
                    Id = Guid.NewGuid().ToString("N")[..24],
                    Name = scene.Name,
                    CreatorUserId = copy.CreatorUserId,
                    ProjectId = copy.Id,
                    IsPersistent = scene.IsPersistent,
                    ContentsHash = hash,
                    Contents = contents,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                SaveSceneLocked(dupScene);
            }

            return copy;
        }
    }

    public bool DeleteProject(string projectId)
    {
        lock (_lock)
        {
            if (!_projects.Remove(projectId))
                return false;
            SaveProjectsLocked();
            foreach (var scene in GetScenesForProjectLocked(projectId))
            {
                string path = GetSceneFilePath(scene.Id);
                if (File.Exists(path)) File.Delete(path);
            }
            return true;
        }
    }

    public StoredScene CreateScene(string name, string creatorUserId, string projectId, bool isPersistent, string contentsHash, string contents)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var scene = new StoredScene
            {
                Id = Guid.NewGuid().ToString("N")[..24],
                Name = name,
                CreatorUserId = creatorUserId,
                ProjectId = projectId,
                IsPersistent = isPersistent,
                ContentsHash = contentsHash,
                Contents = contents,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            SaveSceneLocked(scene);
            return scene;
        }
    }

    public bool UpdateScene(string sceneId, string name, string contentsHash, string contents)
    {
        lock (_lock)
        {
            var scene = LoadSceneLocked(sceneId);
            if (scene is null) return false;
            scene.Name = name;
            scene.ContentsHash = contentsHash;
            scene.Contents = contents;
            scene.UpdatedAtUtc = DateTime.UtcNow;
            SaveSceneLocked(scene);
            return true;
        }
    }

    public StoredScene? GetScene(string sceneId)
    {
        lock (_lock) return LoadSceneLocked(sceneId);
    }

    public List<StoredScene> GetScenesForProject(string projectId)
    {
        lock (_lock) return GetScenesForProjectLocked(projectId);
    }

    public bool DeleteScene(string sceneId)
    {
        lock (_lock)
        {
            string path = GetSceneFilePath(sceneId);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    private List<StoredScene> GetScenesForProjectLocked(string projectId)
    {
        var result = new List<StoredScene>();
        if (!Directory.Exists(_scenesDir)) return result;
        foreach (var file in Directory.GetFiles(_scenesDir, "*.json"))
        {
            try
            {
                var sc = JsonSerializer.Deserialize<StoredScene>(File.ReadAllText(file), JsonOptions);
                if (sc is not null && string.Equals(sc.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsValidHexHash(sc.ContentsHash))
                    {
                        sc.ContentsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sc.Contents ?? string.Empty)));
                        SaveSceneLocked(sc);
                    }
                    result.Add(sc);
                }
            }
            catch { }
        }
        return result;
    }

    private StoredScene? LoadSceneLocked(string sceneId)
    {
        string path = GetSceneFilePath(sceneId);
        if (!File.Exists(path)) return null;
        var scene = JsonSerializer.Deserialize<StoredScene>(File.ReadAllText(path), JsonOptions);
        if (scene is not null && !IsValidHexHash(scene.ContentsHash))
        {
            scene.ContentsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scene.Contents ?? string.Empty)));
            SaveSceneLocked(scene);
        }
        return scene;
    }

    private void SaveSceneLocked(StoredScene scene)
    {
        File.WriteAllText(GetSceneFilePath(scene.Id), JsonSerializer.Serialize(scene, JsonOptions));
    }

    private string GetSceneFilePath(string sceneId) => Path.Combine(_scenesDir, $"{SanitizeKey(sceneId)}.json");

    private string GetDocFilePath(string userId, string virtualPath)
    {
        string safeUser = SanitizeKey(userId);
        string safePath = SanitizeKey(virtualPath);
        return Path.Combine(_docsDir, $"{safeUser}__{safePath}.json");
    }

    private static string SanitizeKey(string input)
    {
        if (string.IsNullOrEmpty(input)) return "empty";
        var chars = input.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray();
        return new string(chars);
    }
}
