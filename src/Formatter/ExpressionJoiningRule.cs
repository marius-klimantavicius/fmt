using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

[Flags]
public enum LeadingBreaks
{
    None = 0,
    Dot = 1,
    Bool = 2
}

internal readonly record struct ExpressionLine(TextSpan Span, string? IndentAfterRemoval = null, bool RemovesOpeningBrace = false, SyntaxToken BodyArrow = default);

internal sealed class ExpressionJoiningRule(SyntaxTree tree, LeadingBreaks preserveLeading, bool preserveArgumentLines, bool preserveParameterLines)
{
    private const int NormalWidth = 225;
    private const int UnbracedWidth = 240;
    private readonly SyntaxNode root = tree.GetRoot();
    private readonly SourceText text = tree.GetText();
    private HashSet<int>? followedBySpace;
    private readonly Dictionary<SyntaxNode, bool> itemsOnSeparateLines = new();

    public static SyntaxTree Apply(SyntaxTree tree, bool removeBraces, FormattingStatistics? statistics, LeadingBreaks preserveLeading, bool preserveArgumentLines, bool preserveParameterLines)
    {
        var rule = new ExpressionJoiningRule(tree, preserveLeading, preserveArgumentLines, preserveParameterLines);
        var changes = rule.Joins(rule.ExpressionSpans(), NormalWidth);
        if (changes.Count > 0)
            return rule.ApplyChecked(changes, statistics);

        changes = rule.Joins(BracingRule.ExpressionLines(tree, removeBraces), UnbracedWidth);
        if (changes.Count == 0)
            return tree;

        // Project the longer lines together: the condition and several branches may all need
        // to join before any one of them qualifies for the exception.
        var projected = tree.WithChangedText(rule.text.WithChanges(changes));
        var eligible = BracingRule.ExpressionLines(projected, removeBraces, requireEligible: true).Select(line => line.Span).ToHashSet();
        var accepted = new List<TextChange>();
        int offset = 0;
        foreach (var change in changes)
        {
            int length = change.NewText!.Length;
            if (eligible.Contains(new TextSpan(change.Span.Start + offset, length)))
                accepted.Add(change);
            offset += length - change.Span.Length;
        }
        if (accepted.Count == 0)
            return tree;
        var result = tree.WithChangedText(rule.text.WithChanges(accepted));
        if (!tree.IsEquivalentTo(result))
            return tree;
        statistics?.Add("expression joins", accepted.Count);
        return result;
    }

    public static SourceText MoveTrailingBooleanOperators(SyntaxTree tree)
    {
        var text = tree.GetText();
        var changes = new List<TextChange>();
        foreach (var op in tree.GetRoot().DescendantTokens())
        {
            if (op.Kind() is not (SyntaxKind.AmpersandAmpersandToken or SyntaxKind.BarBarToken)
                || op.Parent is not BinaryExpressionSyntax binary || binary.ContainsDiagnostics)
                continue;
            var line = text.Lines.GetLineFromPosition(op.SpanStart);
            var right = binary.Right.GetFirstToken();
            if (text.Lines.IndexOf(binary.Left.Span.End) != line.LineNumber || right.SpanStart < line.EndIncludingLineBreak
                || op.TrailingTrivia.Concat(right.LeadingTrivia).Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia) && !t.IsKind(SyntaxKind.EndOfLineTrivia)))
                continue;

