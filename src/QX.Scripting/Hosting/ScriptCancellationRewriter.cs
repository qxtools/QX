using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis;

namespace Qx.Scripting.Hosting;

internal sealed class ScriptCancellationRewriter : CSharpSyntaxRewriter
{
    private static readonly string context_type = $"global::{typeof(ScriptExecutionContext).FullName}";
    private static readonly StatementSyntax cancellation_statement =
        SyntaxFactory.ParseStatement($"{context_type}.{nameof(ScriptExecutionContext.ThrowIfCancellationRequested)}();");
    private static readonly ExpressionSyntax delay_expression =
        SyntaxFactory.ParseExpression($"{context_type}.{nameof(ScriptExecutionContext.Delay)}");
    private static readonly ExpressionSyntax sleep_expression =
        SyntaxFactory.ParseExpression($"{context_type}.{nameof(ScriptExecutionContext.Sleep)}");

    private readonly SemanticModel? _semantic_model;
    private readonly INamedTypeSymbol? _task_symbol;
    private readonly INamedTypeSymbol? _thread_symbol;
    private bool _changed;

    private ScriptCancellationRewriter(
        SemanticModel? semanticModel,
        INamedTypeSymbol? taskSymbol,
        INamedTypeSymbol? threadSymbol)
    {
        _semantic_model = semanticModel;
        _task_symbol = taskSymbol;
        _thread_symbol = threadSymbol;
    }

    public static bool NeedsSemanticCheck(SyntaxTree tree)
    {
        SyntaxNode root = tree.GetRoot();
        foreach (SyntaxNode node in root.DescendantNodes())
        {
            if (node is UsingDirectiveSyntax directive && directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
                return true;
            if (node is InvocationExpressionSyntax invocation)
            {
                string? name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    _ => null
                };
                if (name is "Delay" or "Sleep" && invocation.Expression is MemberAccessExpressionSyntax)
                    return true;
            }
        }
        return false;
    }

    public static SyntaxTree RewriteSyntaxOnly(SyntaxTree tree, out bool changed)
    {
        var rewriter = new ScriptCancellationRewriter(null, null, null);
        SyntaxNode root = tree.GetRoot();
        SyntaxNode next = rewriter.Visit(root)!;
        changed = rewriter._changed;
        return changed ? tree.WithRootAndOptions(next, tree.Options) : tree;
    }

    public static CSharpCompilation RewriteInPlace(
        CSharpCompilation compilation,
        SyntaxTree rootTree,
        string? directory,
        out bool changed)
    {
        INamedTypeSymbol? taskSymbol = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
        INamedTypeSymbol? threadSymbol = compilation.GetTypeByMetadataName("System.Threading.Thread");
        if (compilation.SyntaxTrees.Length == 1)
        {
            SemanticModel model = compilation.GetSemanticModel(rootTree, ignoreAccessibility: false);
            var rewriter = new ScriptCancellationRewriter(model, taskSymbol, threadSymbol);
            SyntaxNode next = rewriter.Visit(rootTree.GetRoot())!;
            if (!rewriter._changed)
            {
                changed = false;
                return compilation;
            }
            changed = true;
            SyntaxTree updated = rootTree.WithRootAndOptions(next, rootTree.Options);
            return compilation.ReplaceSyntaxTree(rootTree, updated);
        }

        var snapshot = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        SyntaxTree? updatedRoot = null;
        bool loadedChanged = false;
        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            SemanticModel model = compilation.GetSemanticModel(tree, ignoreAccessibility: false);
            var rewriter = new ScriptCancellationRewriter(model, taskSymbol, threadSymbol);
            SyntaxNode originalRoot = tree.GetRoot();
            SyntaxNode nextRoot = rewriter.Visit(originalRoot)!;
            if (ReferenceEquals(tree, rootTree))
            {
                if (rewriter._changed)
                    updatedRoot = tree.WithRootAndOptions(nextRoot, tree.Options);
            }
            else if (!string.IsNullOrEmpty(tree.FilePath))
            {
                if (rewriter._changed)
                {
                    loadedChanged = true;
                    snapshot[tree.FilePath] = nextRoot.ToFullString();
                }
                else
                {
                    snapshot[tree.FilePath] = originalRoot.ToFullString();
                }
            }
        }

        if (updatedRoot is null && !loadedChanged)
        {
            changed = false;
            return compilation;
        }

