using System.Collections;
using System.Collections.Concurrent;

namespace WaveServer.Photon;

public sealed class RoomActor
{
    public int ActorNr { get; }
    public EnetSession Session { get; }
    public Hashtable Properties { get; } = new();

    public RoomActor(int actorNr, EnetSession session)
    {
        ActorNr = actorNr;
        Session = session;
    }
}

public sealed class CachedRoomEvent
{
    public int ActorNr { get; init; }
    public byte EventCode { get; init; }
    public object? Data { get; init; }
    public bool IsGlobal { get; init; }
}

public sealed class PhotonRoom
{
    private readonly object _lock = new();
    private int _nextActorNr = 1;

    public string Name { get; }
    public string PerformanceId { get; set; } = string.Empty;
    public string LobbyName { get; set; } = "WaveVRLobby";
    public byte LobbyType { get; set; } = 2;
    public bool IsOpen { get; set; } = true;
    public bool IsVisible { get; set; } = true;
    public byte MaxPlayers { get; set; } = 32;
    public bool CleanupCacheOnLeave { get; set; } = true;
    public bool PublishUserId { get; set; } = true;
    public int MasterClientId { get; set; }

    public Hashtable CustomProperties { get; } = new();
    public Dictionary<int, RoomActor> Actors { get; } = new();
    public List<CachedRoomEvent> CachedEvents { get; } = new();

    public PhotonRoom(string name)
    {
        Name = name;
    }

    public object SyncRoot => _lock;

    public RoomActor AddActor(EnetSession session, Hashtable? initialPlayerProps)
    {
        lock (_lock)
        {
            int actorNr = _nextActorNr++;
            var actor = new RoomActor(actorNr, session);
            if (initialPlayerProps is not null)
            {
                foreach (DictionaryEntry entry in initialPlayerProps)
                    actor.Properties[entry.Key] = entry.Value;
            }
            if (!string.IsNullOrEmpty(session.NickName) && !actor.Properties.ContainsKey((byte)255))
                actor.Properties[(byte)255] = session.NickName;
            if (PublishUserId && !string.IsNullOrEmpty(session.UserId))
                actor.Properties[(byte)253] = session.UserId;

            Actors[actorNr] = actor;
            if (MasterClientId == 0 || !Actors.ContainsKey(MasterClientId))
                MasterClientId = actorNr;

            session.CurrentRoomName = Name;
            session.ActorNr = actorNr;
            session.CurrentPerformanceId = PerformanceId;
            return actor;
        }
    }

    public bool RemoveActor(int actorNr, out int newMasterClientId)
    {
        lock (_lock)
        {
            newMasterClientId = MasterClientId;
            if (!Actors.Remove(actorNr))
                return false;

            if (CleanupCacheOnLeave)
            {
                CachedEvents.RemoveAll(e => !e.IsGlobal && e.ActorNr == actorNr);
            }

            if (MasterClientId == actorNr)
            {
                MasterClientId = Actors.Count > 0 ? Actors.Keys.Min() : 0;
                newMasterClientId = MasterClientId;
            }

            return true;
        }
    }

    public void MergeGameProperties(Hashtable? props)
    {
        if (props is null) return;
        lock (_lock)
        {
            foreach (DictionaryEntry entry in props)
            {
                if (entry.Key is byte bk)
                {
                    switch (bk)
                    {
                        case 255 when entry.Value is byte mp: MaxPlayers = mp; break;
                        case 254 when entry.Value is bool vis: IsVisible = vis; break;
                        case 253 when entry.Value is bool open: IsOpen = open; break;
                        case 248 when entry.Value is int master: MasterClientId = master; break;
                    }
                    CustomProperties[bk] = entry.Value;
                }
                else
                {
                    if (entry.Value is null) CustomProperties.Remove(entry.Key);
                    else CustomProperties[entry.Key] = entry.Value;
                }
            }

            if (CustomProperties["pid"] is string pid && !string.IsNullOrEmpty(pid))
                PerformanceId = pid;
        }
    }

    public Hashtable BuildGamePropertiesSnapshot()
    {
        lock (_lock)
        {
            var ht = new Hashtable();
            foreach (DictionaryEntry entry in CustomProperties)
                ht[entry.Key] = entry.Value;

            ht[(byte)255] = MaxPlayers;
            ht[(byte)254] = IsVisible;
            ht[(byte)253] = IsOpen;
            ht[(byte)248] = MasterClientId;
            ht[(byte)249] = CleanupCacheOnLeave;
            if (!ht.ContainsKey("pid") && !string.IsNullOrEmpty(PerformanceId))
                ht["pid"] = PerformanceId;
            return ht;
        }
    }

    public Hashtable BuildAllActorPropertiesSnapshot()
    {
        lock (_lock)
        {
            var ht = new Hashtable();
            foreach (var kv in Actors)
            {
                var actorCopy = new Hashtable();
                foreach (DictionaryEntry e in kv.Value.Properties)
                    actorCopy[e.Key] = e.Value;
                ht[kv.Key] = actorCopy;
            }
            return ht;
        }
    }

