using System.Text;
using System.Text.RegularExpressions;

namespace Lector.Core.SentenceStudio;

public static partial class SentenceSourceCleaner
{
    private const string Word = "word";
    private const string Marker = "marker";
    private const string Plain = "plain";

    [GeneratedRegex(@"(?<![\p{L}\p{M}\p{N}_/\-])(?<word>\p{L}[\p{L}\p{M}]*)(?<marker>(?:[⁰¹²³⁴⁵⁶⁷⁸⁹]{1,3}|\[[1-9][0-9]{0,2}\]|〔[1-9][0-9]{0,2}〕|［[1-9][0-9]{0,2}］)(?=[\u3400-\u9fff]|[^\p{L}\p{M}\p{N}_/\-]|\z)|(?<plain>[1-9][0-9]?)(?![\p{L}\p{M}\p{N}_/\-]))(?![.,][0-9])",
        RegexOptions.CultureInvariant)]
    private static partial Regex AttachedMarker();

    [GeneratedRegex(@"\b(?:à|aux|ce|ces|cet|cette|de|des|du|la|le|les|leur|leurs|ma|mes|mon|nos|notre|sa|ses|son|ta|tes|ton|un|une|vos|votre|a|an|her|his|its|my|our|that|the|their|these|this|those|your)\s+$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DeterminerBeforeWord();

    [GeneratedRegex(@"^\s+(?:and|before|because|but|from|in|of|on|or|that|to|was|were|where|which|who|with|à|avant|car|comme|dans|de|depuis|dont|en|et|mais|ou|où|par|pour|quand|que|qui|sans|sur)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProseAfterMarker();

    public static string Prepare(string source) => RemoveFootnoteMarkers(JoinWrappedLines(source));

    /// <summary>Joins copied lines within a paragraph and keeps blank lines as paragraph boundaries.</summary>
    public static string JoinWrappedLines(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var text = source.Replace("\u2029", "\n\n", StringComparison.Ordinal).ReplaceLineEndings("\n");
        if (!text.Contains('\n'))
            return text;

        var output = new StringBuilder(text.Length);
        var paragraphBreak = false;
        foreach (var range in text.AsSpan().Split('\n'))
        {
            var line = text.AsSpan(range).Trim();
            // Markdown's trailing backslash encodes a visual line break in copied prose.
            if (range.End.Value < text.Length && line.Length > 1 && line[^1] == '\\' &&
                line[^2] != '\\' && !line[..^1].Contains('\\')) line = line[..^1].TrimEnd();
            if (line.IsEmpty)
            {
                paragraphBreak = true;
                continue;
            }

            if (output.Length > 0)
            {
                if (paragraphBreak)
                    output.Append("\n\n");
                else if (NeedsWordSpace(output[^1], line[0]))
                    output.Append(' ');
            }

            output.Append(line);
            paragraphBreak = false;
        }

        return output.ToString();
    }

    private static bool NeedsWordSpace(char previous, char next) =>
        previous is not ('(' or '[' or '{' or '「' or '『' or '《' or '〈' or '（' or '【') &&
        next is not (',' or '.' or ')' or ']' or '}' or '」' or '』' or '》' or '〉' or '）' or '】'
            or '、' or '。' or '，' or '；' or '：' or '！' or '？') &&
        !(IsUnspacedScript(next) &&
          (IsUnspacedScript(previous) || previous is '、' or '。' or '，' or '；' or '：' or '！' or '？'
              or '」' or '』' or '》' or '〉' or '）' or '】'));

    private static bool IsUnspacedScript(char value) => IsHan(value) || value is >= '\u3040' and <= '\u30ff';

    /// <summary>Removes likely reading footnote markers without changing the remaining UTF-16 text.</summary>
    public static string RemoveFootnoteMarkers(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return AttachedMarker().Replace(source, match =>
        {
            var word = match.Groups[Word];
            var suffix = source.AsSpan(match.Index + match.Length);
            var next = suffix.TrimStart();
            if (!next.IsEmpty && next[0] is '=' or '+' or '−' or '×' or '÷' or '*' or '/' or '^' or '<' or '>' or '≤' or '≥')
                return match.Value;

            var precedingStart = Math.Max(0, match.Index - 24);
            var hasDeterminer = DeterminerBeforeWord().IsMatch(source.AsSpan(precedingStart, match.Index - precedingStart));
            var followedByProse = ProseAfterMarker().IsMatch(suffix[..Math.Min(28, suffix.Length)]);
            if (match.Groups[Plain].Success)
            {
                // A plain digit suffix is also common in names and codes. Require sentence context.
                if (word.Length < 4 || word.Value.Any(char.IsUpper) || word.Value is "covid" or "isbn" or "version" or "python" ||
                    !hasDeterminer || (!followedByProse && !next.IsEmpty && suffix[0] is not ('.' or ',' or ';' or ':' or '!' or '?')))
                    return match.Value;
            }
            else
            {
                var followsHan = IsHan(word.ValueSpan[^1]);
                var precedesHan = !suffix.IsEmpty && IsHan(suffix[0]);
                var bracketed = match.Groups[Marker].ValueSpan[0] is '[' or '〔' or '［';
                if (!followsHan && (precedesHan || word.Length < 4 || (bracketed && !hasDeterminer && !followedByProse)))
                    return match.Value;
            }

            return word.Value;
        });
    }

    private static bool IsHan(char value) => value is >= '\u3400' and <= '\u9fff';
}
