namespace Guide.Core.SDL;

public static class InternalSDL3
{
    public static bool RenderFillRect(nint renderer, ScaledFRect scaledFRect)
    {
        return SDL3.SDL.RenderFillRect(renderer,  scaledFRect.ToFRect());
    }

    public static SDL3.SDL.FColor ToFColor(this SDL3.SDL.Color color)
    {
        return new SDL3.SDL.FColor((float)color.R / 255, (float)color.G / 255, (float)color.B / 255, (float) color.A / 255);
    }

    public static bool SetRenderDrawColor(nint renderer, SDL3.SDL.Color color)
    {
        return SDL3.SDL.SetRenderDrawColor(renderer, color.R, color.G, color.B, color.A);
    }
}
