using System.Buffers.Binary;
using System.Collections;
using System.Text;

namespace WaveServer.Photon;

public sealed record PhotonCustomData(byte Code, byte[] Payload);
public sealed record PhotonTypedDictionary(byte KeyTypeCode, byte ValueTypeCode, List<(object Key, object? Value)> Entries);

public sealed class PhotonOperationRequest
{
    public byte OperationCode { get; set; }
    public Dictionary<byte, object?> Parameters { get; set; } = new();
}

public sealed class PhotonOperationResponse
{
    public byte OperationCode { get; set; }
    public short ReturnCode { get; set; }
    public string? DebugMessage { get; set; }
    public Dictionary<byte, object?> Parameters { get; set; } = new();
}

public sealed class PhotonEventData
{
    public byte Code { get; set; }
    public Dictionary<byte, object?> Parameters { get; set; } = new();
}

/// <summary>
/// Clean-room GpBinaryV16 serializer/deserializer compatible with Photon 3/4 clients.
/// </summary>
public static class Protocol16
{
    private const byte TypeUnknown = 0;
    private const byte TypeNull = 42;
    private const byte TypeDictionary = 68;
    private const byte TypeStringArray = 97;
    private const byte TypeByte = 98;
    private const byte TypeCustom = 99;
    private const byte TypeDouble = 100;
    private const byte TypeEventData = 101;
    private const byte TypeFloat = 102;
    private const byte TypeHashtable = 104;
    private const byte TypeInteger = 105;
    private const byte TypeShort = 107;
    private const byte TypeLong = 108;
    private const byte TypeIntegerArray = 110;
    private const byte TypeBoolean = 111;
    private const byte TypeOperationResponse = 112;
    private const byte TypeOperationRequest = 113;
    private const byte TypeString = 115;
    private const byte TypeByteArray = 120;
    private const byte TypeArray = 121;
    private const byte TypeObjectArray = 122;

    public static PhotonOperationRequest DeserializeOperationRequest(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        byte opCode = ReadByte(data, ref offset);
        var parameters = ReadParameterTable(data, ref offset);
        return new PhotonOperationRequest { OperationCode = opCode, Parameters = parameters };
    }

    public static byte[] SerializeOperationResponse(PhotonOperationResponse resp)
    {
        using var ms = new MemoryStream(256);
        ms.WriteByte(resp.OperationCode);
        WriteInt16(ms, resp.ReturnCode);
        if (string.IsNullOrEmpty(resp.DebugMessage))
        {
            ms.WriteByte(TypeNull);
        }
        else
        {
            ms.WriteByte(TypeString);
            WriteStringPayload(ms, resp.DebugMessage);
        }
        WriteParameterTable(ms, resp.Parameters);
        return ms.ToArray();
    }

    public static byte[] SerializeEventData(PhotonEventData ev)
    {
        using var ms = new MemoryStream(256);
        ms.WriteByte(ev.Code);
        WriteParameterTable(ms, ev.Parameters);
        return ms.ToArray();
    }

    private static Dictionary<byte, object?> ReadParameterTable(ReadOnlySpan<byte> data, ref int offset)
    {
        short count = ReadInt16(data, ref offset);
        var dict = new Dictionary<byte, object?>(count);
        for (int i = 0; i < count; i++)
        {
            byte key = ReadByte(data, ref offset);
            byte typeCode = ReadByte(data, ref offset);
            dict[key] = ReadValue(data, ref offset, typeCode);
        }
        return dict;
    }

