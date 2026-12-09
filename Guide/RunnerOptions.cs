using System.Globalization;
using Guide.Core.SDL;
using Guide.Streaming;

namespace Guide;

// The part of the picture that the stream shows: the area that a TV of the time showed, or all the picture.
public enum StreamCropMode
{
    Tv,
    Full,
}

public class RunnerOptions
{
    // The address of the Channels DVR server that supplies the listings.
    public string ChannelsDvrAddress { get; init; } = "http://192.168.0.195:8089";

    // When set, save a PNG of the window to this path and then quit.
    public string? ScreenshotPath { get; init; }

    // Show fixed sample listings in place of the listings of a server.
    public bool UseSampleListings { get; init; }

    // The time that the guide shows at the start, in place of the current time.
    public DateTime? StartTime { get; init; }

    // The number of screenshots to save, and the seconds between them.
    public int ScreenshotCount { get; init; } = 1;
    public double ScreenshotIntervalSeconds { get; init; } = 0.1;

    // The number of seconds to wait before the screenshot.
    public double ScreenshotDelaySeconds { get; init; } = 3;

    // The shape of the guide: 4:3 as ESQ, or 16:9 with wider columns.
    public GuideAspect Aspect { get; init; } = GuideAspect.Standard;

    // Run without a window, until Ctrl-C.
    public bool Headless { get; init; }

    // The HTTP port of the stream, or null for no stream.
    public int? StreamPort { get; init; }

    public string StreamName { get; init; } = "Guide";
    public VideoFilter StreamFilter { get; init; } = VideoFilter.None;
    public StreamCropMode StreamCrop { get; init; } = StreamCropMode.Tv;

    // The move of the area of a TV to the right, in pixels (negative: to the left).
    public int StreamCropShift { get; init; }

    public StreamEncoderChoice StreamEncoder { get; init; } = StreamEncoderChoice.Auto;
    public StreamCodec StreamCodec { get; init; } = StreamCodec.H264;
    public string? StreamFfmpegFilter { get; init; }

    // A playlist or a directory of audio files for the music of the stream, and the silence between two songs.
    public string? StreamAudio { get; init; }
    public double StreamAudioGapSeconds { get; init; }

    // A directory of images for the ads, and the time that each ad shows.
    public string? AdsDirectory { get; init; }
    public double AdSeconds { get; init; } = 180;

