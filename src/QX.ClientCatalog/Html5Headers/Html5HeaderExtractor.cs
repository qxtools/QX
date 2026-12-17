using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Qx.Protocol;

namespace Qx.ClientCatalog.Html5Headers;

public sealed record Html5ExtractionResult(
    string BuildId,
    string? Protocol,
    string BundleSha256,
    string SourcePath,
    MessageCatalog Catalog,
    int TotalMessages,
    int ResolvedMessages);

public static class Html5HeaderExtractor
{
    static readonly string[] BundlePaths =
    [
        "habbo-air/HabboAirLauncher.app.js",
        "client/habbo-air/HabboAirLauncher.app.js"
    ];

    static readonly string[] ManifestPaths =
    [
        "release-manifest.json",
        "client/release-manifest.json"
    ];

    static readonly ConcurrentDictionary<string, CachedHtml5Catalog> s_memory_cache = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, Task> s_background_downloads = new(StringComparer.Ordinal);

    public static Html5ExtractionResult ExtractFromAsarFile(string asar_path, bool verify_integrity = true)
    {
        byte[] bytes = File.ReadAllBytes(asar_path);
        return ExtractFromAsarBytes(bytes, asar_path, verify_integrity);
    }

    public static Html5ExtractionResult ExtractFromAsarBytes(
        ReadOnlyMemory<byte> asar_bytes,
        string source_path = "app.asar",
        bool verify_integrity = true)
    {
        AsarArchive archive = AsarArchive.Open(asar_bytes);

        string? bundle_path = null;
        foreach (string candidate in BundlePaths)
        {
            if (archive.Contains(candidate))
            {
                bundle_path = candidate;
                break;
            }
        }
        if (bundle_path is null)
            throw new FileNotFoundException("ASAR archive does not contain HabboAirLauncher.app.js.");

        ReadOnlyMemory<byte> bundle_bytes = archive.ReadFile(bundle_path, verify_integrity);
        string bundle_sha = Convert.ToHexStringLower(SHA256.HashData(bundle_bytes.Span));

        AsarReleaseManifest? manifest = null;
        foreach (string m_path in ManifestPaths)
        {
            if (archive.Contains(m_path))
            {
                manifest = AsarArchive.TryReadManifest(archive.ReadFile(m_path, verify_integrity), bundle_path);
                break;
            }
        }

        if (manifest?.BundleSha256 is not null &&
            !string.Equals(manifest.BundleSha256, bundle_sha, StringComparison.Ordinal))
        {
            throw new InvalidDataException("ASAR bundle SHA-256 does not match release-manifest.json.");
        }

        if (Html5CatalogCache.TryLoadByBundleSha(bundle_sha, manifest?.ReleaseId) is { } cached)
        {
            s_memory_cache[cached.BuildId] = cached;
            return new Html5ExtractionResult(
                cached.BuildId,
                manifest?.Protocol,
                bundle_sha,
                cached.FilePath,
                cached.Catalog,
                cached.Catalog.HeaderCount,
                cached.Catalog.HeaderCount);
        }

        string js_source = Encoding.UTF8.GetString(bundle_bytes.Span);
        Html5BundleAnalysis analysis = JsBundleAnalyzer.Analyze(js_source);
        string build_id = analysis.BuildId ?? manifest?.ReleaseId ?? "unknown";
        IReadOnlyList<Html5ResolvedEntry> resolved = Html5NameResolver.Resolve(analysis);

        var catalog = new MessageCatalog();
        foreach (Html5ResolvedEntry entry in resolved)
            catalog.Add(entry.Direction, entry.Id, entry.Name);
        catalog.SetWireProfile(MessageWireProfile.Html5);

        string saved_path = Html5CatalogCache.Save(build_id, bundle_sha, resolved) ?? source_path;
        s_memory_cache[build_id] = new CachedHtml5Catalog(saved_path, build_id, bundle_sha, catalog);

        return new Html5ExtractionResult(
            build_id,
            analysis.Protocol ?? manifest?.Protocol,
            bundle_sha,
            saved_path,
            catalog,
            analysis.Messages.Count,
            resolved.Count);
    }

    internal static CachedHtml5Catalog? TryResolveForSession(string hotel_version)
    {
        if (s_memory_cache.TryGetValue(hotel_version, out CachedHtml5Catalog? mem))
            return mem;

        if (Html5CatalogCache.TryLoadByVersion(hotel_version) is { } disk)
        {
            s_memory_cache[hotel_version] = disk;
            return disk;
        }

        LocalHtml5Asar? local = HabboHtml5ClientResolver.FindBestLocal(hotel_version);
        if (local is not null)
        {
            try
            {
                Html5ExtractionResult extracted = ExtractFromAsarFile(local.Path);
                if (string.Equals(extracted.BuildId, hotel_version, StringComparison.Ordinal))
                {
                    var entry = new CachedHtml5Catalog(extracted.SourcePath, extracted.BuildId, extracted.BundleSha256, extracted.Catalog);
                    s_memory_cache[hotel_version] = entry;
                    return entry;
                }
            }
            catch
            {
            }
        }

        TriggerBackgroundDownload(hotel_version);
        return null;
    }

    public static async Task<Html5ExtractionResult?> ResolveOrDownloadAsync(
        string? hotel_version,
        CancellationToken cancellation_token = default)
    {
        if (!string.IsNullOrWhiteSpace(hotel_version))
        {
            if (s_memory_cache.TryGetValue(hotel_version, out CachedHtml5Catalog? mem))
            {
                return new Html5ExtractionResult(
                    mem.BuildId,
                    null,
                    mem.BundleSha256,
                    mem.FilePath,
                    mem.Catalog,
                    mem.Catalog.HeaderCount,
                    mem.Catalog.HeaderCount);
            }
            if (Html5CatalogCache.TryLoadByVersion(hotel_version) is { } disk)
            {
                s_memory_cache[hotel_version] = disk;
                return new Html5ExtractionResult(
                    disk.BuildId,
                    null,
                    disk.BundleSha256,
                    disk.FilePath,
                    disk.Catalog,
                    disk.Catalog.HeaderCount,
                    disk.Catalog.HeaderCount);
            }
        }

        LocalHtml5Asar? local = HabboHtml5ClientResolver.FindBestLocal(hotel_version);
        if (local is not null)
        {
            try
            {
                Html5ExtractionResult extracted = ExtractFromAsarFile(local.Path);
                if (string.IsNullOrWhiteSpace(hotel_version) ||
                    string.Equals(extracted.BuildId, hotel_version, StringComparison.Ordinal))
                {
                    return extracted;
                }
            }
            catch
            {
            }
        }

        string? downloaded = await HabboHtml5ClientResolver.DownloadLatestAsarAsync(hotel_version, cancellation_token).ConfigureAwait(false);
        if (downloaded is null)
            return null;

        return ExtractFromAsarFile(downloaded);
    }

    static void TriggerBackgroundDownload(string hotel_version)
    {
        s_background_downloads.GetOrAdd(hotel_version, version => Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                string? downloaded = await HabboHtml5ClientResolver.DownloadLatestAsarAsync(version, cts.Token).ConfigureAwait(false);
                if (downloaded is not null)
                    ExtractFromAsarFile(downloaded);
            }
            catch
            {
            }
            finally
            {
                s_background_downloads.TryRemove(version, out _);
            }
        }));
    }
}
