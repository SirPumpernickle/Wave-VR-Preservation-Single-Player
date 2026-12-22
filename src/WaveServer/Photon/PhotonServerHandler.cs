using System.Collections;
using WaveServer.Config;
using WaveServer.Schwifty;

namespace WaveServer.Photon;

public sealed class PhotonServerHandler : IPhotonMessageHandler
{
    private readonly bool _isMasterServer;
    private readonly ServerConfig _config;
    private readonly RoomManager _rooms;
    private readonly SchwiftyService _schwifty;

    public PhotonServerHandler(bool isMasterServer, ServerConfig config, RoomManager rooms, SchwiftyService schwifty)
    {
        _isMasterServer = isMasterServer;
        _config = config;
        _rooms = rooms;
        _schwifty = schwifty;
    }

    public void OnOperationRequest(EnetSession session, PhotonOperationRequest request, bool wasEncrypted)
    {
        if (_config.VerboseLogging)
        {
            string role = _isMasterServer ? "Master" : "Game";
            Console.WriteLine($"[{role}] Peer={session.PeerId} OpCode={request.OperationCode} (enc={wasEncrypted})");
        }

        switch (request.OperationCode)
        {
            case PhotonOpCode.Authenticate:
            case PhotonOpCode.AuthenticateOnce:
                HandleAuthenticate(session, request);
                break;

            case PhotonOpCode.ServerSettings:
                session.SendOperationResponse(new PhotonOperationResponse
                {
                    OperationCode = request.OperationCode,
                    ReturnCode = PhotonReturnCode.Ok
                });
                break;

            case PhotonOpCode.JoinLobby:
                HandleJoinLobby(session, request);
                break;

            case PhotonOpCode.LeaveLobby:
                session.LobbyName = null;
                session.SendOperationResponse(new PhotonOperationResponse
                {
                    OperationCode = request.OperationCode,
                    ReturnCode = PhotonReturnCode.Ok
                });
                break;

            case PhotonOpCode.CreateGame:
                if (_isMasterServer) HandleMasterCreateGame(session, request);
                else HandleGameCreateOrJoin(session, request, isCreate: true);
                break;

            case PhotonOpCode.JoinGame:
                if (_isMasterServer) HandleMasterJoinGame(session, request);
                else HandleGameCreateOrJoin(session, request, isCreate: false);
                break;

            case PhotonOpCode.JoinRandomGame:
                HandleMasterJoinRandomGame(session, request);
                break;

            case PhotonOpCode.Leave:
                HandleLeaveRoom(session, request);
                break;

            case PhotonOpCode.SetProperties:
                HandleSetProperties(session, request);
                break;

            case PhotonOpCode.GetProperties:
                HandleGetProperties(session, request);
                break;

            case PhotonOpCode.RaiseEvent:
                HandleRaiseEvent(session, request);
                break;

            case PhotonOpCode.ChangeGroups:
                // Interest group filtering; single-player/local accepts silently
                break;

            case PhotonOpCode.SetPerformanceProperties:
                HandleSetPerformanceProperties(session, request);
                break;

            case PhotonOpCode.GetPerformanceProperties:
                HandleGetPerformanceProperties(session, request);
                break;

            case PhotonOpCode.FindFriends:
                HandleFindFriends(session, request);
                break;

            case PhotonOpCode.GameServiceOperation:
            {
                string? prevUserId = session.UserId;
                _schwifty.HandlePhotonRequest(session, request);
                if (!string.IsNullOrEmpty(session.AuthToken) &&
                    !string.IsNullOrEmpty(session.UserId) &&
                    session.UserId != prevUserId)
                {
                    _rooms.UpdateAuthTokenUser(session.AuthToken, session.UserId, session.NickName ?? session.UserId);
                }
                break;
            }

            default:
                Console.WriteLine($"[{(_isMasterServer ? "Master" : "Game")}] Unhandled OpCode={request.OperationCode}");
                session.SendOperationResponse(new PhotonOperationResponse
                {
                    OperationCode = request.OperationCode,
                    ReturnCode = PhotonReturnCode.Ok
                });
                break;
        }
    }

    public void OnSessionDisconnected(EnetSession session)
    {
        if (!_isMasterServer && !string.IsNullOrEmpty(session.CurrentRoomName))
        {
            RemoveSessionFromCurrentRoom(session);
        }
    }

