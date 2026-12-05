using System.Text.RegularExpressions;
using Flazzy.ABC;

namespace Qx.FlashHeaders;

public sealed partial class FlashHeaderNameResolver
{
    readonly Avm2CallTargetResolver _types;
    readonly SignatureDatabase? _database;
    readonly SwfInfo? _swf;

    public FlashHeaderNameResolver(SwfInfo swf, SignatureDatabase? database = null)
    {
        _database = database;
        _swf = swf;
        _types = new Avm2CallTargetResolver(
            swf.DeclaringScopes,
            swf.AuthenticatedHarmanTransform);
    }

    public void Apply(FlashHeaderMap map, bool overwrite = true)
    {
        using IDisposable identities =
            Avm2MethodAnalyzer.CacheRuntimeIdentities();
        foreach (FlashHeaderDefinition definition in map.Incoming)
            Resolve(definition, incoming: true, overwrite);
        foreach (FlashHeaderDefinition definition in map.Outgoing)
            Resolve(definition, incoming: false, overwrite);
        ResolveByUsage(map);
        ApplyGEarthNames(map);
    }

    void Resolve(FlashHeaderDefinition definition, bool incoming, bool overwrite)
    {
        ASInstance? instance = definition.TypeDefinitions.Count == 1
            ? definition.TypeDefinitions[0].Instance
            : null;
        definition.Signature = instance is null
            ? null
            : incoming
                ? StructuralSignature.ForIncoming(instance, _types)
                : StructuralSignature.ForOutgoing(instance);

        if (!overwrite && !string.IsNullOrEmpty(definition.Name))
            return;

        if (!IsObfuscated(definition.Class))
        {
            definition.Name = Strip(definition.Class);
            definition.NameSource = NameSource.ClassName;
            return;
        }

        string? own = PrivateName(instance);
        if (own != null)
        {
            definition.Name = Strip(own);
            definition.NameSource = NameSource.PrivateNamespace;
            return;
        }

        string? constructor = ConstructorName(instance);
        if (constructor != null)
        {
            constructor = Strip(constructor);
            if (incoming)
            {
                string? parser_name = PrivateName(ParserOf(instance));
                if (parser_name != null)
                {
                    parser_name = StripParser(parser_name);
                    if (!parser_name.Equals(constructor, StringComparison.OrdinalIgnoreCase))
                        definition.SemanticAliases = [parser_name];
                }
            }
            definition.Name = constructor;
            definition.NameSource = NameSource.ConstructorName;
            return;
        }

        if (incoming)
        {
            string? viaParser = PrivateName(ParserOf(instance));
            if (viaParser != null)
            {
                definition.Name = StripParser(viaParser);
                definition.NameSource = NameSource.ParserNamespace;
                return;
            }
        }

        if (_database != null &&
            _database.TryResolve(ClassSignature(definition), out string? class_name))
        {
            definition.Name = class_name;
            definition.NameSource = NameSource.ClassSignature;
            return;
        }

        if (_database != null && definition.Signature is not null &&
            _database.TryResolve(definition.Signature, out string? hashed))
        {
            definition.Name = hashed;
            definition.NameSource = NameSource.StructureHash;
        }
    }

    public static string ClassSignature(FlashHeaderDefinition definition)
    {
        string direction = definition.Direction == FlashMessageDirection.Incoming ? "in" : "out";
        return $"class3:{direction}:{definition.Qualified}";
    }

    public string? Signature(FlashHeaderDefinition d, bool incoming)
    {
        using IDisposable identities =
            Avm2MethodAnalyzer.CacheRuntimeIdentities();
        ASInstance? inst = d.TypeDefinitions.Count == 1
            ? d.TypeDefinitions[0].Instance
            : null;
        if (inst == null) return null;
        return incoming
            ? StructuralSignature.ForIncoming(inst, _types)
            : StructuralSignature.ForOutgoing(inst);
    }

    ASInstance? ParserOf(ASInstance? evt) =>
        evt is null ? null : ParserBindingResolver.Resolve(evt, _types);

    static string? PrivateName(ASInstance? inst)
    {
        if (inst == null) return null;
        foreach (ASTrait trait in inst.Traits)
        {
            ASNamespace? ns = trait.QName?.Namespace;
            if (ns?.Kind != NamespaceKind.Private ||
                ns.NameIndex < 0 ||
                ns.NameIndex >= ns.Pool.Strings.Count)
            {
                continue;
            }
            string? tail = Tail(ns.RuntimeName);
            if (!IsObfuscated(tail)) return tail;
        }
        return null;
    }

    static string? ConstructorName(ASInstance? instance)
    {
        if (instance is null)
            return null;
        string? name;
        try
        {
            name = instance.Constructor?.Name;
        }
        catch
        {
            return null;
        }
        return ConstructorName(name);
    }

    static string? ConstructorName(string? name)
    {
        if (string.IsNullOrEmpty(name) || IsObfuscated(name) || !name.All(IsNameCharacter))
            return null;
        return IsObfuscated(Strip(name)) ? null : name;
    }

    static bool IsNameCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value == '_';

    static string? OriginalClass(ASContainer? container)
    {
        string? name = container?.QName?.Name;
        if (!IsObfuscated(name))
            return name;
        ASInstance? instance = container switch
        {
            ASInstance own => own,
            ASClass type => type.Instance,
            _ => null
        };
        return PrivateName(instance) ?? ConstructorName(instance);
    }

    static string? Tail(string? fqn)
    {
        if (string.IsNullOrEmpty(fqn)) return null;
        Match m = TrailingIdentifier().Match(fqn);
        return m.Success ? m.Value : null;
    }

    public static string Strip(string name) =>
        TryStripSuffix(name, StrippedSuffixes, out string stripped) ? stripped : name;

    static string StripParser(string name)
    {
        string[] events;
        if (TryStripSuffix(name, ["MessageParser"], out string core))
            events = ["MessageEvent"];
        else if (TryStripSuffix(name, ["Parser"], out core))
            events = ["MessageEvent", "Event"];
        else
            return Strip(name);
        return TryStripSuffix(core, events, out string stripped) ? stripped : core;
    }

    static bool TryStripSuffix(string name, string[] suffixes, out string stripped)
    {
        foreach (string suffix in suffixes)
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
            {
                stripped = name[..^suffix.Length];
                return true;
            }
        }
        stripped = name;
        return false;
    }

    static bool IsObfuscated(string? s) => s == null || s.StartsWith("_-") || s.Length < 3;

    static readonly string[] StrippedSuffixes =
        ["MessageComposer", "MessageEvent", "MessageParser", "Composer", "Event", "Parser"];

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex TrailingIdentifier();
}
