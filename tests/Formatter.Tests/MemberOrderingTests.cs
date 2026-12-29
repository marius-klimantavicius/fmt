using Xunit;

namespace Formatter.Tests;

public class MemberOrderingTests
{
    [Theory]
    [InlineData(MemberOrdering.All)]
    [InlineData(MemberOrdering.Properties)]
    public void OrdersOnlyArrayBackedStaticReadOnlySpanPropertiesAsConstants(MemberOrdering ordering)
    {
        const string prefix = "using System;\nusing Bytes = System.ReadOnlySpan<byte>;\nclass C\n{\n";
        string[] members =
        [
            "    static readonly byte[] field = [];",
            "    const int Size = 2;",
            "    void Run() {}",
            "    static ReadOnlySpan<byte> Collection => [1, 2];",
            "    static ReadOnlySpan<byte> Cached => field;",
            "    static Bytes Inferred => new[] { (byte)1 };",
            "    ReadOnlySpan<byte> Instance => [1];",
            "    static global::System.ReadOnlySpan<byte> Typed { get => (new byte[] { 1 }); }",
            "    static int[] Array => [1];",
            "    static Bytes Sized => new byte[Size];",
            "    static Span<int> Mutable => new[] { 1 };",
            "    static Bytes FromCall => new byte[] { 1 }.AsSpan();",
            "    static Bytes Constructed => new Bytes(field);"
        ];
        int[] order = ordering == MemberOrdering.All
            ? [1, 3, 5, 7, 0, 4, 6, 8, 9, 10, 11, 12, 2]
            : [0, 1, 4, 6, 8, 9, 10, 11, 12, 2, 3, 5, 7];
        var formatted = CSharpFormatter.Format(prefix + string.Join('\n', members) + "\n}", ordering);
        Assert.Equal(order.Select(i => members[i]), formatted.Split('\n').Where(line => line.StartsWith("    ")));
        Assert.Equal(formatted, CSharpFormatter.Format(formatted, ordering));
    }

    [Fact]
    public void GathersOrdinaryPropertiesAfterSpanConstantsWhenThereIsNoMethodOrField()
    {
        const string source = "record R { int P => 1; static System.ReadOnlySpan<int> Data => [1]; }";
        Assert.Equal("record R { static System.ReadOnlySpan<int> Data => [1]; int P => 1; }",
            CSharpFormatter.Format(source, MemberOrdering.Properties));
    }

    [Fact]
    public void KeepsUnrelatedTypesNamedReadOnlySpanInThePropertyGroup()
    {
        const string source = "class ReadOnlySpan<T> { public static implicit operator ReadOnlySpan<T>(T[] a) => new ReadOnlySpan<T>(); } "
            + "class C { void M() {} static ReadOnlySpan<int> Data => new[] { 1 }; }";
        Assert.Contains("class C { static ReadOnlySpan<int> Data => new[] { 1 };\n\nvoid M()", CSharpFormatter.Format(source, MemberOrdering.Properties));
    }

