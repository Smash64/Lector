using System.IO;
using Lector.Core;

namespace Lector.App;

internal sealed class ConversationArchive(ConversationManager manager, IConversationArchiveRepository categories) : IReadingArchive
{
    public async Task<ArchiveSnapshot> ListArchiveAsync()
    {
        var folders = await categories.ListCategoriesAsync();
        var byName = folders.ToDictionary(folder => folder.Name, folder => folder.Id, StringComparer.OrdinalIgnoreCase);
        var chats = await manager.SearchAsync("", null, default);
        return new(chats.Select(row => new ArchiveEntry(row.Id.ToString("N"), row.Title, row.Conversation.UpdatedAt.LocalDateTime)
        {
            Excerpt = row.Conversation.Preview,
            CategoryId = row.Category is { } name && byName.TryGetValue(name, out var id) ? id : null,
            IsArchived = row.Conversation.IsArchived
        }).ToArray(), folders.Select(folder => new ArchiveCategory(folder.Id, folder.Name)).ToArray());
    }

    internal async Task<HashSet<string>> SearchAsync(string text, CancellationToken ct) =>
        (await manager.SearchAsync(text, null, ct)).Select(row => row.Id.ToString("N")).ToHashSet(StringComparer.Ordinal);

    public async Task<ArchiveCategory> CreateCategoryAsync(string name)
    {
        var folder = await categories.CreateCategoryAsync(name);
        return new(folder.Id, folder.Name);
    }

    public Task RenameCategoryAsync(Guid id, string name) => categories.RenameCategoryAsync(id, name);
    public Task DeleteCategoryAsync(Guid id) => categories.DeleteCategoryAsync(id);
    public Task SetCategoryAsync(IReadOnlyList<ArchiveEntry> entries, Guid? categoryId) =>
        categories.SetCategoryAsync(Ids(entries), categoryId);
    public async Task DeleteManyAsync(IReadOnlyList<ArchiveEntry> entries)
    {
        if (!await manager.DeleteManyAsync(Ids(entries))) throw new IOException("The conversations could not be deleted.");
    }

    internal bool CanDelete => manager.CanDeleteMany;
    private static Guid[] Ids(IReadOnlyList<ArchiveEntry> entries) => entries.Select(entry => Guid.Parse(entry.Path)).ToArray();
}
