using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WaveServer.Photon;

public interface IPhotonMessageHandler
{
    void OnOperationRequest(EnetSession session, PhotonOperationRequest request, bool wasEncrypted);
    void OnSessionDisconnected(EnetSession session);
}

public sealed class PhotonUdpServer : IDisposable
{
    private readonly string _name;
    private readonly IPEndPoint _listenEndPoint;
    private readonly IPhotonMessageHandler _handler;
    private readonly bool _verbose;
    private readonly ConcurrentDictionary<IPEndPoint, EnetSession> _sessions = new();
    private UdpClient? _udp;
    private int _nextPeerId = 1;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private bool _disposed;

    public IEnumerable<EnetSession> Sessions => _sessions.Values;
    public int Port => ((IPEndPoint?)_udp?.Client.LocalEndPoint)?.Port ?? _listenEndPoint.Port;

    public PhotonUdpServer(string name, IPAddress bindAddress, int port, IPhotonMessageHandler handler, bool verbose = false)
    {
        _name = name;
        _listenEndPoint = new IPEndPoint(bindAddress, port);
        _handler = handler;
        _verbose = verbose;
    }

    public void Start()
    {
        _udp = new UdpClient(_listenEndPoint);
        // Disable Windows SIO_UDP_CONNRESET (ICMP port unreachable throwing SocketException on UDP receive)
        if (OperatingSystem.IsWindows())
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            _udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null);
        }

        _cts = new CancellationTokenSource();
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        Console.WriteLine($"[{_name}] Listening on UDP {_listenEndPoint.Address}:{Port}");
    }

    private void SendRaw(IPEndPoint remote, byte[] data)
    {
        try
        {
            _udp?.Send(data, data.Length, remote);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // Peer closed or server shutting down
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udp!.ReceiveAsync(ct);
                ProcessDatagram(result.RemoteEndPoint, result.Buffer);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_name}] UDP receive error: {ex.Message}");
            }
        }
    }

    private void ProcessDatagram(IPEndPoint remote, byte[] data)
    {
        if (!EnetPacketCodec.TryParseDatagram(data, data.Length, out short peerId, out bool crcEnabled, out int sentTime, out int challenge, out var commands))
        {
            return;
        }

        foreach (var cmd in commands)
        {
            if (cmd.CommandType == EnetCommandType.Connect)
            {
                if (_sessions.TryRemove(remote, out var oldSession))
                {
                    _handler.OnSessionDisconnected(oldSession);
                    oldSession.Dispose();
                }

                short newPeerId = (short)(Interlocked.Increment(ref _nextPeerId) & 0x7FFF);
                if (newPeerId == 0) newPeerId = 1;
                var newSession = new EnetSession(newPeerId, remote, SendRaw)
                {
                    Challenge = challenge,
                    CrcEnabled = crcEnabled
                };
                _sessions[remote] = newSession;
                if (_verbose) Console.WriteLine($"[{_name}] Connect from {remote} -> PeerId={newPeerId}");
                newSession.SendVerifyConnect(cmd.ReliableSequenceNumber, sentTime);
                continue;
            }

            if (!_sessions.TryGetValue(remote, out var session))
                continue;

            session.LastActivityUtc = DateTime.UtcNow;

            switch (cmd.CommandType)
            {
                case EnetCommandType.Ack:
                    break;

                case EnetCommandType.Ping:
                case EnetCommandType.ServerTime:
                    session.SendAck(cmd.ChannelId, cmd.ReliableSequenceNumber, sentTime);
                    break;

                case EnetCommandType.Disconnect:
                    if ((cmd.Flags & 1) != 0)
                        session.SendAck(cmd.ChannelId, cmd.ReliableSequenceNumber, sentTime);
                    if (_sessions.TryRemove(remote, out var removed))
                    {
                        if (_verbose) Console.WriteLine($"[{_name}] Disconnect from {remote} (PeerId={removed.PeerId})");
                        _handler.OnSessionDisconnected(removed);
                        removed.Dispose();
                    }
                    break;

                case EnetCommandType.SendReliable:
                    session.SendAck(cmd.ChannelId, cmd.ReliableSequenceNumber, sentTime);
                    if (session.TryAcceptIncomingReliable(cmd.ChannelId, cmd.ReliableSequenceNumber))
                    {
                        HandlePhotonPayload(session, cmd.Payload);
                    }
                    break;

                case EnetCommandType.SendUnreliable:
                    HandlePhotonPayload(session, cmd.Payload);
                    break;

                case EnetCommandType.SendFragment:
                    session.SendAck(cmd.ChannelId, cmd.ReliableSequenceNumber, sentTime);
                    byte[]? fullPayload = session.AddFragment(cmd);
                    if (fullPayload is not null)
                    {
                        HandlePhotonPayload(session, fullPayload);
                    }
                    break;
            }
        }
    }

    private void HandlePhotonPayload(EnetSession session, byte[] payload)
    {
        if (payload.Length < 2) return;
        if (payload[0] != 0xF3 && payload[0] != 0xFD) return;

        byte msgType = (byte)(payload[1] & 0x7F);
        bool isEncrypted = (payload[1] & 0x80) != 0;

        if (msgType == PhotonMsgType.Init)
        {
            if (payload.Length >= 41)
            {
                session.AppId = Encoding.ASCII.GetString(payload, 9, 32).TrimEnd('\0');
            }
            session.IsInitialized = true;
            if (_verbose) Console.WriteLine($"[{_name}] Init PeerId={session.PeerId} AppId={session.AppId}");
            session.SendInitResponse();
            return;
        }

        ReadOnlySpan<byte> bodySpan;
        if (isEncrypted)
        {
            if (!session.Crypto.IsInitialized)
            {
                Console.WriteLine($"[{_name}] Received encrypted message before DH handshake on PeerId={session.PeerId}");
                return;
            }
            byte[] decrypted = session.Crypto.Decrypt(payload, 2, payload.Length - 2);
            bodySpan = decrypted;
        }
        else
        {
            bodySpan = payload.AsSpan(2);
        }

        if (msgType == PhotonMsgType.InternalOperationRequest)
        {
            var req = Protocol16.DeserializeOperationRequest(bodySpan);
            HandleInternalOperation(session, req);
            return;
        }

        if (msgType == PhotonMsgType.OperationRequest)
        {
            var req = Protocol16.DeserializeOperationRequest(bodySpan);
            try
            {
                _handler.OnOperationRequest(session, req, isEncrypted);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_name}] Error handling OpCode {req.OperationCode}: {ex}");
                session.SendOperationResponse(new PhotonOperationResponse
                {
                    OperationCode = req.OperationCode,
                    ReturnCode = PhotonReturnCode.InvalidOperation,
                    DebugMessage = ex.Message
                });
            }
        }
    }

    private void HandleInternalOperation(EnetSession session, PhotonOperationRequest req)
    {
        if (req.OperationCode == PhotonInternalOpCode.InitEncryption)
        {
            if (req.Parameters.TryGetValue(PhotonInternalOpCode.ClientKeyParam, out var keyObj) && keyObj is byte[] clientKey)
            {
                session.Crypto.DeriveSharedKey(clientKey);
                if (_verbose) Console.WriteLine($"[{_name}] DH Encryption established for PeerId={session.PeerId}");
                session.SendOperationResponse(new PhotonOperationResponse
                {
                    OperationCode = PhotonInternalOpCode.InitEncryption,
                    ReturnCode = PhotonReturnCode.Ok,
                    Parameters = new Dictionary<byte, object?>
                    {
                        [PhotonInternalOpCode.ServerKeyParam] = session.Crypto.PublicKeyBytes
                    }
                }, isInternal: true, encrypt: false);
            }
            else
            {
                session.SendOperationResponse(new PhotonOperationResponse
                {
                    OperationCode = PhotonInternalOpCode.InitEncryption,
                    ReturnCode = PhotonReturnCode.InvalidOperation,
                    DebugMessage = "Missing client public key"
                }, isInternal: true, encrypt: false);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        try { _udp?.Dispose(); } catch { }
        try { _receiveTask?.Wait(500); } catch { }
        foreach (var s in _sessions.Values) s.Dispose();
        _sessions.Clear();
        try { _cts?.Dispose(); } catch { }
    }
}
