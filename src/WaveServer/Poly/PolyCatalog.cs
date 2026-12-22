using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WaveServer.Config;

namespace WaveServer.Poly;

public sealed class LocalPolyMetadata
{
    public string? Id { get; set; }
    public string? DisplayName { get; set; }
    public string? AuthorName { get; set; }
    public string? Description { get; set; }
    public string? Category { get; set; }
    public string[]? Keywords { get; set; }
    public int? TriangleCount { get; set; }
}

public sealed class LocalPolyAsset
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AuthorName { get; set; } = "Local Artist";
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = "objects";
    public string[] Keywords { get; set; } = Array.Empty<string>();
    public DateTime CreateTimeUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdateTimeUtc { get; set; } = DateTime.UtcNow;
    public int TriangleCount { get; set; } = 100;
    public string FormatType { get; set; } = "GLTF2";
    public string RootRelativePath { get; set; } = "model.gltf";
    public string ThumbnailRelativePath { get; set; } = "thumbnail.png";
    public string ThumbnailContentType { get; set; } = "image/png";
    public List<(string RelativePath, string ContentType)> Resources { get; } = new();

    // Virtual file contents (for unpacked .glb or auto-generated thumbnail)
    public Dictionary<string, (byte[] Bytes, string ContentType)> VirtualFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Disk base directory (for external .gltf + .bin + textures)
    public string? BaseDirectory { get; set; }
}

/// <summary>
/// Scans a local directory (data/models) for .gltf and .glb 3D models and exposes them
/// in Google Poly v1 API format so DJs can import local 3D models in-game.
/// </summary>
public sealed class PolyCatalog
{
    private readonly object _lock = new();
    private readonly string _modelsDir;
    private List<LocalPolyAsset> _assets = new();
    private DateTime _lastScanUtc = DateTime.MinValue;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ModelsDirectory => _modelsDir;

    public PolyCatalog(ServerConfig config)
    {
        string baseData = Path.GetFullPath(config.DataDirectory);
        _modelsDir = string.IsNullOrWhiteSpace(config.ModelsDirectory)
            ? Path.Combine(baseData, "models")
            : Path.GetFullPath(config.ModelsDirectory);

        Directory.CreateDirectory(_modelsDir);
        EnsureSampleModelIfEmpty();
        ScanModels();
    }

    public IReadOnlyList<LocalPolyAsset> QueryAssets(
        string? keywords,
        string? category,
        string? orderBy,
        int pageSize,
        string? pageToken,
        out int totalSize,
        out string? nextPageToken)
    {
        RefreshIfStale();

        lock (_lock)
        {
            IEnumerable<LocalPolyAsset> query = _assets;

            if (!string.IsNullOrWhiteSpace(keywords))
            {
                // WaveMaker's Explore Poly UI sends keywords="*" to mean "browse all curated/local models".
                string[] terms = keywords
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(t => t != "*")
                    .ToArray();
                if (terms.Length > 0)
                {
                    query = query.Where(a => terms.All(t =>
                        a.DisplayName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                        a.AuthorName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                        a.Description.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                        a.Category.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                        a.Id.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                        a.Keywords.Any(k => k.Contains(t, StringComparison.OrdinalIgnoreCase))));
                }
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                // If no asset matches the exact category, still allow matching if user didn't tag categories
                var catMatched = query.Where(a => string.Equals(a.Category, category, StringComparison.OrdinalIgnoreCase)).ToList();
                if (catMatched.Count > 0)
                    query = catMatched;
            }

            query = (orderBy ?? "BEST").ToUpperInvariant() switch
            {
                "NEWEST" => query.OrderByDescending(a => a.UpdateTimeUtc).ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase),
                "OLDEST" => query.OrderBy(a => a.CreateTimeUtc).ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase),
                _ => query.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            };

            var all = query.ToList();
            totalSize = all.Count;

            int offset = 0;
            if (!string.IsNullOrWhiteSpace(pageToken) && int.TryParse(pageToken, out int parsed) && parsed >= 0)
                offset = parsed;

