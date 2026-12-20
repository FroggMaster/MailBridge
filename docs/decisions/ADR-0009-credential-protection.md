# ADR-0009: Protection of recoverable secrets at rest

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer

## Context

MailBridge holds several categories of secret:

| Secret | Recoverable? | Why it exists |
| --- | --- | --- |
| Provider account password | sometimes | needed to re-authenticate a session automatically rather than demanding a human every time |
| Browser session state | not as a value | the browser profile directory holds live session material |
| Local protocol credentials | not | verified against a salted hash, as they are one-way by design |
| Administrator password | not | verified against a salted hash, one-way by design |
| SMTP relay credentials | yes | needed to authenticate to an external relay |
| Management API token | yes | needed by the CLI |
| MailBridge master key | yes | protects the recoverable secrets above |

The specification requires "encrypted storage for recoverable provider
credentials and SMTP secrets", "OS-protected credential storage where
available", and "Restricted filesystem permissions", and separately requires
that "Do not include unencrypted secrets in ordinary backups".

The dependency evaluation found no cross-platform secret store that works in
a headless service on both platforms:

- `libsecret`, `GirCore.Secret-1` and `Tmds.DBus.Protocol` are all deferred
  because a headless `systemd` service normally has no unlocked keyring, so
  the dependency would be present but unusable in exactly the deployment
  shape that matters.
- `CredentialManagement` is abandoned (last release 2014).
- `Meziantou.Framework.Win32.CredentialManager` 3.0.14 and
  `AdysTech.CredentialManager` 3.1.0 are both current and MIT, and are
  usable on Windows.
- `System.Security.Cryptography.ProtectedData` 10.0.16 gives DPAPI on
  Windows.
- `Microsoft.AspNetCore.DataProtection` 10.0.16 provides a key ring with
  file or certificate backing.

The dependency evaluation also established that the OS keyring route is not
available in the primary Linux deployment, so a fallback is mandatory rather
than optional.

## Decision

**A single master key protects all recoverable secrets. The master key is
protected by the strongest mechanism the platform actually offers at run
time, and the application degrades to a file-based key with strict
permissions only when nothing better exists, and says so loudly.**

### The key hierarchy

```text
master key
  -> AES-256-GCM envelope encryption
     -> per-record nonce and authentication tag
        -> recoverable secrets (provider password, SMTP relay password,
           management API token)
```

- Every secret is stored as a separate record: a version byte, the
  algorithm identifier, a random nonce, the ciphertext and the
  authentication tag. There is no shared ciphertext blob.
- Decryption failure is a hard error naming the record. A partially
  decrypted secret set is never used.
- The master key is never written to the metadata database and never
  included in a backup. A backup of the database without the key produces
  ciphertext that cannot be read, which is the intended behaviour.

### Master key protection, by platform

| Platform | Primary | Fallback | Notes |
| --- | --- | --- | --- |
| Windows | DPAPI, `CurrentUser` scope, so the key is readable only by the service account | DPAPI `LocalMachine` scope, chosen at install time when the service runs as a local system account | The scope is decided once at installation and recorded, so a later run cannot silently change it |
| Linux | a `systemd` `LoadCredential` or `LoadCredentialEncrypted` supplied credential, from a file the administrator controls | a key file with `0600` permissions in the data directory, owned by the service account | The kernel keyring is not used, because a headless service normally has no unlocked keyring |

The kernel keyring is not relied on. A headless `systemd` service normally has
no unlocked keyring, so relying on it would leave the primary deployment with
no way to protect the master key. When no `systemd` credential is supplied,
the service falls back to the key file and logs a warning at startup that the
key protection is equivalent to file permissions alone.

The fallback is not an accident of the implementation. It is the documented
behaviour of a self-hosted service on a machine where the operator is the
administrator, and it is stated in the deployment guide in those words.

### Windows Credential Manager

`Meziantou.Framework.Win32.CredentialManager` is used, when present, to
store the master key under a service-account-scoped generic credential rather
than in the data directory. This is an optional hardening step on Windows
only. It has no Linux equivalent in this design, and the Linux path is the
`systemd` credential or the key file. It is not required for correctness,
because DPAPI already binds the key to the account.

### Local protocol credentials and the administrator password

These are never recoverable. In the first release they are hashed with
PBKDF2-HMAC-SHA256, with explicit parameters:

- at least 600,000 iterations,
- a 32 byte cryptographically random salt per credential,
- a 32 byte derived key,
- a constant time comparison.

The parameters, the salt and the hash are stored alongside the hash, so the
hash format can be upgraded without a migration of every credential. The
plaintext is never written anywhere.

