using Xunit;

namespace Formatter.Tests;

public class StyleCleanupTests
{
    [Fact]
    public void UsesVarWhenInferencePreservesTheBinding()
    {
        const string source = """
            class C
            {
                static void F(out int x) => x = 1;
                void M()
                {
                    C c = new C();
                    C target = new();
                    object boxed = 1;
                    foreach (char ch in "abc") {}
                    F(out int number);
                    (int left, int right) = (1, 2);
                }
            }
            """;
        var formatted = CSharpFormatter.Format(source);
        Assert.Contains("var c = new C()", formatted);
        Assert.Contains("var target = new C()", formatted);
        Assert.Contains("object boxed = 1", formatted);
        Assert.Contains("foreach (var ch", formatted);
        Assert.Contains("F(out var number)", formatted);
        Assert.Contains("(var left, var right)", formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted));
    }

    [Fact]
    public void RemovesUnusedImportsAndRedundantQualifiers()
    {
        const string source = """
            // Header
            using System.Text;
            using System;
            class C
            {
                int count;
                void Set(int count) { this.count = count; }
                int Get() => this.count;
                Type T => typeof(C);
            }
            """;
        var formatted = CSharpFormatter.Format(source);
        Assert.StartsWith("// Header\nusing System;", formatted);
        Assert.Contains("this.count = count", formatted);
        Assert.Contains("Get() => count", formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted));
    }

    [Theory]
    [InlineData("enum E { A,\n    B // last\n}", "B, // last")]
    [InlineData("int F(int x) => x switch { 0 => 1,\n    _ => 2 // last\n};", "2, // last")]
    [InlineData("int[] a = [1,\n    2 // last\n];", "2, // last")]
    [InlineData("int[] a = new[] { 1,\n    2 // last\n};", "2, // last")]
    public void AddsOneTrailingCommaBeforeComments(string source, string fragment)
    {
        var formatted = CSharpFormatter.Format(source);
        Assert.Contains(fragment, formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted));
    }

    [Fact]
    public void KeepsAnExplicitOutTypeThatSelectsAnOverload()
    {
        const string source = "class C { void F(out int x) => x = 1; void F(out long x) => x = 2L; void M() => F(out int number); }";
        Assert.Equal(source, CSharpFormatter.Format(source));
    }

    [Theory]
    [InlineData("record R(int X, int Y);", false)]
    [InlineData("record R(int X, int Y); class C { int M(R r) => r is (1, 2) ? 1 : 0; }", true)]
    [InlineData("record struct R(int X, int Y); class C { int M(R r) { var (x, y) = r; return x+y; } }", true)]
    public void ExpandsPositionalRecordsOnlyOnRequest(string source, bool needsDeconstruct)
    {
        Assert.Contains("R(int X, int Y)", CSharpFormatter.Format(source));
        var expanded = CSharpFormatter.Format(source, expandPrimaryConstructors: true);
        Assert.Contains("public R(int X, int Y)", expanded);
        Assert.Contains(source.StartsWith("record struct") ? "int X { get; set; }" : "int X { get; init; }", expanded);
        Assert.Equal(needsDeconstruct, expanded.Contains("void Deconstruct("));
        Assert.Equal(expanded, CSharpFormatter.Format(expanded, expandPrimaryConstructors: true));
    }

    [Fact]
    public void ExpandsCapturedParametersAndMovesInitializersInOrder()
    {
        const string source = "class C(int x) { int First = x++; public int P { get; } = x; int Get() => x; }";
        // Mutating an input in an initializer requires preserving captured storage.
        Assert.Contains("class C(int x)", CSharpFormatter.Format(source, expandPrimaryConstructors: true));
        var expanded = CSharpFormatter.Format(source.Replace("x++", "x + 1"), expandPrimaryConstructors: true);
        Assert.Contains("private int x;", expanded);
        Assert.Contains("public C(int x)", expanded);
        Assert.Contains("this.x = x;", expanded);
        Assert.Contains("First = x + 1;", expanded);
        Assert.Contains("P = x;", expanded);
        Assert.Equal(expanded, CSharpFormatter.Format(expanded, expandPrimaryConstructors: true));
    }
}
