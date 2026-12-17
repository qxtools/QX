using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis;
using Qx.Game.Wired;
using Qx.Model.Wired;

namespace Qx.Scripting.Hosting;

[SuppressMessage("MicrosoftCodeAnalysisReleaseTracking", "RS2008", Justification = "Diagnostics run inside the script host, not an analyzer package.")]
internal static class WiredScriptChecks
{
    internal static readonly DiagnosticDescriptor invalid_value = new("QX1101", "Invalid Wired setting", "{0}",
        "QX", DiagnosticSeverity.Warning, true);
    internal static readonly DiagnosticDescriptor incomplete_area = new("QX1102", "Incomplete Wired area", "{0}",
        "QX", DiagnosticSeverity.Warning, true);

    private static readonly FrozenDictionary<string, WiredFormDefinition> forms = WiredFormRegistry.Definitions
        .ToFrozenDictionary(form => "Qx.Model.Wired." + form.SettingsType, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, FrozenDictionary<string, WiredFormFieldDefinition>> fields_by_type =
        WiredFormRegistry.Definitions.ToFrozenDictionary(
            form => "Qx.Model.Wired." + form.SettingsType,
            form => form.Fields.ToFrozenDictionary(f => property_name(f.Name), StringComparer.Ordinal),
            StringComparer.Ordinal);

    private static readonly FrozenSet<string> known_field_names = WiredFormRegistry.Definitions
        .SelectMany(form => form.Fields)
        .Select(field => property_name(field.Name))
        .ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> area_selector_types = WiredFormRegistry.Definitions
        .Where(form => form.Category == WiredFormCategory.Selector && form.Fields.Any(field => field.Name == "width"))
        .Select(form => form.SettingsType)
        .OfType<string>()
        .ToFrozenSet(StringComparer.Ordinal);

    internal static ImmutableArray<DiagnosticDescriptor> Diagnostics => [invalid_value, incomplete_area];

    internal static void Register(CompilationStartAnalysisContext context)
    {
        var symbols = CompilationSymbols.Create(context.Compilation);
        if (symbols is null)
            return;
        context.RegisterSyntaxNodeAction(c => CheckAssignment(c.SemanticModel, (AssignmentExpressionSyntax)c.Node, symbols, c.ReportDiagnostic, c.CancellationToken), SyntaxKind.SimpleAssignmentExpression);
        context.RegisterSyntaxNodeAction(c => CheckInvocation(c.SemanticModel, (InvocationExpressionSyntax)c.Node, symbols, c.ReportDiagnostic, c.CancellationToken), SyntaxKind.InvocationExpression);
    }

    internal static Lazy<CompilationSymbols?> CreateLazySymbols(Compilation compilation) =>
        new(() => CompilationSymbols.Create(compilation), LazyThreadSafetyMode.None);

    internal static void AnalyzeDirect(
        Lazy<CompilationSymbols?> lazy_symbols,
        SemanticModel model,
        Action<Diagnostic> report,
        CancellationToken ct)
    {
        foreach (SyntaxNode node in model.SyntaxTree.GetRoot(ct).DescendantNodes())
        {
            if (node is AssignmentExpressionSyntax assign &&
                assign.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                assign.Left is MemberAccessExpressionSyntax member &&
                known_field_names.Contains(member.Name.Identifier.ValueText))
            {
                if (lazy_symbols.Value is { } symbols)
                    CheckAssignment(model, assign, symbols, report, ct);
            }
            else if (node is InvocationExpressionSyntax invoke && IsPotentialAreaAdd(invoke))
            {
                if (lazy_symbols.Value is { } symbols)
                    CheckInvocation(model, invoke, symbols, report, ct);
            }
        }
    }

    private static bool IsPotentialAreaAdd(InvocationExpressionSyntax expression)
    {
        GenericNameSyntax? generic = expression.Expression switch
        {
            MemberAccessExpressionSyntax { Name: GenericNameSyntax g } => g,
            GenericNameSyntax g => g,
            _ => null
        };
        if (generic is null || generic.Identifier.ValueText != "Add" || generic.TypeArgumentList.Arguments.Count != 1)
            return false;
        string typeName = generic.TypeArgumentList.Arguments[0] switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            _ => string.Empty
        };
        return area_selector_types.Contains(typeName);
    }

