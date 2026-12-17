using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Qx.ClientCatalog.Html5Headers;

internal sealed record Html5ExtractedMessage(
    int Ordinal,
    bool Incoming,
    int Id,
    string? Label,
    string? Structure,
    string? Hash,
    string Tokens,
    bool HasParser,
    int Arity,
    int Elements,
    int Loops,
    string LiteralsHash);

internal sealed record Html5BundleAnalysis(
    string? BuildId,
    string? Protocol,
    IReadOnlyList<Html5ExtractedMessage> Messages);

internal static class JsBundleAnalyzer
{
    const int MinRegistrations = 64;
    const int MinPerDirection = 16;
    const int MaxWalkDepth = 12;

    readonly record struct TextSlice(int Start, int Length)
    {
        public int End => Start + Length;
        public ReadOnlySpan<char> Span(string source) => source.AsSpan(Start, Length);
    }

    enum MemberKind
    {
        Constructor,
        Method,
        Getter,
        StaticMethod
    }

    sealed class ClassMethod
    {
        public required string Name;
        public required MemberKind Kind;
        public required TextSlice Params;
        public required TextSlice Body;
        public required TextSlice Full;
    }

    sealed class ClassInfo
    {
        public required int Index;
        public required string VarName;
        public string? InnerName;
        public string? SuperName;
        public string? Label;
        public required TextSlice Body;
        public readonly List<ClassMethod> Methods = new();
    }

    sealed class TopFunction
    {
        public required TextSlice Params;
        public required TextSlice Body;
    }

    readonly record struct RawRegistration(int Ordinal, string Field, int Id, string ClassName);

