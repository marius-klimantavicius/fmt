using Xunit;

namespace Formatter.Tests;

public class FieldSpacingTests
{
    [Theory]
    [InlineData("void Read() {}")]
    [InlineData("C() {}")]
    [InlineData("int Value => count;")]
    [InlineData("event System.Action Changed;")]
    [InlineData("event System.Action Changed { add {} remove {} }")]
    [InlineData("class Nested {}")]
    [InlineData("delegate void Callback();")]
    public void SeparatesFieldGroupsOnBothSidesOfOtherMembers(string member)
    {
        const string before = "class C\r\n{\r\n    const int Limit = 3;\r\n    int count;\r\n    int size; // storage\r\n";
        const string comment = "    /// <summary>Member.</summary>\r\n    ";
        const string after = "    // Cached state\r\n    static readonly int cached;\r\n}";
        var source = before + comment + member + "\r\n" + after;
        var expected = before + "\r\n" + comment + member + "\r\n\r\n" + after;
        Assert.Equal(expected, CSharpFormatter.Format(source));
        Assert.Equal(expected, CSharpFormatter.Format(expected));
    }
}
