using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Formatter;

internal static class ParameterNamingRule
{
    // Renames can move source positions and cascade to related declarations. The
    // order of parameter declarations in a document is stable across these edits,
    // including for lambdas and local functions which lack documentation IDs.
    private sealed record Candidate(DocumentId Document, int Index, string OldName)
    {
        public async Task<ISymbol?> Resolve(Document doc)
        {
            var root = (await doc.GetSyntaxRootAsync())!;
            var parameter = root.DescendantNodes().OfType<ParameterSyntax>().ElementAtOrDefault(Index);
            if (parameter?.Identifier.ValueText != OldName || IsPositionalRecordParameter(parameter))
                return null;
            return (await doc.GetSemanticModelAsync())!.GetDeclaredSymbol(parameter);
        }
    }

    private static bool IsPositionalRecordParameter(ParameterSyntax parameter) =>
        parameter.Parent?.Parent is RecordDeclarationSyntax;

    public static async Task<Solution> RenameAsync(Solution solution, HashSet<DocumentId> editable)
    {
        var candidates = new List<Candidate>();
        var projections = new HashSet<string>();
        var inactiveNames = new HashSet<string>();
        var dynamicArguments = new HashSet<(string Member, string Label)>();
        foreach (var doc in solution.Projects.Where(p => p.Language == LanguageNames.CSharp).SelectMany(p => p.Documents))
        {
            bool canEdit = editable.Contains(doc.Id);
            var root = (await doc.GetSyntaxRootAsync())!;
            if (root.ContainsDirectives)
                await SymbolNaming.CollectInactiveNames(doc, root, name => inactiveNames.Add(name));
            int index = 0;
            SemanticModel? model = null;
            foreach (var node in root.DescendantNodes())
            {
                if (canEdit && node is ParameterSyntax parameter)
                {
                    var oldName = parameter.Identifier.ValueText;
                    var name = SymbolNaming.CamelCase(oldName);
                    if (name != oldName && SyntaxFacts.IsIdentifierStartCharacter(name[0]) && !IsPositionalRecordParameter(parameter))
                        candidates.Add(new(doc.Id, index, oldName));
                    index++;
                }
                if (canEdit && SymbolNaming.ProjectionExpression(node) is { } expression)
                    projections.Add(expression.GetLastToken().ValueText);
                if (node is ArgumentSyntax { NameColon: { } label } argument && argument.Parent?.Parent is { } call)
                {
                    model ??= (await doc.GetSemanticModelAsync())!;
                    var argumentName = label.Name.Identifier.ValueText;
                    switch (model.GetOperation(call))
                    {
                        case IDynamicInvocationOperation invocation:
                            // A dynamic call can also invoke a delegate stored in a member.
                            dynamicArguments.Add(("Invoke", argumentName));
                            if (invocation.Operation is IDynamicMemberReferenceOperation member)
                                dynamicArguments.Add((member.MemberName, argumentName));
                            break;
                        case IDynamicObjectCreationOperation:
                            dynamicArguments.Add((".ctor", argumentName));
                            break;
                        case IDynamicIndexerAccessOperation:
                            dynamicArguments.Add(("this[]", argumentName));
                            break;
                    }
                }
            }
        }

        var original = solution;
        foreach (var candidate in candidates)
            solution = await TryRename(solution, candidate);
        if (!await SymbolNaming.AddsCompilerErrors(original, solution, includeDependents: true))
            return solution;

        solution = original;
        foreach (var candidate in candidates)
        {
            var trial = await TryRename(solution, candidate);
            if (!await SymbolNaming.AddsCompilerErrors(solution, trial, includeDependents: true))
                solution = trial;
        }
        return solution;

        async Task<Solution> TryRename(Solution current, Candidate candidate)
        {
            var doc = current.GetDocument(candidate.Document)!;
            if (await candidate.Resolve(doc) is not IParameterSymbol parameter)
                return current;
            // Roslyn renames both parts together. The definition supplies the name at call sites.
            var definition = DefinitionParameter(parameter);
            var counterpart = parameter.ContainingSymbol switch
            {
                IMethodSymbol { PartialImplementationPart: { } impl } => impl.Parameters[parameter.Ordinal],
                IPropertySymbol { PartialImplementationPart: { } impl } => impl.Parameters[parameter.Ordinal],
                _ => definition
            };
            var name = SymbolNaming.CamelCase(definition.Name);
            if (name.Length == 0 || !SyntaxFacts.IsIdentifierStartCharacter(name[0]) || !CanRename(parameter, name)
                || (!ReferenceEquals(counterpart, parameter) && !CanRename(counterpart, name)))
                return current;
            if (doc.FilePath is not null)
            {
                var span = parameter.Locations[0].SourceSpan;
                foreach (var linkedId in current.GetDocumentIdsWithFilePath(doc.FilePath))
                {
                    if (linkedId == doc.Id)
                        continue;
                    var linked = current.GetDocument(linkedId)!;
                    var root = (await linked.GetSyntaxRootAsync())!;
                    if (root.FindTrivia(span.Start).IsKind(SyntaxKind.DisabledTextTrivia))
                        continue;
                    var token = root.FindToken(span.Start);
                    if (token.Span != span || token.Parent is not ParameterSyntax other || IsPositionalRecordParameter(other)
                        || (await linked.GetSemanticModelAsync())!.GetDeclaredSymbol(other) is not IParameterSymbol symbol
                        || !CanRename(symbol, name))
                        return current;
                }
            }
            bool projectsName = projections.Contains(parameter.Name) || projections.Contains(counterpart.Name);
            return await SymbolNaming.TryRenameAsync(doc, parameter, name, projectsName, editable, candidate.Resolve);
        }

        bool CanRename(IParameterSymbol parameter, string name)
        {
            var member = parameter.ContainingSymbol;
            var memberName = member is IPropertySymbol { IsIndexer: true } ? "this[]" : member.Name;
            return !inactiveNames.Contains(parameter.Name) && !inactiveNames.Contains(name)
                && !dynamicArguments.Contains((memberName, parameter.Name)) && !dynamicArguments.Contains((memberName, name))
                && !HasSiblingCollision(parameter, name);
        }
    }

