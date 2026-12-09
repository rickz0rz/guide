using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using static Guide.Streaming.HttpJson;

namespace Guide.Streaming;

/// <summary>An area of the picture of the guide, in pixels.</summary>
public readonly record struct StreamCrop(int X, int Y, int Width, int Height);

/// <summary>The settings of a <see cref="VideoStream"/>.</summary>
public sealed record StreamSettings
{
    /// <summary>The TCP port of the HTTP server. It listens on all the addresses of the host.</summary>
    public int Port { get; init; } = 8091;

    /// <summary>The name of the channel in /channels.m3u.</summary>
    public string ChannelName { get; init; } = "Guide";

    /// <summary>The size of the pictures that the guide sends.</summary>
    public int PictureWidth { get; init; }

    public int PictureHeight { get; init; }

    /// <summary>The part of the picture that a TV shows, or null for all the picture.</summary>
    public StreamCrop? Crop { get; init; }

    /// <summary>The shape of the stream: 4 / 3 gives 640 by 480 pictures, and 16 / 9 gives 854 by 480 pictures.</summary>
    public double AspectRatio { get; init; } = 4.0 / 3;

    public VideoFilter Filter { get; init; } = VideoFilter.None;

    /// <summary>The video encoder, or null for H.264 with the best encoder of the host.</summary>
    public StreamEncoder? Encoder { get; init; }

    /// <summary>An ffmpeg filter graph for the pictures after the crop and before the scale, or null for none.</summary>
    public string? FfmpegFilter { get; init; }
}

/// <summary>
/// Streams the pictures of the guide as a live HLS video over HTTP, for example as a custom channel of Channels DVR.
/// ffmpeg encodes the pictures to H.264 (or HEVC) and the sound to AAC, and writes segments of 2 seconds. The HTTP
/// server gives the segments, the playlist of the stream (/stream.m3u8) and an M3U playlist of one channel
/// (/channels.m3u).
/// </summary>
/// <remarks>
/// <para>
/// The stream has 29.97 pictures each second, as NTSC video, in a picture that is 480 rows high. A 4:3 picture is 640
/// pixels wide, and a 16:9 picture is 854 pixels wide (see <see cref="OutputWidth"/>). A thread of the stream keeps the
/// clock. For each picture, it asks the guide for a picture (see <see cref="WaitForFrameRequest"/>), and the guide
/// sends it with <see cref="Submit"/>. If the picture does not come in time, the stream sends the last picture again.
/// </para>
/// <para>
/// With a crop, the stream shows the part of the picture that a TV of the time showed. Each row of that area stays
/// one row of the stream. The area gets the width of a picture of the aspect ratio with those rows, and black borders
/// fill the rest of the picture. The pixels of ESQ are narrower than square pixels, so the area becomes narrower.
/// </para>
/// <para>
/// For each picture, the stream takes the sound of 1/29.97 second from the <see cref="MusicQueue"/>. The sound goes to
/// the encoder with the picture, so the two stay together.
/// </para>
/// </remarks>
public sealed class VideoStream : IDisposable
{
    public const int OutputHeight = 480;
    public const double FramesPerSecond = 30000 / 1001.0;
    private const string PlaylistName = "stream.m3u8";

    /// <summary>The time that the stream waits for a picture before it sends the last picture again.</summary>
    private static readonly TimeSpan FrameWait = TimeSpan.FromMilliseconds(250);

    private readonly ILogger _logger;
    private readonly StreamSettings _settings;
    private readonly MusicQueue _music;
    private readonly IReadOnlyList<IStreamRequests> _requests;
    private readonly string _directory = Directory.CreateTempSubdirectory("guide-stream-").FullName;
    private readonly Process _ffmpeg;
    private readonly HttpListener _http = new();
    private readonly Thread _sender;

    // The sound goes to the encoder through this port. The sender adds an item for each picture that it sends.
    private readonly TcpListener _audioPort = new(IPAddress.Loopback, 0);
    private readonly BlockingCollection<long> _audioPlan = new();

