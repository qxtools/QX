using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Qx.FlashHeaders;
using Qx.Protocol;

namespace Qx.ClientCatalog.Html5Headers;

internal sealed record Html5ResolvedEntry(
    MessageDirection Direction,
    int Id,
    string Name,
    double Confidence,
    string? Hash,
    string? Structure);

internal static class Html5NameResolver
{
    const string ResourceName = "Qx.ClientCatalog.Html5Headers.html5_seed.json.gz";

    static readonly Dictionary<(MessageDirection, string), string> GearthSpelling = new()
    {
        [(MessageDirection.In, "EmailStatus")] = "EmailStatusResult",
        [(MessageDirection.In, "MySanctionStatus")] = "SanctionStatus",
        [(MessageDirection.In, "WiredLinkConfigurationInvalidated")] = "WiredLinkInvalidated",
        [(MessageDirection.In, "NftMarketplaceBuyOfferResult")] = "NftMarketplaceBuyResult",
        [(MessageDirection.In, "Room")] = "RoomEvent",
        [(MessageDirection.In, "ModerationCaution")] = "ModeratorCaution",
        [(MessageDirection.Out, "RecolorFurniture")] = "FurniRecolor",
        [(MessageDirection.Out, "Cancel")] = "CancelEvent",
        [(MessageDirection.Out, "Edit")] = "EditEvent",
        [(MessageDirection.Out, "WiredLinkGetConfiguration")] = "WiredLinkOpen",
        [(MessageDirection.Out, "VariableLeaderboardReplaceSubscription")] = "VariableLeaderboardSubscribe",
        [(MessageDirection.Out, "NftMarketplaceBuyOffer")] = "BuyNftMarketplaceOffer",
        [(MessageDirection.Out, "NftMarketplaceGetItemStats")] = "GetNftMarketplaceItemStats",
        [(MessageDirection.Out, "NftMarketplaceMakeOffer")] = "MakeNftMarketplaceOffer",
        [(MessageDirection.Out, "SetFurnitureLabelData")] = "SetFurnitureLabel",
        [(MessageDirection.Out, "SynchronizeSharedAddons")] = "SynchronizeVariableAddon"
    };

