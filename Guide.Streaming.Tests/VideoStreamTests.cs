using Guide.Streaming;
using Xunit;

namespace Guide.Streaming.Tests;

public class VideoStreamTests
{
    [Fact]
    public void TvCropKeepsTheRowsAndMakesTheAreaNarrower()
    {
        var graph = VideoStream.VideoFilterGraph(480, new StreamCrop(64, 30, 672, 432), null);

        Assert.Equal("crop=672:432:64:30,scale=576:432:flags=lanczos,pad=640:480:32:24,setsar=1", graph);
    }

    [Fact]
    public void WideTvCropGivesA16By9Picture()
    {
        var graph = VideoStream.VideoFilterGraph(480, new StreamCrop(84, 30, 896, 432), null, 16.0 / 9);

        Assert.Equal("crop=896:432:84:30,scale=768:432:flags=lanczos,pad=854:480:43:24,setsar=1", graph);
    }

    [Fact]
    public void WideFullCropScalesAllThePictureTo854By480()
    {
        Assert.Equal("scale=854:480:flags=lanczos,setsar=1", VideoStream.VideoFilterGraph(480, null, null, 16.0 / 9));
    }

    [Fact]
    public void FullCropScalesAllThePicture()
    {
        Assert.Equal("scale=640:480:flags=lanczos,setsar=1", VideoStream.VideoFilterGraph(480, null, null));
    }

    [Fact]
    public void FfmpegFilterComesAfterTheCrop()
    {
        var graph = VideoStream.VideoFilterGraph(480, new StreamCrop(64, 30, 672, 432), "eq=saturation=1.3");

        Assert.StartsWith("crop=672:432:64:30,eq=saturation=1.3,scale=", graph);
    }

    [Fact]
    public void FiveFramesHaveTheSamplesOfOneSixthOfASecond()
    {
        // 30000 / 1001 pictures each second: 5 pictures are 1001 / 6000 s, which is 8008 samples at 48 kHz.
        var total = Enumerable.Range(0, 5).Sum(frame => VideoStream.SamplesOfFrame(frame));

        Assert.Equal(8008, total);
        Assert.All(Enumerable.Range(0, 100), frame => Assert.InRange(VideoStream.SamplesOfFrame(frame), 1601, 1602));
    }
}
