using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using Lidgren.Network;
using MessagePack;
using MessagePack.Formatters;
using SerializerFoundation;

namespace WaveServer.TonTon;

/// <summary>
/// Preserves raw MessagePack values (specifically TWNet Typeless ext 100 such as string[] / enums
/// and custom Unity extension types) verbatim across deserialize/re-serialize without requiring
/// client-only Unity/Mono assemblies on the server.
/// </summary>
public sealed class RawMessagePackValue
{
    public byte[] Bytes { get; }

    public RawMessagePackValue(byte[] bytes)
    {
        Bytes = bytes;
    }

    public static RawMessagePackValue FromExtension(sbyte typeCode, byte[] data)
    {
        byte[] buf;
        int len = data.Length;
        if (len <= 0xFF)
        {
            buf = new byte[3 + len];
            buf[0] = 0xC7; // ext 8
            buf[1] = (byte)len;
            buf[2] = unchecked((byte)typeCode);
            Buffer.BlockCopy(data, 0, buf, 3, len);
        }
        else if (len <= 0xFFFF)
        {
            buf = new byte[4 + len];
            buf[0] = 0xC8; // ext 16
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), (ushort)len);
            buf[3] = unchecked((byte)typeCode);
            Buffer.BlockCopy(data, 0, buf, 4, len);
        }
        else
        {
            buf = new byte[6 + len];
            buf[0] = 0xC9; // ext 32
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(1, 4), (uint)len);
            buf[5] = unchecked((byte)typeCode);
            Buffer.BlockCopy(data, 0, buf, 6, len);
        }
        return new RawMessagePackValue(buf);
    }

    public sbyte? TryGetExtensionTypeCode()
    {
        if (Bytes.Length < 2) return null;
        return Bytes[0] switch
        {
            0xD4 or 0xD5 or 0xD6 or 0xD7 or 0xD8 => unchecked((sbyte)Bytes[1]),
            0xC7 when Bytes.Length >= 3 => unchecked((sbyte)Bytes[2]),
            0xC8 when Bytes.Length >= 4 => unchecked((sbyte)Bytes[3]),
            0xC9 when Bytes.Length >= 6 => unchecked((sbyte)Bytes[5]),
            _ => null
        };
    }
}

public sealed class TonTonObjectFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, object?>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    private readonly PrimitiveObjectFormatter<TWriteBuffer, TReadBuffer> _primitive = new();

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        _primitive.Initialize(resolver);
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, object? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }

        if (value is RawMessagePackValue raw)
        {
            buffer.WriteRaw(raw.Bytes);
            return;
        }

        if (value is IDictionary dict)
        {
            state.Enter();
            buffer.WriteMapHeader(dict.Count);
            foreach (DictionaryEntry entry in dict)
            {
                Serialize(ref buffer, ref state, entry.Key);
                Serialize(ref buffer, ref state, entry.Value);
            }
            state.Exit();
            return;
        }

        if (value is byte[] bytes)
        {
            buffer.WriteBinary((ReadOnlySpan<byte>)bytes);
            return;
        }

        if (value is ICollection collection)
        {
            state.Enter();
            buffer.WriteArrayHeader(collection.Count);
            foreach (object? item in collection)
            {
                Serialize(ref buffer, ref state, item);
            }
            state.Exit();
            return;
        }

        _primitive.Serialize(ref buffer, ref state, value);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref object? value)
    {
        if (!buffer.TryPeek(out byte code))
            throw new MessagePackSerializationException("Truncated MessagePack data reading TonTon object.");

        // Capture any MessagePack extension (ext8/16/32 or fixext1/2/4/8/16) verbatim!
        // TWNet encodes string[], enums, and Unity structs as ext 100 (Typeless) or custom ext codes.
        if (code is 199 or 200 or 201 or 212 or 213 or 214 or 215 or 216)
        {
            value = new RawMessagePackValue(buffer.ReadRaw());
            return;
        }

        _primitive.Deserialize(ref buffer, ref state, ref value);
    }
}

public sealed class TonTonObjectFormatterFactory : MessagePackFormatterFactory
{
    public static readonly TonTonObjectFormatterFactory Instance = new();

    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        if (type == typeof(object))
            return new TonTonObjectFormatter<TWriteBuffer, TReadBuffer>();
        return null;
    }

    public override object? CreateFormatter(Type writeBufferType, Type readBufferType, Type valueType)
    {
        return null;
    }
}

public readonly struct IncomingTonTonFrame
{
    public TonTonOpCode AttachmentOpCode { get; init; }
    public byte[]? AttachmentRawWithHeader { get; init; }
    public ReadOnlyMemory<byte> AttachmentBody { get; init; }
    public TonTonOpCode PayloadOpCode { get; init; }
    public ReadOnlyMemory<byte> PayloadBody { get; init; }
}

