using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class SchemaTypeMapTests
{
    [Fact]
    public void MapsCanonicalTypesConsistently()
    {
        Assert.Equal("int", SchemaTypeMap.ToCSharp("int", true));
        Assert.Equal("long?", SchemaTypeMap.ToCSharp("LONG", false));
        Assert.Equal("number", SchemaTypeMap.ToTypeScript("long", true));
        Assert.Equal("number | undefined", SchemaTypeMap.ToTypeScript("int", false));
        Assert.Equal("Optional[bool]", SchemaTypeMap.ToPython("bool", false));
        Assert.Equal("str", SchemaTypeMap.ToPython("datetime", true));
    }

    [Fact]
    public void UnknownTypeFallsBackToString()
    {
        Assert.Equal("string", SchemaTypeMap.Canonical("mystery"));
        Assert.Equal("string", SchemaTypeMap.ToCSharp("mystery", true));
        Assert.Equal("str", SchemaTypeMap.ToPython("mystery", true));
    }
}
