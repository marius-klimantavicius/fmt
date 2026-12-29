using Xunit;

namespace Formatter.Tests;

public class ExpressionJoiningTests
{
    [Theory]
    [InlineData("{ 1, \"Other\" }", "{ 2, \"Unknown\" }", "{ 3, \"Trained\" }")]
    [InlineData("[1] = \"Other\"", "[2] = \"Unknown\"", "[3] = \"Trained\"")]
    public void KeepsDictionaryEntriesOnSeparateLines(string first, string second, string third)
    {
        const string header = "class C\r\n{\r\n\tstatic Dictionary<int, string> Levels =\r\n\t\tnew Dictionary<int, string>\r\n\t\t{\r\n";
        const string indent = "\t\t\t";
        const string end = ",\r\n\t\t};\r\n}";
        var expected = header + indent + first + ",\r\n" + indent + second + ",\r\n" + indent + third + end;
        Assert.Equal(expected, CSharpFormatter.Format(expected));
        Assert.Equal(expected, CSharpFormatter.Format(header + indent + first + ", " + second + ", " + third + end));
    }

    [Theory]
    [InlineData("var d = new D { { 1, 2 }, { 3, 4 } };")]
    [InlineData("var d = new D { { 1, 2 }, { 3, 4 },\n    { 5, 6 } };")]
    [InlineData("var d = new D\n{\n    { 1, 2 }, { 3, 4 } };")]
    [InlineData("var keys = new D\n{\n    { 1, 2 }, { 3, 4 }\n}.Keys;")]
    public void DictionaryWithSharedBraceLineCanStillJoin(string source)
    {
        Assert.DoesNotContain('\n', CSharpFormatter.Format(source));
    }

    [Theory]
    [InlineData(LeadingBreaks.None, false, false)]
    [InlineData(LeadingBreaks.Dot, true, false)]
    [InlineData(LeadingBreaks.Bool, false, true)]
    [InlineData(LeadingBreaks.Dot | LeadingBreaks.Bool, true, true)]
    public void PreservesSelectedLeadingOperators(LeadingBreaks selection, bool dot, bool boolean)
    {
        const string chain = "Source()\n    .Run();";
        const string condition = "return (a & b) != 0\n    || enabled\n    && ready;";
        var expected = (dot ? chain : "Source().Run();") + "\n"
            + (boolean ? condition : "return (a & b) != 0 || enabled && ready;");
        var formatted = CSharpFormatter.Format(chain + "\n" + condition, selection);
        Assert.Equal(expected, formatted);
        Assert.Equal(expected, CSharpFormatter.Format(formatted, selection));
    }

