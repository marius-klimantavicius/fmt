using System.Globalization;

namespace Formatter;

internal sealed class FormatterOptions
{
    public int Jobs { get; private set; } = 1;
    public MemberOrdering Ordering { get; private set; }
    public bool RemoveEligibleBraces { get; private set; }
    public LeadingBreaks PreserveLeading { get; private set; }
    public bool PreserveParameterLines { get; private set; }
    public bool PreserveArgumentLines { get; private set; }
    public bool RemoveUnusedDeconstructors { get; private set; }
    public bool ExpandPrimaryConstructors { get; private set; }
    public bool RenamePrivateFields { get; private set; }
    public bool RenameInternalFields { get; private set; }
    public bool RenameParameters { get; private set; }

    public static FormatterOptions Load(string? solutionPath, IReadOnlyList<string> projects, IEnumerable<string> commandOptions)
    {
        var options = new FormatterOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var dir = SearchDirectory(solutionPath, projects); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, ".formatterconfig");
            if (!File.Exists(path))
                continue;
            int lineNumber = 0;
            foreach (var line in File.ReadLines(path))
            {
                lineNumber++;
                var setting = line.Split('#', 2)[0].Trim();
                if (setting.Length == 0)
                    continue;
                if (setting.StartsWith("--", StringComparison.Ordinal))
                    setting = setting[2..];
                try
                {
                    options.Apply(setting, seen);
                }
                catch (FormatException e)
                {
                    throw new FormatException($"{path} (line {lineNumber}): {e.Message}", e);
                }
            }
            break;
        }
        seen.Clear();
        foreach (var setting in commandOptions)
            options.Apply(setting, seen);
        return options;
    }

    private static DirectoryInfo? SearchDirectory(string? solutionPath, IReadOnlyList<string> projects)
    {
        if (solutionPath is not null)
            return new FileInfo(solutionPath).Directory;
        if (projects.Count == 0)
            return new DirectoryInfo(Environment.CurrentDirectory);

        var common = new FileInfo(projects[0]).Directory;
        foreach (var project in projects.Skip(1))
        {
            var path = Path.GetFullPath(project);
            while (common is not null)
            {
                var relative = Path.GetRelativePath(common.FullName, path);
                if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    break;
                common = common.Parent;
            }
        }
        return common;
    }

    private static LeadingBreaks ParseLeadingBreaks(string? value)
    {
        if (value is "none" or "false")
            return LeadingBreaks.None;
        var flags = LeadingBreaks.None;
        foreach (var item in (value ?? "").Split(',', StringSplitOptions.TrimEntries))
        {
            flags |= item switch
            {
                "dot" => LeadingBreaks.Dot,
                "bool" => LeadingBreaks.Bool,
                _ => throw new FormatException("Specify --preserve-leading as dot, bool, dot,bool, or none.")
            };
        }
        return flags;
    }

    private void Apply(string setting, HashSet<string> seen)
    {
        int separator = setting.IndexOfAny(['=', ' ', '\t']);
        var key = separator < 0 ? setting : setting[..separator];
        var value = separator < 0 ? null : setting[separator..].TrimStart();
        if (value?.StartsWith('=') == true)
            value = value[1..].TrimStart();
        if (!seen.Add(key == "preserve-leading-dots" ? "preserve-leading" : key))
            throw new FormatException($"Specify --{key} only once.");
        switch (key)
        {
            case "jobs":
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var jobs) || jobs < 1)
                    throw new FormatException("Specify --jobs with a positive integer.");
                Jobs = jobs;
                break;
            case "order-members":
                Ordering = value is "property" or "properties" ? MemberOrdering.Properties :
                    Enabled() ? MemberOrdering.All : MemberOrdering.None;
                break;
            case "remove-eligible-braces": RemoveEligibleBraces = Enabled(); break;
            case "preserve-leading": PreserveLeading = ParseLeadingBreaks(value); break;
            case "preserve-leading-dots": PreserveLeading = Enabled() ? LeadingBreaks.Dot : LeadingBreaks.None; break;
            case "preserve-parameter-lines": PreserveParameterLines = Enabled(); break;
            case "preserve-argument-lines": PreserveArgumentLines = Enabled(); break;
            case "remove-unused-deconstructors": RemoveUnusedDeconstructors = Enabled(); break;
            case "expand-primary-constructors": ExpandPrimaryConstructors = Enabled(); break;
            case "rename-private-fields": RenamePrivateFields = Enabled(); break;
            case "rename-internal-fields": RenameInternalFields = Enabled(); break;
            case "rename-parameters": RenameParameters = Enabled(); break;
            default: throw new FormatException($"Unknown formatter option '{key}'.");
        }

        bool Enabled()
        {
            if (value is null)
                return true;
            if (bool.TryParse(value, out bool enabled))
                return enabled;
            throw new FormatException($"Invalid value '{value}' for --{key}.");
        }
    }
}
