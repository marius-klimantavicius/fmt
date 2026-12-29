using System.Text;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;
using DocumentId = Microsoft.CodeAnalysis.DocumentId;
using Document = Microsoft.CodeAnalysis.Document;
using Solution = Microsoft.CodeAnalysis.Solution;
using SyntaxTree = Microsoft.CodeAnalysis.SyntaxTree;
using SemanticModel = Microsoft.CodeAnalysis.SemanticModel;

namespace Formatter;

internal static class SolutionFormatter
{
    private sealed record SourceContext(CSharpParseOptions ParseOptions, int CodePage, HashSet<string>? FixedTypes);

    private sealed record FileEdit(string Path, byte[] Original, byte[] Formatted, FormattingStatistics Statistics);

    private readonly record struct FileResult(bool IsGenerated, FileEdit? Edit = null);

    private sealed class SemanticEdits(IEqualityComparer<string> comparer)
    {
        public Solution? UpdatedSolution { get; set; }
        public Dictionary<string, (SourceText Original, SourceText Updated, FormattingStatistics Statistics)> Changes { get; } = new(comparer);
        public RecordDeconstructorRule? Cleanup { get; set; }
    }

    public static (int Changed, int Total) Format(string? solutionPath, IReadOnlyList<string> projectPaths, bool removeEligibleBraces, MemberOrdering ordering, bool removeUnusedDeconstructors, bool renamePrivateFields, bool renameParameters, bool renameInternalFields, TextWriter report, bool expandPrimaryConstructors, int jobs, LeadingBreaks preserveLeading, bool preserveArgumentLines, bool preserveParameterLines)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var projects = new ProjectCollection();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var files = new Dictionary<string, HashSet<SourceContext>>(comparer);

        if (solutionPath is null)
        {
            foreach (var path in projectPaths.Select(path => Path.GetFullPath(path)).Distinct(comparer))
                CollectProject(path, []);
        }
        else
        {
            foreach (var (path, properties) in GetSolutionProjects(Path.GetFullPath(solutionPath)))
                CollectProject(path, properties);
        }

        MSBuildWorkspace? workspace = null;
        var solution = new Lazy<Solution?>(() => OpenSolution(workspace = MSBuildWorkspace.Create(), solutionPath, projectPaths).GetAwaiter().GetResult());
        bool renameSymbols = renamePrivateFields || renameInternalFields || renameParameters;
        var semanticEdits = removeUnusedDeconstructors || renameSymbols || expandPrimaryConstructors
            ? new Lazy<SemanticEdits>(() => AnalyzeSources(solution.Value, files, renamePrivateFields, renameInternalFields, renameParameters, removeUnusedDeconstructors, expandPrimaryConstructors).GetAwaiter().GetResult())
            : null;
        var documents = new Lazy<ILookup<string, Document>>(() => ((renameSymbols || expandPrimaryConstructors ? semanticEdits!.Value.UpdatedSolution : solution.Value)?.Projects.SelectMany(p => p.Documents) ?? [])
            .Where(doc => doc.FilePath is not null).ToLookup(doc => PhysicalPath(doc.FilePath!), comparer));
        var inputs = files.ToArray();
        var results = new FileResult[inputs.Length];
        try
        {
            // Complete all reads before writing: Roslyn can load documents lazily
            // while binding references in a different worker's file.
            if (jobs == 1)
                for (int i = 0; i < inputs.Length; i++)
                    FormatAt(i);
            else
                Parallel.For(0, inputs.Length, new ParallelOptions { MaxDegreeOfParallelism = jobs }, FormatAt);
        }
        finally
        {
            workspace?.Dispose();
        }

        var edits = results.Select(result => result.Edit).OfType<FileEdit>().ToList();
        if (renameSymbols)
            WriteRenameBatch(edits);
        var totals = new FormattingStatistics();
        foreach (var edit in edits)
        {
            if (!renameSymbols)
                WriteFile(edit.Path, edit.Original, edit.Formatted);
            totals.Include(edit.Statistics);
            report.WriteLine($"Formatted {edit.Path} ({edit.Statistics})");
        }
        if (edits.Count > 0)
            report.WriteLine($"Totals: {totals}");
        return (edits.Count, results.Count(result => !result.IsGenerated));

        void FormatAt(int index)
        {
            var (path, contexts) = inputs[index];
            results[index] = FormatFile(path, contexts, removeEligibleBraces, ordering, renameSymbols, semanticEdits, GetModels, expandPrimaryConstructors, preserveLeading, preserveArgumentLines, preserveParameterLines);
        }

        IReadOnlyList<SemanticModel> GetModels(SyntaxTree tree) => documents.Value[tree.FilePath]
            .Select(doc => doc.WithText(tree.GetText()).GetSemanticModelAsync().GetAwaiter().GetResult()!).ToArray();

