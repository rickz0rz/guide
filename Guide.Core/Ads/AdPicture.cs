namespace Guide.Core.Ads;

/// <summary>
/// Makes the picture of an ad from an image of any size, as ESQ shows a logo in the top half of the screen.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>
/// The area of an ad is 640 high-resolution pixels wide and 220 rows high. ESQ shows only the top 220 rows of a logo.
/// </item>
/// <item>
/// The pixels of ESQ are not square: a high-resolution pixel is narrower than it is high (22 to 26). The image gets
/// the shape that it has on a TV. In the window of the guide, which has square pixels, the image is thus wider.
/// </item>
/// <item>A low-resolution picture has 320 pixels in each row. Each pixel is 2 high-resolution pixels wide.</item>
/// <item>The colors have 4 bits for each part, as the 12-bit colors of the Amiga.</item>
/// </list>
/// </remarks>
public static class AdPicture
{
    /// <summary>The width of the area of an ad, in high-resolution pixels.</summary>
    public const int AreaWidth = 640;

    /// <summary>The rows of the area of an ad.</summary>
    public const int Rows = 220;

    /// <summary>The width of a high-resolution pixel on a TV, divided by its height.</summary>
    public const double HighResolutionAspect = 22.0 / 26.0;

    /// <summary>The size of the picture of an ad, in its pixels.</summary>
    public static (int Width, int Height) Size(AdResolution resolution) =>
        resolution == AdResolution.Low ? (AreaWidth / 2, Rows) : (AreaWidth, Rows);

    /// <summary>The width of a pixel of the picture on a TV, divided by its height.</summary>
    public static double PixelAspect(AdResolution resolution) =>
        resolution == AdResolution.Low ? 2 * HighResolutionAspect : HighResolutionAspect;

    /// <summary>
    /// The size of the image in pixels of the picture, with the shape that it has on a TV. With cover, the image can be
    /// larger than the picture.
    /// </summary>
    public static (int Width, int Height) FitImage(int imageWidth, int imageHeight, AdResolution resolution, AdFit fit)
    {
        var (width, height) = Size(resolution);
        if (fit == AdFit.Stretch)
            return (width, height);

        var aspect = PixelAspect(resolution);
        var scaleX = width * aspect / imageWidth;
        var scaleY = (double)height / imageHeight;
        var scale = fit == AdFit.Cover ? Math.Max(scaleX, scaleY) : Math.Min(scaleX, scaleY);
        return (Math.Max(1, (int)Math.Round(imageWidth * scale / aspect)),
            Math.Max(1, (int)Math.Round(imageHeight * scale)));
    }

    /// <summary>Makes the picture of an ad.</summary>
    /// <param name="image">The pixels of the image, as 0xAARRGGBB, row after row.</param>
    /// <returns>The pixels of the picture, as 0xAARRGGBB, with the size of <see cref="Size"/>. All pixels are opaque.</returns>
    public static uint[] Render(uint[] image, int imageWidth, int imageHeight, AdDefinition ad)
    {
        var (width, height) = Size(ad.Resolution);
        var (fitWidth, fitHeight) = FitImage(imageWidth, imageHeight, ad.Resolution, ad.Fit);
        var scaled = Resample(image, imageWidth, imageHeight, fitWidth, fitHeight);
        var left = (width - fitWidth) / 2;
        var top = (height - fitHeight) / 2;

        var backgroundRed = (ad.Background >> 16) & 0xFF;
        var backgroundGreen = (ad.Background >> 8) & 0xFF;
        var backgroundBlue = ad.Background & 0xFF;

        var picture = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var sourceX = x - left;
                var sourceY = y - top;
                var red = (float)backgroundRed;
                var green = (float)backgroundGreen;
                var blue = (float)backgroundBlue;
                if (sourceX >= 0 && sourceX < fitWidth && sourceY >= 0 && sourceY < fitHeight)
                {
                    // The scaled pixels have premultiplied alpha: put them over the background.
                    var index = (sourceY * fitWidth + sourceX) * 4;
                    var transparency = 1 - scaled[index + 3];
                    red = scaled[index] * 255 + red * transparency;
                    green = scaled[index + 1] * 255 + green * transparency;
                    blue = scaled[index + 2] * 255 + blue * transparency;
                }

                picture[y * width + x] = 0xFF00_0000 | (Amiga(red) << 16) | (Amiga(green) << 8) | Amiga(blue);
            }
        }

        return picture;
    }

    /// <summary>The nearest of the 16 levels of a part of a 12-bit color (0, 17, 34, ... 255).</summary>
    internal static uint Amiga(float value) => (uint)Math.Clamp((int)MathF.Round(value / 17), 0, 15) * 17;

    /// <summary>
    /// Scales an image with the average of the area of each new pixel. Gives 4 floats for each pixel: red, green and
    /// blue (from 0 to 1, premultiplied by alpha), and alpha.
    /// </summary>
    internal static float[] Resample(uint[] image, int width, int height, int newWidth, int newHeight)
    {
        var pixels = new float[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            var pixel = image[i];
            var alpha = (pixel >> 24) / 255f;
            pixels[i * 4] = ((pixel >> 16) & 0xFF) / 255f * alpha;
            pixels[i * 4 + 1] = ((pixel >> 8) & 0xFF) / 255f * alpha;
            pixels[i * 4 + 2] = (pixel & 0xFF) / 255f * alpha;
            pixels[i * 4 + 3] = alpha;
        }

        // First the rows, then the columns.
        var rows = new float[newWidth * height * 4];
        for (var y = 0; y < height; y++)
            ResampleLine(pixels, y * width * 4, 4, width, rows, y * newWidth * 4, 4, newWidth);

        var result = new float[newWidth * newHeight * 4];
        for (var x = 0; x < newWidth; x++)
            ResampleLine(rows, x * 4, newWidth * 4, height, result, x * 4, newWidth * 4, newHeight);
        return result;
    }

    /// <summary>
    /// Scales one line of pixels (a row or a column) with the average of the area of each new pixel.
    /// </summary>
    private static void ResampleLine(float[] source, int sourceStart, int sourceStride, int length,
        float[] target, int targetStart, int targetStride, int newLength)
    {
        var step = (double)length / newLength;
        Span<float> sum = stackalloc float[4];
        for (var i = 0; i < newLength; i++)
        {
            var start = i * step;
            var end = start + step;
            sum.Clear();
            var total = 0.0;
            for (var k = (int)start; k < Math.Min(length, (int)Math.Ceiling(end)); k++)
            {
                var weight = Math.Min(end, k + 1) - Math.Max(start, k);
                if (weight <= 0)
                    continue;
                var index = sourceStart + k * sourceStride;
                for (var part = 0; part < 4; part++)
                    sum[part] += (float)(source[index + part] * weight);
                total += weight;
            }

            var targetIndex = targetStart + i * targetStride;
            for (var part = 0; part < 4; part++)
                target[targetIndex + part] = total > 0 ? (float)(sum[part] / total) : 0;
        }
    }
}