/// <summary>
/// Clean-room encoder/decoder for TWNet's Lidgren wire framing:
///   [uint16 messageCount]
///   For each message:
///     [uint32 totalLength]
///     [attachment: 0x00 | (byte opCode, uint32 len, byte[len])]
///     [payload:    0x00 | (byte opCode, uint32 len, byte[len])]
/// </summary>
public static class TonTonFraming
{
    public static readonly MessagePackSerializerOptions SerializerOptions =
        new(new MessagePackFormatterFactory[] { TonTonObjectFormatterFactory.Instance, MessagePackFormatterFactory.Default });

    public static List<IncomingTonTonFrame> ReadFrames(NetIncomingMessage msg)
    {
        var frames = new List<IncomingTonTonFrame>();
        if (msg.Data is null || msg.LengthBytes < 2)
            return frames;

        ushort count = msg.ReadUInt16();
        for (ushort i = 0; i < count; i++)
        {
            if (msg.LengthBytes - (msg.Position / 8) < 4)
                break;

            int totalLen = (int)msg.ReadUInt32();
            int startByte = (int)(msg.Position / 8);
            if (totalLen <= 0 || startByte + totalLen > msg.LengthBytes)
                break;

            var span = new ReadOnlySpan<byte>(msg.Data, startByte, totalLen);
            msg.Position = (startByte + totalLen) * 8;

            if (TryParseSingleFrame(span, out var frame))
                frames.Add(frame);
        }

        return frames;
    }

    private static bool TryParseSingleFrame(ReadOnlySpan<byte> buf, out IncomingTonTonFrame frame)
    {
        frame = default;
        if (buf.Length < 2) return false;

        int pos = 0;
        byte attOp = buf[pos];
        byte[]? attRawWithHeader = null;
        byte[] attBody = Array.Empty<byte>();

        if (attOp == 0)
        {
            pos += 1;
        }
        else
        {
            if (pos + 5 > buf.Length) return false;
            int attLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(pos + 1, 4));
            if (attLen < 0 || pos + 5 + attLen > buf.Length) return false;
            attRawWithHeader = buf.Slice(pos, 5 + attLen).ToArray();
            attBody = buf.Slice(pos + 5, attLen).ToArray();
            pos += 5 + attLen;
        }

        if (pos >= buf.Length) return false;
        byte payOp = buf[pos];
        byte[] payBody = Array.Empty<byte>();
        if (payOp == 0)
        {
            pos += 1;
        }
        else
        {
            if (pos + 5 > buf.Length) return false;
            int payLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(pos + 1, 4));
            if (payLen < 0 || pos + 5 + payLen > buf.Length) return false;
            payBody = buf.Slice(pos + 5, payLen).ToArray();
        }

        frame = new IncomingTonTonFrame
        {
            AttachmentOpCode = (TonTonOpCode)attOp,
            AttachmentRawWithHeader = attRawWithHeader,
            AttachmentBody = attBody,
            PayloadOpCode = (TonTonOpCode)payOp,
            PayloadBody = payBody
        };
        return true;
    }

    public static T Deserialize<T>(ReadOnlyMemory<byte> body)
    {
        return MessagePackSerializer.Deserialize<T>(body.Span, SerializerOptions);
    }

    public static byte[] EncodePart<T>(TonTonOpCode opCode, T payload)
    {
        byte[] body = MessagePackSerializer.Serialize(payload, SerializerOptions);
        byte[] part = new byte[5 + body.Length];
        part[0] = (byte)opCode;
        BinaryPrimitives.WriteUInt32LittleEndian(part.AsSpan(1, 4), (uint)body.Length);
        Buffer.BlockCopy(body, 0, part, 5, body.Length);
        return part;
    }

    public static void SendPayload<T>(
        NetServer server,
        NetConnection conn,
        TonTonOpCode payloadOp,
        T payload,
        NetDeliveryMethod delivery = NetDeliveryMethod.ReliableOrdered,
        int channel = 0)
    {
        byte[] payloadBytes = EncodePart(payloadOp, payload);
        var outMsg = server.CreateMessage(2 + 4 + 1 + payloadBytes.Length);
        outMsg.Write((ushort)1);
        outMsg.Write((uint)(1 + payloadBytes.Length));
        outMsg.Write((byte)0); // No attachment
        outMsg.Write(payloadBytes);
        server.SendMessage(outMsg, conn, delivery, channel);
    }

    public static void SendWithRawAttachment<T>(
        NetServer server,
        NetConnection conn,
        byte[] attachmentRawWithHeader,
        TonTonOpCode payloadOp,
        T payload,
        NetDeliveryMethod delivery = NetDeliveryMethod.ReliableOrdered,
        int channel = 0)
    {
        byte[] payloadBytes = EncodePart(payloadOp, payload);
        var outMsg = server.CreateMessage(2 + 4 + attachmentRawWithHeader.Length + payloadBytes.Length);
        outMsg.Write((ushort)1);
        outMsg.Write((uint)(attachmentRawWithHeader.Length + payloadBytes.Length));
        outMsg.Write(attachmentRawWithHeader);
        outMsg.Write(payloadBytes);
        server.SendMessage(outMsg, conn, delivery, channel);
    }
}
