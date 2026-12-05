using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Guide.Streaming;

/// <summary>
/// A queue of audio files for the sound of the stream. A thread decodes the current file with ffmpeg to 16-bit stereo
/// samples at 48 kHz, and keeps one second of them. The stream takes the samples of each picture with <see cref="Read"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>With <see cref="Loop"/>, a file that ends goes to the end of the queue again.</item>
/// <item>A file that gives no sound leaves the queue, also with the loop.</item>
/// <item><see cref="Gap"/> puts silence between two files.</item>
/// <item>When the buffer has no samples, for example before the first file starts, the stream gets silence.</item>
/// </list>
/// </remarks>
public sealed class MusicQueue : IDisposable
{
    public const int SampleRate = 48_000;

    /// <summary>The samples that the decoder keeps: one second of stereo sound.</summary>
    private const int BufferSamples = SampleRate * 2;

    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly short[] _buffer = new short[BufferSamples];
    private readonly List<Item> _queue = [];
    private readonly Thread _decoder;

    private int _start;
    private int _count;
    private int _nextId = 1;
    private Item? _current;
    private Process? _process;

    // A skip adds 1. The decoder stops a file when this number changes.
    private int _version;

    // The value of _version after the last stop. A file that started before it does not go to the queue again.
    private int _stopVersion;
    private bool _stopped;
    private TimeSpan _gap;
    private bool _loop;
    private double _volume = 1;

    // The gain of the last sample, which moves to the volume a little at a time, so that a change does not click.
    private double _gain = 1;

    public MusicQueue(ILogger logger)
    {
        _logger = logger;
        _decoder = new Thread(Decode) { IsBackground = true, Name = "Music decoder" };
        _decoder.Start();
    }

    private sealed record Item(int Id, string Source);

    /// <summary>True to put a file that ends at the end of the queue again.</summary>
    public bool Loop
    {
        get { lock (_lock) return _loop; }
        set { lock (_lock) _loop = value; }
    }

    /// <summary>The silence between two files.</summary>
    public TimeSpan Gap
    {
        get { lock (_lock) return _gap; }
        set { lock (_lock) _gap = value < TimeSpan.Zero ? TimeSpan.Zero : value; }
    }

    /// <summary>The volume of the music, from 0 to 4. 1 is the volume of the files.</summary>
    public double Volume
    {
        get { lock (_lock) return _volume; }
        set { lock (_lock) _volume = Math.Clamp(value, 0, 4); }
    }

    /// <summary>Adds a file at the end of the queue, or first with <paramref name="next"/>. Gives the id of the item.</summary>
    public int Add(string source, bool next = false)
    {
        lock (_lock)
        {
            var item = new Item(_nextId++, source);
            if (next)
                _queue.Insert(0, item);
            else
                _queue.Add(item);
            Monitor.PulseAll(_lock);
            return item.Id;
        }
    }

    /// <summary>Removes an item from the queue. False if the queue does not have it.</summary>
    public bool Remove(int id)
    {
        lock (_lock)
            return _queue.RemoveAll(item => item.Id == id) > 0;
    }

    /// <summary>Removes all the items from the queue. The current file continues.</summary>
    public void Clear()
    {
        lock (_lock)
            _queue.Clear();
    }

    /// <summary>Ends the current file. The next file of the queue starts.</summary>
    public void Skip() => End(stop: false);

    /// <summary>Removes all the items from the queue, and ends the current file.</summary>
    public void Stop() => End(stop: true);

    private void End(bool stop)
    {
        Process? process;
        lock (_lock)
        {
            _version++;
            if (stop)
            {
                _queue.Clear();
                _stopVersion = _version;
            }

            _start = 0;
            _count = 0;
            process = _process;
            Monitor.PulseAll(_lock);
        }

        Kill(process);
    }

    /// <summary>
    /// Fills the output (left, right, ...) with the next samples. If the buffer does not have enough samples, the rest
    /// of the output is silence.
    /// </summary>
    public void Read(Span<short> output)
    {
        double volume;
        int taken;
        lock (_lock)
        {
            volume = _volume;
            taken = Math.Min(_count, output.Length & ~1);
            var first = Math.Min(taken, BufferSamples - _start);
            _buffer.AsSpan(_start, first).CopyTo(output);
            _buffer.AsSpan(0, taken - first).CopyTo(output[first..]);
            _start = (_start + taken) % BufferSamples;
            _count -= taken;
            Monitor.PulseAll(_lock);
        }

        output[taken..].Clear();

        // Move the gain to the volume in about 50 ms.
        var step = 1.0 / (SampleRate * 0.05);
        for (var i = 0; i < output.Length; i += 2)
        {
            _gain += Math.Clamp(volume - _gain, -step, step);
            if (_gain == 1)
                continue;
            output[i] = Scale(output[i], _gain);
            output[i + 1] = Scale(output[i + 1], _gain);
        }
    }

