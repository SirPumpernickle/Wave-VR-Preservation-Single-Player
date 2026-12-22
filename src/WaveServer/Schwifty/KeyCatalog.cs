using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WaveServer.Config;

namespace WaveServer.Schwifty;

public sealed class CryptKeyEntry
{
    public string Nickname { get; set; } = string.Empty;
    public string CryptKey { get; set; } = string.Empty;
    public bool IsRaw { get; set; } = false;
}

/// <summary>
/// Manages optional encryption/API keys served via Schwifty GetCryptKeys (OpCode 38).
/// Includes local deterministic keys for the client's local file cache (cache.3) and
/// allows users to supply any archived .wavepkg keys in data/keys.json.
/// </summary>
public sealed class KeyCatalog
{
    private readonly object _lock = new();
    private readonly string _keysFile;
    private Dictionary<string, CryptKeyEntry> _keys = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public KeyCatalog(ServerConfig config)
    {
        string dataDir = Path.GetFullPath(config.DataDirectory);
        Directory.CreateDirectory(dataDir);
        _keysFile = Path.Combine(dataDir, "keys.json");
        LoadOrCreate();
    }

    private void LoadOrCreate()
    {
        lock (_lock)
        {
            List<CryptKeyEntry>? list = null;
            if (File.Exists(_keysFile))
            {
                try
                {
                    list = JsonSerializer.Deserialize<List<CryptKeyEntry>>(File.ReadAllText(_keysFile), JsonOptions);
                }
                catch { }
            }

            bool modified = false;
            if (list is null || list.Count == 0)
            {
                list = new List<CryptKeyEntry>();
                modified = true;
            }

            if (!list.Any(k => string.Equals(k.Nickname, "cache.3", StringComparison.OrdinalIgnoreCase)))
            {
                // Local deterministic 32-byte AES key for WindowsFileCacheSystem v3 (2017-2018 builds)
                list.Add(CreateLocalCacheKeyEntry("cache.3"));
                modified = true;
            }

            if (!list.Any(k => string.Equals(k.Nickname, "cache.4", StringComparison.OrdinalIgnoreCase)))
            {
                // Local deterministic 32-byte AES key for WindowsFileCacheSystem v4 (2019-2020 builds)
                list.Add(CreateLocalCacheKeyEntry("cache.4"));
                modified = true;
            }

            if (!list.Any(k => string.Equals(k.Nickname, "GooglePolyAPIKey", StringComparison.OrdinalIgnoreCase)))
            {
                // Enables the in-game PolyService (instead of OfflinePolyService) for local 3D model loading
                list.Add(new CryptKeyEntry { Nickname = "GooglePolyAPIKey", CryptKey = "local-wave-poly-api-key", IsRaw = true });
                modified = true;
            }

            if (modified)
            {
                File.WriteAllText(_keysFile, JsonSerializer.Serialize(list, JsonOptions));
            }

            _keys = new Dictionary<string, CryptKeyEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in list)
            {
                if (!string.IsNullOrWhiteSpace(entry.Nickname) && !string.IsNullOrWhiteSpace(entry.CryptKey))
                {
                    _keys[entry.Nickname] = entry;
                }
            }
        }
    }

    private static CryptKeyEntry CreateLocalCacheKeyEntry(string nickname)
    {
        string suffix = nickname.StartsWith("cache.", StringComparison.OrdinalIgnoreCase)
            ? "v" + nickname.Substring("cache.".Length)
            : nickname;
        string localCacheKey = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes($"WaveServer-LocalCache-{suffix}")));
        return new CryptKeyEntry { Nickname = nickname, CryptKey = localCacheKey, IsRaw = false };
    }

    public List<Dictionary<string, object?>> GetKeysForNicknames(IEnumerable<string> nicknames)
    {
        lock (_lock)
        {
            var result = new List<Dictionary<string, object?>>();
            bool added = false;
            foreach (var name in nicknames)
            {
                if (!_keys.TryGetValue(name, out var entry) &&
                    name.StartsWith("cache.", StringComparison.OrdinalIgnoreCase))
                {
                    entry = CreateLocalCacheKeyEntry(name);
                    _keys[name] = entry;
                    added = true;
                }

                if (entry is not null)
                {
                    result.Add(new Dictionary<string, object?>
                    {
                        ["nickname"] = entry.Nickname,
                        ["cryptKey"] = entry.CryptKey,
                        ["isRaw"] = entry.IsRaw
                    });
                }
            }

            if (added)
            {
                File.WriteAllText(_keysFile, JsonSerializer.Serialize(_keys.Values.ToList(), JsonOptions));
            }
            return result;
        }
    }
}
