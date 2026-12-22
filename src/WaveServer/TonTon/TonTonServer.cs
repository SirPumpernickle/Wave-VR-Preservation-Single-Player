using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Lidgren.Network;
using WaveServer.Config;
using WaveServer.Schwifty;

namespace WaveServer.TonTon;

/// <summary>
/// Clean-room Lidgren-based TWNet / TonTon server emulator (MasterServer + GameServer)
/// for Wave builds 0.23.x (2019Dec13) and 0.25.x (CWaveBackup).
/// </summary>
public sealed class TonTonServer : IDisposable
{
    private const string LidgrenAppId = "TheWaveLidgren";
    private const int MaxSchwiftyChunkBytes = 15000;

    private readonly ServerConfig _config;
    private readonly SchwiftyService _schwifty;

    private NetServer? _masterServer;
    private NetServer? _gameServer;
    private CancellationTokenSource? _cts;
    private Thread? _masterThread;
    private Thread? _gameThread;
    private Timer? _timeSyncTimer;
    private bool _disposed;

    private long _nextPeerId = 1;

    private readonly ConcurrentDictionary<long, TonTonMasterPeer> _masterPeers = new();
    private readonly ConcurrentDictionary<long, TonTonGamePeer> _gamePeers = new();
    private readonly ConcurrentDictionary<string, TonTonRoomInstance> _rooms = new(StringComparer.OrdinalIgnoreCase);

