namespace Lector.App;

internal sealed record ArchiveEntry(string Path, string Preview, DateTime UpdatedAt)
{
    public Guid? CategoryId { get; init; }
    public string? Excerpt { get; init; }
    public bool IsArchived { get; init; }
}

internal sealed record ArchiveCategory(Guid Id, string Name);
internal sealed record ArchiveSnapshot(IReadOnlyList<ArchiveEntry> Entries, IReadOnlyList<ArchiveCategory> Categories);

internal interface IReadingArchive
{
    Task<ArchiveSnapshot> ListArchiveAsync();
    Task<ArchiveCategory> CreateCategoryAsync(string name);
    Task RenameCategoryAsync(Guid id, string name);
    Task DeleteCategoryAsync(Guid id);
    Task SetCategoryAsync(IReadOnlyList<ArchiveEntry> entries, Guid? categoryId);
    Task DeleteManyAsync(IReadOnlyList<ArchiveEntry> entries);
}
