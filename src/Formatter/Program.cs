using Formatter;
using Microsoft.Build.Locator;

const string usage = """
    Usage: Formatter <solution.sln|solution.slnx> [--remove-eligible-braces]
           Formatter [--remove-eligible-braces] < input.cs
    """;
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

string? solutionPath = null;
bool removeEligibleBraces = false;
foreach (var arg in args)
{
    if (arg == "--remove-eligible-braces" && !removeEligibleBraces)
        removeEligibleBraces = true;
    else if (solutionPath is null && (arg.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
        || arg.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
        solutionPath = arg;
    else
    {
        Console.Error.WriteLine(usage);
        return 2;
    }
}

if (solutionPath is null)
{
    Console.Write(CSharpFormatter.Format(Console.In.ReadToEnd(), removeEligibleBraces));
    return 0;
}

try
{
    solutionPath = Path.GetFullPath(solutionPath);
    if (!File.Exists(solutionPath))
        throw new FileNotFoundException($"Solution file does not exist: {solutionPath}");

    MSBuildLocator.RegisterDefaults();
    var (changed, total) = SolutionFormatter.Format(solutionPath, removeEligibleBraces);
    Console.WriteLine($"Formatted {changed} of {total} C# files.");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"{solutionPath}: {e.Message}");
    return 1;
}
