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
- Connection configuration: `journal_mode=WAL`, `foreign_keys=ON`,
  `busy_timeout=5000`.
- WAL is what makes a single process with concurrent workers viable, and what
  allows the CLI to read the database while the service is running.
- Migrations are ordered, embedded SQL scripts with a recorded checksum. A
  changed checksum for an applied migration is a startup error, not a silent
  no op.
- The database holds no message bodies and no attachments.

### Durability

`synchronous` is not one setting for the whole database. Three classes of
write have different durability needs, and the cost difference is real.

| Write class | `synchronous` | Why |
| --- | --- | --- |
| Outgoing queue insert and state change | `FULL` | A message the client was told was accepted must survive a power loss |
| Synchronisation cursor commit | `FULL` | A cursor that survives but a message that does not loses mail silently |
| Local UID allocation | `FULL` | Reusing a UID corrupts a client's cache |
| Bulk metadata upsert during a catch up pass | `NORMAL` | The work is redone from the provider if it is lost, and the volume justifies the trade |
| Metrics and health samples | `NORMAL` | Losing a sample is harmless |

The `FULL` writes are grouped into their own transactions so that the cost is
paid per durable event, not per row. The design states plainly what it
promises: a message that was accepted into the outgoing queue, a committed
cursor and an allocated UID survive a power loss. A bulk metadata write that
is lost is redone from the provider on the next pass.

### Startup cost

The database is opened and the schema is validated at startup, and the
protocol listeners bind immediately after that. The full payload
verification, which recomputes the SHA-256 of every stored message, does
**not** run at startup. On a 65 GB archive it would take hours, during which
the service is unreachable.

- Startup runs `PRAGMA quick_check`, which validates the database structure
  without scanning every page.
- The full payload verification is an explicit operation, available from the
  CLI and the dashboard, and it runs in the background with progress.
- A scheduled verification runs when the service is idle, and its result is
  reported.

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
- On Unix the parent directory is also flushed after the rename, so the new
  directory entry survives a power loss. Without that, the file can be
  present and complete while the directory entry is lost.
- Because the path is derived from the content hash, a write is idempotent. A
  retried download rewrites the same bytes to the same path.
- Message bytes are never loaded whole for the purpose of listing, searching
  or syncing. Listing reads only metadata.

### Storage housekeeping

A 65 GB archive will fill a disk, and a full disk is an outage rather than an
inconvenience. The storage layer therefore owns:

- **Reference counting.** Each blob records how many message rows and
  membership rows reference it. A blob with no references is an orphan.
- **An orphan sweep.** A background job removes orphan blobs and stale `.tmp`
  files, and reports what it removed. It never removes a blob that a live row
  references, and the check and the delete happen in one transaction.
- **A free space preflight.** Before a bulk ingest, the storage layer
  estimates the space the batch needs and refuses to start if the available
  space is below a configurable margin. A disk that fills mid write produces
  a partially written batch, which is recoverable but wasteful.
- **WAL checkpoint monitoring.** The write ahead log is checkpointed
  periodically so it cannot grow without bound.
- **Storage reporting.** Total bytes, blob count, largest account, orphan
  count and free space are exposed through the diagnostics surface.

### Precomputed message metadata

The protocol servers must answer `FETCH ENVELOPE` and `FETCH BODYSTRUCTURE`
for every message in a folder listing, and re-parsing every message on every
listing would be expensive at any scale.

- The envelope fields and the body structure are computed once, at ingest,
  from the message bytes, and stored alongside the message.
- The protocol servers read them from the database. They never parse a
  message to answer a fetch.
- The stored structure describes the stored bytes, so it cannot disagree with
  the message that is served.

### Search index

`SEARCH BODY` and `SEARCH TEXT` are commonly used by mail clients, and
answering them by scanning payload files would put a multi-gigabyte disk read
behind a single client command.

- The SQLite database carries an FTS5 index over the extracted plain text of
  each message.
- The index is populated at ingest, in the same transaction as the message
  row.
- The index has a size policy: it is excluded from ordinary backups and can
  be rebuilt from the payload store at any time, so it never becomes the
  authoritative copy.
- A message with no extractable text, for example a pure attachment, simply
  does not match a text search. That is the correct behaviour, and it is
  stated in the documentation rather than being presented as a search
  failure.
- The search index is local search. It is not the provider's search and does
  not have the provider's syntax.

### Schema shape

| Table | Purpose |
| --- | --- |
| `accounts` | Accounts, provider id, enabled and paused state, local protocol credentials hash, authentication state, last human login, health |
| `account_folders` | Folders per account, provider folder id, hierarchy, provider backed or local only |
| `messages` | One row per logical message per account, headers, dates, size, blob reference, content hash, ingest state, fidelity, transport id, precomputed envelope and body structure |
| `message_folder_state` | Membership of a message in a folder: read state, flag state, pending local changes, local UID, local tombstone |
| `provider_message_keys` | Transport scoped lookup keys: account, transport id, key type, key value, local message id, folder id, first seen, confidence |
| `folder_uid_state` | Per account and folder: `uidvalidity`, `uidnext`, and the rule that governs when `uidvalidity` changes |
| `message_blobs` | Per account blob metadata: content hash, byte size, relative path, reference count |
| `sync_cursors` | Per account and folder: last sync time, provider cursor, cursor validity, the high water mark the cursor was taken from |
| `outgoing_queue` | Outgoing submissions with state machine, attempts, next attempt, uncertainty flag, send cap accounting |
| `forwarding_rules`, `forwarding_destinations`, `forwarding_deliveries` | Rules with their activation watermark, destinations and per message per destination delivery state |
| `migration_targets`, `migration_jobs`, `migration_progress` | Destination configuration, job state, per folder and message progress |
| `schema_version` | Applied migrations and checksums |
| `audit_log` | Operator actions: rule changes, deletions, credential rotation, queue cancellations |

