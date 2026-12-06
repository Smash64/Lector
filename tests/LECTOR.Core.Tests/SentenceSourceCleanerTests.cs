using Lector.Core.SentenceStudio;

namespace Lector.Core.Tests;

public sealed class SentenceSourceCleanerTests
{
    [Theory]
    [InlineData("Mais j’avais revu \r\n\tles chambres\rde ma vie\net les jardins\u0085alentour.\u2028Puis je suis parti.\fJe suis revenu.",
        "Mais j’avais revu les chambres de ma vie et les jardins alentour. Puis je suis parti. Je suis revenu.")]
    [InlineData("Il dit (\nà voix basse\n), puis revient\n; enfin.", "Il dit (à voix basse), puis revient ; enfin.")]
    [InlineData("第一行 \r\n续行\n，\r\n正文。\u2028下一句", "第一行续行，正文。下一句")]
    [InlineData("Un paragraphe\r\n  \r\n\r\nUn autre.\u2029 Le dernier.", "Un paragraphe\n\nUn autre.\n\nLe dernier.")]
    [InlineData("Une  seule ligne (déjà préparée).", "Une  seule ligne (déjà préparée).")]
    public void JoinsWrappedLinesWhileKeepingParagraphBoundaries(string source, string expected)
    {
        var joined = SentenceSourceCleaner.JoinWrappedLines(source);

        Assert.Equal(expected, joined);
        Assert.Equal(joined, SentenceSourceCleaner.JoinWrappedLines(joined));
    }

    [Fact]
    public void PreparesFootnotesAndValidatesUtf16SpansAfterJoiningLines()
    {
        const string source = "🙂 Écoutez : des chambres5\r\n\tque j’avais habitées. \r\n\r\nUne demeure² ici.";
        const string expected = "🙂 Écoutez : des chambres que j’avais habitées.\n\nUne demeure ici.";
        const string structure = """
            {"nodes":[[1,null,"SubordinateClause",26,46,"Proposition relative"]]}
            """;

        var prepared = SentenceSourceCleaner.Prepare(source);
        var result = LegacyAnalysisAdapter.Convert(prepared, structure);

        Assert.Equal(expected, prepared);
        Assert.Equal(prepared, SentenceSourceCleaner.Prepare(prepared));
        Assert.Empty(result.Issues);
        var node = Assert.Single(result.Analysis.Nodes);
        Assert.Equal((26, "que j’avais habitées"), (node.StartOffset, node.Text));
    }

    [Theory]
    [InlineData("tantôt l’une, tantôt l’autre, des chambres5 que j’avais habitées", "tantôt l’une, tantôt l’autre, des chambres que j’avais habitées")]
    [InlineData("la chambre5", "la chambre")]
    [InlineData("Une note sur la demeure12, puis un retour.", "Une note sur la demeure, puis un retour.")]
    [InlineData("maison¹². Le texte[4] est cité.\r\n正文〔5〕和引文［7］。", "maison. Le texte est cité.\r\n正文和引文。")]
    [InlineData("H2O, B2, Covid19 et le covid19 sont distincts.", "H2O, B2, Covid19 et le covid19 sont distincts.")]
    [InlineData("读取正文⁵继续。读取 array[5]长度、型号B2样式。", "读取正文继续。读取 array[5]长度、型号B2样式。")]
    [InlineData("En 2026, la chambre 5 mesure 30 m². E = mc² et x² = 4.", "En 2026, la chambre 5 mesure 30 m². E = mc² et x² = 4.")]
    [InlineData("const buffer[5] = values[3]; le volume³ = 8; la version2.1", "const buffer[5] = values[3]; le volume³ = 8; la version2.1")]
    [InlineData("Python3 et le python3 dans la version2 sont compatibles.", "Python3 et le python3 dans la version2 sont compatibles.")]
    public void CleansOnlyLikelyReadingFootnotes(string source, string expected)
    {
        var cleaned = SentenceSourceCleaner.RemoveFootnoteMarkers(source);

        Assert.Equal(expected, cleaned);
        Assert.Equal(cleaned, SentenceSourceCleaner.RemoveFootnoteMarkers(cleaned));
    }

    [Fact]
    public void ExactSyntaxRangesAreValidatedAgainstTheCleanedSource()
    {
        const string source = "Des chambres5 que j'avais habitées.\r\nUne demeure² ici.";
        const string structure = """
            {"nodes":[{"id":"chambers","startOffset":4,"length":8,"nodeType":"NounPhrase","text":"chambres"},
                      {"id":"relative","startOffset":13,"length":20,"nodeType":"SubordinateClause","text":"que j'avais habitées"}]}
            """;
        var cleaned = SentenceSourceCleaner.RemoveFootnoteMarkers(source);
        var result = LegacyAnalysisAdapter.Convert(cleaned, structure);

        Assert.Equal("Des chambres que j'avais habitées.\r\nUne demeure ici.", cleaned);
        Assert.Empty(result.Issues);
        Assert.Equal((13, "que j'avais habitées"),
            (result.Analysis.Nodes[1].StartOffset, result.Analysis.Nodes[1].Text));
    }
}