    public static Html5BundleAnalysis Analyze(string source)
    {
        var classes = new List<ClassInfo>(4096);
        var class_by_name = new Dictionary<string, int>(4096, StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(512, StringComparer.Ordinal);
        var functions = new Dictionary<string, TopFunction>(512, StringComparer.Ordinal);

        ScanTopLevel(source, classes, class_by_name, aliases, functions);

        int ResolveClass(string? name)
        {
            if (string.IsNullOrEmpty(name))
                return -1;
            string current = name;
            for (int hop = 0; hop < 8; hop++)
            {
                if (class_by_name.TryGetValue(current, out int idx))
                    return idx;
                if (!aliases.TryGetValue(current, out string? next))
                    return -1;
                current = next;
            }
            return -1;
        }

        int[] base_of = new int[classes.Count];
        Array.Fill(base_of, -1);
        for (int i = 0; i < classes.Count; i++)
            base_of[i] = ResolveClass(classes[i].SuperName);

        RegistryInfo registry = LocateRegistry(source, classes, base_of, ResolveClass);
        Dictionary<string, char> reads = DeriveReads(source, classes);
        (int event_base, int parser_param_index) = ResolveEventBase(source, classes, base_of, registry);

        var messages = new List<Html5ExtractedMessage>(registry.Registrations.Count);
        string? build_id = null;
        string? protocol = null;

        var raw_hashes = new List<string>(registry.Registrations.Count);
        var hash_counts = new Dictionary<(bool Incoming, string Hash), int>(registry.Registrations.Count);

        foreach (Registration reg in registry.Registrations)
        {
            ClassInfo cls = classes[reg.ClassIndex];
            if (reg.Incoming)
            {
                int parser_class = ResolveParserClass(source, classes, base_of, reg.ClassIndex, event_base, parser_param_index, ResolveClass);
                var walker = new ParserWalker(source, classes, base_of, functions, reads, ResolveClass);
                if (parser_class >= 0 && TryFindMethod(classes, base_of, parser_class, "parse", false, out ClassMethod? parse_method, out int owner_idx))
                    walker.Walk(parse_method!.Params, parse_method.Body, owner_idx, 0, 0);

                string tokens = walker.Tokens.ToString();
                string? structure = ToStructure(tokens, walker.Unresolved);
                string hash = ComputeHash(true, tokens, 0, 0, 0, null);
                raw_hashes.Add(hash);
                (bool, string) hk = (true, hash);
                hash_counts[hk] = hash_counts.GetValueOrDefault(hk) + 1;

                messages.Add(new Html5ExtractedMessage(
                    reg.Ordinal,
                    true,
                    reg.Id,
                    cls.Label,
                    structure,
                    hash,
                    tokens,
                    parser_class >= 0,
                    0,
                    0,
                    walker.Loops,
                    string.Empty));
            }
            else
            {
                int arity = 0;
                int elements = 0;
                int loops = 0;
                var literals = new List<string>();

                if (TryFindConstructor(classes, base_of, reg.ClassIndex, out ClassMethod? ctor))
                {
                    arity = CountParams(source, ctor!.Params);
                    WalkComposerBody(source, ctor.Body, ref elements, ref loops, literals);
                }
                if (TryFindMethod(classes, base_of, reg.ClassIndex, registry.ComposerMethod, false, out ClassMethod? get_arr, out _))
                    WalkComposerBody(source, get_arr!.Body, ref elements, ref loops, literals);

                foreach (string lit in literals)
                {
                    if (build_id is null && LooksLikeBuildId(lit))
                        build_id = lit;
                    else if (protocol is null && LooksLikeProtocol(lit))
                        protocol = lit;
                }

                string hash = ComputeHash(false, string.Empty, arity, elements, loops, literals);
                string lit_hash = literals.Count == 0 ? string.Empty : ComputeLiteralsHash(literals);
                raw_hashes.Add(hash);
                (bool, string) hk = (false, hash);
                hash_counts[hk] = hash_counts.GetValueOrDefault(hk) + 1;

                messages.Add(new Html5ExtractedMessage(
                    reg.Ordinal,
                    false,
                    reg.Id,
                    cls.Label,
                    null,
                    hash,
                    string.Empty,
                    false,
                    arity,
                    elements,
                    loops,
                    lit_hash));
            }
        }

        if (build_id is null)
            build_id = FindBuildIdInSource(source);
        if (protocol is null)
            protocol = FindProtocolInSource(source);

        for (int i = 0; i < messages.Count; i++)
        {
            Html5ExtractedMessage msg = messages[i];
            if (msg.Hash is not null && hash_counts.GetValueOrDefault((msg.Incoming, msg.Hash)) != 1)
                messages[i] = msg with { Hash = null };
        }

        return new Html5BundleAnalysis(build_id, protocol, messages);
    }

    static void ScanTopLevel(
        string source,
        List<ClassInfo> classes,
        Dictionary<string, int> class_by_name,
        Dictionary<string, string> aliases,
        Dictionary<string, TopFunction> functions)
    {
        int len = source.Length;
        int pos = 0;
        string? prev_ident = null;
        bool prev_was_assign = false;
        bool prev_was_var_decl = false;
        char last_punct = ';';

        while (pos < len)
        {
            char c = source[pos];
            if (char.IsWhiteSpace(c))
            {
                pos++;
                continue;
            }
            if (c == '\'' || c == '"' || c == '`')
            {
                pos = SkipStringOrTemplate(source, pos);
                prev_ident = null;
                prev_was_assign = false;
                last_punct = 's';
                continue;
            }
            if (c == '/' && pos + 1 < len)
            {
                char next = source[pos + 1];
                if (next == '/')
                {
                    pos = SkipLineComment(source, pos);
                    continue;
                }
                if (next == '*')
                {
                    pos = SkipBlockComment(source, pos);
                    continue;
                }
                if (CanStartRegex(last_punct))
                {
                    pos = SkipRegex(source, pos);
                    prev_ident = null;
                    prev_was_assign = false;
                    last_punct = 'r';
                    continue;
                }
            }

            if (IsIdentStart(c))
            {
                int start = pos;
                pos = ScanIdentEnd(source, pos);
                ReadOnlySpan<char> word = source.AsSpan(start, pos - start);

                if (word.SequenceEqual("class"))
                {
                    int p = SkipWsAndComments(source, pos);
                    string? inner_name = null;
                    string? super_name = null;

                    if (p < len && IsIdentStart(source[p]))
                    {
                        int id_start = p;
                        int id_end = ScanIdentEnd(source, p);
                        ReadOnlySpan<char> id_word = source.AsSpan(id_start, id_end - id_start);
                        if (!id_word.SequenceEqual("extends"))
                        {
                            inner_name = id_word.ToString();
                            p = SkipWsAndComments(source, id_end);
                        }
                    }

                    if (p + 7 <= len && source.AsSpan(p, 7).SequenceEqual("extends") &&
                        (p + 7 == len || !IsIdentPart(source[p + 7])))
                    {
                        p = SkipWsAndComments(source, p + 7);
                        if (p < len && IsIdentStart(source[p]))
                        {
                            int s_start = p;
                            int s_end = ScanIdentEnd(source, p);
                            super_name = source.Substring(s_start, s_end - s_start);
                            p = SkipWsAndComments(source, s_end);
                            while (p < len && source[p] == '.')
                            {
                                p = SkipWsAndComments(source, p + 1);
                                if (p < len && IsIdentStart(source[p]))
                                {
                                    int sub_end = ScanIdentEnd(source, p);
                                    super_name = source.Substring(p, sub_end - p);
                                    p = SkipWsAndComments(source, sub_end);
                                }
                            }
                        }
                    }

                    if (p < len && source[p] == '{')
                    {
                        int body_end = FindMatchingDelimiter(source, p, '{', '}');
                        if (body_end > p)
                        {
                            string var_name = prev_was_assign && prev_ident is not null
                                ? prev_ident
                                : (inner_name ?? $"__anon_{classes.Count}");
                            var info = new ClassInfo
                            {
                                Index = classes.Count,
                                VarName = var_name,
                                InnerName = inner_name,
                                SuperName = super_name,
                                Body = new TextSlice(p + 1, body_end - p - 1)
                            };
                            ParseClassMembers(source, info);
                            classes.Add(info);
                            class_by_name[var_name] = info.Index;
                            if (inner_name is not null)
                                class_by_name.TryAdd(inner_name, info.Index);

                            pos = body_end + 1;
                            prev_ident = null;
                            prev_was_assign = false;
                            prev_was_var_decl = false;
                            last_punct = '}';
                            continue;
                        }
                    }
                }
                else if (word.SequenceEqual("function"))
                {
                    int p = SkipWsAndComments(source, pos);
                    string? fn_name = null;
                    if (p < len && IsIdentStart(source[p]))
                    {
                        int fn_end = ScanIdentEnd(source, p);
                        fn_name = source.Substring(p, fn_end - p);
                        p = SkipWsAndComments(source, fn_end);
                    }
                    else if (prev_was_assign && prev_ident is not null)
                    {
                        fn_name = prev_ident;
                    }
                    if (fn_name is not null && p < len && source[p] == '(')
                    {
                        int params_end = FindMatchingDelimiter(source, p, '(', ')');
                        int body_start = params_end > p ? SkipWsAndComments(source, params_end + 1) : -1;
                        if (body_start >= 0 && body_start < len && source[body_start] == '{')
                        {
                            int body_end = FindMatchingDelimiter(source, body_start, '{', '}');
                            if (body_end > body_start)
                            {
                                functions.TryAdd(fn_name, new TopFunction
                                {
                                    Params = new TextSlice(p + 1, params_end - p - 1),
                                    Body = new TextSlice(body_start + 1, body_end - body_start - 1)
                                });
                            }
                        }
                    }
                }
                else if (word.SequenceEqual("var") || word.SequenceEqual("let") || word.SequenceEqual("const"))
                {
                    prev_was_var_decl = true;
                    prev_ident = null;
                    prev_was_assign = false;
                    last_punct = 'k';
                    continue;
                }
                else
                {
                    if (prev_was_assign && prev_ident is not null && prev_was_var_decl)
                    {
                        int next_p = SkipWsAndComments(source, pos);
                        if (next_p < len && (source[next_p] == ',' || source[next_p] == ';'))
                            aliases.TryAdd(prev_ident, word.ToString());
                    }
                    prev_ident = word.ToString();
                    prev_was_assign = false;
                    last_punct = word.SequenceEqual("return") || word.SequenceEqual("typeof") ||
                        word.SequenceEqual("new") || word.SequenceEqual("case") ||
                        word.SequenceEqual("throw") || word.SequenceEqual("in") ||
                        word.SequenceEqual("of") || word.SequenceEqual("yield")
                        ? 'k'
                        : 'i';
                    continue;
                }
            }

            if (c == '=' && (pos + 1 >= len || source[pos + 1] != '=' && source[pos + 1] != '>') &&
                (pos == 0 || source[pos - 1] != '!' && source[pos - 1] != '=' && source[pos - 1] != '<' && source[pos - 1] != '>'))
            {
                prev_was_assign = prev_ident is not null;
                last_punct = '=';
                pos++;
                continue;
            }

            if (c == ';')
            {
                prev_ident = null;
                prev_was_assign = false;
                prev_was_var_decl = false;
            }
            else if (c == ',')
            {
                prev_ident = null;
                prev_was_assign = false;
            }
            else if (c == '(' || c == '[' || c == '{' || c == '?' || c == ':' || c == '!' || c == '&' || c == '|' || c == '+' || c == '-' || c == '*' || c == '%' || c == '<' || c == '>' || c == '^' || c == '~')
            {
                prev_ident = null;
                prev_was_assign = false;
            }

            last_punct = c;
            pos++;
        }
    }

    static void ParseClassMembers(string source, ClassInfo cls)
    {
        int pos = cls.Body.Start;
        int end = cls.Body.End;

        while (pos < end)
        {
            pos = SkipWsAndComments(source, pos, end);
            if (pos >= end)
                break;

            if (source[pos] == ';')
            {
                pos++;
                continue;
            }

            int member_start = pos;
            bool is_static = false;
            bool is_get = false;
            bool is_set = false;

            if (TryReadKeyword(source, ref pos, end, "static"))
            {
                is_static = true;
                pos = SkipWsAndComments(source, pos, end);
                if (pos < end && source[pos] == '{')
                {
                    int blk_end = FindMatchingDelimiter(source, pos, '{', '}', end);
                    if (blk_end < 0)
                        break;
                    if (cls.Label is null)
                        cls.Label = TryExtractNameLabel(source, pos + 1, blk_end);
                    pos = blk_end + 1;
                    continue;
                }
            }

            if (TryReadKeyword(source, ref pos, end, "async"))
                pos = SkipWsAndComments(source, pos, end);

            if (TryReadKeyword(source, ref pos, end, "get"))
            {
                int probe = SkipWsAndComments(source, pos, end);
                if (probe < end && source[probe] != '(' && source[probe] != '=' && source[probe] != ';')
                {
                    is_get = true;
                    pos = probe;
                }
                else
                {
                    pos -= 3;
                }
            }
            else if (TryReadKeyword(source, ref pos, end, "set"))
            {
                int probe = SkipWsAndComments(source, pos, end);
                if (probe < end && source[probe] != '(' && source[probe] != '=' && source[probe] != ';')
                {
                    is_set = true;
                    pos = probe;
                }
                else
                {
                    pos -= 3;
                }
            }

            if (pos < end && source[pos] == '*')
                pos = SkipWsAndComments(source, pos + 1, end);

            string? name = ReadMemberKey(source, ref pos, end);
            if (name is null)
            {
                pos = SkipToNextMember(source, pos + 1, end);
                continue;
            }

            pos = SkipWsAndComments(source, pos, end);
            if (pos < end && source[pos] == '(')
            {
                int params_end = FindMatchingDelimiter(source, pos, '(', ')', end);
                if (params_end < 0)
                    break;
                int body_start = SkipWsAndComments(source, params_end + 1, end);
                if (body_start < end && source[body_start] == '{')
                {
                    int body_end = FindMatchingDelimiter(source, body_start, '{', '}', end);
                    if (body_end < 0)
                        break;
                    if (!is_set)
                    {
                        MemberKind kind = name == "constructor" && !is_static && !is_get
                            ? MemberKind.Constructor
                            : is_get
                                ? MemberKind.Getter
                                : is_static
                                    ? MemberKind.StaticMethod
                                    : MemberKind.Method;
                        cls.Methods.Add(new ClassMethod
                        {
                            Name = name,
                            Kind = kind,
                            Params = new TextSlice(pos + 1, params_end - pos - 1),
                            Body = new TextSlice(body_start + 1, body_end - body_start - 1),
                            Full = new TextSlice(member_start, body_end - member_start + 1)
                        });
                    }
                    pos = body_end + 1;
                    continue;
                }
            }

            pos = SkipFieldInitializer(source, pos, end);
        }
    }

    static string? TryExtractNameLabel(string source, int start, int end)
    {
        int idx = source.IndexOf("(this,\"", start, end - start, StringComparison.Ordinal);
        char quote = '"';
        if (idx < 0)
        {
            idx = source.IndexOf("(this,'", start, end - start, StringComparison.Ordinal);
            quote = '\'';
        }
        if (idx < 0)
            return null;
        int str_start = idx + 7;
        int str_end = str_start;
        while (str_end < end && source[str_end] != quote)
        {
            if (source[str_end] == '\\')
                str_end++;
            str_end++;
        }
        if (str_end >= end || str_end == str_start)
            return null;
        return source.Substring(str_start, str_end - str_start);
    }

    sealed record Registration(int Ordinal, bool Incoming, int Id, int ClassIndex);

    sealed record RegistryInfo(
        int ClassIndex,
        string EventField,
        string ComposerField,
        string ComposerMethod,
        List<string> ParserGetters,
        List<Registration> Registrations);

    static RegistryInfo LocateRegistry(
        string source,
        List<ClassInfo> classes,
        int[] base_of,
        Func<string?, int> resolve_class)
    {
        RegistryInfo? found = null;

        foreach (ClassInfo cls in classes)
        {
            ClassMethod? ctor = cls.Methods.FirstOrDefault(m => m.Kind == MemberKind.Constructor);
            if (ctor is null || ctor.Body.Length < 200)
                continue;

            List<RawRegistration> raw = ReadRegistrations(source, ctor.Body);
            if (raw.Count < MinRegistrations)
                continue;

            RegistryInfo? classified = TryClassifyRegistry(cls.Index, raw, classes, base_of, resolve_class);
            if (classified is not null)
            {
                if (found is not null)
                    throw new InvalidDataException("Multiple HTML5 message registries found.");
                found = classified;
            }
        }

        if (found is null)
            throw new InvalidDataException("No HTML5 message registry found in bundle.");
        return found;
    }

    static List<RawRegistration> ReadRegistrations(string source, TextSlice body)
    {
        var result = new List<RawRegistration>();
        int pos = body.Start;
        int end = body.End;

        while (pos < end)
        {
            int idx = source.IndexOf("this.", pos, end - pos, StringComparison.Ordinal);
            if (idx < 0)
                break;
            pos = idx + 5;
            if (pos >= end || !IsIdentStart(source[pos]))
                continue;
            int f_end = ScanIdentEnd(source, pos, end);
            string field = source.Substring(pos, f_end - pos);
            int p = SkipWsAndComments(source, f_end, end);
            if (p >= end || source[p] != '[')
                continue;
            p = SkipWsAndComments(source, p + 1, end);
            if (!TryReadJsHeaderId(source, ref p, end, out int id))
                continue;
            p = SkipWsAndComments(source, p, end);
            if (p >= end || source[p] != ']')
                continue;
            p = SkipWsAndComments(source, p + 1, end);
            if (p >= end || source[p] != '=' || (p + 1 < end && source[p + 1] == '='))
                continue;
            p = SkipWsAndComments(source, p + 1, end);
            if (p >= end || !IsIdentStart(source[p]))
                continue;
            int rhs_end = ScanIdentEnd(source, p, end);
            string class_name = source.Substring(p, rhs_end - p);
            int after = SkipWsAndComments(source, rhs_end, end);
            if (after < end && source[after] is not (',' or ';' or '}' or ')'))
                continue;

            result.Add(new RawRegistration(result.Count, field, id, class_name));
            pos = rhs_end;
        }
        return result;
    }

    static bool TryReadJsHeaderId(string source, ref int pos, int end, out int id)
    {
        id = 0;
        int start = pos;
        if (start >= end || !char.IsAsciiDigit(source[start]))
            return false;

        if (source[start] == '0' && start + 2 < end && (source[start + 1] == 'x' || source[start + 1] == 'X'))
        {
            int p = start + 2;
            while (p < end && Uri.IsHexDigit(source[p]))
                p++;
            if (p == start + 2)
                return false;
            if (!int.TryParse(source.AsSpan(start + 2, p - start - 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int hex))
                return false;
            if (hex < 0 || hex > ushort.MaxValue)
                return false;
            pos = p;
            id = hex;
            return true;
        }

        int cur = start;
        while (cur < end && char.IsAsciiDigit(source[cur]))
            cur++;
        bool is_float = false;
        if (cur < end && source[cur] == '.')
        {
            is_float = true;
            cur++;
            while (cur < end && char.IsAsciiDigit(source[cur]))
                cur++;
        }
        if (cur < end && (source[cur] == 'e' || source[cur] == 'E'))
        {
            is_float = true;
            cur++;
            if (cur < end && (source[cur] == '+' || source[cur] == '-'))
                cur++;
            int exp_start = cur;
            while (cur < end && char.IsAsciiDigit(source[cur]))
                cur++;
            if (cur == exp_start)
                return false;
        }

        ReadOnlySpan<char> slice = source.AsSpan(start, cur - start);
        if (!is_float)
        {
            if (!int.TryParse(slice, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed < 0 || parsed > ushort.MaxValue)
                return false;
            pos = cur;
            id = parsed;
            return true;
        }

        if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            return false;
        if (!double.IsFinite(d) || d < 0 || d > ushort.MaxValue || Math.Truncate(d) != d)
            return false;
        pos = cur;
        id = (int)d;
        return true;
    }

    static RegistryInfo? TryClassifyRegistry(
        int registry_class,
        List<RawRegistration> raw,
        List<ClassInfo> classes,
        int[] base_of,
        Func<string?, int> resolve_class)
    {
        var fields = new List<string>(2);
        foreach (RawRegistration r in raw)
        {
            if (!fields.Contains(r.Field, StringComparer.Ordinal))
            {
                fields.Add(r.Field);
                if (fields.Count > 2)
                    return null;
            }
        }
        if (fields.Count != 2)
            return null;

        int[] resolved = new int[raw.Count];
        HashSet<string>?[] common_methods = [null, null];
        HashSet<string>[] any_methods = [new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
        HashSet<string>?[] common_getters = [null, null];
        HashSet<string>[] any_getters = [new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
        int[] counts = [0, 0];

        for (int i = 0; i < raw.Count; i++)
        {
            int cls_idx = resolve_class(raw[i].ClassName);
            if (cls_idx < 0)
                return null;
            resolved[i] = cls_idx;

            var m_set = new HashSet<string>(StringComparer.Ordinal);
            var g_set = new HashSet<string>(StringComparer.Ordinal);
            int cur = cls_idx;
            for (int depth = 0; cur >= 0 && depth < 16; depth++)
            {
                foreach (ClassMethod m in classes[cur].Methods)
                {
                    if (m.Kind == MemberKind.Method)
                        m_set.Add(m.Name);
                    else if (m.Kind == MemberKind.Getter)
                        g_set.Add(m.Name);
                }
                cur = base_of[cur];
            }

            int slot = raw[i].Field == fields[1] ? 1 : 0;
            counts[slot]++;
            any_methods[slot].UnionWith(m_set);
            any_getters[slot].UnionWith(g_set);
            if (common_methods[slot] is null)
                common_methods[slot] = m_set;
            else
                common_methods[slot]!.IntersectWith(m_set);
            if (common_getters[slot] is null)
                common_getters[slot] = g_set;
            else
                common_getters[slot]!.IntersectWith(g_set);
        }

        int composer_slot = -1;
        int event_slot = -1;
        List<string>? composer_methods = null;
        List<string>? parser_getters = null;

        for (int c_slot = 0; c_slot < 2; c_slot++)
        {
            int e_slot = 1 - c_slot;
            if (counts[c_slot] < MinPerDirection || counts[e_slot] < MinPerDirection)
                continue;
            var excl_m = (common_methods[c_slot] ?? []).Where(m => !any_methods[e_slot].Contains(m)).ToList();
            var excl_g = (common_getters[e_slot] ?? []).Where(g => !any_getters[c_slot].Contains(g)).ToList();
            if (excl_m.Count > 0 && excl_g.Count > 0)
            {
                if (composer_slot >= 0)
                    return null;
                composer_slot = c_slot;
                event_slot = e_slot;
                composer_methods = RankNames(excl_m, "getMessageArray");
                parser_getters = RankNames(excl_g, "parserClass");
            }
        }

        if (composer_slot < 0 || composer_methods is null || parser_getters is null)
            return null;

        string event_field = fields[event_slot];
        string composer_field = fields[composer_slot];
        string composer_method = composer_methods[0];

        var seen_ids = new HashSet<(bool, int)>();
        var seen_classes = new HashSet<int>();
        var registrations = new List<Registration>(raw.Count);

        for (int i = 0; i < raw.Count; i++)
        {
            bool incoming = raw[i].Field == event_field;
            if (!seen_ids.Add((incoming, raw[i].Id)))
                return null;
            if (!seen_classes.Add(resolved[i]))
                return null;
            registrations.Add(new Registration(raw[i].Ordinal, incoming, raw[i].Id, resolved[i]));
        }

        return new RegistryInfo(registry_class, event_field, composer_field, composer_method, parser_getters, registrations);
    }

    static List<string> RankNames(List<string> names, string preferred)
    {
        names.Sort(StringComparer.Ordinal);
        int idx = names.IndexOf(preferred);
        if (idx > 0)
        {
            names.RemoveAt(idx);
            names.Insert(0, preferred);
        }
        return names;
    }

    static Dictionary<string, char> DeriveReads(string source, List<ClassInfo> classes)
    {
        var reads = new Dictionary<string, char>(StringComparer.Ordinal)
        {
            ["readBoolean"] = 'b',
            ["readShort"] = 'h',
            ["readByte"] = 'B',
            ["readFloat"] = 'f',
            ["readDouble"] = 'd',
            ["readInteger"] = 'i',
            ["readString"] = 's',
            ["readLong"] = 'l'
        };

        foreach (ClassInfo cls in classes)
        {
            bool has_bool = false;
            bool has_short = false;
            foreach (ClassMethod m in cls.Methods)
            {
                if (m.Name == "readBoolean")
                    has_bool = true;
                else if (m.Name == "readShort")
                    has_short = true;
            }
            if (!has_bool || !has_short)
                continue;

            foreach (ClassMethod m in cls.Methods)
            {
                if (!m.Name.StartsWith("_r", StringComparison.Ordinal))
                    continue;
                ReadOnlySpan<char> full = m.Full.Span(source);
                if (CountOccurrences(full, ".readUnsignedInt()") == 2)
                    reads[m.Name] = 'l';
                else if (ForwardsTo(full, "readUTF"))
                    reads[m.Name] = 's';
                else if (ForwardsTo(full, "readInt"))
                    reads[m.Name] = 'i';
            }
        }
        return reads;
    }

    static bool ForwardsTo(ReadOnlySpan<char> full, string target)
    {
        int i = 0;
        while (i < full.Length && (char.IsLetterOrDigit(full[i]) || full[i] == '_'))
            i++;
        if (i == 0)
            return false;
        ReadOnlySpan<char> rest = full[i..];
        const string prefix = "(){return this.";
        if (!rest.StartsWith(prefix))
            return false;
        rest = rest[prefix.Length..];
        if (rest.Length > 0 && rest[0] == '#')
            rest = rest[1..];
        int f = 0;
        while (f < rest.Length && (char.IsLetterOrDigit(rest[f]) || rest[f] == '_'))
            f++;
        if (f == 0)
            return false;
        rest = rest[f..];
        if (rest.Length < target.Length + 4 || rest[0] != '.')
            return false;
        rest = rest[1..];
        return rest.StartsWith(target) && rest[target.Length..].SequenceEqual("()}");
    }

    static int CountOccurrences(ReadOnlySpan<char> text, ReadOnlySpan<char> needle)
    {
        int count = 0;
        int pos = 0;
        while (pos < text.Length)
        {
            int idx = text[pos..].IndexOf(needle);
            if (idx < 0)
                break;
            count++;
            pos += idx + needle.Length;
        }
        return count;
    }

    static (int EventBase, int ParserParamIndex) ResolveEventBase(
        string source,
        List<ClassInfo> classes,
        int[] base_of,
        RegistryInfo registry)
    {
        HashSet<int> bases = new();
        foreach (Registration reg in registry.Registrations)
        {
            if (!reg.Incoming)
                continue;
            int root = reg.ClassIndex;
            while (base_of[root] >= 0)
                root = base_of[root];
            bases.Add(root);
        }
        if (bases.Count == 0)
            return (-1, -1);

        int event_base = bases.First();
        ClassInfo base_cls = classes[event_base];

        string? field_name = null;
        foreach (string getter_name in registry.ParserGetters)
        {
            ClassMethod? getter = base_cls.Methods.FirstOrDefault(m => m.Kind == MemberKind.Getter && m.Name == getter_name);
            if (getter is null)
                continue;
            ReadOnlySpan<char> body = getter.Body.Span(source).Trim();
            int idx = body.IndexOf("this.");
            if (idx >= 0)
            {
                int s = idx + 5;
                int e = s;
                while (e < body.Length && IsIdentPart(body[e]))
                    e++;
                if (e > s)
                {
                    field_name = body[s..e].ToString();
                    break;
                }
            }
        }

        if (field_name is null)
            return (event_base, 1);

        ClassMethod? ctor = base_cls.Methods.FirstOrDefault(m => m.Kind == MemberKind.Constructor);
        if (ctor is null)
            return (event_base, 1);

        List<string> ctor_params = SplitParamNames(source, ctor.Params);
        string assign_needle = $"this.{field_name}=";
        ReadOnlySpan<char> ctor_body = ctor.Body.Span(source);
        int assign_idx = ctor_body.IndexOf(assign_needle);
        if (assign_idx >= 0)
        {
            int s = assign_idx + assign_needle.Length;
            while (s < ctor_body.Length && char.IsWhiteSpace(ctor_body[s]))
                s++;
            int e = s;
            while (e < ctor_body.Length && IsIdentPart(ctor_body[e]))
                e++;
            if (e > s)
            {
                string param_name = ctor_body[s..e].ToString();
                int p_idx = ctor_params.IndexOf(param_name);
                if (p_idx >= 0)
                    return (event_base, p_idx);
            }
        }

        return (event_base, 1);
    }

    static int ResolveParserClass(
        string source,
        List<ClassInfo> classes,
        int[] base_of,
        int event_class,
        int event_base,
        int parser_param_index,
        Func<string?, int> resolve_class)
    {
        int cur = event_class;
        int param_index = parser_param_index;

        for (int step = 0; step < 8 && cur >= 0; step++)
        {
            if (cur == event_base)
                return -1;

            ClassMethod? ctor = classes[cur].Methods.FirstOrDefault(m => m.Kind == MemberKind.Constructor);
            if (ctor is null)
            {
                cur = base_of[cur];
                continue;
            }

            List<string>? super_args = ExtractSuperCallArgs(source, ctor.Body);
            if (super_args is null || param_index < 0 || param_index >= super_args.Count)
                return -1;

            string arg = super_args[param_index].Trim();
            int direct = resolve_class(arg);
            if (direct >= 0 && HasParseMethod(classes, base_of, direct))
                return direct;

            List<string> ctor_params = SplitParamNames(source, ctor.Params);
            int forwarded = ctor_params.IndexOf(arg);
            if (forwarded >= 0)
            {
                param_index = forwarded;
                cur = base_of[cur];
                continue;
            }
            return -1;
        }
        return -1;
    }

    static bool HasParseMethod(List<ClassInfo> classes, int[] base_of, int class_index) =>
        TryFindMethod(classes, base_of, class_index, "parse", false, out _, out _);

    static bool TryFindMethod(
        List<ClassInfo> classes,
        int[] base_of,
        int class_index,
        string name,
        bool is_static,
        out ClassMethod? found,
        out int owner)
    {
        MemberKind target_kind = is_static ? MemberKind.StaticMethod : MemberKind.Method;
        int cur = class_index;
        for (int depth = 0; cur >= 0 && depth < 16; depth++)
        {
            foreach (ClassMethod m in classes[cur].Methods)
            {
                if (m.Kind == target_kind && m.Name == name)
                {
                    found = m;
                    owner = cur;
                    return true;
                }
            }
            cur = base_of[cur];
        }
        found = null;
        owner = -1;
        return false;
    }

    static bool TryFindConstructor(
        List<ClassInfo> classes,
        int[] base_of,
        int class_index,
        out ClassMethod? found)
    {
        int cur = class_index;
        for (int depth = 0; cur >= 0 && depth < 16; depth++)
        {
            foreach (ClassMethod m in classes[cur].Methods)
            {
                if (m.Kind == MemberKind.Constructor)
                {
                    found = m;
                    return true;
                }
            }
            cur = base_of[cur];
        }
        found = null;
        return false;
    }

    static List<string>? ExtractSuperCallArgs(string source, TextSlice body)
    {
        int pos = body.Start;
        int end = body.End;
        while (pos < end)
        {
            int idx = source.IndexOf("super", pos, end - pos, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            bool left_ok = idx == body.Start || !IsIdentPart(source[idx - 1]);
            int after = SkipWsAndComments(source, idx + 5, end);
            if (left_ok && after < end && source[after] == '(')
            {
                int close = FindMatchingDelimiter(source, after, '(', ')', end);
                if (close > after)
                    return SplitTopLevelComma(source, after + 1, close);
            }
            pos = idx + 5;
        }
        return null;
    }

    static List<string> SplitParamNames(string source, TextSlice slice)
    {
        List<string> raw = SplitTopLevelComma(source, slice.Start, slice.End);
        for (int i = 0; i < raw.Count; i++)
        {
            string s = raw[i].Trim();
            if (s.StartsWith("...", StringComparison.Ordinal))
                s = s[3..].Trim();
            int eq = s.IndexOf('=');
            if (eq >= 0)
                s = s[..eq].Trim();
            raw[i] = s;
        }
        return raw;
    }

    static int CountParams(string source, TextSlice slice)
    {
        ReadOnlySpan<char> span = slice.Span(source).Trim();
        if (span.IsEmpty)
            return 0;
        return SplitTopLevelComma(source, slice.Start, slice.End).Count;
    }

    static List<string> SplitTopLevelComma(string source, int start, int end)
    {
        var items = new List<string>();
        int pos = start;
        int item_start = start;
        int paren = 0;
        int bracket = 0;
        int brace = 0;

        while (pos < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`')
            {
                pos = SkipStringOrTemplate(source, pos, end);
                continue;
            }
            if (c == '/' && pos + 1 < end && (source[pos + 1] == '/' || source[pos + 1] == '*'))
            {
                pos = source[pos + 1] == '/' ? SkipLineComment(source, pos, end) : SkipBlockComment(source, pos, end);
                continue;
            }
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (c == ',' && paren == 0 && bracket == 0 && brace == 0)
            {
                items.Add(source.Substring(item_start, pos - item_start).Trim());
                item_start = pos + 1;
            }
            pos++;
        }

        string tail = source.Substring(item_start, end - item_start).Trim();
        if (tail.Length > 0 || items.Count > 0)
            items.Add(tail);
        return items;
    }

    static void WalkComposerBody(
        string source,
        TextSlice body,
        ref int elements,
        ref int loops,
        List<string> literals)
    {
        int pos = body.Start;
        int end = body.End;
        char last_punct = ';';

        while (pos < end)
        {
            char c = source[pos];
            if (char.IsWhiteSpace(c))
            {
                pos++;
                continue;
            }
            if (c == '\'' || c == '"')
            {
                int next = SkipStringOrTemplate(source, pos, end);
                literals.Add(UnescapeJsString(source, pos + 1, Math.Max(pos + 1, next - 1)));
                pos = next;
                last_punct = 's';
                continue;
            }
            if (c == '`')
            {
                pos = SkipStringOrTemplate(source, pos, end);
                last_punct = 's';
                continue;
            }
            if (c == '/' && pos + 1 < end)
            {
                if (source[pos + 1] == '/') { pos = SkipLineComment(source, pos, end); continue; }
                if (source[pos + 1] == '*') { pos = SkipBlockComment(source, pos, end); continue; }
                if (CanStartRegex(last_punct)) { pos = SkipRegex(source, pos, end); last_punct = 'r'; continue; }
            }
            if (c == '[')
            {
                bool is_array_literal = last_punct is ';' or ',' or '=' or '(' or '[' or '{' or ':' or '?' or '!' or '&' or '|' or '+' or '-' or 'k';
                if (is_array_literal)
                {
                    int close = FindMatchingDelimiter(source, pos, '[', ']', end);
                    if (close > pos)
                    {
                        if (!source.AsSpan(pos + 1, close - pos - 1).Trim().IsEmpty)
                            elements += SplitTopLevelComma(source, pos + 1, close).Count;
                    }
                }
                last_punct = '[';
                pos++;
                continue;
            }
            if (IsIdentStart(c))
            {
                int start = pos;
                pos = ScanIdentEnd(source, pos, end);
                ReadOnlySpan<char> word = source.AsSpan(start, pos - start);

                if (word.SequenceEqual("function"))
                {
                    int p = SkipWsAndComments(source, pos, end);
                    if (p < end && IsIdentStart(source[p]))
                        p = SkipWsAndComments(source, ScanIdentEnd(source, p, end), end);
                    if (p < end && source[p] == '(')
                    {
                        int pe = FindMatchingDelimiter(source, p, '(', ')', end);
                        int bs = pe > p ? SkipWsAndComments(source, pe + 1, end) : -1;
                        if (bs >= 0 && bs < end && source[bs] == '{')
                        {
                            int be = FindMatchingDelimiter(source, bs, '{', '}', end);
                            if (be > bs) { pos = be + 1; last_punct = '}'; continue; }
                        }
                    }
                }
                else if (word.SequenceEqual("for") || word.SequenceEqual("while") || word.SequenceEqual("do"))
                {
                    loops++;
                    last_punct = 'k';
                    continue;
                }
                else if (word.SequenceEqual("push") && last_punct == '.')
                {
                    int p = SkipWsAndComments(source, pos, end);
                    if (p < end && source[p] == '(')
                    {
                        int close = FindMatchingDelimiter(source, p, '(', ')', end);
                        if (close > p && !source.AsSpan(p + 1, close - p - 1).Trim().IsEmpty)
                            elements += SplitTopLevelComma(source, p + 1, close).Count;
                    }
                }
                else if (word.SequenceEqual("return") || word.SequenceEqual("throw") || word.SequenceEqual("yield") ||
                    word.SequenceEqual("case") || word.SequenceEqual("new") || word.SequenceEqual("typeof"))
                {
                    last_punct = 'k';
                    continue;
                }

                last_punct = 'i';
                continue;
            }

            if (c == '=' && pos + 1 < end && source[pos + 1] == '>')
            {
                int bs = SkipWsAndComments(source, pos + 2, end);
                if (bs < end && source[bs] == '{')
                {
                    int be = FindMatchingDelimiter(source, bs, '{', '}', end);
                    if (be > bs) { pos = be + 1; last_punct = '}'; continue; }
                }
                pos += 2;
                last_punct = '>';
                continue;
            }

            last_punct = c;
            pos++;
        }
    }

    sealed class ParserWalker
    {
        readonly string _source;
        readonly List<ClassInfo> _classes;
        readonly int[] _base_of;
        readonly Dictionary<string, TopFunction> _functions;
        readonly Dictionary<string, char> _reads;
        readonly Func<string?, int> _resolve_class;
        readonly HashSet<int> _active = new();

        public readonly StringBuilder Tokens = new(64);
        public int Loops;
        public int Unresolved;

        public ParserWalker(
            string source,
            List<ClassInfo> classes,
            int[] base_of,
            Dictionary<string, TopFunction> functions,
            Dictionary<string, char> reads,
            Func<string?, int> resolve_class)
        {
            _source = source;
            _classes = classes;
            _base_of = base_of;
            _functions = functions;
            _reads = reads;
            _resolve_class = resolve_class;
        }

        sealed class Frame
        {
            public required int Owner;
            public required HashSet<string> Wrappers;
            public readonly List<int> Constructed = new();
            public int Conditional;
        }

        public void Walk(TextSlice params_slice, TextSlice body_slice, int owner, int depth, int wrapper_index)
        {
            if (depth > MaxWalkDepth || !_active.Add(body_slice.Start))
                return;

            var wrappers = new HashSet<string>(StringComparer.Ordinal);
            List<string> pnames = SplitParamNames(_source, params_slice);
            if (wrapper_index >= 0 && wrapper_index < pnames.Count && pnames[wrapper_index].Length > 0)
                wrappers.Add(pnames[wrapper_index]);

            var frame = new Frame { Owner = owner, Wrappers = wrappers };
            WalkStatementList(body_slice.Start, body_slice.End, frame, depth);
            _active.Remove(body_slice.Start);
        }

        void WalkWith(TextSlice params_slice, TextSlice body_slice, int owner, int depth, int wrapper_index, bool conditional)
        {
            if (conditional)
                Tokens.Append('?');
            Tokens.Append('(');
            Walk(params_slice, body_slice, owner, depth + 1, wrapper_index);
            Tokens.Append(')');
        }

        void WalkStatementList(int start, int end, Frame frame, int depth)
        {
            int pos = start;
            while (pos < end)
            {
                pos = SkipWsAndComments(_source, pos, end);
                if (pos >= end)
                    break;
                pos = WalkSingleStatement(pos, end, frame, depth);
            }
        }

        int WalkSingleStatement(int pos, int end, Frame frame, int depth)
        {
            pos = SkipWsAndComments(_source, pos, end);
            if (pos >= end)
                return end;

            char c = _source[pos];
            if (c == ';')
                return pos + 1;
            if (c == '{')
            {
                int close = FindMatchingDelimiter(_source, pos, '{', '}', end);
                if (close < 0)
                    return end;
                WalkStatementList(pos + 1, close, frame, depth);
                return close + 1;
            }

            if (IsIdentStart(c))
            {
                int w_end = ScanIdentEnd(_source, pos, end);
                ReadOnlySpan<char> word = _source.AsSpan(pos, w_end - pos);

                if (word.SequenceEqual("if"))
                {
                    int p = SkipWsAndComments(_source, w_end, end);
                    if (p < end && _source[p] == '(')
                    {
                        int close = FindMatchingDelimiter(_source, p, '(', ')', end);
                        if (close > p)
                        {
                            WalkExpression(p + 1, close, frame, depth);
                            frame.Conditional++;
                            int after = WalkSingleStatement(close + 1, end, frame, depth);
                            int probe = SkipWsAndComments(_source, after, end);
                            if (TryReadKeyword(_source, ref probe, end, "else"))
                                after = WalkSingleStatement(probe, end, frame, depth);
                            frame.Conditional--;
                            return after;
                        }
                    }
                }
                else if (word.SequenceEqual("for"))
                {
                    int p = SkipWsAndComments(_source, w_end, end);
                    if (p < end && _source[p] == '(')
                    {
                        int close = FindMatchingDelimiter(_source, p, '(', ')', end);
                        if (close > p)
                        {
                            List<(int S, int E)> parts = SplitForHeader(p + 1, close);
                            if (parts.Count == 3)
                            {
                                WalkExpression(parts[0].S, parts[0].E, frame, depth);
                                Tokens.Append('[');
                                Loops++;
                                WalkExpression(parts[1].S, parts[1].E, frame, depth);
                                int after = WalkSingleStatement(close + 1, end, frame, depth);
                                WalkExpression(parts[2].S, parts[2].E, frame, depth);
                                Tokens.Append(']');
                                return after;
                            }
                            else
                            {
                                int rhs = FindForInOfRight(p + 1, close);
                                if (rhs >= 0)
                                    WalkExpression(rhs, close, frame, depth);
                                Tokens.Append('[');
                                Loops++;
                                int after = WalkSingleStatement(close + 1, end, frame, depth);
                                Tokens.Append(']');
                                return after;
                            }
                        }
                    }
                }
                else if (word.SequenceEqual("while"))
                {
                    int p = SkipWsAndComments(_source, w_end, end);
                    if (p < end && _source[p] == '(')
                    {
                        int close = FindMatchingDelimiter(_source, p, '(', ')', end);
                        if (close > p)
                        {
                            Tokens.Append('[');
                            Loops++;
                            WalkExpression(p + 1, close, frame, depth);
                            int after = WalkSingleStatement(close + 1, end, frame, depth);
                            Tokens.Append(']');
                            return after;
                        }
                    }
                }
                else if (word.SequenceEqual("do"))
                {
                    Tokens.Append('[');
                    Loops++;
                    int after = WalkSingleStatement(w_end, end, frame, depth);
                    int probe = SkipWsAndComments(_source, after, end);
                    if (TryReadKeyword(_source, ref probe, end, "while"))
                    {
                        probe = SkipWsAndComments(_source, probe, end);
                        if (probe < end && _source[probe] == '(')
                        {
                            int close = FindMatchingDelimiter(_source, probe, '(', ')', end);
                            if (close > probe)
                            {
                                WalkExpression(probe + 1, close, frame, depth);
                                after = close + 1;
                                int semi = SkipWsAndComments(_source, after, end);
                                if (semi < end && _source[semi] == ';')
                                    after = semi + 1;
                            }
                        }
                    }
                    Tokens.Append(']');
                    return after;
                }
                else if (word.SequenceEqual("switch"))
                {
                    int p = SkipWsAndComments(_source, w_end, end);
                    if (p < end && _source[p] == '(')
                    {
                        int close = FindMatchingDelimiter(_source, p, '(', ')', end);
                        int b_start = close > p ? SkipWsAndComments(_source, close + 1, end) : -1;
                        if (b_start >= 0 && b_start < end && _source[b_start] == '{')
                        {
                            int b_end = FindMatchingDelimiter(_source, b_start, '{', '}', end);
                            if (b_end > b_start)
                            {
                                WalkExpression(p + 1, close, frame, depth);
                                frame.Conditional++;
                                WalkSwitchCases(b_start + 1, b_end, frame, depth);
                                frame.Conditional--;
                                return b_end + 1;
                            }
                        }
                    }
                }
                else if (word.SequenceEqual("try"))
                {
                    int after = WalkSingleStatement(w_end, end, frame, depth);
                    int probe = SkipWsAndComments(_source, after, end);
                    if (TryReadKeyword(_source, ref probe, end, "catch"))
                    {
                        probe = SkipWsAndComments(_source, probe, end);
                        if (probe < end && _source[probe] == '(')
                        {
                            int ce = FindMatchingDelimiter(_source, probe, '(', ')', end);
                            if (ce > probe)
                                probe = ce + 1;
                        }
                        after = WalkSingleStatement(probe, end, frame, depth);
                        probe = SkipWsAndComments(_source, after, end);
                    }
                    if (TryReadKeyword(_source, ref probe, end, "finally"))
                        after = WalkSingleStatement(probe, end, frame, depth);
                    return after;
                }
                else if (word.SequenceEqual("return") || word.SequenceEqual("throw"))
                {
                    int stmt_end = FindStatementEnd(w_end, end);
                    WalkExpression(w_end, stmt_end, frame, depth);
                    return stmt_end < end && _source[stmt_end] == ';' ? stmt_end + 1 : stmt_end;
                }
                else if (word.SequenceEqual("let") || word.SequenceEqual("const") || word.SequenceEqual("var"))
                {
                    int stmt_end = FindStatementEnd(w_end, end);
                    WalkDeclarators(w_end, stmt_end, frame, depth);
                    return stmt_end < end && _source[stmt_end] == ';' ? stmt_end + 1 : stmt_end;
                }
                else if (word.SequenceEqual("break") || word.SequenceEqual("continue"))
                {
                    int stmt_end = FindStatementEnd(w_end, end);
                    return stmt_end < end && _source[stmt_end] == ';' ? stmt_end + 1 : stmt_end;
                }
            }

            int expr_end = FindStatementEnd(pos, end);
            WalkExpression(pos, expr_end, frame, depth);
            return expr_end < end && _source[expr_end] == ';' ? expr_end + 1 : expr_end;
        }

        void WalkSwitchCases(int start, int end, Frame frame, int depth)
        {
            int pos = start;
            while (pos < end)
            {
                pos = SkipWsAndComments(_source, pos, end);
                if (pos >= end)
                    break;
                if (TryReadKeyword(_source, ref pos, end, "case"))
                {
                    int colon = FindTopLevelChar(_source, pos, end, ':');
                    if (colon < 0)
                        break;
                    WalkExpression(pos, colon, frame, depth);
                    pos = colon + 1;
                    continue;
                }
                if (TryReadKeyword(_source, ref pos, end, "default"))
                {
                    int colon = FindTopLevelChar(_source, pos, end, ':');
                    if (colon < 0)
                        break;
                    pos = colon + 1;
                    continue;
                }
                pos = WalkSingleStatement(pos, end, frame, depth);
            }
        }

        void WalkDeclarators(int start, int end, Frame frame, int depth)
        {
            int pos = start;
            while (pos < end)
            {
                int comma = FindTopLevelChar(_source, pos, end, ',');
                int item_end = comma < 0 ? end : comma;
                int eq = FindTopLevelAssign(_source, pos, item_end);
                if (eq > pos)
                {
                    string lhs = _source.Substring(pos, eq - pos).Trim();
                    string rhs = _source.Substring(eq + 1, item_end - eq - 1).Trim();
                    if (IsSimpleIdentifier(lhs) && IsSimpleIdentifier(rhs) && frame.Wrappers.Contains(rhs))
                        frame.Wrappers.Add(lhs);
                    else
                        WalkExpression(eq + 1, item_end, frame, depth);
                }
                if (comma < 0)
                    break;
                pos = comma + 1;
            }
        }

        void WalkExpression(int start, int end, Frame frame, int depth)
        {
            start = SkipWsAndComments(_source, start, end);
            while (end > start && char.IsWhiteSpace(_source[end - 1]))
                end--;
            if (start >= end)
                return;

            while (start < end && _source[start] == '(' && FindMatchingDelimiter(_source, start, '(', ')', end) == end - 1)
            {
                start = SkipWsAndComments(_source, start + 1, end - 1);
                end--;
                while (end > start && char.IsWhiteSpace(_source[end - 1]))
                    end--;
            }
            if (start >= end)
                return;

            int comma = FindTopLevelChar(_source, start, end, ',');
            if (comma >= 0)
            {
                int seg = start;
                while (seg < end)
                {
                    int next = FindTopLevelChar(_source, seg, end, ',');
                    int seg_end = next < 0 ? end : next;
                    WalkExpression(seg, seg_end, frame, depth);
                    if (next < 0)
                        break;
                    seg = next + 1;
                }
                return;
            }

            int assign = FindTopLevelAssign(_source, start, end);
            if (assign > start)
            {
                WalkExpression(assign + 1, end, frame, depth);
                WalkExpression(start, assign, frame, depth);
                return;
            }

            int qmark = FindTopLevelTernary(_source, start, end);
            if (qmark > start)
            {
                int colon = FindMatchingTernaryColon(_source, qmark + 1, end);
                if (colon > qmark)
                {
                    WalkExpression(start, qmark, frame, depth);
                    frame.Conditional++;
                    WalkExpression(qmark + 1, colon, frame, depth);
                    WalkExpression(colon + 1, end, frame, depth);
                    frame.Conditional--;
                    return;
                }
            }

            int logical = FindTopLevelLogical(_source, start, end);
            if (logical > start)
            {
                WalkExpression(start, logical, frame, depth);
                frame.Conditional++;
                WalkExpression(logical + 2, end, frame, depth);
                frame.Conditional--;
                return;
            }

            WalkLinearExpression(start, end, frame, depth);
        }

        void WalkLinearExpression(int start, int end, Frame frame, int depth)
        {
            int pos = start;
            char last_punct = ';';

            while (pos < end)
            {
                char c = _source[pos];
                if (char.IsWhiteSpace(c)) { pos++; continue; }
                if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(_source, pos, end); last_punct = 's'; continue; }
                if (c == '/' && pos + 1 < end)
                {
                    if (_source[pos + 1] == '/') { pos = SkipLineComment(_source, pos, end); continue; }
                    if (_source[pos + 1] == '*') { pos = SkipBlockComment(_source, pos, end); continue; }
                    if (CanStartRegex(last_punct)) { pos = SkipRegex(_source, pos, end); last_punct = 'r'; continue; }
                }

                if (c == '(')
                {
                    int close = FindMatchingDelimiter(_source, pos, '(', ')', end);
                    if (close > pos)
                    {
                        WalkExpression(pos + 1, close, frame, depth);
                        pos = close + 1;
                        last_punct = ')';
                        continue;
                    }
                }
                if (c == '[')
                {
                    int close = FindMatchingDelimiter(_source, pos, '[', ']', end);
                    if (close > pos)
                    {
                        WalkExpression(pos + 1, close, frame, depth);
                        pos = close + 1;
                        last_punct = ']';
                        continue;
                    }
                }
                if (c == '{')
                {
                    int close = FindMatchingDelimiter(_source, pos, '{', '}', end);
                    if (close > pos)
                    {
                        pos = close + 1;
                        last_punct = '}';
                        continue;
                    }
                }

                if (IsIdentStart(c))
                {
                    int id_start = pos;
                    int id_end = ScanIdentEnd(_source, pos, end);
                    ReadOnlySpan<char> word = _source.AsSpan(id_start, id_end - id_start);

                    if (word.SequenceEqual("function") || word.SequenceEqual("class"))
                    {
                        int brace = FindTopLevelChar(_source, id_end, end, '{');
                        if (brace > id_end)
                        {
                            int close = FindMatchingDelimiter(_source, brace, '{', '}', end);
                            if (close > brace) { pos = close + 1; last_punct = '}'; continue; }
                        }
                    }

                    if (word.SequenceEqual("new"))
                    {
                        int p = SkipWsAndComments(_source, id_end, end);
                        if (p < end && IsIdentStart(_source[p]))
                        {
                            int c_start = p;
                            int c_end = ScanIdentEnd(_source, p, end);
                            string callee = _source.Substring(c_start, c_end - c_start);
                            int ap = SkipWsAndComments(_source, c_end, end);
                            if (ap < end && _source[ap] == '(')
                            {
                                int close = FindMatchingDelimiter(_source, ap, '(', ')', end);
                                if (close > ap)
                                {
                                    List<(int S, int E)> arg_slices = SplitArgSlices(ap + 1, close);
                                    foreach ((int s, int e) in arg_slices)
                                        WalkExpression(s, e, frame, depth);

                                    int cls_idx = _resolve_class(callee);
                                    if (cls_idx >= 0)
                                    {
                                        frame.Constructed.Add(cls_idx);
                                        int w_idx = FindWrapperArg(arg_slices, frame);
                                        if (w_idx >= 0 && TryFindConstructor(_classes, _base_of, cls_idx, out ClassMethod? ctor))
                                            WalkWith(ctor!.Params, ctor.Body, cls_idx, depth, w_idx, frame.Conditional > 0);
                                    }
                                    pos = close + 1;
                                    last_punct = ')';
                                    continue;
                                }
                            }
                        }
                        pos = id_end;
                        last_punct = 'k';
                        continue;
                    }

                    int chain_end = WalkCallOrMemberChain(id_start, id_end, end, frame, depth);
                    if (chain_end > id_end)
                    {
                        pos = chain_end;
                        last_punct = ')';
                        continue;
                    }

                    pos = id_end;
                    last_punct = 'i';
                    continue;
                }

                last_punct = c;
                pos++;
            }
        }

        int WalkCallOrMemberChain(int head_start, int head_end, int end, Frame frame, int depth)
        {
            string head = _source.Substring(head_start, head_end - head_start);
            int p = SkipWsAndComments(_source, head_end, end);

            if (p < end && _source[p] == '(')
            {
                int close = FindMatchingDelimiter(_source, p, '(', ')', end);
                if (close > p)
                {
                    List<(int S, int E)> arg_slices = SplitArgSlices(p + 1, close);
                    foreach ((int s, int e) in arg_slices)
                        WalkExpression(s, e, frame, depth);

                    int w_idx = FindWrapperArg(arg_slices, frame);
                    if (w_idx >= 0)
                    {
                        if (_functions.TryGetValue(head, out TopFunction? fn))
                            WalkWith(fn.Params, fn.Body, -1, depth, w_idx, frame.Conditional > 0);
                        else
                            Unresolved++;
                    }
                    return ContinueChainAfterCall(close + 1, end, frame, depth);
                }
            }

            string receiver = head;
            int cur = p;
            while (cur < end)
            {
                if (_source[cur] == '.' || (_source[cur] == '?' && cur + 1 < end && _source[cur + 1] == '.'))
                {
                    int dot_len = _source[cur] == '?' ? 2 : 1;
                    int prop_start = SkipWsAndComments(_source, cur + dot_len, end);
                    if (prop_start >= end || !IsIdentStart(_source[prop_start]))
                        break;
                    int prop_end = ScanIdentEnd(_source, prop_start, end);
                    string prop = _source.Substring(prop_start, prop_end - prop_start);
                    int after_prop = SkipWsAndComments(_source, prop_end, end);

                    if (after_prop < end && _source[after_prop] == '(')
                    {
                        int close = FindMatchingDelimiter(_source, after_prop, '(', ')', end);
                        if (close <= after_prop)
                            break;
                        List<(int S, int E)> arg_slices = SplitArgSlices(after_prop + 1, close);
                        foreach ((int s, int e) in arg_slices)
                            WalkExpression(s, e, frame, depth);

                        ProcessMemberCall(receiver, prop, arg_slices, frame, depth);
                        receiver = string.Empty;
                        cur = SkipWsAndComments(_source, close + 1, end);
                        continue;
                    }

                    receiver = string.Empty;
                    cur = after_prop;
                    continue;
                }
                if (_source[cur] == '[')
                {
                    int close = FindMatchingDelimiter(_source, cur, '[', ']', end);
                    if (close <= cur)
                        break;
                    WalkExpression(cur + 1, close, frame, depth);
                    receiver = string.Empty;
                    cur = SkipWsAndComments(_source, close + 1, end);
                    continue;
                }
                break;
            }
            return cur;
        }

        int ContinueChainAfterCall(int pos, int end, Frame frame, int depth)
        {
            int cur = SkipWsAndComments(_source, pos, end);
            while (cur < end)
            {
                if (_source[cur] == '.' || (_source[cur] == '?' && cur + 1 < end && _source[cur + 1] == '.'))
                {
                    int dot_len = _source[cur] == '?' ? 2 : 1;
                    int prop_start = SkipWsAndComments(_source, cur + dot_len, end);
                    if (prop_start >= end || !IsIdentStart(_source[prop_start]))
                        break;
                    int prop_end = ScanIdentEnd(_source, prop_start, end);
                    string prop = _source.Substring(prop_start, prop_end - prop_start);
                    int after_prop = SkipWsAndComments(_source, prop_end, end);
                    if (after_prop < end && _source[after_prop] == '(')
                    {
                        int close = FindMatchingDelimiter(_source, after_prop, '(', ')', end);
                        if (close <= after_prop)
                            break;
                        List<(int S, int E)> arg_slices = SplitArgSlices(after_prop + 1, close);
                        foreach ((int s, int e) in arg_slices)
                            WalkExpression(s, e, frame, depth);
                        ProcessMemberCall(string.Empty, prop, arg_slices, frame, depth);
                        cur = SkipWsAndComments(_source, close + 1, end);
                        continue;
                    }
                    cur = after_prop;
                    continue;
                }
                break;
            }
            return cur;
        }

        void ProcessMemberCall(string receiver, string method, List<(int S, int E)> arg_slices, Frame frame, int depth)
        {
            if (arg_slices.Count == 0 && _reads.TryGetValue(method, out char letter))
            {
                if (frame.Conditional > 0)
                    Tokens.Append('?');
                Tokens.Append(letter);
                return;
            }

            int w_idx = FindWrapperArg(arg_slices, frame);
            if (w_idx < 0)
                return;

            ClassMethod? target = null;
            int target_owner = -1;

            if (receiver == "this" && frame.Owner >= 0)
            {
                if (!TryFindMethod(_classes, _base_of, frame.Owner, method, false, out target, out target_owner))
                    TryFindMethod(_classes, _base_of, frame.Owner, method, true, out target, out target_owner);
            }
            else if (receiver == "super" && frame.Owner >= 0 && _base_of[frame.Owner] >= 0)
            {
                TryFindMethod(_classes, _base_of, _base_of[frame.Owner], method, false, out target, out target_owner);
            }
            else if (receiver.Length > 0)
            {
                int recv_cls = _resolve_class(receiver);
                if (recv_cls >= 0)
                    TryFindMethod(_classes, _base_of, recv_cls, method, true, out target, out target_owner);
            }

            if (target is null)
            {
                for (int i = frame.Constructed.Count - 1; i >= 0; i--)
                {
                    if (TryFindMethod(_classes, _base_of, frame.Constructed[i], method, false, out target, out target_owner))
                        break;
                }
            }
            if (target is null && frame.Owner >= 0)
                TryFindMethod(_classes, _base_of, frame.Owner, method, false, out target, out target_owner);

            if (target is not null)
                WalkWith(target.Params, target.Body, target_owner, depth, w_idx, frame.Conditional > 0);
            else
                Unresolved++;
        }

        int FindWrapperArg(List<(int S, int E)> args, Frame frame)
        {
            for (int i = 0; i < args.Count; i++)
            {
                string text = _source.Substring(args[i].S, args[i].E - args[i].S).Trim();
                if (frame.Wrappers.Contains(text))
                    return i;
            }
            return -1;
        }

        List<(int S, int E)> SplitArgSlices(int start, int end)
        {
            var result = new List<(int, int)>();
            int s = SkipWsAndComments(_source, start, end);
            if (s >= end)
                return result;
            int item_start = start;
            int pos = start;
            while (pos < end)
            {
                int comma = FindTopLevelChar(_source, pos, end, ',');
                if (comma < 0)
                {
                    result.Add((item_start, end));
                    break;
                }
                result.Add((item_start, comma));
                item_start = comma + 1;
                pos = comma + 1;
            }
            return result;
        }

        List<(int S, int E)> SplitForHeader(int start, int end)
        {
            var result = new List<(int, int)>(3);
            int s = start;
            while (true)
            {
                int semi = FindTopLevelChar(_source, s, end, ';');
                if (semi < 0)
                {
                    result.Add((s, end));
                    break;
                }
                result.Add((s, semi));
                s = semi + 1;
            }
            return result;
        }

        int FindForInOfRight(int start, int end)
        {
            int pos = start;
            int paren = 0;
            int bracket = 0;
            int brace = 0;
            while (pos < end)
            {
                char c = _source[pos];
                if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(_source, pos, end); continue; }
                if (c == '(') paren++;
                else if (c == ')') paren--;
                else if (c == '[') bracket++;
                else if (c == ']') bracket--;
                else if (c == '{') brace++;
                else if (c == '}') brace--;
                else if (paren == 0 && bracket == 0 && brace == 0 && IsIdentStart(c))
                {
                    int w_end = ScanIdentEnd(_source, pos, end);
                    ReadOnlySpan<char> w = _source.AsSpan(pos, w_end - pos);
                    if (w.SequenceEqual("of") || w.SequenceEqual("in"))
                        return w_end;
                    pos = w_end;
                    continue;
                }
                pos++;
            }
            return -1;
        }

        int FindStatementEnd(int start, int end)
        {
            int pos = start;
            int paren = 0;
            int bracket = 0;
            int brace = 0;
            char last_punct = ';';

            while (pos < end)
            {
                char c = _source[pos];
                if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(_source, pos, end); last_punct = 's'; continue; }
                if (c == '/' && pos + 1 < end)
                {
                    if (_source[pos + 1] == '/') { pos = SkipLineComment(_source, pos, end); continue; }
                    if (_source[pos + 1] == '*') { pos = SkipBlockComment(_source, pos, end); continue; }
                    if (CanStartRegex(last_punct)) { pos = SkipRegex(_source, pos, end); last_punct = 'r'; continue; }
                }
                if (c == '(') paren++;
                else if (c == ')') paren--;
                else if (c == '[') bracket++;
                else if (c == ']') bracket--;
                else if (c == '{') brace++;
                else if (c == '}')
                {
                    if (brace == 0 && paren == 0 && bracket == 0)
                        return pos;
                    brace--;
                }
                else if (c == ';' && paren == 0 && bracket == 0 && brace == 0)
                    return pos;

                if (!char.IsWhiteSpace(c))
                    last_punct = c;
                pos++;
            }
            return end;
        }
    }

    static string? ToStructure(string tokens, int unresolved)
    {
        if (unresolved > 0 || tokens.Contains('?'))
            return null;
        var sb = new StringBuilder(tokens.Length);
        int groups = 0;
        foreach (char ch in tokens)
        {
            switch (ch)
            {
                case 'i':
                case 's':
                case 'd':
                case 'f':
                case 'l':
                    sb.Append(ch);
                    break;
                case 'b':
                    sb.Append('B');
                    break;
                case 'B':
                    sb.Append('b');
                    break;
                case 'h':
                    sb.Append('u');
                    break;
                case '[':
                    if (sb.Length == 0 || sb[^1] != 'i')
                        return null;
                    sb.Append('(');
                    groups++;
                    break;
                case ']':
                    if (groups == 0)
                        return null;
                    groups--;
                    sb.Append(')');
                    break;
                case '(':
                case ')':
                    break;
                default:
                    return null;
            }
        }
        return groups == 0 ? sb.ToString() : null;
    }

    static string ComputeHash(bool incoming, string tokens, int arity, int elements, int loops, List<string>? literals)
    {
        string prefix = incoming ? "h5in1:" : "h5out1:";
        string canonical = incoming
            ? $"in|{tokens}"
            : $"out|{arity}|{elements}|{loops}|{(literals is { Count: > 0 } ? string.Join('\x1f', literals) : string.Empty)}";
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(canonical), digest);
        return prefix + Convert.ToHexStringLower(digest.Slice(0, 16));
    }

    static string ComputeLiteralsHash(List<string> literals)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\x1f', literals)), digest);
        return Convert.ToHexStringLower(digest.Slice(0, 8));
    }

    static bool LooksLikeBuildId(string s)
    {
        int idx = s.IndexOf("_classic-js-", StringComparison.Ordinal);
        if (idx <= 0 || idx > 9 || s.Length < idx + 18 || s.Length > idx + 80)
            return false;
        for (int i = 0; i < idx; i++)
        {
            if (!char.IsAsciiDigit(s[i]))
                return false;
        }
        for (int i = idx + 12; i < s.Length; i++)
        {
            if (!Uri.IsHexDigit(s[i]))
                return false;
        }
        return true;
    }

    static bool LooksLikeProtocol(string s)
    {
        if (s.Length < 6 || s.Length > 12 || !s.StartsWith("FLASH", StringComparison.Ordinal))
            return false;
        for (int i = 5; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i]))
                return false;
        }
        return true;
    }

    static string? FindBuildIdInSource(string source)
    {
        int pos = 0;
        while (pos < source.Length)
        {
            int idx = source.IndexOf("_classic-js-", pos, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            int s = idx;
            while (s > 0 && char.IsAsciiDigit(source[s - 1]))
                s--;
            int e = idx + 12;
            while (e < source.Length && Uri.IsHexDigit(source[e]))
                e++;
            string candidate = source.Substring(s, e - s);
            if (LooksLikeBuildId(candidate))
                return candidate;
            pos = idx + 12;
        }
        return null;
    }

    static string? FindProtocolInSource(string source)
    {
        int pos = 0;
        while (pos < source.Length)
        {
            int idx = source.IndexOf("\"FLASH", pos, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            int s = idx + 1;
            int e = s + 5;
            while (e < source.Length && char.IsAsciiDigit(source[e]))
                e++;
            if (e < source.Length && source[e] == '"' && e > s + 5)
                return source.Substring(s, e - s);
            pos = idx + 6;
        }
        return null;
    }

    static int FindTopLevelChar(string source, int start, int end, char target)
    {
        int pos = start;
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        char last_punct = ';';
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(source, pos, end); last_punct = 's'; continue; }
            if (c == '/' && pos + 1 < end)
            {
                if (source[pos + 1] == '/') { pos = SkipLineComment(source, pos, end); continue; }
                if (source[pos + 1] == '*') { pos = SkipBlockComment(source, pos, end); continue; }
                if (CanStartRegex(last_punct)) { pos = SkipRegex(source, pos, end); last_punct = 'r'; continue; }
            }
            if (c == target && paren == 0 && bracket == 0 && brace == 0)
                return pos;
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            if (!char.IsWhiteSpace(c)) last_punct = c;
            pos++;
        }
        return -1;
    }

    static int FindTopLevelAssign(string source, int start, int end)
    {
        int pos = start;
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(source, pos, end); continue; }
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (c == '=' && paren == 0 && bracket == 0 && brace == 0)
            {
                char prev = pos > start ? source[pos - 1] : '\0';
                char next = pos + 1 < end ? source[pos + 1] : '\0';
                if (next != '=' && next != '>' && prev != '=' && prev != '!' && prev != '<' && prev != '>')
                    return pos;
            }
            pos++;
        }
        return -1;
    }

    static int FindTopLevelTernary(string source, int start, int end)
    {
        int pos = start;
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(source, pos, end); continue; }
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (c == '?' && paren == 0 && bracket == 0 && brace == 0)
            {
                char next = pos + 1 < end ? source[pos + 1] : '\0';
                char prev = pos > start ? source[pos - 1] : '\0';
                if (next != '.' && next != '?' && prev != '?')
                    return pos;
            }
            pos++;
        }
        return -1;
    }

    static int FindMatchingTernaryColon(string source, int start, int end)
    {
        int pos = start;
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        int nested = 0;
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(source, pos, end); continue; }
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (paren == 0 && bracket == 0 && brace == 0)
            {
                if (c == '?')
                {
                    char next = pos + 1 < end ? source[pos + 1] : '\0';
                    char prev = pos > start ? source[pos - 1] : '\0';
                    if (next != '.' && next != '?' && prev != '?')
                        nested++;
                }
                else if (c == ':')
                {
                    if (nested == 0)
                        return pos;
                    nested--;
                }
            }
            pos++;
        }
        return -1;
    }

    static int FindTopLevelLogical(string source, int start, int end)
    {
        int pos = start;
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        while (pos + 1 < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(source, pos, end); continue; }
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (paren == 0 && bracket == 0 && brace == 0)
            {
                if ((c == '&' && source[pos + 1] == '&') ||
                    (c == '|' && source[pos + 1] == '|') ||
                    (c == '?' && source[pos + 1] == '?'))
                {
                    return pos;
                }
            }
            pos++;
        }
        return -1;
    }

    static bool IsSimpleIdentifier(string s)
    {
        if (s.Length == 0 || !IsIdentStart(s[0]))
            return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!IsIdentPart(s[i]))
                return false;
        }
        return true;
    }

    static string? ReadMemberKey(string source, ref int pos, int end)
    {
        if (pos >= end)
            return null;
        char c = source[pos];
        if (c == '#')
        {
            pos++;
            if (pos >= end || !IsIdentStart(source[pos]))
                return null;
            int id_end = ScanIdentEnd(source, pos, end);
            string name = "#" + source.Substring(pos, id_end - pos);
            pos = id_end;
            return name;
        }
        if (IsIdentStart(c))
        {
            int id_end = ScanIdentEnd(source, pos, end);
            string name = source.Substring(pos, id_end - pos);
            pos = id_end;
            return name;
        }
        if (c == '\'' || c == '"')
        {
            int next = SkipStringOrTemplate(source, pos, end);
            string name = UnescapeJsString(source, pos + 1, Math.Max(pos + 1, next - 1));
            pos = next;
            return name;
        }
        if (c == '[')
        {
            int close = FindMatchingDelimiter(source, pos, '[', ']', end);
            if (close < 0)
                return null;
            pos = close + 1;
            return string.Empty;
        }
        return null;
    }

    static int SkipFieldInitializer(string source, int pos, int end)
    {
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        char last_punct = '=';
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(source, pos, end); last_punct = 's'; continue; }
            if (c == '/' && pos + 1 < end)
            {
                if (source[pos + 1] == '/') { pos = SkipLineComment(source, pos, end); continue; }
                if (source[pos + 1] == '*') { pos = SkipBlockComment(source, pos, end); continue; }
                if (CanStartRegex(last_punct)) { pos = SkipRegex(source, pos, end); last_punct = 'r'; continue; }
            }
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (c == ';' && paren == 0 && bracket == 0 && brace == 0)
                return pos + 1;
            if (!char.IsWhiteSpace(c)) last_punct = c;
            pos++;
        }
        return end;
    }

    static int SkipToNextMember(string source, int pos, int end)
    {
        while (pos < end && source[pos] != ';')
            pos++;
        return pos < end ? pos + 1 : end;
    }

    static bool TryReadKeyword(string source, ref int pos, int end, string keyword)
    {
        if (pos + keyword.Length > end)
            return false;
        if (!source.AsSpan(pos, keyword.Length).SequenceEqual(keyword))
            return false;
        if (pos + keyword.Length < end && IsIdentPart(source[pos + keyword.Length]))
            return false;
        pos += keyword.Length;
        return true;
    }

    static int SkipWsAndComments(string source, int pos, int end = -1)
    {
        if (end < 0)
            end = source.Length;
        while (pos < end)
        {
            char c = source[pos];
            if (char.IsWhiteSpace(c)) { pos++; continue; }
            if (c == '/' && pos + 1 < end)
            {
                if (source[pos + 1] == '/') { pos = SkipLineComment(source, pos, end); continue; }
                if (source[pos + 1] == '*') { pos = SkipBlockComment(source, pos, end); continue; }
            }
            break;
        }
        return pos;
    }

    static int FindMatchingDelimiter(string source, int open_pos, char open, char close, int end = -1)
    {
        if (end < 0)
            end = source.Length;
        int depth = 1;
        int pos = open_pos + 1;
        char last_punct = open;
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\'' || c == '"' || c == '`') { pos = SkipStringOrTemplate(source, pos, end); last_punct = 's'; continue; }
            if (c == '/' && pos + 1 < end)
            {
                if (source[pos + 1] == '/') { pos = SkipLineComment(source, pos, end); continue; }
                if (source[pos + 1] == '*') { pos = SkipBlockComment(source, pos, end); continue; }
                if (CanStartRegex(last_punct)) { pos = SkipRegex(source, pos, end); last_punct = 'r'; continue; }
            }
            if (c == open) depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                    return pos;
            }
            if (!char.IsWhiteSpace(c))
                last_punct = c;
            pos++;
        }
        return -1;
    }

    static int SkipStringOrTemplate(string source, int pos, int end = -1)
    {
        if (end < 0)
            end = source.Length;
        char quote = source[pos++];
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\\') { pos += 2; continue; }
            if (quote == '`' && c == '$' && pos + 1 < end && source[pos + 1] == '{')
            {
                int close = FindMatchingDelimiter(source, pos + 1, '{', '}', end);
                pos = close < 0 ? end : close + 1;
                continue;
            }
            if (c == quote)
                return pos + 1;
            pos++;
        }
        return end;
    }

    static int SkipRegex(string source, int pos, int end = -1)
    {
        if (end < 0)
            end = source.Length;
        pos++;
        bool in_class = false;
        while (pos < end)
        {
            char c = source[pos];
            if (c == '\\') { pos += 2; continue; }
            if (c == '[') in_class = true;
            else if (c == ']') in_class = false;
            else if (c == '/' && !in_class)
            {
                pos++;
                while (pos < end && char.IsLetter(source[pos]))
                    pos++;
                return pos;
            }
            else if (c == '\n' || c == '\r')
                return pos;
            pos++;
        }
        return end;
    }

    static int SkipLineComment(string source, int pos, int end = -1)
    {
        if (end < 0)
            end = source.Length;
        int nl = source.IndexOf('\n', pos, end - pos);
        return nl < 0 ? end : nl + 1;
    }

    static int SkipBlockComment(string source, int pos, int end = -1)
    {
        if (end < 0)
            end = source.Length;
        int close = source.IndexOf("*/", pos + 2, Math.Max(0, end - pos - 2), StringComparison.Ordinal);
        return close < 0 ? end : close + 2;
    }

    static bool CanStartRegex(char prev) =>
        prev is ';' or ',' or '=' or '(' or '[' or '{' or ':' or '?' or '!' or '&' or '|' or '+' or '-' or '*' or '%' or '<' or '>' or '^' or '~' or 'k';

    static bool IsIdentStart(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '$';

    static bool IsIdentPart(char c) =>
        IsIdentStart(c) || (c >= '0' && c <= '9');

    static int ScanIdentEnd(string source, int pos, int end = -1)
    {
        if (end < 0)
            end = source.Length;
        while (pos < end && IsIdentPart(source[pos]))
            pos++;
        return pos;
    }

    static string UnescapeJsString(string source, int start, int end)
    {
        if (start >= end)
            return string.Empty;
        ReadOnlySpan<char> raw = source.AsSpan(start, end - start);
        if (!raw.Contains('\\'))
            return raw.ToString();
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char next = raw[++i];
                sb.Append(next switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '\\' => '\\',
                    '\'' => '\'',
                    '"' => '"',
                    _ => next
                });
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
