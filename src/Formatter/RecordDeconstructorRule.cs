using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Formatter;

internal sealed class RecordDeconstructorRule
{
    private sealed record Candidate(SourceText Source, int IdentifierStart, TextSpan Removal, string Method, int Arity);
    private readonly Dictionary<string, List<Candidate>> candidates = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> referenced = [];
    private readonly HashSet<int> unboundArities = [];
    private readonly HashSet<(string Path, int Position)> activeUses = [];
    private readonly HashSet<(string Path, int Position, int Arity)> inactiveUses = [];

    private static bool MayDeclare(string source) =>
        source.Contains("Deconstruct", StringComparison.Ordinal) || source.Contains("\\u", StringComparison.Ordinal) || source.Contains("\\U", StringComparison.Ordinal);

    public static bool ContainsDeclaration(string source, CSharpParseOptions options) =>
        MayDeclare(source) && CSharpSyntaxTree.ParseText(source, options).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Any(IsRecordDeconstructor);

    public static string CleanSingleSource(string source)
    {
        if (!MayDeclare(source))
            return source;
        var tree = CSharpSyntaxTree.ParseText(source);
        var root = tree.GetCompilationUnitRoot();
        if (!root.DescendantNodes().OfType<MethodDeclarationSyntax>().Any(IsRecordDeconstructor))
            return source;

        var output = root.Members.Any(member => member is GlobalStatementSyntax) ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary;
        var compilation = CSharpCompilation.Create("Input", [tree], CSharpFormatter.RuntimeReferences.Value, new CSharpCompilationOptions(output, allowUnsafe: true));
        var rule = new RecordDeconstructorRule();
        return rule.Inspect(compilation) is null ? rule.Apply("", source) : source;
    }

