using Caly.Core.Services.Interfaces;
using Caly.Printing.Unix;

namespace Caly.Printing.Tests;

public class IppAttributeMappingTests
{
    private static PrinterCapabilities AllSupported() => new(
        SupportsLandscape: true,
        IsColorDevice: true,
        SupportsMonochromeDirective: true,
        SupportedNumberUp: [1, 2, 4]);

    [Fact]
    public void MapOrientation_Portrait_Returns3()
    {
        var settings = new PrintSettings(Orientation: PrintOrientation.Portrait);
        Assert.Equal(3, IppAttributeMapping.MapOrientation(settings, AllSupported()));
    }

    [Fact]
    public void MapOrientation_Landscape_WhenSupported_Returns4()
    {
        var settings = new PrintSettings(Orientation: PrintOrientation.Landscape);
        Assert.Equal(4, IppAttributeMapping.MapOrientation(settings, AllSupported()));
    }

    [Fact]
    public void MapOrientation_Landscape_WhenNotSupported_ReturnsNull()
    {
        var settings = new PrintSettings(Orientation: PrintOrientation.Landscape);
        var caps = AllSupported() with { SupportsLandscape = false };
        Assert.Null(IppAttributeMapping.MapOrientation(settings, caps));
    }

    [Fact]
    public void MapOrientation_Auto_ReturnsNull()
    {
        var settings = new PrintSettings(Orientation: PrintOrientation.Auto);
        Assert.Null(IppAttributeMapping.MapOrientation(settings, AllSupported()));
    }

    [Fact]
    public void MapColorMode_Mono_WhenSupported_ReturnsMonochrome()
    {
        var settings = new PrintSettings(ColorMode: PrintColorMode.Monochrome);
        Assert.Equal("monochrome", IppAttributeMapping.MapColorMode(settings, AllSupported()));
    }

    [Fact]
    public void MapColorMode_Mono_WhenNotSupported_ReturnsNull()
    {
        var settings = new PrintSettings(ColorMode: PrintColorMode.Monochrome);
        var caps = AllSupported() with { SupportsMonochromeDirective = false };
        Assert.Null(IppAttributeMapping.MapColorMode(settings, caps));
    }

