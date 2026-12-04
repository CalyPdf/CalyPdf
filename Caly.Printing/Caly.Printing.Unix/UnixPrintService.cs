// Copyright (c) BobLd
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caly.Core;
using Caly.Core.Services.Interfaces;
using Caly.Printing.Core;
using SharpIpp;
using SharpIpp.Models.Requests;
using SharpIpp.Protocol.Models;
using PrintColorMode = SharpIpp.Protocol.Models.PrintColorMode;

namespace Caly.Printing.Unix;

/// <summary>
/// Unix (Linux/macOS) print service.
/// <para>
/// Printer discovery tries CUPS IPP first, then falls back to <c>lpstat -a</c>.
/// Jobs are sent via SharpIppNext as JPEG images over IPP.
/// </para>
/// </summary>
public sealed class UnixPrintService : IPrintService, IDisposable
{
    private const string CupsLocalUriStr = "ipp://localhost:631/";

    /// <summary>
    /// Builds the standard CUPS IPP URI for a named printer on localhost.
    /// </summary>
    private static Uri BuildCupsUri(string printerName)
        => new($"{CupsLocalUriStr}printers/{Uri.EscapeDataString(printerName)}");

    // Re-used across all IPP calls for this service instance.
    private readonly SharpIppClient _ippClient = new();

    private static readonly Uri s_cupsLocalUri = new(CupsLocalUriStr);

    public void Dispose() => _ippClient.Dispose();

    // -------------------------------------------------------------------------
    // Printer discovery
    // -------------------------------------------------------------------------

    public Task<IReadOnlyList<PrinterInfo>> GetAvailablePrintersAsync(CancellationToken token)
    {
        return Task.Run(() => GetUnixPrintersCore(token), token);
    }

    private async Task<IReadOnlyList<PrinterInfo>> GetUnixPrintersCore(CancellationToken token)
    {
        try
        {
            var cupsPrinters = await GetCupsPrintersAsync(token)
                .ConfigureAwait(false);

            if (cupsPrinters.Count > 0)
            {
                return cupsPrinters;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UnixPrintService: CUPS discovery failed: {ex.Message}");
        }

        return await GetLpstatPrintersAsync(token)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<PrinterInfo>> GetCupsPrintersAsync(CancellationToken token)
    {
        Debug.ThrowOnUiThread();

        var request = new CUPSGetPrintersRequest
        {
            OperationAttributes = new CUPSGetPrintersOperationAttributes
            {
                PrinterUri = s_cupsLocalUri
            }
        };

        var response = await _ippClient.GetCUPSPrintersAsync(request, token)
            .ConfigureAwait(false);

        var attrs = response.PrintersAttributes;
        if (attrs is null || attrs.Length == 0)
        {
            return [];
        }

        var result = new List<PrinterInfo>(attrs.Length);
        foreach (var p in attrs)
        {
            // PrinterName is StringWithLanguage?; its string conversion yields null for no-value.
            string? name = p.PrinterName;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var uri = p.PrinterUriSupported?.GetValueOrDefault()?
                          .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u.AbsolutePath)) ??
                      BuildCupsUri(name);

            result.Add(new PrinterInfo(name, uri));
        }

        return result;
    }

    private static async Task<IReadOnlyList<PrinterInfo>> GetLpstatPrintersAsync(CancellationToken token)
    {
        Debug.ThrowOnUiThread();

        var output = await RunProcessAsync("lpstat", ["-a"], token)
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(output))
        {
            return [];
        }

        var result = new List<PrinterInfo>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = line.IndexOf(' ');
            var name = space > 0 ? line[..space] : line;
            if (!string.IsNullOrWhiteSpace(name))
            {
                result.Add(new PrinterInfo(name, BuildCupsUri(name)));
            }
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Printing
    // -------------------------------------------------------------------------