    // The handshake with the guide: the sender asks for picture _requested, and the guide puts it in _submitted.
    private readonly object _frameLock = new();
    private readonly AutoResetEvent _requestEvent = new(false);
    private readonly AutoResetEvent _submitEvent = new(false);
    private readonly uint[] _submitted;
    private bool _hasSubmitted;
    private long _requested;

    private volatile VideoFilter _filter;
    private volatile bool _stopped;

    public VideoStream(StreamSettings settings, MusicQueue music, ILogger logger,
        IReadOnlyList<IStreamRequests>? requests = null)
    {
        _settings = settings;
        _music = music;
        _logger = logger;
        _requests = requests ?? [];
        _filter = settings.Filter;
        _submitted = new uint[settings.PictureWidth * settings.PictureHeight];

        var encoder = settings.Encoder ?? StreamEncoder.Choose(StreamCodec.H264, StreamEncoderChoice.Auto, logger);
        logger.LogInformation("The stream encodes {Encoder}.", encoder.Description);

        _audioPort.Start();
        new Thread(SendAudio) { IsBackground = true, Name = "Stream audio" }.Start();

        string[] arguments =
        [
            "-hide_banner", "-loglevel", "error",
            .. StreamEncoder.InputQueue(64),
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{settings.PictureWidth}x{settings.PictureHeight}",
            "-framerate", "30000/1001",
            "-i", "pipe:0",
            .. StreamEncoder.InputQueue(1024),
            "-f", "s16le", "-ar", MusicQueue.SampleRate.ToString(), "-ac", "2",
            "-i", $"tcp://127.0.0.1:{((IPEndPoint)_audioPort.LocalEndpoint).Port}",
            "-map", "0:v", "-map", "1:a",
            "-vf", VideoFilterGraph(settings.PictureHeight, settings.Crop, settings.FfmpegFilter, settings.AspectRatio),
            // The stream ends with the pictures, so that ffmpeg stops when the guide stops, also when it is killed.
            "-shortest",
            .. StreamEncoder.ShortestBuffer(),
            // A key frame each 2 seconds, the length of a segment.
            .. encoder.Arguments(60, "4M", "8M"),
            "-c:a", "aac", "-b:a", "128k",
            "-f", "hls", "-hls_time", "2", "-hls_list_size", "10",
            "-hls_flags", "delete_segments+independent_segments",
            .. encoder.SegmentArguments(),
            Path.Combine(_directory, PlaylistName),
        ];

        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardInput = true, UseShellExecute = false };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        _ffmpeg = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start.");