    [Fact]
    public void MapColorMode_Color_ReturnsNull()
    {
        var settings = new PrintSettings(ColorMode: PrintColorMode.Color);
        Assert.Null(IppAttributeMapping.MapColorMode(settings, AllSupported()));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    public void MapNumberUp_Supported_PassesThrough(int requested, int expected)
    {
        var settings = new PrintSettings(PagesPerSheet: requested);
        Assert.Equal(expected, IppAttributeMapping.MapNumberUp(settings, AllSupported()));
    }

    [Fact]
    public void MapNumberUp_NotSupported_FallsBackToOne()
    {
        var settings = new PrintSettings(PagesPerSheet: 2);
        var caps = AllSupported() with { SupportedNumberUp = new[] { 1 } };
        Assert.Equal(1, IppAttributeMapping.MapNumberUp(settings, caps));
    }

    [Theory]
    [InlineData(PrintFitMode.FitToPage, IppAttributeMapping.IppPrintScaling.Fit)]
    [InlineData(PrintFitMode.ActualSize, IppAttributeMapping.IppPrintScaling.None)]
    [InlineData(PrintFitMode.ShrinkToFit, IppAttributeMapping.IppPrintScaling.AutoFit)]
    [InlineData(PrintFitMode.CustomScale, IppAttributeMapping.IppPrintScaling.None)]
    public void MapFitMode_ReturnsExpectedScaling(PrintFitMode fit, IppAttributeMapping.IppPrintScaling expected)
    {
        var settings = new PrintSettings(FitMode: fit);
        Assert.Equal(expected, IppAttributeMapping.MapFitMode(settings));
    }

    // --- MapNumberUpSupported (number-up-supported, reported as Range[]) ---

    [Fact]
    public void MapNumberUpSupported_AttributeAbsent_KeepsConventionalSet()
    {
        // Null means the printer did not report number-up-supported: don't downgrade it to 1-up.
        Assert.Equal(new[] { 1, 2, 4 }, IppAttributeMapping.MapNumberUpSupported(null));
    }

    [Fact]
    public void MapNumberUpSupported_EmptySet_KeepsConventionalSet()
    {
        Assert.Equal(new[] { 1, 2, 4 }, IppAttributeMapping.MapNumberUpSupported([]));
    }

    [Fact]
    public void MapNumberUpSupported_SetOfIntegers_KeepsOnlyOfferedValues()
    {
        // A plain 1setOf integer arrives as one-value spans; 6/9/16 are not offered by the dialog.
        (int, int)[] reported = [(1, 1), (2, 2), (4, 4), (6, 6), (9, 9), (16, 16)];

        Assert.Equal(new[] { 1, 2, 4 }, IppAttributeMapping.MapNumberUpSupported(reported));
    }

    [Fact]
    public void MapNumberUpSupported_RangeOfInteger_ExpandsInclusively()
    {
        // rangeOfInteger 1..4 covers every value the dialog offers.
        Assert.Equal(new[] { 1, 2, 4 }, IppAttributeMapping.MapNumberUpSupported([(1, 4)]));
    }

    [Fact]
    public void MapNumberUpSupported_RangeStoppingBefore4_DropsFourUp()
    {
        Assert.Equal(new[] { 1, 2 }, IppAttributeMapping.MapNumberUpSupported([(1, 3)]));
    }

    [Fact]
    public void MapNumberUpSupported_OneUpOnlyPrinter_DropsTwoAndFourUp()
    {
        Assert.Equal(new[] { 1 }, IppAttributeMapping.MapNumberUpSupported([(1, 1)]));
    }

    [Fact]
    public void MapNumberUpSupported_SparseSet_SkipsGaps()
    {
        // Supports 1 and 4 but not 2.
        Assert.Equal(new[] { 1, 4 }, IppAttributeMapping.MapNumberUpSupported([(1, 1), (4, 4)]));
    }

    [Fact]
    public void MapNumberUpSupported_AlwaysIncludesOne()
    {
        // RFC 8011 requires 1 in number-up-supported; a printer omitting it must not leave the
        // dialog with no valid selection.
        Assert.Equal(new[] { 1, 2 }, IppAttributeMapping.MapNumberUpSupported([(2, 2)]));
    }

    [Fact]
    public void MapNumberUpSupported_FeedsMapNumberUp()
    {
        // End to end: a 1-up-only printer forces PagesPerSheet back to 1.
        var caps = AllSupported() with
        {
            SupportedNumberUp = IppAttributeMapping.MapNumberUpSupported([(1, 1)])
        };

        Assert.Equal(1, IppAttributeMapping.MapNumberUp(new PrintSettings(PagesPerSheet: 4), caps));
    }

    // A4 media (210×297 mm) at 600 dpi, in printer dots.
    private const int A4W = 4960, A4H = 7015;

    [Theory]
    [InlineData(595f, 842f, 0)]   // portrait page
    [InlineData(842f, 595f, 0)]   // landscape page: fits the paper turned, not shrunk to its width
    [InlineData(842f, 595f, 90)]  // landscape page turned upright
    public void ComputeJpegRender_FitToPage_RendersAtPrinterDpi(float w, float h, int rotation)
    {
        var (scale, ppi) = IppAttributeMapping.ComputeJpegRender(w, h, rotation, 600, 600, A4W, A4H,
            new PrintSettings(FitMode: PrintFitMode.FitToPage));

        Assert.Equal(600f / 72f, scale, 0.01f);
        Assert.Equal(600, ppi);
    }

    [Theory]
    [InlineData(288f, 432f, 0)]   // a 4×6 in page, well inside the paper
    [InlineData(595f, 420f, 90)]  // an A5 landscape page, turned upright by auto-orientation
    public void ComputeJpegRender_ActualSize_DensityMatchesRender(float w, float h, int rotation)
    {
        var (scale, ppi) = IppAttributeMapping.ComputeJpegRender(w, h, rotation, 600, 600, A4W, A4H,
            new PrintSettings(FitMode: PrintFitMode.ActualSize));

        Assert.Equal(600f / 72f, scale, 0.001f);
        Assert.Equal(600, ppi);
    }

    [Fact]
    public void ComputeJpegRender_CustomScaleOverflow_CapsPixelsButKeepsPrintedSize()
    {
        var (scale, ppi) = IppAttributeMapping.ComputeJpegRender(595, 842, 0, 600, 600, A4W, A4H,
            new PrintSettings(FitMode: PrintFitMode.CustomScale, CustomScalePercent: 400));

        // No bigger than the page fitted to the paper...
        Assert.True(595 * scale <= A4W + 1);

        // ...yet CUPS, printing pixels ÷ density, still prints it at 400 %.
        float printedInches = 595 * scale / ppi;
        Assert.Equal(4 * 595 / 72f, printedInches, 0.1f);
    }

    [Theory]
    [InlineData("report.pdf", 1, 10)]   // fits: unchanged
    [InlineData("a", 300, 255)]         // 1-byte chars
    [InlineData("é", 200, 127)]         // 2-byte chars: 254 bytes, the 128th would make 256
    [InlineData("😀", 100, 126)]        // surrogate pairs (4 bytes): 63 whole emoji, never half of one
    public void TruncateName_FitsIn255Utf8Octets(string unit, int repeat, int expectedLength)
    {
        string name = string.Concat(Enumerable.Repeat(unit, repeat));

        string result = IppAttributeMapping.TruncateName(name);

        Assert.Equal(expectedLength, result.Length);
        Assert.StartsWith(result, name, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result) <= 255);
        Assert.False(char.IsHighSurrogate(result[^1]));
    }
}