    public async Task<PrinterCapabilities> GetPrinterCapabilitiesAsync(
        PrinterInfo printer,
        CancellationToken token = default)
    {
        Debug.ThrowOnUiThread();

        return MapCapabilities(await GetPrinterAttributesAsync(printer, token).ConfigureAwait(false));
    }

    /// <summary>
    /// Sends Get-Printer-Attributes. Returns <see langword="null"/> if the request fails.
    /// </summary>
    private async Task<PrinterDescriptionAttributes?> GetPrinterAttributesAsync(PrinterInfo printer, CancellationToken token)
    {
        var ippUri = printer.IppUri ?? BuildCupsUri(printer.Name);

        try
        {
            var request = new GetPrinterAttributesRequest
            {
                OperationAttributes = new GetPrinterAttributesOperationAttributes
                {
                    PrinterUri = ippUri,
                    RequestingUserName = Environment.UserName
                }
            };

            var response = await _ippClient.GetPrinterAttributesAsync(request, token).ConfigureAwait(false);
            return response.PrinterAttributes;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UnixPrintService: Get-Printer-Attributes failed: {ex.Message}");
            return null;
        }
    }

    private static PrinterCapabilities MapCapabilities(PrinterDescriptionAttributes? attrs)
    {
        if (attrs is null)
        {
            return ConservativeDefaults();
        }

        try
        {
            // Response attributes are IppValue<T>? (SharpIppNext 5): null when the printer omitted
            // the attribute, IsValue == false when it sent the out-of-band no-value. Both mean
            // "unknown" here, and IppValue<T>.GetValueOrDefault() collapses no-value to default.

            // OrientationRequestedSupported is Orientation[] (enum: Portrait=3, Landscape=4).
            bool supportsLandscape = attrs.OrientationRequestedSupported?.GetValueOrDefault() is { Length: > 0 } orient
                && Array.Exists(orient, o => o == Orientation.Landscape);

            // PrintColorModeSupported is PrintColorMode[], a struct "smart enum" wrapping the
            // RFC 8011 keyword strings ("color", "monochrome", ...).
            // ColorSupported (bool) is a simpler fallback when the mode list is absent.
            var modes = attrs.PrintColorModeSupported?.GetValueOrDefault();
            bool isColor;
            bool monoDirective;

            if (modes is { Length: > 0 })
            {
                isColor = Array.Exists(modes, m => m == PrintColorMode.Color);
                monoDirective = Array.Exists(modes, m =>
                    m == PrintColorMode.Monochrome ||
                    m == PrintColorMode.ProcessMonochrome ||
                    m == PrintColorMode.AutoMonochrome);
            }
            else
            {
                // Attribute missing — fall back to ColorSupported bool if present,
                // otherwise assume color + monochrome both supported.
                isColor = attrs.ColorSupported?.GetValueOrDefault(true) ?? true;
                monoDirective = true;
            }

            // NumberUpSupported is Range[] — IPP allows either a set of integers or a
            // rangeOfInteger, and SharpIppNext models a plain integer as Lower == Upper.
            var nUp = IppAttributeMapping.MapNumberUpSupported(
                attrs.NumberUpSupported?.GetValueOrDefault() is { Length: > 0 } ranges
                    ? Array.ConvertAll(ranges, r => (r.Lower, r.Upper))
                    : null);

            return new PrinterCapabilities(
                SupportsLandscape: supportsLandscape,
                IsColorDevice: isColor,
                SupportsMonochromeDirective: monoDirective,
                SupportedNumberUp: nUp);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UnixPrintService: reading printer attributes failed: {ex.Message}");
            return ConservativeDefaults();
        }
    }

    /// <summary>
    /// The printer's <c>printer-resolution-default</c> in dots per inch, or 200 (what CUPS assumes for
    /// an image without a density, so the old behaviour) when the printer does not report one.
    /// </summary>
    private static (int X, int Y) GetResolutionDpi(PrinterDescriptionAttributes? attrs)
    {
        if (attrs?.PrinterResolutionDefault?.GetValueOrDefault() is { Width: > 0, Height: > 0 } r)
        {
            return r.Units == ResolutionUnit.DotsPerCm
                ? ((int)MathF.Round(r.Width * 2.54f), (int)MathF.Round(r.Height * 2.54f))
                : (r.Width, r.Height);
        }

        return (200, 200);
    }

