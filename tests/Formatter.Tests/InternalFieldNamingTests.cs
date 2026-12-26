using Xunit;

namespace Formatter.Tests;

public class InternalFieldNamingTests
{
    [Fact]
    public void RenamesLowercaseInitialInternalFieldsAndTheirReferences()
    {
        const string source = """
            class C
            {
                internal int itemCount;
                internal int HTTPStatus;
                internal int MAX_COUNT;
                internal int _ready;
                internal static int retry_limit;
                internal readonly int read_only;
                internal readonly static int shared_value;
                internal const int fixed_limit = 5;
                private int myValue;
                protected internal int inherited;
                private protected int restricted;
                public int visible;

                internal int myProperty { get; set; }
                internal event System.Action changed;
            }
            class Consumer { object Read(C c) => new { Items = c.itemCount, Limit = C.retry_limit, Name = nameof(c.read_only) }; }
            """;
        var expected = source.Replace("itemCount", "_itemCount").Replace("retry_limit", "_retryLimit").Replace("read_only", "_readOnly");
        Assert.Equal(source, CSharpFormatter.Format(source));
        Assert.Equal(source.Replace("myValue", "_myValue"), CSharpFormatter.Format(source, renamePrivateFields: true));
        Assert.Equal(expected, CSharpFormatter.Format(source, renameInternalFields: true));
        Assert.Equal(expected, CSharpFormatter.Format(expected, renameInternalFields: true));
        Assert.Equal(expected.Replace("myValue", "_myValue"), CSharpFormatter.Format(source, renamePrivateFields: true, renameInternalFields: true));
    }

    [Fact]
    public void PreservesCollidingAndDynamicallyReferencedFields()
    {
        const string source = "class C { internal int itemCount;\ninternal int item_count;\ninternal int value;\ninternal int capacity; } class D { int Read(dynamic d) => d.value; }";
        Assert.Equal(source.Replace("capacity", "_capacity"), CSharpFormatter.Format(source, renameInternalFields: true));
    }
}