    private static void CheckAssignment(
        SemanticModel model,
        AssignmentExpressionSyntax expression,
        CompilationSymbols symbols,
        Action<Diagnostic> report,
        CancellationToken ct)
    {
        if (expression.Left is not MemberAccessExpressionSyntax member ||
            !known_field_names.Contains(member.Name.Identifier.ValueText))
        {
            return;
        }
        if (model.GetSymbolInfo(expression.Left, ct).Symbol is not IPropertySymbol property ||
            !symbols.FormBySymbol.TryGetValue(property.ContainingType, out FormLookup lookup) ||
            !lookup.Fields.TryGetValue(property.Name, out WiredFormFieldDefinition? field))
        {
            return;
        }

        Optional<object?> value = model.GetConstantValue(expression.Right, ct);
        if (!value.HasValue || value.Value is null)
            return;

        string? problem = null;
        if (value.Value is string text && field.MaximumLength is { } length && text.Length > length)
            problem = $"{property.Name} accepts at most {length} characters.";
        if (value.Value is int number)
        {
            if (field.Minimum is { } minimum && number < minimum || field.Maximum is { } maximum && number > maximum)
                problem = $"{property.Name}: {field.Values}.";
            IReadOnlyList<WiredFormChoice> choices = WiredFormChoices.Get(lookup.Form, field.Name);
            if (choices.Count > 0 && !WiredFormChoices.IsFlags(lookup.Form, field.Name) && !choices.Any(choice => choice.Value == number))
                problem = $"{property.Name}: use {string.Join(", ", choices.Select(choice => choice.Name))}.";
        }
        if (problem is not null)
            report(Diagnostic.Create(invalid_value, expression.Right.GetLocation(), problem));
    }

    private static void CheckInvocation(
        SemanticModel model,
        InvocationExpressionSyntax expression,
        CompilationSymbols symbols,
        Action<Diagnostic> report,
        CancellationToken ct)
    {
        GenericNameSyntax? generic = expression.Expression switch
        {
            MemberAccessExpressionSyntax { Name: GenericNameSyntax g } => g,
            GenericNameSyntax g => g,
            _ => null
        };
        if (generic is null || generic.Identifier.ValueText != "Add" || generic.TypeArgumentList.Arguments.Count != 1)
            return;
        string typeName = generic.TypeArgumentList.Arguments[0] switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            _ => ""
        };
        if (typeName.Length > 0 && !area_selector_types.Contains(typeName))
            return;

        if (model.GetSymbolInfo(expression, ct).Symbol is not IMethodSymbol method ||
            method.Name != "Add" ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.StackPlan) ||
            method.TypeArguments.Length != 1 ||
            !symbols.FormBySymbol.TryGetValue(method.TypeArguments[0], out FormLookup lookup) ||
            lookup.Form.Category != WiredFormCategory.Selector ||
            !lookup.Fields.ContainsKey("Width"))
        {
            return;
        }

        LambdaExpressionSyntax? lambda = expression.ArgumentList.Arguments.Select(argument => argument.Expression).OfType<LambdaExpressionSyntax>().FirstOrDefault();
        if (lambda is null)
            return;

        if (symbols.WiredSettings is not null)
        {
            foreach (InvocationExpressionSyntax call in lambda.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                string? callName = call.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    _ => null
                };
                if (callName == "Area" &&
                    model.GetSymbolInfo(call, ct).Symbol is IMethodSymbol helper &&
                    helper.Name == "Area" &&
                    SymbolEqualityComparer.Default.Equals(helper.ContainingType, symbols.WiredSettings))
                {
                    return;
                }
            }
        }

        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (AssignmentExpressionSyntax assign in lambda.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (model.GetSymbolInfo(assign.Left, ct).Symbol is IPropertySymbol prop)
                present.Add(prop.Name);
        }

        List<string>? missing = null;
        foreach (string req in required_area_fields)
        {
            if (!present.Contains(req))
                (missing ??= []).Add(req);
        }
        if (missing is not null)
        {
            report(Diagnostic.Create(incomplete_area, lambda.GetLocation(),
                $"Set {string.Join(", ", missing)} for a new area selector, or use WiredSettings.Area(form, x, y, width, height)."));
        }
    }

    private static readonly string[] required_area_fields = ["X", "Y", "Width", "Height"];

    private static string property_name(string name) => string.Concat(name.Split('_').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    internal readonly record struct FormLookup(WiredFormDefinition Form, FrozenDictionary<string, WiredFormFieldDefinition> Fields);

    internal sealed class CompilationSymbols(
        Dictionary<ITypeSymbol, FormLookup> formBySymbol,
        INamedTypeSymbol? stackPlan,
        INamedTypeSymbol? wiredSettings)
    {
        public Dictionary<ITypeSymbol, FormLookup> FormBySymbol { get; } = formBySymbol;
        public INamedTypeSymbol? StackPlan { get; } = stackPlan;
        public INamedTypeSymbol? WiredSettings { get; } = wiredSettings;

        public static CompilationSymbols? Create(Compilation compilation)
        {
            var map = new Dictionary<ITypeSymbol, FormLookup>(SymbolEqualityComparer.Default);
            foreach ((string fullName, WiredFormDefinition form) in forms)
            {
                if (compilation.GetTypeByMetadataName(fullName) is { } sym)
                    map[sym] = new FormLookup(form, fields_by_type[fullName]);
            }
            INamedTypeSymbol? stackPlan = compilation.GetTypeByMetadataName("Qx.Game.Wired.WiredStackPlan");
            INamedTypeSymbol? wiredSettings = compilation.GetTypeByMetadataName("Qx.Game.Wired.WiredSettings");
            if (map.Count == 0 && stackPlan is null)
                return null;
            return new CompilationSymbols(map, stackPlan, wiredSettings);
        }
    }
}
