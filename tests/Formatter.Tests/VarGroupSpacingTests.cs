using Xunit;

namespace Formatter.Tests;

public class VarGroupSpacingTests
{
    [Theory]
    [InlineData("var a = A();\nvar b = B();\nC();\nD();\nvar e = E();\nF();",
        "var a = A();\nvar b = B();\nC();\nD();\n\nvar e = E();\nF();")]
    [InlineData("Run();\n\n\nvar a = A();\n\nvar b = B();\n\nRun();",
        "Run();\n\n\nvar a = A();\n\nvar b = B();\n\nRun();")]
    [InlineData("void M()\r\n{\r\n\tRun();\r\n\tvar a = A();\r\n}", "void M()\r\n{\r\n\tRun();\r\n\r\n\tvar a = A();\r\n}")]
    [InlineData("Run(); // done\n// Read the next value.\nvar x = Read();",
        "Run(); // done\n\n// Read the next value.\nvar x = Read();")]
    [InlineData("Run(); var x = Read();", "Run();\n\nvar x = Read();")]
    [InlineData("Run();\nusing var f = Open();\nvar (x, y) = Pair();\nawait using var g = OpenAsync();",
        "Run();\n\nusing var f = Open();\nvar (x, y) = Pair();\nawait using var g = OpenAsync();")]
    [InlineData("if (on)\n{\n    var x = A();\n    Use(x);\n}\nvar y = B();",
        "if (on)\n{\n    var x = A();\n    Use(x);\n}\n\nvar y = B();")]
    [InlineData("switch (i)\n{\ncase 1:\n    var a = A();\n    break;\ncase 2:\n    B();\n    var b = B();\n    break;\n}",
        "switch (i)\n{\ncase 1:\n    var a = A();\n    break;\n\ncase 2:\n    B();\n\n    var b = B();\n    break;\n}")]
    [InlineData("Run();\nint i = 0;\nTry(out var value);\nvar copy = value;",
        "Run();\n\nvar i = 0;\nTry(out var value);\n\nvar copy = value;")]
    [InlineData("Run();\n#if true\nvar x = Read();\n#endif", "Run();\n#if true\n\nvar x = Read();\n#endif")]
    public void SeparatesOnlyTheStartOfAVarGroup(string source, string expected)
    {
        var formatted = CSharpFormatter.Format(source);
        Assert.Equal(expected, formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted));
    }
}
