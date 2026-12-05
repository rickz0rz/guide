using System.Globalization;
using System.Text.Json;

namespace Guide.Core.Ads;

/// <summary>How an image fills the area of an ad when their shapes are not the same.</summary>
public enum AdFit
{
    /// <summary>All the image shows. The background fills the rest of the area.</summary>
    Contain,

    /// <summary>The image fills all the area. The edges of the image that are outside the area do not show.</summary>
    Cover,

    /// <summary>The image fills all the area, and its shape changes.</summary>
    Stretch,
}

/// <summary>The resolution of an ad, as the logos of ESQ.</summary>
public enum AdResolution
{
    /// <summary>320 pixels in each row, as the logos of the drive of ESQ. For photos and color gradients.</summary>
    Low,

    /// <summary>640 pixels in each row, as the channel logos of ESQ. For small text and thin lines.</summary>
    High,
}

/// <summary>An ad: an image file and its settings. The background is a color as 0xRRGGBB.</summary>
public sealed record AdDefinition(string Path, AdResolution Resolution, AdFit Fit, uint Background)
{
    /// <summary>The name of the ad: its file name without the extension.</summary>
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

/// <summary>
/// Reads the ads of a directory. Each image file is an ad. The ads come in the order of their file names. The
/// optional file ads.json sets the resolution, the fit and the background of the ads:
/// <code>
/// {
///   "defaults": {"resolution": "low", "fit": "contain", "background": "#000044"},
///   "ads": {
///     "01-pizza.png": {"resolution": "high"},
///     "old.png": {"skip": true}
///   }
/// }
/// </code>
/// </summary>
public static class AdSettings
{
    public const string SettingsFile = "ads.json";

    /// <summary>The navy of the logos of Prevue, the default background.</summary>
    public const uint DefaultBackground = 0x000044;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp",
    };

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The ads of a directory, in the order of their file names.</summary>
    /// <exception cref="FormatException">ads.json has a wrong value.</exception>
    /// <exception cref="JsonException">ads.json is not JSON.</exception>
    public static List<AdDefinition> Read(string directory)
    {
        var defaults = new AdDefinition("", AdResolution.Low, AdFit.Contain, DefaultBackground);
        var perFile = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var settingsPath = System.IO.Path.Combine(directory, SettingsFile);

        JsonDocument? document = null;
        try
        {
            if (File.Exists(settingsPath))
            {
                document = JsonDocument.Parse(File.ReadAllText(settingsPath), JsonOptions);
                var root = document.RootElement;
                if (root.TryGetProperty("defaults", out var defaultSettings))
                    defaults = Apply(defaults, defaultSettings, "defaults");
                if (root.TryGetProperty("ads", out var ads) && ads.ValueKind == JsonValueKind.Object)
                {
                    foreach (var ad in ads.EnumerateObject())
                        perFile[ad.Name] = ad.Value;
                }
            }

            var result = new List<AdDefinition>();
            foreach (var file in Directory.EnumerateFiles(directory)
                         .Where(file => ImageExtensions.Contains(System.IO.Path.GetExtension(file)))
                         .Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = System.IO.Path.GetFileName(file);
                var ad = defaults with { Path = file };
                if (perFile.TryGetValue(name, out var settings))
                {
                    if (settings.TryGetProperty("skip", out var skip) && skip.ValueKind == JsonValueKind.True)
                        continue;
                    ad = Apply(ad, settings, name);
                }

                result.Add(ad);
            }

            return result;
        }
        finally
        {
            document?.Dispose();
        }
    }

    /// <summary>Reads a color such as "#000044" or "000044" as 0xRRGGBB.</summary>
    /// <exception cref="FormatException">The text is not a color.</exception>
    public static uint ParseColor(string text)
    {
        var hex = text.Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex.Select(digit => $"{digit}{digit}"));
        if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var color))
            throw new FormatException($"\"{text}\" is not a color. Use a color such as \"#000044\".");
        return color;
    }

    private static AdDefinition Apply(AdDefinition ad, JsonElement settings, string where)
    {
        if (settings.ValueKind != JsonValueKind.Object)
            throw new FormatException($"The settings of {where} must be an object.");

        if (settings.TryGetProperty("resolution", out var resolution))
        {
            ad = ad with
            {
                Resolution = resolution.GetString() switch
                {
                    "low" => AdResolution.Low,
                    "high" => AdResolution.High,
                    var other => throw new FormatException(
                        $"The resolution of {where} is \"low\" or \"high\", not \"{other}\"."),
                },
            };
        }

        if (settings.TryGetProperty("fit", out var fit))
        {
            ad = ad with
            {
                Fit = fit.GetString() switch
                {
                    "contain" => AdFit.Contain,
                    "cover" => AdFit.Cover,
                    "stretch" => AdFit.Stretch,
                    var other => throw new FormatException(
                        $"The fit of {where} is \"contain\", \"cover\" or \"stretch\", not \"{other}\"."),
                },
            };
        }

        if (settings.TryGetProperty("background", out var background))
            ad = ad with { Background = ParseColor(background.GetString() ?? "") };

        return ad;
    }
}
