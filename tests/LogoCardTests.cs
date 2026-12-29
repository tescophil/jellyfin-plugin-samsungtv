using Jellyfin.Plugin.Shared.Logos;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.SamsungTV.Tests;

public class LogoCardTests
{
    private static readonly SKColor Dark = new(0x26, 0x26, 0x26);

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    public void ADarkTileGetsTheSameCardAsEveryOtherChannel(float corners)
    {
        foreach (var tall in new[] { false, true })
        {
            Assert.Equal(Dark, Corner(c => c.DrawRoundRect(0, 0, 250, 250, corners, corners, new SKPaint { Color = SKColors.Black, IsAntialias = true }), tall));
        }
    }

    [Fact]
    public void BlackLetteringWithoutABackgroundStaysReadable() =>
        Assert.True(Corner(c => c.DrawRect(20, 100, 210, 20, new SKPaint { Color = SKColors.Black, IsStroke = true, StrokeWidth = 4 }), false).Red > 200);

    [Fact]
    public void ALightLogoGetsADarkCard() =>
        Assert.Equal(Dark, Corner(c => c.DrawCircle(125, 125, 90, new SKPaint { Color = SKColors.White }), false));

    private static SKColor Corner(Action<SKCanvas> draw, bool tall)
    {
        using var logo = new SKBitmap(250, 250);
        using (var canvas = new SKCanvas(logo))
        {
            canvas.Clear(SKColors.Transparent);
            draw(canvas);
        }

        using var png = logo.Encode(SKEncodedImageFormat.Png, 100);
        using var card = SKBitmap.Decode(LogoCanvas.Render(png.ToArray(), tall));
        return card.GetPixel(5, 5);
    }
}
