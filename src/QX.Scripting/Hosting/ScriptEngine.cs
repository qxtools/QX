using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis;
using Qx.Game.Rooms;
using Qx.Game.Wired.Simulation;
using Qx.Game;
using Qx.Interception;
using Qx.Model.Messages.Incoming;
using Qx.Protocol;

namespace Qx.Scripting.Hosting;

public static class ScriptEngine
{
    private const int cache_capacity = 32;
    private const int analyzer_cache_capacity = 64;
    private const int max_disk_cache_pe_bytes = 4 * 1024 * 1024;
    private const int max_disk_cache_files = 128;
    private const long max_disk_cache_bytes = 100L * 1024 * 1024;
    private const uint disk_cache_magic = 0x31435851;
    private const string compiler_cache_version = "qx-script-v2";

    private static readonly CSharpParseOptions parse_options = new(
        languageVersion: LanguageVersion.Latest,
        documentationMode: DocumentationMode.None,
        kind: SourceCodeKind.Script);

    private static readonly EmitOptions emit_options = new(
        debugInformationFormat: DebugInformationFormat.PortablePdb);

    private static readonly ConcurrentDictionary<string, AssemblyMetadata> path_metadata_cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<Assembly, AssemblyMetadata> assembly_metadata_cache = new();
    private static readonly Lazy<ImmutableArray<string>> framework_reference_paths = new(ResolveFrameworkReferencePaths);
    private static readonly Lazy<HashSet<string>> base_reference_paths = new(BuildBaseReferencePathSet);
    private static readonly Lazy<ImmutableArray<MetadataReference>> base_references = new(BuildBaseReferences);
    private static readonly Lazy<string> reference_stamp = new(BuildReferenceStamp);
    private static readonly Lazy<CSharpCompilation> template_compilation = new(BuildTemplateCompilation);
    private static readonly ConditionalWeakTable<IMessageResolver, MessageNamesCache> message_names_cache = new();
    private static readonly ConditionalWeakTable<object, BoxedId> identity_ids = new();
    private static long s_next_identity_id;
    private static int s_disk_writes;

    private static readonly object cache_gate = new();
    private static readonly Dictionary<string, LinkedListNode<CachedEntry>> memory_cache = new(StringComparer.Ordinal);
    private static readonly LinkedList<CachedEntry> cache_lru = new();

    private static readonly object analyzer_cache_gate = new();
    private static readonly Dictionary<AnalyzerCacheKey, LinkedListNode<AnalyzerCacheEntry>> analyzer_cache = new();
    private static readonly LinkedList<AnalyzerCacheEntry> analyzer_lru = new();

    private static ScriptOptions? _options;

    public static IReadOnlyList<Assembly> ReferenceAssemblies { get; } =
    [
        typeof(ScriptGlobals).Assembly,
        typeof(IInterceptor).Assembly,
        typeof(RoomManager).Assembly,
        typeof(IPacket).Assembly,
        typeof(RoomEntryInfo).Assembly,
        typeof(Qx.Platform.KeyboardReader).Assembly,
        typeof(StoragePaths).Assembly
    ];

    public static IReadOnlyList<string> FrameworkReferencePaths => framework_reference_paths.Value;

    public static IReadOnlyList<string> Imports { get; } =
    [
        "System",
        "System.Collections.Generic",
        "System.Collections.Concurrent",
        "System.Diagnostics",
        "System.Globalization",
        "System.IO",
        "System.Linq",
        "System.Text",
        "System.Text.RegularExpressions",
        "System.Threading",
        "System.Threading.Tasks",
        "Qx",
        "Qx.Protocol",
        "Qx.Interception",
        "Qx.Game",
        "Qx.Game.Api",
        "Qx.Game.Achievements",
        "Qx.Game.Catalog",
        "Qx.Game.Crafting",
        "Qx.Game.Data",
        "Qx.Game.Forums",
        "Qx.Game.Friends",
        "Qx.Game.Gifts",
        "Qx.Game.Inventory",
        "Qx.Game.Leaderboards",
        "Qx.Game.Marketplace",
        "Qx.Game.Messages",
        "Qx.Game.Navigator",
        "Qx.Game.Polls",
        "Qx.Game.Profiles",
        "Qx.Game.Rooms",
        "Qx.Game.Subscriptions",
        "Qx.Game.Tasks",
        "Qx.Game.Trading",
        "Qx.Game.Wallet",
        "Qx.Game.Wired",
        "Qx.Game.Wired.Simulation",
        "Qx.Model",
        "Qx.Model.Figures",
        "Qx.Model.Messages.Incoming",
        "Qx.Model.Messages.Outgoing",
        "Qx.Model.Wired",
        "Qx.Platform",
        "Qx.Scripting"
    ];

    public static IReadOnlyList<string> SuppressedDiagnostics { get; } = ["CS8632", "CS8669"];

    internal static ScriptOptions Options => _options ??= BuildLegacyOptions();

    internal static CSharpCompilation TemplateCompilation => template_compilation.Value;

    public static PortableExecutableReference GetMetadataReference(
        string path,
        DocumentationProvider? documentation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        AssemblyMetadata metadata = path_metadata_cache.GetOrAdd(path, static file => AssemblyMetadata.CreateFromFile(file));
        return metadata.GetReference(documentation: documentation, filePath: path);
    }

