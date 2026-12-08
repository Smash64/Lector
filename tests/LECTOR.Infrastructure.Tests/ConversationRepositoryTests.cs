using System.IO;
using Lector.Core;
using Lector.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace Lector.Infrastructure.Tests;

public sealed class ConversationRepositoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LECTOR-conversations-" + Guid.NewGuid().ToString("N"));
    private SqliteConversationRepository CreateRepository() => new(_directory);

    [Fact]
    public async Task FirstSaveDoesNotLeaveAnEmptyConversationWhenAnAttachmentCannotBeInserted()
    {
        var repository = CreateRepository();
        var attachment = new ChatAttachment(Guid.NewGuid(), "Image.png", "image/png", [1], null, null);
        var first = Message(Guid.NewGuid(), ChatRole.User, "First question", attachment, attachment);

        await Assert.ThrowsAsync<SqliteException>(() => repository.StartConversationAsync(first, generateTitle: true));

        Assert.Null(await repository.GetAsync(first.ConversationId));
        Assert.Null(await repository.ReadAttachmentAsync(attachment.Id));
        var created = await repository.StartConversationAsync(first with { Attachments = [attachment] });
        Assert.Equal(first.Text, created.Title);
        Assert.Equal(first.Id, Assert.Single(await repository.GetMessagesAsync(created.Id)).Id);
        Assert.False(await repository.TryClaimAutomaticTitleAsync(first));
    }

    [Fact]
    public async Task AutomaticTitleDoesNotOverwriteAnExplicitRenameToTheSameFallbackTitle()
    {
        var repository = CreateRepository();
        var first = Message(Guid.NewGuid(), ChatRole.User, "Fallback title");
        var created = await repository.StartConversationAsync(first, generateTitle: true);

        var claims = await Task.WhenAll(repository.TryClaimAutomaticTitleAsync(first),
            repository.TryClaimAutomaticTitleAsync(first));
        Assert.Single(claims, result => result);
        await repository.RenameAsync(created.Id, created.Title);
        Assert.False(await repository.TrySetAutomaticTitleAsync(first, "AI title"));
        Assert.Equal(created.Title, (await repository.GetAsync(created.Id))!.Title);
    }

    [Fact]
    public async Task AutomaticTitleBelongsToTheExactFirstUserMessageAndCanOnlyBeAppliedOnce()
    {
        var repository = CreateRepository();
        var first = Message(Guid.NewGuid(), ChatRole.User, "Start here");
        var next = Message(first.ConversationId, ChatRole.User, "Follow up");
        await repository.StartConversationAsync(first, generateTitle: true);
        var beforeTitle = await repository.AppendMessageAsync(next);

        Assert.False(await repository.TryClaimAutomaticTitleAsync(next));
        Assert.False(await repository.TryClaimAutomaticTitleAsync(first with { Text = "Some other text" }));
        Assert.True(await repository.TryClaimAutomaticTitleAsync(first));
        Assert.True(await repository.TrySetAutomaticTitleAsync(first, "AI title"));
        Assert.False(await repository.TrySetAutomaticTitleAsync(first, "Second title"));
        var renamed = Assert.IsType<ChatConversation>(await repository.GetAsync(first.ConversationId));
        Assert.Equal("AI title", renamed.Title);
        Assert.Equal(beforeTitle.UpdatedAt, renamed.UpdatedAt);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LegacyConversationKeepsItsTitleAndMessagesAfterMigration(int version)
    {
        var repository = CreateRepository();
        var first = Message(Guid.NewGuid(), ChatRole.User, "Original question");
        await repository.StartConversationAsync(first, generateTitle: true);
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "conversations.db"), Pooling = false
        };
        using (var database = new SqliteConnection(connection.ConnectionString))
        {
            database.Open();
            database.CreateCollation("LECTOR_NOCASE", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
            using var command = database.CreateCommand();
            command.CommandText = "DROP TABLE conversation_categories; ALTER TABLE conversations DROP COLUMN category;";
            if (version == 1)
                command.CommandText += " ALTER TABLE conversations DROP COLUMN automatic_title_state;";
            command.CommandText += $" PRAGMA user_version = {version};";
            command.ExecuteNonQuery();
        }

        var reopened = CreateRepository();
        var migrated = Assert.IsType<ChatConversation>(await reopened.GetAsync(first.ConversationId));
        Assert.Equal(first.Text, migrated.Title);
        Assert.Null(migrated.Category);
        Assert.Equal(first.Id, Assert.Single(await reopened.GetMessagesAsync(first.ConversationId)).Id);
        Assert.Equal(version == 2, await reopened.TryClaimAutomaticTitleAsync(first));
        await reopened.SetCategoryAsync(first.ConversationId, "Imported");
        Assert.Equal("Imported", Assert.Single(await reopened.ListAsync("", archived: false)).Category);
    }

    [Fact]
    public async Task ArchiveMigratesExistingNamesAndManagesMembersWithoutDeletingChats()
    {
        var repository = CreateRepository();
        var first = await repository.CreateAsync();
        var second = await repository.CreateAsync();
        var third = await repository.CreateAsync();
        await repository.SetCategoryAsync(first.Id, "L’ÉTÉ");
        await repository.SetCategoryAsync(second.Id, "l’été");
        using (var database = new SqliteConnection($"Data Source={Path.Combine(_directory, "conversations.db")};Pooling=False"))
        {
            database.Open();
            database.CreateCollation("LECTOR_NOCASE", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
            using var command = database.CreateCommand();
            command.CommandText = "DROP TABLE conversation_categories; PRAGMA user_version = 3;";
            command.ExecuteNonQuery();
        }

        var reopened = CreateRepository();
        var legacy = Assert.Single(await reopened.ListCategoriesAsync());
        Assert.Equal("l’été", legacy.Name, ignoreCase: true);
        var newFolder = await reopened.CreateCategoryAsync("Review");
        Assert.Equal(newFolder, (await CreateRepository().ListCategoriesAsync()).Single(folder => folder.Id == newFolder.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => reopened.CreateCategoryAsync(" review "));
        await Assert.ThrowsAsync<IOException>(() => reopened.SetCategoryAsync([third.Id, Guid.NewGuid()], newFolder.Id));
        Assert.Null((await reopened.GetAsync(third.Id))!.Category);
        await reopened.RenameCategoryAsync(legacy.Id, "Lectures");
        Assert.All((await reopened.ListAsync("", null)).Where(chat => chat.Id != third.Id),
            chat => Assert.Equal("Lectures", chat.Category));
        await reopened.SetCategoryAsync([first.Id, second.Id], newFolder.Id);
        await reopened.DeleteCategoryAsync(newFolder.Id);
        Assert.All(await reopened.ListAsync("", null), chat => Assert.Null(chat.Category));
        await reopened.DeleteManyAsync([first.Id, second.Id]);
        Assert.Equal(third.Id, Assert.Single(await reopened.ListAsync("", null)).Id);
    }

    [Fact]
    public async Task ConversationCategorySurvivesReopeningAndTitleChangesAndCanBeCleared()
    {
        var repository = CreateRepository();
        var first = Message(Guid.NewGuid(), ChatRole.User, "A first message");
        var created = await repository.StartConversationAsync(first, generateTitle: true);
        const string category = "Lectures d’été · 哲学";

        await repository.SetCategoryAsync(created.Id, $"  {category}  ");
        Assert.True(await repository.TryClaimAutomaticTitleAsync(first));
        Assert.True(await repository.TrySetAutomaticTitleAsync(first, "Generated title"));

        var reopened = CreateRepository();
        var categorized = Assert.Single(await reopened.ListAsync("", archived: false));
        Assert.Equal(category, categorized.Category);
        Assert.Equal("Generated title", categorized.Title);
        Assert.Equal(first.Text, categorized.Preview);
        Assert.Equal(created.UpdatedAt, categorized.UpdatedAt);

        await reopened.RenameAsync(created.Id, "Manual title");
        await reopened.SetArchivedAsync(created.Id, archived: true);
        Assert.Equal(category, Assert.Single(await reopened.ListAsync("", archived: true)).Category);
        await reopened.SetCategoryAsync(created.Id, "\t ");
        Assert.Null((await reopened.GetAsync(created.Id))!.Category);
    }

    [Fact]
    public async Task ConversationReopensWithItsNameAndMessageOrder()
    {
        var repository = CreateRepository();
        var conversation = await repository.CreateAsync();
        Assert.Empty(conversation.Title);
        Assert.False(conversation.IsArchived);
        Assert.Empty(await repository.GetMessagesAsync(conversation.Id));

        await repository.RenameAsync(conversation.Id, " Lecture du mardi ");
        var user = Message(conversation.Id, ChatRole.User, "Les éléphants sont ici.");
        var assistant = Message(conversation.Id, ChatRole.Assistant, "中文离线回复");
        var updated = await repository.AppendMessageAsync(user);
        Assert.Equal("Lecture du mardi", updated.Title);
        await repository.AppendMessageAsync(assistant);

        var reopened = CreateRepository();
        var found = Assert.IsType<ChatConversation>(await reopened.GetAsync(conversation.Id));
        Assert.Equal("Lecture du mardi", found.Title);
        Assert.True(found.UpdatedAt >= found.CreatedAt);
        var history = await reopened.GetMessagesAsync(found.Id);
        Assert.Equal(new[] { user.Id, assistant.Id }, history.Select(message => message.Id));
        Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant }, history.Select(message => message.Role));
        Assert.Equal(new[] { user.Text, assistant.Text }, history.Select(message => message.Text));
        foreach (var search in new[] { "MARDI", "ÉLÉPHANTS", "中文离线" })
            Assert.Equal(found.Id, Assert.Single(await reopened.ListAsync(search, archived: false)).Id);
        Assert.Equal(assistant.Text, Assert.Single(await reopened.ListAsync("", archived: false)).Preview);
        Assert.Empty(await reopened.ListAsync("' OR 1=1 --", archived: null));
    }

    [Fact]
    public async Task DeleteManyRemovesOnlySelectedConversationsAndTheirContents()
    {
        var repository = CreateRepository();
        var first = await repository.CreateAsync();
        var second = await repository.CreateAsync();
        var keep = await repository.CreateAsync();
        var attachment = new ChatAttachment(Guid.NewGuid(), "Selection", "text/plain", null, "Passage", null);
        await repository.AppendMessageAsync(Message(first.Id, ChatRole.User, "To be deleted", attachment));
        await repository.AppendMessageAsync(Message(keep.Id, ChatRole.User, "Keep this conversation"));

        await repository.DeleteManyAsync([first.Id, second.Id, first.Id, Guid.NewGuid()]);

        var reloaded = CreateRepository();
        var survivor = Assert.Single(await reloaded.ListAsync("", archived: false));
        Assert.Equal(keep.Id, survivor.Id);
        Assert.Equal("Keep this conversation", survivor.Preview);
        Assert.Empty(await reloaded.GetMessagesAsync(first.Id));
        Assert.Null(await reloaded.ReadAttachmentAsync(attachment.Id));
    }

    [Fact]
    public async Task AutomaticTitleUsesFirstUserContentAndPreservesGraphemes()
    {
        var repository = CreateRepository();
        var conversation = await repository.CreateAsync();
        var first = await repository.AppendMessageAsync(Message(conversation.Id, ChatRole.User, "  Une\r\n question   locale. "));
        Assert.Equal("Une question locale.", first.Title);
        var next = await repository.AppendMessageAsync(Message(conversation.Id, ChatRole.User, "Autre question."));
        Assert.Equal(first.Title, next.Title);

        var longConversation = await repository.CreateAsync();
        var longText = string.Concat(Enumerable.Repeat("📚", 68));
        var truncated = await repository.AppendMessageAsync(Message(longConversation.Id, ChatRole.User, longText));
        Assert.Equal(string.Concat(Enumerable.Repeat("📚", 48)) + "…", truncated.Title);

        var attachmentsOnly = await repository.CreateAsync();
        var image = new ChatAttachment(Guid.NewGuid(), "Capture.png", "image/png", [1, 2], null, null);
        var named = await repository.AppendMessageAsync(Message(attachmentsOnly.Id, ChatRole.User, "", image));
        Assert.Equal(image.Name, named.Title);
    }

    [Fact]
    public async Task ArchiveAndSearchFiltersReadAcrossReopen()
    {
        var repository = CreateRepository();
        var conversation = await repository.CreateAsync();
        await repository.AppendMessageAsync(Message(conversation.Id, ChatRole.User, "Prior archive topic."));
        await repository.SetArchivedAsync(conversation.Id, true);

        var reopened = CreateRepository();
        Assert.Empty(await reopened.ListAsync("topic", archived: false));
        Assert.True(Assert.Single(await reopened.ListAsync("topic", archived: true)).IsArchived);
        Assert.Equal(conversation.Id, Assert.Single(await reopened.ListAsync("topic", archived: null)).Id);

        await reopened.SetArchivedAsync(conversation.Id, false);
        Assert.Empty(await reopened.ListAsync("", archived: true));
        Assert.Equal(conversation.Id, Assert.Single(await reopened.ListAsync("", archived: false)).Id);
    }

    [Fact]
    public async Task HistoryLoadsOrderedAttachmentMetadataAndPayloadsOnDemand()
    {
        var repository = CreateRepository();
        var conversation = await repository.CreateAsync();
        var context = new ChatContext("area", "reader", "Prompt source", DateTimeOffset.UtcNow, "file:///C:/sample.pdf");
        var screenshot = new ChatAttachment(Guid.NewGuid(), "Image.png", "image/png", [1, 2, 3, 4], null, context);
        var text = new ChatAttachment(Guid.NewGuid(), "Selection", "text/plain", null, "Un extrait", context);
        await repository.AppendMessageAsync(Message(conversation.Id, ChatRole.User, "Read both.", screenshot, text));

        var reopened = CreateRepository();
        var history = Assert.Single(await reopened.GetMessagesAsync(conversation.Id));
        Assert.Equal(new[] { screenshot.Id, text.Id }, history.Attachments.Select(attachment => attachment.Id));
        foreach (var attachment in history.Attachments)
        {
            Assert.Equal(context, attachment.Context);
            Assert.Null(attachment.Data);
            Assert.Null(attachment.Text);
        }
        var fullScreenshot = Assert.IsType<ChatAttachment>(await reopened.ReadAttachmentAsync(screenshot.Id));
        Assert.Equal(screenshot.Data, fullScreenshot.Data);
        Assert.Equal(screenshot.MediaType, fullScreenshot.MediaType);
        Assert.Equal(context, fullScreenshot.Context);
        Assert.Equal(text, await reopened.ReadAttachmentAsync(text.Id));
    }

    [Fact]
    public async Task EditingOnlyChangesTheLatestUserMessageAndKeepsAttachmentsAndReplies()
    {
        var repository = CreateRepository();
        var conversation = await repository.CreateAsync();
        var first = Message(conversation.Id, ChatRole.User, "First user message.");
        var attachment = new ChatAttachment(Guid.NewGuid(), "Passage", "text/plain", null, "Entretien", null);
        var latest = Message(conversation.Id, ChatRole.User, "Second user message.", attachment);
        var reply = Message(conversation.Id, ChatRole.Assistant, "Local reply.");
        await repository.AppendMessageAsync(first);
        await repository.AppendMessageAsync(latest);
        await repository.AppendMessageAsync(reply);

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.EditLastUserMessageAsync(conversation.Id, first.Id, "Rejected"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.EditLastUserMessageAsync(conversation.Id, reply.Id, "Rejected"));
        var updated = await repository.EditLastUserMessageAsync(conversation.Id, latest.Id, "A revised question.");
        Assert.Equal("First user message.", updated.Title);

        var messages = await repository.GetMessagesAsync(conversation.Id);
        Assert.Equal(new[] { first.Text, "A revised question.", reply.Text }, messages.Select(message => message.Text));
        Assert.Equal(attachment.Id, Assert.Single(messages[1].Attachments).Id);
        Assert.Equal(attachment, await repository.ReadAttachmentAsync(attachment.Id));
        Assert.Empty(await repository.ListAsync("Second user message", archived: null));
        Assert.Equal(conversation.Id, Assert.Single(await repository.ListAsync("revised question", archived: null)).Id);
    }

    [Fact]
    public async Task DuplicateAttachmentRollsBackTheWholeMessageAndGeneratedTitle()
    {
        var repository = CreateRepository();
        var conversation = await repository.CreateAsync();
        var attachment = new ChatAttachment(Guid.NewGuid(), "Image.png", "image/png", [255], null, null);
        var message = Message(conversation.Id, ChatRole.User, "This should roll back.", attachment, attachment);

        await Assert.ThrowsAsync<SqliteException>(() => repository.AppendMessageAsync(message));
        Assert.Empty(await repository.GetMessagesAsync(conversation.Id));
        Assert.Null(await repository.ReadAttachmentAsync(attachment.Id));
        Assert.Empty((await repository.GetAsync(conversation.Id))!.Title);

        var corrected = await repository.AppendMessageAsync(message with { Attachments = [attachment] });
        Assert.Equal(message.Text, corrected.Title);
        Assert.Single(await repository.GetMessagesAsync(conversation.Id));
    }

    [Fact]
    public async Task DeletingAChatCascadesPayloadsAndPreservesLegacyFiles()
    {
        Directory.CreateDirectory(_directory);
        var legacyFile = Path.Combine(_directory, "lector.db");
        byte[] original = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(legacyFile, original);
        var repository = CreateRepository();
        var conversation = await repository.CreateAsync();
        var attachment = new ChatAttachment(Guid.NewGuid(), "Image.png", "image/png", [1, 2, 3], "Extract", null);
        await repository.AppendMessageAsync(Message(conversation.Id, ChatRole.User, "Message with attachment.", attachment));
        await repository.DeleteAsync(conversation.Id);

        Assert.Null(await repository.GetAsync(conversation.Id));
        Assert.Empty(await repository.GetMessagesAsync(conversation.Id));
        Assert.Null(await repository.ReadAttachmentAsync(attachment.Id));
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "conversations.db"), Pooling = false
        }.ConnectionString);
        database.Open();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT count(*) FROM attachment_contents;";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(4L, (long)command.ExecuteScalar()!);
        command.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", command.ExecuteScalar());
        Assert.Equal(original, await File.ReadAllBytesAsync(legacyFile));
    }

    private static ChatMessage Message(Guid conversation, ChatRole role, string text, params ChatAttachment[] attachments) =>
        new(Guid.NewGuid(), conversation, role, text, DateTimeOffset.UnixEpoch, attachments);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
