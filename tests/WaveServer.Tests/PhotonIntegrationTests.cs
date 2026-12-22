using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ExitGames.Client.Photon;
using WaveServer;
using WaveServer.Config;
using WaveServer.Photon;
using WaveServer.Schwifty;

namespace WaveServer.Tests;

internal sealed class TestPeerListener : IPhotonPeerListener
{
    public readonly List<StatusCode> StatusEvents = new();
    public readonly List<OperationResponse> Responses = new();
    public readonly List<EventData> Events = new();
    public readonly List<string> Logs = new();

    public void DebugReturn(DebugLevel level, string message)
    {
        Logs.Add($"[{level}] {message}");
    }

    public void OnEvent(EventData eventData)
    {
        lock (Events) Events.Add(eventData);
    }

    public void OnOperationResponse(OperationResponse operationResponse)
    {
        lock (Responses) Responses.Add(operationResponse);
    }

    public void OnStatusChanged(StatusCode statusCode)
    {
        lock (StatusEvents) StatusEvents.Add(statusCode);
    }

    public bool HasStatus(StatusCode code)
    {
        lock (StatusEvents) return StatusEvents.Contains(code);
    }

    public OperationResponse? PopResponse(byte opCode)
    {
        lock (Responses)
        {
            var r = Responses.FirstOrDefault(x => x.OperationCode == opCode);
            if (r is not null) Responses.Remove(r);
            return r;
        }
    }

    public EventData? PopEvent(byte eventCode)
    {
        lock (Events)
        {
            var e = Events.FirstOrDefault(x => x.Code == eventCode);
            if (e is not null) Events.Remove(e);
            return e;
        }
    }
}

