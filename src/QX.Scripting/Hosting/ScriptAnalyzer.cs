using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis;

namespace Qx.Scripting.Hosting;

[SuppressMessage(
    "MicrosoftCodeAnalysisCorrectness",
    "RS1001",
    Justification = "ScriptEngine creates the analyzer itself; no compiler or IDE discovers it by attribute.")]
[SuppressMessage(
    "MicrosoftCodeAnalysisReleaseTracking",
    "RS2008",
    Justification = "The analyzer runs inside QX and is never shipped as an analyzer package.")]
internal sealed class ScriptAnalyzer(MessageNames names) : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor unknown_message = new(
        "QX1001",
        "Unknown message name",
        "{0}",
        "QX",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The name is neither in the message registry nor in the bound client catalog for the call's direction, so a handler never runs, a wait times out and a send throws.");

    private static readonly DiagnosticDescriptor model_mismatch = new(
        "QX1002",
        "Message parsed as a different model",
        "{0}",
        "QX",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The message's contract parses it into another QX model, so every matching packet fails to parse.");

    private static readonly DiagnosticDescriptor unknown_directive = new(
        "QX1004",
        "Unknown panel directive",
        "{0}",
        "QX",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The panel ignores a //@ui directive it does not know.");

    private static readonly DiagnosticDescriptor undeclared_control = new(
        "QX1005",
        "Undeclared panel control",
        "{0}",
        "QX",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The panel declares no control with the name and the script never stores it with Ui.Set, so reads return their fallback and the panel ignores writes.");

    private static readonly FrozenDictionary<string, MessageDirection> message_methods = new Dictionary<string, MessageDirection>
    {
        [nameof(ScriptGlobals.OnIn)] = MessageDirection.In,
        [nameof(ScriptGlobals.SendToClient)] = MessageDirection.In,
        [nameof(ScriptGlobals.OnOut)] = MessageDirection.Out,
        [nameof(ScriptGlobals.SendToServer)] = MessageDirection.Out,
        [nameof(ScriptGlobals.Receive)] = MessageDirection.Both,
        [nameof(ScriptGlobals.ReceiveAsync)] = MessageDirection.Both,
        [nameof(ScriptGlobals.ReceiveAnyAsync)] = MessageDirection.Both,
        [nameof(ScriptGlobals.TryReceive)] = MessageDirection.Both
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> control_methods = new[]
    {
        nameof(ScriptUi.String),
        nameof(ScriptUi.Text),
        nameof(ScriptUi.Select),
        nameof(ScriptUi.Int),
        nameof(ScriptUi.Number),
        nameof(ScriptUi.Bool),
        nameof(ScriptUi.File),
        nameof(ScriptUi.FileText),
        nameof(ScriptUi.Set),
        nameof(ScriptUi.Log),
        nameof(ScriptUi.Clear),
        nameof(ScriptUi.Progress),
        nameof(ScriptUi.Indeterminate),
        nameof(ScriptUi.SetOptions),
        nameof(ScriptUi.Validation),
        nameof(ScriptUi.Status),
        nameof(ScriptUi.Enable),
        nameof(ScriptUi.Show),
        nameof(ScriptUi.AddRow),
        nameof(ScriptUi.SetRows),
        nameof(ScriptUi.Busy),
        nameof(ScriptUi.OnClick),
        nameof(ScriptUi.OnChange),
        nameof(ScriptUi.Clicked)
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string directive_names = string.Join(", ",
        UiSpec.Directives.SelectMany(directive => directive.Aliases.Prepend(directive.Key)).Order(StringComparer.Ordinal));

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [unknown_message, model_mismatch, unknown_directive, undeclared_control, .. WiredScriptChecks.Diagnostics];

    public static ImmutableArray<Diagnostic> Analyze(Compilation compilation, MessageNames names) =>
        AnalyzeDirect(compilation, names, CancellationToken.None);

    [SuppressMessage(
        "MicrosoftCodeAnalysisCorrectness",
        "RS1030",
        Justification = "Direct host-side analysis runs outside the Roslyn analyzer driver.")]
    public static ImmutableArray<Diagnostic> AnalyzeDirect(
        Compilation compilation,
        MessageNames names,
        CancellationToken ct)
    {
        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        void Report(Diagnostic d) => diagnostics.Add(d);

        INamedTypeSymbol? globals = compilation.GetTypeByMetadataName(typeof(ScriptGlobals).FullName!);
        INamedTypeSymbol? ui = compilation.GetTypeByMetadataName(typeof(ScriptUi).FullName!);
        INamedTypeSymbol? header_index = compilation.GetTypeByMetadataName(typeof(HeaderIndex).FullName!);
        ScriptChecks? checks = globals is not null && ui is not null && header_index is not null
            ? new ScriptChecks(names, compilation, globals, ui, header_index)
            : null;

        var wired_symbols = WiredScriptChecks.CreateLazySymbols(compilation);
        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            if (checks is not null)
                checks.CheckDirectivesCore(tree, Report, ct);
            SemanticModel model = compilation.GetSemanticModel(tree, ignoreAccessibility: false);
            if (checks is not null)
                checks.CheckCallsCore(model, Report, ct);
            WiredScriptChecks.AnalyzeDirect(wired_symbols, model, Report, ct);
        }

        return diagnostics.ToImmutable();
    }

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(Start);
    }

    private void Start(CompilationStartAnalysisContext context)
    {
        WiredScriptChecks.Register(context);
        Compilation compilation = context.Compilation;
        if (compilation.GetTypeByMetadataName(typeof(ScriptGlobals).FullName!) is not { } globals ||
            compilation.GetTypeByMetadataName(typeof(ScriptUi).FullName!) is not { } ui ||
            compilation.GetTypeByMetadataName(typeof(HeaderIndex).FullName!) is not { } header_index)
        {
            return;
        }

        var checks = new ScriptChecks(names, compilation, globals, ui, header_index);
        context.RegisterSyntaxTreeAction(checks.CheckDirectives);
        context.RegisterSemanticModelAction(checks.CheckCalls);
    }

    private sealed class ScriptChecks(
        MessageNames names,
        Compilation compilation,
        INamedTypeSymbol globals,
        INamedTypeSymbol ui,
        INamedTypeSymbol header_index)
    {
        private readonly ConcurrentDictionary<SyntaxTree, UiSpec> _panels = new();
        private readonly ConcurrentDictionary<Type, INamedTypeSymbol?> _models = new();

        public void CheckDirectives(SyntaxTreeAnalysisContext context) =>
            CheckDirectivesCore(context.Tree, context.ReportDiagnostic, context.CancellationToken);

        public void CheckDirectivesCore(SyntaxTree tree, Action<Diagnostic> report, CancellationToken ct)
        {
            foreach (UiUnknownDirective directive in Panel(tree, ct).UnknownDirectives)
            {
                report(Diagnostic.Create(
                    unknown_directive,
                    Location.Create(tree, new TextSpan(directive.Offset, directive.Key.Length)),
                    $"'//@ui:{directive.Key}' is not a panel directive. The directives are {directive_names}."));
            }
        }

        public void CheckCalls(SemanticModelAnalysisContext context) =>
            CheckCallsCore(context.SemanticModel, context.ReportDiagnostic, context.CancellationToken);

        public void CheckCallsCore(SemanticModel model, Action<Diagnostic> report, CancellationToken ct)
        {
            List<ControlCall>? controls = null;
            foreach (SyntaxNode node in model.SyntaxTree.GetRoot(ct).DescendantNodes())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax invocation:
                        if (MightBeRelevantInvocation(invocation))
                            CheckInvocation(model, invocation, ref controls, report, ct);
                        break;
                    case ElementAccessExpressionSyntax access:
                        if (MightBeHeaderLookup(access))
                            CheckHeaderLookup(model, access, report, ct);
                        break;
                }
            }
            if (controls is not null)
                CheckControls(model, controls, report, ct);
        }

        private static bool MightBeRelevantInvocation(InvocationExpressionSyntax invocation)
        {
            string? name = invocation.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                GenericNameSyntax generic => generic.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                _ => null
            };
            return name is not null && (message_methods.ContainsKey(name) || control_methods.Contains(name));
        }

        private static bool MightBeHeaderLookup(ElementAccessExpressionSyntax access)
        {
            string? target = access.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                _ => null
            };
            return target is nameof(ScriptGlobals.In) or nameof(ScriptGlobals.Out);
        }

        private void CheckInvocation(
            SemanticModel model,
            InvocationExpressionSyntax invocation,
            ref List<ControlCall>? controls,
            Action<Diagnostic> report,
            CancellationToken ct)
        {
            if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method)
                return;
            if (SymbolEqualityComparer.Default.Equals(method.ContainingType, globals) &&
                message_methods.TryGetValue(method.Name, out MessageDirection direction))
            {
                CheckMessages(model, invocation.ArgumentList, method, direction, report, ct);
            }
            else if (SymbolEqualityComparer.Default.Equals(method.ContainingType, ui) &&
                     control_methods.Contains(method.Name) &&
                     Arguments(invocation.ArgumentList, method.Parameters)
                         .Where(argument => argument.Parameter.Ordinal == 0)
                         .Select(argument => argument.Value)
                         .FirstOrDefault() is { } value &&
                     Constant(model, value, ct) is { } control)
            {
                (controls ??= []).Add(new ControlCall(method.Name, value, control));
            }
        }

        private void CheckHeaderLookup(
            SemanticModel model,
            ElementAccessExpressionSyntax access,
            Action<Diagnostic> report,
            CancellationToken ct)
        {
            if (model.GetSymbolInfo(access, ct).Symbol is not IPropertySymbol { IsIndexer: true } indexer ||
                !SymbolEqualityComparer.Default.Equals(indexer.ContainingType, header_index) ||
                model.GetSymbolInfo(access.Expression, ct).Symbol is not IPropertySymbol source ||
                !SymbolEqualityComparer.Default.Equals(source.ContainingType, globals) ||
                source.Name is not (nameof(ScriptGlobals.In) or nameof(ScriptGlobals.Out)))
            {
                return;
            }

            MessageDirection direction = source.Name == nameof(ScriptGlobals.In) ? MessageDirection.In : MessageDirection.Out;
            foreach (ArgumentSyntax argument in access.ArgumentList.Arguments)
            {
                if (Constant(model, argument.Expression, ct) is { } name && !names.IsKnown(direction, name))
                    Report(report, unknown_message, argument.Expression, names.Unknown(direction, name));
            }
        }

        private void CheckMessages(
            SemanticModel model,
            ArgumentListSyntax arguments,
            IMethodSymbol method,
            MessageDirection direction,
            Action<Diagnostic> report,
            CancellationToken ct)
        {
            INamedTypeSymbol? targetModel = method.IsGenericMethod &&
                method.TypeArguments[0] is INamedTypeSymbol argument &&
                MessageNames.IsModelAssembly(argument.ContainingAssembly?.Name)
                    ? argument
                    : null;

            foreach (ExpressionSyntax value in Arguments(arguments, method.Parameters).SelectMany(NameValues))
            {
                if (Constant(model, value, ct) is not { } name)
                    continue;
                if (!names.IsKnown(direction, name))
                    Report(report, unknown_message, value, names.Unknown(direction, name));
                else if (targetModel is not null)
                    CheckModel(report, value, direction, name, targetModel);
            }
        }

        private void CheckModel(
            Action<Diagnostic> report,
            ExpressionSyntax value,
            MessageDirection direction,
            string name,
            INamedTypeSymbol model)
        {
            bool IsModel(Type type) => SymbolEqualityComparer.Default.Equals(ModelSymbol(type), model);
            if (names.ModelDirections(direction, name, IsModel) == MessageDirection.None)
                Report(report, model_mismatch, value, names.Mismatch(direction, name, model.Name, IsModel));
        }

        private void CheckControls(
            SemanticModel model,
            List<ControlCall> controls,
            Action<Diagnostic> report,
            CancellationToken ct)
        {
            if (controls.Count == 0)
                return;
            UiSpec panel = Panel(model.SyntaxTree, ct);
            if (!panel.HasUi)
                return;

            var declared = new HashSet<string>(panel.Controls, StringComparer.OrdinalIgnoreCase);
            declared.UnionWith(controls.Where(control => control.Method == nameof(ScriptUi.Set)).Select(control => control.Name));
            foreach (ControlCall control in controls)
            {
                if (!declared.Contains(control.Name))
                    Report(report, undeclared_control, control.Value, $"The panel declares no control named '{control.Name}'.");
            }
        }

        private UiSpec Panel(SyntaxTree tree, CancellationToken cancellation_token) =>
            _panels.GetOrAdd(tree, key => UiSpec.Parse(key.GetText(cancellation_token).ToString()));

        private INamedTypeSymbol? ModelSymbol(Type type) =>
            _models.GetOrAdd(type, key => compilation.GetTypeByMetadataName(key.FullName!));

        private static IEnumerable<Argument> Arguments(BaseArgumentListSyntax list, ImmutableArray<IParameterSymbol> parameters)
        {
            for (int index = 0; index < list.Arguments.Count; index++)
            {
                ArgumentSyntax argument = list.Arguments[index];
                IParameterSymbol? parameter = argument.NameColon is { } name
                    ? parameters.FirstOrDefault(candidate => candidate.Name == name.Name.Identifier.ValueText)
                    : index < parameters.Length
                        ? parameters[index]
                        : parameters.LastOrDefault(candidate => candidate.IsParams);
                if (parameter is not null)
                    yield return new Argument(parameter, argument.Expression);
            }
        }

        private static IEnumerable<ExpressionSyntax> NameValues(Argument argument) =>
            argument.Parameter.Type switch
            {
                { SpecialType: SpecialType.System_String } => [argument.Value],
                IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String } => argument.Value switch
                {
                    ImplicitArrayCreationExpressionSyntax creation => creation.Initializer.Expressions,
                    ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions,
                    CollectionExpressionSyntax collection => collection.Elements.OfType<ExpressionElementSyntax>().Select(element => element.Expression),
                    _ => [argument.Value]
                },
                _ => []
            };

        private static string? Constant(SemanticModel model, ExpressionSyntax value, CancellationToken ct) =>
            model.GetConstantValue(value, ct) is { HasValue: true, Value: string text } &&
            !string.IsNullOrWhiteSpace(text)
                ? text
                : null;

        private static void Report(Action<Diagnostic> report, DiagnosticDescriptor descriptor, ExpressionSyntax value, string message) =>
            report(Diagnostic.Create(descriptor, value.GetLocation(), message));

        private readonly record struct Argument(IParameterSymbol Parameter, ExpressionSyntax Value);

        private readonly record struct ControlCall(string Method, ExpressionSyntax Value, string Name);
    }
}