    /// <summary>The current file, the queue and the settings, as JSON.</summary>
    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            lock (_lock)
            {
                json.WriteStartObject();
                if (_current == null)
                {
                    json.WriteNull("current");
                }
                else
                {
                    json.WritePropertyName("current");
                    WriteItem(json, _current);
                }

                json.WriteStartArray("queue");
                foreach (var item in _queue)
                    WriteItem(json, item);
                json.WriteEndArray();
                json.WriteBoolean("loop", _loop);
                json.WriteNumber("volume", _volume);
                json.WriteNumber("gap", _gap.TotalSeconds);
                json.WriteEndObject();
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _stopped = true;
            Monitor.PulseAll(_lock);
        }

        Skip();
        _decoder.Join(TimeSpan.FromSeconds(2));
    }

    private static void WriteItem(Utf8JsonWriter json, Item item)
    {
        json.WriteStartObject();
        json.WriteNumber("id", item.Id);
        json.WriteString("source", item.Source);
        json.WriteEndObject();
    }

    private static short Scale(short sample, double gain) =>
        (short)Math.Clamp((int)Math.Round(sample * gain), short.MinValue, short.MaxValue);

    /// <summary>Decodes the files of the queue, one after the other, until the queue stops.</summary>
    private void Decode()
    {
        while (true)
        {
            Item item;
            int version;
            lock (_lock)
            {
                while (!_stopped && _queue.Count == 0)
                {
                    _current = null;
                    Monitor.Wait(_lock);
                }

                if (_stopped)
                    return;

                item = _queue[0];
                _queue.RemoveAt(0);
                _current = item;
                version = _version;
            }

            _logger.LogInformation("Music: {Source}", item.Source);
            var samples = DecodeFile(item, version);

            bool skipped, loop;
            TimeSpan gap;
            lock (_lock)
            {
                skipped = version != _version;
                loop = _loop && !_stopped && _stopVersion <= version;
                gap = _gap;
            }

            if (samples == 0 && !skipped)
            {
                _logger.LogWarning("The music file {Source} gives no sound. It leaves the queue.", item.Source);
                continue;
            }

            if (loop)
            {
                lock (_lock)
                    _queue.Add(item);
            }

            if (!skipped && gap > TimeSpan.Zero)
                Write(new short[(int)(gap.TotalSeconds * SampleRate) * 2], version);
        }
    }

    /// <summary>Decodes one file into the buffer. Gives the number of samples.</summary>
    private long DecodeFile(Item item, int version)
    {
        var start = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in (string[])
                 ["-hide_banner", "-loglevel", "error", "-nostdin", "-i", item.Source, "-map", "0:a:0", "-vn",
                     "-f", "s16le", "-ar", SampleRate.ToString(), "-ac", "2", "pipe:1"])
            start.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            _logger.LogError("ffmpeg does not start: {Message}", e.Message);
            return 0;
        }

        if (process == null)
            return 0;

        using (process)
        {
            lock (_lock)
            {
                if (version != _version)
                {
                    Kill(process);
                    return 0;
                }

                _process = process;
            }

            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.BaseStream;
            var bytes = new byte[16_384];
            var samples = new short[bytes.Length / 2];
            var pending = 0;
            long total = 0;
            try
            {
                int read;
                while ((read = output.Read(bytes, pending, bytes.Length - pending)) > 0)
                {
                    var available = pending + read;
                    var whole = available & ~3;
                    Buffer.BlockCopy(bytes, 0, samples, 0, whole);
                    if (!Write(samples.AsSpan(0, whole / 2), version))
                        break;
                    total += whole / 2;
                    pending = available - whole;
                    Array.Copy(bytes, whole, bytes, 0, pending);
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // A skip stopped ffmpeg.
            }

            lock (_lock)
                _process = null;
            Kill(process);
            process.WaitForExit(1000);
            if (total == 0 && version == Volatile.Read(ref _version))
            {
                var text = errors.IsCompleted ? errors.Result.Trim() : "";
                if (text.Length > 0)
                    _logger.LogWarning("ffmpeg: {Error}", text);
            }

            return total;
        }
    }

    /// <summary>Puts samples in the buffer, and waits while it is full. False if a skip or a stop came.</summary>
    private bool Write(ReadOnlySpan<short> samples, int version)
    {
        lock (_lock)
        {
            while (samples.Length > 0)
            {
                while (_count == BufferSamples && version == _version && !_stopped)
                    Monitor.Wait(_lock);
                if (version != _version || _stopped)
                    return false;

                var end = (_start + _count) % BufferSamples;
                var length = Math.Min(samples.Length, Math.Min(BufferSamples - _count, BufferSamples - end));
                samples[..length].CopyTo(_buffer.AsSpan(end));
                _count += length;
                samples = samples[length..];
            }

            return true;
        }
    }

    private static void Kill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
                process.Kill();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The process already stopped.
        }
    }
}
