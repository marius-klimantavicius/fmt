using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal sealed class BracingRule(SyntaxTree tree)
{
    private readonly SourceText text = tree.GetText();
    private readonly Dictionary<int, Gap> gaps = [];
    private readonly List<TextChange> removals = [];

    private sealed record Branch(SyntaxToken HeaderStart, SyntaxToken HeaderEnd, StatementSyntax Body);

    public static SourceText RemoveEligibleBraces(SyntaxTree tree, FormattingStatistics? statistics)
    {
        var rule = new BracingRule(tree);
        rule.Process(remove: true);
        statistics?.Add("brace pairs removed", rule.removals.Count / 2);
        return rule.text.WithChanges(rule.removals);
    }

    public static SourceText FormatLayout(SyntaxTree tree, bool separateOnly = false)
    {
        var rule = new BracingRule(tree);
        rule.Process(remove: false, separateOnly: separateOnly);
        return rule.text.WithChanges(rule.gaps.Values.Select(rule.RenderGap)
            .Where(change => rule.text.ToString(change.Span) != change.NewText));
    }

    private IEnumerable<StatementSyntax> Statements() =>
        tree.GetRoot().DescendantNodes().OfType<StatementSyntax>().Where(statement => !statement.ContainsDiagnostics);

    private static List<Branch>? GetBranches(StatementSyntax statement)
    {
        var branches = new List<Branch>();
        switch (statement)
        {
            case IfStatementSyntax conditional when conditional.Parent is not ElseClauseSyntax:
                var start = conditional.IfKeyword;
                while (true)
                {
                    branches.Add(new(start, conditional.CloseParenToken, conditional.Statement));
                    if (conditional.Else is not { } alternative)
                        break;
                    start = alternative.ElseKeyword;
                    if (alternative.Statement is not IfStatementSyntax next)
                    {
                        branches.Add(new(start, start, alternative.Statement));
                        break;
                    }
                    conditional = next;
                }
                break;
            case ForStatementSyntax loop:
                branches.Add(new(loop.ForKeyword, loop.CloseParenToken, loop.Statement));
                break;
            case CommonForEachStatementSyntax loop:
                branches.Add(new(loop.GetFirstToken(), loop.CloseParenToken, loop.Statement));
                break;
            case WhileStatementSyntax loop:
                branches.Add(new(loop.WhileKeyword, loop.CloseParenToken, loop.Statement));
                break;
            case DoStatementSyntax loop:
                branches.Add(new(loop.DoKeyword, loop.DoKeyword, loop.Statement));
                break;
            default:
                return null;
        }
        return branches;
    }

    private bool IsEligible(StatementSyntax statement, List<Branch> branches) =>
        branches.All(IsSingleLineBranch) && (statement is not DoStatementSyntax tail
            || SameLine(tail.WhileKeyword.SpanStart, tail.SemicolonToken.Span.End));

    // These are the complete physical headers and statements that can benefit from the
    // wider line limit. Check eligibility again after projecting the joins for the whole chain.
    public static IEnumerable<ExpressionLine> ExpressionLines(SyntaxTree tree, bool? remove = null, bool requireEligible = false)
    {
        var rule = new BracingRule(tree);
        foreach (var owner in rule.Statements())
        {
            if (GetBranches(owner) is not { } branches)
                continue;
            if (requireEligible && !rule.IsEligible(owner, branches))
                continue;
            foreach (var branch in branches)
            {
                var body = branch.Body;
                string? indent = null;
                if (remove.HasValue && body is BlockSyntax block)
                {
                    if (!remove.Value || block.Statements.Count != 1 || !CanRemoveBlock(branch, block))
                        continue;
                    body = block.Statements[0];
                    if (HasCleanOpening(branch, block))
                        indent = rule.IndentAfterRemoval(branch, block);
                }
                if (remove.HasValue && !CanBeUnbracedStatement(body))
                    continue;
                yield return new(TextSpan.FromBounds(branch.HeaderStart.SpanStart, branch.HeaderEnd.Span.End),
                    RemovesOpeningBrace: remove == true && branch.Body is BlockSyntax);
                if (remove.HasValue)
                    yield return new(body.Span, indent);
                if (owner is DoStatementSyntax loop)
                    yield return new(TextSpan.FromBounds(loop.WhileKeyword.SpanStart, loop.SemicolonToken.Span.End));
            }
        }
    }

    private void Process(bool remove, bool separateOnly = false)
    {
        foreach (var statement in Statements())
        {
            if (statement is TryStatementSyntax guarded)
            {
                if (!remove)
                    LayoutTry(guarded);
                continue;
            }
            if (GetBranches(statement) is not { } branches)
                continue;
            bool eligible = separateOnly || IsEligible(statement, branches);
            foreach (var branch in branches)
            {
                if (remove)
                {
                    if (eligible && branch.Body is BlockSyntax block)
                        RemoveBlock(branch, block);
                }
                else
                {
                    Layout(branch, eligible, statement);
                }
            }
        }
    }

    private bool IsSingleLineBranch(Branch branch)
    {
        if (!SameLine(branch.HeaderStart.SpanStart, branch.HeaderEnd.Span.End))
            return false;

        var body = branch.Body;
        if (body is BlockSyntax block)
        {
            if (block.Statements.Count != 1)
                return false;
            body = block.Statements[0];
            // Comments on their own lines inside a block are part of its body.
            if (block.DescendantTrivia(TextSpan.FromBounds(block.OpenBraceToken.Span.End, block.CloseBraceToken.SpanStart))
                .Any(t => !IsSpacing(t) && (!SameLine(t.SpanStart, body.SpanStart) || !SameLine(t.Span.End, body.Span.End))))
                return false;
        }
        else if (branch.HeaderEnd.TrailingTrivia.Concat(body.GetLeadingTrivia()).Any(t =>
            !IsSpacing(t) && !t.IsDirective && (!SameLine(t.SpanStart, t.Span.End) ||
                (!SameLine(t.SpanStart, branch.HeaderEnd.Span.End) && !SameLine(t.SpanStart, body.SpanStart)))))
        {
            return false;
        }

        return CanBeUnbracedStatement(body) && SameLine(body.SpanStart, body.Span.End);
    }

    // These statements cannot lose their scope, or will themselves occupy multiple lines.
    private static bool CanBeUnbracedStatement(StatementSyntax body) =>
        body is not (LocalDeclarationStatementSyntax or LocalFunctionStatementSyntax or LabeledStatementSyntax
            or IfStatementSyntax or WhileStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax
            or DoStatementSyntax or TryStatementSyntax or BlockSyntax);

    private static bool CanRemoveBlock(Branch branch, BlockSyntax block)
    {
        var body = block.Statements[0];
        return !block.ContainsDirectives && !UnsafeBoundary(branch.HeaderEnd, block.OpenBraceToken)
            && !(block.CloseBraceToken.GetNextToken().IsKind(SyntaxKind.ElseKeyword)
                && body.DescendantNodesAndSelf().OfType<IfStatementSyntax>().Any(i => i.Else is null && i.Span.End == body.Span.End));
    }

    private void RemoveBlock(Branch branch, BlockSyntax block)
    {
        if (!CanRemoveBlock(branch, block))
            return;
        var body = block.Statements[0];
        var before = TextSpan.FromBounds(branch.HeaderEnd.Span.End, body.SpanStart);
        if (HasCleanOpening(branch, block))
        {
            var indent = IndentAfterRemoval(branch, block);
            removals.Add(new(before, NewLineAt(branch.HeaderStart.SpanStart) + indent));
        }
        else
        {
            removals.Add(RemoveBraceToken(block.OpenBraceToken, branch.HeaderStart));
        }

        var end = block.CloseBraceToken;
        if (body.GetTrailingTrivia().Concat(end.LeadingTrivia).All(IsSpacing))
            removals.Add(new(TextSpan.FromBounds(body.Span.End, end.Span.End), ""));
        else
            removals.Add(RemoveBraceToken(end, branch.HeaderStart));
    }

    private static bool HasCleanOpening(Branch branch, BlockSyntax block) =>
        branch.HeaderEnd.TrailingTrivia.Concat(block.OpenBraceToken.LeadingTrivia)
            .Concat(block.OpenBraceToken.TrailingTrivia).Concat(block.Statements[0].GetLeadingTrivia()).All(IsSpacing);

    private string IndentAfterRemoval(Branch branch, BlockSyntax block)
    {
        var bodyStart = block.Statements[0].SpanStart;
        var existing = LineIndent(bodyStart);
        var parentIndent = ControlIndent(branch.HeaderStart);
        return !SameLine(block.OpenBraceToken.Span.End, bodyStart)
            && existing.StartsWith(parentIndent, StringComparison.Ordinal) && existing.Length > parentIndent.Length
            ? existing : parentIndent + IndentUnit(branch.HeaderStart);
    }

    private TextChange RemoveBraceToken(SyntaxToken brace, SyntaxToken header)
    {
        var line = text.Lines.GetLineFromPosition(brace.SpanStart);
        if (LineIndent(brace.SpanStart).Length != brace.SpanStart - line.Start)
            return new(brace.Span, "");

        int stop = brace.Span.End;
        while (stop < line.End && text[stop] is ' ' or '\t')
            stop++;
        if (stop == line.End)
            return new(line.SpanIncludingLineBreak, "");

        // When the brace shares its line with else or a comment, keep that line in place.
        return new(TextSpan.FromBounds(line.Start, stop), ControlIndent(header));
    }

    private void Layout(Branch branch, bool eligible, StatementSyntax owner)
    {
        var body = branch.Body;
        var indent = ControlIndent(owner.GetFirstToken());
        var childIndent = indent + IndentUnit(owner.GetFirstToken());
        if (body is BlockSyntax block)
        {
            if (block.Statements.Count == 1)
            {
                Separate(block.OpenBraceToken, block.Statements[0].GetFirstToken(), childIndent);
                Separate(block.Statements[0].GetLastToken(), block.CloseBraceToken, indent);
            }
            return;
        }

        var first = body.GetFirstToken();
        var last = body.GetLastToken();
        var next = last.GetNextToken(includeZeroWidth: true);
        if (UnsafeBoundary(branch.HeaderEnd, first) || next.RawKind == 0)
            return;

        if (!eligible)
        {
            if (body.ContainsDirectives)
                return;
            GetGap(branch.HeaderEnd, first).OpenIndent = indent;
            // Outer statements are visited first. Shared closing braces go inside out.
            GetGap(last, next).CloseIndents.Insert(0, indent);
        }
        Separate(branch.HeaderEnd, first, childIndent);
        if (!next.IsKind(SyntaxKind.EndOfFileToken))
        {
            string nextIndent = next.IsKind(SyntaxKind.CloseBraceToken) && next.Parent is { } parent
                ? LineIndent(parent.GetFirstToken().SpanStart)
                : indent;
            Separate(last, next, nextIndent);
        }
    }

    private void LayoutTry(TryStatementSyntax statement)
    {
        var keyword = statement.TryKeyword;
        var indent = ControlIndent(keyword);
        if (statement.Parent is BlockSyntax parent && SameLine(parent.OpenBraceToken.SpanStart, keyword.SpanStart)
            && !gaps.ContainsKey(keyword.SpanStart))
            indent = LineIndent(parent.OpenBraceToken.SpanStart) + IndentUnit(keyword);
        var previous = keyword.GetPreviousToken();
        if (previous.RawKind != 0)
            Separate(previous, keyword, indent);

        var childIndent = indent + IndentUnit(keyword);
        LayoutBlock(statement.Block);
        var close = statement.Block.CloseBraceToken;
        foreach (var handler in statement.Catches)
        {
            Separate(close, handler.CatchKeyword, indent);
            LayoutBlock(handler.Block);
            close = handler.Block.CloseBraceToken;
        }
        if (statement.Finally is { } cleanup)
        {
            Separate(close, cleanup.FinallyKeyword, indent);
            LayoutBlock(cleanup.Block);
            close = cleanup.Block.CloseBraceToken;
        }

        var next = close.GetNextToken();
        if (next.RawKind != 0 && !next.IsKind(SyntaxKind.EndOfFileToken))
            Separate(close, next, next.IsKind(SyntaxKind.CloseBraceToken) ? LineIndent(next.Parent!.SpanStart) : indent);

        void LayoutBlock(BlockSyntax block)
        {
            var open = block.OpenBraceToken;
            Separate(open.GetPreviousToken(), open, indent);
            var left = open;
            foreach (var bodyStatement in block.Statements)
            {
                Separate(left, bodyStatement.GetFirstToken(), childIndent);
                left = bodyStatement.GetLastToken();
            }
            Separate(left, block.CloseBraceToken, indent);

            // An inline comment after the opening brace belongs inside the clause body.
            var comment = open.TrailingTrivia.FirstOrDefault(t => !t.IsKind(SyntaxKind.WhitespaceTrivia));
            if (comment.IsKind(SyntaxKind.SingleLineCommentTrivia) || comment.IsKind(SyntaxKind.MultiLineCommentTrivia))
                GetGap(open, open.GetNextToken()).BodyCommentIndent = childIndent;
        }
    }

    private static bool UnsafeBoundary(SyntaxToken left, SyntaxToken right) =>
        left.TrailingTrivia.Concat(right.LeadingTrivia).Any(t => t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia));

    private static bool IsSpacing(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.WhitespaceTrivia) || trivia.IsKind(SyntaxKind.EndOfLineTrivia);

    private bool SameLine(int start, int end) =>
        text.Lines.IndexOf(start) == text.Lines.IndexOf(end);

    private string NewLineAt(int position)
    {
        var line = text.Lines.GetLineFromPosition(position);
        if (line.End == line.EndIncludingLineBreak && line.LineNumber > 0)
            line = text.Lines[line.LineNumber - 1];
        return line.End == line.EndIncludingLineBreak ? "\n" : text.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
    }

    private string LineIndent(int position)
    {
        var start = text.Lines.GetLineFromPosition(position).Start;
        int end = start;
        while (end < position && text[end] is ' ' or '\t')
            end++;
        return text.ToString(TextSpan.FromBounds(start, end));
    }

    private string IndentUnit(SyntaxToken token)
    {
        var indent = LineIndent(token.SpanStart);
        foreach (var ancestor in token.Parent!.Ancestors())
        {
            var outer = LineIndent(ancestor.SpanStart);
            if (indent.Length > outer.Length && indent.StartsWith(outer, StringComparison.Ordinal))
                return indent[outer.Length..];
        }
        return indent.Contains('\t') ? "\t" : "    ";
    }

    private string ControlIndent(SyntaxToken token)
    {
        if (gaps.TryGetValue(token.SpanStart, out var gap) && gap.NextIndent is { } planned
            && SameLine(gap.Left.Span.End, token.SpanStart))
            return planned;

        var statement = token.Parent is ElseClauseSyntax clause ? clause.Parent : token.Parent;
        if (statement?.Parent is ElseClauseSyntax alternative)
        {
            if (statement is IfStatementSyntax)
                return ControlIndent(alternative.ElseKeyword);
            if (SameLine(alternative.ElseKeyword.SpanStart, token.SpanStart))
                return ControlIndent(alternative.ElseKeyword) + IndentUnit(token);
        }
        if (statement?.Parent is BlockSyntax { Statements.Count: 1 } block
            && block.Parent is IfStatementSyntax or ElseClauseSyntax or ForStatementSyntax or CommonForEachStatementSyntax
                or WhileStatementSyntax or DoStatementSyntax
            && SameLine(block.OpenBraceToken.SpanStart, token.SpanStart))
            return ControlIndent(block.Parent.GetFirstToken()) + IndentUnit(token);
        if (statement?.Parent is StatementSyntax parent and not BlockSyntax
            && SameLine(token.GetPreviousToken().Span.End, token.SpanStart))
            return ControlIndent(parent.GetFirstToken()) + IndentUnit(token);
        return LineIndent(token.SpanStart);
    }

    private sealed class Gap(SyntaxToken left, SyntaxToken right)
    {
        public SyntaxToken Left { get; } = left;
        public SyntaxToken Right { get; } = right;
        public List<string> CloseIndents { get; } = [];
        public string? OpenIndent { get; set; }
        public string? NextIndent { get; set; }
        public string? BodyCommentIndent { get; set; }
    }

    private Gap GetGap(SyntaxToken left, SyntaxToken right)
    {
        if (!gaps.TryGetValue(right.SpanStart, out var gap))
            gaps.Add(right.SpanStart, gap = new(left, right));
        return gap;
    }

    private void Separate(SyntaxToken left, SyntaxToken right, string indent)
    {
        if (!UnsafeBoundary(left, right) && (!left.TrailingTrivia.Concat(right.LeadingTrivia)
            .Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia)) || gaps.ContainsKey(right.SpanStart)))
            GetGap(left, right).NextIndent ??= indent;
    }

    private TextChange RenderGap(Gap gap)
    {
        var span = TextSpan.FromBounds(gap.Left.Span.End, gap.Right.SpanStart);
        var newline = NewLineAt(span.Start);
        var trivia = gap.Left.TrailingTrivia.Concat(gap.Right.LeadingTrivia).ToArray();
        int split = Array.FindIndex(trivia, t => t.IsKind(SyntaxKind.EndOfLineTrivia));
        int headEnd = split < 0 ? span.End : trivia[split].SpanStart;
        int last = split < 0 ? trivia.Length - 1 : split - 1;
        while (last >= 0 && trivia[last].IsKind(SyntaxKind.WhitespaceTrivia))
            last--;
        var head = text.ToString(TextSpan.FromBounds(span.Start, last < 0 ? span.Start : trivia[last].Span.End));
        if (gap.BodyCommentIndent is { } commentIndent)
            head = newline + commentIndent + head.TrimStart(' ', '\t');
        var tail = text.ToString(TextSpan.FromBounds(headEnd, span.End));
        foreach (var indent in gap.CloseIndents)
            head += newline + indent + "}";
        if (gap.OpenIndent is { } open)
            head += newline + open + "{";
        if (tail.Length == 0 && gap.NextIndent is { } next)
            tail = newline + next;
        return new(span, head + tail);
    }
}