    private static void WriteParameterTable(Stream s, Dictionary<byte, object?>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            WriteInt16(s, 0);
            return;
        }
        WriteInt16(s, (short)parameters.Count);
        foreach (var kv in parameters)
        {
            s.WriteByte(kv.Key);
            WriteTypedValue(s, kv.Value);
        }
    }

    private static object? ReadValue(ReadOnlySpan<byte> data, ref int offset, byte typeCode)
    {
        return typeCode switch
        {
            TypeNull or TypeUnknown => null,
            TypeBoolean => ReadByte(data, ref offset) != 0,
            TypeByte => ReadByte(data, ref offset),
            TypeShort => ReadInt16(data, ref offset),
            TypeInteger => ReadInt32(data, ref offset),
            TypeLong => ReadInt64(data, ref offset),
            TypeFloat => ReadSingle(data, ref offset),
            TypeDouble => ReadDouble(data, ref offset),
            TypeString => ReadStringPayload(data, ref offset),
            TypeByteArray => ReadByteArray(data, ref offset),
            TypeIntegerArray => ReadInt32Array(data, ref offset),
            TypeStringArray => ReadStringArray(data, ref offset),
            TypeObjectArray => ReadObjectArray(data, ref offset),
            TypeArray => ReadTypedArray(data, ref offset),
            TypeHashtable => ReadHashtable(data, ref offset),
            TypeDictionary => ReadDictionary(data, ref offset),
            TypeCustom => ReadCustom(data, ref offset),
            _ => throw new InvalidDataException($"Unsupported Protocol16 type code: {typeCode}")
        };
    }

    private static void WriteTypedValue(Stream s, object? value)
    {
        if (value is null)
        {
            s.WriteByte(TypeNull);
            return;
        }

        switch (value)
        {
            case bool b:
                s.WriteByte(TypeBoolean);
                s.WriteByte(b ? (byte)1 : (byte)0);
                break;
            case byte by:
                s.WriteByte(TypeByte);
                s.WriteByte(by);
                break;
            case short sh:
                s.WriteByte(TypeShort);
                WriteInt16(s, sh);
                break;
            case int i:
                s.WriteByte(TypeInteger);
                WriteInt32(s, i);
                break;
            case long l:
                s.WriteByte(TypeLong);
                WriteInt64(s, l);
                break;
            case float f:
                s.WriteByte(TypeFloat);
                WriteSingle(s, f);
                break;
            case double d:
                s.WriteByte(TypeDouble);
                WriteDouble(s, d);
                break;
            case string str:
                s.WriteByte(TypeString);
                WriteStringPayload(s, str);
                break;
            case byte[] bytes:
                s.WriteByte(TypeByteArray);
                WriteInt32(s, bytes.Length);
                s.Write(bytes);
                break;
            case int[] ints:
                s.WriteByte(TypeIntegerArray);
                WriteInt32(s, ints.Length);
                foreach (var n in ints) WriteInt32(s, n);
                break;
            case string[] strs:
                s.WriteByte(TypeStringArray);
                WriteInt16(s, (short)strs.Length);
                foreach (var str in strs) WriteStringPayload(s, str ?? string.Empty);
                break;
            case object?[] objs:
                s.WriteByte(TypeObjectArray);
                WriteInt16(s, (short)objs.Length);
                foreach (var obj in objs) WriteTypedValue(s, obj);
                break;
            case PhotonCustomData custom:
                s.WriteByte(TypeCustom);
                s.WriteByte(custom.Code);
                WriteInt16(s, (short)custom.Payload.Length);
                s.Write(custom.Payload);
                break;
            case PhotonTypedDictionary typedDict:
                s.WriteByte(TypeDictionary);
                WriteTypedDictionaryPayload(s, typedDict);
                break;
            case Hashtable ht:
                s.WriteByte(TypeHashtable);
                WriteHashtablePayload(s, ht);
                break;
            case Dictionary<object, object?> objDict:
                s.WriteByte(TypeHashtable);
                WriteHashtablePayload(s, objDict);
                break;
            case IDictionary dict:
                s.WriteByte(TypeDictionary);
                WriteDictionaryPayload(s, dict);
                break;
            case Array arr:
                s.WriteByte(TypeArray);
                WriteTypedArrayPayload(s, arr);
                break;
            default:
                throw new NotSupportedException($"Unsupported Protocol16 value type: {value.GetType()}");
        }
    }

    private static void WriteRawValue(Stream s, object? value, byte typeCode)
    {
        switch (typeCode)
        {
            case TypeNull or TypeUnknown:
                WriteTypedValue(s, value);
                break;
            case TypeBoolean:
                s.WriteByte((bool)value! ? (byte)1 : (byte)0);
                break;
            case TypeByte:
                s.WriteByte((byte)value!);
                break;
            case TypeShort:
                WriteInt16(s, (short)value!);
                break;
            case TypeInteger:
                WriteInt32(s, (int)value!);
                break;
            case TypeLong:
                WriteInt64(s, (long)value!);
                break;
            case TypeFloat:
                WriteSingle(s, (float)value!);
                break;
            case TypeDouble:
                WriteDouble(s, (double)value!);
                break;
            case TypeString:
                WriteStringPayload(s, (string?)value ?? string.Empty);
                break;
            case TypeByteArray:
                var ba = (byte[])value!;
                WriteInt32(s, ba.Length);
                s.Write(ba);
                break;
            case TypeIntegerArray:
                var ia = (int[])value!;
                WriteInt32(s, ia.Length);
                foreach (var n in ia) WriteInt32(s, n);
                break;
            case TypeStringArray:
                var sa = (string[])value!;
                WriteInt16(s, (short)sa.Length);
                foreach (var str in sa) WriteStringPayload(s, str ?? string.Empty);
                break;
            case TypeObjectArray:
                var oa = (object?[])value!;
                WriteInt16(s, (short)oa.Length);
                foreach (var obj in oa) WriteTypedValue(s, obj);
                break;
            case TypeHashtable:
                if (value is Hashtable ht) WriteHashtablePayload(s, ht);
                else WriteHashtablePayload(s, (Dictionary<object, object?>)value!);
                break;
            case TypeDictionary:
                if (value is PhotonTypedDictionary ptd) WriteTypedDictionaryPayload(s, ptd);
                else WriteDictionaryPayload(s, (IDictionary)value!);
                break;
            case TypeArray:
                WriteTypedArrayPayload(s, (Array)value!);
                break;
            default:
                throw new NotSupportedException($"Unsupported raw Protocol16 type code: {typeCode}");
        }
    }

    private static byte GetTypeCodeForDotNetType(Type type)
    {
        if (type == typeof(bool)) return TypeBoolean;
        if (type == typeof(byte)) return TypeByte;
        if (type == typeof(short)) return TypeShort;
        if (type == typeof(int)) return TypeInteger;
        if (type == typeof(long)) return TypeLong;
        if (type == typeof(float)) return TypeFloat;
        if (type == typeof(double)) return TypeDouble;
        if (type == typeof(string)) return TypeString;
        if (type == typeof(byte[])) return TypeByteArray;
        if (type == typeof(int[])) return TypeIntegerArray;
        if (type == typeof(string[])) return TypeStringArray;
        if (type == typeof(object[])) return TypeObjectArray;
        if (type == typeof(Hashtable) || type == typeof(Dictionary<object, object?>)) return TypeHashtable;
        if (type == typeof(PhotonCustomData)) return TypeCustom;
        if (type == typeof(PhotonTypedDictionary)) return TypeDictionary;
        if (type.IsArray) return TypeArray;
        if (typeof(IDictionary).IsAssignableFrom(type)) return TypeDictionary;
        return TypeUnknown;
    }

    private static void WriteTypedArrayPayload(Stream s, Array arr)
    {
        WriteInt16(s, (short)arr.Length);
        var elemType = arr.GetType().GetElementType()!;
        byte elemCode = GetTypeCodeForDotNetType(elemType);
        s.WriteByte(elemCode);

        if (elemCode == TypeCustom)
        {
            byte customCode = arr.Length > 0 && arr.GetValue(0) is PhotonCustomData first ? first.Code : (byte)0;
            s.WriteByte(customCode);
            for (int i = 0; i < arr.Length; i++)
            {
                var cd = (PhotonCustomData)arr.GetValue(i)!;
                WriteInt16(s, (short)cd.Payload.Length);
                s.Write(cd.Payload);
            }
            return;
        }

        if (elemCode == TypeDictionary)
        {
            if (arr is PhotonTypedDictionary[] ptdArr)
            {
                byte kt = ptdArr.Length > 0 ? ptdArr[0].KeyTypeCode : TypeUnknown;
                byte vt = ptdArr.Length > 0 ? ptdArr[0].ValueTypeCode : TypeUnknown;
                s.WriteByte(kt);
                s.WriteByte(vt);
                foreach (var item in ptdArr)
                    WriteTypedDictionaryEntries(s, item, kt, vt);
                return;
            }
            var args = elemType.IsGenericType ? elemType.GetGenericArguments() : Array.Empty<Type>();
            byte kt2 = args.Length == 2 ? GetTypeCodeForDotNetType(args[0]) : TypeUnknown;
            byte vt2 = args.Length == 2 ? GetTypeCodeForDotNetType(args[1]) : TypeUnknown;
            s.WriteByte(kt2);
            s.WriteByte(vt2);
            for (int i = 0; i < arr.Length; i++)
            {
                WriteDictionaryEntries(s, (IDictionary)arr.GetValue(i)!, kt2, vt2);
            }
            return;
        }

        for (int i = 0; i < arr.Length; i++)
        {
            WriteRawValue(s, arr.GetValue(i), elemCode);
        }
    }

    private static void WriteHashtablePayload(Stream s, Hashtable ht)
    {
        WriteInt16(s, (short)ht.Count);
        foreach (DictionaryEntry entry in ht)
        {
            WriteTypedValue(s, entry.Key);
            WriteTypedValue(s, entry.Value);
        }
    }

    private static void WriteHashtablePayload(Stream s, Dictionary<object, object?> dict)
    {
        WriteInt16(s, (short)dict.Count);
        foreach (var kv in dict)
        {
            WriteTypedValue(s, kv.Key);
            WriteTypedValue(s, kv.Value);
        }
    }

    private static void WriteDictionaryPayload(Stream s, IDictionary dict)
    {
        var type = dict.GetType();
        byte keyCode = TypeUnknown;
        byte valCode = TypeUnknown;
        if (type.IsGenericType)
        {
            var args = type.GetGenericArguments();
            if (args.Length == 2)
            {
                keyCode = GetTypeCodeForDotNetType(args[0]);
                valCode = GetTypeCodeForDotNetType(args[1]);
                if (args[0] == typeof(object)) keyCode = TypeUnknown;
                if (args[1] == typeof(object)) valCode = TypeUnknown;
            }
        }
        s.WriteByte(keyCode);
        s.WriteByte(valCode);
        WriteDictionaryEntries(s, dict, keyCode, valCode);
    }

    private static void WriteDictionaryEntries(Stream s, IDictionary dict, byte keyCode, byte valCode)
    {
        WriteInt16(s, (short)dict.Count);
        foreach (DictionaryEntry entry in dict)
        {
            if (keyCode == TypeUnknown) WriteTypedValue(s, entry.Key);
            else WriteRawValue(s, entry.Key, keyCode);

            if (valCode == TypeUnknown) WriteTypedValue(s, entry.Value);
            else WriteRawValue(s, entry.Value, valCode);
        }
    }

    private static Hashtable ReadHashtable(ReadOnlySpan<byte> data, ref int offset)
    {
        short count = ReadInt16(data, ref offset);
        var ht = new Hashtable(count);
        for (int i = 0; i < count; i++)
        {
            byte kt = ReadByte(data, ref offset);
            object? key = ReadValue(data, ref offset, kt);
            byte vt = ReadByte(data, ref offset);
            object? val = ReadValue(data, ref offset, vt);
            if (key is not null) ht[key] = val;
        }
        return ht;
    }

    private static void WriteTypedDictionaryPayload(Stream s, PhotonTypedDictionary dict)
    {
        s.WriteByte(dict.KeyTypeCode);
        s.WriteByte(dict.ValueTypeCode);
        WriteTypedDictionaryEntries(s, dict, dict.KeyTypeCode, dict.ValueTypeCode);
    }

    private static void WriteTypedDictionaryEntries(Stream s, PhotonTypedDictionary dict, byte keyCode, byte valCode)
    {
        WriteInt16(s, (short)dict.Entries.Count);
        foreach (var (key, val) in dict.Entries)
        {
            if (keyCode == TypeUnknown) WriteTypedValue(s, key);
            else WriteRawValue(s, key, keyCode);

            if (valCode == TypeUnknown) WriteTypedValue(s, val);
            else WriteRawValue(s, val, valCode);
        }
    }

    private static PhotonTypedDictionary ReadDictionary(ReadOnlySpan<byte> data, ref int offset)
    {
        byte kt = ReadByte(data, ref offset);
        byte vt = ReadByte(data, ref offset);
        return ReadDictionaryEntries(data, ref offset, kt, vt);
    }

    private static PhotonTypedDictionary ReadDictionaryEntries(ReadOnlySpan<byte> data, ref int offset, byte kt, byte vt)
    {
        short count = ReadInt16(data, ref offset);
        var entries = new List<(object Key, object? Value)>(count);
        for (int i = 0; i < count; i++)
        {
            byte entryKt = kt == TypeUnknown ? ReadByte(data, ref offset) : kt;
            object? key = ReadValue(data, ref offset, entryKt);
            byte entryVt = vt == TypeUnknown ? ReadByte(data, ref offset) : vt;
            object? val = ReadValue(data, ref offset, entryVt);
            if (key is not null) entries.Add((key, val));
        }
        return new PhotonTypedDictionary(kt, vt, entries);
    }

    private static PhotonCustomData ReadCustom(ReadOnlySpan<byte> data, ref int offset)
    {
        byte code = ReadByte(data, ref offset);
        short len = ReadInt16(data, ref offset);
        byte[] payload = data.Slice(offset, len).ToArray();
        offset += len;
        return new PhotonCustomData(code, payload);
    }

    private static object ReadTypedArray(ReadOnlySpan<byte> data, ref int offset)
    {
        short len = ReadInt16(data, ref offset);
        byte elemCode = ReadByte(data, ref offset);

        if (elemCode == TypeArray)
        {
            var arr = new object[len];
            for (int i = 0; i < len; i++) arr[i] = ReadTypedArray(data, ref offset);
            return arr;
        }

        if (elemCode == TypeCustom)
        {
            byte customCode = ReadByte(data, ref offset);
            var arr = new PhotonCustomData[len];
            for (int i = 0; i < len; i++)
            {
                short itemLen = ReadInt16(data, ref offset);
                byte[] payload = data.Slice(offset, itemLen).ToArray();
                offset += itemLen;
                arr[i] = new PhotonCustomData(customCode, payload);
            }
            return arr;
        }

        if (elemCode == TypeDictionary)
        {
            byte kt = ReadByte(data, ref offset);
            byte vt = ReadByte(data, ref offset);
            var arr = new PhotonTypedDictionary[len];
            for (int i = 0; i < len; i++)
                arr[i] = ReadDictionaryEntries(data, ref offset, kt, vt);
            return arr;
        }

        if (elemCode == TypeByteArray)
        {
            var arr = new byte[len][];
            for (int i = 0; i < len; i++) arr[i] = ReadByteArray(data, ref offset);
            return arr;
        }

        Type clrElemType = elemCode switch
        {
            TypeBoolean => typeof(bool),
            TypeByte => typeof(byte),
            TypeShort => typeof(short),
            TypeInteger => typeof(int),
            TypeLong => typeof(long),
            TypeFloat => typeof(float),
            TypeDouble => typeof(double),
            TypeString => typeof(string),
            TypeHashtable => typeof(Hashtable),
            TypeIntegerArray => typeof(int[]),
            TypeStringArray => typeof(string[]),
            TypeObjectArray => typeof(object[]),
            _ => typeof(object)
        };

        var typedArr = Array.CreateInstance(clrElemType, len);
        for (int i = 0; i < len; i++)
        {
            typedArr.SetValue(ReadValue(data, ref offset, elemCode), i);
        }
        return typedArr;
    }

    private static byte[] ReadByteArray(ReadOnlySpan<byte> data, ref int offset)
    {
        int len = ReadInt32(data, ref offset);
        byte[] result = data.Slice(offset, len).ToArray();
        offset += len;
        return result;
    }

    private static int[] ReadInt32Array(ReadOnlySpan<byte> data, ref int offset)
    {
        int len = ReadInt32(data, ref offset);
        var arr = new int[len];
        for (int i = 0; i < len; i++) arr[i] = ReadInt32(data, ref offset);
        return arr;
    }

    private static string[] ReadStringArray(ReadOnlySpan<byte> data, ref int offset)
    {
        short len = ReadInt16(data, ref offset);
        var arr = new string[len];
        for (int i = 0; i < len; i++) arr[i] = ReadStringPayload(data, ref offset);
        return arr;
    }

    private static object?[] ReadObjectArray(ReadOnlySpan<byte> data, ref int offset)
    {
        short len = ReadInt16(data, ref offset);
        var arr = new object?[len];
        for (int i = 0; i < len; i++)
        {
            byte tc = ReadByte(data, ref offset);
            arr[i] = ReadValue(data, ref offset, tc);
        }
        return arr;
    }

    private static string ReadStringPayload(ReadOnlySpan<byte> data, ref int offset)
    {
        short len = ReadInt16(data, ref offset);
        if (len <= 0) return string.Empty;
        string s = Encoding.UTF8.GetString(data.Slice(offset, len));
        offset += len;
        return s;
    }

    private static void WriteStringPayload(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt16(s, (short)bytes.Length);
        s.Write(bytes);
    }

    private static byte ReadByte(ReadOnlySpan<byte> d, ref int o) => d[o++];

    private static short ReadInt16(ReadOnlySpan<byte> d, ref int o)
    {
        short v = BinaryPrimitives.ReadInt16BigEndian(d.Slice(o, 2));
        o += 2;
        return v;
    }

    private static int ReadInt32(ReadOnlySpan<byte> d, ref int o)
    {
        int v = BinaryPrimitives.ReadInt32BigEndian(d.Slice(o, 4));
        o += 4;
        return v;
    }

    private static long ReadInt64(ReadOnlySpan<byte> d, ref int o)
    {
        long v = BinaryPrimitives.ReadInt64BigEndian(d.Slice(o, 8));
        o += 8;
        return v;
    }

    private static float ReadSingle(ReadOnlySpan<byte> d, ref int o)
    {
        float v = BinaryPrimitives.ReadSingleBigEndian(d.Slice(o, 4));
        o += 4;
        return v;
    }

    private static double ReadDouble(ReadOnlySpan<byte> d, ref int o)
    {
        double v = BinaryPrimitives.ReadDoubleBigEndian(d.Slice(o, 8));
        o += 8;
        return v;
    }

    private static void WriteInt16(Stream s, short v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt32(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt64(Stream s, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteSingle(Stream s, float v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(b, v);
        s.Write(b);
    }

    private static void WriteDouble(Stream s, double v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(b, v);
        s.Write(b);
    }
}
