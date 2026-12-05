namespace Guide.Core.SDL.Esquire;

// The bevel of an ESQ box: a highlight on the top and left edges, a shadow on the bottom and right
// edges, and diagonal corners where they meet.
public static class Frame
{
    public const int BevelSize = 4;

    private static readonly SDL3.SDL.Color Highlight = Colors.Gray170;
    private static readonly SDL3.SDL.Color Shadow = Colors.Black17;
    private static readonly SDL3.SDL.Color ShadowCorner = Colors.Gray85;

    // One triangle, made again for each call. The render thread is the only user.
    private static readonly SDL3.SDL.Vertex[] Triangle = new SDL3.SDL.Vertex[3];

    // Draw the bevel of a box on the current render target. The rectangle is in unscaled pixels.
    public static void DrawBevel(nint renderer, SDL3.SDL.Rect rect, int bevelSize = BevelSize)
    {
        var (x, y, w, h, b) = (rect.X, rect.Y, rect.W, rect.H, bevelSize);

        // Highlight: top and left edges.
        FillRect(renderer, Highlight, x, y, w - b, b);
        FillRect(renderer, Highlight, x, y + b, b, h - b * 2);

        // Shadow: bottom and right edges.
        FillRect(renderer, Shadow, x, y + h - b, w, b);
        FillRect(renderer, Shadow, x + w - b, y, b, h);

        // Highlight triangles: bottom left and top right.
        FillTriangle(renderer, Highlight, x, y + h, x, y + h - b, x + b, y + h - b);
        FillTriangle(renderer, Highlight, x + w, y, x + w - b, y, x + w - b, y + b);

        // Top left: a shadow block with two highlight triangles on it.
        FillRect(renderer, Shadow, x, y, b, b + 1);
        FillRect(renderer, Shadow, x, y, b + 1, b);
        FillTriangle(renderer, Highlight, x, y + 1, x, y + b + 1, x + b, y + b + 1);
        FillTriangle(renderer, Highlight, x + 1, y, x + b + 1, y, x + b + 1, y + b);

        // Bottom right: a gray block with two shadow triangles on it.
        FillRect(renderer, ShadowCorner, x + w - b, y + h - (b + 1), b, b + 1);
        FillRect(renderer, ShadowCorner, x + w - (b + 1), y + h - b, b + 1, b);
        FillTriangle(renderer, Shadow, x + w, y + h - 1, x + w, y + h - (b + 1), x + w - b, y + h - (b + 1));
        FillTriangle(renderer, Shadow, x + w - 1, y + h, x + w - (b + 1), y + h, x + w - (b + 1), y + h - b);
    }

    private static void FillRect(nint renderer, SDL3.SDL.Color color, float x, float y, float w, float h)
    {
        _ = InternalSDL3.SetRenderDrawColor(renderer, color);
        InternalSDL3.RenderFillRect(renderer, new ScaledFRect { X = x, Y = y, W = w, H = h });
    }

    private static void FillTriangle(nint renderer, SDL3.SDL.Color color,
        float x1, float y1, float x2, float y2, float x3, float y3)
    {
        var scale = Configuration.Scale;
        var fColor = color.ToFColor();

        Triangle[0] = new SDL3.SDL.Vertex { Position = new SDL3.SDL.FPoint { X = x1 * scale, Y = y1 * scale }, Color = fColor };
        Triangle[1] = new SDL3.SDL.Vertex { Position = new SDL3.SDL.FPoint { X = x2 * scale, Y = y2 * scale }, Color = fColor };
        Triangle[2] = new SDL3.SDL.Vertex { Position = new SDL3.SDL.FPoint { X = x3 * scale, Y = y3 * scale }, Color = fColor };

        _ = SDL3.SDL.RenderGeometry(renderer, IntPtr.Zero, Triangle, Triangle.Length, IntPtr.Zero, 0);
    }
}
