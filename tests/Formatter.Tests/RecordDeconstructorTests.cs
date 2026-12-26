using Xunit;

namespace Formatter.Tests;

public class RecordDeconstructorTests
{
    private const string Pair = """
        record Pair(int X, int Y)
        {
            public void Deconstruct(out int a, out int b)
            {
                a = this.X;
                b = Y;
            }
        }
        """;

    [Theory]
    [InlineData("record")]
    [InlineData("record struct")]
    public void RemovesOnlyTheUnusedTrivialOverload(string kind)
    {
        var source = $$"""
            {{kind}} R(int X, int Y)
            {
                public void Deconstruct(out int a) => a = X;

                /// <summary>Copies both components.</summary>
                [System.Obsolete]
                public void Deconstruct(out int a, out int b) => (a, b) = (X, Y);
            }
            class C { void M(R r) { r.Deconstruct(out _); } }
            """.Replace("\n", "\r\n");
        var expected = $$"""
            {{kind}} R(int X, int Y)
            {
                public void Deconstruct(out int a) => a = X;
            }
            class C { void M(R r) { r.Deconstruct(out _); } }
            """.Replace("\n", "\r\n");
        Assert.Equal(source, CSharpFormatter.Format(source));
        var actual = CSharpFormatter.Format(source, removeUnusedDeconstructors: true);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, CSharpFormatter.Format(actual, removeUnusedDeconstructors: true));
    }

    [Theory]
    [InlineData("r.Deconstruct(out _, out _);")]
    [InlineData("var (x, y) = r;")]
    [InlineData("int x, y; (x, y) = r;")]
    [InlineData("var ((x, y), z) = (r, 3);")]
    [InlineData("foreach (var (x, y) in new[] { r }) { }")]
    [InlineData("foreach (var ((x, y), z) in new[] { (r, 3) }) { }")]
    [InlineData("bool match = r is Pair(1, 2);")]
    [InlineData("int match = r switch { (1, 2) => 1, _ => 0 };")]
    [InlineData("D method = r.Deconstruct;")]
    [InlineData("var name = nameof(Pair.Deconstruct);")]
    [InlineData("dynamic value = r; value.Deconstruct(out int x, out int y);")]
    public void RetainsExplicitAndImplicitReferences(string use)
    {
        string source = Pair + "\ndelegate void D(out int a, out int b);\nclass C { void M(Pair r) { " + use + " } }"
            + "\nrecord Unused(int X) { public void Deconstruct(out int x) => x = X; }";
        var actual = CSharpFormatter.Format(source, removeUnusedDeconstructors: true);
        Assert.Contains("public void Deconstruct(out int a, out int b)", actual);
        Assert.DoesNotContain("public void Deconstruct(out int x)", actual);
    }

    [Theory]
    [InlineData("r.Deconstruct(out _, out _);")]
    [InlineData("var (x, y) = r;")]
    [InlineData("if (r is Pair(1, 2)) {}")]
    public void ProtectsPotentialUsesInInactiveBranches(string use)
    {
        string source = Pair + "\nclass C { void M(Pair r) {\n#if OPTIONAL\n" + use + "\n#endif\n} }";
        Assert.Contains("public void Deconstruct(out int a, out int b)", CSharpFormatter.Format(source, removeUnusedDeconstructors: true));
    }

    [Theory]
    [InlineData("class R { int X;\n\npublic void Deconstruct(out int x) => x = X; }")]
    [InlineData("record R(int X) { public void Deconstruct(out int x) => x = X + 1; }")]
    [InlineData("record R(int X) { public void Deconstruct(out int x) { x = X; Extra(); } void Extra() {} }")]
    [InlineData("record R(int X) { int this[int i] => X; public void Deconstruct(out int x) => x = this[X]; }")]
    [InlineData("interface I { void Deconstruct(out int x); } record R(int X) : I { public void Deconstruct(out int x) => x = X; }")]
    [InlineData("interface I { void Deconstruct(out int x); } record R { int X;\n\npublic void Deconstruct(out int x) => x = X; } record D : R, I;")]
    [InlineData("interface I { void Deconstruct(out int x); } record R(int X) : I { void I.Deconstruct(out int x) => x = X; }")]
    [InlineData("record R(int X) { public virtual void Deconstruct(out int x) => x = X; } record D(int X) : R(X) { public override void Deconstruct(out int x) => x = X; }")]
    [InlineData("record R(int X) { public void Deconstruct(out int x) => x = X; } class C { MissingType M; }")]
    public void RetainsOtherImplementationsContractsAndUnresolvedInput(string source) =>
        Assert.Equal(source, CSharpFormatter.Format(source, removeUnusedDeconstructors: true));
}
