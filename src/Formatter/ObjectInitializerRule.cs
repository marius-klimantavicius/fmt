using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class ObjectInitializerRule
{
    internal static bool IsDictionaryInitializer(InitializerExpressionSyntax initializer) =>
        initializer.Expressions.Count > 0 && initializer.Kind() switch
        {
            SyntaxKind.CollectionInitializerExpression => initializer.Expressions.All(entry =>
                entry is InitializerExpressionSyntax { Expressions.Count: 2 } pair && pair.IsKind(SyntaxKind.ComplexElementInitializerExpression)),
            SyntaxKind.ObjectInitializerExpression => initializer.Expressions.All(entry =>
                entry is AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax }),
            _ => false
        };

    public static SourceText Apply(SyntaxTree tree)
    {
        var text = tree.GetText();
        var changes = new List<TextChange>();
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case InitializerExpressionSyntax dictionary when IsDictionaryInitializer(dictionary):
                    SplitDictionaryEntries(dictionary);
                    break;
                case InitializerExpressionSyntax initializer when initializer.Kind() is SyntaxKind.ObjectInitializerExpression or SyntaxKind.WithInitializerExpression:
                    var owner = initializer.Parent!;
                    var header = owner is WithExpressionSyntax withExpression ? withExpression.WithKeyword : owner.GetFirstToken();
                    Layout(header, initializer.OpenBraceToken, initializer.Expressions, initializer.CloseBraceToken);
                    break;
                case AnonymousObjectCreationExpressionSyntax anonymous:
                    Layout(anonymous.NewKeyword, anonymous.OpenBraceToken, anonymous.Initializers, anonymous.CloseBraceToken);
                    break;
            }
        }
        return text.WithChanges(changes);

        void SplitDictionaryEntries(InitializerExpressionSyntax initializer)
        {
            if (initializer.Expressions.Count < 2 || initializer.ContainsDiagnostics)
                return;
            var open = initializer.OpenBraceToken;
            var close = initializer.CloseBraceToken;
            var openLine = text.Lines.GetLineFromPosition(open.SpanStart);
            var closeLine = text.Lines.GetLineFromPosition(close.SpanStart);
            if (openLine.ToString().Trim() != "{" || close.SpanStart - closeLine.Start != ExpressionJoiningRule.LeadingIndent(closeLine).Length)
                return;

            // Allow trailing delimiters such as "};" and "}),", but no other code on the closing line.
            for (var next = close.GetNextToken(); next.RawKind != 0 && next.SpanStart < closeLine.End; next = next.GetNextToken())
                if (next.Kind() is not (SyntaxKind.SemicolonToken or SyntaxKind.CommaToken or SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken))
                    return;

            var entries = initializer.Expressions;
            for (int i = 1; i < entries.Count; i++)
            {
                if (text.Lines.IndexOf(entries[i - 1].Span.End) == text.Lines.IndexOf(entries[i].SpanStart))
                {
                    var previousLine = text.Lines.GetLineFromPosition(entries[i - 1].SpanStart);
                    StartLine(entries[i].GetFirstToken(), ExpressionJoiningRule.LeadingIndent(previousLine));
                }
            }
        }

        void Layout<T>(SyntaxToken header, SyntaxToken open, SeparatedSyntaxList<T> members, SyntaxToken close) where T : SyntaxNode
        {
            var headerLine = text.Lines.GetLineFromPosition(header.SpanStart);
            if (headerLine.LineNumber == text.Lines.IndexOf(close.SpanStart) || open.Parent!.ContainsDiagnostics)
                return;

            var indent = ExpressionJoiningRule.LeadingIndent(headerLine);
            var memberIndent = indent + (indent.Contains('\t') ? "\t" : "    ");
            if (members.Count > 0)
            {
                var openLine = text.Lines.GetLineFromPosition(open.SpanStart);
                var memberLine = text.Lines.GetLineFromPosition(members[0].SpanStart);
                if (openLine.LineNumber != memberLine.LineNumber)
                {
                    var braceIndent = ExpressionJoiningRule.LeadingIndent(openLine);
                    var existing = ExpressionJoiningRule.LeadingIndent(memberLine);
                    if (existing.Length > braceIndent.Length && existing.StartsWith(braceIndent, StringComparison.Ordinal))
                        memberIndent = indent + existing[braceIndent.Length..];
                }
            }

            StartLine(open, indent);
            foreach (var member in members)
                StartLine(member.GetFirstToken(), memberIndent);

            if (members.SeparatorCount < members.Count)
            {
                var last = members[^1].GetLastToken();
                // Another preprocessor branch may supply its own separator.
                if (!last.TrailingTrivia.Concat(close.LeadingTrivia).Any(t => t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia)))
                    changes.Add(new(new TextSpan(last.Span.End, 0), ","));
            }
            StartLine(close, indent);
        }

        void StartLine(SyntaxToken token, string indent)
        {
            var line = text.Lines.GetLineFromPosition(token.SpanStart);
            int start = token.SpanStart;
            while (start > line.Start && text[start - 1] is ' ' or '\t')
                start--;
            var gap = TextSpan.FromBounds(start, token.SpanStart);
            if (start == line.Start && text.ToString(gap) == indent)
                return;
            changes.Add(new(gap, start == line.Start ? indent : StatementSpacingRule.LineBreak(text, line) + indent));
        }
    }
}
