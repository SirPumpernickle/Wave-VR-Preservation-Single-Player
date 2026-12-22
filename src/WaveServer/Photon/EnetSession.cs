using System.Collections.Concurrent;
using System.Net;

namespace WaveServer.Photon;

public sealed class EnetSession : IDisposable
{
    private const int MaxFragmentPayload = 1100;

    private readonly object _sendLock = new();
    private readonly Action<IPEndPoint, byte[]> _sendRaw;
    private readonly Dictionary<byte, int> _outgoingReliableSeq = new();
    private readonly Dictionary<byte, int> _outgoingUnreliableSeq = new();
    private readonly Dictionary<byte, int> _incomingReliableSeq = new();
    private readonly Dictionary<(byte Channel, int StartSeq), FragmentBuffer> _fragments = new();

    public short PeerId { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public int Challenge { get; set; }
    public bool CrcEnabled { get; set; }
    public bool IsInitialized { get; set; }
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

    public DiffieHellmanCrypto Crypto { get; } = new();

    // Application-level session state
    public string? AppId { get; set; }
    public string? AppVersion { get; set; }
    public string? UserId { get; set; }
    public string? NickName { get; set; }
    public string? AuthToken { get; set; }
    public string? LobbyName { get; set; }
    public byte LobbyType { get; set; }
    public string? CurrentRoomName { get; set; }
    public int ActorNr { get; set; }
    public string? CurrentPerformanceId { get; set; }

    public EnetSession(short peerId, IPEndPoint remoteEndPoint, Action<IPEndPoint, byte[]> sendRaw)
    {
        PeerId = peerId;
        RemoteEndPoint = remoteEndPoint;
        _sendRaw = sendRaw;
    }

    public int NextOutgoingReliableSeq(byte channelId)
    {
        _outgoingReliableSeq.TryGetValue(channelId, out int seq);
        seq++;
        _outgoingReliableSeq[channelId] = seq;
        return seq;
    }

    public bool TryAcceptIncomingReliable(byte channelId, int seqNum)
    {
        _incomingReliableSeq.TryGetValue(channelId, out int last);
        if (seqNum <= last)
            return false;
        _incomingReliableSeq[channelId] = seqNum;
        return true;
    }

    public byte[]? AddFragment(EnetCommand cmd)
    {
        if (_incomingReliableSeq.TryGetValue(cmd.ChannelId, out int last) && cmd.StartSequenceNumber <= last)
            return null;

        var key = (cmd.ChannelId, cmd.StartSequenceNumber);
        if (!_fragments.TryGetValue(key, out var fb))
        {
            fb = new FragmentBuffer(cmd.TotalLength, cmd.FragmentCount);
            _fragments[key] = fb;
        }

        if (fb.AddPart(cmd.FragmentNumber, cmd.FragmentOffset, cmd.Payload))
        {
            _fragments.Remove(key);
            // Advance incoming reliable seq across all fragment sequence numbers
            int endSeq = cmd.StartSequenceNumber + cmd.FragmentCount - 1;
            _incomingReliableSeq.TryGetValue(cmd.ChannelId, out int prevSeq);
            if (endSeq > prevSeq) _incomingReliableSeq[cmd.ChannelId] = endSeq;
            return fb.Buffer;
        }

        return null;
    }

    public void SendCommands(params EnetCommand[] commands)
    {
        if (commands.Length == 0) return;
        lock (_sendLock)
        {
            int serverTime = Environment.TickCount;
            byte[] datagram = EnetPacketCodec.BuildDatagram(PeerId, CrcEnabled, serverTime, Challenge, commands);
            _sendRaw(RemoteEndPoint, datagram);
        }
    }

    public void SendAck(byte channelId, int reliableSeqNum, int clientSentTime)
    {
        SendCommands(EnetPacketCodec.CreateAck(channelId, reliableSeqNum, clientSentTime));
    }

    public void SendVerifyConnect(int clientConnectSeq, int clientSentTime)
    {
        lock (_sendLock)
        {
            var ack = EnetPacketCodec.CreateAck(255, clientConnectSeq, clientSentTime);
            var verify = EnetPacketCodec.CreateVerifyConnect(PeerId, NextOutgoingReliableSeq(255));
            int serverTime = Environment.TickCount;
            byte[] datagram = EnetPacketCodec.BuildDatagram(-1, CrcEnabled, serverTime, Challenge, new[] { ack, verify });
            _sendRaw(RemoteEndPoint, datagram);
        }
    }

    public void SendInitResponse()
    {
        SendReliablePayload(new byte[] { 0xF3, PhotonMsgType.InitResponse }, channelId: 0);
    }

    public void SendOperationResponse(PhotonOperationResponse response, bool isInternal = false, bool encrypt = false, byte channelId = 0)
    {
        byte[] body = Protocol16.SerializeOperationResponse(response);
        byte msgType = isInternal ? PhotonMsgType.InternalOperationResponse : PhotonMsgType.OperationResponse;
        SendPhotonMessage(msgType, body, encrypt, channelId, reliable: true);
    }

    public void SendEvent(PhotonEventData ev, bool encrypt = false, byte channelId = 0, bool reliable = true)
    {
        byte[] body = Protocol16.SerializeEventData(ev);
        SendPhotonMessage(PhotonMsgType.Event, body, encrypt, channelId, reliable);
    }

    private void SendPhotonMessage(byte msgType, byte[] body, bool encrypt, byte channelId, bool reliable)
    {
        byte[] payload;
        if (encrypt && Crypto.IsInitialized)
        {
            byte[] encrypted = Crypto.Encrypt(body, 0, body.Length);
            payload = new byte[2 + encrypted.Length];
            payload[0] = 0xF3;
            payload[1] = (byte)(msgType | 0x80);
            Buffer.BlockCopy(encrypted, 0, payload, 2, encrypted.Length);
        }
        else
        {
            payload = new byte[2 + body.Length];
            payload[0] = 0xF3;
            payload[1] = msgType;
            Buffer.BlockCopy(body, 0, payload, 2, body.Length);
        }

        if (reliable)
            SendReliablePayload(payload, channelId);
        else
            SendUnreliablePayload(payload, channelId);
    }

    public void SendReliablePayload(byte[] payload, byte channelId = 0)
    {
        lock (_sendLock)
        {
            int serverTime = Environment.TickCount;
            if (payload.Length <= MaxFragmentPayload)
            {
                var cmd = new EnetCommand
                {
                    CommandType = EnetCommandType.SendReliable,
                    ChannelId = channelId,
                    Flags = 1,
                    ReservedByte = 4,
                    Size = 12 + payload.Length,
                    ReliableSequenceNumber = NextOutgoingReliableSeq(channelId),
                    Payload = payload
                };
                byte[] datagram = EnetPacketCodec.BuildDatagram(PeerId, CrcEnabled, serverTime, Challenge, new[] { cmd });
                _sendRaw(RemoteEndPoint, datagram);
            }
            else
            {
                int fragmentCount = (payload.Length + MaxFragmentPayload - 1) / MaxFragmentPayload;
                int startSeq = _outgoingReliableSeq.TryGetValue(channelId, out int cur) ? cur + 1 : 1;

                for (int i = 0; i < fragmentCount; i++)
                {
                    int fragOffset = i * MaxFragmentPayload;
                    int fragLen = Math.Min(MaxFragmentPayload, payload.Length - fragOffset);
                    byte[] part = new byte[fragLen];
                    Buffer.BlockCopy(payload, fragOffset, part, 0, fragLen);

                    int seq = NextOutgoingReliableSeq(channelId);
                    var fragCmd = new EnetCommand
                    {
                        CommandType = EnetCommandType.SendFragment,
                        ChannelId = channelId,
                        Flags = 1,
                        ReservedByte = 4,
                        Size = 32 + fragLen,
                        ReliableSequenceNumber = seq,
                        StartSequenceNumber = startSeq,
                        FragmentCount = fragmentCount,
                        FragmentNumber = i,
                        TotalLength = payload.Length,
                        FragmentOffset = fragOffset,
                        Payload = part
                    };
                    byte[] datagram = EnetPacketCodec.BuildDatagram(PeerId, CrcEnabled, serverTime, Challenge, new[] { fragCmd });
                    _sendRaw(RemoteEndPoint, datagram);
                }
            }
        }
    }

    private void SendUnreliablePayload(byte[] payload, byte channelId)
    {
        lock (_sendLock)
        {
            _outgoingReliableSeq.TryGetValue(channelId, out int relSeq);
            _outgoingUnreliableSeq.TryGetValue(channelId, out int unrelSeq);
            unrelSeq++;
            _outgoingUnreliableSeq[channelId] = unrelSeq;

            var cmd = new EnetCommand
            {
                CommandType = EnetCommandType.SendUnreliable,
                ChannelId = channelId,
                Flags = 0,
                ReservedByte = 4,
                Size = 16 + payload.Length,
                ReliableSequenceNumber = relSeq,
                UnreliableSequenceNumber = unrelSeq,
                Payload = payload
            };
            int serverTime = Environment.TickCount;
            byte[] datagram = EnetPacketCodec.BuildDatagram(PeerId, CrcEnabled, serverTime, Challenge, new[] { cmd });
            _sendRaw(RemoteEndPoint, datagram);
        }
    }

    public void Dispose()
    {
        Crypto.Dispose();
    }

    private sealed class FragmentBuffer
    {
        public byte[] Buffer { get; }
        private readonly bool[] _received;
        private int _remaining;

        public FragmentBuffer(int totalLength, int fragmentCount)
        {
            Buffer = new byte[totalLength];
            _received = new bool[fragmentCount];
            _remaining = fragmentCount;
        }

        public bool AddPart(int fragmentNumber, int offset, byte[] data)
        {
            if (fragmentNumber < 0 || fragmentNumber >= _received.Length)
                return false;
            if (_received[fragmentNumber])
                return _remaining == 0;

            System.Buffer.BlockCopy(data, 0, Buffer, offset, data.Length);
            _received[fragmentNumber] = true;
            _remaining--;
            return _remaining == 0;
        }
    }
}
