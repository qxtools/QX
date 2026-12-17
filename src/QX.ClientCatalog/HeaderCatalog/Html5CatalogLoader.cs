using System.Security.Cryptography;
using System.Text.Json;
using Qx.ClientCatalog.Html5Headers;
using Qx.FlashHeaders;
using Qx.Protocol;

namespace Qx.ClientCatalog;

internal static class Html5CatalogLoader
{
    const double ReleaseConfidence = 0.96;

    public static SessionCatalogBinding? TrySelect(SessionCatalogRequest request, MessageRegistry? registry)
    {
        if (string.IsNullOrWhiteSpace(request.HotelVersion) ||
            !request.HotelVersion.Contains("_classic-js-", StringComparison.Ordinal))
        {
            return null;
        }

        string source_label;
        string source_sha;
        MessageCatalog? native_catalog = null;

        if (Html5HeaderExtractor.TryResolveForSession(request.HotelVersion) is { } extracted)
        {
            native_catalog = extracted.Catalog;
            source_label = extracted.FilePath;
            source_sha = extracted.BundleSha256;
        }
        else if (Html5NameResolver.TryResolveEmbeddedBuild(request.HotelVersion) is { } embedded)
        {
            native_catalog = embedded;
            source_label = "embedded:html5_seed";
            source_sha = Html5NameResolver.SeedSha256;
        }
        else if (FindExternalCatalogFile(request.HotelVersion) is { } ext_file &&
            TryLoadExternal(ext_file, request.HotelVersion) is { HeaderCount: > 0 } ext_catalog)
        {
            native_catalog = ext_catalog;
            source_label = ext_file;
            source_sha = ComputeFileSha256(ext_file);
        }
        else
        {
            return null;
        }

        var merged = new MessageCatalog();
        foreach (MessageCatalogHeader header in native_catalog.Headers)
        {
            merged.Add(header.Direction, header.Id, header.Name);
            string stripped = FlashHeaderNameResolver.Strip(header.Name);
            if (!string.Equals(stripped, header.Name, StringComparison.OrdinalIgnoreCase))
                merged.AddAlias(header.Direction, header.Id, stripped);
        }

        SessionCatalogBinding fallback = request.Fallback;
        MessageCatalog? handshake = fallback.Catalog;
        int supplemented = 0;
        if (handshake is not null && handshake.HeaderCount > 0 && registry is not null)
        {
            foreach (MessageCatalogHeader header in handshake.Headers)
            {
                string name = FlashHeaderNameResolver.Strip(header.Name);
                if (!registry.TryGet(header.Direction, name, out MessageDescriptor descriptor) ||
                    !descriptor.HasExplicitKey)
                {
                    continue;
                }
                if (IsResolved(merged, descriptor))
                    continue;
                merged.AddAlias(header.Direction, header.Id, name);
                supplemented++;
            }
        }

        merged.SetBuildFingerprint(source_sha);
        merged.SetWireProfile(MessageWireProfile.Html5);
        CatalogSupplement? supplement = supplemented > 0 &&
            string.Equals(fallback.Provenance.ClientVersion, request.HotelVersion, StringComparison.Ordinal)
                ? new CatalogSupplement(fallback.Provenance, supplemented)
                : null;
        return new SessionCatalogBinding(
            merged,
            new CatalogProvenance(CatalogOrigin.ClientExtraction, source_label, request.HotelVersion, source_sha),
            supplement: supplement);
    }

    static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    static bool IsResolved(MessageCatalog catalog, MessageDescriptor descriptor)
    {
        foreach (string name in descriptor.Names)
        {
            if (catalog.TryGetIds(descriptor.Direction, name, out IReadOnlyList<short> ids) && ids.Count > 0)
                return true;
        }
        return false;
    }

    static string? FindExternalCatalogFile(string hotel_version)
    {
        string local_app_data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local_app_data))
            return null;

        string kind = OperatingSystem.IsMacOS() ? "html-osx" : OperatingSystem.IsLinux() ? "html-linux" : "html-win";
        string dir = Path.Combine(local_app_data, "sulaq", "Sulaq", "data", "cache", "catalogs", kind);
        if (!Directory.Exists(dir))
            return null;

        string? best = null;
        DateTime best_time = DateTime.MinValue;
        try
        {
            foreach (string path in Directory.EnumerateFiles(dir, "*.json"))
            {
                if (Path.GetFileName(path).Equals("aliases.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!ContainsVersion(path, hotel_version))
                    continue;
                DateTime mtime = File.GetLastWriteTimeUtc(path);
                if (best is null || mtime > best_time)
                {
                    best = path;
                    best_time = mtime;
                }
            }
        }
        catch
        {
        }
        return best;
    }

    static bool ContainsVersion(string path, string hotel_version)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] header = new byte[Math.Min(4096, stream.Length)];
            int read = stream.Read(header, 0, header.Length);
            string head = System.Text.Encoding.UTF8.GetString(header, 0, read);
            return head.Contains(hotel_version, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    static MessageCatalog? TryLoadExternal(string path, string hotel_version)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("versions", out JsonElement versions) || versions.ValueKind != JsonValueKind.Array)
                return null;
            bool matched = false;
            foreach (JsonElement ver in versions.EnumerateArray())
            {
                if (ver.ValueKind == JsonValueKind.String && string.Equals(ver.GetString(), hotel_version, StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched || !root.TryGetProperty("messages", out JsonElement messages) || messages.ValueKind != JsonValueKind.Array)
                return null;

            var catalog = new MessageCatalog();
            foreach (JsonElement item in messages.EnumerateArray())
            {
                if (!item.TryGetProperty("direction", out JsonElement dir_el) ||
                    !item.TryGetProperty("id", out JsonElement id_el) ||
                    !item.TryGetProperty("name", out JsonElement name_el))
                {
                    continue;
                }
                string? dir_str = dir_el.GetString();
                string? name = name_el.GetString();
                if (string.IsNullOrWhiteSpace(name) || !id_el.TryGetInt32(out int id))
                    continue;
                MessageDirection direction = dir_str switch
                {
                    "in" => MessageDirection.In,
                    "out" => MessageDirection.Out,
                    _ => MessageDirection.None
                };
                if (direction == MessageDirection.None)
                    continue;

                double confidence = item.TryGetProperty("confidence", out JsonElement conf_el) && conf_el.TryGetDouble(out double c) ? c : 1.0;
                string? source = item.TryGetProperty("name_source", out JsonElement src_el) ? src_el.GetString() : null;
                if (confidence >= ReleaseConfidence && !string.Equals(source, "derived", StringComparison.Ordinal))
                {
                    catalog.Add(direction, id, name);
                }
                else if (item.TryGetProperty("aliases", out JsonElement aliases) && aliases.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement alias in aliases.EnumerateArray())
                    {
                        if (alias.ValueKind == JsonValueKind.Object &&
                            alias.TryGetProperty("name", out JsonElement alias_name_el) &&
                            alias.TryGetProperty("confidence", out JsonElement alias_conf_el) &&
                            alias_conf_el.TryGetDouble(out double ac) &&
                            ac >= 0.8 &&
                            alias_name_el.GetString() is { Length: > 0 } alias_name)
                        {
                            catalog.AddAlias(direction, id, alias_name);
                        }
                    }
                }
            }
            return catalog;
        }
        catch
        {
            return null;
        }
    }
}
