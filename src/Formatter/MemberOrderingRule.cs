using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Formatter;

internal static class MemberOrderingRule
{
    // Entry order from the SMB CSharpFileLayoutPatterns setting.
    private enum Group
    {
        Delegate, Constant, StaticReadonlyField, PrivateField, InternalOrPublicField,
        PrivateProperty, InternalOrPublicProperty, Constructor, PublicMethod, InternalMethod,
        PrivateMethod, Other, NestedType
    }

    public static SyntaxTree Apply(SyntaxTree tree, HashSet<string>? fixedTypes)
    {
        var root = tree.GetCompilationUnitRoot();
        fixedTypes ??= FixedOrderTypes.Collect([root]);
        var classes = FixedOrderTypes.Classes(root).Where(type => type.Members.Count > 1 && !type.ContainsDiagnostics
            && (fixedTypes.Count == 0 || !fixedTypes.Contains(FixedOrderTypes.Name(type))));
        var ordered = root.ReplaceNodes(classes, (_, rewritten) => OrderMembers(rewritten));
        return ordered == root ? tree : tree.WithChangedText(ordered.GetText(tree.Encoding));
    }

    private static TypeDeclarationSyntax OrderMembers(TypeDeclarationSyntax type)
    {
        var members = type.Members.ToArray();
        bool changed = false;
        int start = 0;
        for (int end = 0; end <= members.Length; end++)
        {
            if (end < members.Length && !members[end].ContainsDirectives)
                continue;

            if (end - start > 1)
            {
                var run = members[start..end];
                var ordered = OrderRun(run);
                for (int i = 0; i < run.Length; i++)
                {
                    if (ordered[i] == run[i])
                        continue;
                    members[start + i] = MoveToSlot(ordered[i], run[i]);
                    changed = true;
                }
            }
            start = end + 1;
        }
        return changed ? type.WithMembers(SyntaxFactory.List(members)) : type;
    }

    private static MemberDeclarationSyntax[] OrderRun(MemberDeclarationSyntax[] members)
    {
        // Delay a group only as far as needed to keep initializer evaluation and
        // declarations within the same group in their original relative order.
        var groupFloors = new Group[(int)Group.NestedType + 1];
        Group staticFloor = default, instanceFloor = default;
        var ranks = new Group[members.Length];
        for (int i = 0; i < members.Length; i++)
        {
            var member = members[i];
            var group = Classify(member);
            var rank = group > groupFloors[(int)group] ? group : groupFloors[(int)group];
            if (HasInitializer(member))
            {
                ref var floor = ref (member.Modifiers.Any(SyntaxKind.StaticKeyword) ? ref staticFloor : ref instanceFloor);
                if (rank < floor)
                    rank = floor;
                floor = rank;
            }
            groupFloors[(int)group] = ranks[i] = rank;
        }
        return Enumerable.Range(0, members.Length).OrderBy(i => ranks[i]).Select(i => members[i]).ToArray();
    }

    private static bool HasInitializer(MemberDeclarationSyntax member) => member switch
    {
        BaseFieldDeclarationSyntax field => !field.Modifiers.Any(SyntaxKind.ConstKeyword)
            && field.Declaration.Variables.Any(variable => variable.Initializer is not null),
        PropertyDeclarationSyntax property => property.Initializer is not null,
        _ => false
    };

    private static Group Classify(MemberDeclarationSyntax member)
    {
        var modifiers = member.Modifiers;
        if (member is DelegateDeclarationSyntax)
            return Group.Delegate;
        if (member is BaseTypeDeclarationSyntax)
            return Group.NestedType;
        if (member is ConstructorDeclarationSyntax)
            return Group.Constructor;
        if (member is FieldDeclarationSyntax && modifiers.Any(SyntaxKind.ConstKeyword))
            return Group.Constant;
        if (member is FieldDeclarationSyntax && modifiers.Any(SyntaxKind.StaticKeyword) && modifiers.Any(SyntaxKind.ReadOnlyKeyword))
            return Group.StaticReadonlyField;
        if (modifiers.Any(SyntaxKind.ProtectedKeyword))
            return Group.Other;

        bool isPublic = modifiers.Any(SyntaxKind.PublicKeyword);
        bool isInternal = modifiers.Any(SyntaxKind.InternalKeyword);
        return member switch
        {
            FieldDeclarationSyntax => isPublic || isInternal ? Group.InternalOrPublicField : Group.PrivateField,
            PropertyDeclarationSyntax => isPublic || isInternal ? Group.InternalOrPublicProperty : Group.PrivateProperty,
            MethodDeclarationSyntax when isPublic => Group.PublicMethod,
            MethodDeclarationSyntax when isInternal => Group.InternalMethod,
            MethodDeclarationSyntax => Group.PrivateMethod,
            _ => Group.Other
        };
    }

    private static MemberDeclarationSyntax MoveToSlot(MemberDeclarationSyntax member, MemberDeclarationSyntax slot)
    {
        // Keep whitespace in the destination, but move documentation, comments and
        // attributes with their declaration. A moved line comment still needs its newline.
        var leading = slot.GetLeadingTrivia().TakeWhile(IsSpace).Concat(member.GetLeadingTrivia().SkipWhile(IsSpace));
        var trailing = member.GetTrailingTrivia();
        int count = trailing.Count;
        while (count > 0 && IsSpace(trailing[count - 1]))
            count--;
        var separator = slot.GetTrailingTrivia().Reverse().TakeWhile(IsSpace).Reverse().ToArray();
        if (count > 0 && trailing[count - 1].IsKind(SyntaxKind.SingleLineCommentTrivia)
            && !separator.Any(trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia)))
            separator = trailing.Skip(count).ToArray();
        return member.WithLeadingTrivia(leading).WithTrailingTrivia(trailing.Take(count).Concat(separator));
    }

    private static bool IsSpace(SyntaxTrivia trivia) =>
        trivia.Kind() is SyntaxKind.WhitespaceTrivia or SyntaxKind.EndOfLineTrivia;
}
