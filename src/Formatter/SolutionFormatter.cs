using System.Text;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace Formatter;

internal static class SolutionFormatter
{
    private sealed record SourceContext(CSharpParseOptions ParseOptions, int CodePage, HashSet<string>? FixedTypes);

    public static (int Changed, int Total) Format(string? solutionPath, IReadOnlyList<string> projectPaths, bool removeEligibleBraces, bool orderMembers)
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

        var cleanup = new Lazy<RecordDeconstructorRule?>(() => AnalyzeDeconstructors(solutionPath, projectPaths).GetAwaiter().GetResult());
        int changed = 0;
        int total = 0;
        foreach (var (path, options) in files)
        {
            var result = FormatFile(path, options, removeEligibleBraces, orderMembers, cleanup);
            if (result is null)
                continue;
            total++;
            if (result.Value)
                changed++;
        }
        return (changed, total);

        void CollectProject(string path, Dictionary<string, string> properties)
        {
            var project = projects.LoadProject(path, properties, null);
            var frameworks = project.GetPropertyValue("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (frameworks.Length == 0)
                Collect(project, files, orderMembers);
            foreach (var framework in frameworks)
            {
                properties["TargetFramework"] = framework;
                Collect(projects.LoadProject(path, properties, null), files, orderMembers);
            }
            projects.UnloadAllProjects();
        }
    }

    private static async Task<RecordDeconstructorRule?> AnalyzeDeconstructors(string? solutionPath, IReadOnlyList<string> projectPaths)
    {
        using var workspace = MSBuildWorkspace.Create();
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
            Console.Error.WriteLine($"Skipped record deconstructor cleanup: {failure.Message}");
            return null;
        }
        var rule = new RecordDeconstructorRule();
        foreach (var project in workspace.CurrentSolution.Projects)
        {
            if (await project.GetCompilationAsync() is not CSharpCompilation compilation)
                return null;
            if (rule.Inspect(compilation) is { } error)
            {
                Console.Error.WriteLine($"Skipped record deconstructor cleanup: {error}");
                return null;
            }
        }
        return rule;
    }

    private static IEnumerable<(string Path, Dictionary<string, string> Properties)> GetSolutionProjects(string solutionPath)
    {
        if (!File.Exists(solutionPath))
            throw new FileNotFoundException($"Solution file does not exist: {solutionPath}");

        var solution = SolutionFile.Parse(solutionPath);
        var solutionDir = Path.GetDirectoryName(solutionPath)!;
        var configuration = solution.GetDefaultConfigurationName() + "|" + solution.GetDefaultPlatformName();
        foreach (var entry in solution.ProjectsInOrder)
        {
            if (entry.ProjectType == SolutionProjectType.SolutionFolder
                || !entry.AbsolutePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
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

            var file = new FileInfo(path);
            if (file.LinkTarget is not null)
                path = file.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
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

    private static bool? FormatFile(string path, HashSet<SourceContext> contexts, bool removeEligibleBraces, bool orderMembers, Lazy<RecordDeconstructorRule?> cleanup)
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
            return null;

        var fixedTypes = contexts.First().FixedTypes;
        if (orderMembers && contexts.Count > 1)
            fixedTypes = contexts.SelectMany(context => context.FixedTypes!).ToHashSet();
        var formatted = original;
        if (contexts.Any(context => RecordDeconstructorRule.ContainsDeclaration(original, context.ParseOptions)))
            formatted = cleanup.Value?.Apply(path, original) ?? original;
        foreach (var context in contexts)
            formatted = CSharpFormatter.FormatSource(formatted, removeEligibleBraces, orderMembers, context.ParseOptions, fixedTypes, path);
        if (formatted == original)
            return false;

        var encoding = reader.CurrentEncoding;
        var preamble = encoding.GetPreamble();
        int offset = bytes.AsSpan().StartsWith(preamble) ? preamble.Length : 0;
        if (!bytes.AsSpan(offset).SequenceEqual(encoding.GetBytes(original)))
            throw new IOException($"Cannot preserve the encoding of {path}.");

        var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                stream.Write(bytes.AsSpan(0, offset));
                stream.Write(encoding.GetBytes(formatted));
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            if (!bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                throw new IOException($"Source file changed during formatting: {path}");
            File.Replace(temp, path, null);
        }
        finally
        {
            File.Delete(temp);
        }
        return true;
    }
}
