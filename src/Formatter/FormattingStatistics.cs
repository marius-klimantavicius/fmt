namespace Formatter;

internal sealed class FormattingStatistics
{
    private readonly Dictionary<string, int> counts = [];

    public void Add(string operation, int count = 1)
    {
        if (count > 0)
            counts[operation] = counts.GetValueOrDefault(operation) + count;
    }

    public void Include(FormattingStatistics file)
    {
        foreach (var (operation, count) in file.counts)
            Add(operation, count);
    }

    public override string ToString() =>
        string.Join(", ", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}: {pair.Value}"));
}