    public static IReadOnlyList<MetadataReference> GetEditorReferences(
        Func<string, DocumentationProvider?>? documentationFactory = null)
    {
        var seen_names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<MetadataReference>(framework_reference_paths.Value.Length + ReferenceAssemblies.Count);

        foreach (Assembly assembly in ReferenceAssemblies)
        {
            string? asm_name = assembly.GetName().Name;
            if (asm_name is not null)
                seen_names.Add(asm_name);
            string? display_path = TryGetAssemblyPath(assembly);
            DocumentationProvider? doc = documentationFactory?.Invoke(display_path ?? asm_name ?? string.Empty);
            if (TryCreateReferenceFromAssembly(assembly, doc) is { } mem_ref)
                refs.Add(mem_ref);
            else if (display_path is not null && File.Exists(display_path))
                refs.Add(GetMetadataReference(display_path, doc));
        }

        foreach (string path in framework_reference_paths.Value)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (!seen_names.Add(name))
                continue;
            DocumentationProvider? doc = documentationFactory?.Invoke(path);
            refs.Add(GetMetadataReference(path, doc));
        }

        foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (loaded.IsDynamic)
                continue;
            string? name = loaded.GetName().Name;
            if (name is null || !IsFrameworkAssemblyName(name) || !seen_names.Add(name))
                continue;
            if (TryCreateReferenceFromAssembly(loaded, documentationFactory?.Invoke(name)) is { } raw_ref)
                refs.Add(raw_ref);
        }

        return refs;
    }

    public static ScriptProgram Prepare(
        string code,
        string fileName = "script.csx",
        string? directory = null,
        IMessageResolver? messages = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        bool mayHaveDirectives = MayContainScriptDirectives(code);
        string? cacheKey = null;
        if (!mayHaveDirectives)
        {
            cacheKey = ComputeCacheKey(code, fileName);
            if (TryGetCached(cacheKey, out CachedArtifact artifact))
            {
                ImmutableArray<Diagnostic> cachedFindings = EvaluateAnalyzerForCached(code, fileName, messages, cacheKey);
                if (!cachedFindings.Any(IsError))
                    return new ScriptProgram(artifact.PeBytes, artifact.PdbBytes, null, cachedFindings);
                return new ScriptProgram(null, null, null, cachedFindings);
            }
        }

        SyntaxTree originalTree = CSharpSyntaxTree.ParseText(
            SourceText.From(code, Encoding.UTF8),
            parse_options,
            fileName);

        ImmutableArray<Diagnostic> parseDiagnostics = [.. originalTree.GetDiagnostics().Where(IsError)];
        if (!parseDiagnostics.IsEmpty)
            return new ScriptProgram(null, null, null, OrderDiagnostics(parseDiagnostics, fileName));

        (bool hasLoad, bool hasRef) = DetectDirectives(originalTree);
        if (!hasLoad && !hasRef && cacheKey is null)
        {
            cacheKey = ComputeCacheKey(code, fileName);
            if (TryGetCached(cacheKey, out CachedArtifact artifact))
            {
                ImmutableArray<Diagnostic> cachedFindings = EvaluateAnalyzerForCached(code, fileName, messages, cacheKey);
                if (!cachedFindings.Any(IsError))
                    return new ScriptProgram(artifact.PeBytes, artifact.PdbBytes, null, cachedFindings);
                return new ScriptProgram(null, null, null, cachedFindings);
            }
        }

        MessageNames messageNames = ResolveMessageNames(messages);
        bool runAnalyzer = NeedsAnalyzerCheck(code) || hasLoad;

        if (!hasLoad && !hasRef && !ScriptCancellationRewriter.NeedsSemanticCheck(originalTree))
        {
            SyntaxTree rewrittenTree = ScriptCancellationRewriter.RewriteSyntaxOnly(originalTree, out bool rewritten);
            CSharpCompilation comp = template_compilation.Value.AddSyntaxTrees(rewrittenTree);

            ImmutableArray<Diagnostic> findings = runAnalyzer
                ? ScriptAnalyzer.AnalyzeDirect(comp, messageNames, CancellationToken.None)
                : [];

            using var peStream = new MemoryStream(Math.Max(16384, code.Length * 2));
            using var pdbStream = new MemoryStream(Math.Max(8192, code.Length));
            EmitResult emit = comp.Emit(peStream, pdbStream, options: emit_options);

            ImmutableArray<Diagnostic> compilerDiags = emit.Diagnostics;
            bool isEmptyNoOp = !emit.Success && peStream.Length == 0 && !compilerDiags.Any(IsError);
            if (!emit.Success && !isEmptyNoOp && rewritten)
            {
                ImmutableArray<Diagnostic> writtenDiags = CheckCompilation(template_compilation.Value.AddSyntaxTrees(originalTree));
                if (writtenDiags.Any(IsError))
                    compilerDiags = writtenDiags;
            }

            ImmutableArray<Diagnostic> allDiags = CombineDiagnostics(compilerDiags, findings, fileName);
            if ((!emit.Success && !isEmptyNoOp) || allDiags.Any(IsError))
                return new ScriptProgram(null, null, null, allDiags);

            byte[] peBytes = isEmptyNoOp ? [] : peStream.ToArray();
            byte[] pdbBytes = isEmptyNoOp ? [] : pdbStream.ToArray();
            if (cacheKey is not null)
            {
                StoreCached(cacheKey, peBytes, pdbBytes);
                StoreAnalyzerCache(cacheKey, messages, findings, fileName);
            }
            return new ScriptProgram(peBytes, pdbBytes, null, allDiags);
        }

        CSharpCompilation baseComp = CreateCompilation(originalTree, directory, hasLoad, hasRef);
        ImmutableArray<Diagnostic> semanticFindings = runAnalyzer
            ? ScriptAnalyzer.AnalyzeDirect(baseComp, messageNames, CancellationToken.None)
            : [];

        CSharpCompilation emitComp = ScriptCancellationRewriter.RewriteInPlace(baseComp, originalTree, directory, out bool semanticRewritten);
        using var pe = new MemoryStream(Math.Max(16384, code.Length * 2));
        using var pdb = new MemoryStream(Math.Max(8192, code.Length));
        EmitResult semanticEmit = emitComp.Emit(pe, pdb, options: emit_options);

        ImmutableArray<Diagnostic> finalCompilerDiags = semanticEmit.Diagnostics;
        bool isSemanticNoOp = !semanticEmit.Success && pe.Length == 0 && !finalCompilerDiags.Any(IsError);
        if (!semanticEmit.Success && !isSemanticNoOp && semanticRewritten)
        {
            ImmutableArray<Diagnostic> writtenDiags = CheckCompilation(baseComp);
            if (writtenDiags.Any(IsError))
                finalCompilerDiags = writtenDiags;
        }

        ImmutableArray<Diagnostic> combined = CombineDiagnostics(finalCompilerDiags, semanticFindings, fileName);
        if ((!semanticEmit.Success && !isSemanticNoOp) || combined.Any(IsError))
            return new ScriptProgram(null, null, null, combined);

        IReadOnlyDictionary<string, string>? extraRefs = (hasRef || hasLoad) ? CollectExtraReferences(emitComp) : null;
        byte[] emittedPe = isSemanticNoOp ? [] : pe.ToArray();
        byte[] emittedPdb = isSemanticNoOp ? [] : pdb.ToArray();
        if (cacheKey is not null && !hasLoad && !hasRef)
        {
            StoreCached(cacheKey, emittedPe, emittedPdb);
            StoreAnalyzerCache(cacheKey, messages, semanticFindings, fileName);
        }
        return new ScriptProgram(emittedPe, emittedPdb, extraRefs, combined);
    }

    public static DiagnosticAnalyzer CreateAnalyzer(IMessageResolver? messages = null) =>
        new ScriptAnalyzer(ResolveMessageNames(messages));

    public static async Task RunAsync(
        string code,
        ScriptGlobals globals,
        CancellationToken cancellationToken = default)
    {
        using ScriptProgram program = Prepare(code);
        await program.RunAsync(globals, cancellationToken).ConfigureAwait(false);
    }

    public static async Task RunAsync(
        string code,
        ScriptGlobals globals,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        using ScriptProgram program = Prepare(code, fileName);
        await program.RunAsync(globals, cancellationToken).ConfigureAwait(false);
    }

    public static ImmutableArray<Diagnostic> Compile(
        string code,
        string fileName = "script.csx",
        string? directory = null,
        IMessageResolver? messages = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        SyntaxTree tree = CSharpSyntaxTree.ParseText(
            SourceText.From(code, Encoding.UTF8),
            parse_options,
            fileName);

        ImmutableArray<Diagnostic> parseErrors = [.. tree.GetDiagnostics().Where(IsError)];
        if (!parseErrors.IsEmpty)
            return OrderDiagnostics(parseErrors, fileName);

        (bool hasLoad, bool hasRef) = DetectDirectives(tree);
        CSharpCompilation comp = CreateCompilation(tree, directory, hasLoad, hasRef);

        ImmutableArray<Diagnostic> compilerDiags = comp.GetDiagnostics();
        ImmutableArray<Diagnostic> findings = NeedsAnalyzerCheck(code) || hasLoad
            ? ScriptAnalyzer.AnalyzeDirect(comp, ResolveMessageNames(messages), CancellationToken.None)
            : [];
        return CombineDiagnostics(compilerDiags, findings, fileName);
    }

    public static string? UsingHint(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return UsingHints.For(diagnostic);
    }

    public static void WarmUp()
    {
    }

    private static ImmutableArray<Diagnostic> EvaluateAnalyzerForCached(
        string code,
        string fileName,
        IMessageResolver? messages,
        string cacheKey)
    {
        if (!NeedsAnalyzerCheck(code))
            return [];

        AnalyzerCacheKey key = BuildAnalyzerCacheKey(cacheKey, messages);
        if (TryGetAnalyzerCache(key, out ImmutableArray<Diagnostic> cached))
            return cached;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(SourceText.From(code, Encoding.UTF8), parse_options, fileName);
        CSharpCompilation comp = template_compilation.Value.AddSyntaxTrees(tree);
        ImmutableArray<Diagnostic> findings = OrderDiagnostics(
            ScriptAnalyzer.AnalyzeDirect(comp, ResolveMessageNames(messages), CancellationToken.None),
            fileName);
        ImmutableArray<Diagnostic> detached = DetachDiagnostics(findings);
        StoreAnalyzerCacheEntry(key, detached);
        return detached;
    }

    private static AnalyzerCacheKey BuildAnalyzerCacheKey(string cacheKey, IMessageResolver? messages)
    {
        long resolver_id = GetIdentityId(messages);
        long binding_id = GetIdentityId(messages?.ActiveCatalogBinding);
        return new AnalyzerCacheKey(cacheKey, resolver_id, binding_id);
    }

    private static long GetIdentityId(object? obj)
    {
        if (obj is null)
            return 0;
        return identity_ids.GetValue(obj, static _ => new BoxedId(Interlocked.Increment(ref s_next_identity_id))).Id;
    }

    private static bool TryGetAnalyzerCache(AnalyzerCacheKey key, out ImmutableArray<Diagnostic> diagnostics)
    {
        lock (analyzer_cache_gate)
        {
            if (analyzer_cache.TryGetValue(key, out LinkedListNode<AnalyzerCacheEntry>? node))
            {
                analyzer_lru.Remove(node);
                analyzer_lru.AddFirst(node);
                diagnostics = node.Value.Diagnostics;
                return true;
            }
        }
        diagnostics = default;
        return false;
    }

    private static void StoreAnalyzerCache(
        string cacheKey,
        IMessageResolver? messages,
        ImmutableArray<Diagnostic> findings,
        string fileName)
    {
        AnalyzerCacheKey key = BuildAnalyzerCacheKey(cacheKey, messages);
        ImmutableArray<Diagnostic> ordered = findings.IsEmpty ? [] : DetachDiagnostics(OrderDiagnostics(findings, fileName));
        StoreAnalyzerCacheEntry(key, ordered);
    }

    private static void StoreAnalyzerCacheEntry(AnalyzerCacheKey key, ImmutableArray<Diagnostic> diagnostics)
    {
        lock (analyzer_cache_gate)
        {
            if (analyzer_cache.TryGetValue(key, out LinkedListNode<AnalyzerCacheEntry>? existing))
            {
                analyzer_lru.Remove(existing);
                analyzer_lru.AddFirst(existing);
                return;
            }
            var node = new LinkedListNode<AnalyzerCacheEntry>(new AnalyzerCacheEntry(key, diagnostics));
            analyzer_lru.AddFirst(node);
            analyzer_cache[key] = node;
            while (analyzer_cache.Count > analyzer_cache_capacity && analyzer_lru.Last is { } oldest)
            {
                analyzer_lru.RemoveLast();
                analyzer_cache.Remove(oldest.Value.Key);
            }
        }
    }

    private static ImmutableArray<Diagnostic> DetachDiagnostics(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsEmpty)
            return diagnostics;

        var builder = ImmutableArray.CreateBuilder<Diagnostic>(diagnostics.Length);
        foreach (Diagnostic d in diagnostics)
        {
            Location loc = d.Location;
            if (loc.IsInSource)
            {
                FileLinePositionSpan mapped = loc.GetMappedLineSpan();
                loc = Location.Create(mapped.Path ?? string.Empty, loc.SourceSpan, mapped.Span);
            }
            builder.Add(Diagnostic.Create(
                d.Descriptor,
                loc,
                d.Severity,
                additionalLocations: null,
                properties: d.Properties,
                messageArgs: [d.GetMessage()]));
        }
        return builder.ToImmutable();
    }

    private static bool MayContainScriptDirectives(string code)
    {
        int idx = code.IndexOf('#');
        while (idx >= 0)
        {
            int p = idx + 1;
            while (p < code.Length && (code[p] == ' ' || code[p] == '\t'))
                p++;
            if (p < code.Length)
            {
                if (code[p] == 'r' && (p + 1 == code.Length || char.IsWhiteSpace(code[p + 1]) || code[p + 1] == '"'))
                    return true;
                if (code.AsSpan(p).StartsWith("load", StringComparison.Ordinal))
                    return true;
            }
            idx = code.IndexOf('#', idx + 1);
        }
        return false;
    }

    private static (bool HasLoad, bool HasRef) DetectDirectives(SyntaxTree tree)
    {
        SyntaxNode root = tree.GetRoot();
        if (!root.ContainsDirectives)
            return (false, false);

        bool has_load = false;
        bool has_ref = false;
        DirectiveTriviaSyntax? dir = root.GetFirstDirective();
        while (dir is not null)
        {
            if (dir.IsKind(SyntaxKind.LoadDirectiveTrivia))
                has_load = true;
            else if (dir.IsKind(SyntaxKind.ReferenceDirectiveTrivia))
                has_ref = true;
            if (has_load && has_ref)
                break;
            dir = dir.GetNextDirective();
        }
        return (has_load, has_ref);
    }

    private static bool NeedsAnalyzerCheck(string code) =>
        code.Contains("OnIn", StringComparison.Ordinal) ||
        code.Contains("OnOut", StringComparison.Ordinal) ||
        code.Contains("SendTo", StringComparison.Ordinal) ||
        code.Contains("Receive", StringComparison.Ordinal) ||
        code.Contains("In[", StringComparison.Ordinal) ||
        code.Contains("Out[", StringComparison.Ordinal) ||
        code.Contains("Ui.", StringComparison.Ordinal) ||
        code.Contains("@ui:", StringComparison.OrdinalIgnoreCase) ||
        code.Contains("Wired", StringComparison.Ordinal) ||
        code.Contains("Add<", StringComparison.Ordinal);

    private static CSharpCompilation CreateCompilation(
        SyntaxTree tree,
        string? directory,
        bool hasLoad,
        bool hasRef)
    {
        CSharpCompilation comp = template_compilation.Value.AddSyntaxTrees(tree);
        if (!hasLoad && !hasRef)
            return comp;

        CSharpCompilationOptions opts = comp.Options;
        if (hasLoad)
            opts = opts.WithSourceReferenceResolver(new ScriptSourceResolver(directory));
        opts = opts.WithMetadataReferenceResolver(ScriptMetadataResolver.Default.WithBaseDirectory(directory));
        return comp.WithOptions(opts);
    }

    private static IReadOnlyDictionary<string, string>? CollectExtraReferences(CSharpCompilation comp)
    {
        HashSet<string> basePaths = base_reference_paths.Value;
        string? runtimeDir = Path.GetDirectoryName(TryGetAssemblyPath(typeof(object).Assembly));
        string appDir = AppContext.BaseDirectory;
        Dictionary<string, string>? extras = null;

        foreach (MetadataReference reference in comp.References)
        {
            if (reference is not PortableExecutableReference pe || string.IsNullOrEmpty(pe.FilePath))
                continue;
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(pe.FilePath);
            }
            catch
            {
                continue;
            }
            if (basePaths.Contains(fullPath))
                continue;
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(runtimeDir) &&
                string.Equals(dir, runtimeDir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(appDir) &&
                string.Equals(
                    dir?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string name = Path.GetFileNameWithoutExtension(fullPath);
            if (IsAlreadyInDefaultContext(name))
                continue;
            (extras ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[name] = fullPath;
        }
        return extras;
    }

    private static bool IsAlreadyInDefaultContext(string simpleName)
    {
        foreach (Assembly asm in AssemblyLoadContext.Default.Assemblies)
        {
            if (string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static ImmutableArray<Diagnostic> CheckCompilation(Compilation compilation)
    {
        ImmutableArray<Diagnostic> parseErrors = [.. compilation.GetParseDiagnostics().Where(IsError)];
        if (!parseErrors.IsEmpty)
            return parseErrors;
        ImmutableArray<Diagnostic> diagnostics = compilation.GetDiagnostics();
        DiagnosticSeverity severity = diagnostics.Any(IsError) ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning;
        return [.. diagnostics.Where(diagnostic => diagnostic.Severity == severity)];
    }

    private static ImmutableArray<Diagnostic> CombineDiagnostics(
        ImmutableArray<Diagnostic> compilerDiags,
        ImmutableArray<Diagnostic> findings,
        string filePath)
    {
        if (compilerDiags.IsEmpty && findings.IsEmpty)
            return [];
        return OrderDiagnostics(compilerDiags.AddRange(findings), filePath);
    }

    private static ImmutableArray<Diagnostic> OrderDiagnostics(
        IEnumerable<Diagnostic> diagnostics,
        string filePath) =>
    [
        .. diagnostics
            .Where(diagnostic => !SuppressedDiagnostics.Contains(diagnostic.Id))
            .OrderBy(diagnostic => FileOrder(diagnostic, filePath))
            .ThenBy(DiagnosticPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
    ];

    private static string? DiagnosticPath(Diagnostic diagnostic)
    {
        string? treePath = diagnostic.Location.SourceTree?.FilePath;
        if (!string.IsNullOrEmpty(treePath))
            return treePath;
        string mapped = diagnostic.Location.GetMappedLineSpan().Path;
        return string.IsNullOrEmpty(mapped) ? null : mapped;
    }

    private static int FileOrder(Diagnostic diagnostic, string filePath) =>
        DiagnosticPath(diagnostic) switch
        {
            null => 2,
            string path when string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase) => 0,
            _ => 1
        };

    private static bool IsError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error;

    private static MessageNames ResolveMessageNames(IMessageResolver? messages)
    {
        if (messages is null)
            return MessageNames.For(null);
        MessageNamesCache entry = message_names_cache.GetOrCreateValue(messages);
        return entry.Get(messages);
    }

    private static ScriptOptions BuildLegacyOptions() =>
        ScriptOptions.Default
            .WithReferences(base_references.Value)
            .WithImports(Imports)
            .WithEmitDebugInformation(true)
            .WithOptimizationLevel(OptimizationLevel.Debug);

    [UnconditionalSuppressMessage(
        "SingleFile",
        "IL3000",
        Justification = "Falls back to TryGetRawMetadata when running from a single-file bundle.")]
    private static string? TryGetAssemblyPath(Assembly assembly)
    {
        string loc = assembly.Location;
        return string.IsNullOrEmpty(loc) ? null : loc;
    }

    private static unsafe PortableExecutableReference? TryCreateReferenceFromAssembly(
        Assembly assembly,
        DocumentationProvider? documentation = null)
    {
        AssemblyMetadata? metadata = assembly_metadata_cache.GetOrAdd(assembly, static asm =>
        {
            if (asm.TryGetRawMetadata(out byte* blob, out int length) && blob != null && length > 0)
            {
                ModuleMetadata module = ModuleMetadata.CreateFromMetadata((nint)blob, length);
                return AssemblyMetadata.Create(module);
            }
            string? path = TryGetAssemblyPath(asm);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return AssemblyMetadata.CreateFromFile(path);
            return null!;
        });
        if (metadata is null)
            return null;
        return metadata.GetReference(documentation: documentation, filePath: TryGetAssemblyPath(assembly));
    }

    private static readonly HashSet<string> RequiredFrameworkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System.Private.CoreLib",
        "System.Private.Uri",
        "System.Private.Xml",
        "System.Private.Xml.Linq",
        "System.Private.DataContractSerialization",
        "System.Runtime",
        "netstandard",
        "mscorlib",
        "Microsoft.CSharp",
        "Microsoft.Win32.Primitives",
        "Microsoft.Win32.Registry",
        "System",
        "System.Buffers",
        "System.Collections",
        "System.Collections.Concurrent",
        "System.Collections.Immutable",
        "System.Collections.NonGeneric",
        "System.Collections.Specialized",
        "System.ComponentModel",
        "System.ComponentModel.Primitives",
        "System.ComponentModel.TypeConverter",
        "System.Console",
        "System.Data.Common",
        "System.Diagnostics.Debug",
        "System.Diagnostics.FileVersionInfo",
        "System.Diagnostics.Process",
        "System.Diagnostics.StackTrace",
        "System.Diagnostics.Tools",
        "System.Diagnostics.TraceSource",
        "System.Diagnostics.Tracing",
        "System.Drawing.Primitives",
        "System.Globalization",
        "System.IO",
        "System.IO.Compression",
        "System.IO.Compression.Brotli",
        "System.IO.Compression.ZipFile",
        "System.IO.FileSystem",
        "System.IO.FileSystem.DriveInfo",
        "System.IO.FileSystem.Watcher",
        "System.IO.MemoryMappedFiles",
        "System.IO.Pipes",
        "System.Linq",
        "System.Linq.Expressions",
        "System.Linq.Parallel",
        "System.Linq.Queryable",
        "System.Memory",
        "System.Net.Http",
        "System.Net.Http.Json",
        "System.Net.HttpListener",
        "System.Net.NameResolution",
        "System.Net.NetworkInformation",
        "System.Net.Ping",
        "System.Net.Primitives",
        "System.Net.Requests",
        "System.Net.Security",
        "System.Net.Sockets",
        "System.Net.WebClient",
        "System.Net.WebHeaderCollection",
        "System.Net.WebProxy",
        "System.Net.WebSockets",
        "System.Net.WebSockets.Client",
        "System.Numerics",
        "System.Numerics.Vectors",
        "System.ObjectModel",
        "System.Reflection",
        "System.Reflection.Emit",
        "System.Reflection.Emit.ILGeneration",
        "System.Reflection.Emit.Lightweight",
        "System.Reflection.Extensions",
        "System.Reflection.Primitives",
        "System.Runtime.Extensions",
        "System.Runtime.InteropServices",
        "System.Runtime.InteropServices.RuntimeInformation",
        "System.Runtime.Intrinsics",
        "System.Runtime.Numerics",
        "System.Runtime.Serialization.Json",
        "System.Runtime.Serialization.Primitives",
        "System.Runtime.Serialization.Xml",
        "System.Security.Claims",
        "System.Security.Cryptography",
        "System.Text.Encoding",
        "System.Text.Encoding.Extensions",
        "System.Text.Encodings.Web",
        "System.Text.Json",
        "System.Text.RegularExpressions",
        "System.Threading",
        "System.Threading.Channels",
        "System.Threading.Tasks",
        "System.Threading.Tasks.Extensions",
        "System.Threading.Tasks.Parallel",
        "System.Threading.Thread",
        "System.Threading.ThreadPool",
        "System.Threading.Timer",
        "System.ValueTuple",
        "System.Web.HttpUtility",
        "System.Xml.Linq",
        "System.Xml.ReaderWriter",
        "System.Xml.XDocument",
        "System.Xml.XmlDocument",
        "System.Xml.XmlSerializer",
        "System.Xml.XPath",
        "System.Xml.XPath.XDocument"
    };

    private static bool IsFrameworkAssemblyName(string name) => RequiredFrameworkNames.Contains(name);

    private static ImmutableArray<string> ResolveFrameworkReferencePaths()
    {
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is not string trusted)
            return [];

        var required = new HashSet<string>(RequiredFrameworkNames, StringComparer.OrdinalIgnoreCase);

        foreach (Assembly assembly in ReferenceAssemblies)
        {
            foreach (AssemblyName dep in assembly.GetReferencedAssemblies())
            {
                if (dep.Name is not null &&
                    !dep.Name.StartsWith("QX.", StringComparison.OrdinalIgnoreCase) &&
                    !dep.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase) &&
                    !dep.Name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase))
                {
                    required.Add(dep.Name);
                }
            }
        }

        var paths = ImmutableArray.CreateBuilder<string>(required.Count);
        foreach (string path in trusted.Split(Path.PathSeparator))
        {
            if (string.IsNullOrEmpty(path))
                continue;
            string name = Path.GetFileNameWithoutExtension(path);
            if (required.Contains(name) && File.Exists(path))
                paths.Add(path);
        }
        return paths.ToImmutable();
    }

    private static HashSet<string> BuildBaseReferencePathSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in framework_reference_paths.Value)
        {
            try
            {
                set.Add(Path.GetFullPath(path));
            }
            catch
            {
            }
        }
        foreach (Assembly assembly in ReferenceAssemblies)
        {
            string? file = TryGetAssemblyPath(assembly);
            if (!string.IsNullOrEmpty(file))
            {
                try
                {
                    set.Add(Path.GetFullPath(file));
                }
                catch
                {
                }
            }
        }
        return set;
    }

    private static ImmutableArray<MetadataReference> BuildBaseReferences()
    {
        var seen_names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = ImmutableArray.CreateBuilder<MetadataReference>();

        foreach (Assembly assembly in ReferenceAssemblies)
        {
            string? asm_name = assembly.GetName().Name;
            if (asm_name is not null)
                seen_names.Add(asm_name);
            if (TryCreateReferenceFromAssembly(assembly) is { } raw_ref)
                refs.Add(raw_ref);
        }

        var loaded_by_name = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!asm.IsDynamic && asm.GetName().Name is { } n)
                loaded_by_name.TryAdd(n, asm);
        }

        foreach (string path in framework_reference_paths.Value)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (!seen_names.Add(name))
                continue;
            if (loaded_by_name.TryGetValue(name, out Assembly? loaded) &&
                TryCreateReferenceFromAssembly(loaded) is { } raw_ref)
            {
                refs.Add(raw_ref);
            }
            else
            {
                refs.Add(GetMetadataReference(path));
            }
        }

        foreach (string required_name in RequiredFrameworkNames)
        {
            if (!seen_names.Add(required_name))
                continue;
            try
            {
                Assembly loaded = loaded_by_name.TryGetValue(required_name, out Assembly? existing)
                    ? existing
                    : Assembly.Load(new AssemblyName(required_name));
                if (TryCreateReferenceFromAssembly(loaded) is { } raw_ref)
                    refs.Add(raw_ref);
            }
            catch
            {
            }
        }

        return refs.ToImmutable();
    }

    private static string BuildReferenceStamp()
    {
        var sb = new StringBuilder();
        sb.Append(compiler_cache_version).Append('|');
        sb.Append(Environment.Version).Append('|');
        foreach (Assembly assembly in ReferenceAssemblies)
            sb.Append(assembly.ManifestModule.ModuleVersionId.ToString("N")).Append('|');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static CSharpCompilation BuildTemplateCompilation()
    {
        var suppressed = SuppressedDiagnostics.ToDictionary(
            id => id,
            _ => ReportDiagnostic.Suppress,
            StringComparer.Ordinal);

        var options = new CSharpCompilationOptions(
            outputKind: OutputKind.DynamicallyLinkedLibrary,
            usings: Imports,
            optimizationLevel: OptimizationLevel.Debug,
            checkOverflow: false,
            concurrentBuild: true,
            deterministic: false,
            nullableContextOptions: NullableContextOptions.Disable,
            specificDiagnosticOptions: suppressed,
            scriptClassName: "Submission#0");

        return CSharpCompilation.CreateScriptCompilation(
            assemblyName: "QxScript",
            syntaxTree: null,
            references: base_references.Value,
            options: options,
            returnType: typeof(object),
            globalsType: typeof(ScriptGlobals));
    }

    private static string ComputeCacheKey(string code, string fileName)
    {
        string input = string.Concat(reference_stamp.Value, "\n", fileName, "\n", code);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    private static bool TryGetCached(string key, out CachedArtifact artifact)
    {
        lock (cache_gate)
        {
            if (memory_cache.TryGetValue(key, out LinkedListNode<CachedEntry>? node))
            {
                cache_lru.Remove(node);
                cache_lru.AddFirst(node);
                artifact = node.Value.Artifact;
                return true;
            }
        }

        if (TryReadDiskCache(key, out artifact))
        {
            StoreInMemory(key, artifact);
            return true;
        }

        artifact = default;
        return false;
    }

    private static void StoreCached(string key, byte[] peBytes, byte[] pdbBytes)
    {
        var artifact = new CachedArtifact(peBytes, pdbBytes);
        StoreInMemory(key, artifact);
        if (peBytes.Length <= max_disk_cache_pe_bytes)
        {
            _ = Task.Run(() => WriteDiskCache(key, peBytes, pdbBytes));
        }
    }

    private static void StoreInMemory(string key, CachedArtifact artifact)
    {
        lock (cache_gate)
        {
            if (memory_cache.TryGetValue(key, out LinkedListNode<CachedEntry>? existing))
            {
                cache_lru.Remove(existing);
                cache_lru.AddFirst(existing);
                return;
            }
            var node = new LinkedListNode<CachedEntry>(new CachedEntry(key, artifact));
            cache_lru.AddFirst(node);
            memory_cache[key] = node;
            while (memory_cache.Count > cache_capacity && cache_lru.Last is { } oldest)
            {
                cache_lru.RemoveLast();
                memory_cache.Remove(oldest.Value.Key);
            }
        }
    }

    private static string DiskCachePath(string key) =>
        Path.Combine(StoragePaths.Cache, "scripts", key + ".qxc");

    private static bool TryReadDiskCache(string key, out CachedArtifact artifact)
    {
        artifact = default;
        string path = DiskCachePath(key);
        if (!File.Exists(path))
            return false;
        try
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length < 12)
                return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0, 4)) != disk_cache_magic)
                return false;
            int peLen = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(4, 4));
            int pdbLen = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8, 4));
            if (peLen < 0 || pdbLen < 0 || 12L + peLen + pdbLen != raw.Length)
                return false;
            byte[] peBytes = peLen > 0 ? raw.AsSpan(12, peLen).ToArray() : [];
            byte[] pdbBytes = pdbLen > 0 ? raw.AsSpan(12 + peLen, pdbLen).ToArray() : [];
            artifact = new CachedArtifact(peBytes, pdbBytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteDiskCache(string key, byte[] peBytes, byte[] pdbBytes)
    {
        try
        {
            string path = DiskCachePath(key);
            string? dir = Path.GetDirectoryName(path);
            if (dir is not null)
                Directory.CreateDirectory(dir);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Span<byte> header = stackalloc byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), disk_cache_magic);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), peBytes.Length);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), pdbBytes.Length);
                stream.Write(header);
                if (peBytes.Length > 0)
                    stream.Write(peBytes);
                if (pdbBytes.Length > 0)
                    stream.Write(pdbBytes);
            }
            File.Move(temp, path, overwrite: true);
            if (dir is not null && (Interlocked.Increment(ref s_disk_writes) & 15) == 0)
                PruneDiskCache(dir);
        }
        catch
        {
        }
    }

    private static void PruneDiskCache(string dir)
    {
        try
        {
            FileInfo[] files = new DirectoryInfo(dir)
                .GetFiles("*.qxc")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToArray();
            long total_bytes = 0;
            for (int i = 0; i < files.Length; i++)
            {
                total_bytes += files[i].Length;
                if (i >= max_disk_cache_files || total_bytes > max_disk_cache_bytes)
                {
                    try
                    {
                        files[i].Delete();
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }
    }

    private sealed class BoxedId(long id)
    {
        public long Id { get; } = id;
    }

    private readonly record struct CachedArtifact(byte[] PeBytes, byte[] PdbBytes);
    private readonly record struct CachedEntry(string Key, CachedArtifact Artifact);
    private readonly record struct AnalyzerCacheKey(string CacheKey, long ResolverId, long BindingId);
    private readonly record struct AnalyzerCacheEntry(AnalyzerCacheKey Key, ImmutableArray<Diagnostic> Diagnostics);

    private sealed class MessageNamesCache
    {
        private object? _last_binding;
        private MessageNames? _names;

        public MessageNames Get(IMessageResolver resolver)
        {
            object? binding = resolver.ActiveCatalogBinding;
            if (_names is not null && ReferenceEquals(_last_binding, binding))
                return _names;
            MessageNames built = MessageNames.For(resolver);
            _last_binding = binding;
            _names = built;
            return built;
        }
    }
}

internal sealed class ScriptAssemblyLoadContext : AssemblyLoadContext
{
    private readonly IReadOnlyDictionary<string, string>? _extra_assemblies;
    private readonly string[] _probe_dirs;
    private readonly AssemblyDependencyResolver[] _resolvers;

    public ScriptAssemblyLoadContext(IReadOnlyDictionary<string, string>? extraAssemblies)
        : base("QxScript", isCollectible: true)
    {
        _extra_assemblies = extraAssemblies;
        if (extraAssemblies is { Count: > 0 })
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var resolvers = new List<AssemblyDependencyResolver>(extraAssemblies.Count);
            foreach (string path in extraAssemblies.Values)
            {
                if (Path.GetDirectoryName(path) is { Length: > 0 } dir)
                    dirs.Add(dir);
                try
                {
                    if (File.Exists(path))
                        resolvers.Add(new AssemblyDependencyResolver(path));
                }
                catch
                {
                }
            }
            _probe_dirs = [.. dirs];
            _resolvers = [.. resolvers];
        }
        else
        {
            _probe_dirs = [];
            _resolvers = [];
        }
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not { } name)
            return null;
        if (_extra_assemblies is not null &&
            _extra_assemblies.TryGetValue(name, out string? direct) &&
            File.Exists(direct))
        {
            return LoadFromAssemblyPath(direct);
        }
        foreach (AssemblyDependencyResolver resolver in _resolvers)
        {
            string? resolved = resolver.ResolveAssemblyToPath(assemblyName);
            if (resolved is not null && File.Exists(resolved))
                return LoadFromAssemblyPath(resolved);
        }
        foreach (string dir in _probe_dirs)
        {
            string candidate = Path.Combine(dir, name + ".dll");
            if (File.Exists(candidate))
                return LoadFromAssemblyPath(candidate);
        }
        return null;
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        foreach (AssemblyDependencyResolver resolver in _resolvers)
        {
            string? resolved = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (resolved is not null && File.Exists(resolved))
                return LoadUnmanagedDllFromPath(resolved);
        }
        string ext = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        foreach (string dir in _probe_dirs)
        {
            string direct = Path.Combine(dir, unmanagedDllName);
            if (File.Exists(direct))
                return LoadUnmanagedDllFromPath(direct);
            if (!unmanagedDllName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                string with_ext = direct + ext;
                if (File.Exists(with_ext))
                    return LoadUnmanagedDllFromPath(with_ext);
                string with_lib = Path.Combine(dir, "lib" + unmanagedDllName + ext);
                if (File.Exists(with_lib))
                    return LoadUnmanagedDllFromPath(with_lib);
            }
        }
        return 0;
    }
}

