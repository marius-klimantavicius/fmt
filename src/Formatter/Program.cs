using Formatter;
using Microsoft.Build.Locator;

const string usage = """
    Usage: Formatter <solution.sln|solution.slnx> [--remove-eligible-braces] [--order-members]
           Formatter <project.csproj> [<project.csproj> ...] [--remove-eligible-braces] [--order-members]
           Formatter [--remove-eligible-braces] [--order-members] < input.cs
    """;
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

string? solutionPath = null;
var projectPaths = new List<string>();
bool removeEligibleBraces = false;
bool orderMembers = false;
foreach (var arg in args)
{
    if (arg == "--remove-eligible-braces" && !removeEligibleBraces)
        removeEligibleBraces = true;
    else if (arg == "--order-members" && !orderMembers)
        orderMembers = true;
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
    Console.Write(CSharpFormatter.Format(Console.In.ReadToEnd(), removeEligibleBraces, orderMembers));
    return 0;
}

try
{
    MSBuildLocator.RegisterDefaults();
    var (changed, total) = SolutionFormatter.Format(solutionPath, projectPaths, removeEligibleBraces, orderMembers);
    Console.WriteLine($"Formatted {changed} of {total} C# files.");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
