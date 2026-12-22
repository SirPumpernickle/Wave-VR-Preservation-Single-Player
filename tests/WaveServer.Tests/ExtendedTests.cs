using System.Buffers.Binary;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ExitGames.Client.Photon;
using Lidgren.Network;
using WaveServer;
using WaveServer.Config;
using WaveServer.Poly;
using WaveServer.Schwifty;
using WaveServer.TonTon;

namespace WaveServer.Tests;

internal static class ExtendedTests
{
    public static async Task TestSchwifty2018OpsAndPolyKeyAsync(ServerConfig config)
    {
        var listener = new TestPeerListener();
        var peer = new PhotonPeer(listener, ConnectionProtocol.Udp);
        Assert(peer.Connect($"{config.AdvertisedAddress}:{config.MasterPort}", "Master"), "Connect failed");

        await WaitUntilAsync(peer, () => listener.HasStatus(StatusCode.Connect), 3000, "Connect");
        peer.EstablishEncryption();
        await WaitUntilAsync(peer, () => listener.HasStatus(StatusCode.EncryptionEstablished), 3000, "Encryption");

        // Authenticate first
        var authResp = await SendSchwiftyAsync(peer, listener, 2001, (byte)SchwiftyOpCode.Authenticate,
            new { username = "Tester", password = "pw", platformId = "STEAM", platformUserId = "76561198000000001", build = "0.13.0.344steam" });
        string userId = authResp.GetProperty("response").GetProperty("content").GetProperty("userID").GetString()!;
        Assert(!string.IsNullOrEmpty(userId), "Expected userID");

        // 1. GetUserRegion (OpCode 44)
        var regionResp = await SendSchwiftyAsync(peer, listener, 2002, (byte)SchwiftyOpCode.GetUserRegion, new { userId });
        string cc = regionResp.GetProperty("response").GetProperty("content").GetProperty("countryCode").GetString()!;
        Assert(cc == "US", $"Expected US countryCode, got '{cc}'");

        // 2. GetBlocks (OpCode 45)
        var blocksResp = await SendSchwiftyAsync(peer, listener, 2003, (byte)SchwiftyOpCode.GetBlocks, new { requestingId = userId });
        Assert(blocksResp.GetProperty("isBatched").GetBoolean(), "Expected GetBlocks to be batched");
        Assert(blocksResp.GetProperty("response").GetProperty("content").GetArrayLength() == 0, "Expected empty blocks array");

        // 3. ChangeBlockStatusOfUser (OpCode 46)
        var blkResp = await SendSchwiftyAsync(peer, listener, 2004, (byte)SchwiftyOpCode.ChangeBlockStatusOfUser,
            new { requestingId = userId, blockeeId = "other-user", isBlocking = true });
        Assert(blkResp.GetProperty("resultCode").GetInt32() == 200, "Expected 200 from ChangeBlockStatusOfUser");

        // 4. GetCryptKeys returns GooglePolyAPIKey (raw), cache.3, and cache.4
        var keysResp = await SendSchwiftyAsync(peer, listener, 2005, (byte)SchwiftyOpCode.GetCryptKeys,
            new { nicknames = new[] { "GooglePolyAPIKey", "cache.3", "cache.4" } });
        var keyArr = keysResp.GetProperty("response").GetProperty("content");
        bool hasPoly = false, hasCache3 = false, hasCache4 = false;
        foreach (var k in keyArr.EnumerateArray())
        {
            string nick = k.GetProperty("nickname").GetString()!;
            if (nick == "GooglePolyAPIKey" && k.GetProperty("isRaw").GetBoolean()) hasPoly = true;
            if (nick == "cache.3" && !k.GetProperty("isRaw").GetBoolean()) hasCache3 = true;
            if (nick == "cache.4" && !k.GetProperty("isRaw").GetBoolean()) hasCache4 = true;
        }
        Assert(hasPoly, "Expected GooglePolyAPIKey (isRaw=true) in GetCryptKeys");
        Assert(hasCache3, "Expected cache.3 key in GetCryptKeys");
        Assert(hasCache4, "Expected cache.4 key in GetCryptKeys");

        // 5. GetUserTags reflects SoloTrips config toggle (ON -> includes "SoloTrips", OFF -> omits it)
        bool origSoloTrips = config.SoloTrips;
        try
        {
            config.SoloTrips = true;
            var tagsOnResp = await SendSchwiftyAsync(peer, listener, 2006, (byte)SchwiftyOpCode.GetUserTags, new { userId });
            var tagsOn = tagsOnResp.GetProperty("response").GetProperty("content").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert(tagsOn.Contains("SoloTrips"), "Expected SoloTrips tag when config.SoloTrips=true");

            config.SoloTrips = false;
            var tagsOffResp = await SendSchwiftyAsync(peer, listener, 2007, (byte)SchwiftyOpCode.GetUserTags, new { userId });
            var tagsOff = tagsOffResp.GetProperty("response").GetProperty("content").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert(!tagsOff.Contains("SoloTrips"), "Expected SoloTrips tag omitted when config.SoloTrips=false");
        }
        finally
        {
            config.SoloTrips = origSoloTrips;
        }

        peer.Disconnect();
    }

