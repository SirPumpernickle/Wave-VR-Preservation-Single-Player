using MessagePack;

namespace WaveServer.TonTon;

public enum TonTonOpCode : byte
{
    Invalid = 0,
    MasterServerFromClient_Authenticate = 5,
    MasterServerFromClient_FindOrCreateRoom = 6,
    MasterServerFromClient_SchwiftyOperation = 7,

    GameServerFromClient_Authenticate = 105,
    GameServerFromClient_SetProperties = 106,
    GameServerFromClient_SchwiftyOperation = 107,
    GameServerFromClient_SetMasterClient = 108,
    GameServerFromClient_RaiseEvent = 109,
    GameServerFromClient_SetAllowNotificationsForUserRequest = 110,
    GameServerFromClient_RetrievePersistentNotificationsRequest = 111,
    GameServerFromClient_PersistentNotificationReceived = 112,

    ClientFromMasterServer_AuthenticateResponse = 201,
    ClientFromMasterServer_FindOrCreateRoomResponse = 202,
    ClientFromMasterServer_SchwiftyOperation = 203,

    ClientFromGameServer_AuthenticateResponse = 204,
    ClientFromGameServer_PeerJoined = 205,
    ClientFromGameServer_PeerLeft = 206,
    ClientFromGameServer_PropertiesChanged = 207,
    ClientFromGameServer_SetPropertiesResponse = 208,
    ClientFromGameServer_WaveDisconnect = 209,
    ClientFromGameServer_SchwiftyOperation = 210,
    ClientFromGameServer_MasterPeerChangedEvent = 211,
    ClientFromGameServer_TimeUpdate = 212,
    ClientFromGameServer_RaiseEvent = 213,
    ClientFromGameServer_RaiseEventAttachment = 214,
    ClientFromGameServer_EphemeralNotification = 215,
    ClientFromGameServer_PersistentNotification = 216,
    ClientFromGameServer_ServerShuttingDown = 217
}

public enum MasterAuthResult : byte
{
    Invalid = 0,
    Ok = 1,
    FailedToRegister = 2
}

public enum MasterRoomResult : byte
{
    Invalid = 0,
    Ok = 1,
    FailedToFindGameServer = 2,
    LogicError = 3,
    FailedToFindPrimaryInstance = 4
}

public enum GameAuthResult : byte
{
    Ok = 0,
    FailedAuthentication = 1,
    FailedToFindRoom = 2,
    FailedToJoinRoom = 3,
    LogicError = 4,
    AuthTokenExpired = 5,
    InvalidUserID = 6,
    FailedToCreateRoom = 7
}

public enum GameSetPropsResult : byte
{
    Ok = 0,
    FailedToSetProperties = 1,
    InvalidUserID = 2
}

public enum TonTonPropertyType : byte
{
    Player = 0,
    Instance = 1,
    Room = 2
}

public enum TonTonEventTarget : byte
{
    All = 0,
    Others = 1,
    MasterClient = 2
}

public enum TonTonRoomMode : byte
{
    Unknown = 0,
    CreateOnly = 1,
    FindAndCreateIfNotFound = 2,
    FindOnly = 3
}

public enum TonTonLoadBalanceStrategy
{
    Invalid = 0,
    Random = 1,
    RoundRobin = 2
}

[MessagePackObject]
public struct TonTonRoomId
{
    [Key(0)] public string Room { get; set; }
    [Key(1)] public string Instance { get; set; }

    public TonTonRoomId(string room, string instance)
    {
        Room = room ?? string.Empty;
        Instance = instance ?? string.Empty;
    }

    [IgnoreMember]
    public bool IsEmpty => string.IsNullOrEmpty(Room) && string.IsNullOrEmpty(Instance);

    public override string ToString() => $"{Room}/{Instance}";
}

[MessagePackObject]
public class TonTonRoomOptions
{
    [Key(0)] public Dictionary<object, object>? RoomProperties { get; set; }
    [Key(1)] public TonTonRoomMode Mode { get; set; }
    [Key(2)] public TonTonRoomId FindRoomID { get; set; }
    [Key(3)] public TonTonRoomId CreateRoomID { get; set; }
    [Key(4)] public int MaxAllowedPlayers { get; set; } = 32;
    [Key(5)] public long? OptionalTimeToLive { get; set; }
    [Key(6)] public TonTonLoadBalanceStrategy? OptionalLoadBalanceStrategy { get; set; }
}

// ---- MasterServer <-> Client ----

[MessagePackObject]
public class MasterAuthRequestMsg
{
    [Key(0)] public long? OptionalTimeoutMilliseconds { get; set; }
}

[MessagePackObject]
public class MasterAuthResponseMsg
{
    [Key(0)] public MasterAuthResult Response { get; set; }
    [Key(1)] public byte[] AuthenticationToken { get; set; } = Array.Empty<byte>();
    [Key(2)] public long ServerTime { get; set; }
}

