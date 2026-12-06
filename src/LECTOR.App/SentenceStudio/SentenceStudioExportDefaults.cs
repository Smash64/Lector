using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Lector.Core.SentenceStudio;
using Microsoft.Win32;
using Windows.Data.Text;

namespace Lector.App.SentenceStudio;

internal sealed partial class SentenceStudioExportDefaults(string? dataDirectory)
{
    internal const string FileName = "sentence-studio-export-format.txt";
    private static readonly string[] Extensions = [".svg", ".emf", ".pdf", ".png", ".html"];
    private readonly string? path = dataDirectory is null ? null : Path.Combine(dataDirectory, FileName);
    private string? lastFormat;

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+(?:['’ʼ\-‐‑][\p{L}\p{M}\p{Nd}]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    internal SaveFileDialog CreateDialog(SentenceAnalysis analysis, bool tree, bool pdfAvailable, string title)
    {
        var formats = Extensions.Where(extension =>
            (pdfAvailable || extension != ".pdf") && (!tree || extension != ".png")).ToArray();
        var filter = formats.Select(extension => $"{extension[1..].ToUpperInvariant()} (*{extension})|*{extension}");
        var selected = Array.IndexOf(formats, ReadFormat());
        if (selected < 0)
            selected = Array.IndexOf(formats, pdfAvailable ? ".pdf" : ".svg");
        return new SaveFileDialog
        {
            Title = title,
            FileName = SuggestedName(analysis, tree),
            Filter = string.Join('|', filter),
            FilterIndex = selected + 1
        };
    }

    internal void Remember(string extension)
    {
        if (lastFormat == extension)
            return;

        lastFormat = extension;
        if (path is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SentenceStudioImageFile.Save(path, stream => stream.Write(Encoding.ASCII.GetBytes(extension)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Keep the choice for this session if its preference file cannot be written.
        }
    }

    private string? ReadFormat()
    {
        if (lastFormat is not null || path is null)
            return lastFormat;

        try { return lastFormat = File.ReadAllText(path).Trim(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string SuggestedName(SentenceAnalysis analysis, bool tree)
    {
        var source = analysis.OriginalText;
        var words = OpeningWords(source, analysis.Language);
        var stem = words.Length == 0 ? "LECTOR" : string.Join(' ', words);
        const int limit = 120;
        if (stem.Length > limit)
        {
            var end = 0;
            while (end < limit)
            {
                var length = StringInfo.GetNextTextElementLength(stem.AsSpan(end));
                if (end + length > limit)
                    break;
                end += length;
            }
            stem = end > 0 ? stem[..end].TrimEnd() : "LECTOR";
        }
        return stem + (tree ? "_ST" : "_SB");
    }

    private static string[] OpeningWords(string source, string? language)
    {
        var primary = language?.Split('-', 2)[0].ToLowerInvariant();
        if (primary is "zh" or "ja" or "ko" or "th" or "lo" or "km" or "my")
        {
            try
            {
                var words = new WordsSegmenter(language!).GetTokens(source)
                    .SelectMany(token => Word().Matches(token.Text).Select(match => match.Value))
                    .Take(3).ToArray();
                if (words.Length > 0)
                    return words;
            }
            catch (Exception error) when (error is ArgumentException or COMException) { }
        }

        var result = new List<string>(3);
        foreach (var match in Word().EnumerateMatches(source))
        {
            result.Add(source.Substring(match.Index, match.Length));
            if (result.Count == 3)
                break;
        }
        return result.ToArray();
    }
}
