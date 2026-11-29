using Caly.Core.Services.Interfaces;
using Caly.Printing.Core;
using SkiaSharp;

namespace Caly.Printing.Tests;

public class PrintServiceHelperTests
{
    // Unix auto-orientation renders a landscape page at rotation 90, and it has always turned it
    // clockwise: the page's top-left corner must land in the bitmap's top-right corner.
    [Fact]
    public async Task RenderPageToBitmapAsync_Rotation90_TurnsThePageClockwise()
    {
        // A4 portrait (595×842 pt), with its corner mark at 72–144 pt from the top-left.
        await using var document = PrintTestDocument.Create("sample.pdf", true);

        using var bitmap = await PrintServiceHelper.RenderPageToBitmapAsync(document,
            new PrintPageInfo(1, Rotation: 90), CancellationToken.None, overridePpiScale: 0.5f);

        Assert.NotNull(bitmap);
        Assert.Equal(421, bitmap.Width);  // 842 pt × 0.5
        Assert.Equal(297, bitmap.Height); // 595 pt × 0.5
        Assert.Equal(SKColors.Black, bitmap.GetPixel(367, 54)); // the mark, now top right
        Assert.Equal(SKColors.White, bitmap.GetPixel(54, 54));  // top left stays empty
    }

    [Fact]
    public void ConvertToGrayscaleInPlace_PureRed_GivesBT601Luma()
    {
        // BT.601: Y = 0.299*R + 0.587*G + 0.114*B
        // Pure red (255,0,0) → Y ≈ 76.245 → 76
        using var bitmap = new SKBitmap(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.SetPixel(0, 0, new SKColor(255, 0, 0, 255));

        PrintServiceHelper.ConvertToGrayscaleInPlace(bitmap);

        var p = bitmap.GetPixel(0, 0);
        Assert.Equal(76, p.Red);
        Assert.Equal(76, p.Green);
        Assert.Equal(76, p.Blue);
        Assert.Equal(255, p.Alpha);
    }

    [Fact]
    public void ConvertToGrayscaleInPlace_PureWhite_StaysWhite()
    {
        using var bitmap = new SKBitmap(2, 2, SKColorType.Bgra8888, SKAlphaType.Premul);
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
                bitmap.SetPixel(x, y, SKColors.White);

        PrintServiceHelper.ConvertToGrayscaleInPlace(bitmap);

        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
            {
                var p = bitmap.GetPixel(x, y);
                Assert.Equal(255, p.Red);
                Assert.Equal(255, p.Green);
                Assert.Equal(255, p.Blue);
            }
    }

    [Fact]
    public void ConvertToGrayscaleInPlace_PureBlack_StaysBlack()
    {
        using var bitmap = new SKBitmap(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.SetPixel(0, 0, SKColors.Black);

        PrintServiceHelper.ConvertToGrayscaleInPlace(bitmap);

        var p = bitmap.GetPixel(0, 0);
        Assert.Equal(0, p.Red);
        Assert.Equal(0, p.Green);
        Assert.Equal(0, p.Blue);
    }

    // SharpIppNext >= 4.1.1 sends a Content-Length computed from the document stream
    // (Length - the position captured when the request content was built) and 4.2.4 rewinds
    // to that same position before every send. A stream handed to Send-Document must therefore
    // be seekable and start at offset 0, or CUPS receives a truncated JPEG.
    [Fact]
    public void EncodeJpeg_ReturnsSeekableStreamAtOffsetZero()
    {
        using var bitmap = new SKBitmap(8, 8, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.Red);

        using var stream = PrintServiceHelper.EncodeJpeg(bitmap, ppi: 600);

        Assert.True(stream.CanSeek);
        Assert.Equal(0, stream.Position);
        Assert.True(stream.Length > 0);

        // The whole JPEG is readable from the returned position.
        var bytes = new byte[stream.Length];
        Assert.Equal(bytes.Length, stream.Read(bytes, 0, bytes.Length));

        // JPEG SOI marker.
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xD8, bytes[1]);
    }

    // CUPS prints an unscaled JPEG at pixels ÷ JFIF density, so the density must survive encoding.
    [Fact]
    public void EncodeJpeg_WritesJfifDensityInDotsPerInch()
    {
        using var bitmap = new SKBitmap(8, 8, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.White);

        using var stream = PrintServiceHelper.EncodeJpeg(bitmap, ppi: 600);
        byte[] bytes = stream.ToArray();

        Assert.Equal("JFIF\0"u8.ToArray(), bytes[6..11]);
        Assert.Equal(1, bytes[13]);                 // units: dots per inch
        Assert.Equal(600, (bytes[14] << 8) | bytes[15]);
        Assert.Equal(600, (bytes[16] << 8) | bytes[17]);

        // Skia still decodes it.
        using var decoded = SKBitmap.Decode(bytes);
        Assert.Equal(8, decoded.Width);
    }
}
