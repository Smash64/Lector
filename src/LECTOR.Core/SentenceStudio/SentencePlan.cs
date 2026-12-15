using System.Text.RegularExpressions;

namespace Lector.Core.SentenceStudio;

// Only unambiguous top-level boundaries are eligible for separate model requests.
// The less restrictive reading hints below never change the source or the final analysis.
internal sealed partial record SentencePlan(TextSpan[] Parts, bool Coordinated)
{
    private const RegexOptions Flags = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    [GeneratedRegex(@"^(?:d['’]une part\b|on the one hand\b|first(?:ly)?\b|premièrement\b|一方面|第一[、，])", Flags)]
    private static partial Regex FirstMarker();
    [GeneratedRegex(@"(?:\b(?:et\s+)?d['’]autre part\b|\b(?:and\s+)?on the other hand\b|\bsecond(?:ly)?\b|\bdeuxièmement\b|另一方面|第二[、，])", Flags)]
    private static partial Regex SecondMarker();
    [GeneratedRegex(@"^(?:(?:et|mais|or|and|but|yet)\s+)?(?:je|tu|il|elle|on|nous|vous|ils|elles|i|we|you|he|she|they|it)\s+\p{L}", Flags)]
    private static partial Regex Matrix();
    [GeneratedRegex(@"^en\s+[\p{L}’'-]+ant\b", Flags)]
    private static partial Regex Gerund();

    internal static IEnumerable<int> Separators(string s, int probe = -1)
    {
        var ends = new Stack<char>();
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (i == probe && ends.Count == 0) yield return i;
            if (ends.TryPeek(out var end) && c == end) { ends.Pop(); continue; }
            var close = c switch
            {
                '(' => ')', '（' => '）', '[' => ']', '{' => '}', '«' => '»', '“' => '”',
                '"' => '"', '「' => '」', '–' or '—' when i > 0 && char.IsWhiteSpace(s[i - 1]) => c, _ => '\0'
            };
            if (close != '\0') ends.Push(close);
            else if (ends.Count == 0 && c is ',' or '，' or ':' or '：' or ';' or '；') yield return i;
        }
    }

    internal static int After(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    internal static int FrontedEnd(string text, int[] cuts)
    {
        if (!Gerund().IsMatch(text)) return -1;
        foreach (var i in cuts.Reverse())
            if (text[i] is ',' && Matrix().IsMatch(text.AsSpan(After(text, i + 1)))) return i;
        return -1;
    }

    internal static SentencePlan? Create(string source)
    {
        if (source.Length < 760) return null;
        var cuts = Separators(source).ToArray();
        var paired = SecondMarker().Matches(source);
        foreach (var at in cuts)
        {
            if (at < 160 || source[at] is not (':' or '：' or ';' or '；')) continue;
            var first = After(source, at + 1);
            if (!FirstMarker().IsMatch(source.AsSpan(first)) || paired.Count != 1) continue;
            var second = paired[0].Index;
            if (second - first < 95 || source.Length - second < 95) continue;
            // A quoted occurrence of the second marker is not a sibling.
            if (!Separators(source, second).Contains(second)) continue;
            var firstEnd = second;
            while (firstEnd > first && char.IsWhiteSpace(source[firstEnd - 1])) firstEnd--;
            if (source[firstEnd - 1] is ';' or '；' or ',' or '，') firstEnd--;
            return new([Trim(source, 0, at), Trim(source, first, firstEnd), Trim(source, second, source.Length)], false);
        }

        // Keep lists, appositions across semicolons and subordinate continuations together.
        if (!Matrix().IsMatch(source)) return null;
        var joins = cuts.Where(i => source[i] is ';' or '；' or ',').Where(i =>
        {
            var rest = source.AsSpan(After(source, i + 1));
            return Matrix().IsMatch(rest) && (source[i] != ',' ||
                rest.StartsWith("mais ", StringComparison.OrdinalIgnoreCase) ||
                rest.StartsWith("but ", StringComparison.OrdinalIgnoreCase));
        }).ToArray();
        if (joins.Length != 1 || joins[0] < 240 || source.Length - joins[0] < 240) return null;
        return new([Trim(source, 0, joins[0]), Trim(source, joins[0] + 1, source.Length)], true);
    }

    internal static TextSpan Trim(string text, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return new(start, end - start);
    }
}

// Keep only verified branches of the last interrupted passage, in memory. A successful
// reanalysis always starts fresh, and a different provider/configuration invalidates reuse.
public sealed class SentenceAnalysisSession
{
    private (string, string, string?, string?, string?, string?) key;
    private SentenceAnalysisResult?[]? saved;
    private long started;

    internal SentenceAnalysisResult?[]? Begin(string text, string provider, string? reply, string? translation,
        string? model, string? effort, int count)
    {
        var current = (text, provider, reply, translation, model, effort);
        if (count < 2) { Clear(); return null; }
        if (key != current || saved?.Length != count || Environment.TickCount64 - started > 600_000)
        {
            key = current;
            saved = new SentenceAnalysisResult?[count];
            started = Environment.TickCount64;
        }
        return saved;
    }

    public void Clear()
    {
        key = default;
        saved = null;
    }
}