    public int[] GetActorNumbers()
    {
        lock (_lock)
        {
            return Actors.Keys.OrderBy(k => k).ToArray();
        }
    }

    public List<RoomActor> GetActorsSnapshot()
    {
        lock (_lock)
        {
            return Actors.Values.ToList();
        }
    }
}

public sealed class RoomManager
{
    private readonly ConcurrentDictionary<string, PhotonRoom> _rooms = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Hashtable> _performanceProperties = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AuthSessionInfo> _authTokens = new(StringComparer.Ordinal);

    public sealed record AuthSessionInfo(string UserId, string NickName, string AppId, string AppVersion);

    public string RegisterAuthToken(string userId, string nickName, string appId, string appVersion)
    {
        string token = Guid.NewGuid().ToString("N");
        _authTokens[token] = new AuthSessionInfo(userId, nickName, appId, appVersion);
        return token;
    }

    public bool TryGetAuthToken(string token, out AuthSessionInfo? info) =>
        _authTokens.TryGetValue(token, out info);

    public void UpdateAuthTokenUser(string token, string userId, string nickName)
    {
        if (_authTokens.TryGetValue(token, out var existing))
        {
            _authTokens[token] = existing with { UserId = userId, NickName = nickName };
        }
    }

    public PhotonRoom GetOrCreateRoom(string roomName) =>
        _rooms.GetOrAdd(roomName, n => new PhotonRoom(n));

    public bool TryGetRoom(string roomName, out PhotonRoom? room) =>
        _rooms.TryGetValue(roomName, out room);

    public void RemoveRoomIfEmpty(string roomName)
    {
        if (_rooms.TryGetValue(roomName, out var room))
        {
            lock (room.SyncRoot)
            {
                if (room.Actors.Count == 0)
                    _rooms.TryRemove(roomName, out _);
            }
        }
    }

    public PhotonRoom? FindRandomRoom(string? sqlFilter, Hashtable? expectedProps, byte expectedMaxPlayers)
    {
        foreach (var room in _rooms.Values)
        {
            lock (room.SyncRoot)
            {
                if (!room.IsOpen || !room.IsVisible || room.Actors.Count == 0)
                    continue;
                if (room.MaxPlayers > 0 && room.Actors.Count >= room.MaxPlayers)
                    continue;
                if (expectedMaxPlayers > 0 && room.MaxPlayers != expectedMaxPlayers)
                    continue;

                if (expectedProps is not null)
                {
                    bool match = true;
                    foreach (DictionaryEntry e in expectedProps)
                    {
                        if (!room.CustomProperties.ContainsKey(e.Key) || !Equals(room.CustomProperties[e.Key], e.Value))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (!match) continue;
                }

                if (!string.IsNullOrEmpty(sqlFilter))
                {
                    if (!MatchesSimpleSqlFilter(room.CustomProperties, sqlFilter))
                        continue;
                }

                return room;
            }
        }

        return null;
    }

    private static bool MatchesSimpleSqlFilter(Hashtable props, string sqlFilter)
    {
        // Wave sends filters like: C0 = "Release_<perfId>" AND C1 = 0
        var clauses = sqlFilter.Split("AND", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var clause in clauses)
        {
            var parts = clause.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;
            string key = parts[0].Trim();
            string rawVal = parts[1].Trim().Trim('"', '\'');
            if (!props.ContainsKey(key)) return false;
            var actual = props[key]?.ToString() ?? string.Empty;
            if (!string.Equals(actual, rawVal, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public Hashtable GetPerformanceProperties(string performanceId)
    {
        if (string.IsNullOrEmpty(performanceId)) return new Hashtable();
        var ht = _performanceProperties.GetOrAdd(performanceId, _ => new Hashtable());
        lock (ht)
        {
            var copy = new Hashtable();
            foreach (DictionaryEntry e in ht) copy[e.Key] = e.Value;
            return copy;
        }
    }

    public void MergePerformanceProperties(string performanceId, Hashtable delta)
    {
        if (string.IsNullOrEmpty(performanceId)) return;
        var ht = _performanceProperties.GetOrAdd(performanceId, _ => new Hashtable());
        lock (ht)
        {
            foreach (DictionaryEntry e in delta)
            {
                if (e.Value is null) ht.Remove(e.Key);
                else ht[e.Key] = e.Value;
            }
        }
    }

    public List<EnetSession> GetSessionsInPerformance(string performanceId)
    {
        var result = new List<EnetSession>();
        foreach (var room in _rooms.Values)
        {
            lock (room.SyncRoot)
            {
                if (string.Equals(room.PerformanceId, performanceId, StringComparison.Ordinal))
                {
                    foreach (var a in room.Actors.Values)
                        result.Add(a.Session);
                }
            }
        }
        return result;
    }
}
