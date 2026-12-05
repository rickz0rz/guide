using Guide.Core.SDL.Wrappers;

namespace Guide.Core.SDL;

// The texture of a row of the guide, and the time to stop the scroll when its top reaches the top of the guide.
public sealed record GeneratedRow(Texture Texture, TimeSpan ScrollPause);