    public static async Task TestBlockbusterWaveMakerAsync(ServerConfig config)
    {
        // Regression test: Unity/Mono HttpWebRequest sends POST /v1//users/authenticate with NO Content-Length header
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(config.AdvertisedAddress, config.BlockbusterPort);
            using var ns = tcp.GetStream();
            byte[] rawReq = Encoding.ASCII.GetBytes(
                "POST /v1//users/authenticate?platform=STEAM&platformUserId=123&password=123 HTTP/1.1\r\n" +
                $"Host: {config.AdvertisedAddress}:{config.BlockbusterPort}\r\n" +
                "Connection: close\r\n\r\n");
            await ns.WriteAsync(rawReq);
            using var sr = new StreamReader(ns, Encoding.UTF8);
            string rawResp = await sr.ReadToEndAsync();
            Assert(rawResp.StartsWith("HTTP/1.1 200 OK"), $"Expected 200 OK for bodyless POST without Content-Length, got: {rawResp}");
            Assert(rawResp.Contains("local-blockbuster-token"), "Expected auth token in bodyless POST response");
        }

        using var http = new HttpClient { BaseAddress = new Uri($"http://{config.AdvertisedAddress}:{config.BlockbusterPort}") };

        // Create project
        var createResp = await http.PostAsync("/v1/projects?name=MyStage&creatorUserID=u1", null);
        createResp.EnsureSuccessStatusCode();
        string projId = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        Assert(!string.IsNullOrEmpty(projId), "Expected project id");

        // Create scene
        var sceneBody = new StringContent(JsonSerializer.Serialize(new { contents = "scene-payload-1" }), Encoding.UTF8, "application/json");
        var sceneResp = await http.PutAsync($"/v1/scenes?name=MainScene&creatorUserID=u1&projectID={projId}&isPersistent=true&contentsHash=h1", sceneBody);
        sceneResp.EnsureSuccessStatusCode();
        string sceneId = JsonDocument.Parse(await sceneResp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        // Load project with metadata
        var loadProj = JsonDocument.Parse(await http.GetStringAsync($"/v1/projects/{projId}?metadata=include")).RootElement;
        Assert(loadProj.GetProperty("project").GetProperty("name").GetString() == "MyStage", "Project name mismatch");
        Assert(loadProj.GetProperty("scenes").TryGetProperty(sceneId, out _), "Expected scene in metadata");

        // Load scenes by id
        var loadScenes = JsonDocument.Parse(await http.GetStringAsync($"/v1/scenes?ids={sceneId}")).RootElement;
        Assert(loadScenes.GetProperty(sceneId).GetProperty("contents").GetString() == "scene-payload-1", "Scene contents mismatch");

        // Duplicate project
        var dupResp = await http.PostAsync($"/v1/projects/duplicate?id={projId}&creatorUserID=u1", null);
        dupResp.EnsureSuccessStatusCode();
        string dupId = JsonDocument.Parse(await dupResp.Content.ReadAsStringAsync()).RootElement.GetProperty("newProjectID").GetString()!;
        Assert(!string.IsNullOrEmpty(dupId) && dupId != projId, "Expected distinct duplicated project ID");

        // Tutorial projects must all exist with non-empty scenes (no colliding scene IDs!)
        var tutResp = JsonDocument.Parse(await http.GetStringAsync("/v1/projects?tutorial=true")).RootElement;
        var tutProjects = tutResp.GetProperty("projects");
        Assert(tutProjects.GetArrayLength() == 3, $"Expected 3 tutorial projects, got {tutProjects.GetArrayLength()}");
        for (int i = 0; i < tutProjects.GetArrayLength(); i++)
        {
            string tid = tutProjects[i].GetProperty("_id").GetString()!;
            var tMeta = JsonDocument.Parse(await http.GetStringAsync($"/v1/projects/{tid}?metadata=include")).RootElement;
            int sceneCount = tMeta.GetProperty("scenes").EnumerateObject().Count();
            Assert(sceneCount >= 2, $"Tutorial project {tid} expected >=2 scenes, got {sceneCount}");
        }
        // Duplicating starter template must preserve all 3 scenes with valid MacroModel JSON
        string starterId = tutProjects[0].GetProperty("_id").GetString()!;
        var dupTutResp = await http.PostAsync($"/v1/projects/duplicate?id={starterId}&creatorUserID=u1", null);
        dupTutResp.EnsureSuccessStatusCode();
        string dupTutId = JsonDocument.Parse(await dupTutResp.Content.ReadAsStringAsync()).RootElement.GetProperty("newProjectID").GetString()!;
        var dupTutMeta = JsonDocument.Parse(await http.GetStringAsync($"/v1/projects/{dupTutId}?metadata=include")).RootElement;
        var dupSceneIds = dupTutMeta.GetProperty("scenes").EnumerateObject().Select(p => p.Name).ToList();
        Assert(dupSceneIds.Count == 3, $"Expected 3 scenes in duplicated starter project, got {dupSceneIds.Count}");
        var dupScenes = JsonDocument.Parse(await http.GetStringAsync($"/v1/scenes?ids={string.Join(",", dupSceneIds)}")).RootElement;
        foreach (string sid in dupSceneIds)
        {
            string c = dupScenes.GetProperty(sid).GetProperty("contents").GetString()!;
            string h = dupScenes.GetProperty(sid).GetProperty("contentsHash").GetString()!;
            Assert(c.Contains("MacroContent.MacroModel"), $"Expected valid MacroModel JSON in scene {sid}");
            Assert(c.Contains("MacroContent.PrefabArticleModel"), $"Expected starter template scene {sid} to contain real visual prefabs");
            Assert(Convert.FromHexString(h).Length == 32, $"Expected 32-byte hex SHA256 contentsHash, got '{h}'");
        }

        // BrowserData & ArticleDescriptors
        var browser = JsonDocument.Parse(await http.GetStringAsync("/v1/browserdata?date=2020-01-01T00:00:00Z")).RootElement;
        var bTemplates = browser.GetProperty("browserTemplates");
        Assert(bTemplates.GetArrayLength() == 3, $"Expected 3 browserTemplates, got {bTemplates.GetArrayLength()}");
        string tmplImgUrl = bTemplates[0].GetProperty("imageURI").GetString()!;
        Assert(!string.IsNullOrEmpty(tmplImgUrl), "Expected template imageURI");
        byte[] tmplPng = await http.GetByteArrayAsync(tmplImgUrl);
        Assert(tmplPng.Length > 32 && tmplPng[0] == 137 && tmplPng[1] == 80 && tmplPng[2] == 78 && tmplPng[3] == 71,
            "Expected valid PNG bytes for template thumbnail");

        var bSections = browser.GetProperty("browserSections");
        Assert(bSections.GetArrayLength() >= 5, $"Expected >=5 browserSections (Poly + 4 Wave), got {bSections.GetArrayLength()}");
        bool hasPolySection = false;
        foreach (var sec in bSections.EnumerateArray())
        {
            if (sec.GetProperty("navigationInfo").GetProperty("service").GetString() == "Poly")
                hasPolySection = true;
        }
        Assert(hasPolySection, "Expected a Google Poly BrowserSection in /v1/browserdata");

        var articles = JsonDocument.Parse(await http.GetStringAsync("/v1/articledescriptors?searchText=")).RootElement;
        Assert(articles.GetProperty("articleDescriptors").GetArrayLength() == 29,
            $"Expected 29 visible articleDescriptors, got {articles.GetProperty("articleDescriptors").GetArrayLength()}");

        // Delete duplicated project
        var delResp = await http.DeleteAsync($"/v1/projects/{dupId}");
        delResp.EnsureSuccessStatusCode();
    }

