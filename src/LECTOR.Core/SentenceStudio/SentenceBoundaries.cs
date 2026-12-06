namespace Lector.Core.SentenceStudio;

public static class SentenceBoundaries
{
    private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase)
        { "M", "Mme", "Mlle", "Dr", "Pr", "Mr", "Mrs", "Ms", "Prof", "St", "Ste", "Sr", "Sra", "Fig", "No", "p", "pp", "e.g", "i.e", "z.B" };

    public static IReadOnlyList<TextSpan> Split(string text)
    {
        var spans = new List<TextSpan>();
        var start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        for (var i = start; i < text.Length; i++)
        {
            if (!IsStop(text[i]) || i == start) continue;
            var end = i + 1;
            while (end < text.Length && IsStop(text[end])) end++;
            var marksEnd = end;
            // French typography permits a thin space before a closing guillemet.
            while (end < text.Length)
            {
                var close = end;
                while (close < text.Length && text[close] is ' ' or '\u00a0' or '\u202f') close++;
                if (close == text.Length || !"»”’\")]}」』】".Contains(text[close])) break;
                end = close + 1;
            }
            var next = end;
            while (next < text.Length && char.IsWhiteSpace(text[next])) next++;
            if (next < text.Length)
            {
                var ellipsis = text[i] == '…' || (text[i] == '.' && marksEnd > i + 1 && text[marksEnd - 1] == '.');
                var continuation = (ellipsis || end > marksEnd) && (char.IsLower(text[next]) || text[next] is ',' or ';' or ':');
                if (continuation || (text[i] == '.' && marksEnd == i + 1 && IsInternalPeriod(text, start, i, next)))
                {
                    i = marksEnd - 1;
                    continue;
                }
            }
            spans.Add(new(start, end - start));
            start = next;
            i = next - 1;
        }
        var last = text.Length;
        while (last > start && char.IsWhiteSpace(text[last - 1])) last--;
        if (last > start) spans.Add(new(start, last - start));
        return spans;
    }

    private static bool IsStop(char c) => c is '.' or '。' or '．' or '!' or '?' or '！' or '？' or '…';

    private static bool IsInternalPeriod(string text, int start, int dot, int next)
    {
        if (next == dot + 1 && (char.IsLower(text[next]) || char.IsDigit(text[next]))) return true;
        var word = dot;
        while (word > start && (char.IsLetter(text[word - 1]) || text[word - 1] == '.')) word--;
        var token = text[word..dot];
        if (Titles.Contains(token)) return true;
        if (token.Equals("etc", StringComparison.OrdinalIgnoreCase) && char.IsLower(text[next])) return true;
        if (token.Length == 1 && char.IsUpper(token[0]) && token != "I") return true;
        if (token.Length >= 3 && token[^2] == '.' && char.IsUpper(token[^1])) return true;
        return dot - start <= 2 && text.AsSpan(start, dot - start).IndexOfAnyExceptInRange('0', '9') < 0;
    }
}
