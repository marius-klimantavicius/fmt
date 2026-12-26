using Xunit;

namespace Formatter.Tests;

public class VariableDeclarationTests
{
    [Theory]
    [InlineData("uint a = 34, b = 0xff, c = 0b10_01;", "var a = 34U;\nvar b = 0xffU;\nvar c = 0b10_01U;")]
    [InlineData("long n = -42; ulong size = 6_000_000_000;", "var n = -42L; var size = 6_000_000_000UL;")]
    [InlineData("decimal n = 1.25; float ratio = -3.4e2;", "var n = 1.25M; var ratio = -3.4e2F;")]
    [InlineData("float n = 15, mask = 0xFF; decimal m = 0b101;", "var n = 15F;\nvar mask = 255F; var m = 5M;")]
    [InlineData("long min = (-9223372036854775808);", "var min = (-9223372036854775808L);")]
    [InlineData("uint a = Fetch(), b = 34;", "uint a = Fetch();\n\nvar b = 34U;")]
    [InlineData("uint a = 1u, b, c = 1 + 2;", "var a = 1u;\nuint b;\nuint c = 1 + 2;")]
    [InlineData("const long A = 1, B = A + 2;", "const long A = 1;\nconst long B = A + 2;")]
    [InlineData("using N = System.Decimal;\nN n = 2;", "var n = 2M;")]
    [InlineData("using System;\nvoid M() { using IDisposable a = Open(), b = Open(); }",
        "using System;\nvoid M() { using IDisposable a = Open();\nusing IDisposable b = Open(); }")]
    [InlineData("void M()\r\n{\r\n\tint a = F(1, 2), // first\r\n\t    b = a + 1; // second\r\n}",
        "void M()\r\n{\r\n\tint a = F(1, 2); // first\r\n\r\n\tvar b = a + 1; // second\r\n}")]
    [InlineData("class C\n{\n    /// Values.\n    [A] private static uint a = 1, b = 2;\n}",
        "class C\n{\n    /// Values.\n    [A] private static uint a = 1;\n    /// Values.\n    [A] private static uint b = 2;\n}")]
    [InlineData("for (uint i = 0; i < 10; i++) {}", "for (var i = 0U; i < 10; i++) {}")]
    [InlineData("int a = F(() => { int x = 1, y = x; return y; }), b = a;",
        "int a = F(() => { var x = 1;\nvar y = x; return y; });\n\nvar b = a;")]
    [InlineData("#if OTHER\nuint x = 0;\n#else\nuint a = 1, b = 2;\n#endif",
        "#if OTHER\nuint x = 0;\n#else\nvar a = 1U;\nvar b = 2U;\n#endif")]
    [InlineData("class C { public event System.Action A, B; }", "class C { public event System.Action A;\npublic event System.Action B; }")]
    [InlineData("int i = 34; double d = 2; const decimal x = 2;", "var i = 34; double d = 2; const decimal x = 2;")]
    [InlineData("float f = 2d; decimal d = 2m; ulong u = 2L;", "float f = 2d;\n\nvar d = 2m; ulong u = 2L;")]
    [InlineData("using var = System.Int32;\nclass C { void M() { float f = 2; } }", "class C { void M() { var f = 2F; } }")]
    public void RewritesDeclarationsOnce(string source, string expected)
    {
        Assert.Equal(expected, CSharpFormatter.Format(source));
        Assert.Equal(expected, CSharpFormatter.Format(expected));
    }

    [Theory]
    [InlineData("for (long i = 0, j = 1; i < j; i++) {}")]
    [InlineData("float f = -0; decimal d = -0;")]
    [InlineData("uint u = 4294967296; long l = 0x8000000000000000;")]
    [InlineData("class C<var> { void M() { uint n = 2; } }")]
    [InlineData("class C { uint Field = 2; }")]
    [InlineData("int a = 1,\n#if EXTRA\n b = 2,\n#endif\n c = 3;")]
    [InlineData("class C {\n#if OTHER\nstatic\n#endif\nuint a = 1, b = 2;\n}")]
    public void PreservesOtherTypesAndRestrictedContexts(string source) =>
        Assert.Equal(source, CSharpFormatter.Format(source));
}
