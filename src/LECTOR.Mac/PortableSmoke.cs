using Lector.App.SentenceStudio;
using Lector.Core;
using Lector.Core.SentenceStudio;
using Lector.Infrastructure.Persistence;

namespace Lector.App;

internal static class PortableSmoke
{
    internal static async Task<int> RunAsync(string fixture)
    {
        Localizer.SetLanguage("en");
        var directory = Directory.CreateTempSubdirectory("lector-smoke-");
        try
        {
            var repository = new SqliteConversationRepository(directory.FullName);
            await repository.InitializeAsync();
            var chat = Guid.NewGuid();
            await repository.StartConversationAsync(new ChatMessage(Guid.NewGuid(), chat, ChatRole.User,
                "An offline reading note", DateTimeOffset.UtcNow, []));
            if ((await repository.GetMessagesAsync(chat)).Single().Text != "An offline reading note")
                throw new InvalidOperationException("SQLite conversation round trip failed.");
            await repository.SetArchivedAsync(chat, true);
            if ((await repository.ListAsync("reading", true)).Single().Id != chat)
                throw new InvalidOperationException("Conversation archive search failed.");

            var json = await File.ReadAllTextAsync(fixture);
            using var parsed = System.Text.Json.JsonDocument.Parse(json);
            var source = parsed.RootElement.GetProperty("originalText").GetString()!;
            var analysis = SentenceAnalysisBalance.Prepare(LegacyAnalysisAdapter.Convert(source, json).Analysis);
            if (analysis.Nodes.Count == 0)
                throw new InvalidOperationException("Sentence fixture contains no syntax nodes.");
            var history = new SentenceStudioHistory(directory.FullName);
            await history.SaveAsync(analysis, null);
            var saved = await history.ReadAsync((await history.ListAsync()).Single());
            if (saved.OriginalText != analysis.OriginalText || saved.Nodes.Count == 0 ||
                !saved.Nodes.Any(node => node.ParentId is null && analysis.Nodes.Any(original => original.Id == node.Id)))
                throw new InvalidOperationException("Sentence archive round trip failed.");
            var html = Path.Combine(directory.FullName, "structure.html");
            await SentenceStudioHtml.SaveAsync(html, new SentenceStudioState(saved), tree: true);
            if (!(await File.ReadAllTextAsync(html)).Contains("studio-data", StringComparison.Ordinal))
                throw new InvalidOperationException("Offline HTML export failed.");
            var svg = """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40"><rect width="40" height="40" fill="#28a880"/></svg>"""u8.ToArray();
            using var pdf = new MemoryStream();
            using var png = new MemoryStream();
            DiagramExport.Write(svg, "pdf", pdf);
            DiagramExport.Write(svg, "png", png);
            if (!pdf.ToArray().AsSpan().StartsWith("%PDF-"u8) ||
                !png.ToArray().AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }))
                throw new InvalidOperationException("PNG or PDF export failed.");
            Console.WriteLine($"LECTOR smoke check passed ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}).");
            return 0;
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