    [Theory]
    [InlineData("public int Z => 0; int a; C() {} int b; C(int x) {} protected int A => 1;",
        "int a;\n\npublic int Z => 0; protected int A => 1;\n\nC() {}\n\nint b;\n\nC(int x) {}")]
    [InlineData("int f; void Z() {} int P => 1; int b; void A() {}",
        "int f;\n\nint P => 1;\n\nvoid Z() {}\n\nint b;\n\nvoid A() {}")]
    [InlineData("int P => 1; int a; int this[int i] => i; int b; class Nested {}",
        "int a;\n\nint this[int i] => i;\n\nint b;\n\nint P => 1; class Nested {}")]
    [InlineData("void Z() {} int P => 1; int Q => 2; void A() {}",
        "int P => 1; int Q => 2;\n\nvoid Z() {} void A() {}")]
    [InlineData("int P => 1; class Nested {} int Q => 2;", "int P => 1; class Nested {} int Q => 2;")]
    [InlineData("int A { get; } = 1; int B => 2; int f = 3; C() {} int g = 4; static int S { get; } = 5; int T { get; } = 6;",
        "int A { get; } = 1;\n\nint f = 3;\n\nint B => 2; static int S { get; } = 5;\n\nC() {}\n\nint g = 4;\n\nint T { get; } = 6;")]
    public void MovesOnlyPropertiesToTheFirstAvailableSlot(string members, string expected)
    {
        var source = "class C { " + members + " }";
        var formatted = CSharpFormatter.Format(source, MemberOrdering.Properties);
        Assert.Equal("class C { " + expected + " }", formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted, MemberOrdering.Properties));
    }

    [Theory]
    [InlineData(MemberOrdering.Properties)]
    [InlineData(MemberOrdering.All)]
    public void KeepsPropertySpacingAndSeparatesCommentsAndMemberGroups(MemberOrdering ordering)
    {
        const string field = "    int field; // backing field\r\n";
        const string methods = "    /// <summary>Start.</summary>\r\n    void Start() {}\r\n    void Stop() {}\r\n";
        const string compact = "    int A => 1;\r\n    int B => 2;\r\n\r\n\r\n    int C => 3;\r\n";
        const string documented = "    /// <summary>Count.</summary>\r\n    int Count => field;\r\n";
        const string trailing = "    int Total => field; // total\r\n";
        const string attributed = "    [Obsolete] int Old => field;\r\n";
        const string multiline = "    int Value\r\n    {\r\n        get; set;\r\n    }\r\n";
        const string plain = "    int Last => 0;\r\n";
        const string header = "class C\r\n{\r\n";
        var source = header + field + methods + compact + attributed + plain + documented + trailing + multiline + "}";
        var expected = header + string.Join("\r\n", field, compact + attributed + plain, documented, trailing, multiline, methods) + "}";
        Assert.Equal(expected, CSharpFormatter.Format(source, ordering));
        Assert.Equal(expected, CSharpFormatter.Format(expected, ordering));
    }

    [Theory]
    [InlineData("    // Backing value.\n\n    int B => 2;")]
    [InlineData("    int B => /* default */ 2;")]
    public void SeparatesCommentedPropertiesEvenWhenAlreadyOrdered(string property)
    {
        const string before = "class C\n{\n    int A => 1;\n";
        const string after = "\n    int C1 => 3;\n}";
        var source = before + property + after;
        var expected = before + "\n" + property + "\n" + after;
        Assert.Equal(expected, CSharpFormatter.Format(source));
        Assert.Equal(expected, CSharpFormatter.Format(source, MemberOrdering.Properties));
        Assert.Equal(expected, CSharpFormatter.Format(expected, MemberOrdering.Properties));
    }

    [Fact]
    public void AppliesTheLayoutAndKeepsSourceOrderWithinEachGroup()
    {
        string[][] groups =
        [
            ["private delegate void Callback();"],
            ["public const int Limit = 1;"],
            ["protected static readonly int Shared;"],
            ["int z;", "private readonly int a;"],
            ["internal int Z;", "public int A;"],
            ["int Count => 1;"],
            ["public int Size => 1;", "internal int Length => 1;"],
            ["static C() { }", "public C() { }"],
            ["~C() { }"],
            ["public void Dispose() { }", "protected virtual void Dispose(bool disposing) { }"],
            ["public void Zed() { }", "public void Alpha() { }"],
            ["internal void Run() { }"],
            ["void Stop() { }"],
            ["protected internal int Value;", "private protected int Number => 1;", "protected void Reset() { }",
                "public event System.Action? Ready;", "public int this[int i] => i;"],
            ["private struct Inner { }", "enum Last { A }"]
        ];
        static string Class(IEnumerable<string> members, params string[] blankBefore) =>
            "class C\n{\n" + string.Join("\n", members.Select(member => (blankBefore.Contains(member) ? "\n    " : "    ") + member)) + "\n}";
        var reversed = groups.Reverse().SelectMany(group => group);
        var source = Class(reversed);
        Assert.Equal(Class(reversed, "protected internal int Value;", "private protected int Number => 1;", "protected void Reset() { }",
            "internal int Z;", "private delegate void Callback();"), CSharpFormatter.Format(source));
        Check(source, Class(groups.SelectMany(group => group), "public const int Limit = 1;", "int Count => 1;", "static C() { }",
            "protected internal int Value;", "private protected int Number => 1;", "protected void Reset() { }"));
    }

    [Fact]
    public void GroupsDisposalMethodsAfterConstructorsWhenThereIsNoFinalizer()
    {
        const string header = "class C : IDisposable, IAsyncDisposable\n{\n";
        const string constructor = "    public C() {}\n";
        const string sync = "    void IDisposable.Dispose() {}\n";
        const string asyncMethod = "    ValueTask IAsyncDisposable.DisposeAsync() => DisposeAsyncCore();\n";
        const string asyncCore = "    protected virtual ValueTask DisposeAsyncCore() => default;\n";
        const string core = "    private void DisposeCore() {}\n";
        const string ordinary = "    public void Run() {}\n    public void DisposeConnection() {}\n";
        const string helpers = "    private static void Dispose(C other) {}\n    private void Dispose<T>() {}\n";
        Check(header + ordinary + asyncCore + helpers + sync + constructor + core + asyncMethod + "}",
            header + constructor + asyncCore + sync + core + asyncMethod + ordinary + helpers + "}");
    }

    [Fact]
    public void OrdersNestedClassesAndRecordClassesIndependently()
    {
        const string members = "void M() {}\n\nint f;";
        const string ordered = "int f;\n\nvoid M() {}";
        foreach (var kind in new[] { "class", "record", "record class" })
            Check(kind + " C { " + members + " }", kind + " C { " + ordered + " }");
        foreach (var kind in new[] { "struct", "record struct", "interface" })
            Check(kind + " C { " + members + " }", kind + " C { " + members + " }");

        Check("struct Outer { class Inner { " + members + " } int z; }",
            "struct Outer { class Inner { " + ordered + " }\n\nint z; }");
    }

    [Theory]
    [InlineData("record")]
    [InlineData("record class")]
    [InlineData("record struct")]
    [InlineData("readonly record struct")]
    public void OrdersDeclaredPropertiesInPositionalRecords(string kind)
    {
        var header = kind + " Sample(int First, int Second)\n{\n";
        const string field = "    static int count;\n\n";
        const string method = "    public int Read() => First + Second;\n";
        const string property = "    public int Total => Read();\n";
        var source = header + field + method + property + "}";
        var expected = header + field + property + "\n" + method + "}";
        Assert.Equal(expected, CSharpFormatter.Format(source, MemberOrdering.Properties));
        Assert.Equal(expected, CSharpFormatter.Format(expected, MemberOrdering.Properties));
    }

    [Fact]
    public void RespectsFixedOrderOnAnotherRecordStructPart()
    {
        const string source = "[StructLayout(LayoutKind.Sequential)] partial record struct R;\n"
            + "partial record struct R { int Read() => 1; int Value => Read(); }";
        Assert.Equal(source, CSharpFormatter.Format(source, MemberOrdering.Properties));
    }

    [Theory]
    [InlineData("[StructLayout(LayoutKind.Sequential)]")]
    [InlineData("[global::System.Runtime.InteropServices.ExtendedLayoutAttribute]")]
    [InlineData("[System.Runtime.InteropServices.ComImport]")]
    [InlineData("[type: JetBrains.Annotations.NoReorderAttribute]")]
    [InlineData("[Keep]")]
    [InlineData("[Interop::StructLayout]")]
    [InlineData("[KeepShort]")]
    public void FixedOrderAppliesAcrossPartialDeclarations(string attribute)
    {
        var source = "using Keep = JetBrains.Annotations.NoReorderAttribute;\n"
            + "using Interop = System.Runtime.InteropServices;\n"
            + "using KeepShortAttribute = JetBrains.Annotations.NoReorderAttribute;\n"
            + attribute + " partial class C { }\npartial class C { void M() {}\n\nint f; }";
        Check(source, source);
        Check("[Other.NoReorder] class C { void M() {}\n\nint f; }", "[Other.NoReorder] class C { int f;\n\nvoid M() {} }");
    }

    [Fact]
    public void MovesDocumentationAttributesAndTrailingCommentsWithMembers()
    {
        const string method = "    /// <summary>Starts.</summary>\r\n    [A]\r\n    public void Start() {} // method";
        const string field = "    // Holds the count.\r\n    int count; // field";
        Check("class C\r\n{\r\n" + method + "\r\n\r\n" + field + "\r\n}",
            "class C\r\n{\r\n" + field + "\r\n\r\n" + method + "\r\n}");
        Check("class C { void M() {} // comment\n    int f; }", "class C { int f;\n\n    void M() {} // comment\n}");
    }

    [Fact]
    public void KeepsDirectivesAndInactiveSourceInPlace()
    {
        const string conditional = "#if FLAG\n    void A() {}\n#else\n    int B;\n#endif\n";
        Check("class C\n{\n    void M() {}\n    int f;\n" + conditional + "    void N() {}\n    void O() {}\n    int g;\n}",
            "class C\n{\n    int f;\n\n    void M() {}\n" + conditional.Replace("#else\n", "#else\n\n")
                + "\n    void N() {}\n\n    int g;\n\n    void O() {}\n}");
    }

    [Fact]
    public void PreservesStaticAndInstanceInitializationOrderIndependently()
    {
        const string source = """
            class C
            {
                public void Run() {}
                public int A { get; } = Next();
                private int b = Next();
                public static event System.Action Ready = Create();
                static readonly int Z = Next();
                const int Limit = 1;
            }
            """;
        const string expected = """
            class C
            {
                const int Limit = 1;

                public int A { get; } = Next();

                private int b = Next();

                public void Run() {}
                public static event System.Action Ready = Create();

                static readonly int Z = Next();
            }
            """;
        Check(source, expected);
    }

    [Fact]
    public void PreservesAClassWithAConditionalLayoutAttribute()
    {
        const string source = "#if NATIVE\n[StructLayout(LayoutKind.Sequential)]\n#endif\nclass C { void M() {}\n\nint f; }";
        Check(source, source);
    }

    [Fact]
    public void SkipsGeneratedCodeWhenOrderingIsEnabled()
    {
        const string source = "// <auto-generated/>\nclass C { void M() {}\n\nint f; }";
        Check(source, source);
    }

    private static void Check(string source, string expected)
    {
        var actual = CSharpFormatter.Format(source, orderMembers: true);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, CSharpFormatter.Format(actual, orderMembers: true));
    }
}