    private const int HundredthsOfMmPerInch = 2540;

    /// <summary>
    /// The size of the printer's default media (<c>media-col-default</c>) in hundredths of a millimetre.
    /// </summary>
    private static (int W, int H) GetMediaSize(PrinterDescriptionAttributes? attrs)
    {
        var size = attrs?.MediaColDefault?.GetValueOrDefault()?.MediaSize?.GetValueOrDefault();
        int w = size?.XDimension?.GetValueOrDefault().Upper ?? 0;
        int h = size?.YDimension?.GetValueOrDefault().Upper ?? 0;

        // shortcut: A4 when media-col-default is missing; parse media-default's PWG name if a printer needs it.
        return w > 0 && h > 0 ? (w, h) : (21000, 29700);
    }

    private static PrinterCapabilities ConservativeDefaults() => new(
        SupportsLandscape: true,
        IsColorDevice: true,
        SupportsMonochromeDirective: true,
        SupportedNumberUp: IppAttributeMapping.OfferedNumberUp);

    public Task PrintDocumentAsync(
        PrinterInfo printer,
        IPdfDocumentService documentService,
        IReadOnlyList<PrintPageInfo> pages,
        PrintSettings settings,
        IProgress<int>? progress,
        CancellationToken token)
    {
        Debug.ThrowOnUiThread();

        return PrintIppAsync(printer, documentService, pages, settings, progress, token);
    }

