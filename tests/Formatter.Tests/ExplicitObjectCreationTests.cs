using Xunit;

namespace Formatter.Tests;

public class ExplicitObjectCreationTests
{
    [Fact]
    public void ExpandsBeforeVarAndPreservesArgumentsInitializersAndTrivia()
    {
        const string source = """
            using Items = System.Collections.Generic.List<int>;
            class C
            {
                readonly Items field = new(3) { 1 };
                public Items Property { get; } = new /* capacity */ (4);
                Items Build() => new(5);
                Items M()
                {
                    Items a = new(), b = new(2);
                    a = new();
                    return new();
                }
            }
            """;
        var formatted = CSharpFormatter.Format(source);
        foreach (var expected in new[] { "readonly Items field = new Items(3) { 1 }", "Property { get; } = new Items /* capacity */ (4)",
            "Build() => new Items(5)", "var a = new Items()", "var b = new Items(2)", "a = new Items()", "return new Items()" })
            Assert.Contains(expected, formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted));
    }

    [Fact]
    public void PreservesNullableValueConversionAndGenericNullability()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            class C<T> where T : new()
            {
                int? n = new();
                List<string?>? items = new();
                T Create() => new();
                void M() { int? local = new(); }
            }
            """;
        var formatted = CSharpFormatter.Format(source);
        Assert.Contains("int? n = new int()", formatted);
        Assert.Contains("List<string?>? items = new List<string?>()", formatted);
        Assert.Contains("T Create() => new T()", formatted);
        Assert.Contains("int? local = new int()", formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted));
    }

    [Fact]
    public void LeavesContextDependentExpressionsIntact()
    {
        const string source = """
            class C
            {
                void F(object x) {}
                void F<T>(T x) {}
                int? M(bool b) { F(new()); return b ? new() : default; }
            }
            """;
        Assert.Equal(source, CSharpFormatter.Format(source));
    }
}