    [Theory]
    [InlineData("return a ||\n    b;", "return a\n    || b;")]
    [InlineData("return a &&  \r\n\tb ||\r\n\r\n\tc;", "return a\r\n\t&& b\r\n\r\n\t|| c;")]
    [InlineData("return a || // fallback\n    b;", "return a || // fallback\n    b;")]
    [InlineData("return a ||\n#if EXTRA\n    b\n#else\n    c\n#endif\n;", "return a ||\n#if EXTRA\n    b\n#else\n    c\n#endif\n;")]
    [InlineData("return a |\n    b;", "return a | b;")]
    [InlineData("return a\n    | b;", "return a | b;")]
    public void BooleanSelectionUsesLeadingLogicalOperators(string source, string expected)
    {
        var formatted = CSharpFormatter.Format(source, LeadingBreaks.Bool);
        Assert.Equal(expected, formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted, LeadingBreaks.Bool));
    }

    [Theory]
    [InlineData("result = await Poll(\n    poll,\n    printer,\n    cancellationToken);", "result = await Poll(\n    poll,\n    printer,\n    cancellationToken);")]
    [InlineData("result = await Poll(poll,\n    printer,\n    cancellationToken);", "result = await Poll(poll, printer, cancellationToken);")]
    [InlineData("Poll(\n    poll, printer,\n    token);", "Poll(poll, printer, token);")]
    [InlineData("Outer(Inner(\r\n\ta,\r\nb), c);", "Outer(Inner(\r\n\ta,\r\nb), c);")]
    [InlineData("Call(\n    a +\n        b,\n    c\n);", "Call(\n    a + b,\n    c\n);")]
    [InlineData("Call(\n    a);", "Call(\n    a);")]
    [InlineData("var c = new C(\n    a,\n    b);", "var c = new C(\n    a,\n    b);")]
    [InlineData("var c = new C(a,\n    b);", "var c = new C(a, b);")]
    [InlineData("Use(new(\n    a,\n    b));", "Use(new(\n    a,\n    b));")]
    [InlineData("class C : B { C() : base(\n    1,\n    2) {} }", "class C : B { C() : base(\n    1,\n    2) {} }")]
    [InlineData("class C() : B(\n    1,\n    2);", "class C() : B(\n    1,\n    2);")]
    public void PreservesArgumentLinesForCallsWithOneArgumentPerLine(string source, string expected)
    {
        var formatted = CSharpFormatter.Format(source, preserveArgumentLines: true);
        Assert.Equal(expected, formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted, preserveArgumentLines: true));
    }

    [Theory]
    [InlineData("void M(\n    int a,\n    int b\n) {}", "void M(\n    int a,\n    int b\n) {}")]
    [InlineData("class C { C(\n    int a) {} }", "class C { C(\n    int a) {} }")]
    [InlineData("void M(int a,\n    int b) {}", "void M(int a, int b) {}")]
    [InlineData("void M(\n    int a, int b) {}", "void M(int a, int b) {}")]
    [InlineData("M(\n    a,\n    b);", "M(a, b);")]
    [InlineData("Use((\n    int x,\n    int y) => x + y);", "Use((\n    int x,\n    int y) => x + y);")]
    public void PreservesParameterLinesIndependentlyOfArgumentLines(string source, string expected)
    {
        Assert.Equal(expected, CSharpFormatter.Format(source, preserveParameterLines: true));
        Assert.Equal(expected, CSharpFormatter.Format(expected, preserveParameterLines: true));
    }

    [Theory]
    [InlineData("var q = query\r\n\t.Where(x => x > 0)\r\n\t.OrderBy(x => x.Id);")]
    [InlineData("await Fetch()\n    .ConfigureAwait(false);")]
    public void PreservesBreaksBeforeLeadingDotsWhenEnabled(string source)
    {
        Assert.Equal(source, CSharpFormatter.Format(source, preserveLeadingDots: true));
        Assert.DoesNotContain('\n', CSharpFormatter.Format(source));
    }

    [Fact]
    public void JoinsInsideFluentCallsWhileKeepingTheChainLayout()
    {
        const string source = """
            builder.Services.AddHttpClient<Service>()
                .ConfigurePrimaryHttpMessageHandler(_ => new Handler
                {
                    Validate = Handler.Validate,
                })
                .ConfigureHttpClient((sp, client) =>
                {
                    var config = sp.Get<Config>();
                    client.Timeout = Get(
                        config);
                });
            """;
        var expected = source.Replace("Get(\n            config)", "Get(config)");
        Assert.Equal(expected, CSharpFormatter.Format(source, preserveLeadingDots: true));
        Assert.Equal(expected, CSharpFormatter.Format(expected, preserveLeadingDots: true));
    }

    [Theory]
    [InlineData("var n = a*\n   -b\n   +c;", "var n = a * -b + c;")]
    [InlineData("var n = a +\n    +b;", "var n = a + +b;")]
    [InlineData("var q = query\n    .Where(x => x > 0)\n    .ToArray();", "var q = query.Where(x => x > 0).ToArray();")]
    [InlineData("var n = F(\r\n    first,\r\n    G(second,\r\n        third));\r\n", "var n = F(first, G(second, third));\r\n")]
    [InlineData("int Total()\n    => first\n        + second;", "int Total() => first + second;")]
    [InlineData("var xs = new[]\n{\n    1,\n    2\n};", "var xs = new[] { 1, 2 };")]
    [InlineData("if (\n    ready &&\n    enabled\n) Run(\n    arg);", "if (ready && enabled)\n    Run(arg);")]
    [InlineData("var n = a + // reason\n    b;", "var n = a + // reason\n    b;")]
    [InlineData("var s = \"value\" +\n    @\"a\nb\";", "var s = \"value\" +\n    @\"a\nb\";")]
    [InlineData("var s = \"\"\"\n    one\n    two\n    \"\"\";", "var s = \"\"\"\n    one\n    two\n    \"\"\";")]
    [InlineData("var n = a +\n#if true\n    b\n#else\n    c\n#endif\n;", "var n = a +\n#if true\n    b\n#else\n    c\n#endif\n;")]
    [InlineData("Run(() =>\n{\n    First();\n    Second();\n});", "Run(() =>\n{\n    First();\n    Second();\n});")]
    public void JoinsExpressionWhitespace(string source, string expected) => Check(source, expected);

    [Theory]
    [InlineData("ready\n    ? A()\n    : B()")]
    [InlineData("ready ?\n    A() :\n    B()")]
    [InlineData("ready ?\n    A()\n    : B()")]
    [InlineData("ready\r\n\t? A() :\r\n\tB()")]
    public void PreservesTernaryWithOneOperandPerLine(string conditional)
    {
        var source = "var x = " + conditional + ";";
        Check(source, source);
        var nested = "return Wrap(" + conditional + ");";
        Check(nested, nested);
    }

    [Theory]
    [InlineData("Is(\n    ready)\n    ? A(x)\n    : B(y)")]
    [InlineData("Is(ready)\n    ? A(\n        x)\n    : B(y)")]
    [InlineData("Is(ready) ?\n    A(x) :\n    B(\n        y)")]
    [InlineData("Is(ready) ? A(x)\n    : B(y)")]
    [InlineData("Is(ready)\n    ? A(x) : B(y)")]
    public void AppliesNormalJoiningWhenTernaryOperandsWrapOrShareALine(string conditional) =>
        Check("var x = " + conditional + ";", "var x = Is(ready) ? A(x) : B(y);");

    [Fact]
    public void PreservesOneLockElementPropertyPerLine()
    {
        const string source = """
            Locks[i] = new LockElement
            {
                Offset = WireEncoding.U64(element[..8]),
                Length = WireEncoding.U64(element[8..16]),
                Flags = WireEncoding.U32(element[16..20]),
            };
            """;
        Check(source, source);
    }

    [Theory]
    [InlineData("var x = new T(1, 2, 3) { A = 1, B = 2 };", "var x = new T(1, 2, 3) { A = 1, B = 2 };")]
    [InlineData("var x = new T(1, 2, 3)\n    { A = 1, B = 2 };", "var x = new T(1, 2, 3)\n{\n    A = 1,\n    B = 2,\n};")]
    [InlineData("Build(new Item\n{\n    A = F(\n        x),\n    B = y\n});", "Build(new Item\n{\n    A = F(x),\n    B = y,\n});")]
    [InlineData("Item x = new()\n{\n    Child = { A = 1,\n              B = 2 }\n};", "Item x = new()\n{\n    Child =\n    {\n        A = 1,\n        B = 2,\n    },\n};")]
    [InlineData("var x = old with {\n    A = 1,\n    B = 2 };", "var x = old with\n{\n    A = 1,\n    B = 2,\n};")]
    [InlineData("var x = new { a,\n              b };", "var x = new\n{\n    a,\n    b,\n};")]
    [InlineData("var x = new Item\n{\n    A = 1, B = 2,\n    C = 3\n};", "var x = new Item\n{\n    A = 1,\n    B = 2,\n    C = 3,\n};")]
    [InlineData("\tItem x = new()\r\n\t\t{A=1,B=2};", "\tItem x = new()\r\n\t{\r\n\t\tA=1,\r\n\t\tB=2,\r\n\t};")]
    [InlineData("var x = new Item\n{ A = 1, /* units */ B = 2 // last\n};", "var x = new Item\n{\n    A = 1, /* units */\n    B = 2, // last\n};")]
    [InlineData("var x = new Item\n{};", "var x = new Item\n{\n};")]
    public void JoinsExpressionsAccordingToInitializerLayout(string source, string expected) => Check(source, expected);

    [Fact]
    public void KeepsLongPropertyValueWrappedWhenSplittingTheInitializer()
    {
        var value = new string('x', 216);
        var source = "var item = new Item\n{ A = F(\n        " + value + "), B = 2 };";
        var expected = "var item = new Item\n{\n    A = F(\n        " + value + "),\n    B = 2,\n};";
        Check(source, expected);
    }

    [Theory]
    [InlineData("var profile = type switch\n{\n    12 => Des3,\n    15 => Aes128Sha1,\n    _ => null,\n};",
        "var profile = type switch\n{\n    12 => Des3,\n    15 => Aes128Sha1,\n    _ => null,\n};")]
    [InlineData("return Use(type switch { 12 => Get(\n    type),\n    _ => null });",
        "return Use(type switch { 12 => Get(type),\n    _ => null, });")]
    [InlineData("var value = x switch\n{\n    1 => a, 2 => b,\n    _ => c\n};",
        "var value = x switch { 1 => a, 2 => b, _ => c };")]
    public void JoinsExpressionsAccordingToSwitchArmLayout(string source, string expected) => Check(source, expected);

    [Theory]
    [InlineData("try\n{\n}\ncatch (Exception exception) when (", ")\n{\n}")]
    [InlineData("switch (type)\n{\n    case int i when (", "):\n        break;\n}")]
    [InlineData("var profile = type switch { int i when (", ") => i, _ => 0 };")]
    public void UsesFirstConditionLineToFormatWhen(string prefix, string suffix)
    {
        const string condition = "Allows(\n        value)\n    && ready";
        var preserved = prefix + "\n    " + condition + suffix;
        Check(preserved, preserved.Replace("_ => 0 };", "_ => 0, };"));
        Check(prefix + condition + suffix, prefix + "Allows(value) && ready" + suffix);
    }

    [Fact]
    public void PreservesUnparenthesizedGuardWhileJoiningArmResult()
    {
        const string guard = "var x = value switch\n{\n    int i when\n        active\n        && enabled => ";
        const string tail = ",\n    _ => 0,\n};";
        Check(guard + "F(\n        i)" + tail, guard + "F(i)" + tail);
    }

    [Fact]
    public void PreservesInitializerWhenJoiningWouldAllowBraceRemoval()
    {
        var name = new string('a', 205);
        var source = "if (ready)\n{\n    x = new C\n    {\n        A = " + name + ",\n        B = 2\n    };\n}";
        Check(source, source.Replace("B = 2\n", "B = 2,\n"), remove: true);
    }

    [Theory]
    [InlineData("\n        ")]
    [InlineData(" ")]
    public void PrefersExplicitInterfaceSignatureOverItsArrowBody(string beforeArrow)
    {
        const string first = "    ValueTask IKerberosHttpSessions.StoreAsync(HttpListenerContext context, KerberosIdentity identity,";
        const string parameter = "CancellationToken cancellationToken)";
        const string body = "=> KerberosHttpSessionIdentity.StoreAsync(this, context, identity, cancellationToken);";
        Check("interface IStore\n{\n" + first + "\n        " + parameter + beforeArrow + body + "\n}",
            "interface IStore\n{\n" + first + " " + parameter + "\n        " + body + "\n}");
    }

    [Theory]
    [InlineData(225, " ")]
    [InlineData(226, "\n        ")]
    public void MeasuresBodyAfterJoiningSignature(int width, string beforeArrow)
    {
        const string signature = "    int Sum(int a, int b)";
        var name = new string('a', width - signature.Length - " => ;".Length);
        Check("class C\n{\n    int Sum(int a,\n        int b) => " + name + ";\n}",
            "class C\n{\n" + signature + beforeArrow + "=> " + name + ";\n}");
    }

    [Theory]
    [InlineData("class C\n{\n    [A]\n    void M<T>(T a,\n        T b)\n        where T : class\n    {\n    }\n}",
        "class C\n{\n    [A]\n    void M<T>(T a, T b)\n        where T : class\n    {\n    }\n}")]
    [InlineData("int Local(int a,\n    int b)\n    => a + b;", "int Local(int a, int b) => a + b;")]
    [InlineData("interface I { void M(int a,\n    int b); }", "interface I { void M(int a, int b); }")]
    [InlineData("int Local(int a, // keep\n    int b) => a + b;", "int Local(\n    int a, // keep\n    int b) => a + b;")]
    public void JoinsMethodDeclarations(string source, string expected) => Check(source, expected);

    [Theory]
    [InlineData("T Read<T>(T reader) where T : IReader, allows ref struct => reader;",
        "T Read<T>(T reader)\n    where T : IReader, allows ref struct\n    => reader;")]
    [InlineData("class C<T, U> where T : class where U : T, new() { }",
        "class C<T, U>\n    where T : class\n    where U : T, new()\n{ }")]
    [InlineData("delegate void Run<T, U>()\r\n\twhere T : class /* first */ where U : struct;",
        "delegate void Run<T, U>()\r\n\twhere T : class /* first */\r\n\twhere U : struct;")]
    [InlineData("interface I\n{\n    void M<T>() // reader\n        where T : IReader,\n            IDisposable;\n}",
        "interface I\n{\n    void M<T>() // reader\n        where T : IReader, IDisposable;\n}")]
    [InlineData("var q = from x in xs where x > 0 select x;", "var q = from x in xs where x > 0 select x;")]
    public void PlacesEachGenericConstraintClauseOnItsOwnLine(string source, string expected) => Check(source, expected);

    [Theory]
    [InlineData(225)]
    [InlineData(226)]
    public void PutsEachParameterOnItsOwnLineOnlyWhenTheSignatureStaysWrapped(int width)
    {
        const string header = "    void M(";
        const string tail = "int b, int c, int d);";
        var first = "int " + new string('a', width - header.Length - "int , ".Length - tail.Length);
        var source = header + first + ", int b,\n        int c, int d);";
        var expected = width == 225 ? header + first + ", " + tail
            : header + "\n        " + first + ",\n        int b,\n        int c,\n        int d);";
        Check("interface I\n{\n" + source + "\n}", "interface I\n{\n" + expected + "\n}");
    }

    [Fact]
    public void PreservesParameterSyntaxCommentsAndContinuationIndent()
    {
        const string source = "\tvoid Local((int X, int Y) pair, // coordinates\r\n\t\t[A] ref int value, /* limit */ int limit = 1) { }";
        const string expected = "\tvoid Local(\r\n\t\t(int X, int Y) pair, // coordinates\r\n\t\t[A] ref int value,\r\n\t\t/* limit */ int limit = 1) { }";
        Check(source, expected);
    }

    [Fact]
    public void KeepsLongSingleLineDeclarationsAndCallSiteWrapping()
    {
        var name = new string('a', 220);
        var signature = "void M(int " + name + ", int b, int c) { }";
        var call = "M(" + name + ", b,\n    c);";
        Check(signature + "\n" + call, signature + "\n" + call);
    }

    [Theory]
    [InlineData(225, true)]
    [InlineData(226, false)]
    public void MeasuresWholeOrdinaryLine(int width, bool fits)
    {
        const string prefix = "    var value = F(";
        const string suffix = "); // note";
        var name = new string('a', width - prefix.Length - suffix.Length);
        var source = prefix + "\n        " + name + suffix;
        Check(source, fits ? prefix + name + suffix : source);
    }

    [Theory]
    [InlineData(225, true)]
    [InlineData(226, false)]
    public void MeasuresConfigureAwaitAgainstOnlyTheLastLineOfTheCall(int width, bool fits)
    {
        const string call = "return await ExchangeAsync(response =>\n{\n    return Decode(response);\n}, payloadSize: ";
        const string suffix = ".ConfigureAwait(false);";
        var payload = new string('a', width - "}, payloadSize: )".Length - suffix.Length);
        var receiver = call + payload + ")";
        var source = receiver + "\n    " + suffix;
        Check(source, fits ? receiver + suffix : source);
    }

    [Fact]
    public void PreservesCommentBetweenReceiverAndConfigureAwait()
    {
        const string source = "await RunAsync(() =>\n{\n    Work();\n}) // keep\n    .ConfigureAwait(false);";
        Check(source, source);
    }

    [Fact]
    public void MeasuresTabsAtFourColumnStops()
    {
        var name = new string('x', 218);
        var source = "\tF(\n\t\t" + name + ");";
        Check(source, source); // 4 columns of indentation + 222 columns of code.
    }

    [Theory]
    [InlineData(226, true)]
    [InlineData(240, true)]
    [InlineData(241, false)]
    public void ExtendsOnlyToKeepAnUnbracedBody(int width, bool fits)
    {
        var name = new string('a', width - "    Run();".Length);
        var body = "    Run(\n        " + name + ");";
        var source = "while (ready)\n" + body;
        Check(source, fits ? "while (ready)\n    Run(" + name + ");" : "while (ready)\n{\n" + body + "\n}");
    }

    [Fact]
    public void WholeChainMustQualifyForTheException()
    {
        var name = new string('a', 221);
        var header = "if (Test(\n    " + name + "))";
        var body = "    Run(\n        " + name + ");";
        Check(header + "\n" + body + "\nelse\n    Skip();",
            "if (Test(" + name + "))\n    Run(" + name + ");\nelse\n    Skip();");
        Check(header + "\n" + body + "\nelse\n{\n    A();\n    B();\n}",
            header + "\n{\n" + body + "\n}\nelse\n{\n    A();\n    B();\n}");
    }

    [Fact]
    public void WiderJoinHonorsBraceMode()
    {
        var name = new string('a', 230);
        var source = "if (ok)\n{\n    Run(\n        " + name + ");\n}";
        Check(source, source);
        Check(source, "if (ok)\n    Run(" + name + ");", remove: true);
    }

    [Fact]
    public void CountsIndentationIntroducedByBraceRemoval()
    {
        var name = new string('a', 234);
        var source = "if (ready)\n{\nRun(\n" + name + ");\n}";
        Check(source, source, remove: true);
    }

    private static void Check(string source, string expected, bool remove = false)
    {
        var actual = CSharpFormatter.Format(source, remove);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, CSharpFormatter.Format(actual, remove));
    }
}
