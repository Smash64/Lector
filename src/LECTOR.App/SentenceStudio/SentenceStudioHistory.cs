using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

internal sealed record SentenceAnalysisOptions(string ResponseLanguage, string TranslationLanguage,
    string? ModelId, string? ReasoningEffort);

internal sealed class SentenceStudioHistory(string dataDirectory)
{
    internal const string FolderName = "SentenceStudioHistory";
    private const int OutlineVersion = 2;
    private const int PreviewLength = 82;
    private readonly string directory = Path.Combine(dataDirectory, FolderName);
    private readonly object archiveGate = new();
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    internal sealed record Entry(string Path, string Preview, DateTime UpdatedAt)
    {
        public Guid? CategoryId { get; init; }
    }

    internal sealed record Category(Guid Id, string Name);
    internal sealed record Archive(IReadOnlyList<Entry> Entries, IReadOnlyList<Category> Categories);
    private sealed record ArchiveIndex(List<Category> Categories, Dictionary<string, Guid> Memberships);

    private string PathFor(string source) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))) + ".jsonl");

    internal Task SaveAsync(SentenceAnalysis analysis, SentenceAnalysisOptions? options) => Task.Run(() =>
    {
        Directory.CreateDirectory(directory);
        var path = PathFor(analysis.OriginalText);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (var writer = new StreamWriter(stream))
            {
                // Keeping the source on its own line lets the history list skip the structure completely.
                writer.WriteLine(JsonSerializer.Serialize(analysis.OriginalText, Format));
                writer.WriteLine(JsonSerializer.Serialize(new
                {
                    OutlineVersion, Options = options,
                    analysis.Language,
                    Nodes = analysis.Nodes.Select(node => new
                    {
                        node.Id, node.ParentId, node.NodeType, node.StartOffset, node.Length,
                        Label = string.IsNullOrEmpty(node.Label) ? null : node.Label,
                        Head = node.ChildIds.Count > 0 ? node.Head : null, node.Explanation
                    }),
                    Segments = analysis.Segments.Select(segment => new
                    {
                        segment.Id, segment.ParentId, segment.SegmentType, segment.StartOffset, segment.Length
                    })
                }, Format));
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    });

    internal Task<SentenceAnalysis?> FindAsync(string source, SentenceAnalysisOptions options, CancellationToken ct) =>
        Task.Run<SentenceAnalysis?>(() =>
        {
            try
            {
                using var reader = Open(PathFor(source));
                if (JsonSerializer.Deserialize<string>(reader.ReadLine() ?? "null") != source || reader.ReadLine() is not { } json)
                    return null;
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("outlineVersion", out var version) ||
                    version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) ||
                    (number != OutlineVersion && !(number == 1 && SentenceBoundaries.Split(source).Count <= 1)) ||
                    !root.TryGetProperty("options", out var stored) || stored.Deserialize<SentenceAnalysisOptions>(Format) != options)
                    return null;

                ct.ThrowIfCancellationRequested();
                var restored = LegacyAnalysisAdapter.Convert(source, json);
                return restored.Issues.Count == 0 ? SentenceAnalysisBalance.Prepare(restored.Analysis) : null;
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                return null;
            }
        }, ct);

    internal Task<IReadOnlyList<Entry>> ListAsync() => Task.Run(() => ReadEntries());

    internal Task<IReadOnlyList<Entry>> ListRecentAsync(int count, CancellationToken ct) =>
        Task.Run(() => ReadEntries(limit: count, ct: ct), ct);

    internal Task<Archive> ListArchiveAsync() => Task.Run(() =>
    {
        ArchiveIndex index;
        lock (archiveGate)
            index = ReadIndex();
        var categories = index.Categories.OrderBy(category => category.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        return new Archive(ReadEntries(index.Memberships), categories);
    });

    internal Task<Category> CreateCategoryAsync(string name) => EditIndexAsync(index =>
    {
        var category = new Category(Guid.NewGuid(), ValidateName(index, name));
        index.Categories.Add(category);
        return category;
    });

    internal Task RenameCategoryAsync(Guid id, string name) => EditIndexAsync(index =>
    {
        var position = CategoryPosition(index, id);
        index.Categories[position] = new Category(id, ValidateName(index, name, id));
        return true;
    });

    internal Task DeleteCategoryAsync(Guid id) => EditIndexAsync(index =>
    {
        index.Categories.RemoveAt(CategoryPosition(index, id));
        foreach (var member in index.Memberships.Where(item => item.Value == id).Select(item => item.Key).ToArray())
            index.Memberships.Remove(member);
        return true;
    });

    internal Task SetCategoryAsync(IReadOnlyList<Entry> entries, Guid? categoryId)
    {
        if (entries.Count == 0)
            return Task.CompletedTask;

        var paths = entries.Select(entry => EntryPath(entry)).ToArray();
        return EditIndexAsync(index =>
        {
            if (categoryId is { } category)
                CategoryPosition(index, category);
            foreach (var path in paths)
                if (!File.Exists(path))
                    throw new FileNotFoundException("An analysis is no longer available.", path);
            foreach (var path in paths)
            {
                var name = Path.GetFileName(path);
                if (categoryId is { } id)
                    index.Memberships[name] = id;
                else
                    index.Memberships.Remove(name);
            }
            return true;
        });
    }

    private IReadOnlyList<Entry> ReadEntries(IReadOnlyDictionary<string, Guid>? memberships = null,
        int limit = int.MaxValue, CancellationToken ct = default)
    {
        if (limit <= 0 || !Directory.Exists(directory))
            return [];

        var entries = new List<Entry>();
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.jsonl").OrderByDescending(file => file.LastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var reader = Open(file.FullName);
                if (reader.ReadLine() is { } line && JsonSerializer.Deserialize<string>(line) is { Length: > 0 } source)
                {
                    var category = memberships?.GetValueOrDefault(file.Name) ?? Guid.Empty;
                    entries.Add(new Entry(file.FullName, Preview(source), file.LastWriteTime)
                        { CategoryId = category == Guid.Empty ? null : category });
                    if (entries.Count == limit)
                        break;
                }
            }
            catch (Exception error) when (error is FileNotFoundException or JsonException) { }
        }
        return entries;
    }

    internal Task<SentenceAnalysis> ReadAsync(Entry entry) => Task.Run(() =>
    {
        using var reader = Open(entry.Path);
        var source = JsonSerializer.Deserialize<string>(reader.ReadLine() ?? "null")
            ?? throw new InvalidDataException("The history entry has no source.");
        var json = reader.ReadLine() ?? throw new InvalidDataException("The history entry has no analysis.");
        return SentenceAnalysisBalance.Prepare(LegacyAnalysisAdapter.Convert(source, json).Analysis);
    });

    internal Task DeleteAsync(Entry entry) => Task.Run(() =>
    {
        var path = EntryPath(entry);
        lock (archiveGate)
        {
            var name = Path.GetFileName(path);
            ArchiveIndex index;
            try { index = ReadIndex(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // An unreadable archive index must not prevent ordinary history deletion.
                DeleteFile(path);
                return;
            }
            if (!index.Memberships.Remove(name, out var category))
            {
                DeleteFile(path);
                return;
            }

            SaveIndex(index);
            try { DeleteFile(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                index.Memberships.Add(name, category);
                SaveIndex(index);
                throw;
            }
        }
    });

    private string EntryPath(Entry entry)
    {
        var path = Path.GetFullPath(entry.Path);
        if (!string.Equals(Path.GetDirectoryName(path), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(path), ".jsonl", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The history file is outside the analysis history directory.");
        return path;
    }

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }

    private Task<T> EditIndexAsync<T>(Func<ArchiveIndex, T> edit) => Task.Run(() =>
    {
        lock (archiveGate)
        {
            var index = ReadIndex();
            var result = edit(index);
            SaveIndex(index);
            return result;
        }
    });

    private string ArchivePath => Path.Combine(directory, "archive.json");

    private ArchiveIndex ReadIndex()
    {
        try
        {
            using var stream = File.OpenRead(ArchivePath);
            if (JsonSerializer.Deserialize<ArchiveIndex>(stream, Format) is { Categories: not null, Memberships: not null } index)
                return index;
            throw new IOException("The analysis archive index is incomplete.");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ArchiveIndex([], []);
        }
        catch (JsonException error)
        {
            throw new IOException("The analysis archive index is invalid.", error);
        }
    }

    private void SaveIndex(ArchiveIndex index)
    {
        Directory.CreateDirectory(directory);
        SentenceStudioImageFile.Save(ArchivePath, stream => JsonSerializer.Serialize(stream, index, Format));
    }

    private static int CategoryPosition(ArchiveIndex index, Guid id)
    {
        var position = index.Categories.FindIndex(category => category.Id == id);
        return position >= 0 ? position : throw new IOException("The analysis category is no longer available.");
    }

    private static string ValidateName(ArchiveIndex index, string name, Guid? except = null)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || index.Categories.Any(category =>
            category.Id != except && string.Equals(category.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose a unique, nonempty category name.", nameof(name));
        return trimmed;
    }

    private static StreamReader Open(string path) => new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));

    private static string Preview(string source)
    {
        var text = source.Trim().ReplaceLineEndings(" ");
        if (text.Length <= PreviewLength)
            return text;
        var end = char.IsHighSurrogate(text[PreviewLength - 1]) ? PreviewLength - 1 : PreviewLength;
        return text[..end].TrimEnd() + "…";
    }
}
