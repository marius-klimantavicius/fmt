using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal sealed class FieldNamingRule(bool renamePrivateFields, bool renameInternalFields)
{
    private readonly Dictionary<ProjectId, HashSet<string>> unboundInternalNames = [];

    private bool IsEligible(IFieldSymbol field)
    {
        if (field.IsConst || field.IsImplicitlyDeclared || (field.IsStatic && field.IsReadOnly))
            return false;
        if (field.DeclaredAccessibility == Accessibility.Private)
            return renamePrivateFields;
        if (field.DeclaredAccessibility != Accessibility.Internal || !renameInternalFields)
            return false;

        var words = field.Name.AsSpan().TrimStart('_');
        return !words.IsEmpty && char.IsLower(words[0]);
    }

    private bool CanRename(IFieldSymbol field, string name) =>
        IsEligible(field) && field.ContainingType.Name != name && field.ContainingType.GetMembers(name).IsEmpty
        && !field.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(other =>
            IsEligible(other) && other.Name != field.Name && SymbolNaming.CamelCase(other.Name, "_") == name);

    private static bool HasConditionalModifiers(IFieldSymbol field)
    {
        if (field.DeclaringSyntaxReferences[0].GetSyntax().Parent?.Parent is not FieldDeclarationSyntax { ContainsDirectives: true } declaration)
            return false;
        var header = TextSpan.FromBounds(declaration.SpanStart, declaration.Declaration.Variables[0].SpanStart);
        if (declaration.DescendantTrivia(header).Any(trivia => trivia.IsDirective))
            return true;
        // An optional modifier can be entirely inside an inactive branch before the type.
        return declaration.GetLeadingTrivia().Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia))
            .Any(trivia => SyntaxFactory.ParseTokens(trivia.ToString()).Reverse()
                .TakeWhile(token => token.Kind() is not (SyntaxKind.SemicolonToken or SyntaxKind.CloseBraceToken or SyntaxKind.OpenBraceToken))
                .Any(token => token.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.PrivateKeyword
                    or SyntaxKind.ConstKeyword or SyntaxKind.StaticKeyword or SyntaxKind.ReadOnlyKeyword));
    }

    public async Task<Solution> RenameAsync(Solution solution, HashSet<DocumentId> editable)
    {
        // Keep declaration IDs, since renaming references can shift later declarations
        // in any partial file. Always resolve the next symbol in the updated solution.
        var candidates = new List<(DocumentId Document, string Declaration, string Name)>();
        var inferredNames = new HashSet<string>();
        var possibleNames = new HashSet<string>();
        var unbound = new HashSet<(ProjectId Project, string? Type, string Name)>();
        foreach (var id in editable)
        {
            var doc = solution.GetDocument(id)!;
            var root = (await doc.GetSyntaxRootAsync())!;
            SemanticModel? model = null;
            foreach (var field in root.DescendantNodes().OfType<FieldDeclarationSyntax>())
            {
                foreach (var variable in field.Declaration.Variables)
                {
                    var name = SymbolNaming.CamelCase(variable.Identifier.ValueText, "_");
                    if (name == variable.Identifier.ValueText)
                        continue;
                    model ??= (await doc.GetSemanticModelAsync())!;
                    if (model.GetDeclaredSymbol(variable) is IFieldSymbol symbol && IsEligible(symbol)
                        && symbol.GetDocumentationCommentId() is { } declaration)
                    {
                        candidates.Add((id, declaration, name));
                        possibleNames.Add(symbol.Name);
                        possibleNames.Add(name);
                    }
                }
            }
        }

        if (possibleNames.Count == 0)
            return solution;
        // An internal field can be accessed by any type in its assembly or a friend assembly.
        var documents = renameInternalFields
            ? solution.Projects.Where(p => p.Language == LanguageNames.CSharp).SelectMany(p => p.Documents)
            : editable.Select(id => solution.GetDocument(id)!);
        foreach (var doc in documents)
        {
            var root = (await doc.GetSyntaxRootAsync())!;
            SemanticModel? model = null;
            if (root.ContainsDirectives)
                await SymbolNaming.CollectInactiveNames(doc, root, name =>
                {
                    if (possibleNames.Contains(name))
                    {
                        unbound.Add((doc.Project.Id, null, name));
                        RecordUnboundInternalName(doc.Project.Id, name);
                    }
                });
            foreach (var node in root.DescendantNodes())
            {
                if (SymbolNaming.ProjectionExpression(node) is { } expression)
                    inferredNames.Add(expression.GetLastToken().ValueText);
                var member = node switch
                {
                    MemberAccessExpressionSyntax access => access.Name,
                    MemberBindingExpressionSyntax binding => binding.Name,
                    _ => null
                };
                if (member is null || !possibleNames.Contains(member.Identifier.ValueText))
                    continue;
                model ??= (await doc.GetSemanticModelAsync())!;
                if (model.GetOperation(node) is IDynamicMemberReferenceOperation)
                {
                    RecordUnboundInternalName(doc.Project.Id, member.Identifier.ValueText);
                    for (var type = model.GetEnclosingSymbol(node.SpanStart)?.ContainingType; type is not null; type = type.ContainingType)
                        unbound.Add((doc.Project.Id, type.OriginalDefinition.GetDocumentationCommentId(), member.Identifier.ValueText));
                }
            }
        }

        var original = solution;
        foreach (var candidate in candidates)
            solution = await TryRename(solution, candidate, inferredNames, editable, unbound);
        if (!await SymbolNaming.AddsCompilerErrors(original, solution, includeDependents: renameInternalFields))
            return solution;

        // Isolate an unsafe rename without dropping independent fields in the batch.
        solution = original;
        foreach (var candidate in candidates)
        {
            var trial = await TryRename(solution, candidate, inferredNames, editable, unbound);
            if (!await SymbolNaming.AddsCompilerErrors(solution, trial, includeDependents: renameInternalFields))
                solution = trial;
        }
        return solution;
    }

    private void RecordUnboundInternalName(ProjectId project, string name)
    {
        if (!renameInternalFields)
            return;
        if (!unboundInternalNames.TryGetValue(project, out var names))
            unboundInternalNames.Add(project, names = []);
        names.Add(name);
    }

    private async Task<Solution> TryRename(Solution solution, (DocumentId Document, string Declaration, string Name) candidate,
        HashSet<string> inferredNames, HashSet<DocumentId> editable, HashSet<(ProjectId, string?, string)> unbound)
    {
        var doc = solution.GetDocument(candidate.Document)!;
        var field = await ResolveField(doc, candidate.Declaration) as IFieldSymbol;
        if (field is null || !CanRename(field, candidate.Name) || !await SafeInLinkedContexts(doc, field, candidate.Name, editable, unbound))
            return solution;

        return await SymbolNaming.TryRenameAsync(doc, field, candidate.Name, inferredNames.Contains(field.Name), editable,
            updated => ResolveField(updated, candidate.Declaration));
    }

    private static async Task<ISymbol?> ResolveField(Document doc, string declaration)
    {
        var model = (await doc.GetSemanticModelAsync())!;
        return DocumentationCommentId.GetSymbolsForDeclarationId(declaration, model.Compilation).OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.Locations.Any(location => location.SourceTree == model.SyntaxTree));
    }

    private async Task<bool> SafeInLinkedContexts(Document doc, IFieldSymbol field, string name, HashSet<DocumentId> editable, HashSet<(ProjectId, string?, string)> unbound)
    {
        var solution = doc.Project.Solution;
        var declaration = field.Locations[0].SourceSpan;
        var ids = doc.FilePath is null ? [doc.Id] : solution.GetDocumentIdsWithFilePath(doc.FilePath);
        foreach (var id in ids)
        {
            var linkedField = field;
            if (id != doc.Id)
            {
                var linked = solution.GetDocument(id)!;
                var root = (await linked.GetSyntaxRootAsync())!;
                if (root.FindTrivia(declaration.Start).IsKind(SyntaxKind.DisabledTextTrivia))
                    continue;
                var token = root.FindToken(declaration.Start);
                var model = (await linked.GetSemanticModelAsync())!;
                if (token.Span != declaration || token.Parent is not VariableDeclaratorSyntax variable
                    || model.GetDeclaredSymbol(variable) is not IFieldSymbol other || !CanRename(other, name))
                    return false;
                linkedField = other;
            }
            var typeName = linkedField.ContainingType.OriginalDefinition.GetDocumentationCommentId();
            if (!editable.Contains(id) || HasConditionalModifiers(linkedField)
                || unbound.Contains((id.ProjectId, null, field.Name)) || unbound.Contains((id.ProjectId, null, name))
                || unbound.Contains((id.ProjectId, typeName, field.Name)) || unbound.Contains((id.ProjectId, typeName, name)))
                return false;
            if (linkedField.DeclaredAccessibility == Accessibility.Internal)
            {
                foreach (var (project, names) in unboundInternalNames)
                {
                    if (!names.Contains(field.Name) && !names.Contains(name))
                        continue;
                    if (project == id.ProjectId || linkedField.ContainingAssembly.GivesAccessTo((await solution.GetProject(project)!.GetCompilationAsync())!.Assembly))
                        return false;
                }
            }
            // Generated partial declarations can refer to private fields.
            foreach (var part in linkedField.ContainingType.DeclaringSyntaxReferences)
            {
                var partDoc = solution.GetDocument(part.SyntaxTree);
                if (partDoc is null || !editable.Contains(partDoc.Id))
                {
                    var type = await part.GetSyntaxAsync();
                    if (type.DescendantTokens(descendIntoTrivia: true).Any(token => token.IsKind(SyntaxKind.IdentifierToken)
                        && (token.ValueText == field.Name || token.ValueText == name)))
                        return false;
                }
            }
        }
        return true;
    }
}