[MessagePackObject]
public class MasterFindOrCreateRoomRequestMsg
{
    [Key(0)] public string? PreferredGameServerConnectionString { get; set; }
    [Key(1)] public TonTonRoomOptions? RoomOptions { get; set; }
    [Key(2)] public string? WaveUserID { get; set; }
}

[MessagePackObject]
public class MasterFindOrCreateRoomResponseMsg
{
    [Key(0)] public MasterRoomResult Response { get; set; }
    [Key(1)] public string OverrideConnectionString { get; set; } = string.Empty;
    [Key(2)] public TonTonRoomId TargetRoomID { get; set; }
}

[MessagePackObject]
public class SchwiftyRequestMsg
{
    [Key(0)] public int OperationID { get; set; }
    [Key(1)] public int MessageCount { get; set; }
    [Key(2)] public int MessageIndex { get; set; }
    [Key(3)] public byte[] Data { get; set; } = Array.Empty<byte>();
    [Key(4)] public byte SchwiftyOperationCode { get; set; }
}

[MessagePackObject]
public class SchwiftyResponseMsg
{
    [Key(0)] public byte[] Data { get; set; } = Array.Empty<byte>();
    [Key(1)] public int MessageIndex { get; set; }
    [Key(2)] public int MessageCount { get; set; }
    [Key(3)] public string MessageID { get; set; } = string.Empty;
    [Key(4)] public byte SchwiftyOperationCode { get; set; }
}

// ---- GameServer <-> Client ----

[MessagePackObject]
public class GameAuthRequestMsg
{
    [Key(0)] public string UserID { get; set; } = string.Empty;
    [Key(1)] public byte[]? AuthenticationToken { get; set; }
    [Key(2)] public TonTonRoomOptions? RoomOptions { get; set; }
    [Key(3)] public Dictionary<object, object>? ActorProperties { get; set; }
    [Key(4)] public long? OptionalTimeoutMilliseconds { get; set; }
}

[MessagePackObject]
public class GameAuthResponseMsg
{
    [Key(0)] public GameAuthResult Response { get; set; }
    [Key(1)] public TonTonRoomId RoomID { get; set; }
    [Key(2)] public Dictionary<object, object> RoomProperties { get; set; } = new();
    [Key(3)] public Dictionary<object, object> InstanceProperties { get; set; } = new();
    [Key(4)] public long MasterPeerID { get; set; }
    [Key(5)] public long ConnectionID { get; set; }
    [Key(6)] public uint AnchorViewID { get; set; }
    [Key(7)] public long ServerTime { get; set; }
}

[MessagePackObject]
public class GamePeerJoinedMsg
{
    [Key(0)] public long PeerID { get; set; }
    [Key(1)] public Dictionary<object, object> Properties { get; set; } = new();
}

[MessagePackObject]
public class GamePeerLeftMsg
{
    [Key(0)] public long PeerID { get; set; }
}

[MessagePackObject]
public class GameSetPropertiesRequestMsg
{
    [Key(0)] public TonTonPropertyType PropertyType { get; set; }
    [Key(1)] public Dictionary<object, object>? NewProperties { get; set; }
    [Key(2)] public Dictionary<object, object>? ExpectedProperties { get; set; }
}

[MessagePackObject]
public class GameSetPropertiesResponseMsg
{
    [Key(0)] public GameSetPropsResult Response { get; set; }
}

[MessagePackObject]
public class GamePropertiesChangedMsg
{
    [Key(0)] public TonTonPropertyType PropertyType { get; set; }
    [Key(1)] public long TargetPeer { get; set; }
    [Key(2)] public Dictionary<object, object> Properties { get; set; } = new();
    [Key(3)] public string OriginUserID { get; set; } = string.Empty;
}

[MessagePackObject]
public class GameSetMasterClientRequestMsg
{
    [Key(0)] public long NewMasterID { get; set; }
}

[MessagePackObject]
public class GameMasterPeerChangedMsg
{
    [Key(0)] public long NewMasterPeerID { get; set; }
}

[MessagePackObject]
public class GameTimeUpdateMsg
{
    [Key(0)] public long UTCTicks { get; set; }
}

[MessagePackObject]
public class GameRaiseEventRequestMsg
{
    [Key(0)] public TonTonEventTarget TargetType { get; set; }
    [Key(1)] public long[]? TargetIDs { get; set; }
    [Key(2)] public bool BufferEvent { get; set; }
    [Key(3)] public bool ExecuteFromServer { get; set; }
    [Key(4)] public bool SyncToAllGameServers { get; set; }
}

[MessagePackObject]
public class GameRaiseEventRelayMsg
{
    [Key(0)] public TonTonEventTarget TargetType { get; set; }
    [Key(1)] public long[]? TargetIDs { get; set; }
    [Key(2)] public long SenderID { get; set; }
    [Key(3)] public bool ExecuteFromServer { get; set; }
}
