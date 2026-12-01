using Xunit;

namespace Formatter.Tests;

public class ControlSpacingTests
{
    [Theory]
    [InlineData("if (a) A(); if (b) B(); C();",
        "if (a)\n    A();\nif (b)\n    B();\n\nC();")]
    [InlineData("if (a) A(); if (b) B(); else if (c) C(); else D(); if (e) E();",
        "if (a)\n    A();\n\nif (b)\n    B();\nelse if (c)\n    C();\nelse\n    D();\n\nif (e)\n    E();")]
    [InlineData("if (a) A();\n\n\nif (b) B();", "if (a)\n    A();\n\n\nif (b)\n    B();")]
    [InlineData("if (a) { A(); B(); }\nif (b) B();",
        "if (a) { A(); B(); }\n\nif (b)\n    B();")]
    [InlineData("while (a) A(); do B(); while (b); C();",
        "while (a)\n    A();\n\ndo\n    B();\nwhile (b);\n\nC();")]
    [InlineData("try {} catch (Foo) {} catch {} finally {} Run();",
        "try\n{\n}\ncatch (Foo)\n{\n}\ncatch\n{\n}\nfinally\n{\n}\n\nRun();")]
    [InlineData("try {} catch {}\nRun();",
        "try\n{\n}\ncatch\n{\n}\n\nRun();")]
    [InlineData("if (a) A(); // done\r\n// next\r\nvar b = Read();",
        "if (a)\r\n    A(); // done\r\n\r\n// next\r\nvar b = Read();")]
    [InlineData("void M()\n{\n    while (a) A();\n}", "void M()\n{\n    while (a)\n        A();\n}")]
    [InlineData("switch (k)\n{\ncase 1:\n    if (a) A();\n    break;\n}",
        "switch (k)\n{\ncase 1:\n    if (a)\n        A();\n\n    break;\n}")]
    [InlineData("for (;;) A(); foreach (var x in xs) B(); C();",
        "for (;;)\n    A();\n\nforeach (var x in xs)\n    B();\n\nC();")]
    [InlineData("await foreach (var (a, b) in pairs) { Use(a, b); }\nDone();",
        "await foreach (var (a, b) in pairs) {\n    Use(a, b);\n}\n\nDone();")]
    public void SeparatesCompletedStatements(string source, string expected) => Check(source, expected);

    [Theory]
    [InlineData("if (token == '[')\n    ParseClass();")]
    [InlineData("while (active)\n    Read();")]
    [InlineData("for (;;)\n    Read();")]
    [InlineData("foreach (var token in pattern)\n    Read(token);")]
    [InlineData("return token;")]
    public void SeparatesCommentsIntroducingSiblingStatements(string next)
    {
        const string setup = "var token = pattern[0];\npattern = pattern[1..];\n";
        const string comment = "// Continue parsing the chunk after a mismatch.\n";
        Check(setup + comment + next, setup + "\n" + comment + next);
    }

    [Theory]
    [InlineData("Run(); // done\r\n\t// Next step\r\n\t// is optional.\r\n\tNext();",
        "Run(); // done\r\n\r\n\t// Next step\r\n\t// is optional.\r\n\tNext();")]
    [InlineData("Run();\n/* Next\n   step */\n\nNext();", "Run();\n\n/* Next\n   step */\n\nNext();")]
    [InlineData("Run();\n#if true\n// Next step\nNext();\n#endif", "Run();\n#if true\n\n// Next step\nNext();\n#endif")]
    [InlineData("Run(); // done\nNext();", "Run(); // done\nNext();")]
    [InlineData("void M()\n{\n    // First step\n    Run();\n}", "void M()\n{\n    // First step\n    Run();\n}")]
    [InlineData("if (a)\n    A();\n// Next test\nif (b)\n    B();", "if (a)\n    A();\n\n// Next test\nif (b)\n    B();")]
    public void KeepsCommentsWithTheirStatements(string source, string expected) => Check(source, expected);

    [Theory]
    [InlineData("case 0:\ncase 1:\n    return 1;\n", "case 0:\ncase 1:\n    return 1;\n")]
    [InlineData("case 1:\n    Work(); break;\n", "case 1:\n    Work(); break;\n")]
    [InlineData("case 1:\ncase 2:\n    Work();\n    break;\n", "case 1:\ncase 2:\n    Work();\n    break;\n\n")]
    [InlineData("case 1:\n{\n    return 1;\n}\n", "case 1:\n{\n    return 1;\n}\n\n")]
    [InlineData("case 1:\n    return F(\n        1);\n", "case 1:\n    return F(1);\n")]
    [InlineData("case 1:\n    Work();\n    break; // done\n// fallback\n", "case 1:\n    Work();\n    break; // done\n\n// fallback\n")]
    [InlineData("case 1:\n    Work();\n    break;\n\n\n", "case 1:\n    Work();\n    break;\n\n\n")]
    public void SpacesCasesByTheFormattedBody(string section, string expected)
    {
        const string start = "switch (value)\n{\n";
        const string end = "default:\n    break;\n}";
        Check(start + section + end, start + expected + end);
    }

