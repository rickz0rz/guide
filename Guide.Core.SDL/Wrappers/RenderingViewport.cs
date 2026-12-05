using System.Runtime.InteropServices;

namespace Guide.Core.SDL.Wrappers;

// Limit drawing to an area of the current render target, and move the origin to the top-left of that
// area. Drawing outside the area is clipped. The rectangle is in unscaled pixels. Dispose resets the
// viewport to the full render target.
public readonly struct RenderingViewport : IDisposable
{
    // SDL reads the rectangle through a pointer. The SDL3-CS overload that takes a Rect by value crashes,
    // so keep one rectangle in native memory for all calls. Only the render thread uses it.
    private static readonly nint NativeRect = Marshal.AllocHGlobal(Marshal.SizeOf<SDL3.SDL.Rect>());

    private readonly nint _renderer;

    public RenderingViewport(nint renderer, int x, int y, int width, int height)
    {
        _renderer = renderer;
        var scale = Configuration.Scale;

        Marshal.StructureToPtr(
            new SDL3.SDL.Rect { X = x * scale, Y = y * scale, W = width * scale, H = height * scale },
            NativeRect, false);
        _ = SDL3.SDL.SetRenderViewport(renderer, NativeRect);
    }

    public void Dispose()
    {
        _ = SDL3.SDL.SetRenderViewport(_renderer, IntPtr.Zero);
    }
}
