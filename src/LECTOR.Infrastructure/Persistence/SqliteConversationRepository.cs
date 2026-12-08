using System.Globalization;
using System.IO;
using System.Text;
using Lector.Core;
using Microsoft.Data.Sqlite;

namespace Lector.Infrastructure.Persistence;

public sealed partial class SqliteConversationRepository : IConversationRepository, IConversationArchiveRepository
{
    private const string ConversationColumns = "id, title, created_at, updated_at, is_archived, category";
    private const string AttachmentColumns = "a.id, a.name, a.media_type, a.capture_method, a.process_name, a.window_title, a.captured_at, a.source_uri";

    private readonly string _dataDirectory;
    private readonly string _connectionString;
    private readonly object _initializationLock = new();
    private bool _initialized;

    public SqliteConversationRepository(string dataDirectory)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_dataDirectory, "conversations.db"),
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ConnectionString;
    }

    public Task InitializeAsync(CancellationToken ct = default) => Task.Run(EnsureInitialized, ct);

    public Task<IReadOnlyList<ChatConversation>> ListAsync(string query, bool? archived, CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<ChatConversation>>(connection =>
        {
            ArgumentNullException.ThrowIfNull(query);
            connection.CreateFunction<string, string, bool>("chat_contains",
                (value, term) => value.Contains(term, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
            using var command = Command(connection, null, $"""
                SELECT {ConversationColumns}, (
                    SELECT substr(m.text, 1, 320) FROM messages m
                    WHERE m.conversation_id = c.id AND trim(m.text) <> ''
                    ORDER BY m.sequence DESC LIMIT 1
                ) FROM conversations c
                WHERE ($archived IS NULL OR c.is_archived = $archived)
                    AND ($query = '' OR chat_contains(c.title, $query) OR EXISTS (
                        SELECT 1 FROM messages m WHERE m.conversation_id = c.id AND chat_contains(m.text, $query)
                    ))
                ORDER BY c.updated_at DESC, c.id DESC;
                """, ("$archived", archived), ("$query", query.Trim()));
            using var reader = command.ExecuteReader();
            var conversations = new List<ChatConversation>();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                conversations.Add(ReadConversation(reader) with { Preview = Optional(reader, 6) });
            }
            return conversations;
        }, ct);

    public Task<ChatConversation?> GetAsync(Guid id, CancellationToken ct = default) =>
        RunAsync(connection => ReadConversation(connection, null, id), ct);

    public Task<ChatConversation> CreateAsync(CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            var now = DateTimeOffset.UtcNow;
            var conversation = new ChatConversation(Guid.NewGuid(), "", now, now, false);
            ct.ThrowIfCancellationRequested();
            InsertConversation(connection, null, conversation, generateTitle: false);
            return conversation;
        }, ct);

    public Task<ChatConversation> StartConversationAsync(ChatMessage firstMessage, bool generateTitle = false,
        CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            ValidateMessage(firstMessage);
            if (firstMessage.ConversationId == Guid.Empty || firstMessage.Role != ChatRole.User)
                throw new ArgumentException("A conversation needs an identifier and a first user message.", nameof(firstMessage));

            using var transaction = connection.BeginTransaction();
            var now = DateTimeOffset.UtcNow;
            var conversation = new ChatConversation(firstMessage.ConversationId, "", now, now, false);
            InsertConversation(connection, transaction, conversation, generateTitle);
            conversation = InsertMessage(connection, transaction, conversation, firstMessage, ct);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return conversation;
        }, ct);

    public Task RenameAsync(Guid id, string title, CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(title);
            using var command = Command(connection, null, """
                UPDATE conversations
                SET title = $title, updated_at = max(updated_at, $now), automatic_title_state = 0
                WHERE id = $id;
                """, ("$id", Id(id)), ("$title", title.Trim()), ("$now", Timestamp(DateTimeOffset.UtcNow)));
            ct.ThrowIfCancellationRequested();
            RequireChanged(command.ExecuteNonQuery());
        }, ct);

    public Task SetCategoryAsync(Guid id, string? category, CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var name = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
            if (name is not null)
            {
                using var add = Command(connection, transaction, "INSERT OR IGNORE INTO conversation_categories VALUES ($id, $name);",
                    ("$id", Id(Guid.NewGuid())), ("$name", name));
                add.ExecuteNonQuery();
            }
            using var command = Command(connection, transaction, "UPDATE conversations SET category = $category WHERE id = $id;",
                ("$id", Id(id)), ("$category", name));
            ct.ThrowIfCancellationRequested();
            RequireChanged(command.ExecuteNonQuery());
            transaction.Commit();
        }, ct);

    // State 1 is pending, 2 is claimed by a single title request. An explicit rename clears either state.
    public Task<bool> TryClaimAutomaticTitleAsync(ChatMessage firstMessage, CancellationToken ct = default) =>
        ChangeAutomaticTitleAsync(firstMessage, fromState: 1, toState: 2, title: null, ct);

    public Task<bool> TrySetAutomaticTitleAsync(ChatMessage firstMessage, string title, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return ChangeAutomaticTitleAsync(firstMessage, fromState: 2, toState: 0, title.Trim(), ct);
    }

    private Task<bool> ChangeAutomaticTitleAsync(ChatMessage firstMessage, int fromState, int toState, string? title,
        CancellationToken ct) => RunAsync(connection =>
        {
            using var command = Command(connection, null, """
                UPDATE conversations
                SET title = coalesce($title, title), automatic_title_state = $toState
                WHERE id = $conversation AND automatic_title_state = $fromState
                    AND ($message, $text) = (
                        SELECT id, text FROM messages
                        WHERE conversation_id = $conversation AND role = 'User'
                        ORDER BY sequence LIMIT 1
                    );
                """, ("$title", title), ("$toState", toState), ("$fromState", fromState),
                ("$conversation", Id(firstMessage.ConversationId)), ("$message", Id(firstMessage.Id)),
                ("$text", firstMessage.Text));
            ct.ThrowIfCancellationRequested();
            return command.ExecuteNonQuery() == 1;
        }, ct);

    public Task SetArchivedAsync(Guid id, bool archived, CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            using var command = Command(connection, null, """
                UPDATE conversations SET is_archived = $archived, updated_at = max(updated_at, $now) WHERE id = $id;
                """, ("$id", Id(id)), ("$archived", archived), ("$now", Timestamp(DateTimeOffset.UtcNow)));
            ct.ThrowIfCancellationRequested();
            RequireChanged(command.ExecuteNonQuery());
        }, ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) => DeleteManyAsync([id], ct);

    public Task DeleteManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            using var command = Command(connection, transaction, "DELETE FROM conversations WHERE id = $id;");
            var idParameter = command.Parameters.Add("$id", SqliteType.Text);
            command.Prepare();
            foreach (var id in ids.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                idParameter.Value = Id(id);
                command.ExecuteNonQuery();
            }
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }, ct);

    public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(Guid id, CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<ChatMessage>>(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var messagesCommand = Command(connection, transaction, """
                SELECT id, role, text, created_at FROM messages WHERE conversation_id = $id ORDER BY sequence;
                """, ("$id", Id(id)));
            var messages = new List<ChatMessage>();
            using (var reader = messagesCommand.ExecuteReader())
            {
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    messages.Add(new ChatMessage(Guid.Parse(reader.GetString(0)), id,
                        Enum.Parse<ChatRole>(reader.GetString(1)), reader.GetString(2), ParseTimestamp(reader.GetString(3)), []));
                }
            }

            if (messages.Count == 0)
                return messages;

            using var attachmentsCommand = Command(connection, transaction, $"""
                SELECT a.message_id, {AttachmentColumns} FROM messages m
                JOIN message_attachments a ON a.message_id = m.id
                WHERE m.conversation_id = $id ORDER BY m.sequence, a.ordinal;
                """, ("$id", Id(id)));
            var attachments = new Dictionary<Guid, List<ChatAttachment>>();
            using (var reader = attachmentsCommand.ExecuteReader())
            {
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var messageId = Guid.Parse(reader.GetString(0));
                    if (!attachments.TryGetValue(messageId, out var items))
                        attachments[messageId] = items = [];
                    items.Add(ReadAttachment(reader, 1));
                }
            }

            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                if (attachments.TryGetValue(message.Id, out var items))
                    messages[i] = message with { Attachments = items };
            }
            return messages;
        }, ct);

    public Task<ChatConversation> AppendMessageAsync(ChatMessage message, CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            ValidateMessage(message);
            using var transaction = connection.BeginTransaction();
            var conversation = RequireConversation(connection, transaction, message.ConversationId);
            conversation = InsertMessage(connection, transaction, conversation, message, ct);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return conversation;
        }, ct);

    private static void ValidateMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(message.Attachments);
        ArgumentNullException.ThrowIfNull(message.Text);
        if (message.Id == Guid.Empty || message.Role is not (ChatRole.User or ChatRole.Assistant))
            throw new ArgumentException("A message needs an identifier and a supported role.", nameof(message));
        if (string.IsNullOrWhiteSpace(message.Text) && message.Attachments.Count == 0)
            throw new ArgumentException("A message needs text or an attachment.", nameof(message));
    }

    private static void InsertConversation(SqliteConnection connection, SqliteTransaction? transaction,
        ChatConversation conversation, bool generateTitle)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO conversations (id, title, created_at, updated_at, is_archived, automatic_title_state)
            VALUES ($id, '', $now, $now, 0, $automaticTitle);
            """, ("$id", Id(conversation.Id)), ("$now", Timestamp(conversation.CreatedAt)),
            ("$automaticTitle", generateTitle ? 1 : 0));
        command.ExecuteNonQuery();
    }

    private static ChatConversation InsertMessage(SqliteConnection connection, SqliteTransaction transaction,
        ChatConversation conversation, ChatMessage message, CancellationToken ct)
    {
        using (var command = Command(connection, transaction, """
            INSERT INTO messages (id, conversation_id, role, text, created_at)
            VALUES ($id, $conversation, $role, $text, $created);
            """, ("$id", Id(message.Id)), ("$conversation", Id(message.ConversationId)),
            ("$role", message.Role.ToString()), ("$text", message.Text), ("$created", Timestamp(message.CreatedAt))))
        {
            command.ExecuteNonQuery();
        }

        for (var i = 0; i < message.Attachments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            InsertAttachment(connection, transaction, message.Id, message.Attachments[i], i);
        }

        if (conversation.Title.Length == 0 && message.Role == ChatRole.User)
        {
            var titleText = string.IsNullOrWhiteSpace(message.Text) ? message.Attachments[0].Name : message.Text;
            conversation = conversation with { Title = GetAutomaticTitle(titleText) };
        }
        return Touch(connection, transaction, conversation);
    }

    public Task<ChatConversation> EditLastUserMessageAsync(Guid conversationId, Guid messageId, string text, CancellationToken ct = default) =>
        RunAsync(connection =>
        {
            ArgumentNullException.ThrowIfNull(text);
            using var transaction = connection.BeginTransaction();
            var conversation = RequireConversation(connection, transaction, conversationId);
            using (var latest = Command(connection, transaction, """
                SELECT id FROM messages WHERE conversation_id = $conversation AND role = 'User'
                ORDER BY sequence DESC LIMIT 1;
                """, ("$conversation", Id(conversationId))))
            {
                if (latest.ExecuteScalar() is not string latestId || latestId != Id(messageId))
                    throw new InvalidOperationException("Only the most recent user message can be edited.");
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                using var attachments = Command(connection, transaction, """
                    SELECT EXISTS (SELECT 1 FROM message_attachments WHERE message_id = $id);
                    """, ("$id", Id(messageId)));
                if ((long)attachments.ExecuteScalar()! == 0)
                    throw new ArgumentException("A message needs text or an attachment.", nameof(text));
            }

            using (var edit = Command(connection, transaction, "UPDATE messages SET text = $text WHERE id = $id;",
                ("$text", text), ("$id", Id(messageId))))
            {
                edit.ExecuteNonQuery();
            }
            conversation = Touch(connection, transaction, conversation);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return conversation;
        }, ct);

    public Task<ChatAttachment?> ReadAttachmentAsync(Guid id, CancellationToken ct = default) =>
        RunAsync<ChatAttachment?>(connection =>
        {
            using var command = Command(connection, null, $"""
                SELECT {AttachmentColumns}, payload.data, payload.text FROM message_attachments a
                LEFT JOIN attachment_contents payload ON payload.attachment_id = a.id WHERE a.id = $id;
                """, ("$id", Id(id)));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            return ReadAttachment(reader, 0) with
            {
                Data = reader.IsDBNull(8) ? null : reader.GetFieldValue<byte[]>(8),
                Text = Optional(reader, 9)
            };
        }, ct);

    private static void InsertAttachment(SqliteConnection connection, SqliteTransaction transaction, Guid messageId,
        ChatAttachment attachment, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentException.ThrowIfNullOrWhiteSpace(attachment.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(attachment.MediaType);
        if (attachment.Id == Guid.Empty)
            throw new ArgumentException("An attachment needs an identifier.", nameof(attachment));

        var context = attachment.Context;
        if (context is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(context.Method);

        using (var metadata = Command(connection, transaction, """
            INSERT INTO message_attachments (id, message_id, ordinal, name, media_type, capture_method,
                process_name, window_title, captured_at, source_uri)
            VALUES ($id, $message, $order, $name, $type, $method, $process, $window, $captured, $uri);
            """, ("$id", Id(attachment.Id)), ("$message", Id(messageId)), ("$order", ordinal),
            ("$name", attachment.Name), ("$type", attachment.MediaType), ("$method", context?.Method),
            ("$process", context?.ProcessName), ("$window", context?.WindowTitle),
            ("$captured", context is null ? null : Timestamp(context.CapturedAt)), ("$uri", context?.SourceUri)))
        {
            metadata.ExecuteNonQuery();
        }
        if (attachment.Data is null && attachment.Text is null)
            return;

        using var payload = Command(connection, transaction, """
            INSERT INTO attachment_contents (attachment_id, data, text) VALUES ($id, $data, $text);
            """, ("$id", Id(attachment.Id)), ("$data", attachment.Data), ("$text", attachment.Text));
        payload.ExecuteNonQuery();
    }

    private static ChatAttachment ReadAttachment(SqliteDataReader reader, int start)
    {
        var method = Optional(reader, start + 3);
        var context = method is null ? null : new ChatContext(method, Optional(reader, start + 4),
            Optional(reader, start + 5), ParseTimestamp(reader.GetString(start + 6)), Optional(reader, start + 7));
        return new ChatAttachment(Guid.Parse(reader.GetString(start)), reader.GetString(start + 1), reader.GetString(start + 2),
            null, null, context);
    }

    private static ChatConversation Touch(SqliteConnection connection, SqliteTransaction transaction, ChatConversation conversation)
    {
        var now = DateTimeOffset.UtcNow;
        var updatedAt = now > conversation.UpdatedAt ? now : conversation.UpdatedAt;
        using var command = Command(connection, transaction, """
            UPDATE conversations SET title = $title, updated_at = $updated WHERE id = $id;
            """, ("$id", Id(conversation.Id)), ("$title", conversation.Title), ("$updated", Timestamp(updatedAt)));
        command.ExecuteNonQuery();
        return conversation with { UpdatedAt = updatedAt };
    }

    private static string GetAutomaticTitle(string text)
    {
        const int maxElements = 48;
        var builder = new StringBuilder(maxElements);
        var elements = StringInfo.GetTextElementEnumerator(text);
        var count = 0;
        var pendingSpace = false;
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (string.IsNullOrWhiteSpace(element))
            {
                pendingSpace = count > 0;
                continue;
            }
            var nextCount = count + (pendingSpace ? 2 : 1);
            if (nextCount > maxElements)
                return builder.Append('…').ToString();
            if (pendingSpace)
                builder.Append(' ');
            builder.Append(element);
            count = nextCount;
            pendingSpace = false;
        }
        return builder.ToString();
    }

    private void EnsureInitialized()
    {
        lock (_initializationLock)
        {
            if (_initialized)
                return;
            Directory.CreateDirectory(_dataDirectory);
            using var connection = OpenConnection();
            ConversationSchema.Migrate(connection);
            _initialized = true;
        }
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            connection.CreateCollation("LECTOR_NOCASE", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private Task<T> RunAsync<T>(Func<SqliteConnection, T> operation, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        EnsureInitialized();
        ct.ThrowIfCancellationRequested();
        using var connection = OpenConnection();
        return operation(connection);
    }, ct);

    private Task RunAsync(Action<SqliteConnection> operation, CancellationToken ct) => RunAsync(connection =>
    {
        operation(connection);
        return true;
    }, ct);

    private static ChatConversation RequireConversation(SqliteConnection connection, SqliteTransaction transaction, Guid id) =>
        ReadConversation(connection, transaction, id) ?? throw new KeyNotFoundException("The conversation no longer exists.");

    private static ChatConversation? ReadConversation(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = Command(connection, transaction, $"SELECT {ConversationColumns} FROM conversations WHERE id = $id;",
            ("$id", Id(id)));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadConversation(reader) : null;
    }

    private static ChatConversation ReadConversation(SqliteDataReader reader) => new(Guid.Parse(reader.GetString(0)), reader.GetString(1),
        ParseTimestamp(reader.GetString(2)), ParseTimestamp(reader.GetString(3)), reader.GetBoolean(4))
    {
        Category = Optional(reader, 5)
    };

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string? Optional(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    private static string Id(Guid id) => id.ToString("D");
    private static string Timestamp(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseTimestamp(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static void RequireChanged(int changed)
    {
        if (changed == 0)
            throw new KeyNotFoundException("The conversation no longer exists.");
    }
}
