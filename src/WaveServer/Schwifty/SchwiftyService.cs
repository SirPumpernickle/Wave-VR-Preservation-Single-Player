using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using WaveServer.Config;
using WaveServer.Photon;

namespace WaveServer.Schwifty;

/// <summary>
/// Transport-agnostic session adapter so SchwiftyService serves both Photon-era (0.7-0.13)
/// and TonTon/Lidgren-era (0.23-0.25) clients identically.
/// </summary>
public interface ISchwiftyTransportSession
{
    string PeerKey { get; }
    string? UserId { get; set; }
    string? NickName { get; set; }
    void SendSchwiftyEnvelope(byte opCode, byte[] jsonBytes);
}

public sealed class PhotonSchwiftySessionAdapter : ISchwiftyTransportSession
{
    private const int MaxResponseChunkBytes = 15000;
    private readonly EnetSession _session;

    public PhotonSchwiftySessionAdapter(EnetSession session) => _session = session;

    public string PeerKey => $"photon:{_session.PeerId}";
    public string? UserId { get => _session.UserId; set => _session.UserId = value; }
    public string? NickName { get => _session.NickName; set => _session.NickName = value; }

    public void SendSchwiftyEnvelope(byte opCode, byte[] jsonBytes)
    {
        string msgId = Guid.NewGuid().ToString("N");
        int partCount = Math.Max(1, (jsonBytes.Length + MaxResponseChunkBytes - 1) / MaxResponseChunkBytes);

        for (int i = 0; i < partCount; i++)
        {
            int offset = i * MaxResponseChunkBytes;
            int len = Math.Min(MaxResponseChunkBytes, jsonBytes.Length - offset);
            byte[] chunk = new byte[len];
            Buffer.BlockCopy(jsonBytes, offset, chunk, 0, len);

            _session.SendOperationResponse(new PhotonOperationResponse
            {
                OperationCode = PhotonOpCode.GameServiceOperation,
                ReturnCode = PhotonReturnCode.Ok,
                Parameters = new Dictionary<byte, object?>
                {
                    [0] = msgId,
                    [1] = partCount,
                    [2] = i,
                    [3] = chunk
                }
            }, isInternal: false, encrypt: false);
        }
    }
}

public sealed class SchwiftyService
{
    private readonly ServerConfig _config;
    private readonly PersistenceStore _store;
    private readonly ShowCatalog _shows;
    private readonly KeyCatalog _keys;
    private readonly ConcurrentDictionary<(string PeerKey, int OpId), ChunkCollector> _incomingChunks = new();
    private volatile string? _lastAuthenticatedUserId;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    public SchwiftyService(ServerConfig config, PersistenceStore store, ShowCatalog shows, KeyCatalog keys)
    {
        _config = config;
        _store = store;
        _shows = shows;
        _keys = keys;
    }

    public void HandlePhotonRequest(EnetSession session, PhotonOperationRequest req)
    {
        if (!req.Parameters.TryGetValue(PhotonParamCode.SchwiftyOpId, out var opIdObj) || opIdObj is not int opId)
            return;
        if (!req.Parameters.TryGetValue(PhotonParamCode.SchwiftyOpCode, out var opCodeObj))
            return;
        byte opCodeByte = Convert.ToByte(opCodeObj);
        int partCount = req.Parameters.TryGetValue(PhotonParamCode.SchwiftyPartCount, out var pcObj) && pcObj is int pc ? pc : 1;
        int partIndex = req.Parameters.TryGetValue(PhotonParamCode.SchwiftyPartIndex, out var piObj) && piObj is int pi ? pi : 0;
        byte[] payload = req.Parameters.TryGetValue(PhotonParamCode.SchwiftyPayload, out var plObj) && plObj is byte[] b ? b : Array.Empty<byte>();

        HandleChunkedRequest(new PhotonSchwiftySessionAdapter(session), opCodeByte, opId, partCount, partIndex, payload);
    }