    private void HandleAuthenticate(EnetSession session, PhotonOperationRequest req)
    {
        string? token = req.Parameters.TryGetValue(PhotonParamCode.Secret, out var tokObj) ? tokObj as string : null;
        string? userId = req.Parameters.TryGetValue(PhotonParamCode.UserId, out var uidObj) ? uidObj as string : null;
        string appId = req.Parameters.TryGetValue(PhotonParamCode.ApplicationId, out var aidObj) ? aidObj as string ?? "" : session.AppId ?? "";
        string appVersion = req.Parameters.TryGetValue(PhotonParamCode.AppVersion, out var verObj) ? verObj as string ?? "" : "";

        if (!string.IsNullOrEmpty(token) && _rooms.TryGetAuthToken(token, out var existing) && existing is not null)
        {
            session.UserId = existing.UserId;
            session.NickName = existing.NickName;
            session.AppId = existing.AppId;
            session.AppVersion = existing.AppVersion;
            session.AuthToken = token;
        }
        else
        {
            session.UserId = !string.IsNullOrEmpty(userId) ? userId : Guid.NewGuid().ToString();
            session.NickName = session.NickName ?? session.UserId;
            session.AppId = appId;
            session.AppVersion = appVersion;
            session.AuthToken = _rooms.RegisterAuthToken(session.UserId, session.NickName, appId, appVersion);
        }

        var respParams = new Dictionary<byte, object?>
        {
            [PhotonParamCode.UserId] = session.UserId
        };
        if (_isMasterServer && !string.IsNullOrEmpty(session.AuthToken))
        {
            respParams[PhotonParamCode.Secret] = session.AuthToken;
        }

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = respParams
        });

        if (!_isMasterServer)
        {
            SendServerTimeEvent(session);
        }
    }

    private void HandleJoinLobby(EnetSession session, PhotonOperationRequest req)
    {
        session.LobbyName = req.Parameters.TryGetValue(PhotonParamCode.LobbyName, out var ln) ? ln as string : "WaveVRLobby";
        session.LobbyType = req.Parameters.TryGetValue(PhotonParamCode.LobbyType, out var lt) && lt is byte b ? b : (byte)2;

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok
        });
    }

    private string GameServerEndpointString => $"{_config.AdvertisedAddress}:{_config.GamePort}";

    private void HandleMasterCreateGame(EnetSession session, PhotonOperationRequest req)
    {
        string roomName = req.Parameters.TryGetValue(PhotonParamCode.RoomName, out var rn) && rn is string s && !string.IsNullOrEmpty(s)
            ? s
            : Guid.NewGuid().ToString();
        string perfId = req.Parameters.TryGetValue(PhotonParamCode.PerformanceId, out var pid) ? pid as string ?? "" : "";

        var room = _rooms.GetOrCreateRoom(roomName);
        if (!string.IsNullOrEmpty(perfId))
            room.PerformanceId = perfId;

        Console.WriteLine($"[Master] CreateGame -> room='{roomName}' perf='{perfId}' redirect={GameServerEndpointString}");

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.RoomName] = roomName,
                [PhotonParamCode.Address] = GameServerEndpointString
            }
        });
    }

    private void HandleMasterJoinGame(EnetSession session, PhotonOperationRequest req)
    {
        string roomName = req.Parameters.TryGetValue(PhotonParamCode.RoomName, out var rn) ? rn as string ?? "" : "";
        byte joinMode = req.Parameters.TryGetValue(PhotonParamCode.JoinMode, out var jm) && jm is byte b ? b : (byte)0;

        bool exists = _rooms.TryGetRoom(roomName, out var room);
        if (!exists && joinMode != 1) // 1 == CreateIfNotExists
        {
            session.SendOperationResponse(new PhotonOperationResponse
            {
                OperationCode = req.OperationCode,
                ReturnCode = PhotonReturnCode.GameDoesNotExist,
                DebugMessage = "Game does not exist"
            });
            return;
        }

        if (!exists)
        {
            room = _rooms.GetOrCreateRoom(roomName);
            if (req.Parameters.TryGetValue(PhotonParamCode.PerformanceId, out var pid) && pid is string ps)
                room.PerformanceId = ps;
        }

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.RoomName] = roomName,
                [PhotonParamCode.Address] = GameServerEndpointString
            }
        });
    }

    private void HandleMasterJoinRandomGame(EnetSession session, PhotonOperationRequest req)
    {
        string? sqlFilter = req.Parameters.TryGetValue(PhotonParamCode.Data, out var df) ? df as string : null;
        Hashtable? expectedProps = req.Parameters.TryGetValue(PhotonParamCode.GameProperties, out var gp) ? gp as Hashtable : null;
        byte expectedMax = 0;
        if (expectedProps is not null && expectedProps[(byte)255] is byte mp)
            expectedMax = mp;

        var matched = _rooms.FindRandomRoom(sqlFilter, expectedProps, expectedMax);
        if (matched is null)
        {
            session.SendOperationResponse(new PhotonOperationResponse
            {
                OperationCode = req.OperationCode,
                ReturnCode = PhotonReturnCode.NoRandomMatchFound,
                DebugMessage = "No match found"
            });
            return;
        }

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.RoomName] = matched.Name,
                [PhotonParamCode.Address] = GameServerEndpointString
            }
        });
    }

    private void HandleGameCreateOrJoin(EnetSession session, PhotonOperationRequest req, bool isCreate)
    {
        string roomName = req.Parameters.TryGetValue(PhotonParamCode.RoomName, out var rn) && rn is string s && !string.IsNullOrEmpty(s)
            ? s
            : Guid.NewGuid().ToString();

        var room = _rooms.GetOrCreateRoom(roomName);
        if (req.Parameters.TryGetValue(PhotonParamCode.PerformanceId, out var pidObj) && pidObj is string pid && !string.IsNullOrEmpty(pid))
            room.PerformanceId = pid;

        if (req.Parameters.TryGetValue(PhotonParamCode.CleanupCacheOnLeave, out var ccol) && ccol is bool bCcol)
            room.CleanupCacheOnLeave = bCcol;
        if (req.Parameters.TryGetValue(PhotonParamCode.PublishUserId, out var puid) && puid is bool bPuid)
            room.PublishUserId = bPuid;

        if (req.Parameters.TryGetValue(PhotonParamCode.GameProperties, out var gpObj) && gpObj is Hashtable gameProps)
        {
            room.MergeGameProperties(gameProps);
        }

        Hashtable? playerProps = req.Parameters.TryGetValue(PhotonParamCode.PlayerProperties, out var ppObj) ? ppObj as Hashtable : null;
        var actor = room.AddActor(session, playerProps);

        var gamePropsSnapshot = room.BuildGamePropertiesSnapshot();
        var allActorPropsSnapshot = room.BuildAllActorPropertiesSnapshot();
        var actorNumbers = room.GetActorNumbers();
        var perfProps = _rooms.GetPerformanceProperties(room.PerformanceId);

        Console.WriteLine($"[Game] {(isCreate ? "CreateGame" : "JoinGame")} room='{room.Name}' perf='{room.PerformanceId}' actor={actor.ActorNr}");

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.ActorNr] = actor.ActorNr,
                [PhotonParamCode.ActorList] = actorNumbers,
                [PhotonParamCode.GameProperties] = gamePropsSnapshot,
                [PhotonParamCode.PlayerProperties] = allActorPropsSnapshot,
                [PhotonParamCode.PerformanceProperties] = perfProps
            }
        });

        // Broadcast EventCode.Join (255) to ALL actors in the room (including joining actor - triggers OnJoinedRoom!)
        var joinEvent = new PhotonEventData
        {
            Code = PhotonEventCode.Join,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.ActorNr] = actor.ActorNr,
                [PhotonParamCode.ActorList] = actorNumbers,
                [PhotonParamCode.PlayerProperties] = actor.Properties
            }
        };

        foreach (var member in room.GetActorsSnapshot())
        {
            member.Session.SendEvent(joinEvent);
        }

        // Replay cached room events to the newly joined actor
        List<CachedRoomEvent> cachedCopy;
        lock (room.SyncRoot)
        {
            cachedCopy = room.CachedEvents.ToList();
        }
        foreach (var cached in cachedCopy)
        {
            session.SendEvent(new PhotonEventData
            {
                Code = cached.EventCode,
                Parameters = new Dictionary<byte, object?>
                {
                    [PhotonParamCode.ActorNr] = cached.ActorNr,
                    [PhotonParamCode.Data] = cached.Data
                }
            });
        }

        SendServerTimeEvent(session);
    }

    private void HandleLeaveRoom(EnetSession session, PhotonOperationRequest req)
    {
        RemoveSessionFromCurrentRoom(session);
        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok
        });
    }

    private void RemoveSessionFromCurrentRoom(EnetSession session)
    {
        string? roomName = session.CurrentRoomName;
        int actorNr = session.ActorNr;
        session.CurrentRoomName = null;
        session.ActorNr = 0;

        if (string.IsNullOrEmpty(roomName) || actorNr <= 0)
            return;

        if (_rooms.TryGetRoom(roomName, out var room) && room is not null)
        {
            if (room.RemoveActor(actorNr, out int newMaster))
            {
                var remainingActors = room.GetActorsSnapshot();
                if (remainingActors.Count > 0)
                {
                    var leaveEv = new PhotonEventData
                    {
                        Code = PhotonEventCode.Leave,
                        Parameters = new Dictionary<byte, object?>
                        {
                            [PhotonParamCode.ActorNr] = actorNr,
                            [PhotonParamCode.ActorList] = room.GetActorNumbers(),
                            [PhotonParamCode.MasterClientId] = newMaster
                        }
                    };
                    foreach (var other in remainingActors)
                        other.Session.SendEvent(leaveEv);
                }
                _rooms.RemoveRoomIfEmpty(roomName);
            }
        }
    }

    private void HandleSetProperties(EnetSession session, PhotonOperationRequest req)
    {
        if (string.IsNullOrEmpty(session.CurrentRoomName) || !_rooms.TryGetRoom(session.CurrentRoomName, out var room) || room is null)
        {
            session.SendOperationResponse(new PhotonOperationResponse
            {
                OperationCode = req.OperationCode,
                ReturnCode = PhotonReturnCode.Ok
            });
            return;
        }

        Hashtable? props = req.Parameters.TryGetValue(PhotonParamCode.Properties, out var pObj) ? pObj as Hashtable : null;
        int targetActorNr = req.Parameters.TryGetValue(PhotonParamCode.ActorNr, out var aObj) && aObj is int an ? an : 0;
        bool broadcast = !req.Parameters.TryGetValue(PhotonParamCode.Broadcast, out var bObj) || bObj is not bool bb || bb;

        if (props is not null)
        {
            if (targetActorNr > 0)
            {
                lock (room.SyncRoot)
                {
                    if (room.Actors.TryGetValue(targetActorNr, out var actor))
                    {
                        foreach (DictionaryEntry e in props)
                        {
                            if (e.Value is null) actor.Properties.Remove(e.Key);
                            else actor.Properties[e.Key] = e.Value;
                        }
                    }
                }
            }
            else
            {
                room.MergeGameProperties(props);
            }

            if (broadcast)
            {
                var ev = new PhotonEventData
                {
                    Code = PhotonEventCode.PropertiesChanged,
                    Parameters = new Dictionary<byte, object?>
                    {
                        [PhotonParamCode.TargetActorNr] = targetActorNr,
                        [PhotonParamCode.ActorNr] = session.ActorNr,
                        [PhotonParamCode.Properties] = props
                    }
                };
                foreach (var member in room.GetActorsSnapshot())
                    member.Session.SendEvent(ev);
            }
        }

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok
        });
    }

    private void HandleGetProperties(EnetSession session, PhotonOperationRequest req)
    {
        var respParams = new Dictionary<byte, object?>();
        if (!string.IsNullOrEmpty(session.CurrentRoomName) && _rooms.TryGetRoom(session.CurrentRoomName, out var room) && room is not null)
        {
            respParams[PhotonParamCode.GameProperties] = room.BuildGamePropertiesSnapshot();
            respParams[PhotonParamCode.PlayerProperties] = room.BuildAllActorPropertiesSnapshot();
            respParams[PhotonParamCode.PerformanceProperties] = _rooms.GetPerformanceProperties(room.PerformanceId);
        }

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = respParams
        });
    }

    private void HandleSetPerformanceProperties(EnetSession session, PhotonOperationRequest req)
    {
        string perfId = req.Parameters.TryGetValue(PhotonParamCode.PerformanceId, out var pid) && pid is string ps
            ? ps
            : session.CurrentPerformanceId ?? string.Empty;
        Hashtable? props = req.Parameters.TryGetValue(PhotonParamCode.Properties, out var pObj) ? pObj as Hashtable : null;
        bool broadcast = !req.Parameters.TryGetValue(PhotonParamCode.Broadcast, out var bObj) || bObj is not bool bb || bb;

        if (props is not null && !string.IsNullOrEmpty(perfId))
        {
            _rooms.MergePerformanceProperties(perfId, props);
            if (broadcast)
            {
                var ev = new PhotonEventData
                {
                    Code = PhotonEventCode.PerformancePropertiesChanged,
                    Parameters = new Dictionary<byte, object?>
                    {
                        [PhotonParamCode.Properties] = props
                    }
                };
                foreach (var s in _rooms.GetSessionsInPerformance(perfId))
                    s.SendEvent(ev);
            }
        }

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok
        });
    }

    private void HandleGetPerformanceProperties(EnetSession session, PhotonOperationRequest req)
    {
        string perfId = req.Parameters.TryGetValue(PhotonParamCode.PerformanceId, out var pid) && pid is string ps
            ? ps
            : session.CurrentPerformanceId ?? string.Empty;

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.PerformanceProperties] = _rooms.GetPerformanceProperties(perfId)
            }
        });
    }

    private void HandleRaiseEvent(EnetSession session, PhotonOperationRequest req)
    {
        if (string.IsNullOrEmpty(session.CurrentRoomName) || !_rooms.TryGetRoom(session.CurrentRoomName, out var room) || room is null)
            return;

        byte eventCode = req.Parameters.TryGetValue(PhotonParamCode.Code, out var cObj) && cObj is byte b ? b : (byte)0;
        object? data = req.Parameters.TryGetValue(PhotonParamCode.Data, out var dObj) ? dObj : null;
        byte receiverGroup = req.Parameters.TryGetValue(PhotonParamCode.ReceiverGroup, out var rgObj) && rgObj is byte rg ? rg : (byte)0;
        byte cache = req.Parameters.TryGetValue(PhotonParamCode.Cache, out var chObj) && chObj is byte ch ? ch : (byte)0;
        int[]? targetActors = req.Parameters.TryGetValue(PhotonParamCode.ActorList, out var alObj) ? alObj as int[] : null;

        // Handle event caching (4 = AddToRoomCache, 5 = AddToRoomCacheGlobal, 6 = RemoveFromRoomCache, 7 = RemoveFromRoomCacheForActorsLeft)
        lock (room.SyncRoot)
        {
            if (cache == 4 || cache == 5)
            {
                room.CachedEvents.Add(new CachedRoomEvent
                {
                    ActorNr = session.ActorNr,
                    EventCode = eventCode,
                    Data = data,
                    IsGlobal = cache == 5
                });
            }
            else if (cache == 6)
            {
                room.CachedEvents.RemoveAll(e => e.ActorNr == session.ActorNr && (eventCode == 0 || e.EventCode == eventCode));
            }
        }

        var ev = new PhotonEventData
        {
            Code = eventCode,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.ActorNr] = session.ActorNr,
                [PhotonParamCode.Data] = data
            }
        };

        var members = room.GetActorsSnapshot();
        if (targetActors is not null && targetActors.Length > 0)
        {
            var set = targetActors.ToHashSet();
            foreach (var m in members)
            {
                if (set.Contains(m.ActorNr))
                    m.Session.SendEvent(ev);
            }
            return;
        }

        switch (receiverGroup)
        {
            case 0: // Others
                foreach (var m in members)
                    if (m.ActorNr != session.ActorNr) m.Session.SendEvent(ev);
                break;
            case 1: // All (including sender!)
                foreach (var m in members)
                    m.Session.SendEvent(ev);
                break;
            case 2: // MasterClient
                var master = members.FirstOrDefault(m => m.ActorNr == room.MasterClientId);
                master?.Session.SendEvent(ev);
                break;
        }
    }

    private void HandleFindFriends(EnetSession session, PhotonOperationRequest req)
    {
        string[] friends = req.Parameters.TryGetValue(PhotonParamCode.FindFriendsList, out var fObj) && fObj is string[] arr
            ? arr
            : Array.Empty<string>();

        session.SendOperationResponse(new PhotonOperationResponse
        {
            OperationCode = req.OperationCode,
            ReturnCode = PhotonReturnCode.Ok,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.FindFriendsOnlineList] = new bool[friends.Length],
                [PhotonParamCode.FindFriendsRoomList] = Enumerable.Repeat(string.Empty, friends.Length).ToArray()
            }
        });
    }

    public static void SendServerTimeEvent(EnetSession session)
    {
        session.SendEvent(new PhotonEventData
        {
            Code = PhotonEventCode.ServerTime,
            Parameters = new Dictionary<byte, object?>
            {
                [PhotonParamCode.ServerTimeUtc] = DateTime.UtcNow.Ticks
            }
        });
    }
}
