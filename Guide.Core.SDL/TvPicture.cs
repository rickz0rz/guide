namespace Guide.Core.SDL;

// The picture that a theme shows on a TV, in unscaled pixels: its size, the position of the canvas of the guide in
// it, and the area that a TV of the time shows. A TV hid about 5% of the picture at each edge. The aspect ratio is the
// shape of the area on the TV (for example 4 / 3), because the pixels are not square.
public sealed record TvPicture(
    int Width,
    int Height,
    int CanvasX,
    int CanvasY,
    int AreaX,
    int AreaY,
    int AreaWidth,
    int AreaHeight,
    double AspectRatio);
