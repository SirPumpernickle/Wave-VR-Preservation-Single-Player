using System.Buffers.Binary;

namespace WaveServer.Photon;

public sealed class EnetCommand
{
    public byte CommandType { get; set; }
    public byte ChannelId { get; set; }
    public byte Flags { get; set; }
    public byte ReservedByte { get; set; } = 4;
    public int Size { get; set; }
    public int ReliableSequenceNumber { get; set; }

    // Ack fields
    public int AckReliableSequenceNumber { get; set; }
    public int AckSentTime { get; set; }

    // Unreliable fields
    public int UnreliableSequenceNumber { get; set; }

    // Fragment fields
    public int StartSequenceNumber { get; set; }
    public int FragmentCount { get; set; }
    public int FragmentNumber { get; set; }
    public int TotalLength { get; set; }
    public int FragmentOffset { get; set; }

    public byte[] Payload { get; set; } = Array.Empty<byte>();
}

public static class EnetPacketCodec
{
    public const int UdpHeaderSize = 12;
    public const byte CrcFlag = 204;

    public static bool TryParseDatagram(
        byte[] buffer,
        int length,
        out short peerId,
        out bool crcEnabled,
        out int sentTime,
        out int challenge,
        out List<EnetCommand> commands)
    {
        peerId = -1;
        crcEnabled = false;
        sentTime = 0;
        challenge = 0;
        commands = new List<EnetCommand>();

        if (length < UdpHeaderSize)
            return false;

        int offset = 0;
        peerId = BinaryPrimitives.ReadInt16BigEndian(buffer.AsSpan(offset, 2));
        offset += 2;
        byte flags = buffer[offset++];
        byte commandCount = buffer[offset++];
        sentTime = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset, 4));
        offset += 4;
        challenge = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset, 4));
        offset += 4;

        if (flags == CrcFlag)
        {
            crcEnabled = true;
            if (length < UdpHeaderSize + 4) return false;
            uint receivedCrc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset, 4));
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset, 4), 0);
            uint computed = CalculateCrc32(buffer, length);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset, 4), receivedCrc);
            if (receivedCrc != computed)
                return false;
            offset += 4;
        }

        for (int i = 0; i < commandCount && offset + 12 <= length; i++)
        {
            var cmd = new EnetCommand
            {
                CommandType = buffer[offset++],
                ChannelId = buffer[offset++],
                Flags = buffer[offset++],
                ReservedByte = buffer[offset++],
                Size = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset, 4)),
                ReliableSequenceNumber = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 4, 4))
            };
            offset += 8;

            int headerConsumed = 12;
            switch (cmd.CommandType)
            {
                case EnetCommandType.Ack:
                    cmd.AckReliableSequenceNumber = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset, 4));
                    cmd.AckSentTime = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 4, 4));
                    offset += 8;
                    headerConsumed = 20;
                    break;
                case EnetCommandType.SendUnreliable:
                    cmd.UnreliableSequenceNumber = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset, 4));
                    offset += 4;
                    headerConsumed = 16;
                    break;
                case EnetCommandType.SendFragment:
                    cmd.StartSequenceNumber = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset, 4));
                    cmd.FragmentCount = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 4, 4));
                    cmd.FragmentNumber = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 8, 4));
                    cmd.TotalLength = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 12, 4));
                    cmd.FragmentOffset = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 16, 4));
                    offset += 20;
                    headerConsumed = 32;
                    break;
            }

            int payloadLen = cmd.Size - headerConsumed;
            if (payloadLen > 0)
            {
                if (offset + payloadLen > length) return false;
                cmd.Payload = new byte[payloadLen];
                Buffer.BlockCopy(buffer, offset, cmd.Payload, 0, payloadLen);
                offset += payloadLen;
            }

            commands.Add(cmd);
        }

        return true;
    }

    public static byte[] BuildDatagram(
        short peerId,
        bool crcEnabled,
        int serverTimeMs,
        int challenge,
        IReadOnlyList<EnetCommand> commands)
    {
        int headerLen = UdpHeaderSize + (crcEnabled ? 4 : 0);
        int totalLen = headerLen;
        foreach (var c in commands)
            totalLen += c.Size;

        byte[] datagram = new byte[totalLen];
        int offset = 0;

        BinaryPrimitives.WriteInt16BigEndian(datagram.AsSpan(offset, 2), peerId);
        offset += 2;
        datagram[offset++] = crcEnabled ? CrcFlag : (byte)0;
        datagram[offset++] = (byte)commands.Count;
        BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), serverTimeMs);
        offset += 4;
        BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), challenge);
        offset += 4;

        int crcOffset = offset;
        if (crcEnabled)
        {
            offset += 4; // zeroed placeholder
        }

        foreach (var c in commands)
        {
            datagram[offset++] = c.CommandType;
            datagram[offset++] = c.ChannelId;
            datagram[offset++] = c.Flags;
            datagram[offset++] = c.ReservedByte;
            BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.Size);
            offset += 4;
            BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.ReliableSequenceNumber);
            offset += 4;

            switch (c.CommandType)
            {
                case EnetCommandType.Ack:
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.AckReliableSequenceNumber);
                    offset += 4;
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.AckSentTime);
                    offset += 4;
                    break;
                case EnetCommandType.SendUnreliable:
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.UnreliableSequenceNumber);
                    offset += 4;
                    break;
                case EnetCommandType.SendFragment:
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.StartSequenceNumber);
                    offset += 4;
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.FragmentCount);
                    offset += 4;
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.FragmentNumber);
                    offset += 4;
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.TotalLength);
                    offset += 4;
                    BinaryPrimitives.WriteInt32BigEndian(datagram.AsSpan(offset, 4), c.FragmentOffset);
                    offset += 4;
                    break;
            }

            if (c.Payload.Length > 0)
            {
                Buffer.BlockCopy(c.Payload, 0, datagram, offset, c.Payload.Length);
                offset += c.Payload.Length;
            }
        }

        if (crcEnabled)
        {
            uint crc = CalculateCrc32(datagram, datagram.Length);
            BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(crcOffset, 4), crc);
        }

        return datagram;
    }

    public static EnetCommand CreateAck(byte channelId, int reliableSeqNum, int clientSentTime) => new()
    {
        CommandType = EnetCommandType.Ack,
        ChannelId = channelId,
        Flags = 0,
        ReservedByte = 4,
        Size = 20,
        ReliableSequenceNumber = 0,
        AckReliableSequenceNumber = reliableSeqNum,
        AckSentTime = clientSentTime
    };

    public static EnetCommand CreateVerifyConnect(short assignedPeerId, int reliableSeqNum, short mtu = 1200, byte channelCount = 2)
    {
        byte[] payload = new byte[32];
        BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(0, 2), assignedPeerId);
        BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(2, 2), mtu);
        payload[6] = 128;
        payload[11] = channelCount;
        payload[22] = 19;
        payload[23] = 136;
        payload[27] = 2;
        payload[31] = 2;

        return new EnetCommand
        {
            CommandType = EnetCommandType.VerifyConnect,
            ChannelId = 255,
            Flags = 1,
            ReservedByte = 4,
            Size = 44,
            ReliableSequenceNumber = reliableSeqNum,
            Payload = payload
        };
    }

    public static uint CalculateCrc32(byte[] data, int length)
    {
        uint crc = uint.MaxValue;
        const uint poly = 0xEDB88320u;
        for (int i = 0; i < length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ poly : (crc >> 1);
            }
        }
        return crc;
    }
}
