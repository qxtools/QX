using System.Text.Json;
using Qx.Protocol;

namespace Qx.ClientCatalog.Html5Headers;

internal sealed record CachedHtml5Catalog(
    string FilePath,
    string BuildId,
    string BundleSha256,
    MessageCatalog Catalog);

internal static class Html5CatalogCache
{
    public const string ExtractorRevision = "qx-html5-v1";
    const int MaxCachedCatalogs = 12;

    static string? RootDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(local) ? null : Path.Combine(local, "QX", "header-catalogs", "html5");
    }

    public static CachedHtml5Catalog? TryLoadByVersion(string hotel_version)
    {
        string? root = RootDirectory();
        if (root is null || !Directory.Exists(root))
            return null;

        Dictionary<string, string> aliases = ReadAliases(root);
        if (aliases.TryGetValue(hotel_version, out string? sha))
        {
            CachedHtml5Catalog? direct = TryLoadBySha(root, sha, hotel_version);
            if (direct is not null)
                return direct;
        }

        return null;
    }

    public static CachedHtml5Catalog? TryLoadByBundleSha(string bundle_sha256, string? expected_version)
    {
        string? root = RootDirectory();
        if (root is null || !Directory.Exists(root))
            return null;
        return TryLoadBySha(root, bundle_sha256, expected_version);
    }

    public static string? Save(
        string build_id,
        string bundle_sha256,
        IReadOnlyList<Html5ResolvedEntry> entries)
    {
        string? root = RootDirectory();
        if (root is null)
            return null;

        try
        {
            Directory.CreateDirectory(root);
            string file_path = Path.Combine(root, $"{bundle_sha256}.{ExtractorRevision}.json");
            string temp_path = Path.Combine(root, $".{bundle_sha256}.{Guid.NewGuid():N}.partial");

            using (var stream = new FileStream(temp_path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("extractor_revision", ExtractorRevision);
                writer.WriteString("seed_sha256", Html5NameResolver.SeedSha256);
                writer.WriteString("bundle_sha256", bundle_sha256);
                writer.WriteStartArray("versions");
                writer.WriteStringValue(build_id);
                writer.WriteEndArray();
                writer.WriteStartArray("messages");
                foreach (Html5ResolvedEntry entry in entries)
                {
                    writer.WriteStartObject();
                    writer.WriteString("direction", entry.Direction == MessageDirection.In ? "in" : "out");
                    writer.WriteNumber("id", entry.Id);
                    writer.WriteString("name", entry.Name);
                    writer.WriteNumber("confidence", entry.Confidence);
                    if (entry.Hash is not null)
                        writer.WriteString("hash", entry.Hash);
                    if (entry.Structure is not null)
                        writer.WriteString("structure", entry.Structure);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            File.Move(temp_path, file_path, overwrite: true);
            WriteAlias(root, build_id, bundle_sha256);
            PruneOldFiles(root);
            return file_path;
        }
        catch
        {
            return null;
        }
    }

    static CachedHtml5Catalog? TryLoadBySha(string root, string bundle_sha256, string? expected_version)
    {
        string path = Path.Combine(root, $"{bundle_sha256}.{ExtractorRevision}.json");
        if (!File.Exists(path))
            return null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root_el = doc.RootElement;

            if (!root_el.TryGetProperty("extractor_revision", out JsonElement rev_el) ||
                !string.Equals(rev_el.GetString(), ExtractorRevision, StringComparison.Ordinal))
            {
                return null;
            }
            if (!root_el.TryGetProperty("seed_sha256", out JsonElement seed_el) ||
                !string.Equals(seed_el.GetString(), Html5NameResolver.SeedSha256, StringComparison.Ordinal))
            {
                return null;
            }

            string? build_id = null;
            if (root_el.TryGetProperty("versions", out JsonElement versions) && versions.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement ver in versions.EnumerateArray())
                {
                    string? v = ver.GetString();
                    if (string.IsNullOrWhiteSpace(v))
                        continue;
                    build_id ??= v;
                    if (expected_version is not null && string.Equals(v, expected_version, StringComparison.Ordinal))
                    {
                        build_id = v;
                        break;
                    }
                }
            }
            if (build_id is null || (expected_version is not null && !string.Equals(build_id, expected_version, StringComparison.Ordinal)))
                return null;

            if (!root_el.TryGetProperty("messages", out JsonElement msgs) || msgs.ValueKind != JsonValueKind.Array)
                return null;

            var catalog = new MessageCatalog();
            foreach (JsonElement item in msgs.EnumerateArray())
            {
                string? dir_str = item.TryGetProperty("direction", out JsonElement d_el) ? d_el.GetString() : null;
                string? name = item.TryGetProperty("name", out JsonElement n_el) ? n_el.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || !item.TryGetProperty("id", out JsonElement id_el) || !id_el.TryGetInt32(out int id))
                    continue;
                MessageDirection dir = dir_str switch
                {
                    "in" => MessageDirection.In,
                    "out" => MessageDirection.Out,
                    _ => MessageDirection.None
                };
                if (dir != MessageDirection.None)
                    catalog.Add(dir, id, name);
            }
            if (catalog.HeaderCount == 0)
                return null;

            catalog.SetWireProfile(MessageWireProfile.Html5);
            return new CachedHtml5Catalog(path, build_id, bundle_sha256, catalog);
        }
        catch
        {
            return null;
        }
    }

    static Dictionary<string, string> ReadAliases(string root)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string path = Path.Combine(root, "aliases.json");
        if (!File.Exists(path))
            return map;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: 64 } sha)
                        map[prop.Name] = sha;
                }
            }
        }
        catch
        {
        }
        return map;
    }

    static void WriteAlias(string root, string version, string bundle_sha256)
    {
        try
        {
            Dictionary<string, string> map = ReadAliases(root);
            map[version] = bundle_sha256;
            string path = Path.Combine(root, "aliases.json");
            string temp = Path.Combine(root, $".aliases.{Guid.NewGuid():N}.partial");
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, string> pair in map)
                    writer.WriteString(pair.Key, pair.Value);
                writer.WriteEndObject();
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
        }
    }

    static void PruneOldFiles(string root)
    {
        try
        {
            foreach (string partial in Directory.EnumerateFiles(root, "*.partial"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(partial) > TimeSpan.FromMinutes(10))
                        File.Delete(partial);
                }
                catch
                {
                }
            }

            FileInfo[] catalogs = new DirectoryInfo(root)
                .GetFiles("*.json")
                .Where(f => !f.Name.Equals("aliases.json", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToArray();
            for (int i = MaxCachedCatalogs; i < catalogs.Length; i++)
            {
                try
                {
                    catalogs[i].Delete();
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}
