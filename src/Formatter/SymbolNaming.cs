using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class SymbolNaming
{
    public static async Task<string> RenameSingleSourceAsync(string source, bool renamePrivateFields, bool renameInternalFields, bool renameParameters)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Input", LanguageNames.CSharp);
        var document = workspace.AddDocument(project.Id, "Input.cs", SourceText.From(source));
        var root = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync())!;
        var output = root.Members.Any(member => member is GlobalStatementSyntax) ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary;
        var solution = document.Project.Solution
            .WithProjectCompilationOptions(project.Id, new CSharpCompilationOptions(output, allowUnsafe: true))
            .WithProjectMetadataReferences(project.Id, CSharpFormatter.RuntimeReferences.Value);
        var renamed = await RenameAsync(solution, [document.Id], renamePrivateFields, renameInternalFields, renameParameters);
        return (await renamed.GetDocument(document.Id)!.GetTextAsync()).ToString();
    }

    public static async Task<Solution> RenameAsync(Solution solution, HashSet<DocumentId> editable, bool renamePrivateFields, bool renameInternalFields, bool renameParameters)
    {
        if (renamePrivateFields || renameInternalFields)
            solution = await new FieldNamingRule(renamePrivateFields, renameInternalFields).RenameAsync(solution, editable);
        if (renameParameters)
            solution = await ParameterNamingRule.RenameAsync(solution, editable);
        return solution;
    }

    public static string CamelCase(string name, string prefix = "")
    {
        var result = new StringBuilder(prefix);
        foreach (var word in name.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            var camel = JsonNamingPolicy.CamelCase.ConvertName(word);
            result.Append(result.Length == prefix.Length ? camel[0] : char.ToUpperInvariant(camel[0]));
            result.Append(camel.AsSpan(1));
        }
        return result.Length == prefix.Length ? name : result.ToString();
    }

    public static async Task<Solution> TryRenameAsync(Document doc, ISymbol symbol, string name, bool preserveProjections,
        HashSet<DocumentId> editable, Func<Document, Task<ISymbol?>> resolve)
    {
        var solution = doc.Project.Solution;
        var renamed = await Renamer.RenameSymbolAsync(solution, symbol, new SymbolRenameOptions(), name);
        // Renaming the expression in a shorthand projection must preserve its exposed name.
        if (preserveProjections)
        {
            var expanded = await PreserveProjectionNames(solution, renamed, symbol);
            if (expanded != solution)
            {
                var expandedSymbol = await resolve(expanded.GetDocument(doc.Id)!);
                if (expandedSymbol is null)
                    return solution;
                renamed = await Renamer.RenameSymbolAsync(expanded, expandedSymbol, new SymbolRenameOptions(), name);
            }
        }

        var changes = renamed.GetChanges(solution).GetProjectChanges().SelectMany(project => project.GetChangedDocuments()).ToArray();
        foreach (var id in changes)
        {
            if (!editable.Contains(id))
                return solution;
            var root = (await renamed.GetDocument(id)!.GetSyntaxRootAsync())!;
            if (root.GetAnnotatedNodesAndTokens(ConflictAnnotation.Kind).Any())
                return solution;
        }
        if (symbol is IParameterSymbol)
            renamed = await ParameterNamingRule.UpdateNameAttributes(solution, renamed, changes);
        return await MergeLinkedEdits(solution, renamed, changes, editable) ?? solution;
    }

    public static async Task<bool> AddsCompilerErrors(Solution original, Solution changed, bool includeDependents = false)
    {
        var projects = changed.GetChanges(original).GetProjectChanges().Select(change => change.ProjectId).ToHashSet();
        if (includeDependents && projects.Count > 0)
        {
            var graph = changed.GetProjectDependencyGraph();
            projects.UnionWith(projects.ToArray().SelectMany(id => graph.GetProjectsThatTransitivelyDependOnThisProject(id)));
        }
        foreach (var id in projects)
        {
            var updated = (await changed.GetProject(id)!.GetCompilationAsync())!;
            var errors = updated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            if (errors.Length == 0)
                continue;
            var before = (await original.GetProject(id)!.GetCompilationAsync())!;
            var previous = before.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).CountBy(d => (d.Id, d.GetMessage())).ToDictionary();
            if (errors.CountBy(d => (d.Id, d.GetMessage())).Any(pair => pair.Value > previous.GetValueOrDefault(pair.Key)))
                return true;
        }
        return false;
    }

    private static async Task<Solution?> MergeLinkedEdits(Solution original, Solution renamed, DocumentId[] changes, HashSet<DocumentId> editable)
    {
        foreach (var path in changes.Select(id => original.GetDocument(id)!.FilePath).OfType<string>().Distinct())
        {
            var ids = original.GetDocumentIdsWithFilePath(path);
            if (ids.Length < 2)
                continue;
            var edits = new Dictionary<DocumentId, HashSet<TextChange>>();
            foreach (var id in ids)
            {
                if (!editable.Contains(id))
                    return null;
                edits[id] = (await renamed.GetDocument(id)!.GetTextChangesAsync(original.GetDocument(id)!)).ToHashSet();
            }

            // Each framework sees different #if branches. Merge disjoint edits
            // only if every active interpretation agrees with the change.
            var union = edits.Values.SelectMany(set => set).Distinct().OrderBy(change => change.Span.Start).ToArray();
            if (union.Select(change => change.Span).Distinct().Count() != union.Length)
                return null;
            int previousEnd = -1;
            foreach (var change in union)
            {
                if (change.Span.Start < previousEnd)
                    return null;
                previousEnd = change.Span.End;
                foreach (var (id, made) in edits)
                {
                    if (made.Contains(change))
                        continue;
                    var root = (await original.GetDocument(id)!.GetSyntaxRootAsync())!;
                    var trivia = root.FindTrivia(change.Span.Start);
                    if (!trivia.IsKind(SyntaxKind.DisabledTextTrivia) || !trivia.FullSpan.Contains(change.Span))
                        return null;
                }
            }
            var merged = (await original.GetDocument(ids[0])!.GetTextAsync()).WithChanges(union);
            renamed = renamed.WithDocumentText(ids, merged);
        }
        return renamed;
    }

    public static ExpressionSyntax? ProjectionExpression(SyntaxNode node) => node switch
    {
        AnonymousObjectMemberDeclaratorSyntax { NameEquals: null } member => member.Expression,
        ArgumentSyntax { Parent: TupleExpressionSyntax, NameColon: null } element => element.Expression,
        _ => null
    };

    private static async Task<Solution> PreserveProjectionNames(Solution original, Solution renamed, ISymbol symbol)
    {
        var result = original;
        foreach (var id in renamed.GetChanges(original).GetProjectChanges().SelectMany(project => project.GetChangedDocuments()))
        {
            var doc = original.GetDocument(id)!;
            var model = (await doc.GetSemanticModelAsync())!;
            var root = await model.SyntaxTree.GetRootAsync();
            var names = new Dictionary<SyntaxNode, IdentifierNameSyntax>();
            foreach (var node in root.DescendantNodes())
            {
                var expression = ProjectionExpression(node);
                if (expression?.GetLastToken().Parent is not IdentifierNameSyntax identifier
                    || model.GetSymbolInfo(identifier).Symbol is not { } referenced || !SameDeclaration(referenced, symbol))
                    continue;

                if (node is ArgumentSyntax element && element.Parent is TupleExpressionSyntax tuple
                    && (model.GetTypeInfo(tuple).Type is not INamedTypeSymbol { IsTupleType: true } type
                        || type.TupleElements[tuple.Arguments.IndexOf(element)].Name != identifier.Identifier.ValueText))
                    continue;
                names.Add(node, identifier.WithoutTrivia());
            }
            if (names.Count > 0)
                result = result.WithDocumentSyntaxRoot(id, root.ReplaceNodes(names.Keys, (old, rewritten) =>
                {
                    var name = names[old];
                    var leading = rewritten.GetLeadingTrivia();
                    rewritten = rewritten.WithoutLeadingTrivia();
                    return rewritten switch
                    {
                        AnonymousObjectMemberDeclaratorSyntax member => member.WithNameEquals(
                            SyntaxFactory.NameEquals(name.WithTrailingTrivia(SyntaxFactory.Space)).WithTrailingTrivia(SyntaxFactory.Space)).WithLeadingTrivia(leading),
                        ArgumentSyntax element => element.WithNameColon(SyntaxFactory.NameColon(name).WithTrailingTrivia(SyntaxFactory.Space)).WithLeadingTrivia(leading),
                        _ => throw new InvalidOperationException()
                    };
                }));
        }
        return result;
    }

    private static bool SameDeclaration(ISymbol left, ISymbol right)
    {
        if (left.Kind != right.Kind)
            return false;
        if (left is IParameterSymbol p && right is IParameterSymbol q)
        {
            left = ParameterNamingRule.DefinitionParameter(p);
            right = ParameterNamingRule.DefinitionParameter(q);
        }
        return left.OriginalDefinition.Locations.Any(a => right.OriginalDefinition.Locations.Any(b =>
            a.SourceTree?.FilePath == b.SourceTree?.FilePath && a.SourceSpan == b.SourceSpan));
    }

    public static async Task CollectInactiveNames(Document doc, SyntaxNode root, Action<string> add)
    {
        var solution = doc.Project.Solution;
        var otherRoots = new List<SyntaxNode>();
        if (doc.FilePath is not null)
        {
            foreach (var id in solution.GetDocumentIdsWithFilePath(doc.FilePath))
                if (id != doc.Id)
                    otherRoots.Add((await solution.GetDocument(id)!.GetSyntaxRootAsync())!);
        }
        foreach (var trivia in root.DescendantTrivia().Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            foreach (var token in SyntaxFactory.ParseTokens(trivia.ToString()).Where(token => token.IsKind(SyntaxKind.IdentifierToken)))
            {
                int position = trivia.FullSpan.Start + token.SpanStart;
                if (!otherRoots.Any(other => other.FindToken(position).SpanStart == position))
                    add(token.ValueText);
            }
        }
    }
}
