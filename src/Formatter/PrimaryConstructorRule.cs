using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class PrimaryConstructorRule
{
    public static SyntaxTree Apply(SyntaxTree tree, Func<SyntaxTree, IReadOnlyList<SemanticModel>>? getModels,
        Func<RecordDeconstructorRule?>? getUses, FormattingStatistics? statistics)
    {
        var standaloneUses = new Lazy<RecordDeconstructorRule?>(() =>
        {
            var rule = new RecordDeconstructorRule();
            return rule.Inspect(StyleCleanupRule.StandaloneModel(tree).Compilation) is null ? rule : null;
        });
        getUses ??= () => standaloneUses.Value;
        while (true)
        {
            var types = tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.ParameterList is not null)
                .OrderByDescending(t => t.BaseList is not null).ToArray();
            if (types.Length == 0)
                return tree;
            var models = getModels?.Invoke(tree) ?? [StyleCleanupRule.StandaloneModel(tree)];
            var changed = false;
            foreach (var type in types)
            {
                List<TextChange>? accepted = null;
                bool agreed = true;
                foreach (var model in models)
                {
                    if (model.SyntaxTree.GetRoot().FindNode(type.Span) is not TypeDeclarationSyntax candidate || candidate.Span != type.Span
                        || candidate.ParameterList is null || Expand(candidate, model, getUses) is not { } edits
                        || accepted is not null && !accepted.SequenceEqual(edits))
                    {
                        agreed = false;
                        break;
                    }
                    accepted = edits;
                }
                if (!agreed || accepted is null)
                    continue;
                tree = tree.WithChangedText(tree.GetText().WithChanges(accepted));
                statistics?.Add("primary constructors expanded");
                changed = true;
                break;
            }
            if (!changed)
                return tree;
        }
    }

    private static bool HasSimpleRecordBase(TypeDeclarationSyntax type, SemanticModel model)
    {
        while (type.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().SingleOrDefault() is { } call
            && model.GetSymbolInfo(call).Symbol is IMethodSymbol ctor
            && ctor.DeclaringSyntaxReferences is [var declaration] && declaration.GetSyntax() is RecordDeclarationSyntax record
            && record.Members.Count == 0 && !record.Modifiers.Any(SyntaxKind.PartialKeyword)
            && call.ArgumentList.Arguments.All(a => a.RefKindKeyword.RawKind == 0 && a.Expression is IdentifierNameSyntax or LiteralExpressionSyntax))
        {
            if (ctor.ContainingType.BaseType?.SpecialType == SpecialType.System_Object)
                return true;
            if (!model.Compilation.ContainsSyntaxTree(record.SyntaxTree))
                return false;
            type = record;
            model = model.Compilation.GetSemanticModel(type.SyntaxTree);
        }
        return false;
    }

    private static List<TextChange>? Expand(TypeDeclarationSyntax type, SemanticModel model, Func<RecordDeconstructorRule?> getUses)
    {
        var parameters = type.ParameterList!;
        var symbol = model.GetDeclaredSymbol(type);
        if (symbol is null || symbol.DeclaringSyntaxReferences.Length != 1 || type.ContainsDiagnostics || type.ContainsDirectives
            || model.GetDiagnostics(type.Span).Any(d => d.Severity == DiagnosticSeverity.Error))
            return null;

        var text = type.SyntaxTree.GetText();
        var line = text.Lines.GetLineFromPosition(type.SpanStart);
        var newline = StatementSpacingRule.LineBreak(text, line);
        var indent = ExpressionJoiningRule.LeadingIndent(line);
        var unit = indent.Contains('\t') ? "\t" : "    ";
        var members = new List<string>();
        var assignments = new List<string>();
        var changes = new List<TextChange> { new(parameters.Span, "") };
        var constructor = symbol.InstanceConstructors.FirstOrDefault(c => c.DeclaringSyntaxReferences.Any(r => r.Span == type.Span));
        if (constructor is null)
            return null;
        var isRecord = type is RecordDeclarationSyntax;
        var isStruct = symbol.TypeKind == TypeKind.Struct;
        var constructorParameters = parameters.ReplaceNodes(parameters.Parameters, (p, _) => p.WithAttributeLists(
            SyntaxFactory.List(p.AttributeLists.Where(list => list.Target?.Identifier.ValueText is not ("property" or "field")))));
        var refs = type.Members.SelectMany(m => m.DescendantNodes().OfType<IdentifierNameSyntax>())
            .Where(n => model.GetSymbolInfo(n).Symbol is IParameterSymbol p && SymbolEqualityComparer.Default.Equals(p.ContainingSymbol, constructor))
            .ToArray();
        foreach (var p in parameters.Parameters)
        {
            var name = p.Identifier.Text;
            var member = symbol.GetMembers(p.Identifier.ValueText).OfType<IPropertySymbol>()
                .FirstOrDefault(prop => prop.DeclaringSyntaxReferences.Any(r => r.Span == p.Span));
            if (isRecord && member is not null)
            {
                var attributes = p.AttributeLists.Where(a => a.Target?.Identifier.ValueText is "property" or "field");
                var prefix = string.Concat(attributes.Select(a => a.ToString() + newline));
                members.Add($"{prefix}public {p.Type} {name} {{ get; {(isStruct && !symbol.IsReadOnly ? "set" : "init")}; }}");
                assignments.Add($"this.{name} = {name};");
            }
            else if (p.AttributeLists.Any(a => a.Target?.Identifier.ValueText is "property" or "field"))
                return null;
            else if (refs.Any(n => n.Identifier.ValueText == p.Identifier.ValueText && !InMemberInitializer(n)))
            {
                if (symbol.GetMembers(p.Identifier.ValueText).Length > 0 || p.Modifiers.Any())
                    return null;
                members.Add($"private {(symbol.IsReadOnly ? "readonly " : "")}{p.Type} {name};");
                assignments.Add($"this.{name} = {name};");
            }
        }

        // Initializers execute in declaration order before a base constructor. Move them
        // together only when no user-defined base constructor can observe the difference.
        if (refs.Any(InMemberInitializer))
        {
            foreach (var member in type.Members.Where(m => !m.Modifiers.Any(SyntaxKind.StaticKeyword) && !m.Modifiers.Any(SyntaxKind.ConstKeyword)))
            {
                if (member is PropertyDeclarationSyntax { Initializer: { } initializer } prop)
                {
                    if (prop.AccessorList is null || prop.Modifiers.Any(SyntaxKind.VirtualKeyword) || prop.Modifiers.Any(SyntaxKind.OverrideKeyword))
                        return null;
                    if (!MoveInitializer(prop.Identifier.Text, initializer, prop.SemicolonToken.Span.End))
                        return null;
                }
                if (member is BaseFieldDeclarationSyntax field)
                    foreach (var variable in field.Declaration.Variables)
                        if (variable.Initializer is { } value && !MoveInitializer(variable.Identifier.Text, value, value.Span.End))
                            return null;
            }
        }
        if (assignments.Count > 0 && !isStruct && symbol.BaseType?.SpecialType != SpecialType.System_Object && !HasSimpleRecordBase(type, model))
            return null;

        var baseCall = "";
        if (type.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().SingleOrDefault() is { } parent)
        {
            baseCall = " : base" + parent.ArgumentList;
            changes.Add(new(parent.ArgumentList.Span, ""));
        }
        var access = constructor.DeclaredAccessibility == Accessibility.Protected ? "protected" : "public";
        var methodAttributes = type.AttributeLists.Where(a => a.Target?.Identifier.ValueText == "method").ToArray();
        changes.AddRange(methodAttributes.Select(a => new TextChange(a.Span, "")));
        var constructorAttributes = string.Concat(methodAttributes.Select(a => a.WithTarget(null).ToString() + newline));
        members.Add($"{constructorAttributes}{access} {type.Identifier.Text}{constructorParameters}{baseCall}{newline}{{{newline}"
            + string.Concat(assignments.Select(a => unit + a + newline)) + "}");
        if (isRecord && symbol.GetMembers("Deconstruct").OfType<IMethodSymbol>().FirstOrDefault(m => m.IsImplicitlyDeclared) is { } deconstruct)
        {
            if (getUses()?.NeedsDeconstructor(deconstruct) is not bool needed)
                return null;
            if (needed)
            {
                var outputs = string.Join(", ", parameters.Parameters.Select(p => $"out {p.Type} {p.Identifier.Text}"));
                members.Add($"public {(isStruct && !symbol.IsReadOnly ? "readonly " : "")}void Deconstruct({outputs}){newline}{{{newline}"
                    + string.Concat(parameters.Parameters.Select(p => $"{unit}{p.Identifier.Text} = this.{p.Identifier.Text};{newline}")) + "}");
            }
        }
        if (parameters.DescendantTokens().Any(t => t.Text.Contains('\n') || t.Text.Contains('\r')))
            return null;
        var body = string.Join(newline + newline, members).Replace(newline, newline + indent + unit);
        body = newline + indent + unit + string.Join(newline, body.Split(newline).Select(l => l.TrimEnd()));
        if (type.OpenBraceToken.RawKind == 0)
            changes.Add(new(type.SemicolonToken.Span, newline + indent + "{" + body + newline + indent + "}"));
        else
        {
            var start = type.OpenBraceToken.Span.End;
            var end = start;
            while (end < text.Length && text[end] is ' ' or '\t')
                end++;
            var sameLine = end < text.Length && text[end] is not ('\r' or '\n');
            var separator = sameLine ? newline + indent + (type.Members.Count == 0 ? "" : unit) : "";
            changes.Add(new(TextSpan.FromBounds(start, end), body + separator));
        }
        // The rewritten declaration must bind in each project context. This also catches
        // collisions between generated members, existing nested names and struct restrictions.
        var trial = model.SyntaxTree.WithChangedText(text.WithChanges(changes));
        var rebound = model.Compilation.ReplaceSyntaxTree(model.SyntaxTree, trial).GetSemanticModel(trial);
        var rewrittenType = trial.GetRoot().FindToken(type.Identifier.SpanStart + changes.Where(c => c.Span.End <= type.Identifier.SpanStart)
            .Sum(c => c.NewText!.Length - c.Span.Length)).Parent?.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (rewrittenType is null || rebound.GetDiagnostics(rewrittenType.Span).Any(d => d.Severity == DiagnosticSeverity.Error))
            return null;
        return changes;

        bool InMemberInitializer(IdentifierNameSyntax name) => name.Ancestors().OfType<EqualsValueClauseSyntax>().Any(eq =>
            eq.Parent is PropertyDeclarationSyntax || eq.Parent?.Parent?.Parent is BaseFieldDeclarationSyntax);
        bool MoveInitializer(string name, EqualsValueClauseSyntax initializer, int end)
        {
            // Moving a lambda can turn captured instance state into a captured constructor local.
            if (initializer.DescendantNodes().OfType<ArgumentSyntax>().Any(a => a.RefKindKeyword.RawKind != 0)
                || initializer.DescendantNodes().Any(n => n.IsKind(SyntaxKind.PreIncrementExpression) || n.IsKind(SyntaxKind.PreDecrementExpression))
                || initializer.DescendantTokens().Any(t => t.Text.Contains('\n') || t.Text.Contains('\r'))
                || initializer.DescendantNodes().Any(n => n is AnonymousFunctionExpressionSyntax or AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax) ||
                type.DescendantTrivia(TextSpan.FromBounds(initializer.SpanStart, end)).Any(t =>
                    t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia)))
                return false;
            assignments.Add($"this.{name} = {initializer.Value};");
            var start = initializer.SpanStart;
            while (start > 0 && text[start - 1] is ' ' or '\t')
                start--;
            changes.Add(new(TextSpan.FromBounds(start, end), ""));
            return true;
        }
    }
}
