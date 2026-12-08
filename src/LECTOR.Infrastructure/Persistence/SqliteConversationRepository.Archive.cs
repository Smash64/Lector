using System.IO;
using Lector.Core;
using Microsoft.Data.Sqlite;

namespace Lector.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository
{
    public Task<IReadOnlyList<ConversationCategory>> ListCategoriesAsync() =>
        RunAsync<IReadOnlyList<ConversationCategory>>(connection =>
        {
            using var command = Command(connection, null, "SELECT id, name FROM conversation_categories;");
            using var reader = command.ExecuteReader();
            var categories = new List<ConversationCategory>();
            while (reader.Read()) categories.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1)));
            return categories.OrderBy(category => category.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, default);

    public Task<ConversationCategory> CreateCategoryAsync(string name) => RunAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        var category = new ConversationCategory(Guid.NewGuid(), CheckName(connection, transaction, name, Guid.Empty));
        using var insert = Command(connection, transaction, "INSERT INTO conversation_categories VALUES ($id, $name);",
            ("$id", Id(category.Id)), ("$name", category.Name));
        insert.ExecuteNonQuery();
        transaction.Commit();
        return category;
    }, default);

    public Task RenameCategoryAsync(Guid id, string name) => RunAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        var previous = RequireCategory(connection, transaction, id);
        var next = CheckName(connection, transaction, name, id);
        using var update = Command(connection, transaction, "UPDATE conversation_categories SET name = $name WHERE id = $id;",
            ("$id", Id(id)), ("$name", next));
        update.ExecuteNonQuery();
        UpdateCategoryMembers(connection, transaction, previous, next);
        transaction.Commit();
    }, default);

    public Task DeleteCategoryAsync(Guid id) => RunAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        var name = RequireCategory(connection, transaction, id);
        UpdateCategoryMembers(connection, transaction, name, null);
        using var delete = Command(connection, transaction, "DELETE FROM conversation_categories WHERE id = $id;", ("$id", Id(id)));
        delete.ExecuteNonQuery();
        transaction.Commit();
    }, default);

    public Task SetCategoryAsync(IReadOnlyList<Guid> conversationIds, Guid? categoryId) => RunAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        var name = categoryId is { } id ? RequireCategory(connection, transaction, id) : null;
        using var update = Command(connection, transaction, "UPDATE conversations SET category = $name WHERE id = $id;", ("$name", name));
        var idParameter = update.Parameters.Add("$id", SqliteType.Text);
        foreach (var conversation in conversationIds.Distinct())
        {
            idParameter.Value = Id(conversation);
            if (update.ExecuteNonQuery() != 1) throw new IOException("A conversation is no longer available.");
        }
        transaction.Commit();
    }, default);

    private static string RequireCategory(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var lookup = Command(connection, transaction, "SELECT name FROM conversation_categories WHERE id = $id;", ("$id", Id(id)));
        return lookup.ExecuteScalar() as string ?? throw new IOException("The conversation category is no longer available.");
    }

    private static string CheckName(SqliteConnection connection, SqliteTransaction transaction, string name, Guid except)
    {
        var trimmed = name.Trim();
        using var duplicate = Command(connection, transaction, "SELECT 1 FROM conversation_categories WHERE name = $name AND id != $id;",
            ("$name", trimmed), ("$id", Id(except)));
        if (trimmed.Length == 0 || duplicate.ExecuteScalar() is not null) throw new ArgumentException("Choose a unique, nonempty category name.", nameof(name));
        return trimmed;
    }

    private static void UpdateCategoryMembers(SqliteConnection connection, SqliteTransaction transaction, string previous, string? next)
    {
        using var update = Command(connection, transaction, "UPDATE conversations SET category = $next WHERE category = $prev COLLATE LECTOR_NOCASE;",
            ("$prev", previous), ("$next", next));
        update.ExecuteNonQuery();
    }
}