    public static async Task TestLocalPolyHttpGlbAndHttpsAsync(string tempDataDir)
    {
        string certPath = Path.Combine(tempDataDir, "poly-cert.pfx");
        CreateTestSelfSignedPfx(certPath, "test-pw");

        var polyCfg = new ServerConfig
        {
            BindAddress = "127.0.0.1",
            AdvertisedAddress = "127.0.0.1",
            DataDirectory = tempDataDir,
            EnablePolyServer = true,
            PolyHttpPort = 14547,
            EnablePolyHttps = true,
            PolyHttpsPort = 14443,
            PolyHttpsCertPath = certPath,
            PolyHttpsCertPassword = "test-pw"
        };

        var catalog = new PolyCatalog(polyCfg);
        using var polyServer = new PolyHttpServer(polyCfg, catalog);
        polyServer.Start();
        Assert(polyServer.IsHttpsActive, "Expected Poly HTTPS listener to be active");

        using var http = new HttpClient();

        // 1. Starter Wave Crystal sample should exist automatically (and keywords=* Explore wildcard must return it!)
        var listJson = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{polyCfg.PolyHttpPort}/v1/assets?key=test&keywords=*&curated=true&page_size=20")).RootElement;
        var assets = listJson.GetProperty("assets");
        Assert(assets.GetArrayLength() >= 1, "Expected at least starter sample model");
        var crystal = assets[0];
        Assert(crystal.GetProperty("visibility").GetString() == "PUBLIC", "Expected PUBLIC visibility");
        string rootUrl = crystal.GetProperty("formats")[0].GetProperty("root").GetProperty("url").GetString()!;
        string thumbUrl = crystal.GetProperty("thumbnail").GetProperty("url").GetString()!;

        byte[] thumbBytes = await http.GetByteArrayAsync(thumbUrl);
        Assert(thumbBytes.Length > 32 && thumbBytes[0] == 137 && thumbBytes[1] == 80 && thumbBytes[2] == 78 && thumbBytes[3] == 71,
            "Expected valid PNG magic bytes for thumbnail");
        string gltfText = await http.GetStringAsync(rootUrl);
        Assert(gltfText.Contains("\"version\"") && gltfText.Contains("buffer.bin"), "Expected valid glTF2 JSON");

        // 2. Drop a synthetic .glb containing an embedded BIN buffer + bufferView PNG texture!
        byte[] samplePng = PolyCatalog.GeneratePlaceholderThumbnailPng("glb-tex", 16, 16);
        byte[] glbBytes = BuildTestGlbWithEmbeddedPng(samplePng);
        File.WriteAllBytes(Path.Combine(catalog.ModelsDirectory, "TestNeonCube.glb"), glbBytes);
        catalog.ScanModels();

        var searchJson = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{polyCfg.PolyHttpPort}/v1/assets?key=test&keywords=TestNeonCube")).RootElement;
        var searchAssets = searchJson.GetProperty("assets");
        Assert(searchAssets.GetArrayLength() == 1, $"Expected 1 matching GLB asset, got {searchAssets.GetArrayLength()}");
        var glbAsset = searchAssets[0];
        string assetName = glbAsset.GetProperty("name").GetString()!; // "assets/local_..."

        // Fetch via GET /v1/assets/{id}
        var singleJson = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{polyCfg.PolyHttpPort}/v1/{assetName}?key=test")).RootElement;
        var fmt = singleJson.GetProperty("formats")[0];
        Assert(fmt.GetProperty("formatType").GetString() == "GLTF2", "Expected GLTF2 format");

        string unpackedGltf = await http.GetStringAsync(fmt.GetProperty("root").GetProperty("url").GetString()!);
        Assert(unpackedGltf.Contains("\"buffer.bin\""), "Expected unpacked GLB to reference buffer.bin");
        Assert(unpackedGltf.Contains("\"image_0.png\""), "Expected unpacked GLB to extract bufferView image to image_0.png");
        Assert(!unpackedGltf.Contains("fromFBX"), "Expected nested non-string extras (fromFBX) to be stripped for Poly Toolkit compatibility");
        Assert(unpackedGltf.Contains("\"keepMe\""), "Expected flat string extras to be preserved");

        var resources = fmt.GetProperty("resources");
        string? imgUrl = null;
        foreach (var r in resources.EnumerateArray())
        {
            if (r.GetProperty("relativePath").GetString() == "image_0.png")
                imgUrl = r.GetProperty("url").GetString();
        }
        Assert(imgUrl is not null, "Expected image_0.png resource in unpacked GLB");
        byte[] fetchedPng = await http.GetByteArrayAsync(imgUrl!);
        Assert(fetchedPng.SequenceEqual(samplePng), "Extracted PNG bytes did not match original embedded PNG");

        // 2b. Verify multi-GLB subfolder (like a model pack) loads ALL .glb files inside it
        string packDir = Path.Combine(catalog.ModelsDirectory, "TestPack");
        Directory.CreateDirectory(packDir);
        File.WriteAllBytes(Path.Combine(packDir, "PackOne.glb"), glbBytes);
        File.WriteAllBytes(Path.Combine(packDir, "PackTwo.glb"), glbBytes);
        catalog.ScanModels();
        var packSearch = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{polyCfg.PolyHttpPort}/v1/assets?key=test&keywords=Pack")).RootElement;
        Assert(packSearch.GetProperty("assets").GetArrayLength() == 2,
            $"Expected 2 assets from multi-GLB subfolder, got {packSearch.GetProperty("assets").GetArrayLength()}");

        // 3. Verify HTTPS TLS endpoint works
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var https = new HttpClient(handler);
        var httpsResp = await https.GetStringAsync($"https://127.0.0.1:{polyCfg.PolyHttpsPort}/v1/assets?key=test");
        var httpsDoc = JsonDocument.Parse(httpsResp).RootElement;
        Assert(httpsDoc.GetProperty("totalSize").GetInt32() >= 2, "Expected >= 2 assets over HTTPS");
    }

