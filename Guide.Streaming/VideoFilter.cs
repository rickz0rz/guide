using System.Globalization;

namespace Guide.Streaming;

/// <summary>
/// Filters that make the pictures of the stream look like a TV picture. A filter text is a list of filters with commas
/// between them, for example "composite,scanlines=0.4". The filters run in the order of the list. "none" or an empty
/// text is no filter.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>
/// <c>composite</c>: encodes each row to an NTSC composite signal and decodes it again, as a TV without a comb filter
/// does. Colors bleed into their neighbors, and fine detail of the brightness becomes rainbow colors. The phase of the
/// color carrier changes on each line and on each picture, so the rainbows crawl.
/// </item>
/// <item>
/// <c>scanlines[=strength]</c>: makes the lower part of each line of the picture darker, from 0 (no change) to 1
/// (black). The default strength is 0.5.
/// </item>
/// </list>
/// The filters use the pixels of the guide, which are the pixels of ESQ on the Amiga: a high-resolution pixel is one
/// sample, and one line of a field is two rows (times the scale).
/// </remarks>
public sealed class VideoFilter
{
    private readonly Action<uint[], int, int, int, long>[] _steps;

    private VideoFilter(string text, Action<uint[], int, int, int, long>[] steps)
    {
        Text = text;
        _steps = steps;
    }

    /// <summary>No filter.</summary>
    public static VideoFilter None { get; } = new("none", []);

    /// <summary>The filter text, in the normal form, for example "composite,scanlines=0.5".</summary>
    public string Text { get; }

    /// <summary>True if the filter does not change the pictures.</summary>
    public bool IsNone => _steps.Length == 0;

