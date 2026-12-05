using Guide.Core.Ads;
using Xunit;

namespace Guide.Streaming.Tests;

public sealed class AdTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("guide-ads-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void AFullAdImageFillsTheLowResolutionArea()
    {
        // The esquire documentation: an image with a ratio of 2.46 to 1 fills the area of an ad.
        var (width, height) = AdPicture.FitImage(1080, 440, AdResolution.Low, AdFit.Contain);

        Assert.InRange(width, 318, 320);
        Assert.Equal(220, height);
    }

    [Fact]
    public void ContainKeepsAllOfATallImage()
    {
        var (width, height) = AdPicture.FitImage(400, 400, AdResolution.High, AdFit.Contain);

        Assert.Equal(220, height);
        Assert.Equal(260, width);
    }

    [Fact]
    public void CoverFillsTheArea()
    {
        var (width, height) = AdPicture.FitImage(400, 400, AdResolution.High, AdFit.Cover);

        Assert.Equal(640, width);
        Assert.True(height >= 220);
    }

    [Fact]
    public void RenderPutsTheImageOnTheBackgroundIn12BitColors()
    {
        // A 2 by 1 image: one red pixel, one transparent pixel. Stretch fills the picture with it.
        uint[] image = [0xFFFF0000, 0x00000000];
        var ad = new AdDefinition("x.png", AdResolution.Low, AdFit.Stretch, 0x000044);

        var picture = AdPicture.Render(image, 2, 1, ad);

        Assert.Equal(320 * 220, picture.Length);
        Assert.Equal(0xFFFF0000u, picture[0]);
        Assert.Equal(0xFF000044u, picture[319]);
        Assert.All(picture, pixel => Assert.Equal(0u, ((pixel >> 16) & 0xFF) % 17));
    }

    [Fact]
    public void SettingsComeFromAdsJsonWithComments()
    {
        foreach (var name in new[] { "02-b.png", "01-a.jpg", "old.png", "notes.txt" })
            File.WriteAllText(Path.Combine(_directory, name), "");
        File.WriteAllText(Path.Combine(_directory, AdSettings.SettingsFile), """
            {
              // The default is low resolution.
              "defaults": {"fit": "cover", "background": "#003"},
              "ads": {
                "02-b.png": {"resolution": "high"},
                "old.png": {"skip": true},
              }
            }
            """);

        var ads = AdSettings.Read(_directory);

        Assert.Equal(["01-a", "02-b"], ads.Select(ad => ad.Name));
        Assert.All(ads, ad => Assert.Equal(AdFit.Cover, ad.Fit));
        Assert.All(ads, ad => Assert.Equal(0x000033u, ad.Background));
        Assert.Equal(AdResolution.Low, ads[0].Resolution);
        Assert.Equal(AdResolution.High, ads[1].Resolution);
    }

    [Fact]
    public void AWrongSettingGivesAnError()
    {
        File.WriteAllText(Path.Combine(_directory, "a.png"), "");
        File.WriteAllText(Path.Combine(_directory, AdSettings.SettingsFile), """{"defaults": {"fit": "zoom"}}""");

        Assert.Throws<FormatException>(() => AdSettings.Read(_directory));
    }
}
