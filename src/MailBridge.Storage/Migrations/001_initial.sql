-- MailBridge metadata store, initial schema.
-- Identifiers are TEXT (GUIDs and provider identifiers), booleans are INTEGER 0 or 1,
-- and timestamps are ISO 8601 UTC TEXT ending in Z.
-- Message bodies and attachments are never stored here; they live in the payload store.

CREATE TABLE IF NOT EXISTS schema_version (
    version TEXT NOT NULL PRIMARY KEY,
    checksum TEXT NOT NULL,
    applied_utc TEXT NOT NULL
);

CREATE TABLE accounts (
    id TEXT NOT NULL PRIMARY KEY,
    display_name TEXT NOT NULL,
    address TEXT NOT NULL COLLATE NOCASE,
    provider_id TEXT NOT NULL,
    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
    paused INTEGER NOT NULL CHECK (paused IN (0, 1)),
    created_utc TEXT NOT NULL,
    last_human_login_utc TEXT NULL,
    local_password_hash TEXT NULL,
    local_password_salt TEXT NULL,
    local_password_iterations INTEGER NOT NULL CHECK (local_password_iterations >= 0)
);

CREATE UNIQUE INDEX ux_accounts_address ON accounts (address);

CREATE TABLE folders (
    id TEXT NOT NULL PRIMARY KEY,
    account_id TEXT NOT NULL,
    provider_folder_id TEXT NOT NULL,
    name TEXT NOT NULL,
    full_name TEXT NOT NULL,
    type TEXT NOT NULL,
    flags_json TEXT NOT NULL,
    is_system_folder INTEGER NOT NULL CHECK (is_system_folder IN (0, 1)),
    pop3_include INTEGER NOT NULL CHECK (pop3_include IN (0, 1)),
    is_virtual INTEGER NOT NULL CHECK (is_virtual IN (0, 1)),
    parent_id TEXT NULL,
    uid_validity INTEGER NOT NULL CHECK (uid_validity >= 0),
    uid_next INTEGER NOT NULL CHECK (uid_next >= 0)
);

CREATE UNIQUE INDEX ux_folders_account_provider ON folders (account_id, provider_folder_id);
CREATE INDEX ix_folders_account_id ON folders (account_id);

CREATE TABLE messages (
    id TEXT NOT NULL PRIMARY KEY,
    account_id TEXT NOT NULL,
    folder_id TEXT NOT NULL REFERENCES folders (id),
    provider_message_id TEXT NOT NULL,
    local_uid INTEGER NOT NULL CHECK (local_uid > 0),
    subject TEXT NOT NULL,
    from_address TEXT NOT NULL,
    to_addresses_json TEXT NOT NULL,
    cc_addresses_json TEXT NOT NULL,
    bcc_addresses_json TEXT NOT NULL,
    reply_to TEXT NOT NULL,
    message_id_header TEXT NOT NULL,
    date_utc TEXT NOT NULL,
    internal_date_utc TEXT NOT NULL,
    size_bytes INTEGER NOT NULL CHECK (size_bytes >= 0),
    is_read INTEGER NOT NULL CHECK (is_read IN (0, 1)),
    is_flagged INTEGER NOT NULL CHECK (is_flagged IN (0, 1)),
    pending_read INTEGER NULL CHECK (pending_read IS NULL OR pending_read IN (0, 1)),
    pending_flagged INTEGER NULL CHECK (pending_flagged IS NULL OR pending_flagged IN (0, 1)),
    ingest_state TEXT NOT NULL,
    fidelity TEXT NOT NULL,
    content_hash TEXT NOT NULL,
    envelope TEXT NOT NULL,
    body_structure TEXT NOT NULL,
    is_locally_deleted INTEGER NOT NULL CHECK (is_locally_deleted IN (0, 1)),
    first_seen_utc TEXT NOT NULL,
    last_seen_utc TEXT NOT NULL
);