        void CollectProject(string path, Dictionary<string, string> properties)
        {
            var project = projects.LoadProject(path, properties, null);
            var frameworks = project.GetPropertyValue("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (frameworks.Length == 0)
                Collect(project, files, ordering != MemberOrdering.None);
            foreach (var framework in frameworks)
            {
                properties["TargetFramework"] = framework;
                Collect(projects.LoadProject(path, properties, null), files, ordering != MemberOrdering.None);
            }
            projects.UnloadAllProjects();
        }
    }

    private static async Task<Solution?> OpenSolution(MSBuildWorkspace workspace, string? solutionPath, IReadOnlyList<string> projectPaths)
    {
        if (solutionPath is not null)
            await workspace.OpenSolutionAsync(Path.GetFullPath(solutionPath));
        else
        {
            foreach (var path in projectPaths.Select(path => Path.GetFullPath(path)))
            {
                if (!workspace.CurrentSolution.Projects.Any(project => project.FilePath == path))
                    await workspace.OpenProjectAsync(path);
            }
        }

        var failure = workspace.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Kind == Microsoft.CodeAnalysis.WorkspaceDiagnosticKind.Failure);
        if (failure is not null)
        {
            Console.Error.WriteLine($"Skipped semantic formatting: {failure.Message}");
            return null;
        }
        return workspace.CurrentSolution;
    }

    private static async Task<SemanticEdits> AnalyzeSources(Solution? solution, Dictionary<string, HashSet<SourceContext>> files,
        bool renamePrivateFields, bool renameInternalFields, bool renameParameters, bool removeUnusedDeconstructors, bool expandPrimaryConstructors)
    {
        var edits = new SemanticEdits(files.Comparer);
        if (solution is null)
            return edits;
        if (renamePrivateFields || renameInternalFields || renameParameters || expandPrimaryConstructors)
        {
            var paths = new Dictionary<DocumentId, string>();
            foreach (var doc in solution.Projects.SelectMany(project => project.Documents))
            {
                if (doc.FilePath is null)
                    continue;
                var path = PhysicalPath(doc.FilePath);
                if (files.TryGetValue(path, out var contexts))
                {
                    var source = (await doc.GetTextAsync()).ToString();
                    if (!contexts.Any(context => CSharpFormatter.IsAutoGenerated(source, context.ParseOptions)))
                        paths.Add(doc.Id, path);
                }
            }
            var groups = paths.GroupBy(pair => pair.Value, files.Comparer).ToArray();
            var originalSolution = solution;
            var expandedCounts = new Dictionary<string, FormattingStatistics>(files.Comparer);
            if (expandPrimaryConstructors)
            {
                var uses = new Lazy<RecordDeconstructorRule?>(() => InspectDeconstructorUses(originalSolution));
                foreach (var group in groups)
                {
                    var docs = group.Select(pair => originalSolution.GetDocument(pair.Key)!).ToArray();
                    var tree = (await docs[0].GetSyntaxTreeAsync())!;
                    var statistics = new FormattingStatistics();
                    var expanded = PrimaryConstructorRule.Apply(tree, current => docs.Select(doc =>
                        doc.WithText(current.GetText()).GetSemanticModelAsync().GetAwaiter().GetResult()!).ToArray(), () => uses.Value, statistics);
                    if (expanded != tree)
                    {
                        expandedCounts.Add(group.Key, statistics);
                        solution = solution.WithDocumentText(docs.Select(d => d.Id), expanded.GetText());
                    }
                }
            }
            var renamed = await SymbolNaming.RenameAsync(solution, paths.Keys.ToHashSet(), renamePrivateFields, renameInternalFields, renameParameters);
            edits.UpdatedSolution = renamed;
            foreach (var group in groups)
            {
                var id = group.First().Key;
                var original = await originalSolution.GetDocument(id)!.GetTextAsync();
                var result = await renamed.GetDocument(id)!.GetTextAsync();
                foreach (var pair in group.Skip(1))
                {
                    if (!result.ContentEquals(await renamed.GetDocument(pair.Key)!.GetTextAsync()))
                        throw new IOException($"Renames differ between project contexts for {group.Key}.");
                }
                if (!result.ContentEquals(original))
                {
                    var changes = await renamed.GetDocument(id)!.GetTextChangesAsync(solution.GetDocument(id)!);
                    var statistics = expandedCounts.GetValueOrDefault(group.Key) ?? new FormattingStatistics();
                    statistics.Add("rename edits", changes.Count());
                    edits.Changes.Add(group.Key, (original, result, statistics));
                }
            }
            solution = renamed;
        }

        if (removeUnusedDeconstructors)
        {
            var rule = new RecordDeconstructorRule();
            foreach (var project in solution.Projects)
            {
                if (await project.GetCompilationAsync() is not CSharpCompilation compilation)
                    return edits;
                if (rule.Inspect(compilation) is { } error)
                {
                    Console.Error.WriteLine($"Skipped record deconstructor cleanup: {error}");
                    return edits;
                }
            }
            edits.Cleanup = rule;
        }
        return edits;
    }

    private static RecordDeconstructorRule? InspectDeconstructorUses(Solution solution)
    {
        var rule = new RecordDeconstructorRule();
        foreach (var project in solution.Projects)
            if (project.GetCompilationAsync().GetAwaiter().GetResult() is not CSharpCompilation compilation || rule.Inspect(compilation) is not null)
                return null;
        return rule;
    }

    private static string PhysicalPath(string path)
    {
        var file = new FileInfo(path);
        return file.LinkTarget is null ? path : file.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
    }

    private static IEnumerable<(string Path, Dictionary<string, string> Properties)> GetSolutionProjects(string solutionPath)
    {
        if (!File.Exists(solutionPath))
            throw new FileNotFoundException($"Solution file does not exist: {solutionPath}");

        var solution = SolutionFile.Parse(solutionPath);
        var excluded = GetExcludedProjects(solutionPath);
        var solutionDir = Path.GetDirectoryName(solutionPath)!;
        var configuration = solution.GetDefaultConfigurationName() + "|" + solution.GetDefaultPlatformName();
        foreach (var entry in solution.ProjectsInOrder)
        {
            if (entry.ProjectType == SolutionProjectType.SolutionFolder
                || !entry.AbsolutePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || (excluded.Count > 0 && excluded.Contains(Guid.Parse(entry.ProjectGuid))))
                continue;

            var properties = new Dictionary<string, string>
            {
                ["SolutionDir"] = Path.EndsInDirectorySeparator(solutionDir) ? solutionDir : solutionDir + Path.DirectorySeparatorChar,
                ["SolutionPath"] = solutionPath,
                ["SolutionName"] = Path.GetFileNameWithoutExtension(solutionPath),
                ["SolutionFileName"] = Path.GetFileName(solutionPath),
                ["SolutionExt"] = Path.GetExtension(solutionPath)
            };
            if (entry.ProjectConfigurations.TryGetValue(configuration, out var mapping))
            {
                properties["Configuration"] = mapping.ConfigurationName;
                properties["Platform"] = mapping.PlatformName;
            }
            yield return (entry.AbsolutePath, properties);
        }
    }

    private static HashSet<Guid> GetExcludedProjects(string solutionPath)
    {
        if (!solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            return [];

        // MSBuild exposes project IDs and configuration mappings, but drops custom properties.
        var model = SolutionSerializers.SlnXml.OpenAsync(solutionPath, CancellationToken.None).GetAwaiter().GetResult();
        var excluded = new HashSet<Guid>();
        foreach (var project in model.SolutionProjects)
        {
            if (project.FindProperties("Formatter")?.TryGetValue("Exclude", out var value) != true)
                continue;
            if (!bool.TryParse(value, out var exclude))
                throw new InvalidDataException($"Formatter Exclude must be true or false for {project.FilePath}.");
            if (exclude)
                excluded.Add(project.Id);
        }
        return excluded;
    }

    private static void Collect(Project project, Dictionary<string, HashSet<SourceContext>> files, bool orderMembers)
    {
        var instance = project.CreateProjectInstance();
        // The SDK adds NET*_OR_GREATER and platform symbols after project evaluation.
        if (instance.Targets.ContainsKey("AddImplicitDefineConstants") && !instance.Build("AddImplicitDefineConstants", null))
            throw new InvalidOperationException($"Could not resolve conditional compilation symbols for {project.FullPath}.");
        var symbols = instance.GetPropertyValue("DefineConstants").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries);
        LanguageVersionFacts.TryParse(project.GetPropertyValue("LangVersion"), out var languageVersion);
        var options = new CSharpParseOptions(languageVersion, preprocessorSymbols: symbols);

        var codePage = project.GetPropertyValue("CodePage");
        int encoding = string.IsNullOrWhiteSpace(codePage) ? Encoding.UTF8.CodePage : int.Parse(codePage);
        var sources = new HashSet<string>(files.Comparer);
        var layoutSources = new HashSet<string>(files.Comparer);

        var dependencyRoots = new[] { "NuGetPackageRoot", "MSBuildToolsPath", "MSBuildSDKsPath" }
            .Select(project.GetPropertyValue)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, project.DirectoryPath)) + Path.DirectorySeparatorChar)
            .ToArray();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var item in project.GetItems("Compile"))
        {
            var path = item.GetMetadataValue("FullPath");
            bool generated = string.Equals(item.GetMetadataValue("AutoGen"), "true", StringComparison.OrdinalIgnoreCase);
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || (generated && !orderMembers))
                continue;

            path = PhysicalPath(path);
            if (dependencyRoots.Any(root => path.StartsWith(root, comparison)))
                continue;

            if (orderMembers && (!generated || File.Exists(path)))
                layoutSources.Add(path);
            if (!generated)
                sources.Add(path);
        }

        var fixedTypes = orderMembers ? FixedOrderTypes.Collect(layoutSources.Select(path =>
            CSharpSyntaxTree.ParseText(File.ReadAllText(path, SourceEncoding(encoding)), options, path).GetCompilationUnitRoot())) : null;
        var context = new SourceContext(options, encoding, fixedTypes);
        foreach (var path in sources)
        {
            if (!files.TryGetValue(path, out var contexts))
                files.Add(path, contexts = []);
            contexts.Add(context);
        }
    }

    private static Encoding SourceEncoding(int codePage) =>
        Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static FileResult FormatFile(string path, HashSet<SourceContext> contexts, bool removeEligibleBraces, MemberOrdering ordering, bool renameSymbols, Lazy<SemanticEdits>? semanticEdits,
        Func<SyntaxTree, IReadOnlyList<SemanticModel>> getModels, bool expandPrimaryConstructors, LeadingBreaks preserveLeading, bool preserveArgumentLines, bool preserveParameterLines)
    {
        var bytes = File.ReadAllBytes(path);
        var fallback = SourceEncoding(contexts.First().CodePage);
        using var reader = new StreamReader(new MemoryStream(bytes), fallback, detectEncodingFromByteOrderMarks: true);
        string original;
        try
        {
            original = reader.ReadToEnd();
        }
        catch (DecoderFallbackException e)
        {
            throw new IOException($"Cannot read {path} using {fallback.WebName}.", e);
        }
        if (contexts.Any(context => CSharpFormatter.IsAutoGenerated(original, context.ParseOptions)))
            return new FileResult(IsGenerated: true);

        var statistics = new FormattingStatistics();
        var fixedTypes = contexts.First().FixedTypes;
        if (ordering != MemberOrdering.None && contexts.Count > 1)
            fixedTypes = contexts.SelectMany(context => context.FixedTypes!).ToHashSet();
        var formatted = original;
        if (semanticEdits is not null && (renameSymbols || expandPrimaryConstructors || contexts.Any(context => RecordDeconstructorRule.ContainsDeclaration(original, context.ParseOptions))))
        {
            var edits = semanticEdits.Value;
            if (edits.Changes.TryGetValue(path, out var change))
            {
                if (!change.Original.ContentEquals(SourceText.From(original)))
                    throw new IOException($"Source file changed during rename: {path}");
                formatted = change.Updated.ToString();
                statistics.Include(change.Statistics);
            }
            formatted = edits.Cleanup?.Apply(path, formatted, statistics) ?? formatted;
        }
        foreach (var context in contexts)
            formatted = CSharpFormatter.FormatSource(formatted, removeEligibleBraces, ordering, context.ParseOptions, fixedTypes, path, getModels, statistics, preserveLeading, preserveArgumentLines, preserveParameterLines);
        if (formatted == original)
            return default;

        var encoding = reader.CurrentEncoding;
        var preamble = encoding.GetPreamble();
        int offset = bytes.AsSpan().StartsWith(preamble) ? preamble.Length : 0;
        if (!bytes.AsSpan(offset).SequenceEqual(encoding.GetBytes(original)))
            throw new IOException($"Cannot preserve the encoding of {path}.");

        var encoded = encoding.GetBytes(formatted);
        var edit = new FileEdit(path, bytes, offset == 0 ? encoded : [.. bytes.AsSpan(0, offset), .. encoded], statistics);
        return new FileResult(false, edit);
    }

    private static void WriteRenameBatch(List<FileEdit> edits)
    {
        // Declarations and their references can live in different files. If a
        // later write fails, restore earlier writes that still match our output.
        int written = 0;
        try
        {
            foreach (var edit in edits)
            {
                WriteFile(edit.Path, edit.Original, edit.Formatted);
                written++;
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var edit in edits.Take(written).Reverse())
            {
                try
                {
                    WriteFile(edit.Path, edit.Formatted, edit.Original);
                }
                catch (Exception rollback)
                {
                    errors.Add(rollback);
                }
            }
            if (errors.Count > 1)
                throw new AggregateException(errors);
            throw;
        }
    }

    private static void WriteFile(string path, byte[] original, byte[] formatted)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
                stream.Write(formatted);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            if (!original.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                throw new IOException($"Source file changed during formatting: {path}");
            File.Replace(temp, path, null);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
