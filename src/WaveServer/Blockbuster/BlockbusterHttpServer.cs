using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;
using WaveServer.Config;
using WaveServer.Poly;
using WaveServer.Schwifty;

namespace WaveServer.Blockbuster;

/// <summary>
/// Clean-room local HTTP/1.1 REST server (built on TcpListener rather than HTTP.sys HttpListener
/// so bodyless POST requests from Unity/Mono HttpWebRequest without a Content-Length header do not
/// get rejected with HTTP 411 Length Required).
/// Supports:
/// - 0.7-0.12: /v1/users/authenticate and /v1/documents (Home Cave saves & macros)
/// - 0.13-0.25: /v1/projects, /v1/projects/duplicate, /v1/scenes, /v1/browserdata, /v1/articledescriptors (WaveMaker)
/// </summary>
public sealed class BlockbusterHttpServer : IDisposable
{
    private readonly ServerConfig _config;
    private readonly PersistenceStore _store;
    private readonly PolyCatalog? _polyCatalog;
    private readonly PolyHttpServer? _polyServer;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public BlockbusterHttpServer(
        ServerConfig config,
        PersistenceStore store,
        PolyCatalog? polyCatalog = null,
        PolyHttpServer? polyServer = null)
    {
        _config = config;
        _store = store;
        _polyCatalog = polyCatalog;
        _polyServer = polyServer;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Parse(_config.BindAddress), _config.BlockbusterPort);
        _listener.Start();
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        Console.WriteLine($"[Blockbuster] Listening on http://{_config.BindAddress}:{_config.BlockbusterPort}/v1");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Console.WriteLine($"[Blockbuster] Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                using var stream = client.GetStream();

                var req = await ReadHttpRequestAsync(stream, ct);
                if (req is null) return;

                if (_config.VerboseLogging)
                    Console.WriteLine($"[Blockbuster] {req.Method} {req.RawUrl}");

                var (status, contentType, body) = DispatchRaw(req);
                await WriteResponseAsync(stream, status, contentType, body, ct);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging)
                    Console.WriteLine($"[Blockbuster] Request error: {ex.Message}");
            }
        }
    }

    private (int StatusCode, string ContentType, byte[] Body) DispatchRaw(RawHttpRequest req)
    {
        // Collapse repeated slashes (e.g. /v1//template-images/id.png)
        string path = req.Path;
        while (path.Contains("//", StringComparison.Ordinal))
            path = path.Replace("//", "/", StringComparison.Ordinal);
        path = path.TrimEnd('/');

        string relPath = path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)
            ? path[3..]
            : path.Equals("/v1", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : path;

        // Serve PNG preview thumbnails for "Add Waves" browser templates
        if (req.Method == "GET" && relPath.StartsWith("/template-images/", StringComparison.OrdinalIgnoreCase))
        {
            string file = Uri.UnescapeDataString(relPath["/template-images/".Length..]);
            string seed = file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
            if (string.IsNullOrWhiteSpace(seed)) seed = "wave-template";
            byte[] png = PolyCatalog.GeneratePlaceholderThumbnailPng("template:" + seed, 256, 144);
            return (200, "image/png", png);
        }

        var (status, payload) = Dispatch(req);
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        return (status, "application/json; charset=utf-8", jsonBytes);
    }

    private (int StatusCode, object Payload) Dispatch(RawHttpRequest req)
    {
        // Collapse repeated slashes (e.g. /v1//users/authenticate -> /v1/users/authenticate)
        string path = req.Path;
        while (path.Contains("//", StringComparison.Ordinal))
            path = path.Replace("//", "/", StringComparison.Ordinal);
        path = path.TrimEnd('/');

        string relPath = path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)
            ? path[3..]
            : path.Equals("/v1", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : path;

        string method = req.Method;
        var query = req.Query;

        // 1. Authenticate
        if (method == "POST" && relPath.Equals("/users/authenticate", StringComparison.OrdinalIgnoreCase))
        {
            return (200, new { token = "local-blockbuster-token" });
        }

        // 2. Legacy Documents (/v1/documents)
        if (relPath.Equals("/documents", StringComparison.OrdinalIgnoreCase))
        {
            return HandleDocuments(req);
        }

        // 3. WaveMaker Projects (/v1/projects, /v1/projects/duplicate, /v1/projects/{id})
        if (relPath.Equals("/projects/duplicate", StringComparison.OrdinalIgnoreCase) && method == "POST")
        {
            string srcId = query["id"] ?? string.Empty;
            string? creatorId = query["creatorUserID"];
            var dup = _store.DuplicateProject(srcId, creatorId);
            if (dup is null)
                return (404, new { error = "Project not found" });
            return (200, new { newProjectID = dup.Id });
        }

        if (relPath.Equals("/projects", StringComparison.OrdinalIgnoreCase))
        {
            if (method == "POST")
            {
                string name = query["name"] ?? "Untitled Project";
                string creatorId = query["creatorUserID"] ?? "local";
                var proj = _store.CreateProject(name, creatorId);
                return (200, new { id = proj.Id });
            }

            if (method == "PUT")
            {
                string id = query["id"] ?? string.Empty;
                string name = query["name"] ?? "Untitled Project";
                if (!_store.UpdateProject(id, name))
                    return (404, new { error = "Project not found" });
                return (200, new { ok = true });
            }

            if (method == "GET")
            {
                if (string.Equals(query["tutorial"], "true", StringComparison.OrdinalIgnoreCase))
                {
                    var tutorials = _store.GetTutorialProjects().Select(ToProjectJson).ToList();
                    return (200, new { projects = tutorials });
                }

                string creatorId = query["creatorUserID"] ?? string.Empty;
                var projects = _store.GetProjectsByCreator(creatorId).Select(ToProjectJson).ToList();
                return (200, new { projects });
            }
        }

        if (relPath.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase))
        {
            string projectId = Uri.UnescapeDataString(relPath["/projects/".Length..]);
            if (method == "GET")
            {
                var proj = _store.GetProject(projectId);
                if (proj is null)
                    return (404, new { error = "Project not found" });

                string metaMode = (query["metadata"] ?? "none").ToLowerInvariant();
                var payload = new Dictionary<string, object?>();
                if (metaMode != "only")
                    payload["project"] = ToProjectJson(proj);

                if (metaMode != "none")
                {
                    var sceneMap = new Dictionary<string, object?>();
                    foreach (var sc in _store.GetScenesForProject(projectId))
                        sceneMap[sc.Id] = ToSceneMetadataJson(sc);
                    payload["scenes"] = sceneMap;
                }

                return (200, payload);
            }

            if (method == "DELETE")
            {
                if (!_store.DeleteProject(projectId))
                    return (404, new { error = "Project not found" });
                return (200, new { ok = true });
            }
        }

        // 4. WaveMaker Scenes (/v1/scenes, /v1/scenes/{id})
        if (relPath.Equals("/scenes", StringComparison.OrdinalIgnoreCase))
        {
            if (method == "PUT" || method == "POST")
            {
                string id = query["id"] ?? string.Empty;
                string name = query["name"] ?? "Scene";
                string hash = query["contentsHash"] ?? string.Empty;
                string contents = ReadJsonProperty(req.BodyText, "contents");

                if (!string.IsNullOrEmpty(id))
                {
                    if (!_store.UpdateScene(id, name, hash, contents))
                        return (404, new { error = "Scene not found" });
                    return (200, new { id });
                }
                else
                {
                    string creatorId = query["creatorUserID"] ?? "local";
                    string projectId = query["projectID"] ?? string.Empty;
                    bool isPersistent = string.Equals(query["isPersistent"], "true", StringComparison.OrdinalIgnoreCase);
                    var scene = _store.CreateScene(name, creatorId, projectId, isPersistent, hash, contents);
                    return (200, new { id = scene.Id });
                }
            }

            if (method == "GET")
            {
                string idsParam = query["ids"] ?? string.Empty;
                var result = new Dictionary<string, object?>();
                foreach (var sid in idsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var sc = _store.GetScene(sid);
                    if (sc is not null)
                        result[sc.Id] = ToSceneFullJson(sc);
                }
                return (200, result);
            }
        }

        if (relPath.StartsWith("/scenes/", StringComparison.OrdinalIgnoreCase) && method == "DELETE")
        {
            string sceneId = Uri.UnescapeDataString(relPath["/scenes/".Length..]);
            if (!_store.DeleteScene(sceneId))
                return (404, new { error = "Scene not found" });
            return (200, new { ok = true });
        }

        // 5. WaveMaker Browser Data & Article Descriptors
        if (relPath.Equals("/browserdata", StringComparison.OrdinalIgnoreCase) && method == "GET")
        {
            return (200, new
            {
                browserTemplates = BuildBrowserTemplates(),
                browserSections = BuildDefaultBrowserSections()
            });
        }

        if (relPath.Equals("/articledescriptors", StringComparison.OrdinalIgnoreCase) && method == "GET")
        {
            string search = query["searchText"] ?? string.Empty;
            string catsParam = query["categories"] ?? string.Empty;
            string ruleSet = query["ruleSetPath"] ?? string.Empty;
            string service = query["service"] ?? string.Empty;
            return (200, new
            {
                articleDescriptors = QueryBuiltInArticles(search, catsParam, ruleSet, service)
            });
        }

        return (404, new { error = "Not found" });
    }

    private (int StatusCode, object Payload) HandleDocuments(RawHttpRequest req)
    {
        string userId = req.Query["userID"] ?? string.Empty;
        string virtualPath = req.Query["virtualPath"] ?? string.Empty;

        if (req.Method == "GET")
        {
            bool hashOnly = string.Equals(req.Query["hashOnly"], "true", StringComparison.OrdinalIgnoreCase);
            var doc = _store.LoadDocument(userId, virtualPath);
            if (doc is null)
                return (404, new { error = "Document not found" });

            if (hashOnly)
                return (200, new { encodedHash = doc.EncodedHash });
            return (200, new { encodedHash = doc.EncodedHash, data = doc.Data });
        }

        if (req.Method == "PUT" || req.Method == "POST")
        {
            string hash = req.Query["hash"] ?? string.Empty;
            string data = ReadJsonProperty(req.BodyText, "data");
            _store.SaveDocument(userId, virtualPath, hash, data);
            return (200, new { ok = true });
        }

        return (405, new { error = "Method not allowed" });
    }

    private static string ReadJsonProperty(string bodyText, string propName)
    {
        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            using var doc = JsonDocument.Parse(bodyText);
            if (doc.RootElement.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static async Task<RawHttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        // Read until \r\n\r\n header boundary, preserving any extra body bytes already read
        var buffer = new MemoryStream();
        byte[] tmp = new byte[4096];
        int headerEnd = -1;

        while (headerEnd < 0 && buffer.Length < 65536)
        {
            int n = await stream.ReadAsync(tmp, ct);
            if (n <= 0) break;
            buffer.Write(tmp, 0, n);

            byte[] arr = buffer.GetBuffer();
            int len = (int)buffer.Length;
            for (int i = Math.Max(0, len - n - 3); i <= len - 4; i++)
            {
                if (arr[i] == '\r' && arr[i + 1] == '\n' && arr[i + 2] == '\r' && arr[i + 3] == '\n')
                {
                    headerEnd = i;
                    break;
                }
            }
        }

        if (headerEnd < 0) return null;

        byte[] allBytes = buffer.GetBuffer();
        int totalRead = (int)buffer.Length;
        string headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2) return null;

        string method = reqLine[0].ToUpperInvariant();
        string rawUrl = reqLine[1];

        int contentLength = 0;
        bool isChunked = false;
        bool expectContinue = false;

        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out int cl))
                contentLength = Math.Max(0, cl);
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && val.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                isChunked = true;
            else if (name.Equals("Expect", StringComparison.OrdinalIgnoreCase) && val.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                expectContinue = true;
        }

        if (expectContinue)
        {
            byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, ct);
            await stream.FlushAsync(ct);
        }

        int bodyStart = headerEnd + 4;
        int alreadyHave = totalRead - bodyStart;
        var bodyMs = new MemoryStream();
        if (alreadyHave > 0)
            bodyMs.Write(allBytes, bodyStart, alreadyHave);

        string bodyText = string.Empty;
        if (isChunked)
        {
            bodyText = await ReadChunkedBodyAsync(stream, bodyMs, ct);
        }
        else if (contentLength > 0)
        {
            while (bodyMs.Length < contentLength)
            {
                int want = Math.Min(tmp.Length, contentLength - (int)bodyMs.Length);
                int n = await stream.ReadAsync(tmp.AsMemory(0, want), ct);
                if (n <= 0) break;
                bodyMs.Write(tmp, 0, n);
            }
            bodyText = Encoding.UTF8.GetString(bodyMs.GetBuffer(), 0, (int)Math.Min(bodyMs.Length, contentLength));
        }

        int qIdx = rawUrl.IndexOf('?');
        string path = qIdx >= 0 ? rawUrl[..qIdx] : rawUrl;
        string queryStr = qIdx >= 0 ? rawUrl[(qIdx + 1)..] : string.Empty;

        return new RawHttpRequest
        {
            Method = method,
            RawUrl = rawUrl,
            Path = path,
            Query = HttpUtility.ParseQueryString(queryStr),
            BodyText = bodyText
        };
    }

    private static async Task<string> ReadChunkedBodyAsync(NetworkStream stream, MemoryStream preRead, CancellationToken ct)
    {
        var raw = new MemoryStream();
        preRead.Position = 0;
        preRead.CopyTo(raw);
        var decoded = new MemoryStream();
        byte[] tmp = new byte[4096];
        int pos = 0;

        while (true)
        {
            // Find chunk size line \r\n
            int crlf = FindCrlf(raw, pos);
            while (crlf < 0)
            {
                int n = await stream.ReadAsync(tmp, ct);
                if (n <= 0) return Encoding.UTF8.GetString(decoded.ToArray());
                raw.Position = raw.Length;
                raw.Write(tmp, 0, n);
                crlf = FindCrlf(raw, pos);
            }

            string sizeLine = Encoding.ASCII.GetString(raw.GetBuffer(), pos, crlf - pos).Split(';')[0].Trim();
            pos = crlf + 2;
            if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, null, out int chunkLen) || chunkLen <= 0)
                break;

            while (raw.Length < pos + chunkLen + 2)
            {
                int n = await stream.ReadAsync(tmp, ct);
                if (n <= 0) break;
                raw.Position = raw.Length;
                raw.Write(tmp, 0, n);
            }

            int take = (int)Math.Min(chunkLen, Math.Max(0, raw.Length - pos));
            decoded.Write(raw.GetBuffer(), pos, take);
            pos += take + 2;
        }

        return Encoding.UTF8.GetString(decoded.ToArray());
    }

    private static int FindCrlf(MemoryStream ms, int start)
    {
        byte[] buf = ms.GetBuffer();
        int len = (int)ms.Length;
        for (int i = start; i <= len - 2; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n') return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int statusCode, string contentType, byte[] body, CancellationToken ct)
    {
        string statusText = statusCode switch
        {
            200 => "OK",
            404 => "Not Found",
            405 => "Method Not Allowed",
            _ => "Error"
        };
        string header =
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            $"Connection: close\r\n" +
            $"\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static Dictionary<string, object?> ToProjectJson(StoredProject p) => new()
    {
        ["_id"] = p.Id,
        ["name"] = p.Name,
        ["creatorUserID"] = p.CreatorUserId,
        ["templateProjectID"] = p.TemplateProjectId ?? string.Empty,
        ["createdAt"] = p.CreatedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        ["updatedAt"] = p.UpdatedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
    };

    private static Dictionary<string, object?> ToSceneMetadataJson(StoredScene s) => new()
    {
        ["name"] = s.Name,
        ["creatorUserID"] = s.CreatorUserId,
        ["isPersistent"] = s.IsPersistent,
        ["contentsHash"] = s.ContentsHash,
        ["createdAt"] = s.CreatedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        ["updatedAt"] = s.UpdatedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
    };

    private static Dictionary<string, object?> ToSceneFullJson(StoredScene s)
    {
        var d = ToSceneMetadataJson(s);
        d["_id"] = s.Id;
        d["projectID"] = s.ProjectId;
        d["contents"] = s.Contents;
        return d;
    }

    private sealed record BuiltInArticle(
        string Id,
        string Name,
        string ResourcePath,
        string RuleSetPath,
        string GizmoType,
        string[] Categories);

    // Every built-in Wave article marked visible (HideFromBrowser = false) in GlobalValues.WaveArticles
    private static readonly BuiltInArticle[] BuiltInWaveArticles =
    {
        // Tunnels & Rings (7)
        new("5c0000000000000000000001", "Hyper Tunnel",            "MacroBuilder/Articles/SpinningHyperTunnel.prefab", "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "TunnelsAndRings" }),
        new("5c0000000000000000000002", "Double Tunnel",           "MacroBuilder/Articles/DoubleTunnel.prefab",        "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "TunnelsAndRings" }),
        new("5c0000000000000000000003", "Spiral",                  "MacroBuilder/Articles/BlueSpiral.prefab",          "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "TunnelsAndRings" }),
        new("5c0000000000000000000004", "Light Streaks",           "MacroBuilder/Articles/LightStreaks.prefab",        "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "TunnelsAndRings" }),
        new("5c0000000000000000000005", "Triangle Tunnel",         "MacroBuilder/Articles/TriangleTunnel.prefab",      "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "TunnelsAndRings" }),
        new("5c0000000000000000000006", "Giant Disc",              "MacroBuilder/Articles/GiantDisc.prefab",           "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "TunnelsAndRings" }),
        new("5c0000000000000000000007", "Pink Tunnel",             "MacroBuilder/Articles/PinkTunnel.prefab",          "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "TunnelsAndRings" }),

        // Particles & Trails (13)
        new("5c0000000000000000000010", "Ambient Blue Particles",  "MacroBuilder/Articles/AmbientBlueParticles.prefab", "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000011", "Galaxies",                "MacroBuilder/Articles/BlueGalaxySpray.prefab",      "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000012", "Flowing Particle Trails", "MacroBuilder/Articles/FlowingParticleTrails.prefab","ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000013", "Symmetry Trails",         "MacroBuilder/Articles/SymmetryTrails.prefab",       "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000014", "Attract Particles",       "MacroBuilder/Articles/AttractSprayBomb.prefab",     "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000015", "Particle Wall",           "MacroBuilder/Articles/EpochSpray.prefab",           "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000016", "Epic Spray",              "MacroBuilder/Articles/GreenCraySpray.prefab",       "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000017", "Cube Wall",               "MacroBuilder/Articles/GreenLineWall.prefab",        "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000018", "Giant Wall",              "MacroBuilder/Articles/LargeUndulatingWall.prefab",  "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c0000000000000000000019", "Flying Particles",        "MacroBuilder/Articles/FlyingParticles.prefab",      "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c000000000000000000001a", "Gnarbula Spray",          "MacroBuilder/Articles/GnarbulaSpray.prefab",        "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c000000000000000000001b", "Emoji Monster",           "MacroBuilder/Articles/EmojiMonster.prefab",         "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),
        new("5c000000000000000000001c", "Tentacle Monster",        "MacroBuilder/Articles/TentacleMonster.prefab",      "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "ParticlesAndTrails" }),

        // Venue Visuals (1)
        new("5c0000000000000000000020", "Laser",                   "MacroBuilder/Articles/LaserTek.prefab",             "ArticleRuleSet/ObjectRuleSet.asset", "Labeled", new[] { "VenueDecor" }),

        // Skyboxes (8)
        new("5c0000000000000000000030", "Gradient Skybox",         "MacroBuilder/Articles/GradientSkybox.prefab",                     "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" }),
        new("5c0000000000000000000031", "Cubes",                   "MacroBuilder/Articles/RaymarchedSkyboxes/CubesRaymarch.prefab",   "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" }),
        new("5c0000000000000000000032", "Fractal",                 "MacroBuilder/Articles/RaymarchedSkyboxes/FractalRaymarch.prefab", "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" }),
        new("5c0000000000000000000033", "Grid",                    "MacroBuilder/Articles/RaymarchedSkyboxes/GridRaymarch.prefab",    "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" }),
        new("5c0000000000000000000034", "Hex",                     "MacroBuilder/Articles/RaymarchedSkyboxes/HexRaymarch.prefab",     "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" }),
        new("5c0000000000000000000035", "Rainbow",                 "MacroBuilder/Articles/RaymarchedSkyboxes/RainbowRaymarch.prefab", "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" }),
        new("5c0000000000000000000036", "Grey",                    "MacroBuilder/Articles/RaymarchedSkyboxes/Grey.prefab",            "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" }),
        new("5c0000000000000000000037", "Empty",                   "MacroBuilder/Articles/RaymarchedSkyboxes/Empty.prefab",           "ArticleRuleSet/SkyboxRuleSet.asset", "None", new[] { "Skies" })
    };

    private static Dictionary<string, object?> ToArticleDescriptorJson(BuiltInArticle a) => new()
    {
        ["_id"] = a.Id,
        ["createdAt"] = "2018-01-01T00:00:00.000Z",
        ["updatedAt"] = "2018-01-01T00:00:00.000Z",
        ["name"] = a.Name,
        ["author"] = "Wave",
        ["description"] = a.Name,
        ["service"] = "TheWaveVR",
        ["serviceIdentifier"] = a.ResourcePath,
        ["ruleSetPath"] = a.RuleSetPath,
        ["gizmoType"] = a.GizmoType,
        ["categories"] = a.Categories
    };

    private static readonly string[] BuiltInWaveTemplateResourceUris =
    {
        "resource://wavemaker/textures/thumbnails/waves/thumb_classic",
        "resource://wavemaker/textures/thumbnails/waves/thumb_andromedadome",
        "resource://wavemaker/textures/thumbnails/waves/thumb_grid",
        "resource://wavemaker/textures/thumbnails/waves/thumb_novalounge",
        "resource://wavemaker/textures/thumbnails/waves/thumb_ursaalphastage",
        "resource://wavemaker/textures/thumbnails/waves/thumb_wwkizuna"
    };

    private List<Dictionary<string, object?>> BuildBrowserTemplates()
    {
        var templates = new List<Dictionary<string, object?>>();
        var tutorials = _store.GetTutorialProjects();
        string baseUrl = $"http://{_config.AdvertisedAddress}:{_config.BlockbusterPort}/v1/template-images";

        // 2019Dec13 and 2020CWave ship built-in Sprite thumbnails under Resources/wavemaker/textures/thumbnails/waves/
        bool hasBuiltInTemplateSprites =
            string.Equals(_config.VersionProfile, "2019Dec13", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_config.VersionProfile, "2020CWave", StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < tutorials.Count; i++)
        {
            var proj = tutorials[i];
            string imageUri = hasBuiltInTemplateSprites
                ? BuiltInWaveTemplateResourceUris[i % BuiltInWaveTemplateResourceUris.Length]
                : $"{baseUrl}/{Uri.EscapeDataString(proj.Id)}.png";

            templates.Add(new Dictionary<string, object?>
            {
                ["_id"] = $"5e000000000000000000{i + 1:x4}",
                ["projectID"] = proj.Id,
                ["priority"] = 100f - (i * 10f),
                ["imageURI"] = imageUri,
                ["startDate"] = "2018-01-01T00:00:00.000Z",
                ["endDate"] = "2099-01-01T00:00:00.000Z"
            });
        }
        return templates;
    }

    private List<Dictionary<string, object?>> BuildDefaultBrowserSections()
    {
        var sections = new List<Dictionary<string, object?>>();

        // Google Poly (Local 3D Models) section: unlocks both Explore Poly and Search Poly buttons in WaveMaker!
        // Keep previewArticles empty here so LoadBrowserData never blocks the Home Cave WaveMaker portal
        // waiting on Poly API requests (even if an unpatched client hasn't redirected PolyClient.BASE_URL yet).
        // Clicking Explore or Search opens the local Poly catalog immediately via http://127.0.0.1:4547.
        sections.Add(new Dictionary<string, object?>
        {
            ["id"] = "5d0000000000000000000000",
            ["header"] = "Google Poly 3D Models",
            ["priority"] = 110f,
            ["queryID"] = "Poly",
            ["startDate"] = "2018-01-01T00:00:00.000Z",
            ["endDate"] = "2099-01-01T00:00:00.000Z",
            ["navigationType"] = "BrowseExplore",
            ["navigationInfo"] = new Dictionary<string, object?>
            {
                ["service"] = "Poly",
                ["category"] = "UNSPECIFIED"
            },
            ["previewArticles"] = Array.Empty<object>()
        });

        var specs = new (string Id, string Header, float Priority, string Category)[]
        {
            ("5d0000000000000000000001", "Tunnels & Rings",    100f, "TunnelsAndRings"),
            ("5d0000000000000000000002", "Particles & Trails",  90f, "ParticlesAndTrails"),
            ("5d0000000000000000000003", "Venue Visuals",       80f, "VenueDecor"),
            ("5d0000000000000000000004", "Skyboxes",            70f, "Skies")
        };

        foreach (var (id, header, priority, cat) in specs)
        {
            var previews = BuiltInWaveArticles
                .Where(a => a.Categories.Contains(cat, StringComparer.OrdinalIgnoreCase))
                .Take(5)
                .Select(ToArticleDescriptorJson)
                .ToList();

            sections.Add(new Dictionary<string, object?>
            {
                ["id"] = id,
                ["header"] = header,
                ["priority"] = priority,
                ["queryID"] = cat,
                ["startDate"] = "2018-01-01T00:00:00.000Z",
                ["endDate"] = "2099-01-01T00:00:00.000Z",
                ["navigationType"] = "BrowseExplore",
                ["navigationInfo"] = new Dictionary<string, object?>
                {
                    ["service"] = "TheWaveVR",
                    ["category"] = cat
                },
                ["previewArticles"] = previews
            });
        }
        return sections;
    }

    private static List<Dictionary<string, object?>> QueryBuiltInArticles(string search, string catsParam, string ruleSet, string service)
    {
        if (!string.IsNullOrWhiteSpace(service) && !string.Equals(service, "TheWaveVR", StringComparison.OrdinalIgnoreCase))
            return new();

        var requestedCats = catsParam
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return BuiltInWaveArticles
            .Where(a =>
                (string.IsNullOrWhiteSpace(search) || search == "*" ||
                 a.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                 a.ResourcePath.Contains(search, StringComparison.OrdinalIgnoreCase)) &&
                (requestedCats.Length == 0 ||
                 a.Categories.Any(c => requestedCats.Contains(c, StringComparer.OrdinalIgnoreCase))) &&
                (string.IsNullOrWhiteSpace(ruleSet) ||
                 string.Equals(a.RuleSetPath, ruleSet, StringComparison.OrdinalIgnoreCase)))
            .Select(ToArticleDescriptorJson)
            .ToList();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _loopTask?.Wait(500); } catch { }
        try { _cts?.Dispose(); } catch { }
    }

    private sealed class RawHttpRequest
    {
        public string Method { get; init; } = "GET";
        public string RawUrl { get; init; } = "/";
        public string Path { get; init; } = "/";
        public NameValueCollection Query { get; init; } = new();
        public string BodyText { get; init; } = string.Empty;
    }
}
