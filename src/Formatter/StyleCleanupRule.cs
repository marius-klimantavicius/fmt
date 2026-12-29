using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class StyleCleanupRule
{
    internal static SemanticModel StandaloneModel(SyntaxTree tree)
    {
        var output = tree.GetCompilationUnitRoot().Members.Any(m => m is GlobalStatementSyntax)
            ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary;
        return CSharpCompilation.Create("Input", [tree], CSharpFormatter.RuntimeReferences.Value,
            new CSharpCompilationOptions(output, allowUnsafe: true)).GetSemanticModel(tree);
    }

    public static SyntaxTree Apply(SyntaxTree tree, Func<SyntaxTree, IReadOnlyList<SemanticModel>>? getModels, FormattingStatistics? statistics)
    {
        var root = tree.GetRoot();
        if (!root.DescendantNodes().Any(n => n is UsingDirectiveSyntax or ThisExpressionSyntax or ForEachStatementSyntax or DeclarationExpressionSyntax
            || n is VariableDeclarationSyntax { Type.IsVar: false, Variables.Count: 1 } v && v.Parent is not BaseFieldDeclarationSyntax))
            return tree;
        return ApplyAgreedEdits(tree, getModels, statistics, Candidates);
    }

    internal static SyntaxTree ApplyAgreedEdits(SyntaxTree tree, Func<SyntaxTree, IReadOnlyList<SemanticModel>>? getModels,
        FormattingStatistics? statistics, Func<SemanticModel, Dictionary<TextSpan, (string Text, string Rule)>> findEdits)
    {
        var models = getModels?.Invoke(tree) ?? [StandaloneModel(tree)];
        var changes = new Dictionary<TextSpan, (string Text, string Rule)>();
        var vetoes = new HashSet<TextSpan>();
        foreach (var model in models)
        {
            var local = findEdits(model);
            foreach (var span in changes.Keys)
                if (!local.ContainsKey(span) && !Inactive(model.SyntaxTree, span.Start))
                    vetoes.Add(span);
            foreach (var (span, edit) in local)
            {
                bool disagrees = changes.TryGetValue(span, out var previous)
                    ? previous != edit
                    : models.TakeWhile(other => other != model).Any(other => !Inactive(other.SyntaxTree, span.Start));
                if (disagrees)
                    vetoes.Add(span);
                changes[span] = edit;
            }
        }
        var accepted = new List<TextChange>();
        foreach (var (span, edit) in changes.OrderBy(pair => pair.Key.Start))
        {
            if (vetoes.Contains(span) || accepted.Count > 0 && accepted[^1].Span.End > span.Start)
                continue;
            accepted.Add(new(span, edit.Text));
            statistics?.Add(edit.Rule);
        }
        return accepted.Count == 0 ? tree : tree.WithChangedText(tree.GetText().WithChanges(accepted));
    }

    private static bool Inactive(SyntaxTree tree, int position) => tree.GetRoot().FindTrivia(position).IsKind(SyntaxKind.DisabledTextTrivia);

    private static Dictionary<TextSpan, (string, string)> Candidates(SemanticModel model)
    {
        var root = model.SyntaxTree.GetRoot();
        var edits = new Dictionary<TextSpan, (string, string)>();
        var comparer = SymbolEqualityComparer.IncludeNullability;
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case VariableDeclarationSyntax { Variables: [{ Initializer.Value: { } initializer }] } declaration
                    when declaration.Parent is ForStatementSyntax or UsingStatementSyntax or LocalDeclarationStatementSyntax
                    && declaration.Parent is not LocalDeclarationStatementSyntax { IsConst: true }
                    && !VariableDeclarationRule.HasConditionalDeclaration(declaration):
                    var type = declaration.Type is RefTypeSyntax reference ? reference.Type : declaration.Type;
                    var value = initializer is RefExpressionSyntax byRef ? byRef.Expression : initializer;
                    if (type.IsVar || value is StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax)
                        break;
                    var inferred = model.GetSpeculativeTypeInfo(value.SpanStart, value, SpeculativeBindingOption.BindAsExpression).Type;
                    if (inferred is null && (value is AnonymousFunctionExpressionSyntax || model.GetMemberGroup(value).Any()))
                    {
                        // Lambdas and method groups can have natural delegate types starting in C# 10.
                        var marker = new SyntaxAnnotation();
                        var alternateRoot = root.ReplaceNode(type, SyntaxFactory.IdentifierName("var").WithTriviaFrom(type).WithAdditionalAnnotations(marker));
                        var alternate = model.SyntaxTree.WithRootAndOptions(alternateRoot, model.SyntaxTree.Options);
                        var rebound = model.Compilation.ReplaceSyntaxTree(model.SyntaxTree, alternate).GetSemanticModel(alternate);
                        var implicitType = (TypeSyntax)alternate.GetRoot().GetAnnotatedNodes(marker).Single();
                        var actual = rebound.GetTypeInfo(implicitType).Type;
                        var expected = rebound.GetSpeculativeTypeInfo(implicitType.SpanStart, type, SpeculativeBindingOption.BindAsTypeOrNamespace).Type;
                        if (actual is not null && actual.TypeKind != TypeKind.Error && comparer.Equals(actual, expected))
                            inferred = model.GetTypeInfo(type).Type;
                    }
                    TryVar(type, inferred);
                    break;
                case ForEachStatementSyntax loop:
                    TryVar(loop.Type is RefTypeSyntax refType ? refType.Type : loop.Type, model.GetForEachStatementInfo(loop).ElementType);
                    break;
                case DeclarationExpressionSyntax declaration when !declaration.Type.IsVar:
                    TryDeclarationExpression(declaration);
                    break;
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member:
                    // A qualified contextual keyword can acquire grammar of its own
                    // when unqualified (for example this.await in an async method).
                    if (SyntaxFacts.GetContextualKeywordKind(member.Name.Identifier.Text) != SyntaxKind.None)
                        break;
                    var prefix = TextSpan.FromBounds(member.SpanStart, member.Name.SpanStart);
                    if (member.DescendantTrivia(prefix).Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia) && !t.IsKind(SyntaxKind.EndOfLineTrivia)))
                        break;
                    ExpressionSyntax original = member;
                    ExpressionSyntax replacement = member.Name;
                    if (member.Parent is InvocationExpressionSyntax call && call.Expression == member)
                    {
                        original = call;
                        replacement = call.WithExpression(member.Name);
                    }
                    if (model.GetSymbolInfo(original).Symbol is { } symbol && model.LookupSymbols(member.SpanStart, name: member.Name.Identifier.ValueText)
                        .Any(s => SymbolEqualityComparer.Default.Equals(s.OriginalDefinition, symbol.OriginalDefinition)) && comparer.Equals(symbol,
                        model.GetSpeculativeSymbolInfo(original.SpanStart, replacement, SpeculativeBindingOption.BindAsExpression).Symbol)
                        && !CapturesArgumentText(model, member))
                        edits[prefix] = ("", "this qualifiers removed");
                    break;
            }
        }

        // Disabled branches can depend on an import even when the active branch never uses it.
        if (root.DescendantNodes().Any(n => n is UsingDirectiveSyntax) && !root.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            var text = model.SyntaxTree.GetText();
            // A global import can be used in a different syntax tree. Ask the compiler
            // for full compilation diagnostics before considering one of those directives.
            var hasGlobal = root.DescendantNodes().OfType<UsingDirectiveSyntax>().Any(u => u.GlobalKeyword.RawKind != 0);
            var diagnostics = hasGlobal ? model.Compilation.GetDiagnostics() : model.GetDiagnostics();
            if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                return edits;
            foreach (var diagnostic in diagnostics.Where(d => d.Id == "CS8019" && d.Location.SourceTree == model.SyntaxTree))
            {
                if (root.FindNode(diagnostic.Location.SourceSpan).FirstAncestorOrSelf<UsingDirectiveSyntax>() is not { } directive
                    || directive.GlobalKeyword.RawKind != 0 && model.Compilation.SyntaxTrees.Any(t => t.GetRoot().DescendantTrivia().Any(v => v.IsKind(SyntaxKind.DisabledTextTrivia)))
                    || directive.DescendantTrivia(directive.Span).Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia)))
                    continue;
                var line = text.Lines.GetLineFromPosition(directive.SpanStart);
                var span = directive.Span;
                if (span.End <= line.End && string.IsNullOrWhiteSpace(text.ToString(TextSpan.FromBounds(line.Start, span.Start)))
                    && string.IsNullOrWhiteSpace(text.ToString(TextSpan.FromBounds(span.End, line.End))))
                    span = line.SpanIncludingLineBreak;
                edits[span] = ("", "unused usings removed");
            }
        }
        return edits;

        // Rebind the enclosing operation with every out/deconstruction type replaced.
        // Overload resolution can depend on several explicit out argument types together.
        void TryDeclarationExpression(DeclarationExpressionSyntax declaration)
        {
            SyntaxNode? scope = declaration.Parent switch
            {
                ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword } arg => arg.Parent?.Parent,
                ArgumentSyntax { Parent: TupleExpressionSyntax } => declaration.Ancestors().FirstOrDefault(n =>
                    n is AssignmentExpressionSyntax or ForEachVariableStatementSyntax),
                _ => null
            };
            if (scope is null || CapturesArgumentText(model, declaration))
                return;
            var declarations = scope.DescendantNodes().OfType<DeclarationExpressionSyntax>().Where(d => !d.Type.IsVar).ToArray();
            if (declarations[0] != declaration)
                return;
            var annotation = new SyntaxAnnotation();
            var rewritten = scope.ReplaceNodes(declarations.Select(d => d.Type), (t, _) => SyntaxFactory.IdentifierName("var").WithTriviaFrom(t))
                .WithAdditionalAnnotations(annotation);
            var alternate = model.SyntaxTree.WithRootAndOptions(root.ReplaceNode(scope, rewritten), model.SyntaxTree.Options);
            var rebound = model.Compilation.ReplaceSyntaxTree(model.SyntaxTree, alternate).GetSemanticModel(alternate);
            var updated = alternate.GetRoot().GetAnnotatedNodes(annotation).Single();
            if (rebound.GetDiagnostics(updated.Span).Any(d => d.Severity == DiagnosticSeverity.Error))
                return;
            if (scope is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax &&
                model.GetSymbolInfo(scope).Symbol?.ToDisplayString() != rebound.GetSymbolInfo(updated).Symbol?.ToDisplayString())
                return;
            var previous = scope.DescendantNodes().OfType<DeclarationExpressionSyntax>().ToArray();
            var current = updated.DescendantNodes().OfType<DeclarationExpressionSyntax>().ToArray();
            for (int i = 0; i < previous.Length; i++)
            {
                var oldType = model.GetTypeInfo(previous[i].Type).Type;
                var newType = rebound.GetTypeInfo(current[i].Type).Type;
                if (oldType is null || newType is null || newType.TypeKind == TypeKind.Error ||
                    oldType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != newType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                    return;
            }
            foreach (var item in declarations)
                TryVar(item.Type, model.GetTypeInfo(item.Type).Type);
        }

        void TryVar(TypeSyntax type, ITypeSymbol? inferred)
        {
            if (type.IsVar || inferred is null or { TypeKind: TypeKind.Error } || type.ContainsDiagnostics
                || type.DescendantTrivia(type.Span).Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia))
                || ((CSharpParseOptions)model.SyntaxTree.Options).LanguageVersion < LanguageVersion.CSharp3
                || model.LookupNamespacesAndTypes(type.SpanStart, name: "var").Any(s => s is IAliasSymbol or ITypeParameterSymbol or INamedTypeSymbol { Arity: 0 }))
                return;
            var declared = model.GetTypeInfo(type).Type;
            if (declared is not null && comparer.Equals(declared, inferred) && declared.ToDisplayString() == inferred.ToDisplayString())
                edits[type.Span] = ("var", "declarations converted to var");
        }
    }

    internal static bool CapturesArgumentText(SemanticModel model, SyntaxNode node) => node.Ancestors().OfType<ArgumentSyntax>().Any(argument =>
    {
        if (model.GetOperation(argument) is not Microsoft.CodeAnalysis.Operations.IArgumentOperation { Parameter: { } parameter })
            return false;
        var parameters = parameter.ContainingSymbol switch
        {
            IMethodSymbol method => method.Parameters,
            IPropertySymbol indexer => indexer.Parameters,
            _ => []
        };
        return parameters.Any(p => p.GetAttributes().Any(attr =>
            attr.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute"
            && attr.ConstructorArguments is [{ Value: string name }] && name == parameter.Name));
    });
}