public sealed class ScriptProgram : IDisposable
{
    private readonly byte[]? _pe_bytes;
    private readonly byte[]? _pdb_bytes;
    private readonly IReadOnlyDictionary<string, string>? _extra_references;
    private readonly object _alc_gate = new();
    private ScriptAssemblyLoadContext? _alc;
    private ImmutableArray<Diagnostic> _diagnostics;
    private readonly bool _has_errors;
    private bool _disposed;

    public ImmutableArray<Diagnostic> Diagnostics => _diagnostics;
    public bool HasErrors => _has_errors;

    internal ScriptProgram(
        byte[]? peBytes,
        byte[]? pdbBytes,
        IReadOnlyDictionary<string, string>? extraReferences,
        ImmutableArray<Diagnostic> diagnostics)
    {
        _pe_bytes = peBytes;
        _pdb_bytes = pdbBytes;
        _extra_references = extraReferences;
        _diagnostics = diagnostics;
        _has_errors = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
    }

    internal void ReleaseDiagnostics() => _diagnostics = [];

    public async Task RunAsync(ScriptGlobals globals, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pe_bytes is null || _has_errors)
            throw new CompilationErrorException("Script compilation failed.", _diagnostics);

        CancellationToken scriptCancellation = cancellationToken.CanBeCanceled
            ? cancellationToken
            : globals.BaseCancellationToken;