    public TonTonServer(ServerConfig config, SchwiftyService schwifty)
    {
        _config = config;
        _schwifty = schwifty;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();

        _masterServer = new NetServer(CreatePeerConfig(_config.MasterPort));
        _masterServer.Start();

        _gameServer = new NetServer(CreatePeerConfig(_config.GamePort));
        _gameServer.Start();

        _masterThread = new Thread(() => ReceiveLoop(_masterServer, isMaster: true, _cts.Token))
        {
            IsBackground = true,
            Name = "TonTon-Master"
        };
        _masterThread.Start();

        _gameThread = new Thread(() => ReceiveLoop(_gameServer, isMaster: false, _cts.Token))
        {
            IsBackground = true,
            Name = "TonTon-Game"
        };
        _gameThread.Start();

        _timeSyncTimer = new Timer(_ => BroadcastServerTime(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

        Console.WriteLine($"[TonTon] MasterServer listening on UDP {_config.BindAddress}:{_config.MasterPort}");
        Console.WriteLine($"[TonTon] GameServer   listening on UDP {_config.BindAddress}:{_config.GamePort}");
    }

    private NetPeerConfiguration CreatePeerConfig(int port)
    {
        var cfg = new NetPeerConfiguration(LidgrenAppId)
        {
            Port = port,
            MaximumConnections = 1000,
            ConnectionTimeout = 30f,
            UseMessageRecycling = false
        };
        if (IPAddress.TryParse(_config.BindAddress, out var ip))
            cfg.LocalAddress = ip;
        cfg.EnableMessageType(NetIncomingMessageType.ConnectionApproval);
        return cfg;
    }

    private void ReceiveLoop(NetServer server, bool isMaster, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                server.MessageReceivedEvent.WaitOne(15);
                NetIncomingMessage? msg;
                while ((msg = server.ReadMessage()) is not null)
                {
                    try
                    {
                        ProcessLidgrenMessage(server, msg, isMaster);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[TonTon {(isMaster ? "Master" : "Game")}] Message error: {ex.Message}");
                    }
                    finally
                    {
                        if (server.Configuration.UseMessageRecycling)
                            server.Recycle(msg);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Console.WriteLine($"[TonTon] Loop error: {ex.Message}");
            }
        }
    }

    private void ProcessLidgrenMessage(NetServer server, NetIncomingMessage msg, bool isMaster)
    {
        switch (msg.MessageType)
        {
            case NetIncomingMessageType.ConnectionApproval:
            {
                string hail = string.Empty;
                try { hail = msg.ReadString(); } catch { }

                if (!string.IsNullOrEmpty(_config.TonTonHailMessage) &&
                    !string.Equals(hail, _config.TonTonHailMessage, StringComparison.Ordinal))
                {
                    Console.WriteLine($"[TonTon {(isMaster ? "Master" : "Game")}] Denied connection from {msg.SenderEndPoint} (unexpected hail)");
                    msg.SenderConnection?.Deny("Connection denied");
                }
                else
                {
                    msg.SenderConnection?.Approve();
                    if (_config.VerboseLogging)
                        Console.WriteLine($"[TonTon {(isMaster ? "Master" : "Game")}] Approved {msg.SenderEndPoint}");
                }
                break;
            }

            case NetIncomingMessageType.StatusChanged:
            {
                var status = (NetConnectionStatus)msg.ReadByte();
                string reason = string.Empty;
                try { reason = msg.ReadString(); } catch { }
                var conn = msg.SenderConnection;
                if (conn is null) break;

                if (status == NetConnectionStatus.Connected)
                {
                    if (isMaster)
                    {
                        var peer = new TonTonMasterPeer(server, conn, Interlocked.Increment(ref _nextPeerId));
                        _masterPeers[conn.RemoteUniqueIdentifier] = peer;
                        if (_config.VerboseLogging)
                            Console.WriteLine($"[TonTon Master] Peer {peer.PeerId} connected ({conn.RemoteEndPoint})");
                    }
                    else
                    {
                        var peer = new TonTonGamePeer(server, conn, Interlocked.Increment(ref _nextPeerId));
                        _gamePeers[conn.RemoteUniqueIdentifier] = peer;
                        if (_config.VerboseLogging)
                            Console.WriteLine($"[TonTon Game] Peer {peer.PeerId} connected ({conn.RemoteEndPoint})");
                    }
                }
                else if (status == NetConnectionStatus.Disconnected)
                {
                    if (isMaster)
                    {
                        _masterPeers.TryRemove(conn.RemoteUniqueIdentifier, out _);
                    }
                    else
                    {
                        if (_gamePeers.TryRemove(conn.RemoteUniqueIdentifier, out var peer))
                            HandleGamePeerDisconnected(peer);
                    }
                }
                break;
            }

            case NetIncomingMessageType.Data:
            {
                var conn = msg.SenderConnection;
                if (conn is null) break;
                var frames = TonTonFraming.ReadFrames(msg);
                foreach (var frame in frames)
                {
                    if (isMaster)
                        HandleMasterFrame(server, conn, frame);
                    else
                        HandleGameFrame(server, conn, frame);
                }
                break;
            }
        }
    }

    // ---- MasterServer Handling ----

    private void HandleMasterFrame(NetServer server, NetConnection conn, IncomingTonTonFrame frame)
    {
        if (!_masterPeers.TryGetValue(conn.RemoteUniqueIdentifier, out var peer))
        {
            peer = new TonTonMasterPeer(server, conn, Interlocked.Increment(ref _nextPeerId));
            _masterPeers[conn.RemoteUniqueIdentifier] = peer;
        }

        if (_config.VerboseLogging)
            Console.WriteLine($"[TonTon Master] Peer={peer.PeerId} Op={frame.PayloadOpCode}");

        switch (frame.PayloadOpCode)
        {
            case TonTonOpCode.MasterServerFromClient_Authenticate:
            {
                byte[] token = RandomNumberGenerator.GetBytes(16);
                TonTonFraming.SendPayload(server, conn, TonTonOpCode.ClientFromMasterServer_AuthenticateResponse,
                    new MasterAuthResponseMsg
                    {
                        Response = MasterAuthResult.Ok,
                        AuthenticationToken = token,
                        ServerTime = DateTime.UtcNow.Ticks
                    });
                break;
            }

            case TonTonOpCode.MasterServerFromClient_SchwiftyOperation:
            {
                var req = TonTonFraming.Deserialize<SchwiftyRequestMsg>(frame.PayloadBody);
                _schwifty.HandleChunkedRequest(
                    peer,
                    req.SchwiftyOperationCode,
                    req.OperationID,
                    req.MessageCount,
                    req.MessageIndex,
                    req.Data ?? Array.Empty<byte>());
                break;
            }

            case TonTonOpCode.MasterServerFromClient_FindOrCreateRoom:
            {
                var req = TonTonFraming.Deserialize<MasterFindOrCreateRoomRequestMsg>(frame.PayloadBody);
                var targetRoomId = ResolveTargetRoomId(req.RoomOptions);
                string gameEndpoint = $"{_config.AdvertisedAddress}:{_config.GamePort}";

                Console.WriteLine($"[TonTon Master] FindOrCreateRoom '{targetRoomId}' (user={req.WaveUserID}) -> {gameEndpoint}");

                TonTonFraming.SendPayload(server, conn, TonTonOpCode.ClientFromMasterServer_FindOrCreateRoomResponse,
                    new MasterFindOrCreateRoomResponseMsg
                    {
                        Response = MasterRoomResult.Ok,
                        OverrideConnectionString = gameEndpoint,
                        TargetRoomID = targetRoomId
                    });
                break;
            }

            default:
                Console.WriteLine($"[TonTon Master] Unhandled OpCode: {frame.PayloadOpCode}");
                break;
        }
    }

    private static TonTonRoomId ResolveTargetRoomId(TonTonRoomOptions? options)
    {
        if (options is null)
            return new TonTonRoomId("DefaultRoom", "inst-1");

        string room = !string.IsNullOrEmpty(options.FindRoomID.Room)
            ? options.FindRoomID.Room
            : !string.IsNullOrEmpty(options.CreateRoomID.Room)
                ? options.CreateRoomID.Room
                : "DefaultRoom";

        string instance = !string.IsNullOrEmpty(options.FindRoomID.Instance)
            ? options.FindRoomID.Instance
            : !string.IsNullOrEmpty(options.CreateRoomID.Instance)
                ? options.CreateRoomID.Instance
                : $"inst-{Guid.NewGuid():N}"[..13];

        return new TonTonRoomId(room, instance);
    }

    // ---- GameServer Handling ----

    private void HandleGameFrame(NetServer server, NetConnection conn, IncomingTonTonFrame frame)
    {
        if (!_gamePeers.TryGetValue(conn.RemoteUniqueIdentifier, out var peer))
        {
            peer = new TonTonGamePeer(server, conn, Interlocked.Increment(ref _nextPeerId));
            _gamePeers[conn.RemoteUniqueIdentifier] = peer;
        }

        if (_config.VerboseLogging && frame.PayloadOpCode != TonTonOpCode.GameServerFromClient_RaiseEvent)
            Console.WriteLine($"[TonTon Game] Peer={peer.PeerId} Op={frame.PayloadOpCode}");

        switch (frame.PayloadOpCode)
        {
            case TonTonOpCode.GameServerFromClient_Authenticate:
                HandleGameAuthenticate(server, peer, TonTonFraming.Deserialize<GameAuthRequestMsg>(frame.PayloadBody));
                break;

            case TonTonOpCode.GameServerFromClient_SchwiftyOperation:
            {
                var req = TonTonFraming.Deserialize<SchwiftyRequestMsg>(frame.PayloadBody);
                _schwifty.HandleChunkedRequest(
                    peer,
                    req.SchwiftyOperationCode,
                    req.OperationID,
                    req.MessageCount,
                    req.MessageIndex,
                    req.Data ?? Array.Empty<byte>());
                break;
            }

            case TonTonOpCode.GameServerFromClient_SetProperties:
                HandleGameSetProperties(server, peer, TonTonFraming.Deserialize<GameSetPropertiesRequestMsg>(frame.PayloadBody));
                break;

            case TonTonOpCode.GameServerFromClient_RaiseEvent:
                HandleGameRaiseEvent(server, peer, frame);
                break;

            case TonTonOpCode.GameServerFromClient_SetMasterClient:
                HandleGameSetMasterClient(server, peer, TonTonFraming.Deserialize<GameSetMasterClientRequestMsg>(frame.PayloadBody));
                break;

            case TonTonOpCode.GameServerFromClient_SetAllowNotificationsForUserRequest:
            case TonTonOpCode.GameServerFromClient_RetrievePersistentNotificationsRequest:
            case TonTonOpCode.GameServerFromClient_PersistentNotificationReceived:
                // Acknowledged (no persistent notifications queued offline)
                break;

            default:
                Console.WriteLine($"[TonTon Game] Unhandled OpCode: {frame.PayloadOpCode}");
                break;
        }
    }

    private void HandleGameAuthenticate(NetServer server, TonTonGamePeer peer, GameAuthRequestMsg req)
    {
        peer.UserId = req.UserID;
        peer.Properties.Clear();
        if (req.ActorProperties is not null)
        {
            foreach (var kv in req.ActorProperties)
                peer.Properties[kv.Key] = kv.Value;
        }

        var roomId = ResolveTargetRoomId(req.RoomOptions);
        string roomKey = roomId.ToString();
        var room = _rooms.GetOrAdd(roomKey, _ => new TonTonRoomInstance(roomId));

        List<TonTonGamePeer> existingPeers;
        List<(byte[] Attachment, GameRaiseEventRelayMsg Relay)> bufferedEvents;
        Dictionary<object, object> roomPropsSnapshot;
        Dictionary<object, object> instPropsSnapshot;
        long masterId;

        lock (room.SyncRoot)
        {
            if (req.RoomOptions?.RoomProperties is not null)
            {
                foreach (var kv in req.RoomOptions.RoomProperties)
                    room.RoomProperties[kv.Key] = kv.Value;
            }

            existingPeers = room.Peers.Values.Where(p => p.PeerId != peer.PeerId).ToList();
            room.Peers[peer.PeerId] = peer;
            if (room.MasterPeerId == 0)
                room.MasterPeerId = peer.PeerId;
            masterId = room.MasterPeerId;

            peer.Room = room;
            roomPropsSnapshot = new Dictionary<object, object>(room.RoomProperties);
            instPropsSnapshot = new Dictionary<object, object>(room.InstanceProperties);
            bufferedEvents = room.BufferedEvents.ToList();
        }

        uint anchorViewId = (uint)(peer.PeerId * 1000);
        Console.WriteLine($"[TonTon Game] Peer {peer.PeerId} (user={peer.UserId}) joined room '{roomId}' (master={masterId})");

        TonTonFraming.SendPayload(server, peer.Connection, TonTonOpCode.ClientFromGameServer_AuthenticateResponse,
            new GameAuthResponseMsg
            {
                Response = GameAuthResult.Ok,
                RoomID = roomId,
                RoomProperties = roomPropsSnapshot,
                InstanceProperties = instPropsSnapshot,
                MasterPeerID = masterId,
                ConnectionID = peer.PeerId,
                AnchorViewID = anchorViewId,
                ServerTime = DateTime.UtcNow.Ticks
            });

        // Send an immediate TimeUpdate so the client clock initializes immediately
        TonTonFraming.SendPayload(server, peer.Connection, TonTonOpCode.ClientFromGameServer_TimeUpdate,
            new GameTimeUpdateMsg { UTCTicks = DateTime.UtcNow.Ticks });

        // Inform joining peer of existing peers, and existing peers of joining peer
        foreach (var other in existingPeers)
        {
            TonTonFraming.SendPayload(server, peer.Connection, TonTonOpCode.ClientFromGameServer_PeerJoined,
                new GamePeerJoinedMsg
                {
                    PeerID = other.PeerId,
                    Properties = new Dictionary<object, object>(other.Properties)
                });

            TonTonFraming.SendPayload(server, other.Connection, TonTonOpCode.ClientFromGameServer_PeerJoined,
                new GamePeerJoinedMsg
                {
                    PeerID = peer.PeerId,
                    Properties = new Dictionary<object, object>(peer.Properties)
                });
        }

        // Replay buffered room events to the joining peer
        foreach (var (att, relay) in bufferedEvents)
        {
            TonTonFraming.SendWithRawAttachment(server, peer.Connection, att, TonTonOpCode.ClientFromGameServer_RaiseEvent, relay);
        }
    }

    private void HandleGameSetProperties(NetServer server, TonTonGamePeer peer, GameSetPropertiesRequestMsg req)
    {
        var room = peer.Room;
        var changed = req.NewProperties ?? new Dictionary<object, object>();

        if (room is not null)
        {
            List<TonTonGamePeer> targets;
            lock (room.SyncRoot)
            {
                switch (req.PropertyType)
                {
                    case TonTonPropertyType.Player:
                        MergeDict(peer.Properties, changed);
                        break;
                    case TonTonPropertyType.Instance:
                        MergeDict(room.InstanceProperties, changed);
                        break;
                    case TonTonPropertyType.Room:
                        MergeDict(room.RoomProperties, changed);
                        break;
                }
                targets = room.Peers.Values.ToList();
            }

            var changedMsg = new GamePropertiesChangedMsg
            {
                PropertyType = req.PropertyType,
                TargetPeer = req.PropertyType == TonTonPropertyType.Player ? peer.PeerId : -1,
                Properties = changed,
                OriginUserID = peer.UserId ?? string.Empty
            };

            foreach (var p in targets)
            {
                // Notify other peers (the sender already updated its local state in TonTonNetworkBehaviour)
                if (p.PeerId != peer.PeerId)
                {
                    TonTonFraming.SendPayload(server, p.Connection, TonTonOpCode.ClientFromGameServer_PropertiesChanged, changedMsg);
                }
            }
        }

        TonTonFraming.SendPayload(server, peer.Connection, TonTonOpCode.ClientFromGameServer_SetPropertiesResponse,
            new GameSetPropertiesResponseMsg { Response = GameSetPropsResult.Ok });
    }

    private void HandleGameRaiseEvent(NetServer server, TonTonGamePeer peer, IncomingTonTonFrame frame)
    {
        var room = peer.Room;
        if (room is null || frame.AttachmentRawWithHeader is null)
            return;

        var req = TonTonFraming.Deserialize<GameRaiseEventRequestMsg>(frame.PayloadBody);
        var relay = new GameRaiseEventRelayMsg
        {
            TargetType = req.TargetType,
            TargetIDs = req.TargetIDs,
            SenderID = peer.PeerId,
            ExecuteFromServer = req.ExecuteFromServer
        };

        List<TonTonGamePeer> targets;
        lock (room.SyncRoot)
        {
            if (req.BufferEvent)
                room.BufferedEvents.Add((frame.AttachmentRawWithHeader, relay));

            targets = req.TargetType switch
            {
                TonTonEventTarget.All => room.Peers.Values.ToList(),
                TonTonEventTarget.MasterClient => room.Peers.TryGetValue(room.MasterPeerId, out var m)
                    ? new List<TonTonGamePeer> { m }
                    : new List<TonTonGamePeer>(),
                TonTonEventTarget.Others => (req.TargetIDs is { Length: > 0 })
                    ? room.Peers.Values.Where(p => req.TargetIDs.Contains(p.PeerId)).ToList()
                    : room.Peers.Values.Where(p => p.PeerId != peer.PeerId).ToList(),
                _ => new List<TonTonGamePeer>()
            };
        }

        foreach (var target in targets)
        {
            if (target.PeerId == peer.PeerId && !req.ExecuteFromServer)
                continue;
            TonTonFraming.SendWithRawAttachment(server, target.Connection, frame.AttachmentRawWithHeader,
                TonTonOpCode.ClientFromGameServer_RaiseEvent, relay);
        }
    }

    private void HandleGameSetMasterClient(NetServer server, TonTonGamePeer peer, GameSetMasterClientRequestMsg req)
    {
        var room = peer.Room;
        if (room is null) return;

        List<TonTonGamePeer> targets;
        lock (room.SyncRoot)
        {
            room.MasterPeerId = req.NewMasterID;
            targets = room.Peers.Values.ToList();
        }

        var msg = new GameMasterPeerChangedMsg { NewMasterPeerID = req.NewMasterID };
        foreach (var p in targets)
            TonTonFraming.SendPayload(server, p.Connection, TonTonOpCode.ClientFromGameServer_MasterPeerChangedEvent, msg);
    }

    private void HandleGamePeerDisconnected(TonTonGamePeer peer)
    {
        var room = peer.Room;
        if (room is null || _gameServer is null) return;

        List<TonTonGamePeer> remaining;
        long? newMaster = null;
        bool removeRoom = false;

        lock (room.SyncRoot)
        {
            room.Peers.Remove(peer.PeerId);
            if (room.Peers.Count == 0)
            {
                removeRoom = true;
                remaining = new List<TonTonGamePeer>();
            }
            else
            {
                remaining = room.Peers.Values.ToList();
                if (room.MasterPeerId == peer.PeerId)
                {
                    room.MasterPeerId = remaining[0].PeerId;
                    newMaster = room.MasterPeerId;
                }
            }
        }

        if (removeRoom)
        {
            _rooms.TryRemove(room.RoomId.ToString(), out _);
        }
        else
        {
            var leftMsg = new GamePeerLeftMsg { PeerID = peer.PeerId };
            foreach (var p in remaining)
                TonTonFraming.SendPayload(_gameServer, p.Connection, TonTonOpCode.ClientFromGameServer_PeerLeft, leftMsg);

            if (newMaster.HasValue)
            {
                var masterMsg = new GameMasterPeerChangedMsg { NewMasterPeerID = newMaster.Value };
                foreach (var p in remaining)
                    TonTonFraming.SendPayload(_gameServer, p.Connection, TonTonOpCode.ClientFromGameServer_MasterPeerChangedEvent, masterMsg);
            }
        }
    }

    private void BroadcastServerTime()
    {
        if (_gameServer is null || _disposed) return;
        var msg = new GameTimeUpdateMsg { UTCTicks = DateTime.UtcNow.Ticks };
        foreach (var peer in _gamePeers.Values)
        {
            if (peer.Room is not null && peer.Connection.Status == NetConnectionStatus.Connected)
            {
                try
                {
                    TonTonFraming.SendPayload(_gameServer, peer.Connection, TonTonOpCode.ClientFromGameServer_TimeUpdate, msg,
                        NetDeliveryMethod.UnreliableSequenced, 0);
                }
                catch { }
            }
        }
    }

    private static void MergeDict(Dictionary<object, object> dest, Dictionary<object, object> src)
    {
        foreach (var kv in src)
        {
            if (kv.Value is null)
                dest.Remove(kv.Key);
            else
                dest[kv.Key] = kv.Value;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _timeSyncTimer?.Dispose(); } catch { }
        try { _cts?.Cancel(); } catch { }
        try { _masterServer?.Shutdown("Server stopping"); } catch { }
        try { _gameServer?.Shutdown("Server stopping"); } catch { }
        try { _masterThread?.Join(500); } catch { }
        try { _gameThread?.Join(500); } catch { }
        try { _cts?.Dispose(); } catch { }
    }

    private sealed class TonTonRoomInstance
    {
        public object SyncRoot { get; } = new();
        public TonTonRoomId RoomId { get; }
        public long MasterPeerId { get; set; }
        public Dictionary<long, TonTonGamePeer> Peers { get; } = new();
        public Dictionary<object, object> RoomProperties { get; } = new();
        public Dictionary<object, object> InstanceProperties { get; } = new();
        public List<(byte[] Attachment, GameRaiseEventRelayMsg Relay)> BufferedEvents { get; } = new();

        public TonTonRoomInstance(TonTonRoomId roomId) => RoomId = roomId;
    }

    private sealed class TonTonMasterPeer : ISchwiftyTransportSession
    {
        private readonly NetServer _server;
        public NetConnection Connection { get; }
        public long PeerId { get; }
        public string PeerKey => $"tonton-master:{PeerId}";
        public string? UserId { get; set; }
        public string? NickName { get; set; }

        public TonTonMasterPeer(NetServer server, NetConnection conn, long peerId)
        {
            _server = server;
            Connection = conn;
            PeerId = peerId;
        }

        public void SendSchwiftyEnvelope(byte opCode, byte[] jsonBytes)
        {
            SendChunkedSchwifty(_server, Connection, TonTonOpCode.ClientFromMasterServer_SchwiftyOperation, opCode, jsonBytes);
        }
    }

    private sealed class TonTonGamePeer : ISchwiftyTransportSession
    {
        private readonly NetServer _server;
        public NetConnection Connection { get; }
        public long PeerId { get; }
        public TonTonRoomInstance? Room { get; set; }
        public Dictionary<object, object> Properties { get; } = new();
        public string PeerKey => $"tonton-game:{PeerId}";
        public string? UserId { get; set; }
        public string? NickName { get; set; }

        public TonTonGamePeer(NetServer server, NetConnection conn, long peerId)
        {
            _server = server;
            Connection = conn;
            PeerId = peerId;
        }

        public void SendSchwiftyEnvelope(byte opCode, byte[] jsonBytes)
        {
            SendChunkedSchwifty(_server, Connection, TonTonOpCode.ClientFromGameServer_SchwiftyOperation, opCode, jsonBytes);
        }
    }

    private static void SendChunkedSchwifty(NetServer server, NetConnection conn, TonTonOpCode transportOp, byte schwiftyOpCode, byte[] jsonBytes)
    {
        string msgId = Guid.NewGuid().ToString("N");
        int partCount = Math.Max(1, (jsonBytes.Length + MaxSchwiftyChunkBytes - 1) / MaxSchwiftyChunkBytes);
        for (int i = 0; i < partCount; i++)
        {
            int offset = i * MaxSchwiftyChunkBytes;
            int len = Math.Min(MaxSchwiftyChunkBytes, jsonBytes.Length - offset);
            byte[] chunk = new byte[len];
            Buffer.BlockCopy(jsonBytes, offset, chunk, 0, len);

            TonTonFraming.SendPayload(server, conn, transportOp, new SchwiftyResponseMsg
            {
                Data = chunk,
                MessageIndex = i,
                MessageCount = partCount,
                MessageID = msgId,
                SchwiftyOperationCode = schwiftyOpCode
            });
        }
    }
}