    public void HandleChunkedRequest(
        ISchwiftyTransportSession session,
        byte opCodeByte,
        int opId,
        int partCount,
        int partIndex,
        byte[] payload)
    {
        byte[] fullBytes;
        if (partCount <= 1)
        {
            fullBytes = payload;
        }
        else
        {
            var key = (session.PeerKey, opId);
            var collector = _incomingChunks.GetOrAdd(key, _ => new ChunkCollector(partCount));
            if (!collector.Add(partIndex, payload))
                return;
            _incomingChunks.TryRemove(key, out _);
            fullBytes = collector.Assemble();
        }

        string jsonText = Encoding.UTF8.GetString(fullBytes);
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(jsonText) ? "{}" : jsonText);
            root = doc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Schwifty] Invalid JSON for OpCode {opCodeByte}: {ex.Message}");
            SendErrorResponse(session, (SchwiftyOpCode)opCodeByte, opId, "Invalid JSON payload");
            return;
        }

        var opCode = (SchwiftyOpCode)opCodeByte;
        if (_config.VerboseLogging || opCode == SchwiftyOpCode.Authenticate || opCode == SchwiftyOpCode.GetAvailableEvents || opCode == SchwiftyOpCode.GetEventWithId)
        {
            Console.WriteLine($"[Schwifty] Peer={session.PeerKey} Op={opCode} (id={opId})");
        }

        try
        {
            Dispatch(session, opCode, opId, root);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Schwifty] Error in {opCode}: {ex}");
            SendErrorResponse(session, opCode, opId, ex.Message);
        }
    }

    private void Dispatch(ISchwiftyTransportSession session, SchwiftyOpCode opCode, int opId, JsonElement body)
    {
        switch (opCode)
        {
            case SchwiftyOpCode.Authenticate:
                HandleAuthenticate(session, opId, body);
                break;

            case SchwiftyOpCode.GetUserData:
                HandleGetUserData(session, opId, body);
                break;

            case SchwiftyOpCode.GetUserTags:
                HandleGetUserTags(session, opId, body);
                break;

            case SchwiftyOpCode.GetUserRegion:
                HandleGetUserRegion(session, opId, body);
                break;

            case SchwiftyOpCode.GetBlocks:
                SendOkResponse(session, opCode, opId, content: Array.Empty<object>(), isBatched: true, isFinalBatch: true);
                break;

            case SchwiftyOpCode.ChangeBlockStatusOfUser:
                SendOkResponse(session, opCode, opId, content: "Ok");
                break;

            case SchwiftyOpCode.RetrievePersistentNotifications:
                SendOkResponse(session, opCode, opId, content: Array.Empty<object>(), isBatched: true, isFinalBatch: true);
                break;

            case SchwiftyOpCode.GetLastReadNotificationID:
                SendOkResponse(session, opCode, opId, content: 0);
                break;

            case SchwiftyOpCode.SetLastReadNotificationID:
                SendOkResponse(session, opCode, opId, content: "Ok");
                break;

            case SchwiftyOpCode.FindCurrentlyActiveUserAgreement:
                HandleFindCurrentlyActiveUserAgreement(session, opId, body);
                break;

            case SchwiftyOpCode.SetUserAgreementAcceptance:
                SendOkResponse(session, opCode, opId, content: "Ok");
                break;

            case SchwiftyOpCode.GetWaveDescriptorById:
                HandleGetWaveDescriptorById(session, opId, body);
                break;

            case SchwiftyOpCode.GetCryptKeys:
                HandleGetCryptKeys(session, opId, body);
                break;

            case SchwiftyOpCode.LoadProfileForLoggedInPlayer:
                HandleLoadProfile(session, opId, body);
                break;

            case SchwiftyOpCode.GetOrCreateInventory:
                HandleGetOrCreateInventory(session, opId, body);
                break;

            case SchwiftyOpCode.GetInventoryAssetPaths:
                HandleGetInventoryAssetPaths(session, opId, body);
                break;

            case SchwiftyOpCode.GetAddedFriends:
                SendOkResponse(session, opCode, opId, content: Array.Empty<object>(), isBatched: true, isFinalBatch: true);
                break;

            case SchwiftyOpCode.GetActiveParties:
                SendOkResponse(session, opCode, opId, content: Array.Empty<object>(), isBatched: true, isFinalBatch: true);
                break;

            case SchwiftyOpCode.GetAvailableEvents:
                HandleGetAvailableEvents(session, opId);
                break;

            case SchwiftyOpCode.GetEventWithId:
                HandleGetEventWithId(session, opId, body);
                break;

            case SchwiftyOpCode.GetEventByPerformanceID:
                HandleGetEventByPerformanceId(session, opId, body);
                break;

            case SchwiftyOpCode.CreateEvent:
                HandleCreateEvent(session, opId, body);
                break;

            case SchwiftyOpCode.GetRoomState:
                HandleGetRoomState(session, opId, body);
                break;

            case SchwiftyOpCode.SetRoomAccessLevel:
                HandleSetRoomAccessLevel(session, opId, body);
                break;

            case SchwiftyOpCode.UpdatePartyStatus:
                HandleUpdatePartyStatus(session, opId, body);
                break;

            case SchwiftyOpCode.HasAddedPartyPoint:
                SendOkResponse(session, opCode, opId, content: false);
                break;

            case SchwiftyOpCode.SetPointStatusForParty:
                SendOkResponse(session, opCode, opId, content: GetBool(body, "addPartyPoint"));
                break;

            case SchwiftyOpCode.UpdateUserDisplayNameInDatabase:
                HandleUpdateDisplayName(session, opId, body);
                break;

            case SchwiftyOpCode.UpdateProfileExperience:
                HandleUpdateProfileExperience(session, opId, body);
                break;

            case SchwiftyOpCode.UpdateProfileEquippedItems:
                HandleUpdateProfileEquippedItems(session, opId, body);
                break;

            case SchwiftyOpCode.UpdateProfileSamples:
                HandleUpdateProfileSamples(session, opId, body);
                break;

            case SchwiftyOpCode.UpdateProfileTotemValues:
                HandleUpdateProfileTotemValues(session, opId, body);
                break;

            case SchwiftyOpCode.MarkObjectiveAsCompleted:
                HandleMarkObjectiveCompleted(session, opId, body);
                break;

            case SchwiftyOpCode.AddMoneyForDeveloper:
            case SchwiftyOpCode.AddMoneyFromLoot:
                HandleAddMoney(session, opCode, opId, body);
                break;

            case SchwiftyOpCode.AddItem:
            case SchwiftyOpCode.AddItemForPurchase:
                HandleAddItem(session, opCode, opId, body);
                break;

            case SchwiftyOpCode.UpdateItem:
            case SchwiftyOpCode.UpdateItemForPurchase:
                HandleUpdateItem(session, opCode, opId, body);
                break;

            case SchwiftyOpCode.RemoveItem:
                HandleRemoveItem(session, opId, body);
                break;

            case SchwiftyOpCode.LoadDocumentDataOrSetRoomProject:
                if (HasProperty(body, "roomID") || HasProperty(body, "projectID"))
                    HandleSetRoomProject(session, opId, body);
                else
                    HandleLoadDocumentData(session, opId, body);
                break;

            case SchwiftyOpCode.SaveDocumentDataOrCreateUserAgreement:
                if (HasProperty(body, "agreementId") || HasProperty(body, "version"))
                    SendOkResponse(session, opCode, opId, content: "Ok");
                else
                    HandleSaveDocumentData(session, opId, body);
                break;

            case SchwiftyOpCode.QueryDocumentHashOrHasAcceptedAgreement:
                if (HasProperty(body, "agreementId"))
                    SendOkResponse(session, opCode, opId, content: new Dictionary<string, object?> { ["hasAcceptedLatest"] = true });
                else
                    HandleQueryDocumentHash(session, opId, body);
                break;

            case SchwiftyOpCode.SetUserState:
                // TonTonClientPeerGameServerState reads response.content as bool (SetAllowNotificationsForUser)
                SendOkResponse(session, opCode, opId, content: true);
                break;

            case SchwiftyOpCode.RecordShowAttendance:
            case SchwiftyOpCode.DocumentTrackPlayed:
            case SchwiftyOpCode.UpdateNotificationReadId:
            case SchwiftyOpCode.AddFriend:
            case SchwiftyOpCode.BecomeFriends:
            case SchwiftyOpCode.DeleteFriend:
            case SchwiftyOpCode.AddPlatformFriends:
            case SchwiftyOpCode.GrantRewardsForSocialChallenge:
            case SchwiftyOpCode.CreateNotification:
            case SchwiftyOpCode.RegisterClient:
            case SchwiftyOpCode.UpdateUserStatus:
            case SchwiftyOpCode.ServerShutdownSignal:
                SendOkResponse(session, opCode, opId, content: "Ok");
                break;

            default:
                Console.WriteLine($"[Schwifty] Unknown OpCode {opCode} - returning generic Ok");
                SendOkResponse(session, opCode, opId, content: "Ok");
                break;
        }
    }

    private void HandleAuthenticate(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string username = GetString(body, "username", "WavePlayer");
        string password = GetString(body, "password", "local");
        string platformId = GetString(body, "platformId", "STEAM");
        string platformUserId = GetString(body, "platformUserId", password);
        string build = GetString(body, "build", "");

        var user = _store.GetOrCreateUser(platformId, string.IsNullOrEmpty(platformUserId) ? password : platformUserId, username);
        session.UserId = user.UserId;
        session.NickName = user.UserName;
        _lastAuthenticatedUserId = user.UserId;

        Console.WriteLine($"[Schwifty] Authenticated '{user.UserName}' (userId={user.UserId}, platform={platformId}, build={build})");

        string blockbusterUri = $"http://{_config.AdvertisedAddress}:{_config.BlockbusterPort}/v1";

        var content = new Dictionary<string, object?>
        {
            ["status"] = "Ok",
            ["userID"] = user.UserId,
            ["serverTime"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            ["countryCode"] = _config.DefaultCountryCode,
            ["services"] = new[]
            {
                new Dictionary<string, string>
                {
                    ["name"] = "blockbuster",
                    ["uri"] = blockbusterUri
                }
            }
        };

        SendOkResponse(session, SchwiftyOpCode.Authenticate, opId, content);
    }

    private void HandleGetUserRegion(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string overrideCc = GetString(body, "overrideCountryCode", "");
        string cc = !string.IsNullOrWhiteSpace(overrideCc) ? overrideCc : _config.DefaultCountryCode;
        SendOkResponse(session, SchwiftyOpCode.GetUserRegion, opId, new Dictionary<string, object?>
        {
            ["countryCode"] = cc
        });
    }

    private void HandleFindCurrentlyActiveUserAgreement(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string agreementId = GetString(body, "agreementId", "eula");
        SendOkResponse(session, SchwiftyOpCode.FindCurrentlyActiveUserAgreement, opId, new Dictionary<string, object?>
        {
            ["agreementId"] = agreementId,
            ["version"] = "1.0",
            ["data"] = "Local offline preservation mode.",
            ["effectiveAt"] = "2018-01-01T00:00:00.000Z"
        });
    }

    private void HandleGetWaveDescriptorById(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string descriptorId = GetString(body, "descriptorId", "local");
        SendOkResponse(session, SchwiftyOpCode.GetWaveDescriptorById, opId, new Dictionary<string, object?>
        {
            ["name"] = descriptorId,
            ["assetBundleUri"] = $"http://{_config.AdvertisedAddress}:{_config.BlockbusterPort}/v1/bundles/{Uri.EscapeDataString(descriptorId)}"
        });
    }

    private void HandleGetUserData(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        var results = new List<Dictionary<string, object?>>();
        if (body.TryGetProperty("userIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in arr.EnumerateArray())
            {
                string uid = elem.GetString() ?? string.Empty;
                var user = _store.GetUser(uid);
                results.Add(new Dictionary<string, object?>
                {
                    ["id"] = uid,
                    ["userName"] = user?.UserName ?? session.NickName ?? "WavePlayer",
                    ["banLevel"] = user?.BanLevel ?? 0,
                    ["gameId"] = string.Empty
                });
            }
        }
        SendOkResponse(session, SchwiftyOpCode.GetUserData, opId, results);
    }

    private void HandleGetUserTags(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "userId", session.UserId ?? "");
        var user = _store.GetUser(uid);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_config.DefaultUserTags is not null)
        {
            foreach (var t in _config.DefaultUserTags)
                if (!string.IsNullOrWhiteSpace(t)) tags.Add(t);
        }
        if (user?.Tags is not null)
        {
            foreach (var t in user.Tags)
                if (!string.IsNullOrWhiteSpace(t)) tags.Add(t);
        }
        if (_config.SoloTrips)
            tags.Add("SoloTrips");
        else
            tags.Remove("SoloTrips");
        SendOkResponse(session, SchwiftyOpCode.GetUserTags, opId, tags.ToArray());
    }

    private void HandleGetCryptKeys(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        var requested = new List<string>();
        if (body.TryGetProperty("nicknames", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                var n = el.GetString();
                if (!string.IsNullOrWhiteSpace(n)) requested.Add(n);
            }
        }
        var found = _keys.GetKeysForNicknames(requested);
        SendOkResponse(session, SchwiftyOpCode.GetCryptKeys, opId, content: found, isBatched: false);
    }

    private void HandleLoadProfile(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        var user = _store.GetUser(uid);
        var profile = user?.Profile ?? new StoredProfile { Money = _config.StartingMoney };

        var content = new Dictionary<string, object?>
        {
            ["experience"] = profile.Experience,
            ["totemValues"] = profile.TotemValues,
            ["money"] = profile.Money,
            ["completedObjectives"] = profile.CompletedObjectives,
            ["equippedItemIds"] = profile.EquippedItemIds,
            ["isSpecialPlayer"] = profile.IsSpecialPlayer,
            ["streamingBanLevel"] = 0
        };

        SendOkResponse(session, SchwiftyOpCode.LoadProfileForLoggedInPlayer, opId, content);
    }

    private void HandleGetOrCreateInventory(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        var user = _store.GetUser(uid);
        var items = user?.Inventory ?? new List<StoredItem>();
        SendOkResponse(session, SchwiftyOpCode.GetOrCreateInventory, opId, items, isBatched: true, isFinalBatch: true);
    }

    private void HandleGetInventoryAssetPaths(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string ownerId = GetString(body, "inventoryOwnerId", session.UserId ?? "");
        var user = _store.GetUser(ownerId);
        var paths = user?.Inventory.Select(i => i.InfoId).ToArray() ?? Array.Empty<string>();
        SendOkResponse(session, SchwiftyOpCode.GetInventoryAssetPaths, opId, paths);
    }

    private string? ResolveWaveUserId(ISchwiftyTransportSession session)
    {
        if (!string.IsNullOrEmpty(session.UserId) && _store.GetUser(session.UserId) is not null)
            return session.UserId;
        return _lastAuthenticatedUserId ?? session.UserId;
    }

    private void HandleGetAvailableEvents(ISchwiftyTransportSession session, int opId)
    {
        string? waveUserId = ResolveWaveUserId(session);
        var events = _shows.GetAll()
            .Select(s => ShowCatalog.ToSchwiftyEventJson(s, forEntryStart: false, currentUserId: waveUserId))
            .ToList();
        SendOkResponse(session, SchwiftyOpCode.GetAvailableEvents, opId, events, isBatched: true, isFinalBatch: true);
    }

    private void HandleGetEventWithId(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string eventId = GetString(body, "eventId", "");
        var show = _shows.FindByIdOrPerformanceId(eventId);
        if (show is null)
        {
            show = new ShowDefinition
            {
                Id = eventId.Length >= ShowCatalog.MinimumEventIdLength ? eventId : $"5a00000000000000{Guid.NewGuid():N}"[..24],
                SceneName = eventId,
                DisplayName = eventId,
                DurationMinutes = 60
            };
        }
        SendOkResponse(session, SchwiftyOpCode.GetEventWithId, opId, ShowCatalog.ToSchwiftyEventJson(show, forEntryStart: true, currentUserId: ResolveWaveUserId(session)));
    }

    private void HandleGetEventByPerformanceId(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string perfId = GetString(body, "performanceID", "");
        var show = _shows.FindByIdOrPerformanceId(perfId);
        if (show is null)
        {
            show = new ShowDefinition
            {
                Id = perfId.Length >= ShowCatalog.MinimumEventIdLength ? perfId : $"5a00000000000000{Guid.NewGuid():N}"[..24],
                SceneName = "HomeCave",
                DisplayName = perfId,
                DurationMinutes = 60
            };
        }
        SendOkResponse(session, SchwiftyOpCode.GetEventByPerformanceID, opId, ShowCatalog.ToSchwiftyEventJson(show, forEntryStart: true, currentUserId: ResolveWaveUserId(session)));
    }

    private void HandleCreateEvent(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        var show = new ShowDefinition
        {
            Id = Guid.NewGuid().ToString("N")[..24],
            OverridePerformanceId = GetString(body, "overridePerformanceId", ""),
            SceneName = GetString(body, "sceneName", "HomeCave"),
            DisplayName = GetString(body, "displayName", "Custom Show"),
            Description = GetString(body, "description", ""),
            Footnotes = GetString(body, "footnotes", ""),
            PerformerAssetBundle = GetString(body, "performerAssetBundle", ""),
            Featured = GetBool(body, "featured"),
            Priority = GetInt(body, "priority")
        };
        _shows.AddCustomShow(show);
        SendOkResponse(session, SchwiftyOpCode.CreateEvent, opId, show.Id);
    }

    private void HandleGetRoomState(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string roomId = GetString(body, "roomId", "");
        var state = _store.GetOrCreateRoomState(roomId);

        // Ensure Home Cave rooms always have a valid WaveMaker project ready for returning users
        // (whose client already completed WM_TutorialFinished and loads directly from RoomState.ProjectID).
        if (!string.IsNullOrEmpty(roomId) &&
            _store.GetUser(roomId) is not null &&
            (string.IsNullOrEmpty(state.ProjectId) ||
             _store.GetProject(state.ProjectId) is null ||
             _store.GetScenesForProject(state.ProjectId).Count == 0))
        {
            var proj = _store.EnsureUserHasDefaultProject(roomId);
            _store.MutateRoomState(roomId, s => s.ProjectId = proj.Id);
            state = _store.GetOrCreateRoomState(roomId);
        }

        var content = new Dictionary<string, object?>
        {
            ["roomId"] = roomId,
            ["partyId"] = state.PartyId,
            ["roomAccessType"] = state.RoomAccessType,
            ["projectID"] = state.ProjectId ?? string.Empty
        };
        SendOkResponse(session, SchwiftyOpCode.GetRoomState, opId, content);
    }

    private void HandleSetRoomProject(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string roomId = GetString(body, "roomID", GetString(body, "roomId", ""));
        string projectId = GetString(body, "projectID", GetString(body, "projectId", ""));
        _store.MutateRoomState(roomId, s => s.ProjectId = projectId);
        SendOkResponse(session, SchwiftyOpCode.LoadDocumentDataOrSetRoomProject, opId, projectId);
    }

    private void HandleSetRoomAccessLevel(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string roomId = GetString(body, "roomID", "");
        string level = GetString(body, "accessLevel", "Public");
        _store.MutateRoomState(roomId, s => s.RoomAccessType = level);
        SendOkResponse(session, SchwiftyOpCode.SetRoomAccessLevel, opId, level);
    }

    private void HandleUpdatePartyStatus(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string roomId = GetString(body, "roomId", "");
        bool isPartying = GetBool(body, "isPartying");
        string partyId = isPartying ? Guid.NewGuid().ToString() : string.Empty;
        _store.MutateRoomState(roomId, s => s.PartyId = partyId);
        SendOkResponse(session, SchwiftyOpCode.UpdatePartyStatus, opId, partyId);
    }

    private void HandleUpdateDisplayName(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        string newName = GetString(body, "displayName", "WavePlayer");
        _store.MutateUser(uid, u => u.UserName = newName);
        session.NickName = newName;
        SendOkResponse(session, SchwiftyOpCode.UpdateUserDisplayNameInDatabase, opId, newName);
    }

    private void HandleUpdateProfileExperience(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        if (body.TryGetProperty("profileDeltas", out var deltas) && deltas.TryGetProperty("experience", out _))
        {
            int val = GetInt(deltas, "experience");
            _store.MutateUser(uid, u => u.Profile.Experience = val);
        }
        SendOkResponse(session, SchwiftyOpCode.UpdateProfileExperience, opId, "Ok");
    }

    private void HandleUpdateProfileEquippedItems(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        if (body.TryGetProperty("profileDeltas", out var deltas) && deltas.TryGetProperty("equippedItemIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var ids = arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList();
            _store.MutateUser(uid, u => u.Profile.EquippedItemIds = ids);
        }
        SendOkResponse(session, SchwiftyOpCode.UpdateProfileEquippedItems, opId, "Ok");
    }

    private void HandleUpdateProfileSamples(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        if (body.TryGetProperty("profileDeltas", out var deltas) && deltas.TryGetProperty("deltaMoney", out _))
        {
            int delta = GetInt(deltas, "deltaMoney");
            _store.MutateUser(uid, u => u.Profile.Money += delta);
        }
        SendOkResponse(session, SchwiftyOpCode.UpdateProfileSamples, opId, "Ok");
    }

    private void HandleUpdateProfileTotemValues(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        if (body.TryGetProperty("profileDeltas", out var deltas) && deltas.TryGetProperty("totemValues", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var vals = arr.EnumerateArray().Select(GetFloatElement).ToArray();
            _store.MutateUser(uid, u => u.Profile.TotemValues = vals);
        }
        SendOkResponse(session, SchwiftyOpCode.UpdateProfileTotemValues, opId, "Ok");
    }

    private void HandleMarkObjectiveCompleted(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        if (body.TryGetProperty("profileDeltas", out var deltas) && deltas.TryGetProperty("objectiveComplete", out _))
        {
            int objId = GetInt(deltas, "objectiveComplete");
            _store.MutateUser(uid, u =>
            {
                if (!u.Profile.CompletedObjectives.Contains(objId))
                    u.Profile.CompletedObjectives.Add(objId);
            });
        }
        SendOkResponse(session, SchwiftyOpCode.MarkObjectiveAsCompleted, opId, "Ok");
    }

    private void HandleAddMoney(ISchwiftyTransportSession session, SchwiftyOpCode opCode, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        int delta = opCode == SchwiftyOpCode.AddMoneyForDeveloper ? GetInt(body, "deltaMoney") : GetInt(body, "quantity");
        _store.MutateUser(uid, u => u.Profile.Money += delta);
        SendOkResponse(session, opCode, opId, "Ok");
    }

    private void HandleAddItem(ISchwiftyTransportSession session, SchwiftyOpCode opCode, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        int cost = opCode == SchwiftyOpCode.AddItemForPurchase ? GetInt(body, "cost") : 0;
        if (body.TryGetProperty("itemData", out var itemEl))
        {
            var item = new StoredItem
            {
                Id = GetString(itemEl, "ID", Guid.NewGuid().ToString()),
                InfoId = GetString(itemEl, "InfoID", ""),
                Quantity = GetInt(itemEl, "Quantity", 1),
                Slot = GetInt(itemEl, "Slot", 0)
            };
            _store.MutateUser(uid, u =>
            {
                u.Inventory.RemoveAll(x => x.Id == item.Id);
                u.Inventory.Add(item);
                if (cost > 0) u.Profile.Money = Math.Max(0, u.Profile.Money - cost);
            });
        }
        SendOkResponse(session, opCode, opId, "Ok");
    }

    private void HandleUpdateItem(ISchwiftyTransportSession session, SchwiftyOpCode opCode, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        int cost = opCode == SchwiftyOpCode.UpdateItemForPurchase ? GetInt(body, "cost") : 0;
        if (body.TryGetProperty("itemData", out var itemEl))
        {
            string id = GetString(itemEl, "ID", "");
            int qty = GetInt(itemEl, "Quantity", 1);
            int slot = GetInt(itemEl, "Slot", 0);
            _store.MutateUser(uid, u =>
            {
                var existing = u.Inventory.FirstOrDefault(x => x.Id == id);
                if (existing is not null)
                {
                    existing.Quantity = qty;
                    existing.Slot = slot;
                }
                if (cost > 0) u.Profile.Money = Math.Max(0, u.Profile.Money - cost);
            });
        }
        SendOkResponse(session, opCode, opId, "Ok");
    }

    private void HandleRemoveItem(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "requestingId", session.UserId ?? "");
        string itemId = GetString(body, "itemId", "");
        _store.MutateUser(uid, u => u.Inventory.RemoveAll(x => x.Id == itemId));
        SendOkResponse(session, SchwiftyOpCode.RemoveItem, opId, "Ok");
    }

    private void HandleQueryDocumentHash(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "userID", session.UserId ?? "");
        string path = GetString(body, "virtualPath", "");
        var doc = _store.LoadDocument(uid, path);
        SendOkResponse(session, SchwiftyOpCode.QueryDocumentHashOrHasAcceptedAgreement, opId, doc?.EncodedHash ?? string.Empty);
    }

    private void HandleLoadDocumentData(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "userID", session.UserId ?? "");
        string path = GetString(body, "virtualPath", "");
        var doc = _store.LoadDocument(uid, path);
        if (doc is not null && !string.IsNullOrEmpty(doc.Data))
        {
            SendOkResponse(session, SchwiftyOpCode.LoadDocumentDataOrSetRoomProject, opId, doc.Data, isBatched: true, isFinalBatch: false);
        }
        SendOkResponse(session, SchwiftyOpCode.LoadDocumentDataOrSetRoomProject, opId, string.Empty, isBatched: true, isFinalBatch: true);
    }

    private void HandleSaveDocumentData(ISchwiftyTransportSession session, int opId, JsonElement body)
    {
        string uid = GetString(body, "userID", session.UserId ?? "");
        string hash = GetString(body, "encodedHash", "");
        string path = GetString(body, "virtualPath", "");
        string data = GetString(body, "data", "");
        _store.SaveDocument(uid, path, hash, data);
        SendOkResponse(session, SchwiftyOpCode.SaveDocumentDataOrCreateUserAgreement, opId, "Ok");
    }

    private static void SendOkResponse(ISchwiftyTransportSession session, SchwiftyOpCode opCode, int opId, object? content, bool isBatched = false, bool isFinalBatch = true)
    {
        var envelope = new Dictionary<string, object?>
        {
            ["operationCode"] = (int)opCode,
            ["operationID"] = opId,
            ["resultCode"] = 200,
            ["response"] = new Dictionary<string, object?> { ["content"] = content }
        };
        if (isBatched)
        {
            envelope["isBatched"] = true;
            envelope["isFinalBatch"] = isFinalBatch;
        }
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOptions));
        session.SendSchwiftyEnvelope((byte)opCode, jsonBytes);
    }

    private static void SendErrorResponse(ISchwiftyTransportSession session, SchwiftyOpCode opCode, int opId, string error)
    {
        var envelope = new Dictionary<string, object?>
        {
            ["operationCode"] = (int)opCode,
            ["operationID"] = opId,
            ["resultCode"] = 500,
            ["response"] = new Dictionary<string, object?> { ["content"] = error }
        };
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOptions));
        session.SendSchwiftyEnvelope((byte)opCode, jsonBytes);
    }

    private static bool HasProperty(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out _);

    private static string GetString(JsonElement el, string prop, string fallback = "")
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? fallback;
        return fallback;
    }

    private static float GetFloatElement(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out float f)) return f;
        if (v.ValueKind == JsonValueKind.String && float.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float sf)) return sf;
        return 0f;
    }

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int si)) return si;
        }
        return fallback;
    }

    private static bool GetBool(JsonElement el, string prop, bool fallback = false)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out bool b)) return b;
        }
        return fallback;
    }

    private sealed class ChunkCollector
    {
        private readonly byte[]?[] _parts;
        private int _received;

        public ChunkCollector(int totalParts)
        {
            _parts = new byte[Math.Max(1, totalParts)][];
        }

        public bool Add(int index, byte[] data)
        {
            lock (_parts)
            {
                if (index < 0 || index >= _parts.Length) return false;
                if (_parts[index] is null) _received++;
                _parts[index] = data;
                return _received >= _parts.Length;
            }
        }

        public byte[] Assemble()
        {
            lock (_parts)
            {
                int total = _parts.Sum(p => p?.Length ?? 0);
                byte[] res = new byte[total];
                int pos = 0;
                foreach (var p in _parts)
                {
                    if (p is null) continue;
                    Buffer.BlockCopy(p, 0, res, pos, p.Length);
                    pos += p.Length;
                }
                return res;
            }
        }
    }
}
