using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Formatter;

public enum MemberOrdering
{
    None, All, Properties
}

internal static class MemberOrderingRule
{
    // Entry order from the SMB CSharpFileLayoutPatterns setting.
    private enum Group
    {
        Delegate, Constant, StaticReadonlyField, PrivateField, InternalOrPublicField,
        PrivateProperty, InternalOrPublicProperty, Constructor, Finalizer, Dispose, PublicMethod, InternalMethod,
        PrivateMethod, Other, NestedType
    }

    public static SyntaxTree Apply(SyntaxTree tree, HashSet<string>? fixedTypes, MemberOrdering ordering, FormattingStatistics? statistics,
        Func<SyntaxTree, IReadOnlyList<SemanticModel>>? getModels)
    {
        var root = tree.GetCompilationUnitRoot();
        fixedTypes ??= FixedOrderTypes.Collect([root]);
        bool CanOrder(TypeDeclarationSyntax type) => type.Members.Count > 1 && !type.ContainsDiagnostics
            && (ordering == MemberOrdering.Properties || !type.IsKind(SyntaxKind.RecordStructDeclaration))
            && (fixedTypes.Count == 0 || !fixedTypes.Contains(FixedOrderTypes.Name(type)));
        IReadOnlyList<SemanticModel>? models = null;
        var ordered = root.ReplaceNodes(FixedOrderTypes.ClassesAndRecords(root).Where(CanOrder), (original, rewritten) =>
        {
            // Nested types may have already been rewritten. Bind the original declarations.
            var constants = new HashSet<MemberDeclarationSyntax>();
            for (int i = 0; i < original.Members.Count; i++)
            {
                if (original.Members[i] is not PropertyDeclarationSyntax property || !ReturnsArrayInitializer(property))
                    continue;
                models ??= getModels?.Invoke(tree) ?? [StyleCleanupRule.StandaloneModel(tree)];
                if (IsReadOnlySpan(property.Type, models))
                    constants.Add(rewritten.Members[i]);
            }
            return OrderMembers(rewritten, ordering, statistics, constants);
        });
        return ordered == root ? tree : tree.WithChangedText(ordered.GetText(tree.Encoding));
    }

    private static bool ReturnsArrayInitializer(PropertyDeclarationSyntax property)
    {
        if (!property.Modifiers.Any(SyntaxKind.StaticKeyword))
            return false;
        ExpressionSyntax? value = property.ExpressionBody?.Expression;
        if (property.AccessorList?.Accessors is [{ RawKind: (int)SyntaxKind.GetAccessorDeclaration } getter])
        {
            value = getter.ExpressionBody?.Expression;
            if (getter.Body?.Statements is [ReturnStatementSyntax statement])
                value = statement.Expression;
        }
        while (value is ParenthesizedExpressionSyntax parentheses)
            value = parentheses.Expression;
        return value is CollectionExpressionSyntax or ImplicitArrayCreationExpressionSyntax or ArrayCreationExpressionSyntax { Initializer: not null };
    }

    private static bool IsReadOnlySpan(TypeSyntax type, IReadOnlyList<SemanticModel> models)
    {
        bool active = false;
        foreach (var model in models)
        {
            var root = model.SyntaxTree.GetRoot();
            if (root.FindTrivia(type.SpanStart).IsKind(SyntaxKind.DisabledTextTrivia))
                continue;
            if (root.FindNode(type.Span, getInnermostNodeForTie: true) is not TypeSyntax candidate || candidate.Span != type.Span
                || model.GetTypeInfo(candidate).Type is not INamedTypeSymbol { Name: "ReadOnlySpan", Arity: 1 } symbol
                || !SymbolEqualityComparer.Default.Equals(symbol.OriginalDefinition, model.Compilation.GetTypeByMetadataName("System.ReadOnlySpan`1")))
                return false;
            active = true;
        }
        return active;
    }