    // Read the options. A wrong value gives an ArgumentException with a message for the user.
    public static RunnerOptions Parse(string[] args)
    {
        var defaults = new RunnerOptions();
        var address = Environment.GetEnvironmentVariable("GUIDE_CHANNELS_DVR") ?? defaults.ChannelsDvrAddress;
        string? screenshotPath = null;
        var screenshotDelay = 3d;
        var useSampleListings = false;
        var screenshotCount = 1;
        var screenshotInterval = 0.1;
        DateTime? startTime = null;
        var headless = false;
        var aspect = GuideAspect.Standard;
        int? streamPort = null;
        var streamName = defaults.StreamName;
        var streamFilter = VideoFilter.None;
        var streamCrop = StreamCropMode.Tv;
        var streamCropShift = 0;
        var streamEncoder = StreamEncoderChoice.Auto;
        var streamCodec = StreamCodec.H264;
        string? streamFfmpegFilter = null;
        string? streamAudio = null;
        var streamAudioGap = 0d;
        string? adsDirectory = null;
        var adSeconds = defaults.AdSeconds;

        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            string Value() => i + 1 < args.Length
                ? args[++i]
                : throw new ArgumentException($"The option {option} needs a value.");

            switch (option)
            {
                case "--channels-dvr":
                    address = Value();
                    break;
                case "--screenshot":
                    screenshotPath = Path.GetFullPath(Value());
                    break;
                case "--screenshot-count":
                    screenshotCount = ParseInt(option, Value(), 1);
                    break;
                case "--screenshot-interval":
                    screenshotInterval = ParseDouble(option, Value(), 0);
                    break;
                case "--sample":
                    useSampleListings = true;
                    break;
                case "--time":
                    startTime = DateTime.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "--screenshot-delay":
                    screenshotDelay = ParseDouble(option, Value(), 0);
                    break;
                case "--aspect":
                    aspect = Value() switch
                    {
                        "4:3" => GuideAspect.Standard,
                        "16:9" => GuideAspect.Wide,
                        var other => throw new ArgumentException($"--aspect is 4:3 or 16:9, not {other}."),
                    };
                    break;
                case "--headless":
                    headless = true;
                    break;
                case "--stream":
                    streamPort = ParseInt(option, Value(), 1, 65535);
                    break;
                case "--stream-name":
                    streamName = Value();
                    break;
                case "--stream-filter":
                    try
                    {
                        streamFilter = VideoFilter.Parse(Value());
                    }
                    catch (FormatException e)
                    {
                        throw new ArgumentException(e.Message);
                    }

                    break;
                case "--stream-crop":
                    streamCrop = Value() switch
                    {
                        "tv" => StreamCropMode.Tv,
                        "full" => StreamCropMode.Full,
                        var other => throw new ArgumentException($"--stream-crop is tv or full, not {other}."),
                    };
                    break;
                case "--stream-crop-shift":
                    streamCropShift = ParseInt(option, Value(), -100, 100);
                    break;
                case "--stream-encoder":
                    streamEncoder = Value() switch
                    {
                        "auto" => StreamEncoderChoice.Auto,
                        "hardware" => StreamEncoderChoice.Hardware,
                        "software" => StreamEncoderChoice.Software,
                        var other => throw new ArgumentException(
                            $"--stream-encoder is auto, hardware or software, not {other}."),
                    };
                    break;
                case "--stream-codec":
                    streamCodec = Value() switch
                    {
                        "h264" => StreamCodec.H264,
                        "hevc" => StreamCodec.Hevc,
                        var other => throw new ArgumentException($"--stream-codec is h264 or hevc, not {other}."),
                    };
                    break;
                case "--stream-ffmpeg-filter":
                    streamFfmpegFilter = Value();
                    break;
                case "--stream-audio":
                    streamAudio = Path.GetFullPath(Value());
                    break;
                case "--stream-audio-gap":
                    streamAudioGap = ParseDouble(option, Value(), 0, 60);
                    break;
                case "--ads":
                    adsDirectory = Path.GetFullPath(Value());
                    if (!Directory.Exists(adsDirectory))
                        throw new ArgumentException($"The directory of the ads {adsDirectory} does not exist.");
                    break;
                case "--ad-seconds":
                    adSeconds = ParseDouble(option, Value(), 1);
                    break;
                default:
                    throw new ArgumentException($"{option} is not an option. The README tells the options.");
            }
        }

        return new RunnerOptions
        {
            ChannelsDvrAddress = address,
            ScreenshotPath = screenshotPath,
            ScreenshotDelaySeconds = screenshotDelay,
            UseSampleListings = useSampleListings,
            ScreenshotCount = screenshotCount,
            ScreenshotIntervalSeconds = screenshotInterval,
            StartTime = startTime,
            Aspect = aspect,
            Headless = headless,
            StreamPort = streamPort,
            StreamName = streamName,
            StreamFilter = streamFilter,
            StreamCrop = streamCrop,
            StreamCropShift = streamCropShift,
            StreamEncoder = streamEncoder,
            StreamCodec = streamCodec,
            StreamFfmpegFilter = streamFfmpegFilter,
            StreamAudio = streamAudio,
            StreamAudioGapSeconds = streamAudioGap,
            AdsDirectory = adsDirectory,
            AdSeconds = adSeconds
        };
    }

    private static int ParseInt(string option, string text, int minimum, int maximum = int.MaxValue)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value < minimum || value > maximum)
            throw new ArgumentException($"{option} needs a whole number from {minimum} to {maximum}, not {text}.");
        return value;
    }

    private static double ParseDouble(string option, string text, double minimum, double maximum = double.MaxValue)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            value < minimum || value > maximum)
            throw new ArgumentException($"{option} needs a number from {minimum} to {maximum}, not {text}.");
        return value;
    }
}