    [Fact]
    public void SeparatesMultilineBodyOnBothSides()
    {
        const string first = "switch (value)\n{\ncase 0:\n    break;\n";
        const string middle = "case 1:\ncase 2:\n    Work();\n    break;\n";
        const string last = "default:\n    break;\n}";
        Check(first + middle + last, first + "\n" + middle + "\n" + last);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public void SeparatesSectionsThroughTheLastMultilineBody(int multilineIndex)
    {
        string[] sections = ["case 0:", "case Kind.Array:\ncase Kind.Slice:", "case 2:", "case 3:", "default:"];
        for (int i = 0; i < sections.Length; i++)
            sections[i] += i == multilineIndex ? "\n    Work();\n    break;" : "\n    break;";

        const string start = "switch (value)\n{\n";
        var prefix = string.Join("\n\n", sections.Take(multilineIndex + 1));
        var tail = string.Join("\n", sections.Skip(multilineIndex + 1));
        var expected = tail.Length == 0 ? prefix : prefix + "\n\n" + tail;
        Check(start + string.Join("\n", sections) + "\n}", start + expected + "\n}");
    }

    [Fact]
    public void UsesLastMultilineBodyAndPreservesExistingGapsInTheTail()
    {
        const string start = "switch (value)\n{\ncase 0:\n    A();\n    break;";
        const string one = "case 1: break;";
        const string two = "case 2: break;";
        const string three = "case 3:\n    B();\n    break;";
        const string tail = "case 4:\ncase 5: break;\n\ncase 6: break;\ndefault: break;\n}";
        string[] sections = [start, one, two, three, tail];
        Check(string.Join("\n", sections), string.Join("\n\n", sections));
    }

    [Fact]
    public void SeparatesDefaultFromFollowingCaseUsingLocalLineEndings()
    {
        Check("switch (x)\r\n{\r\n    default:\r\n        A();\r\n        break; case 0: break;\r\n}",
            "switch (x)\r\n{\r\n    default:\r\n        A();\r\n        break;\r\n\r\n    case 0: break;\r\n}");
    }

    [Theory]
    [InlineData("switch (x) { case 1: break; }")]
    [InlineData("lock (gate) { Work(); }")]
    [InlineData("fixed (byte* p = bytes) { Work(); }")]
    [InlineData("checked { Work(); }")]
    [InlineData("unchecked { Work(); }")]
    [InlineData("unsafe { Work(); }")]
    [InlineData("using (var file = Open()) { Work(); }")]
    [InlineData("await using (var file = OpenAsync()) { Work(); }")]
    [InlineData("using (first)\nusing (second) { Work(); }")]
    public void SeparatesBlockFromNextStatement(string block) =>
        Check(block + "\nDone();", block + "\n\nDone();");

    [Theory]
    [InlineData("using var file = Open();")]
    [InlineData("await using var file = OpenAsync();")]
    [InlineData("using (file) Work();")]
    [InlineData("lock (gate) Work();")]
    [InlineData("fixed (byte* p = bytes) Work();")]
    [InlineData("var n = x switch { _ => 0 };")]
    [InlineData("var n = checked(x + 1);")]
    public void PreservesSpacingAfterDeclarationsExpressionsAndUnbracedBodies(string statement)
    {
        var source = statement + "\nDone();";
        Check(source, source);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("Prepare();\n", false)]
    [InlineData("using var scope = Open();\nawait WaitAsync();\n", true)]
    [InlineData("First();\n\nPrepare();\n", false)]
    [InlineData("First();\n \t\n// acquire the gate\nPrepare();\n", false)]
    [InlineData("First();\n\nPrepare();\nWait();\n", true)]
    [InlineData("Prepare(); Wait();\n", true)]
    [InlineData("Prepare();\nWait();\n\n", false)]
    public void SpacesTryAccordingToThePrecedingGroup(string setup, bool insert)
    {
        const string guarded = "try\n{\n    Run();\n}\nfinally\n{\n    Release();\n}";
        Check(setup + guarded, setup + (insert ? "\n" : "") + guarded);
    }

    [Fact]
    public void ANewSeparatorAfterAControlStartsANewSetupGroup()
    {
        const string guarded = "try\n{\n}\nfinally\n{\n}";
        Check("while (busy) Wait();\nPrepare();\n" + guarded, "while (busy)\n    Wait();\n\nPrepare();\n" + guarded);
    }

    [Fact]
    public void UsesFinalBraceAndExpressionLayoutForCompactIfs()
    {
        const string source = "if (a &&\n    b) { A(); }\nif (c) C();";
        Check(source, "if (a && b) {\n    A();\n}\n\nif (c)\n    C();");
        Check(source, "if (a && b)\n    A();\nif (c)\n    C();", removeBraces: true);
    }

    private static void Check(string source, string expected, bool removeBraces = false)
    {
        var formatted = CSharpFormatter.Format(source, removeBraces);
        Assert.Equal(expected, formatted);
        Assert.Equal(formatted, CSharpFormatter.Format(formatted, removeBraces));
    }
}