            int start = op.SpanStart;
            while (start > line.Start && text[start - 1] is ' ' or '\t')
                start--;
            // Keep the original line endings, blank lines, and operand indentation.
            var gap = text.ToString(TextSpan.FromBounds(line.End, right.SpanStart));
            changes.Add(new(TextSpan.FromBounds(start, right.SpanStart), gap + op.Text + " "));
        }
        return text.WithChanges(changes);
    }

    private IEnumerable<ExpressionLine> ExpressionSpans()
    {
        foreach (var node in root.DescendantNodes())
        {
            if (node is ParameterListSyntax parameters && IsMethodParameterList(parameters))
                yield return MethodSignature(parameters);

            if (node is ExpressionSyntax or ExpressionStatementSyntax or LocalDeclarationStatementSyntax
                or ReturnStatementSyntax or ThrowStatementSyntax or YieldStatementSyntax
                or EqualsValueClauseSyntax or ArrowExpressionClauseSyntax or VariableDeclaratorSyntax or BaseArgumentListSyntax
                or CatchFilterClauseSyntax or WhenClauseSyntax or TypeParameterConstraintClauseSyntax)
            {
                if (!node.ContainsDiagnostics)
                {
                    yield return new(node.Span);
                    if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call
                        && access.Name.Identifier.ValueText == "ConfigureAwait"
                        && call.ArgumentList.Arguments is [{ Expression: LiteralExpressionSyntax argument }]
                        && argument.IsKind(SyntaxKind.FalseLiteralExpression))
                    {
                        // The receiver can contain a multiline lambda. Only its last token
                        // needs to share a line with the suffix.
                        yield return new(TextSpan.FromBounds(access.Expression.GetLastToken().SpanStart, call.Span.End));
                    }
                    if (node is ArrowExpressionClauseSyntax or EqualsValueClauseSyntax)
                    {
                        var previous = node.GetFirstToken().GetPreviousToken();
                        if (previous.RawKind != 0 && previous.Parent?.FirstAncestorOrSelf<TypeParameterConstraintClauseSyntax>() is null)
                            yield return new(TextSpan.FromBounds(previous.SpanStart, node.Span.End));
                    }
                }
            }
        }
        foreach (var header in BracingRule.ExpressionLines(tree))
            yield return header;
    }

    private static bool IsMethodParameterList(ParameterListSyntax parameters) =>
        parameters.Parent is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax && !parameters.ContainsDiagnostics;

    public static SourceText SplitWrappedParameters(SyntaxTree tree)
    {
        var text = tree.GetText();
        var changes = new List<TextChange>();
        foreach (var list in tree.GetRoot().DescendantNodes().OfType<ParameterListSyntax>().Where(IsMethodParameterList))
        {
            var openingLine = text.Lines.GetLineFromPosition(list.OpenParenToken.SpanStart);
            if (openingLine.LineNumber == text.Lines.IndexOf(list.CloseParenToken.SpanStart))
                continue;

            var continued = list.Parameters.FirstOrDefault(p =>
                text.Lines.IndexOf(p.GetFirstToken().GetPreviousToken().Span.End) != text.Lines.IndexOf(p.SpanStart));
            var indent = ContinuationIndent(openingLine, continued is null ? openingLine : text.Lines.GetLineFromPosition(continued.SpanStart));
            foreach (var parameter in list.Parameters)
            {
                var delimiter = parameter.GetFirstToken().GetPreviousToken();
                var line = text.Lines.GetLineFromPosition(delimiter.Span.End);
                if (line.LineNumber != text.Lines.IndexOf(parameter.SpanStart))
                    continue;

                // Break after the delimiter. Inline block comments stay with the parameter.
                int end = delimiter.Span.End;
                while (end < parameter.SpanStart && text[end] is ' ' or '\t')
                    end++;
                var newline = text.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
                if (newline.Length == 0)
                    newline = text.ToString(TextSpan.FromBounds(openingLine.End, openingLine.EndIncludingLineBreak));
                changes.Add(new(TextSpan.FromBounds(delimiter.Span.End, end), newline + indent));
            }
        }
        return text.WithChanges(changes);
    }

    public static SourceText SeparateConstraintClauses(SyntaxTree tree)
    {
        var text = tree.GetText();
        var changes = new List<TextChange>();
        var clauses = tree.GetRoot().DescendantNodes().OfType<TypeParameterConstraintClauseSyntax>();
        foreach (var group in clauses.GroupBy(clause => clause.Parent!))
        {
            var declarationLine = text.Lines.GetLineFromPosition(FirstDeclarationToken(group.Key).SpanStart);
            var continued = group.FirstOrDefault(clause => text.Lines.IndexOf(clause.WhereKeyword.GetPreviousToken().Span.End)
                != text.Lines.IndexOf(clause.WhereKeyword.SpanStart));
            var indent = ContinuationIndent(declarationLine, continued is null ? declarationLine : text.Lines.GetLineFromPosition(continued.SpanStart));
            foreach (var clause in group)
            {
                if (!clause.ContainsDiagnostics)
                    StartLine(clause.WhereKeyword, indent);
            }
            var last = group.Last();
            if (last.ContainsDiagnostics)
                continue;
            var body = last.GetLastToken().GetNextToken();
            if (body.IsKind(SyntaxKind.OpenBraceToken))
                StartLine(body, LeadingIndent(declarationLine));
            else if (body.Parent is ArrowExpressionClauseSyntax)
                StartLine(body, indent);
        }
        return text.WithChanges(changes);

        void StartLine(SyntaxToken token, string indent)
        {
            var line = text.Lines.GetLineFromPosition(token.SpanStart);
            int start = token.SpanStart;
            while (start > line.Start && text[start - 1] is ' ' or '\t')
                start--;
            if (start == line.Start)
                return;
            if (line.End == line.EndIncludingLineBreak && line.LineNumber > 0)
                line = text.Lines[line.LineNumber - 1];
            var newline = line.End == line.EndIncludingLineBreak ? "\n" : text.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
            changes.Add(new(TextSpan.FromBounds(start, token.SpanStart), newline + indent));
        }
    }

    private static SyntaxToken FirstDeclarationToken(SyntaxNode declaration)
    {
        var attributes = declaration.ChildNodes().OfType<AttributeListSyntax>().LastOrDefault();
        return attributes is null ? declaration.GetFirstToken() : attributes.GetLastToken().GetNextToken();
    }

    private static ExpressionLine MethodSignature(ParameterListSyntax parameters)
    {
        var first = FirstDeclarationToken(parameters.Parent!);
        var last = parameters.CloseParenToken;
        var next = last.GetNextToken();
        return new(TextSpan.FromBounds(first.SpanStart, last.Span.End),
            BodyArrow: next.Parent is ArrowExpressionClauseSyntax ? next : default);
    }

    private List<TextChange> Joins(IEnumerable<ExpressionLine> candidates, int limit)
    {
        var changes = new List<TextChange>();
        int lastLine = -1;
        foreach (var candidate in candidates.Distinct().OrderBy(c => c.Span.Start).ThenByDescending(c => c.Span.End))
        {
            var span = candidate.Span;
            var first = text.Lines.GetLineFromPosition(span.Start);
            var last = text.Lines.GetLineFromPosition(span.End);
            if (span.IsEmpty || first.LineNumber <= lastLine || first.LineNumber == last.LineNumber)
                continue;
            var joined = TryJoin(candidate, first, last.End, limit);
            if (joined is null)
            {
                // A previous layout may have attached the body to the last parameter.
                // Give that space back to the signature when the two cannot fit together.
                var arrow = candidate.BodyArrow;
                if (arrow.RawKind == 0 || arrow.SpanStart > last.End
                    || !string.IsNullOrWhiteSpace(text.ToString(TextSpan.FromBounds(span.End, arrow.SpanStart))))
                    continue;
                joined = TryJoin(candidate, first, span.End, limit);
                if (joined is null)
                    continue;
                var continuation = ContinuationIndent(first, text.Lines[first.LineNumber + 1]);
                joined += text.ToString(TextSpan.FromBounds(first.End, first.EndIncludingLineBreak)) + continuation;
                span = TextSpan.FromBounds(span.Start, arrow.SpanStart);
            }
            changes.Add(new(span, joined));
            // A later expression can start on our last line. Measure it on the next pass
            // so its width includes the text we just joined.
            lastLine = last.LineNumber;
        }
        return changes;
    }

    private static string ContinuationIndent(TextLine first, TextLine continuation)
    {
        var indent = LeadingIndent(first);
        var existing = LeadingIndent(continuation);
        return existing.Length > indent.Length && existing.StartsWith(indent, StringComparison.Ordinal)
            ? existing : indent + (indent.Contains('\t') ? "\t" : "    ");
    }

    internal static string LeadingIndent(TextLine line) =>
        string.Concat(line.ToString().TakeWhile(c => c is ' ' or '\t'));

    private string? TryJoin(ExpressionLine candidate, TextLine first, int lineEnd, int limit)
    {
        var span = candidate.Span;
        var prefix = candidate.IndentAfterRemoval ?? text.ToString(TextSpan.FromBounds(first.Start, span.Start));
        int prefixColumns = Columns(prefix, 0);
        var suffix = TextSpan.FromBounds(span.End, lineEnd);
        if (candidate.RemovesOpeningBrace && text.ToString(suffix).Trim() == "{")
            suffix = new TextSpan(lineEnd, 0);
        if (prefixColumns + suffix.Length >= limit)
            return null;

        var builder = new StringBuilder();
        var token = root.FindToken(span.Start);
        while (true)
        {
            if (token.IsMissing || token.Parent is BlockSyntax || token.Span.End > span.End
                || text.Lines.IndexOf(token.SpanStart) != text.Lines.IndexOf(token.Span.End))
                return null;
            builder.Append(token.Text);
            if (prefixColumns + builder.Length + suffix.Length > limit)
                return null;
            if (token.Span.End == span.End)
                break;
            var next = token.GetNextToken(includeZeroWidth: true);
            if (next.RawKind == 0)
                return null;
            bool sameLine = text.Lines.IndexOf(token.Span.End) == text.Lines.IndexOf(next.SpanStart);
            if (!sameLine && (PreservesLeadingBreak(next)
                || PreservesListBreak(token, beforeToken: false) || PreservesListBreak(next, beforeToken: true)
                || PreservesWhenBreak(token) || PreservesConditionalBreak(token) || PreservesConditionalBreak(next)))
                return null;
            bool normalize = !sameLine || IsOperator(token) || IsOperator(next);
            if (normalize)
            {
                bool whitespace = token.TrailingTrivia.Concat(next.LeadingTrivia).All(t =>
                    t.IsKind(SyntaxKind.WhitespaceTrivia) || t.IsKind(SyntaxKind.EndOfLineTrivia));
                if (!sameLine && !whitespace)
                    return null;
                normalize = whitespace;
            }
            if (normalize)
            {
                followedBySpace ??= NormalizedSpaces();
                if (followedBySpace.Contains(token.SpanStart))
                    builder.Append(' ');
            }
            else
            {
                builder.Append(text.ToString(TextSpan.FromBounds(token.Span.End, next.SpanStart)));
            }
            token = next;
        }
        string joined = builder.ToString();
        return Columns(text.ToString(suffix), Columns(joined, prefixColumns)) <= limit ? joined : null;
    }

    private bool PreservesLeadingBreak(SyntaxToken token) => token.Kind() switch
    {
        SyntaxKind.DotToken => preserveLeading.HasFlag(LeadingBreaks.Dot),
        SyntaxKind.AmpersandAmpersandToken or SyntaxKind.BarBarToken => preserveLeading.HasFlag(LeadingBreaks.Bool),
        _ => false
    };

    private bool PreservesConditionalBreak(SyntaxToken token)
    {
        // The two operator tokens are the conditional's only direct token children.
        // Check both sides of each gap so either operator placement is preserved.
        if (token.Parent is not ConditionalExpressionSyntax conditional)
            return false;
        var lines = text.Lines;
        int condition = lines.IndexOf(conditional.Condition.SpanStart);
        int whenTrue = lines.IndexOf(conditional.WhenTrue.SpanStart);
        int whenFalse = lines.IndexOf(conditional.WhenFalse.SpanStart);
        return condition < whenTrue && whenTrue < whenFalse
            && condition == lines.IndexOf(conditional.Condition.Span.End)
            && whenTrue == lines.IndexOf(conditional.WhenTrue.Span.End)
            && whenFalse == lines.IndexOf(conditional.WhenFalse.Span.End);
    }

    private bool PreservesWhenBreak(SyntaxToken token)
    {
        for (var node = token.Parent; node is not null; node = node.Parent)
        {
            // Only a gap inside the clause belongs to its layout.
            if (token.Span.End == node.Span.End)
                continue;
            var condition = node switch
            {
                CatchFilterClauseSyntax filter => filter.FilterExpression,
                WhenClauseSyntax { Condition: ParenthesizedExpressionSyntax group } => group.Expression,
                WhenClauseSyntax guard => guard.Condition,
                _ => null
            };
            if (condition is not null && text.Lines.IndexOf(node.SpanStart) != text.Lines.IndexOf(condition.SpanStart))
                return true;
        }
        return false;
    }

    private bool PreservesListBreak(SyntaxToken token, bool beforeToken)
    {
        if (token.Kind() is not (SyntaxKind.OpenBraceToken or SyntaxKind.CommaToken)
            && !(beforeToken && token.IsKind(SyntaxKind.CloseBraceToken))
            && !((preserveArgumentLines || preserveParameterLines) && token.IsKind(beforeToken ? SyntaxKind.CloseParenToken : SyntaxKind.OpenParenToken))
            && !(preserveParameterLines && token.IsKind(beforeToken ? SyntaxKind.CloseBracketToken : SyntaxKind.OpenBracketToken)))
            return false;

        var owner = token.Parent;
        if (owner is null)
            return false;
        if (itemsOnSeparateLines.TryGetValue(owner, out bool separate))
            return separate;

        switch (owner)
        {
            case InitializerExpressionSyntax dictionary when ObjectInitializerRule.IsDictionaryInitializer(dictionary):
                separate = OnSeparateLines(dictionary.Expressions);
                break;
            case InitializerExpressionSyntax initializer when initializer.Kind() is SyntaxKind.ObjectInitializerExpression or SyntaxKind.WithInitializerExpression:
            case AnonymousObjectCreationExpressionSyntax:
                return true;
            case ArgumentListSyntax { Parent: InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
                or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax } call when preserveArgumentLines:
                separate = StartsBelowDelimiter(call.OpenParenToken, call.Arguments);
                break;
            case BaseParameterListSyntax list when preserveParameterLines:
                separate = StartsBelowDelimiter(list.GetFirstToken(), list.Parameters);
                break;
            case SwitchExpressionSyntax selection:
                separate = OnSeparateLines(selection.Arms);
                break;
            default:
                return false;
        }
        itemsOnSeparateLines.Add(owner, separate);
        return separate;
    }

    private bool StartsBelowDelimiter<T>(SyntaxToken delimiter, SeparatedSyntaxList<T> items) where T : SyntaxNode =>
        items.Count > 0 && text.Lines.IndexOf(delimiter.Span.End) < text.Lines.IndexOf(items[0].SpanStart) && OnSeparateLines(items);

    private bool OnSeparateLines<T>(SeparatedSyntaxList<T> members) where T : SyntaxNode
    {
        for (int i = 1; i < members.Count; i++)
            if (text.Lines.IndexOf(members[i - 1].Span.End) == text.Lines.IndexOf(members[i].SpanStart))
                return false;
        return members.Count > 0;
    }

    private static bool IsOperator(SyntaxToken token) => token.Parent switch
    {
        BinaryExpressionSyntax binary => token == binary.OperatorToken,
        AssignmentExpressionSyntax assignment => token == assignment.OperatorToken,
        ConditionalExpressionSyntax conditional => token == conditional.QuestionToken || token == conditional.ColonToken,
        _ => false
    };

    private HashSet<int> NormalizedSpaces()
    {
        // Roslyn distinguishes binary and unary operators, calls, generics and punctuation.
        // Read only its token separators; the source tokens and comments stay verbatim.
        var result = new HashSet<int>();
        var normalized = root.NormalizeWhitespace(indentation: "", eol: "\n");
        SyntaxToken previous = default;
        foreach (var (original, formatted) in root.DescendantTokens().Zip(normalized.DescendantTokens()))
        {
            if (formatted.LeadingTrivia.FullSpan.Length > 0 && previous.RawKind != 0)
                result.Add(previous.SpanStart);
            if (formatted.TrailingTrivia.FullSpan.Length > 0)
                result.Add(original.SpanStart);
            previous = original;
        }
        return result;
    }

    private SyntaxTree ApplyChecked(List<TextChange> changes, FormattingStatistics? statistics)
    {
        if (changes.Count == 0)
            return tree;
        var result = tree.WithChangedText(text.WithChanges(changes));
        if (tree.IsEquivalentTo(result))
        {
            statistics?.Add("expression joins", changes.Count);
            return result;
        }

        // Context-sensitive tokens (for example, raw interpolation delimiters) must
        // still parse identically. Keep independent edits if a join changes syntax.
        result = tree;
        foreach (var change in changes.AsEnumerable().Reverse())
        {
            var trial = result.WithChangedText(result.GetText().WithChanges(change));
            if (result.IsEquivalentTo(trial))
            {
                result = trial;
                statistics?.Add("expression joins");
            }
        }
        return result;
    }

    private static int Columns(string value, int column)
    {
        foreach (char c in value)
            column += c == '\t' ? 4 - column % 4 : 1;
        return column;
    }
}
