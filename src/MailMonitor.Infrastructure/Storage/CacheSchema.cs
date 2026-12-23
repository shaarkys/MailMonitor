namespace MailMonitor.Infrastructure.Storage;

/// <summary>
/// Ordered schema migrations of the message cache. Each step runs in its own transaction together
/// with the update of the single-row <c>schema_version</c> table. Steps are append-only: never edit
/// a released step, add a new one instead.
/// </summary>
internal static class CacheSchema
{
    public const int CurrentVersion = 4;

    public const string CreateVersionTable =
        "CREATE TABLE IF NOT EXISTS schema_version (id INTEGER PRIMARY KEY CHECK (id = 1), version INTEGER NOT NULL);";

    public static IReadOnlyList<(int Version, string[] Statements)> Migrations { get; } =
    [
        (1,
        [
            """
            CREATE TABLE messages (
                account_id TEXT NOT NULL,
                provider_id TEXT NOT NULL CHECK (length(provider_id) BETWEEN 1 AND 4096),
                subject TEXT NOT NULL DEFAULT '',
                from_name TEXT NULL,
                from_address TEXT NULL,
                to_json TEXT NOT NULL DEFAULT '[]',
                received_utc INTEGER NOT NULL,
                size_bytes INTEGER NULL,
                size_approx INTEGER NOT NULL DEFAULT 0,
                is_read INTEGER NULL,
                is_flagged INTEGER NULL,
                has_attachments INTEGER NULL,
                internet_message_id TEXT NULL,
                headers_json TEXT NOT NULL DEFAULT '{}',
                folder_ids_json TEXT NOT NULL DEFAULT '[]',
                search_text TEXT NOT NULL DEFAULT '',
                first_seen_utc INTEGER NOT NULL,
                last_seen_utc INTEGER NOT NULL,
                removed_utc INTEGER NULL,
                local_json TEXT NULL,
                last_op_kind INTEGER NULL,
                last_op_state INTEGER NULL,
                PRIMARY KEY (account_id, provider_id)
            );
            """,
            """
            CREATE TABLE message_scopes (
                account_id TEXT NOT NULL,
                scope_id TEXT NOT NULL,
                provider_id TEXT NOT NULL,
                PRIMARY KEY (account_id, scope_id, provider_id),
                FOREIGN KEY (account_id, provider_id) REFERENCES messages (account_id, provider_id) ON DELETE CASCADE
            );
            """,
            "CREATE INDEX ix_message_scopes_message ON message_scopes (account_id, provider_id);",
            """
            CREATE TABLE cursors (
                account_id TEXT NOT NULL,
                scope_id TEXT NOT NULL,
                cursor TEXT NOT NULL,
                updated_utc INTEGER NOT NULL,
                PRIMARY KEY (account_id, scope_id)
            );
            """,
            """
            CREATE TABLE notified (
                account_id TEXT NOT NULL,
                provider_id TEXT NOT NULL,
                notified_utc INTEGER NOT NULL,
                PRIMARY KEY (account_id, provider_id)
            );
            """,
            "CREATE INDEX ix_notified_time ON notified (notified_utc);",
            """
            CREATE TABLE account_status (
                account_id TEXT NOT NULL PRIMARY KEY,
                state INTEGER NOT NULL,
                authentication INTEGER NOT NULL,
                last_attempt_utc INTEGER NULL,
                last_success_utc INTEGER NULL,
                next_scheduled_utc INTEGER NULL,
                last_error TEXT NULL,
                consecutive_failures INTEGER NOT NULL DEFAULT 0,
                updated_utc INTEGER NOT NULL
            );
            """,
            "CREATE INDEX ix_messages_received ON messages (received_utc);",
            "CREATE INDEX ix_messages_account_received ON messages (account_id, received_utc);",
            "CREATE INDEX ix_messages_from ON messages (from_address COLLATE NOCASE);",
            "CREATE INDEX ix_messages_subject ON messages (subject COLLATE NOCASE);",
            "CREATE INDEX ix_messages_size ON messages (size_bytes);",
            "CREATE INDEX ix_messages_removed ON messages (removed_utc);",
        ]),

        // Version 2 (rule engine, additive): rule annotations per message, rule execution history and the
        // executed-action ledger (loop protection). Existing tables are unchanged.
        (2,
        [
            """
            CREATE TABLE rule_annotations (
                account_id TEXT NOT NULL,
                provider_id TEXT NOT NULL,
                rule_set_hash TEXT NOT NULL,
                highlight_color TEXT NULL,
                categories_json TEXT NULL,
                matched_rule_ids_json TEXT NULL,
                matched_rule_names_json TEXT NULL,
                suppress_notification INTEGER NOT NULL DEFAULT 0,
                sound_requested INTEGER NOT NULL DEFAULT 0,
                sound_name TEXT NULL,
                evaluated_utc INTEGER NOT NULL,
                PRIMARY KEY (account_id, provider_id),
                FOREIGN KEY (account_id, provider_id) REFERENCES messages (account_id, provider_id) ON DELETE CASCADE
            );
            """,
            "CREATE INDEX ix_rule_annotations_hash ON rule_annotations (rule_set_hash);",
            """
            CREATE TABLE rule_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                time_utc INTEGER NOT NULL,
                rule_id TEXT NOT NULL,
                rule_name TEXT NOT NULL,
                account_id TEXT NOT NULL,
                provider_id TEXT NOT NULL,
                action INTEGER NOT NULL,
                action_argument TEXT NULL,
                outcome INTEGER NOT NULL,
                reason TEXT NULL,
                subject TEXT NULL
            );
            """,
            "CREATE INDEX ix_rule_history_time ON rule_history (time_utc);",
            "CREATE INDEX ix_rule_history_rule ON rule_history (rule_id, id);",
            "CREATE INDEX ix_rule_history_account ON rule_history (account_id, id);",
            """
            CREATE TABLE rule_action_ledger (
                rule_id TEXT NOT NULL,
                rule_hash TEXT NOT NULL,
                account_id TEXT NOT NULL,
                provider_id TEXT NOT NULL,
                action INTEGER NOT NULL,
                disposition INTEGER NOT NULL,
                detail TEXT NOT NULL DEFAULT '',
                recorded_utc INTEGER NOT NULL,
                PRIMARY KEY (rule_id, rule_hash, account_id, provider_id, action, disposition, detail)
            );
            """,
            "CREATE INDEX ix_rule_action_ledger_time ON rule_action_ledger (recorded_utc);",
            "CREATE INDEX ix_rule_action_ledger_account ON rule_action_ledger (account_id);",
        ]),

        // Version 3 (local read state, additive): local_read is the read state set in this application (NULL = no
        // override, the server state applies; 1 = read, 0 = unread) and is_new marks messages discovered after the
        // initial synchronization that the user has not seen yet. Existing rows get no override and are not new.
        (3,
        [
            "ALTER TABLE messages ADD COLUMN local_read INTEGER NULL;",
            "ALTER TABLE messages ADD COLUMN is_new INTEGER NOT NULL DEFAULT 0;",
            "CREATE INDEX ix_messages_new ON messages (account_id) WHERE is_new = 1;",
        ]),

        // Version 4 (mark for deletion, additive): marked_for_delete is the local "marked for deletion" flag set by the user
        // or a rule; "Delete marked" moves the marked messages to the Trash. Existing rows are not marked.
        (4,
        [
            "ALTER TABLE messages ADD COLUMN marked_for_delete INTEGER NOT NULL DEFAULT 0;",
            "CREATE INDEX ix_messages_marked ON messages (account_id) WHERE marked_for_delete = 1;",
        ]),
    ];
}
