using System.IO;
using Microsoft.Data.Sqlite;

namespace Lector.Infrastructure.Persistence;

internal static class ConversationSchema
{
    private const int CurrentVersion = 4;

    private const string CreateTables = """
        CREATE TABLE conversations (
            id TEXT PRIMARY KEY NOT NULL,
            title TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            is_archived INTEGER NOT NULL CHECK (is_archived IN (0, 1)),
            automatic_title_state INTEGER NOT NULL DEFAULT 0 CHECK (automatic_title_state IN (0, 1, 2)),
            category TEXT
        );
        CREATE INDEX conversations_recency ON conversations (updated_at DESC, id DESC);

        CREATE TABLE messages (
            sequence INTEGER PRIMARY KEY,
            id TEXT NOT NULL UNIQUE,
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            role TEXT NOT NULL CHECK (role IN ('User', 'Assistant')),
            text TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX messages_by_conversation ON messages (conversation_id, sequence);

        CREATE TABLE message_attachments (
            id TEXT PRIMARY KEY NOT NULL,
            message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            ordinal INTEGER NOT NULL,
            name TEXT NOT NULL,
            media_type TEXT NOT NULL,
            capture_method TEXT,
            process_name TEXT,
            window_title TEXT,
            captured_at TEXT,
            source_uri TEXT,
            UNIQUE (message_id, ordinal)
        );

        CREATE TABLE attachment_contents (
            attachment_id TEXT PRIMARY KEY NOT NULL REFERENCES message_attachments(id) ON DELETE CASCADE,
            data BLOB,
            text TEXT,
            CHECK (data IS NOT NULL OR text IS NOT NULL)
        );
        """;

    internal static void Migrate(SqliteConnection connection)
    {
        using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode = WAL;";
        journal.ExecuteScalar();

        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var version = (long)command.ExecuteScalar()!;
        if (version > CurrentVersion)
            throw new InvalidDataException("This conversation database was created by a newer LECTOR version.");

        if (version < CurrentVersion)
        {
            if (version == 0)
            {
                command.CommandText = CreateTables;
                command.ExecuteNonQuery();
            }
            else
            {
                if (version == 1)
                {
                    command.CommandText = """
                        ALTER TABLE conversations ADD COLUMN automatic_title_state INTEGER NOT NULL DEFAULT 0
                            CHECK (automatic_title_state IN (0, 1, 2));
                        """;
                    command.ExecuteNonQuery();
                }

                if (version < 3)
                {
                    command.CommandText = "ALTER TABLE conversations ADD COLUMN category TEXT;";
                    command.ExecuteNonQuery();
                }
            }

            command.CommandText = """
                CREATE TABLE conversation_categories (
                    id TEXT PRIMARY KEY NOT NULL,
                    name TEXT NOT NULL COLLATE LECTOR_NOCASE UNIQUE
                );
                INSERT OR IGNORE INTO conversation_categories (id, name)
                    SELECT lower(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-' || hex(randomblob(2))
                        || '-' || hex(randomblob(2)) || '-' || hex(randomblob(6))), category FROM conversations
                    WHERE category IS NOT NULL AND trim(category) != '' ORDER BY created_at, id;
                """;
            command.ExecuteNonQuery();
            command.CommandText = $"PRAGMA user_version = {CurrentVersion};";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