    private static TypeDeclarationSyntax OrderMembers(TypeDeclarationSyntax type, MemberOrdering ordering, FormattingStatistics? statistics, HashSet<MemberDeclarationSyntax> constants)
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
                var ordered = ordering == MemberOrdering.Properties ? OrderProperties(run, constants) : OrderRun(run, constants);
                if (!ordered.SequenceEqual(run))
                {
                    bool keepGaps = run.Any(member => member is PropertyDeclarationSyntax);
                    for (int i = 0; i < run.Length; i++)
                    {
                        // A gap belongs to the following declaration. Its first newline
                        // usually lives on the preceding token, even when that token stays behind.
                        var leading = keepGaps && i > 0 ? ordered[i].GetLeadingTrivia() : run[i].GetLeadingTrivia();
                        var trailing = keepGaps && i + 1 < run.Length
                            ? ordered[i + 1].GetFirstToken().GetPreviousToken().TrailingTrivia : run[i].GetTrailingTrivia();
                        members[start + i] = MoveToSlot(ordered[i], leading, trailing);
                    }
                    changed = true;
                }
            }
            start = end + 1;
        }
        if (changed)
            statistics?.Add("types with members reordered");
        return changed ? type.WithMembers(SyntaxFactory.List(members)) : type;
    }

    private static MemberDeclarationSyntax[] OrderProperties(MemberDeclarationSyntax[] members, HashSet<MemberDeclarationSyntax> constants)
    {
        if (!members.Any(member => member is PropertyDeclarationSyntax && !constants.Contains(member)))
            return members;
        int anchor = Array.FindIndex(members, member => member is BaseMethodDeclarationSyntax);
        if (anchor < 0)
        {
            int lastField = Array.FindLastIndex(members, member => member is FieldDeclarationSyntax || constants.Contains(member));
            if (lastField < 0)
                return members;
            anchor = lastField + 1;
        }

        // Gather properties toward the same gap from both sides, keeping their source order.
        return [.. PropertiesLast(members.Take(anchor), constants), .. PropertiesLast(members.Skip(anchor).Reverse(), constants).Reverse()];
    }

    private static IEnumerable<MemberDeclarationSyntax> PropertiesLast(IEnumerable<MemberDeclarationSyntax> members, HashSet<MemberDeclarationSyntax> constants)
    {
        var properties = new List<PropertyDeclarationSyntax>();
        int emitted = 0, staticInitializersEnd = 0, instanceInitializersEnd = 0;
        foreach (var member in members)
        {
            if (member is PropertyDeclarationSyntax property && !constants.Contains(property))
            {
                properties.Add(property);
                if (property.Initializer is not null)
                {
                    if (property.Modifiers.Any(SyntaxKind.StaticKeyword))
                        staticInitializersEnd = properties.Count;
                    else
                        instanceInitializersEnd = properties.Count;
                }
                continue;
            }

            if (HasInitializer(member))
            {
                // Emit only the pending properties required to preserve initializer evaluation order.
                int end = member.Modifiers.Any(SyntaxKind.StaticKeyword) ? staticInitializersEnd : instanceInitializersEnd;
                while (emitted < end)
                    yield return properties[emitted++];
            }
            yield return member;
        }
        while (emitted < properties.Count)
            yield return properties[emitted++];
    }

    private static MemberDeclarationSyntax[] OrderRun(MemberDeclarationSyntax[] members, HashSet<MemberDeclarationSyntax> constants)
    {
        // Delay a group only as far as needed to keep initializer evaluation and
        // declarations within the same group in their original relative order.
        var groupFloors = new Group[(int)Group.NestedType + 1];
        Group staticFloor = default, instanceFloor = default;
        var ranks = new Group[members.Length];
        for (int i = 0; i < members.Length; i++)
        {
            var member = members[i];
            var group = constants.Contains(member) ? Group.Constant : Classify(member);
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
        if (member is DestructorDeclarationSyntax)
            return Group.Finalizer;
        if (member is MethodDeclarationSyntax { TypeParameterList: null } method && !modifiers.Any(SyntaxKind.StaticKeyword)
            && method.Identifier.ValueText is "Dispose" or "DisposeCore" or "DisposeAsync" or "DisposeAsyncCore")
            return Group.Dispose;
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

    private static MemberDeclarationSyntax MoveToSlot(MemberDeclarationSyntax member, SyntaxTriviaList leadingSlot, SyntaxTriviaList trailingSlot)
    {
        // Replace only the outer whitespace. Comments and attributes travel with
        // the declaration, and a trailing line comment must keep its newline.
        var leading = leadingSlot.TakeWhile(IsSpace).Concat(member.GetLeadingTrivia().SkipWhile(IsSpace));
        var trailing = member.GetTrailingTrivia();
        int count = trailing.Count;
        while (count > 0 && IsSpace(trailing[count - 1]))
            count--;
        var separator = trailingSlot.Reverse().TakeWhile(IsSpace).Reverse().ToArray();
        if (count > 0 && trailing[count - 1].IsKind(SyntaxKind.SingleLineCommentTrivia)
            && !separator.Any(trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia)))
            separator = trailing.Skip(count).ToArray();
        return member.WithLeadingTrivia(leading).WithTrailingTrivia(trailing.Take(count).Concat(separator));
    }

    private static bool IsSpace(SyntaxTrivia trivia) =>
        trivia.Kind() is SyntaxKind.WhitespaceTrivia or SyntaxKind.EndOfLineTrivia;
}
