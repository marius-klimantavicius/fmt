using Xunit;

namespace Formatter.Tests;

public class MemberOrderingTests
{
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
            ["public void Zed() { }", "public void Alpha() { }"],
            ["internal void Run() { }"],
            ["void Stop() { }"],
            ["protected internal int Value;", "private protected int Number => 1;", "protected void Reset() { }",
                "public event System.Action? Ready;", "public int this[int i] => i;", "~C() { }"],
            ["private struct Inner { }", "enum Last { A }"]
        ];
        static string Class(IEnumerable<string> members) => "class C\n{\n    " + string.Join("\n    ", members) + "\n}";
        var source = Class(groups.Reverse().SelectMany(group => group));
        Assert.Equal(source, CSharpFormatter.Format(source));
        Check(source, Class(groups.SelectMany(group => group)));
    }

    [Fact]
    public void OrdersNestedClassesAndRecordClassesIndependently()
    {
        const string members = "void M() {} int f;";
        const string ordered = "int f; void M() {}";
        foreach (var kind in new[] { "class", "record", "record class" })
            Check(kind + " C { " + members + " }", kind + " C { " + ordered + " }");
        foreach (var kind in new[] { "struct", "record struct", "interface" })
            Check(kind + " C { " + members + " }", kind + " C { " + members + " }");

        Check("struct Outer { class Inner { " + members + " } int z; }",
            "struct Outer { class Inner { " + ordered + " } int z; }");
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
            + attribute + " partial class C { }\npartial class C { void M() {} int f; }";
        Check(source, source);
        Check("[Other.NoReorder] class C { void M() {} int f; }", "[Other.NoReorder] class C { int f; void M() {} }");
    }

    [Fact]
    public void MovesDocumentationAttributesAndTrailingCommentsWithMembers()
    {
        const string method = "    /// <summary>Starts.</summary>\r\n    [A]\r\n    public void Start() {} // method";
        const string field = "    // Holds the count.\r\n    int count; // field";
        Check("class C\r\n{\r\n" + method + "\r\n\r\n" + field + "\r\n}",
            "class C\r\n{\r\n" + field + "\r\n\r\n" + method + "\r\n}");
        Check("class C { void M() {} // comment\n    int f; }", "class C { int f;\n    void M() {} // comment\n}");
    }

    [Fact]
    public void KeepsDirectivesAndInactiveSourceInPlace()
    {
        const string conditional = "#if FLAG\n    void A() {}\n#else\n    int B;\n#endif\n";
        Check("class C\n{\n    void M() {}\n    int f;\n" + conditional + "    void N() {}\n    void O() {}\n    int g;\n}",
            "class C\n{\n    int f;\n    void M() {}\n" + conditional + "    void N() {}\n    int g;\n    void O() {}\n}");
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
        const string source = "#if NATIVE\n[StructLayout(LayoutKind.Sequential)]\n#endif\nclass C { void M() {} int f; }";
        Check(source, source);
    }

    [Fact]
    public void SkipsGeneratedCodeWhenOrderingIsEnabled()
    {
        const string source = "// <auto-generated/>\nclass C { void M() {} int f; }";
        Check(source, source);
    }

    private static void Check(string source, string expected)
    {
        var actual = CSharpFormatter.Format(source, orderMembers: true);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, CSharpFormatter.Format(actual, orderMembers: true));
    }
}
