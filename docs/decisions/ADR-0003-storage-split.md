# ADR-0003: Metadata store and raw message storage split

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer

## Context

The specification requires two different kinds of persistence:

- Structured metadata that must be queried, indexed and updated transactionally:
  accounts, folders, message headers, read and flag state, queue state,
  forwarding state, migration state, sync cursors.
- Message payloads that are large, immutable, written once and read
  occasionally: the original MIME bytes and their attachments.

It also imposes specific constraints:

- "Do not store entire email messages as SQLite BLOBs by default."
- "Ensure the application can handle large historical mailboxes without loading
  all message contents into memory."
- "Atomic message writes", "transactional metadata updates",
  "recovery following interrupted writes", "storage integrity verification".
- "Do not deduplicate messages solely using their Message-ID header, as it may
  be missing or duplicated."
- "Preserve distinct folder membership and account ownership even where message
  contents are identical."
- "Efficient attachment handling" and "configurable storage locations".

The unresolved question of whether the provider yields original RFC 822 bytes
or only rendered content does not change the storage design, because either way
the archive holds a MIME document that was produced once and then treated as
immutable. What it changes is the fidelity guarantee attached to that document,
which is tracked separately.

## Decision

### Split

Structured metadata lives in a single SQLite database. Message payloads live as
files on disk, addressed by content hash, in a per account namespace.

### Metadata database

- Single SQLite file, default path `data/mailbridge.db`, configurable.
- Microsoft.Data.Sqlite with hand written SQL and a small embedded migration
  runner. EF Core is not used.
- Connection configuration: `journal_mode=WAL`, `synchronous=NORMAL`,
  `foreign_keys=ON`, `busy_timeout=5000`.
- WAL is what makes a single process with concurrent workers viable, and what
  allows the CLI to read the database while the service is running.
- Migrations are ordered, embedded SQL scripts with a recorded checksum. A
  changed checksum for an applied migration is a startup error, not a silent
  no op.
- The database holds no message bodies and no attachments.

### Payload store

- Layout: `<messages-root>/<accountId>/<hash[0..1]>/<hash[0..2]>/<hash>.eml`,
  where `<hash>` is the lowercase hex SHA-256 of the exact stored bytes.
- Content addressed within an account namespace. Identical content inside one
  account is stored once. Content is never shared across accounts, so removing
  an account cannot affect another account's data.
- The stored file is the complete MIME document, including attachments. No
  separate attachment directory exists. Attachments are addressed within the
  MIME tree by the parser, so there is one source of truth per message.
- Writes are atomic: write to `<hash>.eml.tmp` in the same directory, flush to
  disk, then rename over the final path. A rename within a directory is
  atomic on both NTFS and ext4. A crashed write leaves a `.tmp` file, which is
  swept at startup and during the integrity check.
- Because the path is derived from the content hash, a write is idempotent. A
  retried download rewrites the same bytes to the same path.
- Message bytes are never loaded whole for the purpose of listing, searching
  or syncing. Listing reads only metadata.

### Schema shape

| Table | Purpose |
| --- | --- |
| `accounts` | Accounts, provider id, enabled and paused state, local protocol credentials hash, health |
| `account_folders` | Folders per account, provider folder id, hierarchy, provider backed or local only |
| `messages` | One row per logical message per account, headers, dates, size, blob reference, content hash, sync state |
| `message_folder_state` | Membership of a message in a folder: provider message id, read state, flag state, provider uid, local tombstone |
| `message_blobs` | Per account blob metadata: content hash, byte size, relative path |
| `sync_cursors` | Per account and folder: last sync time, provider cursor, provider uid validity |
| `outgoing_queue` | Outgoing submissions with state machine, attempts, next attempt, uncertainty flag |
| `forwarding_rules`, `forwarding_destinations`, `forwarding_deliveries` | Rules, destinations and per message per destination delivery state |
| `migration_targets`, `migration_jobs`, `migration_progress` | Destination configuration, job state, per folder and message progress |
| `schema_version` | Applied migrations and checksums |
| `audit_log` | Operator actions: rule changes, deletions, credential rotation, queue cancellations |

`messages` holds the message identity. `message_folder_state` holds membership
and state, because the same message can be read in one folder and unread in
another, and because a remote move is a membership change, not a new message.

### Duplicate detection

Duplicates are decided by `(account_id, provider_message_id, folder_id)` in
`message_folder_state`, which is unique. The `Message-ID` header is stored and
indexed for search, and is never used as a deduplication key. The content hash
detects identical bytes that arrived under different provider identifiers,
which is reported as a duplicate finding but does not remove the second
membership row.

### Deletion semantics

- A local tombstone marks a message as locally deleted. Tombstoned messages
  are not downloaded again and are hidden from the protocol servers.
- Remote deletion is never performed automatically. A provider side delete is
  only ever executed after explicit operator authorisation, and the operation
  is recorded in the audit log.
- Removing an account never deletes the archive. The archive is only removed
  by an explicit, separately authorised purge.

## Alternatives considered

**EF Core with the SQLite provider.** Rejected for the metadata store. The
synchronisation workload is bulk upsert of message rows during a catch up
pass. Change tracking, materialisation and per row insert overhead add up
against exactly the path that needs to be fast and predictable. Hand written
SQL with prepared commands is more code but is explicit about the query plan,
and the schema is small enough to maintain directly. The cost is losing the
automatic migration tooling, which is mitigated by the embedded migration
runner.

**Storing message bodies as SQLite BLOBs.** Rejected. The specification
forbids it by default, and it has real costs: the database grows without
bound in a single file, every metadata query risks page cache pressure from
body pages, and a corrupt database takes the payload with it. Content
addressed files make integrity verification per message cheap and make backup
and restore granular.

**One file per message instance, named by internal message id, with no content
addressing.** This was the other serious option. It is simpler (no hash, no
hash prefix directories) but it duplicates bytes when the same content appears
in two folders, and it makes "have I already downloaded this content" harder to
answer, which matters for the interrupted download case. Content addressing
was preferred.

**Content addressing shared across accounts.** Rejected. It saves the most
disk, but it creates a cross account deletion hazard and muddies ownership.
Account isolation is a stronger requirement than disk economy.

**A separate attachment directory with attachments extracted from the MIME
tree.** Rejected. It splits one logical message across many files, complicates
atomicity, and makes a partially written message easy to leave behind. Keeping
the message whole in one file keeps the archive self contained: one file is one
message and is independently verifiable.

## Consequences

- The database stays small and fast regardless of mailbox size. Metadata for
  a large mailbox is measured in rows of a few hundred bytes.
- Disk usage is close to the sum of the message sizes, plus a small
  deduplication benefit within an account.
- Message content is never available from the database, so any protocol server
  implementation must stream from disk. This is intentional: it keeps memory
  bounded for very large messages.
- Restoring a backup means restoring the database and the payload directory
  together. They must be consistent. The manifest and checksum procedure is
  specified in the backup documentation (milestone 8).
- The content hash gives a strong integrity check: a full scan of the payload
  directory can verify every file against its path.
- A separate SQLite file for the payload index is not needed; the blob table
  is small.

## Verification

- A crash test kills the process during a message write and asserts that no
  partially written file is visible under its final path and that the
  interrupted download is retried rather than duplicated.
- The integrity check recomputes SHA-256 for every blob and compares against
  the path, reporting mismatches.
- A test writes the same bytes under two different provider message ids in two
  folders and asserts one blob on disk, two membership rows, and both folders
  still list the message.
- A test writes a message with no `Message-ID` header and asserts it is stored
  and listed normally, and that a second message with a colliding
  `Message-ID` does not overwrite it.