        if (_pe_bytes.Length == 0)
        {
            scriptCancellation.ThrowIfCancellationRequested();
            return;
        }

        Func<object?[], Task<object>> factory = LoadFactory();
        using IDisposable scope = ScriptExecutionContext.Enter(scriptCancellation);
        _ = await factory([globals, null]).ConfigureAwait(false);
        scriptCancellation.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        ScriptAssemblyLoadContext? toUnload;
        lock (_alc_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _diagnostics = [];
            toUnload = _alc;
            _alc = null;
        }
        toUnload?.Unload();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Func<object?[], Task<object>> LoadFactory()
    {
        var alc = new ScriptAssemblyLoadContext(_extra_references);
        ScriptAssemblyLoadContext? previous;
        lock (_alc_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _alc;
            _alc = alc;
        }
        previous?.Unload();

        using var peStream = new MemoryStream(_pe_bytes!, writable: false);
        using MemoryStream? pdbStream = _pdb_bytes is { Length: > 0 } ? new MemoryStream(_pdb_bytes, writable: false) : null;
        Assembly assembly = pdbStream is not null
            ? alc.LoadFromStream(peStream, pdbStream)
            : alc.LoadFromStream(peStream);

        Type entryType = assembly.GetType("Submission#0")
            ?? throw new InvalidOperationException("Compiled script assembly is missing its entry type.");
        MethodInfo factoryMethod = entryType.GetMethod("<Factory>", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Compiled script assembly is missing its factory method.");
        return factoryMethod.CreateDelegate<Func<object?[], Task<object>>>();
    }
}