    public static async Task TestTonTonLidgrenFullLifecycleAsync(string tempDataDir)
    {
        var cfg = new ServerConfig
        {
            VersionProfile = "2020CWave",
            Protocol = "TonTon",
            BindAddress = "127.0.0.1",
            AdvertisedAddress = "127.0.0.1",
            MasterPort = 16001,
            GamePort = 16002,
            BlockbusterPort = 14548,
            EnablePolyServer = false,
            DataDirectory = Path.Combine(tempDataDir, "tonton")
        };

        using var host = new WaveServerHost(cfg);
        host.Start();

        // 1. Connect Lidgren NetClient to TonTon MasterServer
        var masterClient = new NetClient(new NetPeerConfiguration("TheWaveLidgren") { UseMessageRecycling = false });
        masterClient.Start();
        var hail = masterClient.CreateMessage("036a0bb57be62262e259c38993ee9f72");
        masterClient.Connect("127.0.0.1", cfg.MasterPort, hail);

        await WaitLidgrenConnectedAsync(masterClient, 4000, "Master Connect");

        // Send MasterServerFromClient_Authenticate
        SendLidgrenPayload(masterClient, TonTonOpCode.MasterServerFromClient_Authenticate, new MasterAuthRequestMsg());
        var authFrame = await ReadLidgrenFrameAsync(masterClient, TonTonOpCode.ClientFromMasterServer_AuthenticateResponse, 4000);
        var masterAuth = TonTonFraming.Deserialize<MasterAuthResponseMsg>(authFrame.PayloadBody);
        Assert(masterAuth.Response == MasterAuthResult.Ok, $"Master auth failed: {masterAuth.Response}");
        Assert(masterAuth.AuthenticationToken.Length == 16, "Expected 16-byte auth token");
        Assert(masterAuth.ServerTime > 0, "Expected valid server ticks");

        // Send Schwifty Authenticate on MasterServer
        byte[] schwiftyAuthJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            operationID = 1,
            username = "TonTonTester",
            password = "pw",
            platformId = "STEAM",
            platformUserId = "76561198000000099",
            build = "0.25.0.x.46steam"
        }));
        SendLidgrenPayload(masterClient, TonTonOpCode.MasterServerFromClient_SchwiftyOperation, new SchwiftyRequestMsg
        {
            OperationID = 1,
            MessageCount = 1,
            MessageIndex = 0,
            Data = schwiftyAuthJson,
            SchwiftyOperationCode = (byte)SchwiftyOpCode.Authenticate
        });
        var schwiftyFrame = await ReadLidgrenFrameAsync(masterClient, TonTonOpCode.ClientFromMasterServer_SchwiftyOperation, 4000);
        var schwiftyResp = TonTonFraming.Deserialize<SchwiftyResponseMsg>(schwiftyFrame.PayloadBody);
        var schwiftyDoc = JsonDocument.Parse(Encoding.UTF8.GetString(schwiftyResp.Data)).RootElement;
        string userId = schwiftyDoc.GetProperty("response").GetProperty("content").GetProperty("userID").GetString()!;
        Assert(!string.IsNullOrEmpty(userId), "Expected TonTon Schwifty userID");

        // Send FindOrCreateRoom
        SendLidgrenPayload(masterClient, TonTonOpCode.MasterServerFromClient_FindOrCreateRoom, new MasterFindOrCreateRoomRequestMsg
        {
            WaveUserID = userId,
            RoomOptions = new TonTonRoomOptions
            {
                Mode = TonTonRoomMode.FindAndCreateIfNotFound,
                FindRoomID = new TonTonRoomId("HomeCave", "home-1"),
                CreateRoomID = new TonTonRoomId("HomeCave", "home-1"),
                MaxAllowedPlayers = 16
            }
        });
        var roomFrame = await ReadLidgrenFrameAsync(masterClient, TonTonOpCode.ClientFromMasterServer_FindOrCreateRoomResponse, 4000);
        var roomResp = TonTonFraming.Deserialize<MasterFindOrCreateRoomResponseMsg>(roomFrame.PayloadBody);
        Assert(roomResp.Response == MasterRoomResult.Ok, $"FindOrCreateRoom failed: {roomResp.Response}");
        Assert(roomResp.OverrideConnectionString == $"127.0.0.1:{cfg.GamePort}", $"Unexpected game server endpoint: {roomResp.OverrideConnectionString}");
        masterClient.Disconnect("done");
        await Task.Delay(80);
        masterClient.Shutdown("done");

        // 2. Connect Lidgren NetClient to TonTon GameServer
        var gameClient = new NetClient(new NetPeerConfiguration("TheWaveLidgren") { UseMessageRecycling = false });
        gameClient.Start();
        gameClient.Connect("127.0.0.1", cfg.GamePort, gameClient.CreateMessage("036a0bb57be62262e259c38993ee9f72"));
        await WaitLidgrenConnectedAsync(gameClient, 4000, "Game Connect");

        SendLidgrenPayload(gameClient, TonTonOpCode.GameServerFromClient_Authenticate, new GameAuthRequestMsg
        {
            UserID = userId,
            AuthenticationToken = masterAuth.AuthenticationToken,
            RoomOptions = new TonTonRoomOptions
            {
                Mode = TonTonRoomMode.FindAndCreateIfNotFound,
                FindRoomID = roomResp.TargetRoomID,
                CreateRoomID = roomResp.TargetRoomID
            },
            ActorProperties = new Dictionary<object, object> { ["name"] = "TonTonTester" }
        });
        var gameAuthFrame = await ReadLidgrenFrameAsync(gameClient, TonTonOpCode.ClientFromGameServer_AuthenticateResponse, 4000);
        var gameAuth = TonTonFraming.Deserialize<GameAuthResponseMsg>(gameAuthFrame.PayloadBody);
        Assert(gameAuth.Response == GameAuthResult.Ok, $"Game auth failed: {gameAuth.Response}");
        Assert(gameAuth.MasterPeerID == gameAuth.ConnectionID, "Expected first peer to be master");
        Assert(gameAuth.AnchorViewID >= 1000, "Expected anchorViewID >= 1000");

        // Verify SetUserState (OpCode 43) returns boolean true (required by TonTonClientPeerGameServerState!)
        byte[] setStateJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { operationID = 2, userId, userState = "InSocialLobby" }));
        SendLidgrenPayload(gameClient, TonTonOpCode.GameServerFromClient_SchwiftyOperation, new SchwiftyRequestMsg
        {
            OperationID = 2,
            MessageCount = 1,
            MessageIndex = 0,
            Data = setStateJson,
            SchwiftyOperationCode = (byte)SchwiftyOpCode.SetUserState
        });
        var setStateFrame = await ReadLidgrenFrameAsync(gameClient, TonTonOpCode.ClientFromGameServer_SchwiftyOperation, 4000);
        var setStateMsg = TonTonFraming.Deserialize<SchwiftyResponseMsg>(setStateFrame.PayloadBody);
        var setStateDoc = JsonDocument.Parse(Encoding.UTF8.GetString(setStateMsg.Data)).RootElement;
        Assert(setStateDoc.GetProperty("response").GetProperty("content").GetBoolean(), "Expected SetUserState content to be bool true");

        // Regression test: GetRoomState must return "roomId" so RoomStatePartialInfo.RoomID is never null
        // (otherwise WaveMaker SetRoomProject throws NullReferenceException and leaves VR controls locked!)
        byte[] getRoomStateJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { operationID = 3, roomId = userId }));
        SendLidgrenPayload(gameClient, TonTonOpCode.GameServerFromClient_SchwiftyOperation, new SchwiftyRequestMsg
        {
            OperationID = 3,
            MessageCount = 1,
            MessageIndex = 0,
            Data = getRoomStateJson,
            SchwiftyOperationCode = (byte)SchwiftyOpCode.GetRoomState
        });
        var roomStateFrame = await ReadLidgrenFrameAsync(gameClient, TonTonOpCode.ClientFromGameServer_SchwiftyOperation, 4000);
        var roomStateMsg = TonTonFraming.Deserialize<SchwiftyResponseMsg>(roomStateFrame.PayloadBody);
        var roomStateContent = JsonDocument.Parse(Encoding.UTF8.GetString(roomStateMsg.Data)).RootElement
            .GetProperty("response").GetProperty("content");
        Assert(roomStateContent.GetProperty("roomId").GetString() == userId,
            $"Expected GetRoomState roomId='{userId}', got '{roomStateContent.GetProperty("roomId").GetString()}'");
        string initialProjId = roomStateContent.GetProperty("projectID").GetString()!;
        Assert(!string.IsNullOrEmpty(initialProjId), "Expected non-empty initial projectID in GetRoomState");

        // Verify SetRoomProject updates room state and returns 200 Ok
        byte[] setRoomProjJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { operationID = 4, roomID = userId, projectID = initialProjId }));
        SendLidgrenPayload(gameClient, TonTonOpCode.GameServerFromClient_SchwiftyOperation, new SchwiftyRequestMsg
        {
            OperationID = 4,
            MessageCount = 1,
            MessageIndex = 0,
            Data = setRoomProjJson,
            SchwiftyOperationCode = (byte)SchwiftyOpCode.LoadDocumentDataOrSetRoomProject
        });
        var setRoomProjFrame = await ReadLidgrenFrameAsync(gameClient, TonTonOpCode.ClientFromGameServer_SchwiftyOperation, 4000);
        var setRoomProjMsg = TonTonFraming.Deserialize<SchwiftyResponseMsg>(setRoomProjFrame.PayloadBody);
        var setRoomProjDoc = JsonDocument.Parse(Encoding.UTF8.GetString(setRoomProjMsg.Data)).RootElement;
        Assert(setRoomProjDoc.GetProperty("resultCode").GetInt32() == 200, "Expected 200 from SetRoomProject");

        // Verify 2020CWave browserTemplates use built-in resource:// sprites
        using (var bHttp = new HttpClient { BaseAddress = new Uri($"http://{cfg.AdvertisedAddress}:{cfg.BlockbusterPort}") })
        {
            var bData = JsonDocument.Parse(await bHttp.GetStringAsync("/v1/browserdata?date=2020-01-01T00:00:00Z")).RootElement;
            string uri0 = bData.GetProperty("browserTemplates")[0].GetProperty("imageURI").GetString()!;
            Assert(uri0.StartsWith("resource://wavemaker/textures/thumbnails/waves/"), $"Expected built-in resource:// thumbnail for 2020CWave, got '{uri0}'");
        }

        // Verify RaiseEvent echoes raw attachment back when TargetType=All & ExecuteFromServer=true
        byte[] fakeAttachmentBody = new byte[] { 0x92, 0x01, 0x80 }; // valid tiny msgpack array
        byte[] rawAttachment = new byte[5 + fakeAttachmentBody.Length];
        rawAttachment[0] = (byte)TonTonOpCode.ClientFromGameServer_RaiseEventAttachment;
        BinaryPrimitives.WriteUInt32LittleEndian(rawAttachment.AsSpan(1, 4), (uint)fakeAttachmentBody.Length);
        Buffer.BlockCopy(fakeAttachmentBody, 0, rawAttachment, 5, fakeAttachmentBody.Length);

        byte[] raisePayload = TonTonFraming.EncodePart(TonTonOpCode.GameServerFromClient_RaiseEvent, new GameRaiseEventRequestMsg
        {
            TargetType = TonTonEventTarget.All,
            BufferEvent = true,
            ExecuteFromServer = true
        });
        var outMsg = gameClient.CreateMessage();
        outMsg.Write((ushort)1);
        outMsg.Write((uint)(rawAttachment.Length + raisePayload.Length));
        outMsg.Write(rawAttachment);
        outMsg.Write(raisePayload);
        gameClient.SendMessage(outMsg, NetDeliveryMethod.ReliableOrdered, 0);

        var echoed = await ReadLidgrenFrameAsync(gameClient, TonTonOpCode.ClientFromGameServer_RaiseEvent, 4000);
        Assert(echoed.AttachmentOpCode == TonTonOpCode.ClientFromGameServer_RaiseEventAttachment, "Expected attachment opcode 214");
        Assert(echoed.AttachmentBody.ToArray().SequenceEqual(fakeAttachmentBody), "Expected exact raw attachment bytes preserved");

        // Regression test: TWNet encodes string[] ("ust") & enums ("ULDJSL") as MessagePack Typeless ext 100
        // and Unity types as custom extensions. Verify SetProperties + traveling to a 2nd room with those ActorProperties succeeds!
        var typelessStringArrayExt = RawMessagePackValue.FromExtension(100, new byte[] { 0xB8, 0x53, 0x79, 0x73, 0x74, 0x65, 0x6D, 0x2E, 0x53, 0x74, 0x72, 0x69, 0x6E, 0x67, 0x5B, 0x5D, 0x2C, 0x20, 0x6D, 0x73, 0x63, 0x6F, 0x72, 0x6C, 0x69, 0x62, 0x90 });
        var customUnityExt = RawMessagePackValue.FromExtension(42, new byte[] { 0x01, 0x02, 0x03, 0x04 });

        SendLidgrenPayload(gameClient, TonTonOpCode.GameServerFromClient_SetProperties, new GameSetPropertiesRequestMsg
        {
            PropertyType = TonTonPropertyType.Player,
            NewProperties = new Dictionary<object, object>
            {
                ["ust"] = typelessStringArrayExt,
                ["vec"] = customUnityExt
            }
        });
        var setPropsFrame = await ReadLidgrenFrameAsync(gameClient, TonTonOpCode.ClientFromGameServer_SetPropertiesResponse, 4000);
        var setPropsResp = TonTonFraming.Deserialize<GameSetPropertiesResponseMsg>(setPropsFrame.PayloadBody);
        Assert(setPropsResp.Response == GameSetPropsResult.Ok, $"SetProperties with ext 100 failed: {setPropsResp.Response}");

        // Disconnect from HomeCave and travel to SocialLobby (LOBBY) carrying ext 100 in ActorProperties & RoomProperties
        gameClient.Disconnect("travel");
        await Task.Delay(80);
        gameClient.Shutdown("travel");

        var gameClient2 = new NetClient(new NetPeerConfiguration("TheWaveLidgren") { UseMessageRecycling = false });
        gameClient2.Start();
        gameClient2.Connect("127.0.0.1", cfg.GamePort, gameClient2.CreateMessage("036a0bb57be62262e259c38993ee9f72"));
        await WaitLidgrenConnectedAsync(gameClient2, 4000, "Game2 Connect (Travel)");

        SendLidgrenPayload(gameClient2, TonTonOpCode.GameServerFromClient_Authenticate, new GameAuthRequestMsg
        {
            UserID = userId,
            AuthenticationToken = masterAuth.AuthenticationToken,
            RoomOptions = new TonTonRoomOptions
            {
                Mode = TonTonRoomMode.FindAndCreateIfNotFound,
                FindRoomID = new TonTonRoomId("LOBBY", "lobby-1"),
                CreateRoomID = new TonTonRoomId("LOBBY", "lobby-1"),
                RoomProperties = new Dictionary<object, object> { ["ULDJSL"] = typelessStringArrayExt }
            },
            ActorProperties = new Dictionary<object, object>
            {
                ["name"] = "TonTonTester",
                ["ust"] = typelessStringArrayExt,
                ["vec"] = customUnityExt
            }
        });
        var gameAuthFrame2 = await ReadLidgrenFrameAsync(gameClient2, TonTonOpCode.ClientFromGameServer_AuthenticateResponse, 4000);
        var gameAuth2 = TonTonFraming.Deserialize<GameAuthResponseMsg>(gameAuthFrame2.PayloadBody);
        Assert(gameAuth2.Response == GameAuthResult.Ok, $"Travel GameAuth with ext 100 failed: {gameAuth2.Response}");
        Assert(gameAuth2.RoomProperties.TryGetValue("ULDJSL", out var echoedExt) &&
               echoedExt is RawMessagePackValue rmv &&
               rmv.TryGetExtensionTypeCode() == 100 &&
               rmv.Bytes.SequenceEqual(typelessStringArrayExt.Bytes),
            "Expected ext 100 RoomProperty to round-trip verbatim");

        gameClient2.Disconnect("done");
        await Task.Delay(80);
        gameClient2.Shutdown("done");
    }

    public static Task TestAllVersionProfilesAsync()
    {
        Assert(VersionProfile.All.Count == 6, $"Expected 6 profiles, found {VersionProfile.All.Count}");
        foreach (var profile in VersionProfile.All)
        {
            var shows = profile.CreateDefaultShows();
            Assert(shows.Count >= 3, $"Profile {profile.Id} should have >= 3 shows");
            foreach (var s in shows)
            {
                Assert(s.Id.Length >= ShowCatalog.MinimumEventIdLength,
                    $"Profile {profile.Id} show '{s.SceneName}' has short ID '{s.Id}' (<17 chars)");
            }
            Assert(profile.Protocol is "Photon" or "TonTon", $"Invalid protocol in {profile.Id}");
        }
        return Task.CompletedTask;
    }

    private static byte[] BuildTestGlbWithEmbeddedPng(byte[] pngBytes)
    {
        // Pad PNG to 4-byte boundary for BIN chunk
        int pad = (4 - (pngBytes.Length % 4)) % 4;
        byte[] binChunk = new byte[pngBytes.Length + pad];
        Buffer.BlockCopy(pngBytes, 0, binChunk, 0, pngBytes.Length);

        string json = JsonSerializer.Serialize(new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = new[] { new { name = "Cube" } },
            materials = new[] { new { name = "Mat", extras = new { fromFBX = new { shadingModel = "Phong" }, keepMe = "ok" } } },
            buffers = new[] { new { byteLength = binChunk.Length } },
            bufferViews = new[] { new { buffer = 0, byteOffset = 0, byteLength = pngBytes.Length } },
            images = new[] { new { bufferView = 0, mimeType = "image/png" } }
        });
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
        byte[] paddedJson = new byte[jsonBytes.Length + jsonPad];
        Buffer.BlockCopy(jsonBytes, 0, paddedJson, 0, jsonBytes.Length);
        for (int i = jsonBytes.Length; i < paddedJson.Length; i++) paddedJson[i] = 0x20;

        int totalLen = 12 + 8 + paddedJson.Length + 8 + binChunk.Length;
        using var ms = new MemoryStream(totalLen);
        using var bw = new BinaryWriter(ms);
        bw.Write(0x46546C67u); // "glTF"
        bw.Write(2u);          // version 2
        bw.Write((uint)totalLen);
        bw.Write((uint)paddedJson.Length);
        bw.Write(0x4E4F534Au); // "JSON"
        bw.Write(paddedJson);
        bw.Write((uint)binChunk.Length);
        bw.Write(0x004E4942u); // "BIN\0"
        bw.Write(binChunk);
        return ms.ToArray();
    }

    private static void CreateTestSelfSignedPfx(string pfxPath, string password)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=poly.googleapis.com", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("poly.googleapis.com");
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllBytes(pfxPath, cert.Export(X509ContentType.Pfx, password));
    }

    private static void SendLidgrenPayload<T>(NetClient client, TonTonOpCode op, T payload)
    {
        byte[] part = TonTonFraming.EncodePart(op, payload);
        var msg = client.CreateMessage(2 + 4 + 1 + part.Length);
        msg.Write((ushort)1);
        msg.Write((uint)(1 + part.Length));
        msg.Write((byte)0);
        msg.Write(part);
        client.SendMessage(msg, NetDeliveryMethod.ReliableOrdered, 0);
    }

    private static async Task WaitLidgrenConnectedAsync(NetClient client, int timeoutMs, string label)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            while (client.ReadMessage() is { } msg)
            {
                if (msg.MessageType == NetIncomingMessageType.StatusChanged &&
                    (NetConnectionStatus)msg.ReadByte() == NetConnectionStatus.Connected)
                    return;
            }
            await Task.Delay(10);
        }
        throw new TimeoutException($"Lidgren timed out waiting for {label}");
    }

    private static async Task<IncomingTonTonFrame> ReadLidgrenFrameAsync(NetClient client, TonTonOpCode expectedOp, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            while (client.ReadMessage() is { } msg)
            {
                if (msg.MessageType == NetIncomingMessageType.Data)
                {
                    foreach (var f in TonTonFraming.ReadFrames(msg))
                    {
                        if (f.PayloadOpCode == expectedOp)
                            return f;
                    }
                }
            }
            await Task.Delay(10);
        }
        throw new TimeoutException($"Lidgren timed out waiting for {expectedOp}");
    }

    private static async Task<JsonElement> SendSchwiftyAsync(PhotonPeer peer, TestPeerListener listener, int opId, byte schwiftyOpCode, object payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        var prms = new Dictionary<byte, object>
        {
            [190] = opId,
            [194] = schwiftyOpCode,
            [189] = 1,
            [188] = 0,
            [193] = bytes
        };
        peer.OpCustom(240, prms, sendReliable: true, 0, encrypt: true);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000)
        {
            peer.Service();
            var resp = listener.PopResponse(240);
            if (resp is not null)
            {
                byte[] chunk = (byte[])resp.Parameters[3];
                return JsonDocument.Parse(Encoding.UTF8.GetString(chunk)).RootElement.Clone();
            }
            await Task.Delay(10);
        }
        throw new TimeoutException($"Timed out waiting for Schwifty OpCode {schwiftyOpCode}");
    }

    private static async Task WaitUntilAsync(PhotonPeer peer, Func<bool> cond, int timeoutMs, string label)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            peer.Service();
            if (cond()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Timed out waiting for {label}");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception($"Assertion failed: {msg}");
    }
}
