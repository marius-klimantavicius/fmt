using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class StatementSpacingRule
{
    public static SourceText BeforeVarGroups(SyntaxTree tree) =>
        Apply(tree, (previous, current) => IsVar(current) && !IsVar(previous));

    public static SourceText AroundControlsAndMembers(SyntaxTree tree)
    {
        var lines = tree.GetText().Lines;
        return Apply(tree, (previous, current) => previous switch
        {
            IfStatementSyntax => !(IsCompactIf(previous) && IsCompactIf(current)),
            DoStatementSyntax or WhileStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax or TryStatementSyntax => true,
            SwitchStatementSyntax or CheckedStatementSyntax or UnsafeStatementSyntax => true,
            LockStatementSyntax or FixedStatementSyntax or UsingStatementSyntax => HasBracedBody(previous),
            _ => false
        }, formatControlsAndMembers: true);

        bool IsCompactIf(StatementSyntax statement) =>
            statement is IfStatementSyntax { Else: null, Statement: not BlockSyntax }
            && lines.IndexOf(statement.Span.End) - lines.IndexOf(statement.SpanStart) <= 1;
    }

    private static bool HasBracedBody(StatementSyntax statement)
    {
        // Stacked using statements can share one block and end at the same closing brace.
        while (true)
        {
            switch (statement)
            {
                case UsingStatementSyntax resource:
                    statement = resource.Statement;
                    break;
                case LockStatementSyntax guard:
                    statement = guard.Statement;
                    break;
                case FixedStatementSyntax pin:
                    statement = pin.Statement;
                    break;
                default:
                    return statement is BlockSyntax;
            }
        }
    }

    private static SourceText Apply(SyntaxTree tree, Func<StatementSyntax, StatementSyntax, bool> needsSeparator, bool formatControlsAndMembers = false)
    {
        var root = tree.GetCompilationUnitRoot();
        var text = tree.GetText();
        var changes = new List<TextChange>();
        AddSeparators(root.Members.OfType<GlobalStatementSyntax>().Select(global => global.Statement));
        foreach (var node in root.DescendantNodes())
        {
            if (node is BlockSyntax block)
                AddSeparators(block.Statements);
            else if (node is SwitchSectionSyntax section)
                AddSeparators(section.Statements);
            else if (formatControlsAndMembers && node is SwitchStatementSyntax selection)
            {
                var lastMultiline = selection.Sections.LastOrDefault(section => section.Statements.Count > 0
                    && SpansLines(section.Statements[0].SpanStart, section.Statements[^1].Span.End));
                if (lastMultiline is not null)
                    for (int i = 1; i < selection.Sections.Count && selection.Sections[i - 1].SpanStart <= lastMultiline.SpanStart; i++)
                        AddSiblingSeparator(selection.Sections[i - 1], selection.Sections[i]);
            }
            else if (formatControlsAndMembers && node is TypeDeclarationSyntax type)
            {
                MemberDeclarationSyntax? previous = null;
                bool separatePrevious = false;
                foreach (var member in type.Members)
                {
                    bool separate = member switch
                    {
                        PropertyDeclarationSyntax => SpansLines(member.SpanStart, member.Span.End)
                            || member.DescendantTrivia().Any(IsComment),
                        MethodDeclarationSyntax when member.AttributeLists.Count > 0 => SpansLines(member.SpanStart, member.Span.End),
                        BaseTypeDeclarationSyntax or DelegateDeclarationSyntax => SpansLines(member.SpanStart, member.Span.End),
                        _ => false
                    };
                    if (previous is not null && (separatePrevious || separate
                        || (previous is FieldDeclarationSyntax) != (member is FieldDeclarationSyntax)
                        || (previous is PropertyDeclarationSyntax && member is BaseMethodDeclarationSyntax)))
                        AddSiblingSeparator(previous, member);
                    previous = member;
                    separatePrevious = separate;
                }
            }
        }
        return text.WithChanges(changes);

        void AddSeparators(IEnumerable<StatementSyntax> statements)
        {
            StatementSyntax? beforePrevious = null;
            StatementSyntax? previous = null;
            foreach (var current in statements)
            {
                bool separate = false;
                if (previous is not null && !previous.ContainsDiagnostics && !current.ContainsDiagnostics)
                {
                    var commentGap = formatControlsAndMembers ? BeforeLeadingComment(text, current) : null;
                    separate = commentGap.HasValue || needsSeparator(previous, current);
                    if (!separate && formatControlsAndMembers && current is TryStatementSyntax && beforePrevious is not null)
                    {
                        // A possible insertion here means there is no existing blank line
                        // between the two preceding siblings, so both belong to the group.
                        separate = Separator(text, beforePrevious, previous).HasValue;
                    }
                    if (separate && (commentGap ?? Separator(text, previous, current)) is { } change)
                        changes.Add(change);
                }
                // Account for separators scheduled in this pass as well as those in the source.
                beforePrevious = separate ? null : previous;
                previous = current;
            }
        }

        bool SpansLines(int start, int end) => text.Lines.IndexOf(start) != text.Lines.IndexOf(end);

        void AddSiblingSeparator(SyntaxNode previous, SyntaxNode next)
        {
            if (!previous.ContainsDiagnostics && !next.ContainsDiagnostics
                && ((next is MemberDeclarationSyntax ? BeforeLeadingComment(text, next) : null) ?? Separator(text, previous, next)) is { } change)
                changes.Add(change);
        }
    }

    private static bool IsVar(StatementSyntax statement) => statement switch
    {
        LocalDeclarationStatementSyntax local => local.Declaration.Type is RefTypeSyntax reference
            ? reference.Type.IsVar : local.Declaration.Type.IsVar,
        ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: DeclarationExpressionSyntax declaration } }
            => declaration.Type.IsVar,
        _ => false
    };

    private static TextChange? BeforeLeadingComment(SourceText text, SyntaxNode current)
    {
        SyntaxTrivia? firstComment = null;
        foreach (var trivia in current.GetLeadingTrivia())
        {
            if (trivia.IsDirective || trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                firstComment = null;
            else if (IsComment(trivia))
                firstComment ??= trivia;
        }
        if (firstComment is not { } comment)
            return null;

        var line = text.Lines.GetLineFromPosition(comment.FullSpan.Start);
        if (line.LineNumber == 0 || !string.IsNullOrWhiteSpace(text.ToString(TextSpan.FromBounds(line.Start, comment.FullSpan.Start))))
            return null;
        var precedingLine = text.Lines[line.LineNumber - 1];
        if (string.IsNullOrWhiteSpace(precedingLine.ToString()))
            return null;
        return new(new TextSpan(line.Start, 0), LineBreak(text, precedingLine));
    }

    private static bool IsComment(SyntaxTrivia trivia) => trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
        or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia;

    private static TextChange? Separator(SourceText text, SyntaxNode previous, SyntaxNode current)
    {
        // Keep trailing comments with the previous statement and leading comments with the next statement.
        // Treat directives as boundaries so an insertion never lands in disabled source.
        int? insertAt = null;
        bool atLineStart = false;
        foreach (var trivia in previous.GetTrailingTrivia().Concat(current.GetLeadingTrivia()))
        {
            if (trivia.IsKind(SyntaxKind.WhitespaceTrivia))
                continue;
            if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                if (atLineStart)
                    return null;
                insertAt ??= trivia.Span.End;
                atLineStart = true;
            }
            else
            {
                atLineStart = false;
                if (trivia.IsDirective || trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                {
                    var end = trivia.FullSpan.End;
                    atLineStart = text.Lines.GetLineFromPosition(end).Start == end;
                    insertAt = atLineStart ? end : null;
                }
            }
        }

        if (insertAt is int position)
        {
            var previousLine = text.Lines.GetLineFromPosition(position - 1);
            return new(new TextSpan(position, 0), LineBreak(text, previousLine));
        }

        // Both statements share a line. Replace just the horizontal separator before the
        // next statement, keeping any intervening comment and the enclosing indentation.
        var line = text.Lines.GetLineFromPosition(current.SpanStart);
        var indentLine = text.Lines.GetLineFromPosition(previous.SpanStart);
        int indentEnd = indentLine.Start;
        while (indentEnd < previous.SpanStart && text[indentEnd] is ' ' or '\t')
            indentEnd++;
        int start = current.SpanStart;
        while (start > line.Start && text[start - 1] is ' ' or '\t')
            start--;
        var newline = LineBreak(text, line);
        var indent = text.ToString(TextSpan.FromBounds(indentLine.Start, indentEnd));
        return new(TextSpan.FromBounds(start, current.SpanStart), newline + newline + indent);
    }

    internal static string LineBreak(SourceText text, TextLine line)
    {
        if (line.End == line.EndIncludingLineBreak && line.LineNumber > 0)
            line = text.Lines[line.LineNumber - 1];
        return line.End == line.EndIncludingLineBreak ? "\n" : text.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
    }
}
