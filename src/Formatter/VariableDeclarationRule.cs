using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class VariableDeclarationRule
{
    public static SyntaxTree Split(SyntaxTree tree, FormattingStatistics? statistics)
    {
        var text = tree.GetText();
        var changes = new List<TextChange>();
        foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<VariableDeclarationSyntax>())
        {
            if (declaration.Variables.Count < 2 || declaration.Parent is not (LocalDeclarationStatementSyntax or BaseFieldDeclarationSyntax)
                || declaration.Parent.ContainsDiagnostics || HasConditionalDeclaration(declaration))
                continue;

            var owner = declaration.Parent;
            var line = text.Lines.GetLineFromPosition(owner.SpanStart);
            var indent = ExpressionJoiningRule.LeadingIndent(line);
            var newline = StatementSpacingRule.LineBreak(text, line);
            var prefix = text.ToString(TextSpan.FromBounds(owner.SpanStart, declaration.Type.Span.End)) + " ";
            if (owner is BaseFieldDeclarationSyntax)
            {
                // A documentation comment on a grouped field describes every declarator.
                var docs = owner.GetLeadingTrivia().Where(t => t.Kind() is SyntaxKind.SingleLineDocumentationCommentTrivia
                    or SyntaxKind.MultiLineDocumentationCommentTrivia);
                prefix = string.Concat(docs.Select(t => t.ToFullString().TrimEnd('\r', '\n') + newline + indent)) + prefix;
            }

            statistics?.Add("declarations split");
            foreach (var comma in declaration.Variables.GetSeparators())
            {
                var previous = comma.GetPreviousToken();
                var next = comma.GetNextToken();
                var before = text.ToString(TextSpan.FromBounds(previous.Span.End, comma.SpanStart));
                var after = text.ToString(TextSpan.FromBounds(comma.Span.End, next.SpanStart));
                var gap = (before + after).TrimEnd(' ', '\t');
                if (!gap.EndsWith('\n') && !gap.EndsWith('\r'))
                    gap += newline;
                changes.Add(new(TextSpan.FromBounds(previous.Span.End, next.SpanStart), ";" + gap + indent + prefix));
            }
        }
        return changes.Count == 0 ? tree : tree.WithChangedText(text.WithChanges(changes));
    }

    internal static bool HasConditionalDeclaration(VariableDeclarationSyntax declaration)
    {
        var owner = declaration.Parent!;
        if (!owner.ContainsDirectives)
            return false;
        var span = owner is ForStatementSyntax loop ? TextSpan.FromBounds(loop.OpenParenToken.Span.End, loop.FirstSemicolonToken.Span.End) : owner.Span;
        if (owner.DescendantTrivia(span).Any(t => t.IsDirective))
            return true;
        // An inactive modifier such as const or static may precede the first
        // active token. A complete declaration in an earlier branch is harmless.
        return owner.GetLeadingTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia))
            .Select(t => SyntaxFactory.ParseTokens(t.ToString()).LastOrDefault(token => !token.IsKind(SyntaxKind.EndOfFileToken)))
            .Any(token => token.Kind() is not (SyntaxKind.None or SyntaxKind.SemicolonToken or SyntaxKind.CloseBraceToken or SyntaxKind.OpenBraceToken));
    }

    public static SyntaxTree UseNumericVar(SyntaxTree tree, Func<SyntaxTree, IReadOnlyList<SemanticModel>>? getModels, FormattingStatistics? statistics)
    {
        IReadOnlyList<SemanticModel>? models = null;
        var changes = new List<TextChange>();
        foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<VariableDeclarationSyntax>())
        {
            if (declaration.Parent is not (LocalDeclarationStatementSyntax or ForStatementSyntax)
                || declaration.Parent is LocalDeclarationStatementSyntax local && local.Modifiers.Any(SyntaxKind.ConstKeyword)
                || declaration.Variables is not [{ Initializer.Value: { } value }] || declaration.Type.IsVar
                || declaration.Type is not (PredefinedTypeSyntax or NameSyntax) || declaration.ContainsDiagnostics
                || HasConditionalDeclaration(declaration) || declaration.Type.DescendantTrivia(declaration.Type.Span).Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia))
                || declaration.Type is PredefinedTypeSyntax predefined && predefined.Keyword.Kind() is not
                    (SyntaxKind.UIntKeyword or SyntaxKind.LongKeyword or SyntaxKind.ULongKeyword or SyntaxKind.DecimalKeyword or SyntaxKind.FloatKeyword))
                continue;

            var operand = Unwrap(value);
            bool negative = operand.IsKind(SyntaxKind.UnaryMinusExpression);
            if (operand is PrefixUnaryExpressionSyntax unary && (negative || unary.IsKind(SyntaxKind.UnaryPlusExpression)))
                operand = Unwrap(unary.Operand);
            if (operand is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.NumericLiteralExpression))
                continue;
            var token = literal.Token;
            var last = char.ToUpperInvariant(token.Text[^1]);
            bool based = token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || token.Text.StartsWith("0b", StringComparison.OrdinalIgnoreCase);
            if (last is 'U' or 'L' || !based && last is 'F' or 'M' or 'D')
                continue;

            models ??= getModels?.Invoke(tree) ?? [CSharpCompilation.Create("Input", [tree], CSharpFormatter.RuntimeReferences.Value).GetSemanticModel(tree)];
            var type = CommonNumericType(models, declaration);
            var replacement = SuffixedLiteral(literal, type, based, negative);
            if (replacement is null)
                continue;
            changes.Add(new(declaration.Type.Span, "var"));
            changes.Add(new(token.Span, replacement));
        }
        statistics?.Add("numeric declarations converted to var", changes.Count / 2);
        return changes.Count == 0 ? tree : tree.WithChangedText(tree.GetText().WithChanges(changes));
    }

    private static string? SuffixedLiteral(LiteralExpressionSyntax literal, SpecialType type, bool based, bool negative)
    {
        string? suffix = type switch
        {
            SpecialType.System_UInt32 when !negative => "U",
            SpecialType.System_Int64 => "L",
            SpecialType.System_UInt64 when !negative => "UL",
            SpecialType.System_Decimal => "M",
            SpecialType.System_Single => "F",
            _ => null
        };
        if (suffix is null)
            return null;
        var token = literal.Token;
        var digits = token.Text;
        if (type is SpecialType.System_Decimal or SpecialType.System_Single)
        {
            // F is a hex digit and M is illegal on a hex/binary literal.
            if (based)
                digits = Convert.ToString(token.Value, CultureInfo.InvariantCulture)!;
            // Negating integer zero before conversion produces positive zero.
            if (negative && token.Value is 0)
                return null;
        }
        else if (token.Value is double)
            return null;

        var replacement = SyntaxFactory.ParseToken(digits + suffix);
        if (replacement.ContainsDiagnostics || replacement.Text != digits + suffix)
            return null;
        // A U or L suffix can still infer ulong when the magnitude is too large.
        if (type == SpecialType.System_UInt32 && replacement.Value is not uint
            || type == SpecialType.System_Int64 && replacement.Value is not long
                && !(literal.Parent?.IsKind(SyntaxKind.UnaryMinusExpression) == true && !based && replacement.Value is 9223372036854775808UL))
            return null;
        return replacement.Text;
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parentheses)
            expression = parentheses.Expression;
        return expression;
    }

    private static SpecialType CommonNumericType(IReadOnlyList<SemanticModel> models, VariableDeclarationSyntax declaration)
    {
        SpecialType? result = null;
        foreach (var model in models)
        {
            var root = model.SyntaxTree.GetRoot();
            if (root.FindTrivia(declaration.SpanStart).IsKind(SyntaxKind.DisabledTextTrivia))
                continue;
            if (root.FindNode(declaration.Type.Span, getInnermostNodeForTie: true) is not TypeSyntax type || type.Span != declaration.Type.Span
                || ((CSharpParseOptions)model.SyntaxTree.Options).LanguageVersion < LanguageVersion.CSharp3
                || model.LookupNamespacesAndTypes(type.SpanStart, name: "var").Any(s => s is IAliasSymbol or ITypeParameterSymbol or INamedTypeSymbol { Arity: 0 }))
                return SpecialType.None;
            var current = model.GetTypeInfo(type).Type?.SpecialType ?? SpecialType.None;
            if (result.HasValue && result != current)
                return SpecialType.None;
            result = current;
        }
        return result ?? SpecialType.None;
    }
}