        _http.Prefixes.Add($"http://*:{settings.Port}/");
        _http.Start();
        _sender = new Thread(SendFrames) { IsBackground = true, Name = "Video stream" };
        _sender.Start();
        new Thread(Serve) { IsBackground = true, Name = "Video stream HTTP" }.Start();
        logger.LogInformation("Streaming on http://localhost:{Port}/{Playlist}. The playlist of the channel is " +
                              "http://<address of this host>:{Port}/channels.m3u.", settings.Port, PlaylistName, settings.Port);
    }

    /// <summary>The filter of the pictures. A change applies from the next picture.</summary>
    public VideoFilter Filter
    {
        get => _filter;
        set => _filter = value;
    }

    /// <summary>
    /// The width of the stream for an aspect ratio, as an even number: 640 for 4 / 3, and 854 for 16 / 9.
    /// </summary>
    public static int OutputWidth(double aspectRatio) => (int)Math.Round(OutputHeight * aspectRatio / 2) * 2;

    /// <summary>
    /// The ffmpeg filter graph from the picture of the guide to the picture of the stream: the crop of a TV, the filter
    /// of the options, and the scale.
    /// </summary>
    internal static string VideoFilterGraph(int pictureHeight, StreamCrop? crop, string? ffmpegFilter,
        double aspectRatio = 4.0 / 3)
    {
        var extra = ffmpegFilter != null ? ffmpegFilter + "," : "";
        var outputWidth = OutputWidth(aspectRatio);
        if (crop is not { } area)
            return $"{extra}scale={outputWidth}:{OutputHeight}:flags=lanczos,setsar=1";

        // Each row of the area stays one row of the stream (432 of 480 rows). The width of those rows at the aspect
        // ratio is narrower than the area, because the pixels of ESQ are narrower than square pixels.
        var innerHeight = Math.Min(OutputHeight, (int)Math.Round(area.Height * (double)OutputHeight / pictureHeight)) & ~1;
        var innerWidth = Math.Min(outputWidth, (int)Math.Round(innerHeight * aspectRatio)) & ~1;
        return $"crop={area.Width}:{area.Height}:{area.X}:{area.Y},{extra}" +
               $"scale={innerWidth}:{innerHeight}:flags=lanczos," +
               $"pad={outputWidth}:{OutputHeight}:{(outputWidth - innerWidth) / 2}:{(OutputHeight - innerHeight) / 2},setsar=1";
    }

    /// <summary>The number of samples (of each channel) of picture <paramref name="frame"/>: 1601 or 1602.</summary>
    internal static int SamplesOfFrame(long frame) =>
        (int)((frame + 1) * MusicQueue.SampleRate * 1001 / 30000 - frame * MusicQueue.SampleRate * 1001 / 30000);

    /// <summary>
    /// Waits until the stream asks for a picture. Gives the number of the picture: its time is the number divided by
    /// <see cref="FramesPerSecond"/>. False if no request came in the time.
    /// </summary>
    public bool WaitForFrameRequest(TimeSpan timeout, out long frame)
    {
        frame = -1;
        if (_stopped || !_requestEvent.WaitOne(timeout))
            return false;

        lock (_frameLock)
            frame = _requested;
        return true;
    }

    /// <summary>Sends a picture, as 0xAARRGGBB, row after row, with the size of the settings.</summary>
    public void Submit(ReadOnlySpan<uint> pixels)
    {
        lock (_frameLock)
        {
            pixels.CopyTo(_submitted);
            _hasSubmitted = true;
        }

        _submitEvent.Set();
    }

    public void Dispose()
    {
        _stopped = true;
        _http.Close();

        // The sender must stop before the pipe closes. If ffmpeg does not read, the sender cannot stop, so stop ffmpeg:
        // the write then fails, and the sender stops.
        if (!_sender.Join(TimeSpan.FromSeconds(2)))
        {
            _logger.LogWarning("ffmpeg does not read the pictures. The guide stops it.");
            try
            {
                _ffmpeg.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            _sender.Join(TimeSpan.FromSeconds(2));
        }

        // Close the two inputs of ffmpeg, so that it ends the stream and stops.
        _audioPlan.CompleteAdding();
        _audioPort.Stop();
        try
        {
            _ffmpeg.StandardInput.Close();
            if (!_ffmpeg.WaitForExit(5000))
                _ffmpeg.Kill();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
        }

        _ffmpeg.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Sends a picture to the encoder 29.97 times each second. For each picture, it asks the guide for a new picture,
    /// and waits for it a short time. After a pause of the host, it does not send the missed pictures in a burst.
    /// </summary>
    private void SendFrames()
    {
        var size = _settings.PictureWidth * _settings.PictureHeight;
        var latest = new uint[size];
        Array.Fill(latest, 0xFF00_0000u);
        var output = new uint[size];
        var stream = _ffmpeg.StandardInput.BaseStream;
        var clock = Stopwatch.StartNew();
        long frame = 0;
        long sent = 0;
        while (!_stopped)
        {
            var wait = frame / FramesPerSecond - clock.Elapsed.TotalSeconds;
            if (wait > 0)
                Thread.Sleep(TimeSpan.FromSeconds(wait));

            lock (_frameLock)
                _requested = frame;
            _requestEvent.Set();

            if (_submitEvent.WaitOne(FrameWait))
            {
                lock (_frameLock)
                {
                    if (_hasSubmitted)
                        _submitted.CopyTo(latest, 0);
                    _hasSubmitted = false;
                }
            }

            latest.CopyTo(output, 0);
            var filter = _filter;
            if (!filter.IsNone)
                filter.Apply(output, _settings.PictureWidth, _settings.PictureHeight, 1, frame);

            _audioPlan.Add(sent++);
            try
            {
                stream.Write(MemoryMarshal.AsBytes(output.AsSpan()));
                stream.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                if (e is IOException)
                    _logger.LogError("The video stream stopped: ffmpeg does not read the pictures.");
                return;
            }

            frame++;
            // After a pause, continue from the current time.
            var behind = clock.Elapsed.TotalSeconds - frame / FramesPerSecond;
            if (behind > 1)
                frame = (long)(clock.Elapsed.TotalSeconds * FramesPerSecond);
        }
    }

    /// <summary>Sends the sound to the encoder: for each picture of the stream, 1601 or 1602 samples of music.</summary>
    private void SendAudio()
    {
        try
        {
            using var client = _audioPort.AcceptTcpClient();
            var output = client.GetStream();
            var samples = new short[MusicQueue.SampleRate / 20 * 2];
            foreach (var frame in _audioPlan.GetConsumingEnumerable())
            {
                var span = samples.AsSpan(0, SamplesOfFrame(frame) * 2);
                _music.Read(span);
                output.Write(MemoryMarshal.AsBytes(span));
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // The encoder stopped.
        }
    }

    private void Serve()
    {
        while (!_stopped)
        {
            HttpListenerContext context;
            try
            {
                context = _http.GetContext();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            ThreadPool.QueueUserWorkItem(_ => Answer(context));
        }
    }

    private void Answer(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            var name = context.Request.Url?.AbsolutePath.TrimStart('/') ?? "";
            if (name == "music" || name.StartsWith("music/"))
            {
                AnswerMusic(context, name);
                return;
            }

            if (name.TrimEnd('/') == "filter")
            {
                AnswerFilter(context);
                return;
            }

            foreach (var requests in _requests)
            {
                if (name == requests.Prefix || name.StartsWith(requests.Prefix + "/"))
                {
                    requests.Answer(context, name);
                    return;
                }
            }

            if (name == "channels.m3u")
            {
                var host = context.Request.Headers["Host"] ?? $"localhost:{context.Request.LocalEndPoint.Port}";
                var channel = _settings.ChannelName;
                var playlist = "#EXTM3U\n" +
                               $"#EXTINF:-1 channel-id=\"guide\" tvg-name=\"{channel}\",{channel}\n" +
                               $"http://{host}/{PlaylistName}\n";
                Send(response, "audio/x-mpegurl", Encoding.UTF8.GetBytes(playlist));
                return;
            }

            // Only the files of the stream: a name without a directory.
            var path = Path.Combine(_directory, Path.GetFileName(name));
            if (name.Length == 0 || name.Contains('/') || !File.Exists(path))
            {
                response.StatusCode = 404;
                response.Close();
                return;
            }

            response.Headers["Cache-Control"] = name.EndsWith(".m3u8") ? "no-cache" : "max-age=60";
            Send(response, StreamEncoder.MediaType(name), File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or HttpListenerException or ObjectDisposedException)
        {
            // The client closed the connection, or ffmpeg deleted the segment.
            try
            {
                response.Abort();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// Answers a request that controls the music. Each answer that succeeds has the music queue as JSON.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>GET /music: the current file, the queue and the settings.</item>
    /// <item>POST /music: changes the settings, as JSON: {"loop": true, "volume": 0.5, "gap": 2}. Each value is optional.</item>
    /// <item>
    /// POST /music/queue: adds a file, or an array of files, as JSON: {"source": "/music/song.mp3", "next": false}.
    /// "next" puts the file first in the queue.
    /// </item>
    /// <item>POST /music/next: ends the current file. The next file starts.</item>
    /// <item>POST /music/stop: removes all the files from the queue, and ends the current file.</item>
    /// <item>DELETE /music/queue: removes all the files from the queue. The current file continues.</item>
    /// <item>DELETE /music/queue/{id}: removes one file from the queue.</item>
    /// </list>
    /// </remarks>
    private void AnswerMusic(HttpListenerContext context, string name)
    {
        var response = context.Response;
        try
        {
            var path = name.TrimEnd('/');
            var action = path == "music" ? "" : path["music/".Length..];
            switch (context.Request.HttpMethod, action)
            {
                case ("GET", "" or "queue"):
                    break;
                case ("POST", ""):
                {
                    using var document = ReadJson(context);
                    var root = document.RootElement;
                    if (root.TryGetProperty("loop", out var loop))
                        _music.Loop = loop.GetBoolean();
                    _music.Volume = ReadNumber(root, "volume", _music.Volume, 0, 4);
                    _music.Gap = TimeSpan.FromSeconds(ReadNumber(root, "gap", _music.Gap.TotalSeconds, 0, 60));
                    break;
                }
                case ("POST", "queue"):
                {
                    using var document = ReadJson(context);
                    var root = document.RootElement;
                    var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];
                    // Check all the files first, so that a request with an error adds none of them.
                    var files = items.Select(ReadFile).ToList();
                    foreach (var file in Enumerable.Reverse(files).Where(file => file.Next))
                        _music.Add(file.Source, next: true);
                    foreach (var file in files.Where(file => !file.Next))
                        _music.Add(file.Source);
                    break;
                }
                case ("POST", "next"):
                    _music.Skip();
                    break;
                case ("POST", "stop"):
                    _music.Stop();
                    break;
                case ("DELETE", "queue"):
                    _music.Clear();
                    break;
                case ("DELETE", var item) when item.StartsWith("queue/"):
                    if (!int.TryParse(item["queue/".Length..], out var id) || !_music.Remove(id))
                    {
                        SendError(response, 404, "The queue does not have this item.");
                        return;
                    }

                    break;
                default:
                    SendError(response, 404, "Use GET /music, POST /music, POST /music/queue, POST /music/next, " +
                                             "POST /music/stop or DELETE /music/queue[/id].");
                    return;
            }

            Send(response, "application/json", Encoding.UTF8.GetBytes(_music.ToJson()));
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            SendError(response, 400, e.Message);
        }
    }

    private static (string Source, bool Next) ReadFile(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("source", out var source) ||
            source.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(source.GetString()))
            throw new FormatException("Each file needs \"source\": a file or a URL.");

        var next = item.TryGetProperty("next", out var value) && value.GetBoolean();
        return (source.GetString()!, next);
    }

    /// <summary>
    /// Answers GET /filter, and POST /filter with JSON: {"filter": "composite,scanlines=0.4"} (see
    /// <see cref="VideoFilter"/>). Each answer that succeeds has the filter as JSON.
    /// </summary>
    private void AnswerFilter(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            switch (context.Request.HttpMethod)
            {
                case "GET":
                    break;
                case "POST":
                {
                    using var document = ReadJson(context);
                    if (!document.RootElement.TryGetProperty("filter", out var filter) ||
                        filter.ValueKind != JsonValueKind.String)
                        throw new FormatException("The request needs \"filter\": a text, for example \"scanlines\".");
                    Filter = VideoFilter.Parse(filter.GetString()!);
                    _logger.LogInformation("The filter of the stream is now {Filter}.", Filter.Text);
                    break;
                }
                default:
                    SendError(response, 404, "Use GET /filter or POST /filter.");
                    return;
            }

            using var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteString("filter", Filter.Text);
                json.WriteEndObject();
            }

            Send(response, "application/json", buffer.ToArray());
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            SendError(response, 400, e.Message);
        }
    }
}
