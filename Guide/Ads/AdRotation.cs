using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Guide.Core.Ads;
using Guide.Core.SDL.Wrappers;
using Microsoft.Extensions.Logging;
using SDL3;

namespace Guide.Ads;

// Shows the ads in the top half of the screen, one after the other, as ESQ shows its logos. ESQ shows the next logo
// about each 3 minutes, and a logo stays until the next logo. The first ad shows when the guide starts.
//
// While an ad shows, the top half has the background color of the ad: on ESQ, the logo gives the color of the
// genlock key. With no ad, the top half is black.
//
// Only the render thread uses the textures. The HTTP thread sends commands, which the render thread does in Update.
public sealed class AdRotation : IDisposable
{
    private readonly ILogger _logger;
    private readonly IReadOnlyList<AdDefinition> _definitions;
    private readonly TimeSpan _interval;
    private readonly ConcurrentQueue<Action<TimeSpan>> _commands = new();
    private readonly List<(AdDefinition Definition, Texture Texture)> _ads = [];
    private readonly object _lock = new();

    private int _index = -1;
    private bool _showing;
    private TimeSpan? _nextChange;
    private TimeSpan _lastTime;

    public AdRotation(ILogger logger, IReadOnlyList<AdDefinition> definitions, TimeSpan interval)
    {
        _logger = logger;
        _definitions = definitions;
        _interval = interval;
    }

    public IReadOnlyList<AdDefinition> Definitions => _definitions;

    // Make the picture of each ad. An image that does not load is not in the rotation.
    public void Load(nint renderer)
    {
        foreach (var definition in _definitions)
        {
            try
            {
                var (image, width, height) = LoadImage(definition.Path);
                var picture = AdPicture.Render(image, width, height, definition);
                var (pictureWidth, pictureHeight) = AdPicture.Size(definition.Resolution);

                var texture = new Texture(SDL.CreateTexture(renderer, SDL.PixelFormat.ARGB8888,
                    SDL.TextureAccess.Static, pictureWidth, pictureHeight));
                _ = SDL.UpdateTexture(texture.SdlTexture, IntPtr.Zero,
                    MemoryMarshal.AsBytes(picture.AsSpan()).ToArray(), pictureWidth * 4);
                _ = SDL.SetTextureScaleMode(texture.SdlTexture, SDL.ScaleMode.Nearest);
                _ = SDL.SetTextureBlendMode(texture.SdlTexture, SDL.BlendMode.None);
                _ads.Add((definition, texture));
                _logger.LogInformation("Ad {Name}: {Resolution} resolution, {Fit}", definition.Name,
                    definition.Resolution, definition.Fit);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                _logger.LogError("The ad {Path} does not load: {Message}", definition.Path, e.Message);
            }
        }

        if (_ads.Count == 0)
            _logger.LogWarning("No ads loaded.");
    }

    // Show the next ad now. The time to the ad after it starts again.
    public void Next() => _commands.Enqueue(time =>
    {
        if (_ads.Count > 0)
            Show((_index + 1) % _ads.Count, time);
    });

    // Show an ad now, by its name. False if no ad has this name.
    public bool Show(string name)
    {
        if (!_definitions.Any(definition => definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return false;

        _commands.Enqueue(time =>
        {
            var index = _ads.FindIndex(ad => ad.Definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                Show(index, time);
        });
        return true;
    }

    // Remove the ad. The next ad shows after the interval, as after a clear on ESQ.
    public void Clear() => _commands.Enqueue(time =>
    {
        lock (_lock)
        {
            _showing = false;
            _nextChange = time + _interval;
        }

        _logger.LogInformation("Ad cleared");
    });

    // Do the commands, and show the next ad when its time comes. The time is the time of the guide.
    public void Update(TimeSpan time)
    {
        while (_commands.TryDequeue(out var command))
            command(time);

        lock (_lock)
        {
            _lastTime = time;
            _nextChange ??= time;
            if (_ads.Count == 0 || time < _nextChange)
                return;
        }

        Show((_index + 1) % _ads.Count, time);
    }

    // Fill the top half with the background of the ad, and draw the ad in its area. Both are in pixels of the
    // current render target. With no ad, draw nothing.
    public void Draw(nint renderer, SDL.FRect topHalf, SDL.FRect area)
    {
        if (!_showing || _index < 0)
            return;

        var (definition, texture) = _ads[_index];
        var background = definition.Background;
        _ = SDL.SetRenderDrawColor(renderer, (byte)(background >> 16), (byte)(background >> 8), (byte)background, 255);
        _ = SDL.RenderFillRect(renderer, topHalf);
        _ = SDL.RenderTexture(renderer, texture.SdlTexture, IntPtr.Zero, area);
    }

    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            lock (_lock)
            {
                json.WriteStartObject();
                if (_showing && _index >= 0)
                    json.WriteString("current", _ads[_index].Definition.Name);
                else
                    json.WriteNull("current");
                json.WriteNumber("seconds", _interval.TotalSeconds);
                if (_nextChange is { } next)
                    json.WriteNumber("next", Math.Max(0, Math.Round((next - _lastTime).TotalSeconds, 1)));
                json.WriteStartArray("ads");
                foreach (var (definition, _) in _ads)
                    json.WriteStringValue(definition.Name);
                json.WriteEndArray();
                json.WriteEndObject();
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose()
    {
        foreach (var (_, texture) in _ads)
            texture.Dispose();
        _ads.Clear();
    }

    private void Show(int index, TimeSpan time)
    {
        lock (_lock)
        {
            _index = index;
            _showing = true;
            _nextChange = time + _interval;
        }

        _logger.LogInformation("Ad {Name} at {Seconds:0.00} s", _ads[index].Definition.Name, time.TotalSeconds);
    }

    // Load an image file as 0xAARRGGBB pixels.
    private static (uint[] Pixels, int Width, int Height) LoadImage(string path)
    {
        var loaded = Image.Load(path);
        if (loaded == IntPtr.Zero)
            throw new IOException(SDL.GetError());

        using var original = new Surface(loaded);
        var converted = SDL.ConvertSurface(loaded, SDL.PixelFormat.ARGB8888);
        if (converted == IntPtr.Zero)
            throw new InvalidOperationException(SDL.GetError());

        using var _ = new Surface(converted);
        var surface = Marshal.PtrToStructure<SDL.Surface>(converted);
        var pixels = new uint[surface.Width * surface.Height];
        for (var y = 0; y < surface.Height; y++)
        {
            var row = new int[surface.Width];
            Marshal.Copy(surface.Pixels + y * surface.Pitch, row, 0, surface.Width);
            MemoryMarshal.Cast<int, uint>(row).CopyTo(pixels.AsSpan(y * surface.Width));
        }

        return (pixels, surface.Width, surface.Height);
    }
}