CREATE UNIQUE INDEX ux_messages_folder_local_uid ON messages (folder_id, local_uid);
CREATE UNIQUE INDEX ux_messages_folder_provider ON messages (folder_id, provider_message_id);
CREATE INDEX ix_messages_account_id ON messages (account_id);
CREATE INDEX ix_messages_content_hash ON messages (content_hash);
CREATE INDEX ix_messages_folder_visible ON messages (folder_id, is_locally_deleted, local_uid);

CREATE TABLE attachments (
    id TEXT NOT NULL PRIMARY KEY,
    message_id TEXT NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
    provider_attachment_id TEXT NOT NULL,
    file_name TEXT NOT NULL,
    content_type TEXT NOT NULL,
    size_bytes INTEGER NOT NULL CHECK (size_bytes >= 0),
    content_id TEXT NOT NULL,
    is_inline INTEGER NOT NULL CHECK (is_inline IN (0, 1)),
    content_hash TEXT NOT NULL
);

CREATE UNIQUE INDEX ux_attachments_message_provider ON attachments (message_id, provider_attachment_id);

CREATE TABLE message_blobs (
    account_id TEXT NOT NULL,
    content_hash TEXT NOT NULL,
    size_bytes INTEGER NOT NULL CHECK (size_bytes >= 0),
    relative_path TEXT NOT NULL,
    ref_count INTEGER NOT NULL CHECK (ref_count >= 0),
    created_utc TEXT NOT NULL,
    PRIMARY KEY (account_id, content_hash)
);

CREATE INDEX ix_message_blobs_content_hash ON message_blobs (content_hash);

CREATE TABLE outgoing_queue (
    id TEXT NOT NULL PRIMARY KEY,
    account_id TEXT NOT NULL,
    from_address TEXT NOT NULL,
    to_addresses_json TEXT NOT NULL,
    cc_addresses_json TEXT NOT NULL,
    bcc_addresses_json TEXT NOT NULL,
    subject TEXT NOT NULL,
    content_hash TEXT NOT NULL,
    size_bytes INTEGER NOT NULL CHECK (size_bytes >= 0),
    state TEXT NOT NULL,
    attempts INTEGER NOT NULL CHECK (attempts >= 0),
    next_attempt_utc TEXT NULL,
    created_utc TEXT NOT NULL,
    last_error TEXT NULL,
    submission_id TEXT NULL
);

CREATE INDEX ix_outgoing_queue_state ON outgoing_queue (state, next_attempt_utc, created_utc);
CREATE INDEX ix_outgoing_queue_next_attempt_utc ON outgoing_queue (next_attempt_utc);
CREATE INDEX ix_outgoing_queue_created_utc ON outgoing_queue (created_utc);

CREATE TABLE forwarding_rules (
    id TEXT NOT NULL PRIMARY KEY,
    account_id TEXT NOT NULL,
    name TEXT NOT NULL,
    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
    priority INTEGER NOT NULL,
    activated_utc TEXT NOT NULL,
    match_json TEXT NOT NULL,
    exclude_json TEXT NOT NULL,
    destinations_json TEXT NOT NULL
);

CREATE INDEX ix_forwarding_rules_account_id ON forwarding_rules (account_id, priority);

CREATE TABLE forwarding_deliveries (
    message_id TEXT NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
    rule_id TEXT NOT NULL REFERENCES forwarding_rules (id) ON DELETE CASCADE,
    destination_id TEXT NOT NULL,
    state TEXT NOT NULL,
    updated_utc TEXT NOT NULL,
    PRIMARY KEY (message_id, rule_id, destination_id)
);

CREATE TABLE sync_state (
    account_id TEXT NOT NULL,
    folder_id TEXT NOT NULL,
    last_sync_utc TEXT NULL,
    cursor TEXT NULL,
    cursor_valid INTEGER NOT NULL CHECK (cursor_valid IN (0, 1)),
    high_water_mark TEXT NULL,
    updated_utc TEXT NOT NULL,
    PRIMARY KEY (account_id, folder_id)
);