    public Diagnostic? Inspect(Compilation compilation)
    {
        var error = compilation.GetDiagnostics().FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (error is not null)
            return error;

        // Compilation trees include source-generator output as well as ordinary documents.
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            if (root.ContainsDirectives)
                InspectInactiveCode(tree, root);
            foreach (var node in root.DescendantNodes(descendIntoTrivia: true))
            {
                if (root.ContainsDirectives && IsPossibleUse(node))
                    activeUses.Add((tree.FilePath, node.SpanStart));
                switch (node)
                {
                    case MethodDeclarationSyntax { Identifier.ValueText: "Deconstruct" } method:
                        InspectDeclaration(method, model);
                        break;
                    case SimpleNameSyntax { Identifier.ValueText: "Deconstruct" } name when !name.Ancestors().Any(parent => parent is CrefSyntax):
                        var info = model.GetSymbolInfo(name);
                        Remember(info.Symbol);
                        foreach (var candidate in info.CandidateSymbols)
                            Remember(candidate);
                        if (info.Symbol is null && info.CandidateSymbols.IsEmpty)
                        {
                            foreach (var overload in model.GetMemberGroup(name))
                                Remember(overload);
                        }
                        if (info.CandidateReason == CandidateReason.LateBound && info.CandidateSymbols.IsEmpty)
                            unboundArities.Add(CallArity(name));
                        break;
                    case CrefSyntax cref:
                        var reference = model.GetSymbolInfo(cref);
                        Remember(reference.Symbol);
                        foreach (var candidate in reference.CandidateSymbols)
                            Remember(candidate);
                        break;
                    case AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax } assignment:
                        RememberDeconstruction(model.GetDeconstructionInfo(assignment));
                        break;
                    case ForEachVariableStatementSyntax loop:
                        RememberDeconstruction(model.GetDeconstructionInfo(loop));
                        break;
                    case RecursivePatternSyntax { PositionalPatternClause: not null } pattern:
                        if (model.GetOperation(pattern) is IRecursivePatternOperation operation)
                            Remember(operation.DeconstructSymbol);
                        break;
                    case RecordDeclarationSyntax { BaseList: not null } record:
                        var type = model.GetDeclaredSymbol(record)!;
                        foreach (var member in type.AllInterfaces.SelectMany(contract => contract.GetMembers("Deconstruct")))
                            Remember(type.FindImplementationForInterfaceMember(member));
                        break;
                }
            }
        }
        return null;
    }

    private static bool IsPossibleUse(SyntaxNode node) => node is SimpleNameSyntax { Identifier.ValueText: "Deconstruct" }
        or AssignmentExpressionSyntax { Left: DeclarationExpressionSyntax or TupleExpressionSyntax }
        or ForEachVariableStatementSyntax or PositionalPatternClauseSyntax;

    private void InspectInactiveCode(SyntaxTree tree, SyntaxNode root)
    {
        foreach (var trivia in root.DescendantTrivia().Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            var fragment = CSharpSyntaxTree.ParseText(trivia.ToFullString(), (CSharpParseOptions)tree.Options).GetRoot();
            foreach (var use in fragment.DescendantNodes().Where(IsPossibleUse))
            {
                var site = trivia.FullSpan.Start + use.SpanStart;
                switch (use)
                {
                    case SimpleNameSyntax name:
                        inactiveUses.Add((tree.FilePath, site, CallArity(name)));
                        break;
                    case PositionalPatternClauseSyntax pattern:
                        inactiveUses.Add((tree.FilePath, site, pattern.Subpatterns.Count));
                        break;
                    default:
                        var target = use is AssignmentExpressionSyntax assignment ? assignment.Left : ((ForEachVariableStatementSyntax)use).Variable;
                        foreach (var part in target.DescendantNodesAndSelf())
                        {
                            if (part is ParenthesizedVariableDesignationSyntax variables)
                                inactiveUses.Add((tree.FilePath, site, variables.Variables.Count));
                            if (part is TupleExpressionSyntax tuple)
                                inactiveUses.Add((tree.FilePath, site, tuple.Arguments.Count));
                        }
                        break;
                }
            }
        }
    }

    private static int CallArity(SimpleNameSyntax name)
    {
        var access = name.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax ? name.Parent : name;
        return access.Parent is InvocationExpressionSyntax invocation ? invocation.ArgumentList.Arguments.Count : -1;
    }

    private void RememberDeconstruction(DeconstructionInfo info)
    {
        Remember(info.Method);
        if (!info.Nested.IsDefaultOrEmpty)
        {
            foreach (var nested in info.Nested)
                RememberDeconstruction(nested);
        }
    }

    private void Remember(ISymbol? symbol)
    {
        if (symbol is IMethodSymbol { Name: "Deconstruct" } method)
            referenced.Add(MethodId(method));
    }

    // Document IDs distinguish overloads and map a consuming project's metadata
    // symbol back to the same declaration, including constructed generic records.
    private static string MethodId(IMethodSymbol method) =>
        method.ContainingAssembly.Identity.Name + "|" + method.OriginalDefinition.GetDocumentationCommentId();

    public bool? NeedsDeconstructor(IMethodSymbol method)
    {
        if (referenced.Contains(MethodId(method)))
            return true;
        if (unboundArities.Contains(-1) || unboundArities.Contains(method.Parameters.Length)
            || inactiveUses.Any(use => !activeUses.Contains((use.Path, use.Position)) && (use.Arity == -1 || use.Arity == method.Parameters.Length)))
            return null;
        return false;
    }

    private static bool IsRecordDeconstructor(MethodDeclarationSyntax method) =>
        method.Identifier.ValueText == "Deconstruct" && method.Parent is RecordDeclarationSyntax;

    private void InspectDeclaration(MethodDeclarationSyntax method, SemanticModel model)
    {
        var symbol = model.GetDeclaredSymbol(method)!;
        Remember(symbol.OverriddenMethod);
        if (!IsRecordDeconstructor(method) || symbol.IsStatic || symbol.IsOverride || symbol.IsAbstract || !symbol.ReturnsVoid
            || symbol.Arity != 0 || symbol.Parameters.Length == 0 || symbol.Parameters.Any(parameter => parameter.RefKind != RefKind.Out)
            || method.ExplicitInterfaceSpecifier is not null || method.Modifiers.Any(SyntaxKind.PartialKeyword)
            || method.ContainsDirectives || !CopiesMembers(method, model, symbol))
        {
            // The same declaration can have a different body under another target framework.
            referenced.Add(MethodId(symbol));
        }

        var tree = method.SyntaxTree;
        var path = tree.FilePath;
        if (path.Length > 0 && new FileInfo(path).LinkTarget is not null)
            path = File.ResolveLinkTarget(path, returnFinalTarget: true)!.FullName;
        if (!candidates.TryGetValue(path, out var file))
            candidates.Add(path, file = []);
        file.Add(new(tree.GetText(), method.Identifier.SpanStart, RemovalSpan(method), MethodId(symbol), symbol.Parameters.Length));
    }

    private static bool CopiesMembers(MethodDeclarationSyntax method, SemanticModel model, IMethodSymbol symbol)
    {
        var assigned = new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default);
        bool IsCopy(ExpressionSyntax target, ExpressionSyntax value)
        {
            if (target is TupleExpressionSyntax left && value is TupleExpressionSyntax right)
                return left.Arguments.Count == right.Arguments.Count
                    && left.Arguments.Zip(right.Arguments).All(pair => IsCopy(pair.First.Expression, pair.Second.Expression));

            if (value is not (IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax }))
                return false;
            return model.GetOperation(target) is IParameterReferenceOperation parameter
                && SymbolEqualityComparer.Default.Equals(parameter.Parameter.ContainingSymbol, symbol)
                && model.GetOperation(value) is IMemberReferenceOperation { Member: IPropertySymbol or IFieldSymbol,
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } member
                && SymbolEqualityComparer.Default.Equals(parameter.Type, member.Type) && assigned.Add(parameter.Parameter);
        }

        bool IsAssignment(ExpressionSyntax expression) =>
            expression is AssignmentExpressionSyntax assignment && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && IsCopy(assignment.Left, assignment.Right);

        bool copies = method.ExpressionBody is { } arrow ? IsAssignment(arrow.Expression)
            : method.Body is { } body && body.Statements.All(statement => statement is ExpressionStatementSyntax expr && IsAssignment(expr.Expression));
        return copies && assigned.Count == symbol.Parameters.Length;
    }

    private static TextSpan RemovalSpan(MethodDeclarationSyntax method)
    {
        // Remove the method's documentation and surrounding indentation. Keep ordinary
        // comments outside the method, including a comment sharing its closing line.
        int start = method.FullSpan.Start;
        foreach (var trivia in method.GetLeadingTrivia())
        {
            if (trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia)
                start = method.SyntaxTree.GetText().Lines.GetLineFromPosition(trivia.FullSpan.End).EndIncludingLineBreak;
        }
        int end = method.GetTrailingTrivia().Any(trivia => trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia)
            ? method.Span.End : method.FullSpan.End;
        return TextSpan.FromBounds(Math.Min(start, method.SpanStart), end);
    }

    public string Apply(string path, string source, FormattingStatistics? statistics = null)
    {
        if (!candidates.TryGetValue(path, out var file))
            return source;
        // A use in another framework may bind a branch that is inactive here.
        // For uses inactive in every context, protect all compatible arities.
        var unknown = inactiveUses.Where(use => !activeUses.Contains((use.Path, use.Position)))
            .Select(use => use.Arity).Concat(unboundArities).ToHashSet();
        if (unknown.Contains(-1))
            return source;
        var original = SourceText.From(source);
        if (file.Any(candidate => !original.ContentEquals(candidate.Source)))
            throw new IOException($"Source file changed during deconstructor analysis: {path}");

        // Linked declarations may bind to different symbols in different projects.
        var removals = file.GroupBy(candidate => candidate.IdentifierStart)
            .Where(group => group.All(candidate => !referenced.Contains(candidate.Method) && !unknown.Contains(candidate.Arity)
                && candidate.Removal == group.First().Removal))
            .OrderBy(group => group.Key).Select(group => new TextChange(group.First().Removal, "")).ToArray();
        statistics?.Add("deconstructors removed", removals.Length);
        return original.WithChanges(removals).ToString();
    }
}
