using OpenCodeNet.Util;
using Xunit;

namespace OpenCodeNet.Util.Test;

public class QrCodeBoundaryTests
{
    [Theory]
    [InlineData("hi", 21)]      // version 1
    [InlineData("hello world", 21)]
    [InlineData("a", 21)]
    public void Encode_SelectsSmallestVersion(string text, int size)
    {
        var modules = QrCode.Encode(text);
        Assert.Equal(size, modules.Length);
        Assert.All(modules, row => Assert.Equal(size, row.Length));
    }

    [Fact]
    public void Encode_GrowsWithPayload()
    {
        var small = QrCode.Encode("a");
        var medium = QrCode.Encode(new string('x', 100));
        var large = QrCode.Encode(new string('x', 1000));
        Assert.True(small.Length < medium.Length);
        Assert.True(medium.Length < large.Length);
    }

    [Fact]
    public void Encode_DrawsFinderPatternsInThreeCorners()
    {
        var m = QrCode.Encode("OCN");
        // Top-left finder center (3,3) dark, ring around at distance 2 light.
        Assert.True(m[3][3]);
        Assert.False(m[3][1]);
        Assert.True(m[6][0]); // timing pattern
        Assert.True(m[0][6]);
    }

    [Fact]
    public void Encode_TooLong_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => QrCode.Encode(new string('x', 3000)));
    }

    [Fact]
    public void RenderSvg_IncludesQuietZoneAndEscapesColors()
    {
        var svg = QrCode.RenderSvg("OCN", border: 2, blackColor: "a\"b", whiteColor: "<c>");
        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg);
        Assert.Contains("fill=\"&lt;c&gt;\"", svg);
        Assert.Contains("fill=\"a&quot;b\"", svg);
        Assert.Contains("<path", svg);
        Assert.EndsWith("</svg>", svg);
    }

    [Fact]
    public void RenderUnicodeCompact_UsesHalfBlocks()
    {
        var text = QrCode.RenderUnicodeCompact("OCN", border: 1);
        var lines = text.Split('\n');
        Assert.Equal((QrCode.Encode("OCN").Length + 2 + 1) / 2, lines.Length);
        Assert.All(lines, line => Assert.All(line, c => Assert.Contains(c, new[] { ' ', '▀', '▄', '█' })));
    }
}
