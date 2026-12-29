using Formatter;
using Microsoft.Build.Locator;

const string usage = """
    Usage: Formatter <solution.sln|solution.slnx> [options]
           Formatter <project.csproj> [<project.csproj> ...] [options]
           Formatter [options] < input.cs

    Options:
      --jobs N    Format up to N files concurrently (default 1)
      --remove-eligible-braces
      --order-members[=property|properties]
      --expand-primary-constructors
      --remove-unused-deconstructors
      --rename-private-fields
      --rename-internal-fields
      --rename-parameters
    """;
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

string? solutionPath = null;
var projectPaths = new List<string>();
bool removeEligibleBraces = false;
var ordering = MemberOrdering.None;
bool removeUnusedDeconstructors = false;
bool expandPrimaryConstructors = false;
bool renamePrivateFields = false;
bool renameInternalFields = false;
bool renameParameters = false;
int? jobs = null;
for (var index = 0; index < args.Length; index++)
{
    var arg = args[index];
    if (arg == "--jobs" || arg.StartsWith("--jobs=", StringComparison.Ordinal))
    {
        var value = arg == "--jobs" ? args.ElementAtOrDefault(++index) : arg["--jobs=".Length..];
        if (jobs.HasValue || !int.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var count) || count < 1)
        {
            Console.Error.WriteLine("Specify --jobs once with a positive integer.");
            return 2;
        }
        jobs = count;
        continue;
    }
    if (arg == "--remove-eligible-braces" && !removeEligibleBraces)
        removeEligibleBraces = true;
    else if (arg == "--order-members" && ordering == MemberOrdering.None)
        ordering = MemberOrdering.All;
    else if (arg is "--order-members=property" or "--order-members=properties" && ordering == MemberOrdering.None)
        ordering = MemberOrdering.Properties;
    else if (arg == "--expand-primary-constructors" && !expandPrimaryConstructors)
        expandPrimaryConstructors = true;
    else if (arg == "--remove-unused-deconstructors" && !removeUnusedDeconstructors)
        removeUnusedDeconstructors = true;
    else if (arg == "--rename-private-fields" && !renamePrivateFields)
        renamePrivateFields = true;
    else if (arg == "--rename-internal-fields" && !renameInternalFields)
        renameInternalFields = true;
    else if (arg == "--rename-parameters" && !renameParameters)
        renameParameters = true;
    else if (solutionPath is null && arg.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        projectPaths.Add(arg);
    else if (solutionPath is null && projectPaths.Count == 0 && (arg.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
        || arg.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
        solutionPath = arg;
    else
    {
        Console.Error.WriteLine(usage);
        return 2;
    }
}

if (solutionPath is null && projectPaths.Count == 0)
{
    Console.Write(CSharpFormatter.Format(Console.In.ReadToEnd(), ordering, removeEligibleBraces, removeUnusedDeconstructors, renamePrivateFields, renameParameters, renameInternalFields, expandPrimaryConstructors));
    return 0;
}

try
{
    MSBuildLocator.RegisterDefaults();
    var (changed, total) = SolutionFormatter.Format(solutionPath, projectPaths, removeEligibleBraces, ordering, removeUnusedDeconstructors, renamePrivateFields, renameParameters, renameInternalFields, Console.Out, expandPrimaryConstructors, jobs ?? 1);
    Console.WriteLine($"Formatted {changed} of {total} C# files.");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