        changed = true;
        CSharpCompilation result = compilation;
        if (loadedChanged)
        {
            CSharpCompilationOptions options = result.Options.WithSourceReferenceResolver(
                new ScriptSourceResolver(directory, snapshot));
            result = result.WithOptions(options);
        }
        if (updatedRoot is not null)
            result = result.ReplaceSyntaxTree(rootTree, updatedRoot);
        return result;
    }

    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var rewritten = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return rewritten.WithStatement(WithCancellationCheck(rewritten.Statement));
    }

    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var rewritten = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return rewritten.WithStatement(WithCancellationCheck(rewritten.Statement));
    }

    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var rewritten = (ForStatementSyntax)base.VisitForStatement(node)!;
        return rewritten.WithStatement(WithCancellationCheck(rewritten.Statement));
    }

    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        var rewritten = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
        return rewritten.WithStatement(WithCancellationCheck(rewritten.Statement));
    }

    public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
    {
        var rewritten = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node)!;
        return rewritten.WithStatement(WithCancellationCheck(rewritten.Statement));
    }

    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        if (_semantic_model is not null)
        {
            string? callName = node.Expression switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                IdentifierNameSyntax id => id.Identifier.ValueText,
                _ => null
            };
            if (callName is "Delay" or "Sleep")
            {
                IMethodSymbol? method = _semantic_model.GetSymbolInfo(node).Symbol as IMethodSymbol;
                var rewritten = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
                if (method is not null && method.Name == "Delay" &&
                    _task_symbol is not null && SymbolEqualityComparer.Default.Equals(method.ContainingType, _task_symbol))
                {
                    _changed = true;
                    return rewritten.WithExpression(PreserveLineCount(delay_expression, rewritten.Expression));
                }
                if (method is not null && method.Name == "Sleep" &&
                    _thread_symbol is not null && SymbolEqualityComparer.Default.Equals(method.ContainingType, _thread_symbol))
                {
                    _changed = true;
                    return rewritten.WithExpression(PreserveLineCount(sleep_expression, rewritten.Expression));
                }
                return rewritten;
            }
        }
        return base.VisitInvocationExpression(node);
    }

    private static ExpressionSyntax PreserveLineCount(ExpressionSyntax replacement, ExpressionSyntax original)
    {
        ExpressionSyntax styled = replacement.WithTriviaFrom(original);
        int total_eol = 0;
        foreach (SyntaxTrivia t in original.DescendantTrivia())
        {
            if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                total_eol++;
        }
        int outer_eol = 0;
        foreach (SyntaxTrivia t in original.GetLeadingTrivia())
        {
            if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                outer_eol++;
        }
        foreach (SyntaxTrivia t in original.GetTrailingTrivia())
        {
            if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                outer_eol++;
        }
        int internal_eol = total_eol - outer_eol;
        if (internal_eol <= 0)
            return styled;

        SyntaxTriviaList trailing = styled.GetTrailingTrivia();
        for (int i = 0; i < internal_eol; i++)
            trailing = trailing.Add(SyntaxFactory.LineFeed);
        return styled.WithTrailingTrivia(trailing);
    }

    private StatementSyntax WithCancellationCheck(StatementSyntax statement)
    {
        if (!CanBeEmbedded(statement))
            return statement;

        _changed = true;
        if (statement is BlockSyntax block)
        {
            SyntaxTriviaList open_trailing = block.OpenBraceToken.TrailingTrivia;
            bool has_eol = false;
            foreach (SyntaxTrivia t in open_trailing)
            {
                if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                {
                    has_eol = true;
                    break;
                }
            }
            if (has_eol)
            {
                StatementSyntax check = cancellation_statement.WithTrailingTrivia(open_trailing);
                return block
                    .WithOpenBraceToken(block.OpenBraceToken.WithTrailingTrivia(SyntaxTriviaList.Empty))
                    .WithStatements(block.Statements.Insert(0, check));
            }
            return block.WithStatements(block.Statements.Insert(0, cancellation_statement));
        }

        SyntaxTriviaList leadingTrivia = statement.GetLeadingTrivia();
        return SyntaxFactory
            .Block(cancellation_statement, statement.WithoutLeadingTrivia())
            .WithLeadingTrivia(leadingTrivia);
    }

    private static bool CanBeEmbedded(StatementSyntax statement) =>
        statement is not (LocalDeclarationStatementSyntax or LocalFunctionStatementSyntax or LabeledStatementSyntax);
}
