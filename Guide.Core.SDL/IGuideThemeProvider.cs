using Guide.Core.Model;
using Guide.Core.Model.Listings;
using Guide.Core.SDL.Wrappers;

namespace Guide.Core.SDL;

// This interface will define methods for generating channel label textures, channel programming
// data textures, time textures, and basically anything else that is related to a program guide.
public interface IGuideThemeProvider
{
    SDL3.SDL.Color DefaultGuideBackground { get; } // Might remove this in favor of a "render background" method.
    int DefaultWindowWidth { get; }
    int DefaultWindowHeight { get; }
    FullscreenMode DefaultFullscreenMode { get; }
    int GuideHeight { get; }
    int StandardRowHeight { get; }
    int TimeBarHeight { get; }
    int GridWidth { get; }

    // The space between the time bar and the guide.
    int TimeBarGap { get; }

    // The speed of the scroll, in unscaled pixels per second.
    double ScrollPixelsPerSecond { get; }

    // The area of the ads above the guide, in unscaled pixels of the canvas.
    SDL3.SDL.Rect AdArea { get; }

    // The picture on a TV, for the stream.
    TvPicture TvPicture { get; }

    void SetRenderer(nint renderer);

    // Make the textures of the time bar: the frame, the clock at this time, and the labels for each
    // start time. Call this before the first draw to the window in a frame. With vsync, a change of
    // render target after a draw to the window waits for the next display refresh.
    void PrepareTimeBar(DateTime now, IReadOnlyCollection<DateTime> labelsStartTimes);

    // Draw the time bar, with its clock, at a position in pixels on the current render target.
    // The labels show labelsStartTime. While a header row passes the top of the guide, incomingStartTime
    // is its start time, and rollProgress is how far (in unscaled pixels) it has moved past the top.
    void DrawTimeBar(float x, float y, DateTime labelsStartTime, DateTime? incomingStartTime, float rollProgress);
    // Make the row of a listing: its texture, and the time to stop the scroll at the row.
    GeneratedRow GenerateRow(IListing listing);

    // Remove cached textures, for example after the scale changes.
    void ClearCachedTextures();
}
