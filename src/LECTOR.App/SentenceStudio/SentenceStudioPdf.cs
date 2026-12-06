using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Lector.App.SentenceStudio;

internal static class SentenceStudioPdf
{
    private const double MaximumPagePixels = 19_200;

    internal static bool IsAvailable() => InstalledBrowsers().Any();

    internal static async Task<byte[]> CreateAsync(byte[] svg)
    {
        var browsers = InstalledBrowsers().ToArray();
        if (browsers.Length == 0)
            throw new InvalidOperationException("Microsoft Edge or Google Chrome is required for PDF export.");

        var page = CreatePage(svg);
        Exception? lastFailure = null;
        foreach (var browser in browsers)
        {
            try { return await PrintAsync(browser, page).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or TimeoutException or Win32Exception)
            {
                lastFailure = error;
            }
        }
        throw new IOException("The installed browser could not generate the PDF.", lastFailure);
    }

    private static IEnumerable<string> InstalledBrowsers()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        string[] installs = [@"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe"];
        return installs.SelectMany(install => roots.Where(root => root.Length > 0).Select(root => Path.Combine(root, install)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists);
    }

    private static string CreatePage(byte[] source)
    {
        using var bytes = new MemoryStream(source, writable: false);
        using var reader = XmlReader.Create(bytes, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var svg = XElement.Load(reader, LoadOptions.PreserveWhitespace);
        if (svg.Name != XName.Get("svg", "http://www.w3.org/2000/svg"))
            throw new InvalidDataException("A valid sentence diagram is required for PDF export.");

        var width = ReadDimension(svg, "width");
        var height = ReadDimension(svg, "height");
        var scale = Math.Min(1, MaximumPagePixels / Math.Max(width, height));
        var pageWidth = (width * scale).ToString("0.###", CultureInfo.InvariantCulture);
        var pageHeight = (height * scale).ToString("0.###", CultureInfo.InvariantCulture);

        // Fixed positioning avoids creating another page when a fractional page size rounds down.
        return $$"""
            <!doctype html>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <style>
            @page { size: {{pageWidth}}px {{pageHeight}}px; margin: 0; }
            html, body { margin: 0; padding: 0; background: transparent; }
            svg { position: fixed; inset: 0; display: block; width: 100%; height: 100%; }
            </style>
            {{svg.ToString(SaveOptions.DisableFormatting)}}
            """;
    }

    private static double ReadDimension(XElement svg, string name)
    {
        if (double.TryParse((string?)svg.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            double.IsFinite(value) && value > 0)
            return value;
        throw new InvalidDataException("The sentence diagram has no printable page size.");
    }

    private static async Task<byte[]> PrintAsync(string browser, string page)
    {
        var directory = Directory.CreateTempSubdirectory("lector-pdf-");
        var input = Path.Combine(directory.FullName, "diagram.html");
        try
        {
            var output = Path.Combine(directory.FullName, "diagram.pdf");
            await File.WriteAllTextAsync(input, page, Encoding.UTF8).ConfigureAwait(false);

            var start = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true };
            string[] arguments =
            [
                "--headless", "--no-first-run", "--no-default-browser-check", "--disable-background-networking",
                "--disable-component-update", "--disable-sync", "--disable-extensions", "--no-pdf-header-footer",
                "--host-resolver-rules=MAP * ~NOTFOUND", "--proxy-server=http://127.0.0.1:9",
                "--user-data-dir=" + Path.Combine(directory.FullName, "profile"),
                "--print-to-pdf=" + output, new Uri(input).AbsoluteUri
            ];
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start) ?? throw new IOException("The browser could not be started.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (TimeoutException) { }
                throw new TimeoutException("PDF export took too long.");
            }

            if (process.ExitCode != 0 || !File.Exists(output))
                throw new IOException("The browser did not create a PDF.");
            var pdf = await File.ReadAllBytesAsync(output).ConfigureAwait(false);
            if (!pdf.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidDataException("The browser output is not a PDF.");
            return pdf;
        }
        finally
        {
            var temporaryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (directory.Parent is { } parent && parent.FullName.Equals(temporaryRoot, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(input); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                try { directory.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
