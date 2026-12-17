using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Qx.ClientCatalog.Html5Headers;

internal sealed record LocalHtml5Asar(string Path, string? Version);

internal static class HabboHtml5ClientResolver
{
    const long MaxArchiveBytes = 256L * 1024 * 1024;
    static readonly string[] ClientUrlsEndpoints =
    [
        "https://www.habbo.com/gamedata/clienturls",
        "https://sandbox.habbo.com/gamedata/clienturls"
    ];

    static readonly HttpClient s_http = CreateHttpClient();
    static readonly ConcurrentDictionary<string, SemaphoreSlim> s_inflight = new(StringComparer.Ordinal);

    static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("QX/1.0");
        return client;
    }

    public static IReadOnlyList<LocalHtml5Asar> FindInstalled()
    {
        var found = new List<LocalHtml5Asar>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void AddIfValid(string path, string? version)
        {
            try
            {
                if (!File.Exists(path))
                    return;
                string full = Path.GetFullPath(path);
                if (seen.Add(full))
                    found.Add(new LocalHtml5Asar(full, version));
            }
            catch
            {
            }
        }

        string? launcher_root = LauncherRoot();
        if (launcher_root is not null)
        {
            string versions_json = Path.Combine(launcher_root, "versions.json");
            if (File.Exists(versions_json))
            {
                foreach ((string ver, string? explicit_path) in ReadVersionsJson(versions_json))
                {
                    if (!string.IsNullOrWhiteSpace(explicit_path))
                        ProbeInstallDir(explicit_path, ver, AddIfValid);
                    string dl_dir = Path.Combine(launcher_root, "downloads", "html", ver);
                    ProbeInstallDir(dl_dir, ver, AddIfValid);
                }
            }

            string html_downloads = Path.Combine(launcher_root, "downloads", "html");
            if (Directory.Exists(html_downloads))
            {
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(html_downloads))
                    {
                        string ver = Path.GetFileName(dir);
                        ProbeInstallDir(dir, ver, AddIfValid);
                    }
                }
                catch
                {
                }
            }
        }

        string? qx_cache = CacheRoot();
        if (qx_cache is not null && Directory.Exists(qx_cache))
        {
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(qx_cache))
                {
                    string ver = Path.GetFileName(dir);
                    AddIfValid(Path.Combine(dir, "app.asar"), ver);
                }
            }
            catch
            {
            }
        }

        return found;
    }

    public static LocalHtml5Asar? FindBestLocal(string? hotel_version)
    {
        IReadOnlyList<LocalHtml5Asar> all = FindInstalled();
        if (all.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(hotel_version))
        {
            string? build_prefix = ExtractBuildNumber(hotel_version);
            foreach (LocalHtml5Asar item in all)
            {
                if (string.Equals(item.Version, hotel_version, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
            if (build_prefix is not null)
            {
                foreach (LocalHtml5Asar item in all)
                {
                    if (item.Version is not null &&
                        (string.Equals(item.Version, build_prefix, StringComparison.OrdinalIgnoreCase) ||
                         item.Version.StartsWith(build_prefix + "_", StringComparison.OrdinalIgnoreCase)))
                    {
                        return item;
                    }
                }
            }
        }

        return all
            .OrderByDescending(item => ParseBuildOrder(item.Version))
            .ThenByDescending(item => SafeLastWrite(item.Path))
            .FirstOrDefault();
    }

    public static async Task<string?> DownloadLatestAsarAsync(string? expected_version, CancellationToken cancellation_token)
    {
        string key = expected_version ?? "latest";
        SemaphoreSlim gate = s_inflight.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellation_token).ConfigureAwait(false);
        try
        {
            string? cache_root = CacheRoot();
            if (cache_root is not null && !string.IsNullOrWhiteSpace(expected_version))
            {
                string cached = Path.Combine(cache_root, SanitizeSegment(expected_version), "app.asar");
                if (File.Exists(cached))
                    return cached;
            }

            (string? listing_url, string? client_ver) = await ResolveListingUrlAsync(cancellation_token).ConfigureAwait(false);
            if (listing_url is null || !IsTrustedUrl(listing_url))
                return null;

            string release_json = await s_http.GetStringAsync(listing_url, cancellation_token).ConfigureAwait(false);
            using JsonDocument release_doc = JsonDocument.Parse(release_json);
            JsonElement root = release_doc.RootElement;
            if (!root.TryGetProperty("clientAsar", out JsonElement asar_el) || asar_el.ValueKind != JsonValueKind.Object)
                return null;

            string archive_name = asar_el.TryGetProperty("archive", out JsonElement arch_el) &&
                arch_el.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(arch_el.GetString())
                ? arch_el.GetString()!
                : "app.asar";
            string? expected_sha = asar_el.TryGetProperty("sha256", out JsonElement sha_el) && sha_el.ValueKind == JsonValueKind.String
                ? sha_el.GetString()?.Trim().ToLowerInvariant()
                : null;

            if (!Uri.TryCreate(listing_url, UriKind.Absolute, out Uri? base_uri) ||
                !Uri.TryCreate(base_uri, archive_name, out Uri? archive_uri) ||
                !IsTrustedUrl(archive_uri.AbsoluteUri))
            {
                return null;
            }

            string version_folder = SanitizeSegment(expected_version ?? client_ver ?? "latest");
            string target_dir = Path.Combine(cache_root ?? Path.GetTempPath(), version_folder);
            Directory.CreateDirectory(target_dir);
            string target_path = Path.Combine(target_dir, "app.asar");
            string temp_path = Path.Combine(target_dir, $".app.asar.{Guid.NewGuid():N}.partial");

            try
            {
                using HttpResponseMessage response = await s_http
                    .GetAsync(archive_uri, HttpCompletionOption.ResponseHeadersRead, cancellation_token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;
                if (response.Content.Headers.ContentLength is > MaxArchiveBytes)
                    return null;

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (Stream remote = await response.Content.ReadAsStreamAsync(cancellation_token).ConfigureAwait(false))
                await using (var local = new FileStream(temp_path, FileMode.Create, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous))
                {
                    byte[] buffer = new byte[65536];
                    long total = 0;
                    while (true)
                    {
                        int read = await remote.ReadAsync(buffer, cancellation_token).ConfigureAwait(false);
                        if (read == 0)
                            break;
                        total += read;
                        if (total > MaxArchiveBytes)
                            throw new InvalidDataException("Downloaded ASAR archive exceeds size limit.");
                        hasher.AppendData(buffer, 0, read);
                        await local.WriteAsync(buffer.AsMemory(0, read), cancellation_token).ConfigureAwait(false);
                    }
                }

                string actual_sha = Convert.ToHexStringLower(hasher.GetHashAndReset());
                if (!string.IsNullOrEmpty(expected_sha) && !string.Equals(actual_sha, expected_sha, StringComparison.Ordinal))
                    return null;

                File.Move(temp_path, target_path, overwrite: true);
                PruneOldCachedAsars(cache_root);
                return target_path;
            }
            finally
            {
                try
                {
                    if (File.Exists(temp_path))
                        File.Delete(temp_path);
                }
                catch
                {
                }
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    static async Task<(string? Url, string? Version)> ResolveListingUrlAsync(CancellationToken cancellation_token)
    {
        string url_key = OperatingSystem.IsMacOS() ? "html-osx" : "html-windows";
        string ver_key = OperatingSystem.IsMacOS() ? "html-osx-version" : "html-windows-version";

        foreach (string endpoint in ClientUrlsEndpoints)
        {
            try
            {
                string json = await s_http.GetStringAsync(endpoint, cancellation_token).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;
                if (root.TryGetProperty(url_key, out JsonElement url_el) && url_el.ValueKind == JsonValueKind.String)
                {
                    string? raw = url_el.GetString()?.Trim();
                    if (string.IsNullOrEmpty(raw))
                        continue;
                    if (!raw.EndsWith("/native-release.json", StringComparison.OrdinalIgnoreCase))
                        raw = raw.TrimEnd('/') + "/native-release.json";
                    string? ver = root.TryGetProperty(ver_key, out JsonElement ver_el) && ver_el.ValueKind == JsonValueKind.String
                        ? ver_el.GetString()?.Trim()
                        : null;
                    return (raw, ver);
                }
            }
            catch
            {
            }
        }
        return (null, null);
    }

    static bool IsTrustedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        return string.Equals(uri.Host, "images.habbo.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "www.habbo.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "sandbox.habbo.com", StringComparison.OrdinalIgnoreCase);
    }

    static void ProbeInstallDir(string dir, string? version, Action<string, string?> add)
    {
        if (!Directory.Exists(dir))
            return;
        add(Path.Combine(dir, "HabboClassicClient", "app.asar"), version);
        add(Path.Combine(dir, "resources", "app.asar"), version);
        add(Path.Combine(dir, "app.asar"), version);
        if (OperatingSystem.IsMacOS())
        {
            add(Path.Combine(dir, "Habbo Classic.app", "Contents", "Resources", "app.asar"), version);
            add(Path.Combine(dir, "Habbo.app", "Contents", "Resources", "app.asar"), version);
        }
    }

    static IEnumerable<(string Version, string? ExplicitPath)> ReadVersionsJson(string path)
    {
        var results = new List<(string, string?)>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return results;

            if (root.TryGetProperty("installations", out JsonElement installs) && installs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in installs.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!item.TryGetProperty("client", out JsonElement client_el) ||
                        !string.Equals(client_el.GetString(), "html", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string? ver = item.TryGetProperty("version", out JsonElement ver_el) ? ver_el.GetString() : null;
                    string? p = item.TryGetProperty("path", out JsonElement path_el) ? path_el.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(ver))
                        results.Add((ver, p));
                }
            }

            if (root.TryGetProperty("lastCheck", out JsonElement last_check) &&
                last_check.ValueKind == JsonValueKind.Object &&
                last_check.TryGetProperty("html", out JsonElement html_el) &&
                html_el.ValueKind == JsonValueKind.Object)
            {
                string? ver = html_el.TryGetProperty("version", out JsonElement ver_el) ? ver_el.GetString() : null;
                string? p = html_el.TryGetProperty("path", out JsonElement path_el) ? path_el.GetString() : null;
                if (!string.IsNullOrWhiteSpace(ver))
                    results.Add((ver, p));
            }
        }
        catch
        {
        }
        return results;
    }

    static string? LauncherRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            string app_data = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return string.IsNullOrWhiteSpace(app_data) ? null : Path.Combine(app_data, "Habbo Launcher");
        }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return null;
        return OperatingSystem.IsMacOS()
            ? Path.Combine(home, "Library", "Application Support", "Habbo Launcher")
            : Path.Combine(home, ".config", "Habbo Launcher");
    }

    static string? CacheRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(local) ? null : Path.Combine(local, "QX", "cache", "html5");
    }

    static void PruneOldCachedAsars(string? cache_root)
    {
        if (string.IsNullOrWhiteSpace(cache_root) || !Directory.Exists(cache_root))
            return;
        try
        {
            DirectoryInfo[] dirs = new DirectoryInfo(cache_root)
                .GetDirectories()
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .ToArray();
            for (int i = 4; i < dirs.Length; i++)
            {
                try
                {
                    dirs[i].Delete(recursive: true);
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

    static string? ExtractBuildNumber(string hotel_version)
    {
        int underscore = hotel_version.IndexOf('_');
        string head = underscore > 0 ? hotel_version[..underscore] : hotel_version;
        return int.TryParse(head, out _) ? head : null;
    }

    static long ParseBuildOrder(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return -1;
        string? num = ExtractBuildNumber(version);
        return num is not null && long.TryParse(num, out long parsed) ? parsed : -1;
    }

    static DateTime SafeLastWrite(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    static string SanitizeSegment(string value)
    {
        Span<char> chars = stackalloc char[Math.Min(value.Length, 96)];
        int len = 0;
        foreach (char c in value)
        {
            if (len >= chars.Length)
                break;
            chars[len++] = char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_';
        }
        return len == 0 ? "latest" : new string(chars[..len]);
    }
}