    // -------------------------------------------------------------------------
    // Unix — IPP path (JPEG images)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Renders each page to a JPEG and sends all pages as a single CUPS job using
    /// <c>Create-Job</c> followed by one <c>Send-Document</c> per page.
    /// <para>
    /// <c>RequestingUserName</c> is set on every request. For localhost connections CUPS
    /// trusts this attribute as the authenticated user, which satisfies the
    /// <c>Require user @OWNER</c> policy that <c>Send-Document</c> enforces.
    /// Without it, <c>Send-Document</c> returns HTTP 401 even from localhost.
    /// </para>
    /// </summary>
    private async Task PrintIppAsync(
        PrinterInfo printer,
        IPdfDocumentService documentService,
        IReadOnlyList<PrintPageInfo> pages,
        PrintSettings settings,
        IProgress<int>? progress,
        CancellationToken token)
    {
        var attrs = await GetPrinterAttributesAsync(printer, token).ConfigureAwait(false);
        var caps = MapCapabilities(attrs);

        // Pages render at the printer's resolution; the media size bounds them (see ComputeJpegRender).
        var (dpiX, dpiY) = GetResolutionDpi(attrs);
        var (mediaW, mediaH) = GetMediaSize(attrs);
        int mediaDotsW = (int)(mediaW * (long)dpiX / HundredthsOfMmPerInch);
        int mediaDotsH = (int)(mediaH * (long)dpiY / HundredthsOfMmPerInch);

        string docName = IppAttributeMapping.TruncateName(documentService.FileName ?? "Document");
        string userName = Environment.UserName;
        int? jobId = null;
        bool jobClosed = false;
        int pagesProcessed = 0;

        try
        {
            var jobTemplate = IppJobTemplateFactory.Build(settings, caps);

            // Create-Job owns all pages in one queue entry and sets the job owner so
            // subsequent Send-Document requests pass the @OWNER policy check.
            var createRequest = new CreateJobRequest
            {
                OperationAttributes = new CreateJobOperationAttributes
                {
                    PrinterUri = printer.IppUri,
                    RequestingUserName = userName,
                    JobName = docName
                },
                JobTemplateAttributes = jobTemplate
            };

            var createResponse = await _ippClient.CreateJobAsync(createRequest, token)
                .ConfigureAwait(false);

            if ((short)createResponse.StatusCode >= 0x0100)
            {
                throw new InvalidOperationException($"The printer rejected the job (IPP status {createResponse.StatusCode:X4}: {createResponse.StatusCode}).");
            }

            jobId = createResponse.JobAttributes?.JobId
                ?? throw new InvalidOperationException("The printer did not return a job-id.");

            for (int i = 0; i < pages.Count; i++)
            {
                token.ThrowIfCancellationRequested();

                var size = await documentService.GetPageSizeAsync(pages[i].PageNumber, token).ConfigureAwait(false);
                if (size is null)
                {
                    continue;
                }

                float ppW = (float)size.Value.Width;
                float ppH = (float)size.Value.Height;

                // Auto-orientation: render a page that is wider than tall turned by 90°.
                bool autoRotate = settings.Orientation == PrintOrientation.Auto
                                  && PrintLayout.ShouldRotateForAutoOrientation(ppW, ppH);
                var page = pages[i] with { Rotation = (pages[i].Rotation + (autoRotate ? 90 : 0)) % 360 };
                var (scale, ppi) = IppAttributeMapping.ComputeJpegRender(ppW, ppH, page.Rotation,
                    dpiX, dpiY, mediaDotsW, mediaDotsH, settings);

                // Render one page, encode it, then dispose — only one bitmap in memory at a time.
                var bitmap = await PrintServiceHelper.RenderPageToBitmapAsync(documentService, page, token, scale)
                    .ConfigureAwait(false);

                try
                {
                    if (bitmap is null)
                    {
                        continue;
                    }

                    // Grayscale fallback when caps say no.
                    if (IppAttributeMapping.NeedsAppSideGrayscale(settings, caps))
                    {
                        PrintServiceHelper.ConvertToGrayscaleInPlace(bitmap);
                    }

                    bool isLast = i == pages.Count - 1;

                    using var jpegStream = PrintServiceHelper.EncodeJpeg(bitmap, ppi);

                    var sendRequest = new SendDocumentRequest
                    {
                        Document = jpegStream,
                        OperationAttributes = new SendDocumentOperationAttributes
                        {
                            PrinterUri = printer.IppUri,
                            RequestingUserName = userName,
                            JobId = jobId.Value,
                            DocumentFormat = DocumentFormat.ImageJpeg,
                            LastDocument = isLast
                        }
                    };

                    var sendResponse = await _ippClient.SendDocumentAsync(sendRequest, token)
                        .ConfigureAwait(false);

                    if ((short)sendResponse.StatusCode >= 0x0100)
                    {
                        throw new InvalidOperationException($"Send-Document failed (IPP status {sendResponse.StatusCode:X4}: {sendResponse.StatusCode}).");
                    }

                    if (isLast)
                    {
                        jobClosed = true;
                    }

                    progress?.Report(++pagesProcessed);
                }
                finally
                {
                    bitmap?.Dispose();
                }
            }
        }
        finally
        {
            // If the job was opened but never closed (exception, cancellation, or all pages
            // rendered null), close it so it does not linger in the queue.
            // CancellationToken.None ensures cleanup always runs.
            if (jobId.HasValue && !jobClosed)
            {
                using var emptyStream = new System.IO.MemoryStream();
                var finalRequest = new SendDocumentRequest
                {
                    Document = emptyStream,
                    OperationAttributes = new SendDocumentOperationAttributes
                    {
                        PrinterUri = printer.IppUri,
                        RequestingUserName = userName,
                        JobId = jobId.Value,
                        DocumentFormat = DocumentFormat.ImageJpeg,
                        LastDocument = true
                    }
                };

                _ = await _ippClient.SendDocumentAsync(finalRequest, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
    
    private static async Task<string> RunProcessAsync(string command, string[] args, CancellationToken token)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(psi);
        if (process is null)
        {
            return string.Empty;
        }

        var output = await process.StandardOutput.ReadToEndAsync(token).ConfigureAwait(false);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        return output;
    }
}