`messages` holds the message identity. `message_folder_state` holds membership
and state, because the same message can be read in one folder and unread in
another, and because a remote move is a membership change, not a new message.

### Message identity is local, and provider identifiers are only lookup keys

There is no provider-wide message identifier. IMAP exposes a UID that is
scoped to a folder and changes when the message is moved or copied, and the
web surface's identifier is unknown and may change with the provider. A
design that treats a provider identifier as the message key produces
duplicate archives the first time a message is moved.

- `messages.id` is the permanent local identity. It is generated once and
  never changes.
- `provider_message_keys` maps a transport scoped key to a local message.
  The key type is `folder_uid` for a protocol transport, scoped by the
  folder's `uidvalidity`, and whatever the web surface exposes for the
  browser transport.
- A key is a lookup, not an identity claim. The same key value in two
  transports is two different keys, because they address different
  namespaces.
- When a message moves and the provider issues a new key, the new key is
  linked to the existing local message rather than creating a second one.
  Where the provider offers `COPYUID` or `UIDPLUS`, that is used. Where it
  does not, the link is made by a reconciliation rule that never relies on
  the `Message-ID` header alone.
- The transport that produced a message is recorded on the message, so a
  transport switch is visible and does not cause a re-download.

### The local UID is the protocol server's UID

The IMAP and POP3 servers serve local UIDs, not provider UIDs.

- `message_folder_state.local_uid` holds it, with a unique constraint on
  `(folder_id, local_uid)`.
- `folder_uid_state` holds `uidvalidity` and `uidnext` per account and
  folder. `uidnext` only ever increases.
- UID allocation happens in one storage transaction that also increments
  `uidnext`, so a UID is never reused and never allocated twice.
- `uidvalidity` changes only when the folder is recreated. That rule is
  persisted with the value so that the decision survives a restart.
- IMAP sequence numbers are computed per session from local UID order.
- POP3 `UIDL` is derived from the local UID and stays within the length
  limit of RFC 1939.

### Ingest state

A message is not synchronised until its content is complete. The ingest
state records where it got to.

| State | Meaning |
| --- | --- |
| `Pending` | Listed by the provider, content not yet fetched |
| `BodyStored` | The message bytes are stored; attachments may still be pending |
| `AttachmentsPending` | The body is stored and at least one attachment is outstanding |
| `Complete` | The body and every attachment are stored |
| `Failed` | The fetch failed; the reason is recorded and the message is retried |

- A synchronisation cursor never advances past a message that is not
  `Complete`. Where the provider's pagination cannot express that, an
  incomplete message is kept in a separate retry queue that is independent
  of the cursor.
- An interrupted download resumes from the attachment that failed rather than
  restarting the message.

### Flag and read state changes

A read or flag state can be changed in three places: the provider changes it
and the synchronisation sees it, the operator changes it in a mail client and
the synchronisation pushes it, and the bridge changes it on the operator's
behalf. Without a model for the second case, a change made in Thunderbird is
overwritten by the next synchronisation pass before it ever reaches the
provider, and the operator's client and the provider disagree.

Each membership row therefore keeps three values per state:

| Value | Meaning |
| --- | --- |
| provider state | what the provider last reported |
| local state | what the operator's client has asked for |
| pending state | the local change that has not yet been acknowledged by the provider |

The rules:

- A change made by a client sets the local state and the pending state. It is
  pushed on the next synchronisation pass.
- A change reported by the provider is applied only when there is no pending
  local change for the same field. When there is, the local change wins
  until the provider has acknowledged it, and the acknowledgement clears the
  pending state.
- The bridge never echoes its own write back as if it were a provider change.
- The provider's own echo of a change it has accepted is what clears the
  pending state, not the write itself.
- A pending change that the provider rejects is reverted to the provider
  state and the rejection is reported, rather than being retried for ever.
- Where the provider marks a message read as a side effect of a read, the
  provider state is updated and the change is recorded as provider originated.
  For the mail.com web transport the body fetch does not have this side
  effect, because the read state is driven by a separate call, so a backfill
  that fetches bodies leaves the mailbox alone.

Every pending change carries a timestamp, so that a change that has been
pending for longer than a configured window is surfaced to the operator
rather than waiting for ever.

### Duplicate detection

Duplicates are decided by the local identity plus the transport scoped key.
The unique constraint is on `(folder_id, local_uid)` for the protocol
servers, and on `(account_id, transport_id, key_type, key_value, folder_id)`
for provider lookups. The `Message-ID` header is stored and indexed for
search, and is never used as a deduplication key. The content hash detects
identical bytes that arrived under different provider identifiers, which is
reported as a duplicate finding but does not remove the second membership
row.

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
