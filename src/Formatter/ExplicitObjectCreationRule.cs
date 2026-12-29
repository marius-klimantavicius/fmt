using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal static class ExplicitObjectCreationRule
{
    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.MinimallyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static SyntaxTree Apply(SyntaxTree tree, Func<SyntaxTree, IReadOnlyList<SemanticModel>>? getModels, FormattingStatistics? statistics)
    {
        if (!tree.GetRoot().DescendantNodes().OfType<ImplicitObjectCreationExpressionSyntax>().Any(HasAssignmentTarget))
            return tree;
        return StyleCleanupRule.ApplyAgreedEdits(tree, getModels, statistics, Candidates);
    }

    private static Dictionary<TextSpan, (string, string)> Candidates(SemanticModel model)
    {
        var edits = new Dictionary<TextSpan, (string, string)>();
        foreach (var creation in model.SyntaxTree.GetRoot().DescendantNodes().OfType<ImplicitObjectCreationExpressionSyntax>())
        {
            if (creation.ContainsDiagnostics || !HasAssignmentTarget(creation)
                || StyleCleanupRule.CapturesArgumentText(model, creation)
                || model.GetTypeInfo(creation).Type is not { TypeKind: not TypeKind.Error } type)
                continue;

            // new() targeting Nullable<T> constructs T. Preserve annotations on
            // generic arguments, but a top-level reference annotation is illegal after new.
            type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            var declared = DeclarationType(creation);
            string? spelling = null;
            if (declared is not null and not (TupleTypeSyntax or ArrayTypeSyntax or RefTypeSyntax) && declared.DescendantTrivia(declared.Span)
                .All(t => t.IsKind(SyntaxKind.WhitespaceTrivia) || t.IsKind(SyntaxKind.EndOfLineTrivia)))
            {
                var candidate = declared.WithoutTrivia().NormalizeWhitespace().ToString();
                if (BindsToSameConstructor(candidate))
                    spelling = candidate;
            }
            if (spelling is null)
            {
                var candidate = type.IsTupleType
                    ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
                        SymbolDisplayMiscellaneousOptions.ExpandValueTuple | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier))
                    : type.ToMinimalDisplayString(model, creation.SpanStart, TypeFormat);
                if (!BindsToSameConstructor(candidate))
                    continue;
                spelling = candidate;
            }
            edits.Add(new TextSpan(creation.NewKeyword.Span.End, 0), (" " + spelling, "target-typed creations expanded"));

            bool BindsToSameConstructor(string name)
            {
                var explicitCreation = SyntaxFactory.ObjectCreationExpression(SyntaxFactory.ParseTypeName(name), creation.ArgumentList, creation.Initializer);
                const SpeculativeBindingOption binding = SpeculativeBindingOption.BindAsExpression;
                var explicitType = model.GetSpeculativeTypeInfo(creation.SpanStart, explicitCreation, binding).Type;
                var constructor = model.GetSymbolInfo(creation).Symbol;
                var rebound = model.GetSpeculativeSymbolInfo(creation.SpanStart, explicitCreation, binding).Symbol;
                return SymbolEqualityComparer.Default.Equals(UnderlyingTuple(type), UnderlyingTuple(explicitType))
                    && SymbolEqualityComparer.Default.Equals(constructor?.OriginalDefinition, rebound?.OriginalDefinition);
            }
        }
        return edits;
    }

    private static TypeSyntax? DeclarationType(ImplicitObjectCreationExpressionSyntax creation)
    {
        var type = creation.Parent?.Parent switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type,
            PropertyDeclarationSyntax property => property.Type,
            ParameterSyntax parameter => parameter.Type,
            _ => null
        };
        return type is NullableTypeSyntax nullable ? nullable.ElementType : type;
    }

    private static ITypeSymbol? UnderlyingTuple(ITypeSymbol? type) => (type as INamedTypeSymbol)?.TupleUnderlyingType ?? type;

    private static bool HasAssignmentTarget(ImplicitObjectCreationExpressionSyntax creation)
    {
        // Changing the inferred type of an argument or lambda can change overload resolution.
        SyntaxNode value = creation;
        while (value.Parent is ParenthesizedExpressionSyntax)
            value = value.Parent;
        if (value.Parent is ReturnStatementSyntax)
            return value.Ancestors().FirstOrDefault(n => n is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
                or BaseMethodDeclarationSyntax or AccessorDeclarationSyntax) is not AnonymousFunctionExpressionSyntax;
        return value.Parent is EqualsValueClauseSyntax or ArrowExpressionClauseSyntax or YieldStatementSyntax
            || value.Parent is AssignmentExpressionSyntax assignment && assignment.Right == value
                && assignment.Kind() is SyntaxKind.SimpleAssignmentExpression or SyntaxKind.CoalesceAssignmentExpression;
    }
}
