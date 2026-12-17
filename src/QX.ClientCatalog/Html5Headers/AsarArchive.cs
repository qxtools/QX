using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Qx.ClientCatalog.Html5Headers;

internal sealed class AsarArchive
{
    const int PrefixBytes = 16;
    const int MaxHeaderBytes = 64 * 1024 * 1024;
    const int MaxEntries = 262_144;
    const int MaxDepth = 48;

    readonly ReadOnlyMemory<byte> _data;
    readonly int _content_offset;
    readonly Dictionary<string, AsarEntry> _entries;

    AsarArchive(ReadOnlyMemory<byte> data, int content_offset, Dictionary<string, AsarEntry> entries)
    {
        _data = data;
        _content_offset = content_offset;
        _entries = entries;
    }

    public static bool IsArchive(ReadOnlySpan<byte> data)
    {
        if (data.Length <= PrefixBytes)
            return false;
        uint size_field = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint header_size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        uint pickle_size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        uint json_length = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        return size_field == 4 &&
            header_size >= 8 &&
            pickle_size == header_size - 4 &&
            json_length > 0 &&
            json_length <= pickle_size - 4 &&
            data[PrefixBytes] == (byte)'{';
    }

    public static AsarArchive Open(ReadOnlyMemory<byte> data)
    {
        ReadOnlySpan<byte> span = data.Span;
        if (!IsArchive(span))
            throw new InvalidDataException("Not a valid ASAR archive.");

        int header_size = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4)));
        int json_length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12, 4)));
        if (header_size > MaxHeaderBytes || 8 + header_size > span.Length || PrefixBytes + json_length > span.Length)
            throw new InvalidDataException("ASAR header exceeds archive bounds.");

        int content_offset = 8 + header_size;
        var entries = new Dictionary<string, AsarEntry>(StringComparer.Ordinal);
        using (JsonDocument doc = JsonDocument.Parse(data.Slice(PrefixBytes, json_length)))
            ReadDirectory(doc.RootElement, string.Empty, 0, entries);

        long content_length = span.Length - content_offset;
        foreach (KeyValuePair<string, AsarEntry> pair in entries)
        {
            AsarEntry entry = pair.Value;
            if (entry.Unpacked)
                continue;
            if (entry.Size > content_length || entry.Offset > content_length - entry.Size)
                throw new InvalidDataException($"ASAR entry '{pair.Key}' exceeds archive bounds.");
        }

        return new AsarArchive(data, content_offset, entries);
    }

    public bool Contains(string path) => _entries.ContainsKey(path);

    public ReadOnlyMemory<byte> ReadFile(string path, bool verify_integrity = true)
    {
        if (!_entries.TryGetValue(path, out AsarEntry? entry))
            throw new FileNotFoundException($"ASAR entry '{path}' not found.");
        if (entry.Unpacked)
            throw new InvalidDataException($"ASAR entry '{path}' is unpacked.");

        int start = checked(_content_offset + (int)entry.Offset);
        int size = checked((int)entry.Size);
        if (start < _content_offset || size < 0 || start + size > _data.Length)
            throw new InvalidDataException($"ASAR entry '{path}' exceeds archive bounds.");

        ReadOnlyMemory<byte> content = _data.Slice(start, size);
        if (verify_integrity && entry.Integrity is { } integrity)
            VerifyIntegrity(path, integrity, content.Span);
        return content;
    }

    public static AsarReleaseManifest? TryReadManifest(ReadOnlyMemory<byte> content, string bundle_path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(content);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (!root.TryGetProperty("releaseId", out JsonElement rel_el) || rel_el.ValueKind != JsonValueKind.String)
                return null;
            string? release_id = rel_el.GetString()?.Trim();
            if (string.IsNullOrEmpty(release_id))
                return null;
            string? protocol = root.TryGetProperty("protocol", out JsonElement proto_el) && proto_el.ValueKind == JsonValueKind.String
                ? proto_el.GetString()
                : null;
            string? bundle_sha = null;
            if (root.TryGetProperty("files", out JsonElement files_el) && files_el.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in files_el.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!item.TryGetProperty("path", out JsonElement path_el) ||
                        !string.Equals(path_el.GetString(), bundle_path, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (item.TryGetProperty("sha256", out JsonElement sha_el) &&
                        sha_el.ValueKind == JsonValueKind.String &&
                        IsHex64(sha_el.GetString()))
                    {
                        bundle_sha = sha_el.GetString()!.ToLowerInvariant();
                        break;
                    }
                }
            }
            return new AsarReleaseManifest(release_id, protocol, bundle_sha);
        }
        catch
        {
            return null;
        }
    }

    static void ReadDirectory(JsonElement node, string prefix, int depth, Dictionary<string, AsarEntry> entries)
    {
        if (depth > MaxDepth)
            throw new InvalidDataException("ASAR directory tree is too deep.");
        if (node.ValueKind != JsonValueKind.Object ||
            !node.TryGetProperty("files", out JsonElement files) ||
            files.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Malformed ASAR directory node.");
        }

        foreach (JsonProperty prop in files.EnumerateObject())
        {
            string name = prop.Name;
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." ||
                name.Contains('/') || name.Contains('\\') || name.Contains('\0'))
            {
                throw new InvalidDataException($"Invalid ASAR entry name '{name}'.");
            }
            string path = prefix.Length == 0 ? name : $"{prefix}/{name}";
            JsonElement value = prop.Value;
            if (value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Malformed ASAR entry '{path}'.");
            if (value.TryGetProperty("files", out _))
            {
                ReadDirectory(value, path, depth + 1, entries);
                continue;
            }
            if (value.TryGetProperty("link", out _))
                continue;
            if (entries.Count >= MaxEntries)
                throw new InvalidDataException("Too many entries in ASAR archive.");
            entries[path] = ReadEntry(path, value);
        }
    }

    static AsarEntry ReadEntry(string path, JsonElement value)
    {
        if (!value.TryGetProperty("size", out JsonElement size_el) || !size_el.TryGetInt64(out long size) || size < 0)
            throw new InvalidDataException($"Invalid size for ASAR entry '{path}'.");
        bool unpacked = value.TryGetProperty("unpacked", out JsonElement unpacked_el) &&
            unpacked_el.ValueKind == JsonValueKind.True;
        long offset = 0;
        if (!unpacked)
        {
            if (!value.TryGetProperty("offset", out JsonElement off_el) ||
                off_el.ValueKind != JsonValueKind.String ||
                !long.TryParse(off_el.GetString(), out offset) ||
                offset < 0)
            {
                throw new InvalidDataException($"Invalid offset for ASAR entry '{path}'.");
            }
        }
        AsarIntegrity? integrity = value.TryGetProperty("integrity", out JsonElement int_el) && int_el.ValueKind == JsonValueKind.Object
            ? ReadIntegrity(path, int_el)
            : null;
        return new AsarEntry(offset, size, unpacked, integrity);
    }

    static AsarIntegrity ReadIntegrity(string path, JsonElement node)
    {
        if (!node.TryGetProperty("algorithm", out JsonElement alg_el) ||
            !string.Equals(alg_el.GetString(), "SHA256", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsupported ASAR integrity algorithm for '{path}'.");
        }
        if (!node.TryGetProperty("hash", out JsonElement hash_el) || !IsHex64(hash_el.GetString()))
            throw new InvalidDataException($"Malformed integrity hash for '{path}'.");
        if (!node.TryGetProperty("blockSize", out JsonElement bs_el) || !bs_el.TryGetInt32(out int block_size) || block_size <= 0)
            throw new InvalidDataException($"Malformed integrity blockSize for '{path}'.");
        if (!node.TryGetProperty("blocks", out JsonElement blocks_el) || blocks_el.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Malformed integrity blocks for '{path}'.");

        var blocks = new List<string>(blocks_el.GetArrayLength());
        foreach (JsonElement item in blocks_el.EnumerateArray())
        {
            string? b = item.GetString();
            if (!IsHex64(b))
                throw new InvalidDataException($"Malformed integrity block hash for '{path}'.");
            blocks.Add(b!.ToLowerInvariant());
        }
        return new AsarIntegrity(hash_el.GetString()!.ToLowerInvariant(), block_size, blocks.ToArray());
    }

    static void VerifyIntegrity(string path, AsarIntegrity integrity, ReadOnlySpan<byte> content)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(content, hash);
        string actual = Convert.ToHexStringLower(hash);
        if (!string.Equals(actual, integrity.Hash, StringComparison.Ordinal))
            throw new InvalidDataException($"ASAR integrity check failed for '{path}'.");

        int expected_blocks = content.Length == 0 ? 1 : (content.Length + integrity.BlockSize - 1) / integrity.BlockSize;
        if (integrity.Blocks.Length != expected_blocks)
            throw new InvalidDataException($"ASAR block count mismatch for '{path}'.");

        if (content.Length == 0)
        {
            SHA256.HashData(ReadOnlySpan<byte>.Empty, hash);
            if (!string.Equals(Convert.ToHexStringLower(hash), integrity.Blocks[0], StringComparison.Ordinal))
                throw new InvalidDataException($"ASAR empty block integrity failed for '{path}'.");
            return;
        }

        int offset = 0;
        for (int i = 0; i < integrity.Blocks.Length; i++)
        {
            int len = Math.Min(integrity.BlockSize, content.Length - offset);
            SHA256.HashData(content.Slice(offset, len), hash);
            if (!string.Equals(Convert.ToHexStringLower(hash), integrity.Blocks[i], StringComparison.Ordinal))
                throw new InvalidDataException($"ASAR block {i} integrity failed for '{path}'.");
            offset += len;
        }
    }

    static bool IsHex64(string? value)
    {
        if (value is null || value.Length != 64)
            return false;
        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }

    sealed record AsarEntry(long Offset, long Size, bool Unpacked, AsarIntegrity? Integrity);
    sealed record AsarIntegrity(string Hash, int BlockSize, string[] Blocks);
}

internal sealed record AsarReleaseManifest(string ReleaseId, string? Protocol, string? BundleSha256);
