using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WaveServer.Poly;

/// <summary>
/// Unpacks binary glTF 2.0 (.glb) files or data-URI embedded .gltf files into
/// external-URI glTF 2.0 assets (.gltf JSON + buffer.bin + image_N.png/jpg)
/// compatible with Google Poly Toolkit's ImportGltf loader (which requires external file URIs).
/// </summary>
public static class GlbUnpacker
{
    private const uint GlbMagic = 0x46546C67;       // "glTF"
    private const uint ChunkTypeJson = 0x4E4F534A;  // "JSON"
    private const uint ChunkTypeBin = 0x004E4942;   // "BIN\0"

    public sealed class UnpackedGltf
    {
        public string RootFileName { get; set; } = "model.gltf";
        public byte[] RootBytes { get; set; } = Array.Empty<byte>();
        public Dictionary<string, (byte[] Bytes, string ContentType)> Resources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int EstimatedTriangleCount { get; set; }
    }

    public static UnpackedGltf UnpackGlb(byte[] glbBytes, string baseName = "model")
    {
        if (glbBytes.Length < 12)
            throw new InvalidDataException("GLB file is too small.");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.AsSpan(0, 4));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.AsSpan(4, 4));
        if (magic != GlbMagic)
            throw new InvalidDataException("Invalid GLB magic header.");
        if (version != 2)
            throw new InvalidDataException($"Unsupported GLB version {version} (expected 2).");

        string? jsonText = null;
        byte[]? binChunk = null;

        int offset = 12;
        while (offset + 8 <= glbBytes.Length)
        {
            uint chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.AsSpan(offset, 4));
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.AsSpan(offset + 4, 4));
            offset += 8;

            if (offset + chunkLength > glbBytes.Length)
                throw new InvalidDataException("Truncated GLB chunk.");

            if (chunkType == ChunkTypeJson && jsonText is null)
            {
                jsonText = Encoding.UTF8.GetString(glbBytes, offset, (int)chunkLength).TrimEnd('\0', ' ');
            }
            else if (chunkType == ChunkTypeBin && binChunk is null)
            {
                binChunk = new byte[chunkLength];
                Buffer.BlockCopy(glbBytes, offset, binChunk, 0, (int)chunkLength);
            }

            offset += (int)chunkLength;
        }

        if (string.IsNullOrWhiteSpace(jsonText))
            throw new InvalidDataException("GLB does not contain a JSON chunk.");

        return NormalizeGltfJson(jsonText, binChunk, baseName);
    }

    public static UnpackedGltf NormalizeGltfJson(string gltfJson, byte[]? embeddedBinChunk, string baseName = "model")
    {
        var root = JsonNode.Parse(gltfJson)?.AsObject()
            ?? throw new InvalidDataException("Invalid glTF JSON root.");

        var result = new UnpackedGltf
        {
            RootFileName = $"{SanitizeFileName(baseName)}.gltf"
        };

        var buffers = root["buffers"] as JsonArray;
        var bufferDataList = new List<byte[]?>();

        if (buffers is not null)
        {
            for (int i = 0; i < buffers.Count; i++)
            {
                var bufObj = buffers[i] as JsonObject;
                if (bufObj is null)
                {
                    bufferDataList.Add(null);
                    continue;
                }

                string? uri = bufObj["uri"]?.GetValue<string>();
                if (string.IsNullOrEmpty(uri))
                {
                    // Embedded GLB BIN chunk
                    if (i == 0 && embeddedBinChunk is not null)
                    {
                        string binName = "buffer.bin";
                        bufObj["uri"] = binName;
                        result.Resources[binName] = (embeddedBinChunk, "application/octet-stream");
                        bufferDataList.Add(embeddedBinChunk);
                    }
                    else
                    {
                        bufferDataList.Add(null);
                    }
                }
                else if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryDecodeDataUri(uri, out byte[] decoded, out _))
                    {
                        string binName = i == 0 ? "buffer.bin" : $"buffer_{i}.bin";
                        bufObj["uri"] = binName;
                        result.Resources[binName] = (decoded, "application/octet-stream");
                        bufferDataList.Add(decoded);
                    }
                    else
                    {
                        bufferDataList.Add(null);
                    }
                }
                else
                {
                    bufferDataList.Add(null);
                }
            }
        }

        // Poly Toolkit's Gltf2Image only supports external relative URIs (not bufferView or data: URIs).
        var bufferViews = root["bufferViews"] as JsonArray;
        if (root["images"] is JsonArray images)
        {
            for (int i = 0; i < images.Count; i++)
            {
                if (images[i] is not JsonObject imgObj) continue;

                string? uri = imgObj["uri"]?.GetValue<string>();
                string mime = imgObj["mimeType"]?.GetValue<string>() ?? "image/png";

                if (!string.IsNullOrEmpty(uri) && uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryDecodeDataUri(uri, out byte[] imgBytes, out string? dataMime))
                    {
                        mime = dataMime ?? mime;
                        string ext = MimeToExtension(mime);
                        string imgName = $"image_{i}{ext}";
                        imgObj["uri"] = imgName;
                        imgObj.Remove("bufferView");
                        result.Resources[imgName] = (imgBytes, mime);
                    }
                }
                else if (string.IsNullOrEmpty(uri) && imgObj["bufferView"] is JsonValue bvVal && bufferViews is not null)
                {
                    int bvIndex = bvVal.GetValue<int>();
                    if (bvIndex >= 0 && bvIndex < bufferViews.Count && bufferViews[bvIndex] is JsonObject bvObj)
                    {
                        int bufIdx = bvObj["buffer"]?.GetValue<int>() ?? 0;
                        int byteOffset = bvObj["byteOffset"]?.GetValue<int>() ?? 0;
                        int byteLength = bvObj["byteLength"]?.GetValue<int>() ?? 0;

                        if (bufIdx >= 0 && bufIdx < bufferDataList.Count && bufferDataList[bufIdx] is byte[] srcBuf
                            && byteOffset >= 0 && byteLength > 0 && byteOffset + byteLength <= srcBuf.Length)
                        {
                            byte[] imgBytes = new byte[byteLength];
                            Buffer.BlockCopy(srcBuf, byteOffset, imgBytes, 0, byteLength);
                            string ext = MimeToExtension(mime);
                            string imgName = $"image_{i}{ext}";
                            imgObj["uri"] = imgName;
                            imgObj.Remove("bufferView");
                            result.Resources[imgName] = (imgBytes, mime);
                        }
                    }
                }
            }
        }

        // Google Poly Toolkit's 2018 glTF2 deserializer types `extras` as Dictionary<string, string>.
        // Any nested object/array/number inside `extras` (such as Blender/FBX `materials[0].extras.fromFBX`)
        // causes Newtonsoft.Json.JsonReaderException during ImportGltf.DeserializeGltfRoot.
        SanitizeExtrasForPolyToolkit(root);

        result.EstimatedTriangleCount = EstimateTriangleCount(root);
        result.RootBytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        return result;
    }

    /// <summary>
    /// Recursively removes non-string values inside glTF `extras` objects so Poly Toolkit's
    /// Dictionary&lt;string, string&gt; deserializer never throws JsonReaderException.
    /// </summary>
    public static void SanitizeExtrasForPolyToolkit(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj.TryGetPropertyValue("extras", out var extrasNode))
            {
                if (extrasNode is JsonObject extrasObj)
                {
                    var keysToRemove = new List<string>();
                    foreach (var kv in extrasObj)
                    {
                        if (kv.Value is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String)
                            keysToRemove.Add(kv.Key);
                    }
                    foreach (var k in keysToRemove)
                        extrasObj.Remove(k);
                    if (extrasObj.Count == 0)
                        obj.Remove("extras");
                }
                else
                {
                    obj.Remove("extras");
                }
            }

            foreach (var kv in obj)
            {
                if (kv.Key != "extras")
                    SanitizeExtrasForPolyToolkit(kv.Value);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                SanitizeExtrasForPolyToolkit(item);
        }
    }

    public static int EstimateTriangleCount(JsonObject root)
    {
        try
        {
            var accessors = root["accessors"] as JsonArray;
            var meshes = root["meshes"] as JsonArray;
            if (accessors is null || meshes is null) return 100;

            int tris = 0;
            foreach (var meshNode in meshes)
            {
                if (meshNode?["primitives"] is not JsonArray prims) continue;
                foreach (var prim in prims)
                {
                    if (prim is not JsonObject primObj) continue;
                    if (primObj["indices"] is JsonValue idxVal)
                    {
                        int accIdx = idxVal.GetValue<int>();
                        if (accIdx >= 0 && accIdx < accessors.Count)
                        {
                            int count = accessors[accIdx]?["count"]?.GetValue<int>() ?? 0;
                            tris += count / 3;
                        }
                    }
                    else if (primObj["attributes"]?["POSITION"] is JsonValue posVal)
                    {
                        int accIdx = posVal.GetValue<int>();
                        if (accIdx >= 0 && accIdx < accessors.Count)
                        {
                            int count = accessors[accIdx]?["count"]?.GetValue<int>() ?? 0;
                            tris += count / 3;
                        }
                    }
                }
            }
            return Math.Max(1, tris);
        }
        catch
        {
            return 100;
        }
    }

    private static bool TryDecodeDataUri(string uri, out byte[] bytes, out string? mimeType)
    {
        bytes = Array.Empty<byte>();
        mimeType = null;
        int comma = uri.IndexOf(',');
        if (comma < 0) return false;
        string meta = uri[5..comma];
        if (!meta.Contains(";base64", StringComparison.OrdinalIgnoreCase)) return false;
        int semi = meta.IndexOf(';');
        if (semi > 0) mimeType = meta[..semi];
        bytes = Convert.FromBase64String(uri[(comma + 1)..]);
        return true;
    }

    private static string MimeToExtension(string mime) => mime.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/webp" => ".webp",
        "image/bmp" => ".bmp",
        _ => ".png"
    };

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "model";
    }
}
