using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Formatter.Tests;

public class BracingTests
{
    [Theory]
    [InlineData("if (x) A(); else if (y) B(); else C();",
        "if (x)\n    A();\nelse if (y)\n    B();\nelse\n    C();")]
    [InlineData("if (x) A(); else if (y &&\n    z) B(); else C();",
        "if (x)\n    A();\nelse if (y && z)\n    B();\nelse\n    C();")]
    [InlineData("if (x) A(); else { B(); C(); }", "if (x)\n{\n    A();\n}\nelse { B(); C(); }")]
    [InlineData("if (x) A(); else B(@\"one\ntwo\");",
        "if (x)\n{\n    A();\n}\nelse\n{\n    B(@\"one\ntwo\");\n}")]
    [InlineData("for (;;) F();", "for (;;)\n    F();")]
    [InlineData("foreach (var (x, y) in pairs) F();", "foreach (var (x, y) in pairs)\n    F();")]
    [InlineData("await foreach (var x in xs) F();", "await foreach (var x in xs)\n    F();")]
    [InlineData("while (x) F();", "while (x)\n    F();")]
    [InlineData("do F(); while (x);", "do\n    F();\nwhile (x);")]
    [InlineData("do F(); while (x &&\n    y);", "do\n    F();\nwhile (x && y);")]
    [InlineData("if (x) if (y) A(); else B();", "if (x)\n{\n    if (y)\n        A();\n    else\n        B();\n}")]
    [InlineData("if (x /*a\nb*/) A(); // keep", "if (x /*a\nb*/)\n{\n    A(); // keep\n}")]
    [InlineData("if (x &&\r\n    y) // test\r\n    F();\r\n", "if (x && y) // test\r\n    F();\r\n")]
    [InlineData("if (x) { int y = 0; } else F();", "if (x) {\n    int y = 0;\n} else\n{\n    F();\n}")]
    [InlineData("if (x) { if (y) A(); } else B();", "if (x) {\n    if (y)\n        A();\n} else\n{\n    B();\n}")]
    public void AppliesInBothModes(string source, string expected)
    {
        Check(source, expected, false);
        Check(source, expected, true);
    }

    [Fact]
    public void EligibleBracesAreOptional()
    {
        const string source = "if (x) { A(); } else if (y) { B(); } else { C(); }";
        Check(source, "if (x) {\n    A();\n} else if (y) {\n    B();\n} else {\n    C();\n}", false);
        Check(source, "if (x)\n    A();\nelse if (y)\n    B();\nelse\n    C();", true);
    }

    [Theory]
    [InlineData("if (x) { A(); // keep\n} else { B(); }", "if (x)\n    A(); // keep\nelse\n    B();")]
    [InlineData("while (x)\r\n{\r\n\tF();\r\n}", "while (x)\r\n\tF();")]
    [InlineData("if (x)\n#if true\n    A();\n#else\n    B();\n#endif\n", "if (x)\n#if true\n    A();\n#else\n    B();\n#endif\n")]
    [InlineData("if (x) // header\n{\n    A(); // first\n}\nelse\n{\n    B();\n}\n",
        "if (x) // header\n    A(); // first\nelse\n    B();\n")]
    public void PreservesTrivia(string source, string expected) => Check(source, expected, true);

    private static void Check(string source, string expected, bool remove)
    {
        var actual = CSharpFormatter.Format(source, remove);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, CSharpFormatter.Format(actual, remove));
        Assert.Empty(CSharpSyntaxTree.ParseText(actual).GetDiagnostics());
    }
}