    internal static IParameterSymbol DefinitionParameter(IParameterSymbol parameter) => parameter.ContainingSymbol switch
    {
        IMethodSymbol { PartialDefinitionPart: { } definition } => definition.Parameters[parameter.Ordinal],
        IPropertySymbol { PartialDefinitionPart: { } definition } => definition.Parameters[parameter.Ordinal],
        _ => parameter
    };

    // These framework attributes bind parameter names through constant strings.
    // Repair only the attributes of declarations actually changed by Roslyn,
    // including the implementation and definition of a partial method.
    internal static async Task<Solution> UpdateNameAttributes(Solution original, Solution renamed, DocumentId[] changes)
    {
        foreach (var id in changes)
        {
            var doc = renamed.GetDocument(id)!;
            var root = (await doc.GetSyntaxRootAsync())!;
            if (!root.DescendantNodes().OfType<AttributeArgumentSyntax>().Any())
                continue;
            var oldRoot = (await original.GetDocument(id)!.GetSyntaxRootAsync())!;
            var model = (await doc.GetSemanticModelAsync())!;
            var replacements = new Dictionary<ExpressionSyntax, ExpressionSyntax>();
            foreach (var (before, after) in oldRoot.DescendantNodes().OfType<ParameterSyntax>().Zip(root.DescendantNodes().OfType<ParameterSyntax>()))
            {
                var oldName = before.Identifier.ValueText;
                var newName = after.Identifier.ValueText;
                if (oldName == newName || after.Parent is not BaseParameterListSyntax list)
                    continue;
                var attributes = list.Parent!.ChildNodes().OfType<AttributeListSyntax>().Concat(list.Parameters.SelectMany(p => p.AttributeLists));
                foreach (var attribute in attributes.SelectMany(a => a.Attributes))
                {
                    if (attribute.ArgumentList is not { } args || model.GetSymbolInfo(attribute).Symbol is not IMethodSymbol constructor)
                        continue;
                    var type = constructor.ContainingType.ToDisplayString();
                    foreach (var arg in args.Arguments)
                    {
                        bool usesName = type switch
                        {
                            "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute"
                                or "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute"
                                or "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute" => arg.NameEquals is null,
                            "System.Runtime.InteropServices.Marshalling.MarshalUsingAttribute" => arg.NameEquals?.Name.Identifier.ValueText == "CountElementName",
                            _ => false
                        };
                        if (!usesName)
                            continue;
                        foreach (var expression in arg.Expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
                        {
                            if ((expression == arg.Expression || expression.Parent is InitializerExpressionSyntax)
                                && model.GetConstantValue(expression) is { HasValue: true, Value: string value } && value == oldName)
                                replacements[expression] = SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,
                                    SyntaxFactory.Literal(newName)).WithTriviaFrom(expression);
                        }
                    }
                }
            }
            if (replacements.Count > 0)
                renamed = renamed.WithDocumentSyntaxRoot(id, root.ReplaceNodes(replacements.Keys, (old, _) => replacements[old]));
        }
        return renamed;
    }

    private static bool HasSiblingCollision(IParameterSymbol parameter, string name)
    {
        var siblings = parameter.ContainingSymbol switch
        {
            IMethodSymbol method => method.Parameters,
            IPropertySymbol property => property.Parameters,
            _ => default
        };
        return siblings.IsDefault || siblings.Any(other => other.Ordinal != parameter.Ordinal && SymbolNaming.CamelCase(other.Name) == name);
    }
}