    /// <summary>Reads a filter text.</summary>
    /// <exception cref="FormatException">The text has a filter that does not exist, or a wrong value.</exception>
    public static VideoFilter Parse(string text)
    {
        var steps = new List<Action<uint[], int, int, int, long>>();
        var names = new List<string>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var name = (equals < 0 ? part : part[..equals]).ToLowerInvariant();
            var value = equals < 0 ? null : part[(equals + 1)..];
            switch (name)
            {
                case "none" when value == null:
                    break;
                case "composite" when value == null:
                    steps.Add(new CompositeFilter().Apply);
                    names.Add(name);
                    break;
                case "scanlines":
                {
                    var strength = 0.5;
                    if (value != null && (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                            out strength) || strength is < 0 or > 1))
                        throw new FormatException($"The strength of scanlines is a number from 0 to 1, not {value}.");
                    var weight = (int)Math.Round((1 - strength) * 256);
                    steps.Add((pixels, width, height, scale, _) => Scanlines(pixels, width, height, scale, weight));
                    names.Add(FormattableString.Invariant($"scanlines={strength}"));
                    break;
                }
                default:
                    throw new FormatException(
                        $"\"{part}\" is not a filter. The filters are composite and scanlines[=strength], or none.");
            }
        }

        return steps.Count == 0 ? None : new VideoFilter(string.Join(',', names), steps.ToArray());
    }

    /// <summary>Changes a picture.</summary>
    /// <param name="pixels">The picture, as 0xAARRGGBB, row after row.</param>
    /// <param name="scale">The pixels of the picture for each high-resolution pixel of the Amiga: 1 or more.</param>
    /// <param name="picture">The number of the picture. The color carrier of the composite filter changes with it.</param>
    public void Apply(uint[] pixels, int width, int height, int scale, long picture)
    {
        foreach (var step in _steps)
            step(pixels, width, height, scale, picture);
    }

    /// <summary>
    /// Makes the last third of the rows of each line darker (at least one row): <paramref name="weight"/> is the part
    /// of the brightness that they keep, in 256ths.
    /// </summary>
    private static void Scanlines(uint[] pixels, int width, int height, int scale, int weight)
    {
        var period = 2 * scale;
        var dark = Math.Max(1, period / 3);
        for (var row = 0; row < height; row++)
        {
            if (row % period < period - dark)
                continue;
            var line = pixels.AsSpan(row * width, width);
            for (var x = 0; x < line.Length; x++)
            {
                var pixel = line[x];
                var r = ((pixel >> 16) & 0xFF) * (uint)weight >> 8;
                var g = ((pixel >> 8) & 0xFF) * (uint)weight >> 8;
                var b = (pixel & 0xFF) * (uint)weight >> 8;
                line[x] = (pixel & 0xFF00_0000) | (r << 16) | (g << 8) | b;
            }
        }
    }

    /// <summary>
    /// The composite filter. It encodes each row to a composite signal and decodes it again. A high-resolution pixel of
    /// the Amiga is a sample at 4 times the frequency of the color carrier (14.318 MHz in NTSC), so a cycle of the
    /// carrier is 4 pixels.
    /// </summary>
    /// <remarks>
    /// The result of a row depends only on its pixels and on the phase of the carrier. Most rows of a picture are the
    /// same as a row of one of the last pictures with the same phase: the picture does not change, or the grid scrolls
    /// by one line. So the filter keeps the rows of the last pictures, with their results, and copies a result when a
    /// row is the same. Rows with the same pixels and the same phase in one picture also get one calculation.
    /// </remarks>
    private sealed class CompositeFilter
    {
        /// <summary>The pictures that a kept row stays without use.</summary>
        private const int KeepPictures = 4;

        /// <summary>The fewest rows to calculate for each task: one row is too little work for a task.</summary>
        private const int RowsPerTask = 16;

        private readonly Dictionary<(int Hash, int Phase), Row> _rows = new();
        private readonly Stack<Row> _free = new();
        private readonly List<(int Index, Row Row)> _new = new();
        private readonly List<(int Index, int From)> _copies = new();
        private readonly Dictionary<(int Hash, int Phase), int> _firstRows = new();
        private readonly List<(int Hash, int Phase)> _old = new();
        private int _width;
        private int _scale;
        private float[] _cos = [];
        private float[] _sin = [];

        public void Apply(uint[] pixels, int width, int height, int scale, long picture)
        {
            if (width != _width || scale != _scale)
                Start(width, scale);

            // Find the rows that are the same as a kept row or as an earlier row of this picture.
            _new.Clear();
            _copies.Clear();
            _firstRows.Clear();
            for (var row = 0; row < height; row++)
            {
                var line = pixels.AsSpan(row * width, width);
                var key = (Hash(line), Phase(row, scale, picture));
                if (_rows.TryGetValue(key, out var kept) && line.SequenceEqual(kept.Pixels))
                {
                    kept.Picture = picture;
                    kept.Result.CopyTo(line);
                }
                else if (_firstRows.TryGetValue(key, out var first) &&
                         line.SequenceEqual(pixels.AsSpan(first * width, width)))
                {
                    _copies.Add((row, first));
                }
                else
                {
                    _firstRows.TryAdd(key, row);
                    var added = _free.Count > 0 ? _free.Pop() : new Row(width);
                    line.CopyTo(added.Pixels);
                    added.Hash = key.Item1;
                    added.Phase = key.Item2;
                    added.Picture = picture;
                    _new.Add((row, added));
                }
            }

            // Calculate the new rows, in parallel when there are enough of them.
            var tasks = Math.Min(Environment.ProcessorCount, _new.Count / RowsPerTask);
            if (tasks <= 1)
            {
                Calculate(pixels, 0, _new.Count);
            }
            else
            {
                Parallel.For(0, tasks, task => Calculate(pixels, _new.Count * task / tasks,
                    _new.Count * (task + 1) / tasks));
            }

            foreach (var (row, from) in _copies)
                pixels.AsSpan(from * width, width).CopyTo(pixels.AsSpan(row * width, width));

            // Keep the new rows, and forget the rows that the last pictures did not use.
            foreach (var (_, row) in _new)
            {
                if (_rows.Remove((row.Hash, row.Phase), out var replaced))
                    _free.Push(replaced);
                _rows[(row.Hash, row.Phase)] = row;
            }

            _old.Clear();
            foreach (var (key, row) in _rows)
            {
                if (picture - row.Picture >= KeepPictures)
                    _old.Add(key);
            }

            foreach (var key in _old)
            {
                _rows.Remove(key, out var row);
                _free.Push(row!);
            }
        }

        private void Start(int width, int scale)
        {
            _width = width;
            _scale = scale;
            _rows.Clear();
            _free.Clear();
            var cycle = 4 * scale;
            _cos = new float[cycle];
            _sin = new float[cycle];
            for (var i = 0; i < cycle; i++)
            {
                _cos[i] = MathF.Cos(2 * MathF.PI * i / cycle);
                _sin[i] = MathF.Sin(2 * MathF.PI * i / cycle);
            }
        }

        /// <summary>
        /// The phase of the carrier at the start of a row, in samples. It turns half a cycle on each line and on each
        /// picture, as in NTSC.
        /// </summary>
        private static int Phase(int row, int scale, long picture) => (int)((row / scale + picture) & 1) * 2 * scale;

        private static int Hash(ReadOnlySpan<uint> line)
        {
            var hash = new HashCode();
            hash.AddBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(line));
            return hash.ToHashCode();
        }

        /// <summary>Calculates the new rows from <paramref name="start"/> to <paramref name="end"/>.</summary>
        private void Calculate(uint[] pixels, int start, int end)
        {
            var width = _width;
            Span<float> signal = stackalloc float[width];
            Span<float> luma = stackalloc float[width];
            Span<float> i = stackalloc float[width];
            Span<float> q = stackalloc float[width];
            Span<float> work = stackalloc float[width];
            Span<float> workQ = stackalloc float[width];
            for (var index = start; index < end; index++)
            {
                var (row, kept) = _new[index];
                var line = pixels.AsSpan(row * width, width);
                Decode(line, kept.Phase, signal, luma, i, q, work, workQ);
                line.CopyTo(kept.Result);
            }
        }

        /// <summary>Encodes one row to a composite signal and decodes it again, in place.</summary>
        private void Decode(Span<uint> line, int p, Span<float> signal, Span<float> luma, Span<float> i, Span<float> q,
            Span<float> work, Span<float> workQ)
        {
            // The lengths of the filters of the decoder are in samples. Each length is a multiple of a cycle, so that a
            // filter removes the carrier from a flat color. The luma filter is a box of one cycle and then a box of half
            // a cycle: a notch at the carrier frequency. The chroma filters are boxes of 3 and 6 cycles: I has more
            // bandwidth than Q. The demodulation multiplies the signal by the carrier.
            var cos = _cos;
            var sin = _sin;
            var cycle = cos.Length;
            for (var x = 0; x < line.Length; x++)
            {
                var pixel = line[x];
                var r = ((pixel >> 16) & 0xFF) * (1 / 255f);
                var g = ((pixel >> 8) & 0xFF) * (1 / 255f);
                var b = (pixel & 0xFF) * (1 / 255f);
                var y = 0.299f * r + 0.587f * g + 0.114f * b;
                var ci = 0.596f * r - 0.274f * g - 0.322f * b;
                var cq = 0.211f * r - 0.523f * g + 0.312f * b;
                var value = y + ci * cos[p] + cq * sin[p];
                signal[x] = value;
                work[x] = 2 * value * cos[p];
                workQ[x] = 2 * value * sin[p];
                if (++p == cycle)
                    p = 0;
            }

            Box(work, i, 3 * cycle, cycle);
            Box(workQ, q, 6 * cycle, cycle);
            Box(signal, work, cycle, cycle);
            Box(work, luma, cycle / 2, cycle);

            for (var x = 0; x < line.Length; x++)
            {
                var y = luma[x];
                var r = y + 0.956f * i[x] + 0.621f * q[x];
                var g = y - 0.272f * i[x] - 0.647f * q[x];
                var b = y - 1.106f * i[x] + 1.703f * q[x];
                line[x] = (line[x] & 0xFF00_0000) | (Byte(r) << 16) | (Byte(g) << 8) | Byte(b);
            }
        }

        /// <summary>A row of an earlier picture: its pixels before the filter and after the filter.</summary>
        private sealed class Row(int width)
        {
            public uint[] Pixels { get; } = new uint[width];

            public uint[] Result { get; } = new uint[width];

            public int Hash { get; set; }

            public int Phase { get; set; }

            /// <summary>The last picture that used the row.</summary>
            public long Picture { get; set; }
        }
    }

    /// <summary>
    /// The average of <paramref name="length"/> samples around each sample. Past an edge, the samples repeat the cycle
    /// of the carrier at the edge, so that the average of a flat color stays the same there.
    /// </summary>
    private static void Box(ReadOnlySpan<float> source, Span<float> target, int length, int cycle)
    {
        var count = source.Length;
        var start = -length / 2;
        var sum = 0f;
        for (var k = start; k < start + length; k++)
            sum += source[Inside(k, count, cycle)];
        var scale = 1f / length;
        for (var x = 0; x < count; x++)
        {
            target[x] = sum * scale;
            var add = x + start + length;
            var remove = x + start;
            sum += (add < count ? source[add] : source[Inside(add, count, cycle)]) -
                   (remove >= 0 ? source[remove] : source[Inside(remove, count, cycle)]);
        }
    }

    /// <summary>A sample at the same phase of the carrier as sample <paramref name="k"/>, inside the row.</summary>
    private static int Inside(int k, int count, int cycle)
    {
        while (k < 0)
            k += cycle;
        while (k >= count)
            k -= cycle;
        return Math.Max(k, 0);
    }

    private static uint Byte(float value) => (uint)Math.Clamp((int)(value * 255 + 0.5f), 0, 255);
}