            int take = Math.Clamp(pageSize <= 0 ? 20 : pageSize, 1, 100);
            var page = all.Skip(offset).Take(take).ToList();
            nextPageToken = (offset + page.Count < totalSize) ? (offset + page.Count).ToString() : null;
            return page;
        }
    }

    public LocalPolyAsset? FindById(string idOrName)
    {
        RefreshIfStale();
        string cleanId = idOrName.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
            ? idOrName["assets/".Length..]
            : idOrName;

        lock (_lock)
        {
            return _assets.FirstOrDefault(a => string.Equals(a.Id, cleanId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool TryGetFile(string assetId, string relativePath, out byte[] bytes, out string contentType)
    {
        bytes = Array.Empty<byte>();
        contentType = "application/octet-stream";

        var asset = FindById(assetId);
        if (asset is null) return false;

        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal))
            return false;

        if (asset.VirtualFiles.TryGetValue(normalized, out var virt))
        {
            bytes = virt.Bytes;
            contentType = virt.ContentType;
            return true;
        }

        if (!string.IsNullOrEmpty(asset.BaseDirectory))
        {
            string fullPath = Path.GetFullPath(Path.Combine(asset.BaseDirectory, normalized));
            string baseFull = Path.GetFullPath(asset.BaseDirectory);
            if (!fullPath.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
                return false;

            if (File.Exists(fullPath))
            {
                bytes = File.ReadAllBytes(fullPath);
                contentType = GuessContentType(fullPath);
                return true;
            }
        }

        return false;
    }

    public Dictionary<string, object?> ToPolyAssetJson(LocalPolyAsset asset, string baseUrl)
    {
        string trimmedBase = baseUrl.TrimEnd('/');
        string filePrefix = $"{trimmedBase}/files/{Uri.EscapeDataString(asset.Id)}";

        var resources = new List<Dictionary<string, object?>>();
        foreach (var (relPath, ct) in asset.Resources)
        {
            resources.Add(new Dictionary<string, object?>
            {
                ["relativePath"] = relPath,
                ["url"] = $"{filePrefix}/{EscapePathSegments(relPath)}",
                ["contentType"] = ct
            });
        }

        string rootUrl = $"{filePrefix}/{EscapePathSegments(asset.RootRelativePath)}";
        if (asset.VirtualFiles.TryGetValue(asset.RootRelativePath, out var rootVirt))
        {
            string ver = Convert.ToHexString(SHA256.HashData(rootVirt.Bytes))[..8].ToLowerInvariant();
            rootUrl += $"?v={ver}";
        }

        var format = new Dictionary<string, object?>
        {
            ["root"] = new Dictionary<string, object?>
            {
                ["relativePath"] = asset.RootRelativePath,
                ["url"] = rootUrl,
                ["contentType"] = "model/gltf+json"
            },
            ["resources"] = resources,
            ["formatComplexity"] = new Dictionary<string, object?>
            {
                ["triangleCount"] = asset.TriangleCount.ToString(),
                ["lodHint"] = 0
            },
            ["formatType"] = asset.FormatType
        };

        return new Dictionary<string, object?>
        {
            ["name"] = $"assets/{asset.Id}",
            ["displayName"] = asset.DisplayName,
            ["authorName"] = asset.AuthorName,
            ["description"] = asset.Description,
            ["createTime"] = asset.CreateTimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["updateTime"] = asset.UpdateTimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["formats"] = new[] { format },
            ["thumbnail"] = new Dictionary<string, object?>
            {
                ["relativePath"] = asset.ThumbnailRelativePath,
                ["url"] = $"{filePrefix}/{EscapePathSegments(asset.ThumbnailRelativePath)}",
                ["contentType"] = asset.ThumbnailContentType
            },
            ["license"] = "CREATIVE_COMMONS_BY",
            ["visibility"] = "PUBLIC",
            ["isCurated"] = true
        };
    }

    public void RefreshIfStale()
    {
        if ((DateTime.UtcNow - _lastScanUtc).TotalSeconds < 3.0)
            return;
        ScanModels();
    }

    public void ScanModels()
    {
        var found = new List<LocalPolyAsset>();
        if (!Directory.Exists(_modelsDir))
            return;

        // 1. Standalone .glb / .gltf files directly in models/
        foreach (var file in Directory.GetFiles(_modelsDir))
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext == ".glb")
            {
                TryLoadGlbAsset(file, null, found);
            }
            else if (ext == ".gltf")
            {
                TryLoadGltfAsset(file, _modelsDir, null, found);
            }
        }

        // 2. Subdirectories under models/ (supports both single-model folders and multi-GLB packs like ChristmasKit/)
        foreach (var dir in Directory.GetDirectories(_modelsDir))
        {
            LocalPolyMetadata? meta = null;
            string metaPath = Path.Combine(dir, "metadata.json");
            if (File.Exists(metaPath))
            {
                try { meta = JsonSerializer.Deserialize<LocalPolyMetadata>(File.ReadAllText(metaPath), JsonOptions); }
                catch { }
            }

            var gltfs = Directory.GetFiles(dir, "*.gltf", SearchOption.TopDirectoryOnly);
            var glbs = Directory.GetFiles(dir, "*.glb", SearchOption.TopDirectoryOnly);
            bool singleAssetInDir = (gltfs.Length + glbs.Length) == 1;

            foreach (var gltf in gltfs)
                TryLoadGltfAsset(gltf, dir, singleAssetInDir ? meta : null, found);

            foreach (var glb in glbs)
                TryLoadGlbAsset(glb, singleAssetInDir ? meta : null, found);
        }

        lock (_lock)
        {
            _assets = found;
            _lastScanUtc = DateTime.UtcNow;
        }
    }

    private void TryLoadGlbAsset(string glbPath, LocalPolyMetadata? meta, List<LocalPolyAsset> list)
    {
        try
        {
            string folderOrName = meta?.DisplayName
                ?? Path.GetFileNameWithoutExtension(glbPath);
            string id = meta?.Id ?? MakeStableId(Path.GetRelativePath(_modelsDir, glbPath));
            var fi = new FileInfo(glbPath);

            var unpacked = GlbUnpacker.UnpackGlb(File.ReadAllBytes(glbPath), Path.GetFileNameWithoutExtension(glbPath));
            var asset = new LocalPolyAsset
            {
                Id = id,
                DisplayName = folderOrName,
                AuthorName = meta?.AuthorName ?? "Local Model",
                Description = meta?.Description ?? $"Local GLB model ({fi.Name})",
                Category = meta?.Category ?? "objects",
                Keywords = meta?.Keywords ?? new[] { folderOrName, "local", "glb" },
                CreateTimeUtc = fi.CreationTimeUtc,
                UpdateTimeUtc = fi.LastWriteTimeUtc,
                TriangleCount = meta?.TriangleCount ?? unpacked.EstimatedTriangleCount,
                FormatType = "GLTF2",
                RootRelativePath = unpacked.RootFileName,
                BaseDirectory = Path.GetDirectoryName(glbPath)
            };

            asset.VirtualFiles[unpacked.RootFileName] = (unpacked.RootBytes, "model/gltf+json");
            foreach (var kv in unpacked.Resources)
            {
                asset.VirtualFiles[kv.Key] = kv.Value;
                asset.Resources.Add((kv.Key, kv.Value.ContentType));
            }

            AttachThumbnail(asset, Path.GetDirectoryName(glbPath), Path.GetFileNameWithoutExtension(glbPath));
            list.Add(asset);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Poly] Failed to load GLB '{glbPath}': {ex.Message}");
        }
    }

    private void TryLoadGltfAsset(string gltfPath, string baseDir, LocalPolyMetadata? meta, List<LocalPolyAsset> list)
    {
        try
        {
            string dirName = Path.GetFileName(baseDir);
            string defaultName = string.Equals(baseDir, _modelsDir, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(gltfPath)
                : dirName;
            string id = meta?.Id ?? MakeStableId(Path.GetRelativePath(_modelsDir, gltfPath));
            var fi = new FileInfo(gltfPath);

            string rawJson = File.ReadAllText(gltfPath, Encoding.UTF8);
            string formatType = DetectGltfFormatType(rawJson);

            var asset = new LocalPolyAsset
            {
                Id = id,
                DisplayName = meta?.DisplayName ?? defaultName,
                AuthorName = meta?.AuthorName ?? "Local Model",
                Description = meta?.Description ?? $"Local glTF model ({fi.Name})",
                Category = meta?.Category ?? "objects",
                Keywords = meta?.Keywords ?? new[] { defaultName, "local", "gltf" },
                CreateTimeUtc = fi.CreationTimeUtc,
                UpdateTimeUtc = fi.LastWriteTimeUtc,
                FormatType = formatType,
                RootRelativePath = Path.GetFileName(gltfPath),
                BaseDirectory = baseDir
            };

            // Always normalize GLTF2 JSON so embedded data: URIs are unpacked AND nested `extras`
            // (which crash Poly Toolkit's Dictionary<string,string> parser) are stripped cleanly.
            if (formatType == "GLTF2")
            {
                var normalized = GlbUnpacker.NormalizeGltfJson(rawJson, null, Path.GetFileNameWithoutExtension(gltfPath));
                asset.RootRelativePath = normalized.RootFileName;
                asset.TriangleCount = meta?.TriangleCount ?? normalized.EstimatedTriangleCount;
                asset.VirtualFiles[normalized.RootFileName] = (normalized.RootBytes, "model/gltf+json");
                foreach (var kv in normalized.Resources)
                {
                    asset.VirtualFiles[kv.Key] = kv.Value;
                    asset.Resources.Add((kv.Key, kv.Value.ContentType));
                }
            }
            else if (JsonNode.Parse(rawJson) is JsonObject rootObj)
            {
                asset.TriangleCount = meta?.TriangleCount ?? GlbUnpacker.EstimateTriangleCount(rootObj);
            }

            // Collect external relative URIs referenced in buffers and images
            var referenced = CollectExternalUris(rawJson);
            var added = new HashSet<string>(asset.Resources.Select(r => r.RelativePath), StringComparer.OrdinalIgnoreCase);

            foreach (var rel in referenced)
            {
                if (added.Contains(rel)) continue;
                string full = Path.Combine(baseDir, rel);
                if (File.Exists(full))
                {
                    asset.Resources.Add((rel, GuessContentType(full)));
                    added.Add(rel);
                }
            }

            // If inside a dedicated subfolder, also include any sibling .bin / image files not already listed
            if (!string.Equals(baseDir, _modelsDir, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var sibling in Directory.GetFiles(baseDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(baseDir, sibling).Replace('\\', '/');
                    string fileName = Path.GetFileName(sibling);
                    if (string.Equals(sibling, gltfPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (fileName.Equals("metadata.json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (fileName.StartsWith("thumbnail.", StringComparison.OrdinalIgnoreCase)) continue;
                    if (added.Contains(rel)) continue;

                    string ext = Path.GetExtension(sibling).ToLowerInvariant();
                    if (ext is ".bin" or ".png" or ".jpg" or ".jpeg" or ".glsl" or ".webp" or ".bmp")
                    {
                        asset.Resources.Add((rel, GuessContentType(sibling)));
                        added.Add(rel);
                    }
                }
            }

            AttachThumbnail(asset, baseDir, Path.GetFileNameWithoutExtension(gltfPath));
            list.Add(asset);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Poly] Failed to load glTF '{gltfPath}': {ex.Message}");
        }
    }

    private void AttachThumbnail(LocalPolyAsset asset, string? dir, string stem)
    {
        if (!string.IsNullOrEmpty(dir))
        {
            string[] candidates =
            {
                "thumbnail.png", "thumbnail.jpg", "thumbnail.jpeg",
                $"{stem}.png", $"{stem}.jpg", $"{stem}.jpeg",
                "preview.png", "preview.jpg"
            };
            foreach (var name in candidates)
            {
                string full = Path.Combine(dir, name);
                if (File.Exists(full))
                {
                    asset.ThumbnailRelativePath = name;
                    asset.ThumbnailContentType = GuessContentType(full);
                    return;
                }
            }
        }

        // Generate a crisp deterministic colored PNG thumbnail in memory
        byte[] png = GeneratePlaceholderThumbnailPng(asset.Id, 128, 128);
        asset.ThumbnailRelativePath = "thumbnail.png";
        asset.ThumbnailContentType = "image/png";
        asset.VirtualFiles["thumbnail.png"] = (png, "image/png");
    }

    private void EnsureSampleModelIfEmpty()
    {
        if (Directory.GetFiles(_modelsDir, "*.gltf", SearchOption.AllDirectories).Length > 0 ||
            Directory.GetFiles(_modelsDir, "*.glb", SearchOption.AllDirectories).Length > 0)
            return;

        try
        {
            string sampleDir = Path.Combine(_modelsDir, "WaveCrystal");
            Directory.CreateDirectory(sampleDir);

            // Build a clean glTF 2.0 faceted octahedron crystal (24 vertices with flat normals, 8 triangles = 24 indices)
            var verts = new List<float>();
            var norms = new List<float>();
            var indices = new List<ushort>();

            (float x, float y, float z)[] top = { (0, 1f, 0) };
            (float x, float y, float z)[] bot = { (0, -1f, 0) };
            (float x, float y, float z)[] ring =
            {
                (0.65f, 0f, 0f),
                (0f, 0f, 0.65f),
                (-0.65f, 0f, 0f),
                (0f, 0f, -0.65f)
            };

            void AddTri((float x, float y, float z) a, (float x, float y, float z) b, (float x, float y, float z) c)
            {
                float ux = b.x - a.x, uy = b.y - a.y, uz = b.z - a.z;
                float vx = c.x - a.x, vy = c.y - a.y, vz = c.z - a.z;
                float nx = uy * vz - uz * vy;
                float ny = uz * vx - ux * vz;
                float nz = ux * vy - uy * vx;
                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 0) { nx /= len; ny /= len; nz /= len; }

                ushort baseIdx = (ushort)(verts.Count / 3);
                foreach (var p in new[] { a, b, c })
                {
                    verts.Add(p.x); verts.Add(p.y); verts.Add(p.z);
                    norms.Add(nx); norms.Add(ny); norms.Add(nz);
                }
                indices.Add(baseIdx);
                indices.Add((ushort)(baseIdx + 1));
                indices.Add((ushort)(baseIdx + 2));
            }

            for (int i = 0; i < 4; i++)
            {
                var p1 = ring[i];
                var p2 = ring[(i + 1) % 4];
                AddTri(top[0], p2, p1);
                AddTri(bot[0], p1, p2);
            }

            int posByteLen = verts.Count * 4;
            int normByteLen = norms.Count * 4;
            int idxByteLen = indices.Count * 2;
            int totalBinLen = posByteLen + normByteLen + idxByteLen;
            // Pad to 4-byte boundary
            int paddedLen = (totalBinLen + 3) & ~3;
            byte[] bin = new byte[paddedLen];

            int off = 0;
            foreach (float f in verts) { BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(off, 4), f); off += 4; }
            foreach (float f in norms) { BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(off, 4), f); off += 4; }
            foreach (ushort idx in indices) { BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(off, 2), idx); off += 2; }

            File.WriteAllBytes(Path.Combine(sampleDir, "buffer.bin"), bin);

            var gltf = new
            {
                asset = new { version = "2.0", generator = "WaveServer Local Poly" },
                scene = 0,
                scenes = new[] { new { nodes = new[] { 0 } } },
                nodes = new[] { new { name = "WaveCrystal", mesh = 0 } },
                materials = new[]
                {
                    new
                    {
                        name = "CrystalMat",
                        pbrMetallicRoughness = new
                        {
                            baseColorFactor = new[] { 0.25f, 0.85f, 1.0f, 1.0f },
                            metallicFactor = 0.2f,
                            roughnessFactor = 0.25f
                        },
                        emissiveFactor = new[] { 0.08f, 0.25f, 0.35f }
                    }
                },
                meshes = new[]
                {
                    new
                    {
                        name = "CrystalMesh",
                        primitives = new[]
                        {
                            new
                            {
                                attributes = new { POSITION = 0, NORMAL = 1 },
                                indices = 2,
                                material = 0
                            }
                        }
                    }
                },
                buffers = new[] { new { uri = "buffer.bin", byteLength = paddedLen } },
                bufferViews = new[]
                {
                    new { buffer = 0, byteOffset = 0, byteLength = posByteLen, target = 34962 },
                    new { buffer = 0, byteOffset = posByteLen, byteLength = normByteLen, target = 34962 },
                    new { buffer = 0, byteOffset = posByteLen + normByteLen, byteLength = idxByteLen, target = 34963 }
                },
                accessors = new object[]
                {
                    new { bufferView = 0, componentType = 5126, count = 24, type = "VEC3", min = new[] { -0.65f, -1.0f, -0.65f }, max = new[] { 0.65f, 1.0f, 0.65f } },
                    new { bufferView = 1, componentType = 5126, count = 24, type = "VEC3" },
                    new { bufferView = 2, componentType = 5123, count = 24, type = "SCALAR" }
                }
            };

            File.WriteAllText(Path.Combine(sampleDir, "WaveCrystal.gltf"), JsonSerializer.Serialize(gltf, JsonOptions));
            File.WriteAllBytes(Path.Combine(sampleDir, "thumbnail.png"), GeneratePlaceholderThumbnailPng("WaveCrystal", 128, 128));
            File.WriteAllText(Path.Combine(sampleDir, "metadata.json"), JsonSerializer.Serialize(new LocalPolyMetadata
            {
                Id = "local_wave_crystal",
                DisplayName = "Wave Crystal (Sample)",
                AuthorName = "Local Archive",
                Description = "Starter sample 3D glTF model. Drop your own .gltf or .glb files into data/models/!",
                Category = "objects",
                Keywords = new[] { "crystal", "sample", "wave", "gem", "stage" },
                TriangleCount = 8
            }, JsonOptions));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Poly] Could not create starter sample model: {ex.Message}");
        }
    }

    private static string DetectGltfFormatType(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("asset", out var asset) &&
                asset.TryGetProperty("version", out var ver) &&
                ver.ValueKind == JsonValueKind.String &&
                (ver.GetString()?.StartsWith("1.", StringComparison.Ordinal) ?? false))
            {
                return "GLTF";
            }
        }
        catch { }
        return "GLTF2";
    }

    private static List<string> CollectExternalUris(string gltfJson)
    {
        var uris = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(gltfJson);
            void ScanArray(string propName)
            {
                if (!doc.RootElement.TryGetProperty(propName, out var arr)) return;
                if (arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                        AddUri(el);
                }
                else if (arr.ValueKind == JsonValueKind.Object)
                {
                    // glTF 1.0 uses maps for buffers/images/shaders
                    foreach (var prop in arr.EnumerateObject())
                        AddUri(prop.Value);
                }
            }

            void AddUri(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Object &&
                    el.TryGetProperty("uri", out var u) &&
                    u.ValueKind == JsonValueKind.String)
                {
                    string s = u.GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(s) && !s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && !s.Contains("://"))
                        uris.Add(Uri.UnescapeDataString(s).Replace('\\', '/'));
                }
            }

            ScanArray("buffers");
            ScanArray("images");
            ScanArray("shaders");
        }
        catch { }
        return uris;
    }

    private static string MakeStableId(string relativePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(relativePath.ToLowerInvariant()));
        return "local_" + Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string EscapePathSegments(string relPath)
    {
        var parts = relPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', parts.Select(Uri.EscapeDataString));
    }

    private static string GuessContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".gltf" => "model/gltf+json",
        ".glb" => "model/gltf-binary",
        ".bin" => "application/octet-stream",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".glsl" or ".vert" or ".frag" => "text/plain",
        _ => "application/octet-stream"
    };

    /// <summary>
    /// Generates a valid 24-bit RGB PNG thumbnail with a deterministic gradient and diamond emblem.
    /// Zero external imaging dependencies required.
    /// </summary>
    public static byte[] GeneratePlaceholderThumbnailPng(string seed, int width, int height)
    {
        byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        byte r1 = (byte)(40 + (h[0] % 140));
        byte g1 = (byte)(60 + (h[1] % 140));
        byte b1 = (byte)(120 + (h[2] % 120));

        byte r2 = (byte)(20 + (h[3] % 80));
        byte g2 = (byte)(20 + (h[4] % 80));
        byte b2 = (byte)(50 + (h[5] % 120));

        // Raw scanlines: filter byte (0) + RGB per pixel
        byte[] raw = new byte[height * (1 + width * 3)];
        float cx = width * 0.5f;
        float cy = height * 0.5f;
        float radius = MathF.Min(width, height) * 0.34f;

        for (int y = 0; y < height; y++)
        {
            int rowStart = y * (1 + width * 3);
            raw[rowStart] = 0; // None filter
            float ty = (float)y / Math.Max(1, height - 1);

            for (int x = 0; x < width; x++)
            {
                float tx = (float)x / Math.Max(1, width - 1);
                float dx = MathF.Abs(x - cx);
                float dy = MathF.Abs(y - cy);
                bool insideDiamond = (dx + dy) < radius;

                byte r, g, b;
                if (insideDiamond)
                {
                    float shade = (x < cx) ? 1.15f : 0.85f;
                    r = (byte)Math.Clamp((int)(r1 * shade + 60), 0, 255);
                    g = (byte)Math.Clamp((int)(g1 * shade + 70), 0, 255);
                    b = (byte)Math.Clamp((int)(b1 * shade + 80), 0, 255);
                }
                else
                {
                    float t = (tx * 0.4f + ty * 0.6f);
                    r = (byte)(r2 + (r1 - r2) * t * 0.5f);
                    g = (byte)(g2 + (g1 - g2) * t * 0.5f);
                    b = (byte)(b2 + (b1 - b2) * t * 0.5f);
                }

                int px = rowStart + 1 + x * 3;
                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
            }
        }

        using var ms = new MemoryStream();
        // PNG signature
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        // IHDR
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WritePngChunk(ms, "IHDR", ihdr);

        // IDAT (zlib compressed)
        using (var idatMs = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw, 0, raw.Length);
            WritePngChunk(ms, "IDAT", idatMs.ToArray());
        }

        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);

        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        uint crc = ComputeCrc32(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        s.Write(lenBuf);
    }

    private static uint ComputeCrc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte x in a) crc = UpdateCrc(crc, x);
        foreach (byte x in b) crc = UpdateCrc(crc, x);
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (int i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        return crc;
    }
}
