namespace WaveServer.Photon;

public static class PhotonOpCode
{
    public const byte Join = 255;
    public const byte Leave = 254;
    public const byte RaiseEvent = 253;
    public const byte SetProperties = 252;
    public const byte GetProperties = 251;
    public const byte ChangeGroups = 248;
    public const byte GetPerformanceProperties = 244;
    public const byte SetPerformanceProperties = 243;
    public const byte GameServiceNotification = 241;
    public const byte GameServiceOperation = 240;
    public const byte AuthenticateOnce = 231;
    public const byte Authenticate = 230;
    public const byte JoinLobby = 229;
    public const byte LeaveLobby = 228;
    public const byte CreateGame = 227;
    public const byte JoinGame = 226;
    public const byte JoinRandomGame = 225;
    public const byte FindFriends = 222;
    public const byte GetLobbyStats = 221;
    public const byte GetRegions = 220;
    public const byte WebRpc = 219;
    public const byte ServerSettings = 218;
}

public static class PhotonEventCode
{
    public const byte Join = 255;
    public const byte Leave = 254;
    public const byte PropertiesChanged = 253;
    public const byte ErrorInfo = 251;
    public const byte CacheSliceChanged = 250;
    public const byte PerformancePropertiesChanged = 249;
    public const byte GameList = 230;
    public const byte GameListUpdate = 229;
    public const byte QueueState = 228;
    public const byte Match = 227;
    public const byte AppStats = 226;
    public const byte LobbyStats = 224;
    public const byte ServerTime = 223;
}

public static class PhotonParamCode
{
    public const byte RoomName = 255;
    public const byte ActorNr = 254;
    public const byte TargetActorNr = 253;
    public const byte ActorList = 252;
    public const byte Properties = 251;
    public const byte Broadcast = 250;
    public const byte PlayerProperties = 249;
    public const byte GameProperties = 248;
    public const byte Cache = 247;
    public const byte ReceiverGroup = 246;
    public const byte Data = 245;
    public const byte Code = 244;
    public const byte CleanupCacheOnLeave = 241;
    public const byte Group = 240;
    public const byte PublishUserId = 239;
    public const byte Add = 238;
    public const byte SuppressRoomEvents = 237;
    public const byte EmptyRoomTtl = 236;
    public const byte PlayerTtl = 235;
    public const byte EventForward = 234;
    public const byte IsInactive = 233;
    public const byte CheckUserOnJoin = 232;
    public const byte ExpectedValues = 231;
    public const byte Address = 230;
    public const byte PeerCount = 229;
    public const byte GameCount = 228;
    public const byte MasterPeerCount = 227;
    public const byte UserId = 225;
    public const byte ApplicationId = 224;
    public const byte Position = 223;
    public const byte GameList = 222;
    public const byte Secret = 221;
    public const byte AppVersion = 220;
    public const byte JoinMode = 215;
    public const byte LobbyName = 213;
    public const byte LobbyType = 212;
    public const byte LobbyStats = 211;
    public const byte Region = 210;
    public const byte MasterClientId = 203;
    public const byte NickName = 202;
    public const byte PerformanceId = 198;
    public const byte PerformanceProperties = 197;
    public const byte SendByUserId = 196;
    public const byte ServerTimeUtc = 191;

    // Schwifty OpCode 240 parameter keys
    public const byte SchwiftyOpCode = 194;
    public const byte SchwiftyPayload = 193;
    public const byte SchwiftyOpId = 190;
    public const byte SchwiftyPartCount = 189;
    public const byte SchwiftyPartIndex = 188;

    // FindFriends keys
    public const byte FindFriendsList = 1;
    public const byte FindFriendsOnlineList = 1;
    public const byte FindFriendsRoomList = 2;
}

public static class PhotonReturnCode
{
    public const short Ok = 0;
    public const short InvalidOperation = -2;
    public const short GameIdAlreadyExists = 32766;
    public const short GameFull = 32765;
    public const short GameClosed = 32764;
    public const short NoRandomMatchFound = 32760;
    public const short GameDoesNotExist = 32758;
}

public static class PhotonInternalOpCode
{
    public const byte InitEncryption = 0;
    public const byte Ping = 1;
    public const byte ClientKeyParam = 1;
    public const byte ServerKeyParam = 1;
}

public static class PhotonMsgType
{
    public const byte Init = 0;
    public const byte InitResponse = 1;
    public const byte OperationRequest = 2;
    public const byte OperationResponse = 3;
    public const byte Event = 4;
    public const byte InternalOperationRequest = 6;
    public const byte InternalOperationResponse = 7;
}

public static class EnetCommandType
{
    public const byte Ack = 1;
    public const byte Connect = 2;
    public const byte VerifyConnect = 3;
    public const byte Disconnect = 4;
    public const byte Ping = 5;
    public const byte SendReliable = 6;
    public const byte SendUnreliable = 7;
    public const byte SendFragment = 8;
    public const byte ServerTime = 12;
}
