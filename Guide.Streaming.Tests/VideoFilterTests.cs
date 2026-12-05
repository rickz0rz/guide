using Guide.Streaming;
using Xunit;

namespace Guide.Streaming.Tests;

public class VideoFilterTests
{
    [Theory]
    [InlineData("", "none")]
    [InlineData("none", "none")]
    [InlineData("composite", "composite")]
    [InlineData("composite, scanlines", "composite,scanlines=0.5")]
    [InlineData("scanlines=0.4", "scanlines=0.4")]
    public void ParseGivesTheNormalText(string text, string expected)
    {
        Assert.Equal(expected, VideoFilter.Parse(text).Text);
    }

    [Theory]
    [InlineData("blur")]
    [InlineData("scanlines=2")]
    [InlineData("scanlines=x")]
    [InlineData("composite=1")]
    public void ParseRefusesAWrongFilter(string text)
    {
        Assert.Throws<FormatException>(() => VideoFilter.Parse(text));
    }

    [Fact]
    public void ScanlinesMakeTheSecondRowOfEachLineDarker()
    {
        var pixels = Enumerable.Repeat(0xFFC8C8C8u, 4 * 4).ToArray();

        VideoFilter.Parse("scanlines=0.5").Apply(pixels, 4, 4, 1, 0);

        Assert.Equal(0xFFC8C8C8u, pixels[0]);
        Assert.Equal(0xFF646464u, pixels[4]);
        Assert.Equal(0xFFC8C8C8u, pixels[8]);
        Assert.Equal(0xFF646464u, pixels[12]);
    }

    [Fact]
    public void CompositeKeepsAFlatGrayNearlyTheSame()
    {
        var pixels = Enumerable.Repeat(0xFF808080u, 64 * 2).ToArray();

        VideoFilter.Parse("composite").Apply(pixels, 64, 2, 1, 0);

        Assert.All(pixels, pixel =>
        {
            Assert.InRange((int)((pixel >> 16) & 0xFF), 0x7C, 0x84);
            Assert.InRange((int)((pixel >> 8) & 0xFF), 0x7C, 0x84);
            Assert.InRange((int)(pixel & 0xFF), 0x7C, 0x84);
        });
    }
}
