using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class TrailingCommaRule
{
    public static SyntaxTree Apply(SyntaxTree tree, FormattingStatistics? statistics)
    {
        var text = tree.GetText();
        var changes = new List<TextChange>();
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case AttributeListSyntax a: Add(a.OpenBracketToken, a.Attributes, a.CloseBracketToken); break;
                case EnumDeclarationSyntax e: Add(e.OpenBraceToken, e.Members, e.CloseBraceToken); break;
                case SwitchExpressionSyntax s: Add(s.OpenBraceToken, s.Arms, s.CloseBraceToken); break;
                case InitializerExpressionSyntax i: Add(i.OpenBraceToken, i.Expressions, i.CloseBraceToken); break;
                case CollectionExpressionSyntax c: Add(c.OpenBracketToken, c.Elements, c.CloseBracketToken); break;
                case PropertyPatternClauseSyntax p: Add(p.OpenBraceToken, p.Subpatterns, p.CloseBraceToken); break;
                case ListPatternSyntax l: Add(l.OpenBracketToken, l.Patterns, l.CloseBracketToken); break;
                case AnonymousObjectCreationExpressionSyntax a: Add(a.OpenBraceToken, a.Initializers, a.CloseBraceToken); break;
            }
        }
        statistics?.Add("trailing commas added", changes.Count);
        return changes.Count == 0 ? tree : tree.WithChangedText(text.WithChanges(changes));

        void Add<T>(SyntaxToken open, SeparatedSyntaxList<T> items, SyntaxToken close) where T : SyntaxNode
        {
            if (items.Count == 0 || items.SeparatorCount == items.Count || open.Parent!.ContainsDiagnostics
                || text.Lines.IndexOf(open.SpanStart) == text.Lines.IndexOf(close.SpanStart))
                return;
            var last = items[^1].GetLastToken();
            if (!last.TrailingTrivia.Concat(close.LeadingTrivia).Any(t => t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia)))
                changes.Add(new(new TextSpan(last.Span.End, 0), ","));
        }
    }
}
