using System.Diagnostics;
using Xunit;

namespace Formatter.Tests;

public class FormatterConfigTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("formatter config ");
    private const string Chain = "class C { string M(string s) => s\n    .Trim(); }";
    private const string Joined = "class C { string M(string s) => s.Trim(); }";

    public void Dispose() => root.Delete(true);

    [Fact]
    public async Task DiscoversConfigRelativeToInputsAndAllowsOverrides()
    {
        var repo = root.CreateSubdirectory("repo");
        var solutionDir = repo.CreateSubdirectory("src");
        var caller = root.CreateSubdirectory("caller");
        File.WriteAllText(Path.Combine(caller.FullName, ".formatterconfig"), "unknown-option");
        File.WriteAllText(Path.Combine(repo.FullName, ".formatterconfig"), "# defaults\n--jobs 2\npreserve-leading-dots = true # style\n");
        var projects = new List<string>();
        var files = new List<string>();
        foreach (var name in new[] { "A", "B" })
        {
            var dir = solutionDir.CreateSubdirectory(name);
            var project = Path.Combine(dir.FullName, name + ".csproj");
            File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            projects.Add(project);
            var file = Path.Combine(dir.FullName, "Code.cs");
            File.WriteAllText(file, Chain);
            files.Add(file);
        }
        var solution = Path.Combine(solutionDir.FullName, "Demo.slnx");
        File.WriteAllText(solution, """<Solution><Project Path="A/A.csproj" /><Project Path="B/B.csproj" /></Solution>""");

        Assert.Equal(0, (await Run(caller, [solution])).Exit);
        Assert.All(files, file => Assert.Equal(Chain, File.ReadAllText(file)));

        File.WriteAllText(Path.Combine(solutionDir.FullName, ".formatterconfig"), "preserve-leading-dots = false");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(projects[0])!, ".formatterconfig"), "unknown-option");
        Assert.Equal(0, (await Run(caller, projects)).Exit);
        Assert.All(files, file => Assert.Equal(Joined, File.ReadAllText(file)));

        foreach (var file in files)
            File.WriteAllText(file, Chain);
        Assert.Equal(0, (await Run(caller, [solution, "--preserve-leading-dots"])).Exit);
        Assert.All(files, file => Assert.Equal(Chain, File.ReadAllText(file)));
    }

    [Fact]
    public async Task StandardInputUsesWorkingDirectoryAndAcceptsFalseOverride()
    {
        File.WriteAllText(Path.Combine(root.FullName, ".formatterconfig"), "--preserve-leading-dots");
        var dir = root.CreateSubdirectory("child");
        Assert.Equal((0, Chain, ""), await Run(dir, [], Chain));
        Assert.Equal((0, Joined, ""), await Run(dir, ["--preserve-leading-dots=false"], Chain));
    }

    [Fact]
    public async Task CommandLineReplacesConfiguredLeadingOperators()
    {
        File.WriteAllText(Path.Combine(root.FullName, ".formatterconfig"), "preserve-leading = dot, bool");
        const string source = "Read()\n    .Run();\nreturn a\n    || b;";
        Assert.Equal((0, source, ""), await Run(root, [], source));
        Assert.Equal((0, "Read().Run();\nreturn a\n    || b;", ""), await Run(root, ["--preserve-leading", "bool"], source));
        Assert.Equal((0, "Read().Run();\nreturn a || b;", ""), await Run(root, ["--preserve-leading=none"], source));
    }

    [Theory]
    [InlineData("preserve-leading = dot,unknown")]
    [InlineData("preserve-leading = dot,")]
    [InlineData("jobs = 0")]
    [InlineData("bogus = true")]
    [InlineData("order-members = fields")]
    [InlineData("--preserve-leading-dots = maybe")]
    public async Task InvalidConfigIdentifiesTheFileAndLine(string option)
    {
        var path = Path.Combine(root.FullName, ".formatterconfig");
        File.WriteAllText(path, "# comment\n" + option);
        var (exit, output, error) = await Run(root, [], Chain);
        Assert.Equal(2, exit);
        Assert.Empty(output);
        Assert.Contains(path + " (line 2)", error);
    }

    private static async Task<(int Exit, string Output, string Error)> Run(DirectoryInfo cwd, IEnumerable<string> args, string input = "")
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = cwd.FullName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(CSharpFormatter).Assembly.Location);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, await error);
    }
}