    static readonly Lazy<SeedBundle> s_seed = new(LoadSeed, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string SeedSha256 => s_seed.Value.Sha256;

    public static MessageCatalog? TryResolveEmbeddedBuild(string hotel_version)
    {
        if (string.IsNullOrWhiteSpace(hotel_version))
            return null;
        SeedBundle bundle = s_seed.Value;
        SeedBuild? match = bundle.Builds.FirstOrDefault(b =>
            string.Equals(b.Build, hotel_version, StringComparison.Ordinal));
        if (match is null)
            return null;

        var catalog = new MessageCatalog();
        foreach (SeedRecord r in match.Records)
        {
            if (r.Name is not null)
                catalog.Add(r.Incoming ? MessageDirection.In : MessageDirection.Out, r.Id, r.Name);
        }
        if (catalog.HeaderCount == 0)
            return null;
        catalog.SetWireProfile(MessageWireProfile.Html5);
        return catalog;
    }

    public static IReadOnlyList<Html5ResolvedEntry> Resolve(Html5BundleAnalysis analysis)
    {
        SeedBundle bundle = s_seed.Value;
        int count = analysis.Messages.Count;
        if (count == 0)
            return [];

        var assigned = new (string Name, double Confidence)?[count];
        var used_names = new HashSet<(bool Incoming, string Name)>();

        bool TryAssign(int target_idx, string raw_name, double confidence)
        {
            Html5ExtractedMessage msg = analysis.Messages[target_idx];
            MessageDirection dir = msg.Incoming ? MessageDirection.In : MessageDirection.Out;
            string name = NormalizeName(dir, raw_name);
            if (string.IsNullOrEmpty(name))
                return false;
            if (assigned[target_idx] is { } existing && existing.Confidence >= confidence)
                return false;
            if (!used_names.Add((msg.Incoming, name)))
                return false;
            if (assigned[target_idx] is { } prev)
                used_names.Remove((msg.Incoming, prev.Name));
            assigned[target_idx] = (name, confidence);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(analysis.BuildId))
        {
            SeedBuild? exact = bundle.Builds.FirstOrDefault(b =>
                string.Equals(b.Build, analysis.BuildId, StringComparison.Ordinal));
            if (exact is not null)
            {
                var exact_by_id = new Dictionary<(bool, int), string>(exact.Records.Length);
                foreach (SeedRecord r in exact.Records)
                {
                    if (r.Name is not null)
                        exact_by_id[(r.Incoming, r.Id)] = r.Name;
                }
                for (int i = 0; i < count; i++)
                {
                    Html5ExtractedMessage msg = analysis.Messages[i];
                    if (exact_by_id.TryGetValue((msg.Incoming, msg.Id), out string? name))
                        TryAssign(i, name, 1.0);
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (assigned[i] is not null)
                continue;
            string? label = analysis.Messages[i].Label;
            if (!string.IsNullOrWhiteSpace(label) && !IsObfuscatedLabel(label))
                TryAssign(i, label, 0.99);
        }

        foreach (SeedBuild seed_build in bundle.Builds)
        {
            if (AllAssigned(assigned))
                break;

            var seed_by_hash = new Dictionary<(bool, string), int>(seed_build.Records.Length);
            var duplicate_hashes = new HashSet<(bool, string)>();
            for (int si = 0; si < seed_build.Records.Length; si++)
            {
                SeedRecord sr = seed_build.Records[si];
                if (sr.Hash is null || sr.Name is null)
                    continue;
                (bool, string) key = (sr.Incoming, sr.Hash);
                if (!seed_by_hash.TryAdd(key, si))
                    duplicate_hashes.Add(key);
            }
            foreach ((bool, string) dup in duplicate_hashes)
                seed_by_hash.Remove(dup);

            var raw_anchors = new List<(int SeedIdx, int TargetIdx)>();
            for (int ti = 0; ti < count; ti++)
            {
                Html5ExtractedMessage msg = analysis.Messages[ti];
                if (msg.Hash is null)
                    continue;
                if (seed_by_hash.TryGetValue((msg.Incoming, msg.Hash), out int si))
                {
                    SeedRecord sr = seed_build.Records[si];
                    if (sr.Name is not null)
                    {
                        TryAssign(ti, sr.Name, 0.99);
                        raw_anchors.Add((si, ti));
                    }
                }
            }

            if (raw_anchors.Count < 8)
                continue;

            List<(int SeedIdx, int TargetIdx)> anchors = MonotoneSubsequence(raw_anchors);
            AlignGaps(seed_build.Records, analysis.Messages, anchors, TryAssign);
        }

        var output = new List<Html5ResolvedEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if (assigned[i] is not { } match)
                continue;
            Html5ExtractedMessage msg = analysis.Messages[i];
            output.Add(new Html5ResolvedEntry(
                msg.Incoming ? MessageDirection.In : MessageDirection.Out,
                msg.Id,
                match.Name,
                match.Confidence,
                msg.Hash,
                msg.Structure));
        }
        return output;
    }

    static void AlignGaps(
        SeedRecord[] seed,
        IReadOnlyList<Html5ExtractedMessage> target,
        List<(int SeedIdx, int TargetIdx)> anchors,
        Func<int, string, double, bool> assign)
    {
        int prev_s = -1;
        int prev_t = -1;
        foreach ((int cur_s, int cur_t) in anchors)
        {
            MatchGap(seed, target, prev_s + 1, cur_s, prev_t + 1, cur_t, assign, 0);
            prev_s = cur_s;
            prev_t = cur_t;
        }
        MatchGap(seed, target, prev_s + 1, seed.Length, prev_t + 1, target.Count, assign, 0);
    }

    static void MatchGap(
        SeedRecord[] seed,
        IReadOnlyList<Html5ExtractedMessage> target,
        int s_start,
        int s_end,
        int t_start,
        int t_end,
        Func<int, string, double, bool> assign,
        int depth)
    {
        int s_len = s_end - s_start;
        int t_len = t_end - t_start;
        if (s_len <= 0 || t_len <= 0 || depth > 8)
            return;

        if (s_len == t_len)
        {
            for (int k = 0; k < s_len; k++)
            {
                SeedRecord sr = seed[s_start + k];
                Html5ExtractedMessage tr = target[t_start + k];
                if (sr.Name is not null && SameShape(sr, tr))
                    assign(t_start + k, sr.Name, 0.97);
            }
            return;
        }

        var seed_shapes = new Dictionary<ShapeKey, int>();
        var target_shapes = new Dictionary<ShapeKey, int>();

        for (int si = s_start; si < s_end; si++)
        {
            ShapeKey key = ShapeOf(seed[si]);
            seed_shapes[key] = seed_shapes.ContainsKey(key) ? -1 : si;
        }
        for (int ti = t_start; ti < t_end; ti++)
        {
            ShapeKey key = ShapeOf(target[ti]);
            target_shapes[key] = target_shapes.ContainsKey(key) ? -1 : ti;
        }

        var sub_anchors = new List<(int SeedIdx, int TargetIdx)>();
        foreach (KeyValuePair<ShapeKey, int> pair in seed_shapes)
        {
            if (pair.Value < 0)
                continue;
            if (target_shapes.TryGetValue(pair.Key, out int ti) && ti >= 0)
            {
                SeedRecord sr = seed[pair.Value];
                if (sr.Name is not null)
                    assign(ti, sr.Name, 0.96);
                sub_anchors.Add((pair.Value, ti));
            }
        }

        if (sub_anchors.Count == 0)
            return;

        sub_anchors.Sort((a, b) => a.TargetIdx.CompareTo(b.TargetIdx));
        List<(int SeedIdx, int TargetIdx)> mono = MonotoneSubsequence(sub_anchors);
        if (mono.Count == 0)
            return;

        int ps = s_start - 1;
        int pt = t_start - 1;
        foreach ((int cs, int ct) in mono)
        {
            MatchGap(seed, target, ps + 1, cs, pt + 1, ct, assign, depth + 1);
            ps = cs;
            pt = ct;
        }
        MatchGap(seed, target, ps + 1, s_end, pt + 1, t_end, assign, depth + 1);
    }

    readonly record struct ShapeKey(bool Incoming, bool HasParser, string Structure);

    static ShapeKey ShapeOf(SeedRecord r) =>
        new(r.Incoming, r.HasParser, r.Structure ?? string.Empty);

    static ShapeKey ShapeOf(Html5ExtractedMessage m) =>
        new(m.Incoming, m.HasParser, m.Structure ?? string.Empty);

    static bool SameShape(SeedRecord sr, Html5ExtractedMessage tr) =>
        sr.Incoming == tr.Incoming &&
        sr.HasParser == tr.HasParser &&
        string.Equals(sr.Structure ?? string.Empty, tr.Structure ?? string.Empty, StringComparison.Ordinal);

    static List<(int SeedIdx, int TargetIdx)> MonotoneSubsequence(List<(int SeedIdx, int TargetIdx)> pairs)
    {
        if (pairs.Count <= 1)
            return pairs;
        pairs.Sort((a, b) => a.TargetIdx != b.TargetIdx
            ? a.TargetIdx.CompareTo(b.TargetIdx)
            : a.SeedIdx.CompareTo(b.SeedIdx));

        int n = pairs.Count;
        int[] tails = new int[n];
        int[] tail_idx = new int[n];
        int[] prev = new int[n];
        int len = 0;

        for (int i = 0; i < n; i++)
        {
            int val = pairs[i].SeedIdx;
            int lo = 0;
            int hi = len;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (tails[mid] < val)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            tails[lo] = val;
            tail_idx[lo] = i;
            prev[i] = lo > 0 ? tail_idx[lo - 1] : -1;
            if (lo == len)
                len++;
        }

        var result = new List<(int, int)>(len);
        int k = len > 0 ? tail_idx[len - 1] : -1;
        while (k >= 0)
        {
            result.Add(pairs[k]);
            k = prev[k];
        }
        result.Reverse();
        return result;
    }

    static bool AllAssigned((string Name, double Confidence)?[] assigned)
    {
        foreach (var item in assigned)
        {
            if (item is null)
                return false;
        }
        return true;
    }

    static bool IsObfuscatedLabel(string label) =>
        label.StartsWith("_i", StringComparison.Ordinal) ||
        label.StartsWith("_-", StringComparison.Ordinal);

    static string NormalizeName(MessageDirection direction, string raw)
    {
        string stripped = FlashHeaderNameResolver.Strip(raw.Trim());
        return GearthSpelling.TryGetValue((direction, stripped), out string? mapped) ? mapped : stripped;
    }

    static SeedBundle LoadSeed()
    {
        Assembly asm = typeof(Html5NameResolver).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(ResourceName);
        if (stream is null)
            return new SeedBundle(string.Empty, []);

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(stream, CompressionMode.Decompress))
            gz.CopyTo(ms);

        byte[] raw = ms.ToArray();
        string sha = Convert.ToHexStringLower(SHA256.HashData(raw));

        using JsonDocument doc = JsonDocument.Parse(raw);
        var builds = new List<SeedBuild>();
        if (doc.RootElement.TryGetProperty("builds", out JsonElement builds_el) && builds_el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement b_el in builds_el.EnumerateArray())
            {
                string build = b_el.GetProperty("build").GetString() ?? string.Empty;
                JsonElement recs_el = b_el.GetProperty("records");
                var records = new SeedRecord[recs_el.GetArrayLength()];
                int idx = 0;
                foreach (JsonElement r_el in recs_el.EnumerateArray())
                {
                    int ordinal = r_el.GetProperty("o").GetInt32();
                    bool incoming = r_el.GetProperty("d").GetInt32() == 0;
                    int id = r_el.GetProperty("i").GetInt32();
                    bool has_parser = r_el.GetProperty("p").GetInt32() != 0;
                    string? name = r_el.TryGetProperty("n", out JsonElement n_el) ? n_el.GetString() : null;
                    string? hash = r_el.TryGetProperty("h", out JsonElement h_el) ? h_el.GetString() : null;
                    string? structure = r_el.TryGetProperty("s", out JsonElement s_el) ? s_el.GetString() : null;
                    records[idx++] = new SeedRecord(ordinal, incoming, id, has_parser, name, hash, structure);
                }
                builds.Add(new SeedBuild(build, records));
            }
        }
        return new SeedBundle(sha, builds.ToArray());
    }

    sealed record SeedBundle(string Sha256, SeedBuild[] Builds);
    sealed record SeedBuild(string Build, SeedRecord[] Records);
    sealed record SeedRecord(int Ordinal, bool Incoming, int Id, bool HasParser, string? Name, string? Hash, string? Structure);
}