PBKDF2-HMAC-SHA256 is chosen for the first release because the dependency
evaluation found no vetted Argon2 package for .NET in the evaluated set.
PBKDF2-HMAC-SHA256 requires no new dependency and is acceptable to
FIPS-constrained environments. Argon2id is the intended later upgrade, when a
vetted package has been evaluated.

Per account, so one account's local password does not unlock another. The
administrator password is a separate credential, hashed with the same
algorithm and parameters.

### Management API token and administrator password

The management API token is a recoverable secret. It is stored with the same
envelope encryption as the provider password and the SMTP relay password. The
administrator password is not recoverable: it is stored as a hash with the
same algorithm and parameters as the local protocol credentials, and the
plaintext is never written anywhere.

### Browser session state

The browser profile directory is the credential. It is:

- created with `0700` on Unix and restricted on Windows,
- excluded from ordinary backups,
- excluded from diagnostic exports,
- never copied into the metadata database.

### Backups

- Ordinary backups contain the metadata database and the payload store. They
  contain ciphertext, not plaintext secrets.
- The master key is backed up separately, by the operator, through the
  platform mechanism (DPAPI export, `systemd` credential store, or a
  manually copied key file). The backup documentation explains that a
  database backup without its key is not restorable, and this is stated
  before the operator takes the first backup rather than discovered during a
  restore.
- A backup of the whole installation, taken with the service stopped, is
  supported and is the simplest path to a full restore.

### Redaction

Redaction is applied by the logging pipeline and by the diagnostic export
writer, not at individual call sites. Any value that matches a known secret
pattern, or that is present in the secret store, is replaced before it
reaches a sink. A test asserts that a full diagnostic export of a system
with every category of secret configured contains none of them.

## Alternatives considered

**Rely on the operating system keyring as the only mechanism.** Rejected. It
is unavailable in the primary Linux deployment, which is a headless
`systemd` service, so the application would have no way to store a provider
password at all on the platform that matters most.

**Use Argon2id as the first release password hash.** Deferred, not rejected.
The dependency evaluation found no vetted Argon2 package for .NET in the
evaluated set, while PBKDF2-HMAC-SHA256 requires no new dependency and is
acceptable to FIPS-constrained environments. Argon2id is the intended later
upgrade, and because the parameters are stored alongside the hash, the change
does not require a migration of every credential.

**Store secrets unencrypted and rely on filesystem permissions.** Rejected.
It is the same protection as the file-based key fallback, applied to every
secret rather than to one key, and it gives up the single point of rotation.

**Encrypt everything with a key derived from the local protocol password.**
Rejected. The local protocol password is verified, not recovered, so it
cannot be used as key material. It would also make secrets unrecoverable
when the operator changes the password.

**Use the ASP.NET Core Data Protection key ring for the secret store.**
Rejected as the primary mechanism. It is designed for cookie and antiforgery
protection with an automatic rotation model, and its file-backed key ring
would sit in the same directory as the data it protects, which adds no
protection over a purpose-built key file. It remains a reasonable
alternative during implementation if the file-based route proves awkward.

**Store the master key in the metadata database.** Rejected outright. It
would be encryption without a key.

## Consequences

- The strongest available protection is used on each platform, and the
  fallback is explicit, documented and logged.
- Secret rotation is a single operation: re-encrypt every record with a new
  master key. It is implemented from the start because retrofitting it is
  expensive.
- The metadata database and the payload store can be backed up without
  exposing secrets, which satisfies the backup requirement. The
  corresponding key backup is a separate, deliberate operator action.
- On Linux without a `systemd` credential, the protection of the master key
  is exactly the protection of the key file's permissions. The deployment
  guide says this plainly rather than implying stronger protection.
- The Windows service account decision, still open as OQ-07, determines the
  DPAPI scope and therefore whether the key survives an account change. A
  change of service account invalidates the DPAPI-protected key, which is a
  correct and documented consequence of binding the key to the account.

## Verification

- A test asserts that the metadata database contains no recoverable secret in
  plaintext, by searching the file bytes for the known secret values.
- A test asserts that a wrong master key causes decryption to fail with a
  named record and never returns partial data.
- A test asserts that the file fallback creates the key file with `0600`
  permissions on Unix.
- A test asserts that a diagnostic export contains none of the configured
  secrets.
- A test asserts that changing the master key re-encrypts every record and
  leaves the old ciphertext unreadable.
- A test asserts that a stored local protocol credential and the administrator
  password record the algorithm, iteration count, 32 byte salt and 32 byte
  derived key, and that a wrong password fails verification.
- A test asserts that the management API token is stored encrypted and is
  absent from the metadata database as plaintext.
