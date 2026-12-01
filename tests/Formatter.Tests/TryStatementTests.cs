using Xunit;

namespace Formatter.Tests;

public class TryStatementTests
{
    [Theory]
    [InlineData("    try { await Task.WhenAll(server, requests); }\n    catch (OperationCanceledException) when (requests.IsCompletedSuccessfully) { }",
        "    try\n    {\n        await Task.WhenAll(server, requests);\n    }\n    catch (OperationCanceledException) when (requests.IsCompletedSuccessfully)\n    {\n    }")]
    [InlineData("try { A(); B(); } catch (IOException ex) { Log(ex); throw; } catch {} finally { Close(); }",
        "try\n{\n    A();\n    B();\n}\ncatch (IOException ex)\n{\n    Log(ex);\n    throw;\n}\ncatch\n{\n}\nfinally\n{\n    Close();\n}")]
    [InlineData("try { try { A(); } finally { B(); } C(); } finally { }",
        "try\n{\n    try\n    {\n        A();\n    }\n    finally\n    {\n        B();\n    }\n\n    C();\n}\nfinally\n{\n}")]
    [InlineData("try { A(); var b = B(); } catch { /* intentionally ignored */ }",
        "try\n{\n    A();\n\n    var b = B();\n}\ncatch\n{\n    /* intentionally ignored */\n}")]
    [InlineData("if (on) try { A(); } catch { } else B();",
        "if (on)\n{\n    try\n    {\n        A();\n    }\n    catch\n    {\n    }\n}\nelse\n{\n    B();\n}")]
    [InlineData("void M() { try { A(); } finally { } }",
        "void M() {\n    try\n    {\n        A();\n    }\n    finally\n    {\n    }\n}")]
    [InlineData("\ttry { A(); }\r\n\tcatch { // ignore\r\n\t}\r\n",
        "\ttry\r\n\t{\r\n\t\tA();\r\n\t}\r\n\tcatch\r\n\t{\r\n\t\t// ignore\r\n\t}\r\n")]
    [InlineData("try\n{\n#if DEBUG\n    Debug();\n#endif\n    A(); // done\n}\nfinally { B(); }",
        "try\n{\n#if DEBUG\n    Debug();\n#endif\n    A(); // done\n}\nfinally\n{\n    B();\n}")]
    public void ExpandsClausesInBothBraceModes(string source, string expected)
    {
        foreach (var removeBraces in new[] { false, true })
        {
            var formatted = CSharpFormatter.Format(source, removeBraces);
            Assert.Equal(expected, formatted);
            Assert.Equal(formatted, CSharpFormatter.Format(formatted, removeBraces));
        }
    }
}
