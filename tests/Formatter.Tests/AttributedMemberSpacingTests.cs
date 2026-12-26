using Xunit;

namespace Formatter.Tests;

public class AttributedMemberSpacingTests
{
    [Theory]
    [InlineData("class")]
    [InlineData("struct")]
    public void SeparatesPropertyGroupsDuringRegularFormatting(string kind)
    {
        var header = kind + " C\n{\n";
        const string field = "    int count;\n";
        const string properties = "    int Count => count;\n    int Limit => 10;\n";
        const string comment = "    int Free => Limit - Count; // remaining slots\n";
        const string constructor = "    public C() {}\n";
        Check(header + field + properties + comment + constructor + "}",
            header + string.Join("\n", field, properties, comment, constructor) + "}");
    }

    [Fact]
    public void SeparatesAdjacentAttributedMethodsFromBothProperties()
    {
        string[] members =
        [
            "    public ulong Flags { get => nativeStatus.Flags; set => nativeStatus.Flags = value; }",
            "    [MethodImpl(MethodImplOptions.AggressiveInlining)]\n    internal void PrepareNativeArithmeticFlags() => Prepare();",
            "    [MethodImpl(MethodImplOptions.AggressiveInlining)]\n    internal void CommitNativeArithmeticFlags() => Commit();",
            "    public ulong FSBase { get; set; }"
        ];
        var source = members[0] + "\n" + members[1] + "\n\n" + members[2] + "\n" + members[3];
        Check("class C\n{\n" + source + "\n}", "class C\n{\n" + string.Join("\n\n", members) + "\n}");
    }

    [Fact]
    public void KeepsPropertyAttributesAndDocumentationTogether()
    {
        const string first = "interface I\r\n{\r\n    int First { get; } // first\r\n";
        const string property = "    /// <summary>Value.</summary>\r\n    [A]\r\n    [B] int Value { get; }\r\n";
        const string last = "    // Last member\r\n    int Last { get; }\r\n}";
        Check(first + property + last, first + "\r\n" + property + "\r\n" + last);
    }

    [Fact]
    public void KeepsSingleLineDeclarationsWithInlineAttributesTogether()
    {
        const string start = "class C\n{\n    [A] int First => 1;\n";
        const string middle = "    int Value { [A] get; set; }\n    [B] event System.Action Changed;\n    void M([A] int x) {}\n";
        const string end = "    [return: A] int Last() => 2;\n}";
        Check(start + middle + end, start + middle + end);
    }

    [Fact]
    public void PreservesLibraryImportSpacingAndSeparatesMultilineMethodBodies()
    {
        const string imports = "partial class X11\n{\n"
            + "    [LibraryImport(Lib)] private static partial int XUnmapWindow(nint display, nuint window);\n"
            + "    [LibraryImport(Lib)] private static partial int XMapRaised(nint display, nuint window);\n\n"
            + "    [LibraryImport(Lib)] private static partial int XIconifyWindow(nint display, nuint window, int screen);\n";
        const string multiline = "    [A] [B] void Flush()\n    {\n        Sync();\n    }\n";
        const string end = "    void Sync() {}\n}";
        Check(imports + multiline + end, imports + "\n" + multiline + "\n" + end);
    }

    private static void Check(string source, string expected)
    {
        Assert.Equal(expected, CSharpFormatter.Format(source));
        Assert.Equal(expected, CSharpFormatter.Format(expected));
    }
}
