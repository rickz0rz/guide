namespace Guide.Core.SDL;

// Measures the advance of each character of a font, and keeps the result.
// The guide measures text as the Amiga does: the sum of the advances of the characters.
public class FontSizeManager : IDisposable
{
    private readonly nint _engine;
    private readonly nint _font;
    private readonly Dictionary<char, (int width, int height)> _sizes = new();

    public FontSizeManager(nint font)
    {
        _engine = SDL3.TTF.CreateSurfaceTextEngine();
        _font = font;
    }

    public (int width, int height) this[char character]
    {
        get
        {
            if (_sizes.TryGetValue(character, out var size))
                return size;

            var text = SDL3.TTF.CreateText(_engine, _font, character.ToString(), 0);
            _ = SDL3.TTF.GetTextSize(text, out var width, out var height);
            SDL3.TTF.DestroyText(text);

            size = (width, height);
            _sizes[character] = size;
            return size;
        }
    }

    public void Dispose()
    {
        SDL3.TTF.DestroySurfaceTextEngine(_engine);
    }
}
