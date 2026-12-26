using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class FixedOrderTypes
{
    // An attribute on one partial declaration protects every part. A global using
    // alias can also come from a different file, so collect both before sorting.
    public static HashSet<string> Collect(IEnumerable<CompilationUnitSyntax> files)
    {
        var fixedTypes = new HashSet<string>();
        var globalAliases = new Dictionary<string, string>();
        var candidates = new List<(string Type, string Attribute)>();
        foreach (var file in files)
        {
            foreach (var directive in file.Usings)
            {
                if (directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && directive.Alias is { } alias && directive.Name is { } name)
                    globalAliases[alias.Name.Identifier.ValueText] = NameText(name);
            }
            foreach (var type in ClassesAndRecords(file))
            {
                if (HasConditionalHeader(type))
                    fixedTypes.Add(Name(type));
                foreach (var list in type.AttributeLists)
                {
                    if (list.Target is { Identifier.ValueText: not "type" })
                        continue;
                    foreach (var attribute in list.Attributes)
                    {
                        var name = NameText(attribute.Name);
                        var (prefix, suffix) = SplitAlias(name);
                        var localAlias = type.Ancestors().SelectMany(scope => Usings(scope))
                            .FirstOrDefault(directive => directive.Alias is { } alias && (alias.Name.Identifier.ValueText == prefix
                                    || (suffix.Length == 0 && alias.Name.Identifier.ValueText == prefix + "Attribute")));
                        if (localAlias?.Name is { } target)
                            name = NameText(target) + suffix;
                        if (IsFixedOrderName(name))
                            fixedTypes.Add(Name(type));
                        else if (localAlias is null && prefix != "global")
                            candidates.Add((Name(type), name));
                    }
                }
            }
        }
        foreach (var (type, attribute) in candidates)
        {
            var (prefix, suffix) = SplitAlias(attribute);
            if ((globalAliases.TryGetValue(prefix, out var target)
                || (suffix.Length == 0 && globalAliases.TryGetValue(prefix + "Attribute", out target))) && IsFixedOrderName(target + suffix))
                fixedTypes.Add(type);
        }
        return fixedTypes;
    }

    public static IEnumerable<TypeDeclarationSyntax> ClassesAndRecords(CompilationUnitSyntax root) =>
        root.DescendantNodes(descendIntoChildren: node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
            .OfType<TypeDeclarationSyntax>().Where(type => type is ClassDeclarationSyntax or RecordDeclarationSyntax);

    public static string Name(TypeDeclarationSyntax type)
    {
        var parts = type.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax ns => NameText(ns.Name) + ".",
            TypeDeclarationSyntax t => (t.Modifiers.Any(SyntaxKind.FileKeyword) ? t.SyntaxTree.FilePath + "|" : "")
                + t.Identifier.ValueText + "`" + t.Arity + "+",
            _ => ""
        });
        return string.Concat(parts);
    }

    private static bool HasConditionalHeader(TypeDeclarationSyntax type)
    {
        if (!type.ContainsDirectives)
            return false;
        // An inactive attribute can still apply under different compilation symbols.
        if (type.GetLeadingTrivia().Any(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia) && trivia.ToString().Contains('[')))
            return true;
        var end = type.OpenBraceToken.RawKind == 0 ? type.Span.End : type.OpenBraceToken.SpanStart;
        var header = TextSpan.FromBounds(type.SpanStart, end);
        return type.DescendantTrivia(header).Any(trivia => trivia.IsDirective);
    }

    private static SyntaxList<UsingDirectiveSyntax> Usings(SyntaxNode scope) => scope switch
    {
        CompilationUnitSyntax file => file.Usings,
        BaseNamespaceDeclarationSyntax ns => ns.Usings,
        _ => default
    };

    private static string NameText(NameSyntax name) => string.Concat(name.DescendantTokens().Select(token => token.ValueText));

    private static (string Prefix, string Suffix) SplitAlias(string name)
    {
        int end = name.IndexOfAny(['.', ':']);
        return end < 0 ? (name, "") : (name[..end], name[end..].Replace("::", ".", StringComparison.Ordinal));
    }

    private static bool IsFixedOrderName(string name)
    {
        if (name.StartsWith("global::", StringComparison.Ordinal))
            name = name["global::".Length..];
        if (name.EndsWith("Attribute", StringComparison.Ordinal))
            name = name[..^"Attribute".Length];
        return name is "StructLayout" or "ExtendedLayout" or "ComImport" or "NoReorder"
            or "System.Runtime.InteropServices.StructLayout" or "System.Runtime.InteropServices.ExtendedLayout"
            or "System.Runtime.InteropServices.ComImport" or "JetBrains.Annotations.NoReorder";
    }
}
