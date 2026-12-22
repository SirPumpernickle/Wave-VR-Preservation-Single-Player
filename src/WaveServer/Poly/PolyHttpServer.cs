using System.Collections.Specialized;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Web;
using WaveServer.Config;

namespace WaveServer.Poly;

/// <summary>
/// Local Google Poly v1 API server (HTTP + optional HTTPS on port 443 via SslStream)
/// so TheWaveVR's built-in Poly Toolkit can browse and import local 3D models (.gltf / .glb)
/// from data/models/.
/// </summary>
public sealed class PolyHttpServer : IDisposable
{
    private readonly ServerConfig _config;
    private readonly PolyCatalog _catalog;
    private readonly HttpListener _httpListener = new();
    private TcpListener? _httpsListener;
    private X509Certificate2? _httpsCert;
    private CancellationTokenSource? _cts;
    private Task? _httpLoopTask;
    private Task? _httpsLoopTask;
    private bool _disposed;

    public PolyCatalog Catalog => _catalog;
    public bool IsHttpsActive => _httpsListener is not null;

    public PolyHttpServer(ServerConfig config, PolyCatalog catalog)
    {
        _config = config;
        _catalog = catalog;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();

        // 1. Always start local HTTP Poly server
        string prefix = $"http://{_config.BindAddress}:{_config.PolyHttpPort}/";
        _httpListener.Prefixes.Add(prefix);
        _httpListener.Start();
        _httpLoopTask = Task.Run(() => HttpAcceptLoopAsync(_cts.Token));
        Console.WriteLine($"[Poly] Local 3D model server listening on {prefix}v1/assets (models dir: {_catalog.ModelsDirectory})");

        // 2. Optionally start local HTTPS listener (default port 443) when poly-cert.pfx is present
        if (_config.EnablePolyHttps && _config.PolyHttpsPort > 0)
        {
            string certPath = ResolveCertPath();
            if (File.Exists(certPath))
            {
                try
                {
                    _httpsCert = X509CertificateLoader.LoadPkcs12FromFile(certPath, _config.PolyHttpsCertPassword);
                    _httpsListener = new TcpListener(IPAddress.Parse(_config.BindAddress), _config.PolyHttpsPort);
                    _httpsListener.Start();
                    _httpsLoopTask = Task.Run(() => HttpsAcceptLoopAsync(_cts.Token));
                    Console.WriteLine($"[Poly] HTTPS enabled on https://{_config.BindAddress}:{_config.PolyHttpsPort} (serving https://poly.googleapis.com)");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Poly] HTTPS port {_config.PolyHttpsPort} could not bind ({ex.Message}). Continuing with HTTP only.");
                    try { _httpsListener?.Stop(); } catch { }
                    _httpsListener = null;
                }
            }
            else
            {
                Console.WriteLine($"[Poly] Tip: Run Setup-LocalPoly.ps1 to enable direct https://poly.googleapis.com -> 127.0.0.1 routing.");
            }
        }
    }

    private string ResolveCertPath()
    {
        if (!string.IsNullOrWhiteSpace(_config.PolyHttpsCertPath))
            return Path.GetFullPath(_config.PolyHttpsCertPath);
        return Path.Combine(Path.GetFullPath(_config.DataDirectory), "poly-cert.pfx");
    }

    private async Task HttpAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var ctx = await _httpListener.GetContextAsync().WaitAsync(ct);
                _ = Task.Run(() => HandleHttpContextAsync(ctx), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Console.WriteLine($"[Poly] HTTP accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleHttpContextAsync(HttpListenerContext ctx)
    {
        try
        {
            string rawUrl = ctx.Request.RawUrl ?? "/";
            string host = ctx.Request.Headers["Host"] ?? $"{_config.AdvertisedAddress}:{_config.PolyHttpPort}";
            string baseUrl = $"http://{host}";

            var (status, contentType, body) = ProcessRequest(ctx.Request.HttpMethod, rawUrl, baseUrl);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        }
        catch (Exception ex)
        {
            if (_config.VerboseLogging)
                Console.WriteLine($"[Poly] HTTP request error: {ex.Message}");
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
        }
    }

    private async Task HttpsAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _httpsListener is not null)
        {
            try
            {
                var client = await _httpsListener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleHttpsClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                if (_config.VerboseLogging)
                    Console.WriteLine($"[Poly] HTTPS accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleHttpsClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 30000;
                client.SendTimeout = 60000;
                await using var ssl = new SslStream(client.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _httpsCert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, ct);

                // Minimal HTTP/1.1 request parser (supports UnityWebRequest / libcurl / HttpClient)
                string? headerBlock = await ReadHttpHeaderBlockAsync(ssl, ct);
                if (string.IsNullOrEmpty(headerBlock)) return;

                string[] lines = headerBlock.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;

                string[] reqLine = lines[0].Split(' ');
                if (reqLine.Length < 2) return;
                string method = reqLine[0];
                string rawUrl = reqLine[1];

                string host = "poly.googleapis.com";
                foreach (var line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0 && line[..colon].Trim().Equals("Host", StringComparison.OrdinalIgnoreCase))
                    {
                        host = line[(colon + 1)..].Trim();
                        break;
                    }
                }

                // Point file URLs at the matching HTTPS host (or local HTTP fallback)
                string baseUrl = $"https://{host}";
                var (status, contentType, body) = ProcessRequest(method, rawUrl, baseUrl);

                string statusText = status switch
                {
                    200 => "OK",
                    404 => "Not Found",
                    405 => "Method Not Allowed",
                    _ => "Error"
                };

                string responseHeader =
                    $"HTTP/1.1 {status} {statusText}\r\n" +
                    $"Content-Type: {contentType}\r\n" +
                    $"Content-Length: {body.Length}\r\n" +
                    $"Connection: close\r\n" +
                    $"\r\n";

                byte[] headerBytes = Encoding.ASCII.GetBytes(responseHeader);
                await ssl.WriteAsync(headerBytes, ct);
                if (body.Length > 0 && !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                    await ssl.WriteAsync(body, ct);
                await ssl.FlushAsync(ct);
            }
            catch (Exception ex)
            {
                if (_config.VerboseLogging)
                    Console.WriteLine($"[Poly] HTTPS client error: {ex.Message}");
            }
        }
    }

    private static async Task<string?> ReadHttpHeaderBlockAsync(Stream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        byte[] buf = new byte[1024];
        while (ms.Length < 65536)
        {
            int n = await stream.ReadAsync(buf, ct);
            if (n <= 0) break;
            ms.Write(buf, 0, n);

            byte[] arr = ms.GetBuffer();
            int len = (int)ms.Length;
            for (int i = Math.Max(0, len - n - 3); i <= len - 4; i++)
            {
                if (arr[i] == '\r' && arr[i + 1] == '\n' && arr[i + 2] == '\r' && arr[i + 3] == '\n')
                    return Encoding.ASCII.GetString(arr, 0, i);
            }
        }
        return ms.Length > 0 ? Encoding.ASCII.GetString(ms.ToArray()) : null;
    }

    private (int StatusCode, string ContentType, byte[] Body) ProcessRequest(string method, string rawUrl, string baseUrl)
    {
        if (_config.VerboseLogging)
            Console.WriteLine($"[Poly] {method} {rawUrl}");

        int qIdx = rawUrl.IndexOf('?');
        string path = (qIdx >= 0 ? rawUrl[..qIdx] : rawUrl).TrimEnd('/');
        string queryStr = qIdx >= 0 ? rawUrl[(qIdx + 1)..] : string.Empty;
        NameValueCollection query = HttpUtility.ParseQueryString(queryStr);

        // Serve model files: /files/{assetId}/{relativePath...}
        if (path.StartsWith("/files/", StringComparison.OrdinalIgnoreCase))
        {
            string rest = path["/files/".Length..];
            int slash = rest.IndexOf('/');
            if (slash > 0)
            {
                string assetId = Uri.UnescapeDataString(rest[..slash]);
                string relPath = Uri.UnescapeDataString(rest[(slash + 1)..]);
                if (_catalog.TryGetFile(assetId, relPath, out byte[] fileBytes, out string ct))
                {
                    return (200, ct, fileBytes);
                }
            }
            return JsonResponse(404, new { error = new { code = 404, message = "File not found" } });
        }

        // List assets: /v1/assets, /v1/users/me/assets, /v1/users/me/likedassets
        if (path.Equals("/v1/assets", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/v1/users/me/assets", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/v1/users/me/likedassets", StringComparison.OrdinalIgnoreCase))
        {
            string? keywords = query["keywords"];
            string? category = query["category"];
            string? orderBy = query["order_by"];
            string? pageToken = query["page_token"];
            int pageSize = int.TryParse(query["page_size"], out int ps) ? ps : 20;

            var page = _catalog.QueryAssets(keywords, category, orderBy, pageSize, pageToken, out int totalSize, out string? nextPageToken);
            var assetObjects = page.Select(a => _catalog.ToPolyAssetJson(a, baseUrl)).ToList();

            var response = new Dictionary<string, object?>
            {
                ["assets"] = assetObjects,
                ["totalSize"] = totalSize
            };
            if (!string.IsNullOrEmpty(nextPageToken))
                response["nextPageToken"] = nextPageToken;

            return JsonResponse(200, response);
        }

        // Get single asset: /v1/assets/{assetId}
        if (path.StartsWith("/v1/assets/", StringComparison.OrdinalIgnoreCase))
        {
            string assetId = Uri.UnescapeDataString(path["/v1/assets/".Length..]);
            var asset = _catalog.FindById(assetId);
            if (asset is null)
                return JsonResponse(404, new { error = new { code = 404, message = $"Asset '{assetId}' not found" } });

            return JsonResponse(200, _catalog.ToPolyAssetJson(asset, baseUrl));
        }

        return JsonResponse(404, new { error = new { code = 404, message = "Unknown Poly endpoint" } });
    }

    private static (int, string, byte[]) JsonResponse(int statusCode, object payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        return (statusCode, "application/json; charset=utf-8", bytes);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _httpListener.Stop(); } catch { }
        try { _httpListener.Close(); } catch { }
        try { _httpsListener?.Stop(); } catch { }
        try { _httpLoopTask?.Wait(500); } catch { }
        try { _httpsLoopTask?.Wait(500); } catch { }
        try { _httpsCert?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}
