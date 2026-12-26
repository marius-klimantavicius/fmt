using Xunit;

namespace Formatter.Tests;

public class NestedTypeSpacingTests
{
    [Theory]
    [InlineData("class Nested\n    {\n    }")]
    [InlineData("struct Nested\n    {\n    }")]
    [InlineData("interface Nested\n    {\n    }")]
    [InlineData("record Nested\n    {\n    }")]
    [InlineData("enum Nested\n    {\n        A, B,\n    }")]
    [InlineData("delegate void Nested(int a,\n        int b);")]
    public void SeparatesMultilineNestedTypeFromNeighbors(string nested)
    {
        const string start = "class Outer\n{\n    private enum GobType { Array, Slice }\n";
        const string end = "    int Count;\n}";
        Check(start + "    " + nested + "\n" + end, start + "\n    " + nested + "\n\n" + end);
    }

    [Fact]
    public void KeepsSingleLineEnumsTogetherAndDocumentationWithTheFollowingType()
    {
        const string enums = "class Outer\r\n{\r\n    private enum GobType { Array, Slice }\r\n    private enum ScalarId { Boolean = 1, Integer }";
        const string record = "    /// <summary>A field.</summary>\r\n    private sealed record Field\r\n    {\r\n    }\r\n}";
        Check(enums + "\r\n" + record, enums + "\r\n\r\n" + record);
    }

    [Fact]
    public void KeepsOrdinaryMembersAndTopLevelTypesAtTheirExistingSpacing()
    {
        const string source = "class A\n{\n    int Count;\n\n    void Work()\n    {\n    }\n}\nclass B {}";
        Check(source, source);
    }

    [Fact]
    public void SeparatesAdjacentMultilinePropertiesFromNeighbors()
    {
        const string first = "    int cached; // backing field";
        const string property = "    /// <summary>Cached count.</summary>\n    int Count\n    {\n        get; set;\n    }";
        const string expression = "    int Value => Count > 0\n        ? Count\n        : cached;";
        const string last = "    int Last => 0;";
        string[] members = [first, property, expression, last];
        Check("class C\n{\n" + string.Join("\n", members) + "\n}",
            "class C\n{\n" + string.Join("\n\n", members) + "\n}");
    }

    private static void Check(string source, string expected)
    {
        var formatted = CSharpFormatter.Format(source);
        Assert.Equal(expected, formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted));
    }
}
