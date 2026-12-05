using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Guide.Streaming;

/// <summary>The video codec of the stream.</summary>
public enum StreamCodec
{
    H264,
    Hevc,
}

/// <summary>Where the stream encodes the video: the best that the host has, the hardware, or the CPU.</summary>
public enum StreamEncoderChoice
{
    Auto,
    Hardware,
    Software,
}

/// <summary>
/// The ffmpeg encoder of the video of the stream. On macOS, the hardware encoder is VideoToolbox (h264_videotoolbox or
/// hevc_videotoolbox). It uses much less CPU than libx264 or libx265. HEVC needs HLS segments in fragmented MP4.
/// </summary>
/// <remarks>
/// The CPU always crops and scales the pictures. The pictures of the guide are small, so this needs almost no CPU.
/// </remarks>
public sealed record StreamEncoder(string Name, bool Hardware, StreamCodec Codec)
{
    /// <summary>The constant quality of VideoToolbox, from 1 to 100.</summary>
    private const string HardwareQuality = "50";

    /// <summary>True if the HLS segments are fragmented MP4 (for HEVC), false for MPEG-TS.</summary>
    public bool FragmentedMp4 => Codec == StreamCodec.Hevc;

    /// <summary>A text for the log, for example "H.264 with VideoToolbox (hardware)".</summary>
    public string Description => (Codec == StreamCodec.H264 ? "H.264" : "HEVC") +
                                 (Hardware ? " with VideoToolbox (hardware)" : $" with {Name} (software)");

    /// <summary>
    /// Chooses the encoder. Auto takes the hardware encoder if the host has it and it works, and else the software
    /// encoder. Hardware takes the hardware encoder, and uses the software encoder with a warning if it does not work.
    /// </summary>
    public static StreamEncoder Choose(StreamCodec codec, StreamEncoderChoice choice, ILogger logger)
    {
        var software = new StreamEncoder(codec == StreamCodec.H264 ? "libx264" : "libx265", false, codec);
        if (choice == StreamEncoderChoice.Software)
            return software;

        var hardware = new StreamEncoder(codec == StreamCodec.H264 ? "h264_videotoolbox" : "hevc_videotoolbox", true, codec);
        if (OperatingSystem.IsMacOS() && Works(hardware))
            return hardware;

        if (choice == StreamEncoderChoice.Hardware)
            logger.LogWarning("The hardware encoder {Hardware} does not work on this host. The stream uses {Software}.",
                hardware.Name, software.Name);
        return software;
    }

    /// <summary>The ffmpeg arguments of the video encoder, with a key frame each <paramref name="keyFrameInterval"/> pictures.</summary>
    public string[] Arguments(int keyFrameInterval, string bitrate, string bufferSize)
    {
        var keyFrames = keyFrameInterval.ToString();
        string[] tag = Codec == StreamCodec.Hevc ? ["-tag:v", "hvc1"] : [];
        if (Hardware)
            return ["-c:v", Name, "-q:v", HardwareQuality, "-realtime", "1", .. tag, "-pix_fmt", "yuv420p", "-g", keyFrames];

        return
        [
            "-c:v", Name, "-preset", "veryfast", "-tune", "zerolatency", .. tag, "-pix_fmt", "yuv420p", "-g", keyFrames,
            "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", bufferSize,
        ];
    }

    /// <summary>The ffmpeg arguments of the HLS segments: MPEG-TS, or fragmented MP4 for HEVC.</summary>
    public string[] SegmentArguments() =>
        FragmentedMp4 ? ["-hls_segment_type", "fmp4", "-hls_fmp4_init_filename", "init.mp4"] : [];

    /// <summary>The media type of a file of the stream.</summary>
    public static string MediaType(string name) => Path.GetExtension(name) switch
    {
        ".m3u8" => "application/vnd.apple.mpegurl",
        ".m4s" => "video/iso.segment",
        ".mp4" => "video/mp4",
        _ => "video/mp2t",
    };

    private static readonly Lazy<bool> TakesInputQueue = new(() => Succeeds(
        ["-hide_banner", "-loglevel", "error", "-thread_queue_size", "64", "-f", "lavfi", "-i", "anullsrc", "-t", "0.1",
            "-f", "null", "-"]));

    /// <summary>
    /// The ffmpeg arguments for the packet queue of the next input. Empty if ffmpeg does not have this option for an
    /// input: ffmpeg 9.1 has it only for an output, and stops with an error.
    /// </summary>
    public static string[] InputQueue(int packets) =>
        TakesInputQueue.Value ? ["-thread_queue_size", packets.ToString()] : [];

    private static readonly Lazy<bool> TakesShortestBuffer = new(() => Succeeds(
        ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "anullsrc", "-t", "0.1", "-shortest",
            "-shortest_buf_duration", "1", "-f", "null", "-"]));

    /// <summary>
    /// The ffmpeg arguments that make -shortest keep 1 second of packets, or empty if ffmpeg does not have the option
    /// (before ffmpeg 6.0). By default, ffmpeg keeps 10 seconds. With VideoToolbox, the first segment then comes about
    /// 12 seconds after the start, in place of 3 seconds.
    /// </summary>
    public static string[] ShortestBuffer() =>
        TakesShortestBuffer.Value ? ["-shortest_buf_duration", "1"] : [];

    /// <summary>True if ffmpeg is on the PATH and runs.</summary>
    public static bool IsAvailable() => Succeeds(["-hide_banner", "-version"]);

    /// <summary>True if ffmpeg encodes two small pictures with the encoder and its settings.</summary>
    private static bool Works(StreamEncoder encoder) => Succeeds(
        ["-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=black:size=320x240:rate=30,format=bgra",
            "-vf", "scale=160:120", "-frames:v", "2", .. encoder.Arguments(60, "1M", "2M"),
            "-f", "null", "-"]);

    /// <summary>True if ffmpeg runs with the arguments and ends without an error.</summary>
    private static bool Succeeds(string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("ffmpeg")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process == null)
                return false;
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                process.Kill();
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
