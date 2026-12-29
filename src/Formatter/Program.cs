using Formatter;
using Microsoft.Build.Locator;

const string usage = """
    Usage: Formatter <solution.sln|solution.slnx> [options]
           Formatter <project.csproj> [<project.csproj> ...] [options]
           Formatter [options] < input.cs

    Defaults come from the nearest .formatterconfig in the input directory or its ancestors.
    Command-line options override file settings.

    Options:
      --jobs N    Format up to N files concurrently (default 1)
      --preserve-parameter-lines Keep one parameter per line in declarations already laid out that way
      --preserve-argument-lines  Keep one argument per line in method and constructor calls already laid out that way
      --preserve-leading=dot,bool    Keep breaks before the selected leading operators (. or &&/||)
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
var commandOptions = new List<string>();
for (var index = 0; index < args.Length; index++)
{
    var arg = args[index];
    if (arg.StartsWith("--", StringComparison.Ordinal))
    {
        if (arg is "--jobs" or "--preserve-leading" && index + 1 < args.Length)
            arg += "=" + args[++index];
        commandOptions.Add(arg[2..]);
    }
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

try
{
    var options = FormatterOptions.Load(solutionPath, projectPaths, commandOptions);
    if (solutionPath is null && projectPaths.Count == 0)
    {
        Console.Write(CSharpFormatter.Format(Console.In.ReadToEnd(), options.PreserveLeading, options.Ordering, options.RemoveEligibleBraces, options.RemoveUnusedDeconstructors,
            options.RenamePrivateFields, options.RenameParameters, options.RenameInternalFields, options.ExpandPrimaryConstructors,
            options.PreserveArgumentLines, options.PreserveParameterLines));
        return 0;
    }

    MSBuildLocator.RegisterDefaults();
    var (changed, total) = SolutionFormatter.Format(solutionPath, projectPaths, options.RemoveEligibleBraces, options.Ordering,
        options.RemoveUnusedDeconstructors, options.RenamePrivateFields, options.RenameParameters, options.RenameInternalFields,
        Console.Out, options.ExpandPrimaryConstructors, options.Jobs, options.PreserveLeading, options.PreserveArgumentLines, options.PreserveParameterLines);
    Console.WriteLine($"Formatted {changed} of {total} C# files.");
    return 0;
}
catch (FormatException e)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