public static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        string tempDataDir = Path.Combine(Path.GetTempPath(), $"WaveServerTests_{Guid.NewGuid():N}");
        var config = new ServerConfig
        {
            BindAddress = "127.0.0.1",
            AdvertisedAddress = "127.0.0.1",
            MasterPort = 15055,
            GamePort = 15056,
            BlockbusterPort = 14546,
            EnablePolyServer = false,
            DataDirectory = tempDataDir,
            VerboseLogging = false
        };

        using var host = new WaveServerHost(config);
        host.Start();

        try
        {
            await RunTestAsync("1. Master ENet Connect + DH Encryption + OpAuthenticate", () => TestMasterAuthAsync(config));
            await RunTestAsync("2. Schwifty Full Login & Show Schedule Flow (OpCode 240, Encrypted)", () => TestSchwiftyFlowAsync(config));
            await RunTestAsync("3. Blockbuster HTTP Auth & Document Save/Load", () => TestBlockbusterHttpAsync(config));
            await RunTestAsync("4. Full Master -> GameServer Room Create, ServerTime, Join Event, Buffered RPC & Properties", () => TestRoomLifecycleAsync(config));
            await RunTestAsync("5. Large Payload Fragmentation (>16KB Schwifty Save/Load)", () => TestLargeFragmentedSchwiftyAsync(config));
            await RunTestAsync("6. Schwifty 0.12/0.13 Ops (Region, Blocks, GooglePolyAPIKey)", () => ExtendedTests.TestSchwifty2018OpsAndPolyKeyAsync(config));
            await RunTestAsync("7. Blockbuster WaveMaker Projects, Scenes & Duplicate", () => ExtendedTests.TestBlockbusterWaveMakerAsync(config));
            await RunTestAsync("8. Local Google Poly HTTP + Live .glb Unpacker + HTTPS TLS", () => ExtendedTests.TestLocalPolyHttpGlbAndHttpsAsync(tempDataDir));
            await RunTestAsync("9. TonTon / Lidgren Master -> GameServer + Schwifty + Raw RaiseEvent", () => ExtendedTests.TestTonTonLidgrenFullLifecycleAsync(tempDataDir));
            await RunTestAsync("10. All 6 VersionProfiles Schema & Event ID Validation", () => ExtendedTests.TestAllVersionProfilesAsync());
        }
        finally
        {
            host.Dispose();
            try { Directory.Delete(tempDataDir, recursive: true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine($"========================================");
        Console.WriteLine($"Tests Passed: {_passed}, Failed: {_failed}");
        Console.WriteLine($"========================================");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static async Task<(PhotonPeer Peer, TestPeerListener Listener)> ConnectAndEncryptAsync(string address)
    {
        var listener = new TestPeerListener();
        var peer = new PhotonPeer(listener, ConnectionProtocol.Udp)
        {
            DebugOut = DebugLevel.WARNING
        };
        Assert(peer.Connect(address, "45a5a5f4-01ec-41ac-a3ab-b4c99ebf942d"), "peer.Connect returned false");

        await WaitUntilAsync(peer, () => listener.HasStatus(StatusCode.Connect), 3000, "Connect");
        Assert(peer.EstablishEncryption(), "EstablishEncryption returned false");
        await WaitUntilAsync(peer, () => listener.HasStatus(StatusCode.EncryptionEstablished), 3000, "EncryptionEstablished");
        return (peer, listener);
    }

    private static async Task WaitUntilAsync(PhotonPeer peer, Func<bool> condition, int timeoutMs, string label)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            peer.Service();
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {label}");
            await Task.Delay(5);
        }
    }

    private static async Task<OperationResponse> WaitResponseAsync(PhotonPeer peer, TestPeerListener listener, byte opCode, int timeoutMs = 3000)
    {
        OperationResponse? resp = null;
        await WaitUntilAsync(peer, () => (resp = listener.PopResponse(opCode)) is not null, timeoutMs, $"OpResponse {opCode}");
        return resp!;
    }

    private static async Task<EventData> WaitEventAsync(PhotonPeer peer, TestPeerListener listener, byte eventCode, int timeoutMs = 3000)
    {
        EventData? ev = null;
        await WaitUntilAsync(peer, () => (ev = listener.PopEvent(eventCode)) is not null, timeoutMs, $"Event {eventCode}");
        return ev!;
    }

    private static async Task<JsonElement> SendSchwiftyAsync(PhotonPeer peer, TestPeerListener listener, SchwiftyOpCode opCode, int opId, object payloadObj)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj));
        const int maxChunk = 16384;
        int partCount = Math.Max(1, (bytes.Length + maxChunk - 1) / maxChunk);
        for (int i = 0; i < partCount; i++)
        {
            int offset = i * maxChunk;
            int len = Math.Min(maxChunk, bytes.Length - offset);
            byte[] slice = new byte[len];
            Buffer.BlockCopy(bytes, offset, slice, 0, len);
            var p = new Dictionary<byte, object>
            {
                [190] = opId,
                [194] = (byte)opCode,
                [189] = partCount,
                [188] = i,
                [193] = slice
            };
            Assert(peer.OpCustom(240, p, sendReliable: true, 0, encrypt: true), $"OpCustom 240 failed for {opCode}");
        }

        // Reassemble response chunks
        byte[]?[]? parts = null;
        int received = 0;
        while (true)
        {
            var resp = await WaitResponseAsync(peer, listener, 240);
            Assert(resp.ReturnCode == 0, $"Photon return code != 0 for {opCode}");
            int count = (int)resp.Parameters[1];
            int idx = (int)resp.Parameters[2];
            byte[] buf = (byte[])resp.Parameters[3];
            parts ??= new byte[]?[count];
            if (parts[idx] is null)
            {
                parts[idx] = buf;
                received++;
            }
            if (received == count)
            {
                int total = parts.Sum(x => x!.Length);
                byte[] full = new byte[total];
                int off = 0;
                foreach (var pt in parts)
                {
                    Buffer.BlockCopy(pt!, 0, full, off, pt!.Length);
                    off += pt.Length;
                }
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(full));
                return doc.RootElement.Clone();
            }
        }
    }

    private static async Task TestMasterAuthAsync(ServerConfig cfg)
    {
        var (peer, listener) = await ConnectAndEncryptAsync($"127.0.0.1:{cfg.MasterPort}");
        try
        {
            var authParams = new Dictionary<byte, object>
            {
                [224] = "45a5a5f4-01ec-41ac-a3ab-b4c99ebf942d",
                [220] = "114",
                [225] = "test-user-1"
            };
            Assert(peer.OpCustom(230, authParams, sendReliable: true, 0, encrypt: true), "OpAuthenticate failed");
            var resp = await WaitResponseAsync(peer, listener, 230);
            Assert(resp.ReturnCode == 0, $"Auth return code={resp.ReturnCode}");
            Assert(resp.Parameters.ContainsKey(221), "Missing auth token (221)");
            Assert((string)resp.Parameters[225] == "test-user-1", "UserId mismatch");
        }
        finally
        {
            peer.Disconnect();
        }
    }

    private static async Task TestSchwiftyFlowAsync(ServerConfig cfg)
    {
        var (peer, listener) = await ConnectAndEncryptAsync($"127.0.0.1:{cfg.MasterPort}");
        try
        {
            peer.OpCustom(230, new Dictionary<byte, object> { [224] = "app", [220] = "114" }, true, 0, true);
            await WaitResponseAsync(peer, listener, 230);

            int opId = 1;
            // 1. Authenticate
            var authEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.Authenticate, opId++, new
            {
                username = "TesterVR",
                password = "76561198000000001",
                platformId = "STEAM",
                build = "0.10.0.282beta"
            });
            Assert(authEnv.GetProperty("resultCode").GetInt32() == 200, "Authenticate resultCode != 200");
            var authContent = authEnv.GetProperty("response").GetProperty("content");
            Assert(authContent.GetProperty("status").GetString() == "Ok", "Auth status != Ok");
            string userId = authContent.GetProperty("userID").GetString()!;
            Assert(!string.IsNullOrEmpty(userId), "Empty userID");
            string serverTime = authContent.GetProperty("serverTime").GetString()!;
            DateTime.ParseExact(serverTime, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

            // 2. GetUserData
            var udEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetUserData, opId++, new { userIds = new[] { userId } });
            Assert(udEnv.GetProperty("response").GetProperty("content")[0].GetProperty("userName").GetString() == "TesterVR", "UserName mismatch");

            // 3. GetUserTags + GetCryptKeys
            var tagsEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetUserTags, opId++, new { userId });
            var tagsArr = tagsEnv.GetProperty("response").GetProperty("content");
            Assert(tagsArr.EnumerateArray().Any(t => t.GetString() == "LocalSongLoading"), "Expected LocalSongLoading tag");

            var keysEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetCryptKeys, opId++, new { nicknames = new[] { "cache.3", "GooglePolyAPIKey" } });
            var keysArr = keysEnv.GetProperty("response").GetProperty("content");
            Assert(keysArr.GetArrayLength() == 2 && keysArr[0].GetProperty("nickname").GetString() == "cache.3" && keysArr[1].GetProperty("nickname").GetString() == "GooglePolyAPIKey", "Expected cache.3 and GooglePolyAPIKey keys");

            // 4. LoadProfile + GetOrCreateInventory + GetAddedFriends
            var profEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.LoadProfileForLoggedInPlayer, opId++, new { requestingId = userId });
            Assert(profEnv.GetProperty("response").GetProperty("content").GetProperty("money").GetInt32() == cfg.StartingMoney, "Starting money mismatch");

            var invEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetOrCreateInventory, opId++, new { requestingId = userId });
            Assert(invEnv.GetProperty("isBatched").GetBoolean() && invEnv.GetProperty("isFinalBatch").GetBoolean(), "Inventory must be batched");

            var frEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetAddedFriends, opId++, new { requestingId = userId });
            Assert(frEnv.GetProperty("isBatched").GetBoolean() && frEnv.GetProperty("isFinalBatch").GetBoolean(), "Friends must be batched");

            // 5. GetAvailableEvents + GetEventWithId (verify every event PerformanceID >= 17 chars!)
            var evsEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetAvailableEvents, opId++, new { });
            var evsArr = evsEnv.GetProperty("response").GetProperty("content");
            Assert(evsArr.GetArrayLength() >= 7, $"Expected at least 7 built-in shows, got {evsArr.GetArrayLength()}");
            foreach (var evItem in evsArr.EnumerateArray())
            {
                string id = evItem.GetProperty("id").GetString() ?? "";
                string ov = evItem.GetProperty("overridePerformanceId").GetString() ?? "";
                string perfId = string.IsNullOrEmpty(ov) ? id : ov;
                Assert(perfId.Length >= ShowCatalog.MinimumEventIdLength, $"Event PerformanceID '{perfId}' is shorter than 17 chars (triggers client Substring crash)");
            }

            var gmEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetEventWithId, opId++, new { eventId = "5a0000000000000000000001" });
            var gmContent = gmEnv.GetProperty("response").GetProperty("content");
            Assert(gmContent.GetProperty("sceneName").GetString() == "GlitchMob", "GlitchMob scene mismatch");

            // 6. GetRoomState + MarkObjectiveAsCompleted with SimpleJSON stringified int
            var rsEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.GetRoomState, opId++, new { roomId = userId });
            Assert(rsEnv.GetProperty("response").GetProperty("content").GetProperty("roomAccessType").GetString() == "Public", "RoomAccessType mismatch");

            var objEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.MarkObjectiveAsCompleted, opId++, new
            {
                requestingId = userId,
                profileDeltas = new { objectiveComplete = "42" }
            });
            Assert(objEnv.GetProperty("resultCode").GetInt32() == 200, "MarkObjectiveAsCompleted with stringified int failed");
        }
        finally
        {
            peer.Disconnect();
        }
    }

    private static async Task TestBlockbusterHttpAsync(ServerConfig cfg)
    {
        using var http = new HttpClient();
        string baseUrl = $"http://127.0.0.1:{cfg.BlockbusterPort}/v1";

        var authResp = await http.PostAsync($"{baseUrl}/users/authenticate?platform=STEAM&platformUserId=123&password=123", null);
        Assert(authResp.StatusCode == HttpStatusCode.OK, "Blockbuster auth failed");
        var authJson = JsonDocument.Parse(await authResp.Content.ReadAsStringAsync());
        Assert(!string.IsNullOrEmpty(authJson.RootElement.GetProperty("token").GetString()), "Missing blockbuster token");

        var missingResp = await http.GetAsync($"{baseUrl}/documents?userID=u1&virtualPath=homecave&hashOnly=true");
        Assert(missingResp.StatusCode == HttpStatusCode.NotFound, "Expected 404 for missing doc");

        var putContent = new StringContent(JsonSerializer.Serialize(new { data = "!Cabc123" }), Encoding.UTF8, "application/json");
        var putResp = await http.PutAsync($"{baseUrl}/documents?userID=u1&virtualPath=homecave&hash=DEADBEEF", putContent);
        Assert(putResp.StatusCode == HttpStatusCode.OK, "PUT document failed");

        var hashResp = await http.GetAsync($"{baseUrl}/documents?userID=u1&virtualPath=homecave&hashOnly=true");
        Assert(hashResp.StatusCode == HttpStatusCode.OK, "GET hash failed");
        Assert(JsonDocument.Parse(await hashResp.Content.ReadAsStringAsync()).RootElement.GetProperty("encodedHash").GetString() == "DEADBEEF", "Hash mismatch");

        var dataResp = await http.GetAsync($"{baseUrl}/documents?userID=u1&virtualPath=homecave");
        Assert(dataResp.StatusCode == HttpStatusCode.OK, "GET data failed");
        Assert(JsonDocument.Parse(await dataResp.Content.ReadAsStringAsync()).RootElement.GetProperty("data").GetString() == "!Cabc123", "Data mismatch");
    }

    private static async Task TestRoomLifecycleAsync(ServerConfig cfg)
    {
        string token;
        string gameAddr;
        string roomName = "Release|HomeCave|local-user|room-guid-1";

        // Step A: MasterServer -> JoinLobby -> JoinRandom (32760) -> CreateGame -> redirect
        var (masterPeer, masterListener) = await ConnectAndEncryptAsync($"127.0.0.1:{cfg.MasterPort}");
        try
        {
            masterPeer.OpCustom(230, new Dictionary<byte, object> { [224] = "app", [220] = "114", [225] = "local-user" }, true, 0, true);
            var authResp = await WaitResponseAsync(masterPeer, masterListener, 230);
            token = (string)authResp.Parameters[221];

            masterPeer.OpCustom(229, new Dictionary<byte, object> { [213] = "WaveVRLobby", [212] = (byte)2 }, true, 0, false);
            var lobbyResp = await WaitResponseAsync(masterPeer, masterListener, 229);
            Assert(lobbyResp.ReturnCode == 0, "JoinLobby failed");

            masterPeer.OpCustom(225, new Dictionary<byte, object>
            {
                [213] = "WaveVRLobby",
                [212] = (byte)2,
                [245] = "C0 = \"Release_local-user\" AND C1 = 0"
            }, true, 0, false);
            var randResp = await WaitResponseAsync(masterPeer, masterListener, 225);
            Assert(randResp.ReturnCode == 32760, $"Expected 32760 NoRandomMatchFound, got {randResp.ReturnCode}");

            masterPeer.OpCustom(227, new Dictionary<byte, object>
            {
                [255] = roomName,
                [198] = "local-user",
                [213] = "WaveVRLobby",
                [212] = (byte)2
            }, true, 0, false);
            var createMasterResp = await WaitResponseAsync(masterPeer, masterListener, 227);
            Assert(createMasterResp.ReturnCode == 0, "Master CreateGame failed");
            gameAddr = (string)createMasterResp.Parameters[230];
            Assert(gameAddr == $"127.0.0.1:{cfg.GamePort}", $"Unexpected gameAddr: {gameAddr}");
        }
        finally
        {
            masterPeer.Disconnect();
        }

        // Step B: GameServer -> Auth with token -> ServerTime -> CreateGame -> Join Event -> RaiseEvent(All) -> SetProperties
        var (gamePeer, gameListener) = await ConnectAndEncryptAsync(gameAddr);
        try
        {
            gamePeer.OpCustom(230, new Dictionary<byte, object> { [221] = token }, true, 0, false);
            var gsAuthResp = await WaitResponseAsync(gamePeer, gameListener, 230);
            Assert(gsAuthResp.ReturnCode == 0, "GameServer Auth failed");

            var timeEv = await WaitEventAsync(gamePeer, gameListener, 223);
            long ticks = Convert.ToInt64(timeEv.Parameters[191]);
            Assert(Math.Abs((DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds) < 10, "Invalid ServerTime ticks");

            var roomProps = new Hashtable
            {
                [(byte)253] = true,
                [(byte)254] = true,
                [(byte)255] = (byte)32,
                ["sn"] = "HomeCave",
                ["pid"] = "local-user",
                ["ro"] = "local-user",
                ["C0"] = "Release_local-user",
                ["C1"] = 0
            };
            var playerProps = new Hashtable
            {
                [(byte)255] = "TesterVR",
                ["uid"] = "local-user"
            };
            gamePeer.OpCustom(227, new Dictionary<byte, object>
            {
                [255] = roomName,
                [198] = "local-user",
                [248] = roomProps,
                [249] = playerProps,
                [250] = true,
                [241] = true,
                [239] = true
            }, true, 0, false);

            var gsCreateResp = await WaitResponseAsync(gamePeer, gameListener, 227);
            Assert(gsCreateResp.ReturnCode == 0, "GameServer CreateGame failed");
            Assert((int)gsCreateResp.Parameters[254] == 1, "Expected ActorNr == 1");
            var returnedRoomProps = (Hashtable)gsCreateResp.Parameters[248];
            Assert((string)returnedRoomProps["pid"] == "local-user", "Missing 'pid' in room properties");

            // Must receive EventCode.Join (255) for self!
            var joinEv = await WaitEventAsync(gamePeer, gameListener, 255);
            Assert((int)joinEv.Parameters[254] == 1, "Join event ActorNr != 1");

            // RaiseEvent (simulating RPCReceive_SpawnOnNetwork to ReceiverGroup.All = 1)
            var rpcPayload = new Hashtable
            {
                [(byte)0] = int.MaxValue,
                [(byte)3] = "RPCReceive_SpawnOnNetwork",
                [(byte)4] = new object[] { "SteamVRPlayer", 1001, 1, "TesterVR", "local-user" }
            };
            gamePeer.OpCustom(253, new Dictionary<byte, object>
            {
                [244] = (byte)200,
                [245] = rpcPayload,
                [246] = (byte)1, // ReceiverGroup.All
                [247] = (byte)4  // AddToRoomCache
            }, true, 0, false);

            var rpcEv = await WaitEventAsync(gamePeer, gameListener, 200);
            var recvHt = (Hashtable)rpcEv.Parameters[245];
            Assert((string)recvHt[(byte)3] == "RPCReceive_SpawnOnNetwork", "RPC echo mismatch");

            // SetPerformanceProperties (OpCode 243 -> EventCode 249)
            gamePeer.OpCustom(243, new Dictionary<byte, object>
            {
                [198] = "local-user",
                [250] = true,
                [251] = new Hashtable { ["testKey"] = "testVal" }
            }, true, 0, false);
            var perfResp = await WaitResponseAsync(gamePeer, gameListener, 243);
            Assert(perfResp.ReturnCode == 0, "SetPerformanceProperties failed");
            var perfEv = await WaitEventAsync(gamePeer, gameListener, 249);
            Assert((string)((Hashtable)perfEv.Parameters[251])["testKey"] == "testVal", "Perf prop event mismatch");

            // Regression test: SetProperties (OpCode 252) with Dictionary<int, int> ("vtom" in InteractionMapUtility)
            // must echo back as Dictionary<int, int> (TypeDictionary), NOT Hashtable (which causes InvalidCastException!).
            var vtom = new Dictionary<int, int> { [2000000001] = 1 };
            gamePeer.OpCustom(252, new Dictionary<byte, object>
            {
                [251] = new Hashtable { ["vtom"] = vtom },
                [250] = true
            }, true, 0, false);
            var setPropsResp = await WaitResponseAsync(gamePeer, gameListener, 252);
            Assert(setPropsResp.ReturnCode == 0, "SetProperties(vtom) failed");
            var propsEv = await WaitEventAsync(gamePeer, gameListener, 253);
            var echoedProps = (Hashtable)propsEv.Parameters[251];
            Assert(echoedProps["vtom"] is Dictionary<int, int> echoedVtom && echoedVtom.TryGetValue(2000000001, out int owner) && owner == 1,
                $"Expected 'vtom' to round-trip as Dictionary<int, int>, got {echoedProps["vtom"]?.GetType().FullName ?? "null"}");
        }
        finally
        {
            gamePeer.Disconnect();
        }
    }

    private static async Task TestLargeFragmentedSchwiftyAsync(ServerConfig cfg)
    {
        var (peer, listener) = await ConnectAndEncryptAsync($"127.0.0.1:{cfg.MasterPort}");
        try
        {
            peer.OpCustom(230, new Dictionary<byte, object> { [224] = "app", [220] = "114" }, true, 0, true);
            await WaitResponseAsync(peer, listener, 230);

            string bigData = new string('X', 24000);
            var saveEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.SaveDocumentData, 100, new
            {
                userID = "frag-user",
                encodedHash = "ABCDEF0123456789",
                virtualPath = "bigdoc",
                data = bigData
            });
            Assert(saveEnv.GetProperty("resultCode").GetInt32() == 200, "Large SaveDocumentData failed");

            var hashEnv = await SendSchwiftyAsync(peer, listener, SchwiftyOpCode.QueryDocumentHash, 101, new
            {
                userID = "frag-user",
                virtualPath = "bigdoc"
            });
            Assert(hashEnv.GetProperty("response").GetProperty("content").GetString() == "ABCDEF0123456789", "Large doc hash mismatch");
        }
        finally
        {
            peer.Disconnect();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }
}
