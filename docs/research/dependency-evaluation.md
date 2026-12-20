# MailBridge dependency evaluation

- Research date: 2026-12-20
- Repository state at research time: empty except `logs/` (no solution or project files exist yet)
- Target platform: .NET 10 LTS (`net10.0`), Windows x64 and Linux x64, single process, no Docker
- Research environment observed locally: .NET SDK 10.0.401 installed, `Microsoft.NETCore.App` / `Microsoft.AspNetCore.App` 10.0.15 runtime present, pwsh available

## 0. Method and evidence standard

Each fact below is tagged in the text or is traceable to a source in section 8.

- **VERIFIED**: read directly from the NuGet registration API (`api.nuget.org`), the NuGet flat container (package `.nupkg` contents were downloaded to a temp folder and listed), the GitHub REST API, `raw.githubusercontent.com` sources, RFC text at `rfc-editor.org`, official docs at `playwright.dev` and `learn.microsoft.com`, or the OSV vulnerability API.
- **INFERRED**: an engineering conclusion drawn from verified facts plus general platform behavior. Not directly observed.
- **ESTIMATE**: an effort or size estimate made by the researcher. Not measured.

Nothing in this document was tested by running MailBridge, LumiSoft, SmtpServer, or Playwright. No protocol server was started, no browser was launched, no client interop test was performed. Version numbers, dates, and licenses were fetched live on 2026-12-20.

## 1. Executive summary

No mature, widely adopted, permissively licensed embedded IMAP server exists for modern .NET. The only credible candidate found is `LumiSoft.Net.dll` 10.8.0 (MIT, `net10.0`, published 2026-12-17, owned by Ivar Lumi, the original LumiSoft author, 110 commits in the last 12 months). It implements IMAP, POP3, and SMTP servers with TLS, STARTTLS, SASL AUTH, IDLE, and UIDPLUS, but it has one maintainer, 3 GitHub stars, no test project in the repository, and its IMAP server was completely rewritten in version 10.4.0 (2026-10-28), so client interop with Thunderbird, Outlook, iOS Mail, and Outlook mobile is unproven. SMTP submission can use `SmtpServer` 11.1.0 (MIT, 830 stars, 2.7M downloads), which is mature but has had zero commits in the last 12 months (last commit 2025-11-17), or the same LumiSoft package. Everything else in the proposed stack is healthy and actively maintained: MailKit/MimeKit 5.1.1 (MIT), Microsoft.Playwright 1.66.1 (MIT), Microsoft.Data.Sqlite / EF Core SQLite 10.0.16 (MIT), Blazor Web App with the Interactive Server render mode in .NET 10, System.CommandLine 2.0.16 or 3.0.1 (MIT), Serilog 4.4.2 (Apache-2.0), and xUnit v3 4.0.4 / MSTest 4.5.3. Two architecture-level risks require a short spike before the design is locked: LumiSoft IMAP interop against the four target mail clients, and Playwright Chromium headless under a Windows Service (Session 0) and on a headless Linux host.

## 2. Summary table

| Package | Version (release date) | License | Maintained? | Verdict |
| --- | --- | --- | --- | --- |
| LumiSoft.Net.dll | 10.8.0 (2026-12-17) | MIT | Yes, 110 commits/12 mo, 1 maintainer | USE WITH CAVEATS: IMAP and POP3 server |
| SmtpServer | 11.1.0 (2025-11-17) | MIT | Quiet, 0 commits/12 mo | USE WITH CAVEATS: SMTP submission |
| Nager.SmtpServerCore | 12.2.0 (2026-06-19) | MIT | Yes | Fallback fork of SmtpServer |
| Lakerfield.Pop3Server | not resolvable as stable (1 registration entry) | MIT | No, last push 2025-05-22 | AVOID: author calls it proof of concept |
| Hermex | 2.3.0 (2026-11-21) | Apache-2.0 | Yes, new project (0 stars) | AVOID for production: dev mail-capture tool |
| Frimerki | not on NuGet | none declared | Low, last push 2026-02-28 | AVOID: no license |
| Rnwood.LumiSoft.Net | 1.0.2 (2024-05-04) | Old non-standard LumiSoft terms | No | AVOID: superseded, old license |
| MailKit | 5.1.1 (2026-12-16) | MIT | Yes, 209 commits/12 mo | USE: client and migration |
| MimeKit | 5.1.1 (2026-12-16) | MIT | Yes, 546 commits/12 mo | USE: MIME parsing |
| Microsoft.Playwright | 1.66.1 (2026-12-18) | MIT | Yes, 146 commits/12 mo | USE WITH CAVEATS: validate Session 0 |
| Microsoft.Data.Sqlite | 10.0.16 (2026-12-08) | MIT | Yes | USE |
| Microsoft.EntityFrameworkCore.Sqlite | 10.0.16 (2026-12-08) | MIT | Yes | DEFERRED: optional ORM |
| Microsoft.EntityFrameworkCore.Design | 10.0.16 (2026-12-08) | MIT | Yes | DEFERRED: only with EF Core |
| dbup-core / dbup-sqlite | 6.1.1 (2026-02-23) / 6.0.4 (2025-11-06) | MIT | Low, 2 commits/12 mo | DEFERRED: optional migration runner |
| System.CommandLine | 2.0.16 and 3.0.1 (2026-12-08) | MIT | Yes, 91 commits/12 mo | USE WITH CAVEATS: prefer 2.0.16 |
| Spectre.Console / Spectre.Console.Cli | 0.57.2 (2026-07-02 / 2026-09-29) | MIT | Yes | OPTIONAL: still 0.x |
| CommandLineParser | 2.9.1 (2022-05-17) | MIT | No, 0 commits/12 mo | AVOID |
| Serilog | 4.4.2 (2026-12-04) | Apache-2.0 | Yes, 258 commits/12 mo | USE |
| Serilog.Extensions.Hosting | 10.0.0 (2025-11-28) or 11.0.1 (2026-12-04) | Apache-2.0 | Yes | USE 10.0.0 to stay on Extensions 10.x |
| Serilog.Settings.Configuration | 10.0.1 (2026-06-15) or 11.0.1 (2026-12-04) | Apache-2.0 | Yes | USE 10.0.1 to stay on Extensions 10.x |
| Serilog.Sinks.Console | 6.1.2 (2026-12-04) | Apache-2.0 | Yes | USE |
| Serilog.Sinks.File | 8.0.0 (2026-12-04) | Apache-2.0 | Yes | USE |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.16 (2026-12-08) | MIT | Yes | USE |
| Microsoft.Extensions.Hosting.Systemd | 10.0.16 (2026-12-08) | MIT | Yes | USE |
| System.Security.Cryptography.ProtectedData | 10.0.16 (2026-12-08) | MIT | Yes | USE on Windows only |
| Meziantou.Framework.Win32.CredentialManager | 3.0.14 (2026-11-29) | MIT | Yes | OPTIONAL: Windows Credential Manager |
| AdysTech.CredentialManager | 3.1.0 (2026-02-27) | MIT | Yes | ALTERNATIVE: Windows Credential Manager |
| CredentialManagement | 1.0.2 (2014-12-14) | CodePlex license URL | No | AVOID |
| xunit.v3 | 4.0.4 (2026-12-04) | Apache-2.0 | Yes | USE |
| xunit | 2.9.3 (2025-01-08) | Apache-2.0 | Yes | Alternative: xUnit v2 |
| NUnit | 5.0.0 (2026-09-27) | MIT | Yes | Alternative |
| MSTest | 4.5.3 (2026-11-11) | MIT | Yes | Alternative |
| Microsoft.Playwright.Xunit.v3 | 1.66.1 (2026-12-18) | MIT | Yes | USE with xunit.v3 |
| Microsoft.Playwright.MSTest.v4 | 1.66.1 (2026-12-18) | MIT | Yes | Alternative |
| Microsoft.Playwright.NUnit | 1.66.1 (2026-12-18) | MIT | Yes | Alternative |
| Microsoft.NET.Test.Sdk | 18.13.0 (2026-12-08) | MIT | Yes | USE |

OSV vulnerability queries for the exact recommended versions of MailKit, MimeKit, Microsoft.Data.Sqlite, Microsoft.Playwright, Serilog, System.CommandLine, Spectre.Console, SmtpServer, LumiSoft.Net.dll, and Microsoft.EntityFrameworkCore.Sqlite returned zero advisories on 2026-12-20 (VERIFIED).

## 3. Embedded mail protocol servers (highest priority)

### 3.1 The critical question, answered

**Does a permissively licensed (MIT/Apache/BSD), actively maintained, production-usable embedded IMAP server exist for modern .NET?**

**No, not in the sense of a boring, widely adopted library.** There is exactly one candidate that clears the license, target framework, and activity bars:

- **`LumiSoft.Net.dll` 10.8.0** (MIT, `net10.0`, 2026-12-17, owned by GitHub user `ivx675`, display name Ivar Lumi, who is the original LumiSoft author; 110 commits in the last 12 months; IMAP4rev2 server with STARTTLS, implicit TLS, SASL AUTH, IDLE, UIDPLUS, MOVE, NAMESPACE, QUOTA, ACL; POP3 and SMTP servers in the same package).

Why this is "yes, with heavy caveats" rather than a clean yes:

- Single maintainer (contributors API lists only `ivx675`), 3 stars, 0 forks on the current repository.
- No test project exists in the repository root (root contains `Examples`, `LegacyCode`, `Net`, solution, changelog, license, readme only).
- The IMAP server was rewritten from scratch for async/await in version 10.4.0 on 2026-10-28, roughly two months before this research. The POP3 and SMTP servers were rewritten in 10.3.0 (2026-10-08).
- It announces `IMAP4rev2` (RFC 9051) in its greeting and capability list rather than `IMAP4rev1`, and no `SORT`/`THREAD` or `ID` command handlers were found in `IMAP_Session.cs`.
- No interop test results against Thunderbird, Outlook, iOS Mail, or Outlook mobile are published.
- The legacy LumiSoft.Net license (still present in the `Rnwood.LumiSoft.Net` fork used by smtp4dev) was non-standard. The 2026 repository and the NuGet 10.x package are MIT (copyright 2026 Ivar Lumi). The relicense comes from the original author, which is plausible, but it was not independently confirmed beyond the repository `license.txt` and the NuGet license page.

If LumiSoft fails the interop spike, the alternatives are (a) implement IMAP in-house (section 4), (b) use the older `Rnwood.LumiSoft.Net` code (old license, frozen 2024), or (c) buy a commercial component. There is no other permissive, active, embedded IMAP server for .NET that I could find.

### 3.2 Candidate matrix

Legend: "claimed" means the vendor or README says so but I did not verify the code path. "Not found" means no such package or repository exists that I could locate.

| Candidate | Package id | Latest stable (date) | License | TFM | IMAP | POP3 | SMTP | TLS / STARTTLS | AUTH | IDLE | UIDPLUS | Activity (12 mo) | Windows + Linux x64 | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| LumiSoft.Net (Ivar Lumi, ivx675) | LumiSoft.Net.dll | 10.8.0 (2026-12-17) | MIT | net10.0 | Server, rev2 | Server | Server | Implicit + STARTTLS | LOGIN, SASL PLAIN/LOGIN/CRAM-MD5/DIGEST-MD5/OAUTHBEARER (session code also has SCRAM-SHA-256, EXTERNAL) | Yes | Yes | 110 commits, last release 3 days before research | Managed sockets, cross-platform | USE WITH CAVEATS |
| SmtpServer (cosullivan) | SmtpServer | 11.1.0 (2025-11-17) | MIT | netstandard2.1 | No | No | Server | Implicit + STARTTLS | AUTH PLAIN, LOGIN | n/a | n/a | 0 commits, last commit 2025-11-17 | Cross-platform | USE WITH CAVEATS (SMTP) |
| Nager.SmtpServerCore | Nager.SmtpServerCore | 12.2.0 (2026-06-19) | MIT | net10.0, netstandard2.1 | No | No | Server (fork of SmtpServer) | Same as SmtpServer | Same | n/a | n/a | Last push 2026-10-27, 4 stars | Cross-platform | FALLBACK (SMTP) |
| Lakerfield.Pop3Server | Lakerfield.Pop3Server | No stable version resolvable | MIT | not resolved | No | Server | No | STLS | USER/PASS | n/a | n/a | 0 commits, last push 2025-05-22 | .NET | AVOID |
| Hermex | Hermex | 2.3.0 (2026-11-21) | Apache-2.0 | net10.0, net11.0 | Subset, hand-rolled | No | Server | STARTTLS + implicit (SMTP documented) | SMTP AUTH | No | No | Active, 0 stars, created 2026-05-24 | Cross-platform | AVOID (production) |
| Frimerki | not published | n/a | None declared | net10.0 source | Claimed | Claimed | Claimed | Unverified | Unverified | Unverified | Unverified | 5 commits, last push 2026-02-28 | Source only | AVOID (no license) |
| Rnwood.LumiSoft.Net | Rnwood.LumiSoft.Net | 1.0.2 (2024-05-04) | Old LumiSoft terms | netstandard2.0 | Old LumiSoft code | Old code | Old code | Yes | Yes | Unverified | Unverified | Frozen 2024 | Cross-platform | AVOID |
| lsMailServer | not a library | n/a | MIT | net10.0 app | App | App | App | Yes | Yes | Unverified | Unverified | Active, 0 stars, beta, created 2026-11-16 | Docker/app | Reference only |
| TauCode.MailServer | TauCode.MailServer | 2.0.1 (2024-10-29) | Apache-2.0 | net8.0 | Unverified | Unverified | Unverified | Unverified | Unverified | Unverified | Unverified | Last push 2024-10-29, 0 stars | .NET | AVOID |
| AspNetCore.MailPost | AspNetCore.MailPost | 3.0.5.26 (2020-07-31) | Apache-2.0 | netstandard2.1 | Claimed | Claimed | Claimed | Unverified | Unverified | Unverified | Unverified | None since 2020 | .NET | AVOID |
| MailKit | MailKit | 5.1.1 (2026-12-16) | MIT | net10.0 | Client only | Client only | Client only | Client | Client | Client | Client | 209 commits | Cross-platform | Not a server |
| S22.Imap | S22.Imap | 3.6.0 | MIT | legacy | Client only, archived 2022 | n/a | n/a | Client | Client | Client | Client | Archived | .NET Framework | Not a server |
| OpenPop.NET | OpenPop.NET | 2.0.6.1120 (2015-11-21) | Unlicense | legacy | No | Client only | No | Client | Client | n/a | n/a | None | .NET Framework | Not a server |
| Mail.dll (Limilabs) | Mail.dll | 3.0.26318.1200 (2026-11-14) | Commercial | net10.0 | Client only | Client only | Client only | Client | Client | Client | Client | Active | Cross-platform | Not a server |
| CleverComponents InetSuite | CleverComponents.InetSuite | 10.2.950 | Commercial | .NET | Advertised client and server | Advertised | Advertised | Unverified | Unverified | Unverified | Unverified | Active | .NET | Commercial option, not evaluated |
| nsoftware IPWorks | nsoftware.IPWorks | 26.0.9832 | Commercial | .NET | Mail components advertised | Advertised | Advertised | Unverified | Unverified | Unverified | Unverified | Active | .NET | Commercial option, not evaluated |

### 3.3 Per-candidate detail

#### LumiSoft.Net.dll 10.8.0 (ivx675 / Ivar Lumi) - USE WITH CAVEATS

Verified facts:

- NuGet: `LumiSoft.Net.dll` 10.8.0, published 2026-12-17, MIT (license page shows the MIT text, copyright 2026 Ivar Lumi), `lib/net10.0` only, package is 0.6 MB and ships `LumiSoft.Net.dll`, `LumiSoft.Net.xml`, `readme.md`, `changelog.md`, `license.txt`. Total package downloads across all history: 538,951. Package owner: `ivx675`. Authors field: `LumiSoft`. Not marked "verified" on NuGet.
- Version timeline (NuGet): 4.5.x from 2015 to 2022, 7.0.0 (2022-11-24), then 10.0.0 (2026-01-15), 10.4.0 (2026-10-28), 10.5.0, 10.6.0, 10.7.0, 10.8.0 (2026-12-17).
- Repository `ivx675/LumiSoft.Net`: 3 stars, 0 forks, MIT, 110 commits since 2025-12-20, 0 open issues, single contributor (`ivx675`, display name "Ivar Lumi").
- Changelog: 10.3.0 (2026-10-08) rewrote SMTP and POP3 servers for async/await; 10.4.0 (2026-10-28) rewrote the IMAP server for async/await; 10.5.0 (2026-11-10) rewrote MIME parsing; 10.6.0 added SMTPUTF8 and DKIM; 10.7.0 reworked dot-stuffing.
- IMAP server source (`Net/IMAP/Server/IMAP_Session.cs`, VERIFIED by reading the raw file):
  - Default capabilities: `IMAP4rev2`, `NAMESPACE`, `QUOTA`, `ACL`, `IDLE`, `ENABLE`, `UTF8=ACCEPT`, `SASL-IR`, `UIDPLUS`. Example greeting in the code: `* OK IMAP4rev2 server ready`.
  - Command dispatch includes: `APPEND`, `AUTHENTICATE`, `CAPABILITY`, `CHECK`, `CLOSE`, `COPY`, `CREATE`, `DELETE`, `DELETEACL`, `ENABLE`, `EXAMINE`, `EXPUNGE`, `FETCH`, `GETACL`, `GETQUOTA`, `GETQUOTAROOT`, `IDLE`, `LIST`, `LISTRIGHTS`, `LOGIN`, `LOGOUT`, `LSUB`, `MOVE`, `MYRIGHTS`, `NAMESPACE`, `NOOP`, `RENAME`, `SEARCH`, `SELECT`, `SETACL`, `STARTTLS`, `STATUS`, `STORE`, `SUBSCRIBE`, `UID`, `UNSUBSCRIBE`.
  - No `SORT` or `THREAD` handlers; no `ID` (RFC 2971) handler found.
  - UIDVALIDITY and UID handling present (21 mentions of UIDVALIDITY in the session code, UIDPLUS enabled, APPEND/COPY UID response codes exist in the response model).
  - LOGIN and AUTHENTICATE are supported; password redaction in logs for LOGIN and AUTHENTICATE.
- TLS: the example in `Examples/IMAP Server Console.cs` listens on port 143 with `TCP_ServerTlsMode.Explicit` (STARTTLS) and port 993 with `TCP_ServerTlsMode.Implicit`.
- README feature list: IMAP server with `IMAP4rev2, STARTTLS, AUTH OAUTHBEARER/PLAIN/LOGIN/CRAM-MD5/DIGEST-MD5, NAMESPACE, QUOTA, ACL, IDLE, ENABLE, UTF8=ACCEPT, SASL-IR, UIDPLUS`; POP3 server with `STLS, SASL OAUTHBEARER/PLAIN/LOGIN/CRAM-MD5/DIGEST-MD5, TOP, USER, UIDL`; SMTP server with `STARTTLS, AUTH OAUTHBEARER/PLAIN/LOGIN/CRAM-MD5/DIGEST-MD5, SMTPUTF8, SIZE, DSN, CHUNKING, 8BITMIME, ENHANCEDSTATUSCODES`.
- The author's own reference application `ivx675/lsMailServer` (MIT, 0 stars, beta, created 2026-11-16, 29 commits in 12 months) is a full SMTP/POP3/IMAP server built on this library, which is evidence the library is exercised end to end by its author, but not by third parties.

Caveats and risks:

- Bus factor is 1. The code is MIT, so MailBridge can fork and maintain it if needed, but that is a real cost.
- The rewritten IMAP server is about 8 weeks old at the time of research. Expect edge-case bugs in less-traveled commands (`SEARCH` variants, `BODYSTRUCTURE` on odd MIME, `MOVE`, `UID EXPUNGE`, `ENABLE UTF8=ACCEPT`).
- Announcing `IMAP4rev2` instead of `IMAP4rev1` may confuse older or strict clients. RFC 9051 obsoletes RFC 3501, and rev2 is largely backward compatible, but this needs client testing (INFERRED risk, not verified against clients).
- No `SORT`/`THREAD`: Thunderbird degrades gracefully without them, but Outlook desktop and some clients may fall back to client-side sorting or slower paths (INFERRED).
- The old LumiSoft.Net license was not MIT. Use only 10.x (MIT) and do not copy code from `Rnwood.LumiSoft.Net` or the 4.x/7.x packages.
- The repository has no automated tests. MailBridge must bring its own protocol conformance tests.

#### SmtpServer 11.1.0 (cosullivan) - USE WITH CAVEATS for SMTP submission

Verified facts:

- NuGet: `SmtpServer` 11.1.0, published 2025-11-17, MIT (repo `LICENSE`), `lib/netstandard2.1`, package is 0.08 MB, 87 versions, 2,713,568 downloads.
- Repository `cosullivan/SmtpServer`: 830 stars, 191 forks, 37 open issues, MIT. Last commit on master: 2025-11-17. Commits since 2025-12-20: 0. Contributors: cosullivan (216), tinohager (28), and a handful of one-off contributors.
- README ESMTP extensions: STARTTLS, SIZE, PIPELINING, 8BITMIME, SMTPUTF8, AUTH PLAIN LOGIN. Endpoints support implicit TLS (`Port(9025, true)`), `AllowUnsecureAuthentication(false)`, and a certificate or `ICertificateFactory`. Hooks: `IMessageStore`, `IMailboxFilter`, `IUserAuthenticator`. The sample uses MimeKit to parse `SaveAsync` buffers.
- Changelog 11.1.0: max message size option, custom greeting, long-line protection. 11.0.0: session timeout, SslProtocol support.
- No IMAP or POP3 code in the repository.

Caveats:

- No commits or releases in the last 12 months. It is feature-complete rather than abandoned (37 open issues), but security fixes are not arriving.
- `Nager.SmtpServerCore` 12.2.0 (2026-06-19, MIT, net10.0, last push 2026-10-27, 4 stars) is a maintained fork of this code if the quiet state becomes a problem (VERIFIED package metadata, fork relationship stated in the NuGet description).

#### Lakerfield.Pop3Server - AVOID

- Repository `Lakerfield/Pop3Server`: 5 stars, MIT, created 2024-07-18, last push 2025-05-22, 0 commits in the last 12 months, 6 open issues.
- README: "This project is in its early stages and is a proof of concept for a POP3 server", "Not recommended (yet) for internet-facing deployment", and a roadmap item to merge upstream SmtpServer changes is still unchecked.
- Implements CAPA, USER, PASS, DELE, LIST, NOOP, PROXY, RETR, RSET, STAT, STLS, TOP, UIDL, QUIT.
- NuGet registration for `Lakerfield.Pop3Server` returned a single entry with no stable version, so it is not usable as a pinned stable dependency.

#### Hermex 2.3.0 - AVOID for production

- NuGet `Hermex` 2.3.0 (2026-11-21), Apache-2.0, `net10.0` and `net11.0`, depends on `Microsoft.Data.Sqlite` 10.0.15+.
- Repository `Nertti-Technologies/hermex`: 0 stars, created 2026-05-24, last push 2026-12-13, 9 open issues.
- README describes a development mail-capture tool: in-process SMTP + IMAP with a Razor Pages dashboard and SQLite store. The IMAP server is hand-rolled and covers `LOGIN`, `LIST`, `SELECT`/`EXAMINE`, `FETCH`/`UID FETCH`, `SEARCH`, `STORE`, `EXPUNGE` with `ENVELOPE` and `BODYSTRUCTURE`. No `IDLE`, no `STARTTLS`/TLS for IMAP is documented (TLS is documented for SMTP), no UIDPLUS. It is designed to hold captured test mail, not to serve real mailboxes.

#### Frimerki - AVOID (no license)

- Repository `Hafthor/Frimerki`: 3 stars, created 2025-08-02, last push 2026-02-28, 5 commits in the last 12 months. GitHub reports `license: null` and the tree contains no LICENSE file.
- It is a full .NET 10 mail server application (`src/Frimerki.Protocols/Imap`, `Pop3`, `Smtp`), not a library. Without a license it cannot be legally reused.

#### Rnwood.LumiSoft.Net 1.0.2 and smtp4dev - AVOID as a dependency

- `Rnwood.LumiSoft.Net` 1.0.2 (2024-05-04), netstandard2.0, contains the old LumiSoft IMAP server code used by smtp4dev.
- The fork's `license.txt` (in `rnwood/smtp4dev`, path `imapserver/New.LumiSoft.Net/license.txt`) is the old LumiSoft custom license: binaries may be redistributed freely, but "It's allowed to compile source code parts to your application, but then you may not rename class names and namespaces." That is not an OSI license and conflicts with the MIT terms of the current 10.x package. Do not mix them.
- smtp4dev itself (BSD-3-Clause, 4053 stars, 140 commits in 12 months) is a useful reference for how to wire a LumiSoft-derived IMAP server into an app, but it is an application, not a library.

#### lsMailServer - reference only

- `ivx675/lsMailServer`: MIT, created 2026-11-16, 0 stars, 29 commits in 12 months, self-described beta, Docker image published. Useful as a worked example of LumiSoft.Net server usage (sessions, storage, relay).

#### TauCode.MailServer and AspNetCore.MailPost - AVOID

- `TauCode.MailServer` 2.0.1 (2024-10-29), Apache-2.0, net8.0, repo 0 stars, last push 2024-10-29. No documentation of protocol coverage found.
- `AspNetCore.MailPost` 3.0.5.26 (2020-07-31), Apache-2.0, netstandard2.1, no releases since 2020, project URL `amhx.org` not verified. No documentation of protocol coverage found.

#### McNNTP - not an IMAP server

- Repository `seanmcelroy/McNNTP`: 25 stars, MIT, 7 commits in the last 12 months, last push 2026-11-09. Its GitHub description mentions "NNTP RFC 3977 and IMAP RFC 3501", but the repository tree contains only NNTP server and client code (`McNNTP.Core/Server/NNTP`), SQLite storage, and tests. No IMAP implementation exists in the tree. It is an NNTP server and is not usable for MailBridge.

#### Candidates that could not be found

- `GreenSocks.IMAP` (or any "GreenSocks" mail package): no results on NuGet search (`greensocks`, `greensock`) and no relevant repository on GitHub. Treat as a misremembered name. **Not found.**
- `jstedfast/ImapServer`: GitHub API returns 404. The MailKit author has no public ImapServer repository. **Does not exist.**
- "Indigo / MailServer by Venego": GitHub user `venego` exists but has no public repositories; `Venego/MailServer` and `venego/Indigo` return 404. **Not found.**
- `SharpCredentialManager`: NuGet registration returns 404. **Not found.**
- `S22.Imap` / `S22.Pop3` / `OpenPop.NET` / `Pop3` (rfinochi): all client libraries. `smiley22/S22.Imap` is archived (last push 2022-07-08). `OpenPop.NET` last release 2015-11-21. Not usable as servers.

#### Commercial options (not evaluated in depth)

- `Mail.dll` (Limilabs) 3.0.26318.1200 (2026-11-14): verified as client only (IMAP/POP3/SMTP client and MIME), not a server.
- `CleverComponents.InetSuite` 10.2.950: NuGet description advertises client and server components for HTTP, FTP, SMTP, POP3, IMAP and more. Commercial license. IMAP server feature completeness not verified.
- `nsoftware.IPWorks` 26.0.9832: commercial suite of internet protocol components including mail protocols. Specific IMAP server component not verified.
- `Aspose.Email` 26.11.0: client and file format library, not a server (description mentions IMAP, SMTP, POP3 client usage). Not a server.

### 3.4 Verdict for the protocol server layer

| Protocol | Recommendation | Fallback |
| --- | --- | --- |
| IMAP4rev1/rev2 | `LumiSoft.Net.dll` 10.8.0, after a client interop spike | Implement in-house (section 4) or fork LumiSoft |
| POP3 | `LumiSoft.Net.dll` 10.8.0 (same package) | Implement in-house: POP3 is small |
| SMTP submission | `SmtpServer` 11.1.0 | `LumiSoft.Net.dll` SMTP server, or `Nager.SmtpServerCore` 12.2.0 |

Using LumiSoft for all three protocols is also defensible (one dependency, one server stack, one maintainer to watch). The case for `SmtpServer` on port 587 is its much larger adoption (2.7M downloads, 830 stars) and purpose-built ESMTP coverage.

## 4. Server-side protocol implementation alternatives

This section is an engineering assessment (INFERRED and ESTIMATE unless stated). RFC titles and numbers were verified at `rfc-editor.org`.

### 4.1 Relevant RFCs (VERIFIED)

| RFC | Title | Role |
| --- | --- | --- |
| RFC 3501 | Internet Message Access Protocol - Version 4rev1 (March 2003) | Baseline IMAP |
| RFC 9051 | Internet Message Access Protocol - Version 4rev2 (August 2021, obsoletes 3501) | Current IMAP |
| RFC 1939 | Post Office Protocol - Version 3 (May 1996, STD 53) | POP3 |
| RFC 5321 | Simple Mail Transfer Protocol (October 2008) | SMTP |
| RFC 5322 | Internet Message Format (October 2008) | Message format |
| RFC 6409 | Message Submission for Mail (November 2011, STD 72) | Submission on port 587 |
| RFC 2034 | SMTP Service Extension for Returning Enhanced Error Codes (October 1996) | EHLO responses |
| RFC 2177 | IMAP4 IDLE command (June 1997) | Push notification |
| RFC 4315 | IMAP UIDPLUS extension (December 2005) | APPENDUID, COPYUID |
| RFC 2342 | IMAP4 Namespace (May 1998) | NAMESPACE |
| RFC 5161 | The IMAP ENABLE Extension (March 2008) | ENABLE |
| RFC 4959 | IMAP Extension for SASL Initial Client Response (September 2007) | SASL-IR |
| RFC 6851 | IMAP MOVE Extension (January 2013) | MOVE |
| RFC 2971 | IMAP4 ID extension (October 2000) | ID |
| RFC 6154 | IMAP LIST Extension for Special-Use Mailboxes (March 2011) | Sent/Drafts/Trash flags |
| RFC 5256 | Internet Message Access Protocol - SORT and THREAD Extensions (June 2008) | Optional sorting |

### 4.2 Subset needed for real client compatibility (INFERRED)

- **Core state machine**: not authenticated, authenticated, selected. Commands: `CAPABILITY`, `NOOP`, `LOGOUT`, `LOGIN`, `AUTHENTICATE PLAIN`, `STARTTLS`, `LIST`, `LSUB`, `STATUS`, `SELECT`, `EXAMINE`, `CREATE`, `DELETE`, `RENAME`, `SUBSCRIBE`, `UNSUBSCRIBE`, `APPEND`, `FETCH`, `STORE`, `SEARCH`, `COPY`, `EXPUNGE`, `UID` variants of `FETCH`/`STORE`/`SEARCH`/`COPY`/`EXPUNGE`, `CLOSE`, `CHECK`, `IDLE`, `NAMESPACE`, `ID`.
- **FETCH items clients actually ask for**: `UID`, `FLAGS`, `INTERNALDATE`, `RFC822.SIZE`, `ENVELOPE`, `BODYSTRUCTURE`/`BODY`, `BODY.PEEK[]`, `BODY.PEEK[HEADER]`, `BODY.PEEK[HEADER.FIELDS (...)]`, `BODY.PEEK[TEXT]`, `BODY.PEEK[<part>]`, `RFC822`, `RFC822.HEADER`, `RFC822.TEXT`.
- **SEARCH keys**: `ALL`, `ANSWERED`, `DELETED`, `DRAFT`, `FLAGGED`, `NEW`, `OLD`, `RECENT`, `SEEN`, `UNANSWERED`, `UNDELETED`, `UNDRAFT`, `UNFLAGGED`, `UNSEEN`, `FROM`, `TO`, `CC`, `BCC`, `SUBJECT`, `BODY`, `TEXT`, `HEADER`, `BEFORE`, `ON`, `SINCE`, `SENTBEFORE`, `SENTON`, `SENTSINCE`, `LARGER`, `SMALLER`, `UID`, `KEYWORD`, `UNKEYWORD`, `NOT`, `OR`, sequence sets, `CHARSET`.
- **Extensions that meaningfully improve client behavior**: `IDLE` (RFC 2177), `UIDPLUS` (RFC 4315), `MOVE` (RFC 6851), `NAMESPACE` (RFC 2342), `SPECIAL-USE` (RFC 6154), `SASL-IR` (RFC 4959), `ENABLE` (RFC 5161), `LITERAL+` (RFC 2088), `UNSELECT` (RFC 3691). `SORT`/`THREAD` (RFC 5256) are optional and clients fall back without them.
- **Client expectations (INFERRED from common client behavior, not tested here)**: Thunderbird relies on `IDLE`, `UIDPLUS`, `SPECIAL-USE`, `NAMESPACE`, and sends `ID`; Outlook desktop sends `ID` and uses `LITERAL+`, `UIDPLUS`, and often `SPECIAL-USE`; iOS Mail uses `IDLE`, `MOVE`, `UIDPLUS`, and may request `CONDSTORE`/`QRESYNC`; Outlook mobile is conservative and works with baseline rev1 plus `IDLE`.

### 4.3 Effort estimate (ESTIMATE)

One experienced .NET developer, building on MimeKit for message parsing and ENVELOPE/BODYSTRUCTURE generation:

| Scope | Estimate | Notes |
| --- | --- | --- |
| SMTP submission server (ESMTP, STARTTLS, AUTH PLAIN/LOGIN, SIZE, 8BITMIME, PIPELINING, dot-unstuffing) | 1 to 3 weeks | Well-understood, limited command surface |
| POP3 server (RFC 1939 + STLS + CAPA + TOP + UIDL) | 1 to 2 weeks | Small protocol; the hard part is mailbox locking and deletion semantics |
| IMAP4rev1 subset that satisfies Thunderbird, Outlook desktop, iOS Mail, Outlook mobile | 6 to 12 weeks to first credible interop, plus 3 to 6 months of bug fixing | This is the schedule risk |
| Ongoing maintenance after launch | 10 to 20 percent of one developer | Client quirks and security fixes |

### 4.4 Specific hard parts of IMAP (INFERRED)

- **Literals**: `{n}` synchronizing literals, `{n+}` non-synchronizing literals (`LITERAL+`), `~{n}` literal8, and literals inside command arguments and APPEND. The parser must be a streaming tokenizer, not line-based.
- **FETCH grammar**: nested item lists (`BODY.PEEK[HEADER.FIELDS (From To Subject)]`), partial ranges (`BODY[]<0.2048>`), and responses that must be byte-exact with the right literal length.
- **Untagged responses**: `* n EXISTS`, `* n RECENT`, `* n EXPUNGE`, `* n FETCH`, `* OK [UIDVALIDITY n]`, `* OK [UIDNEXT n]`, `* FLAGS (...)`, `* OK [PERMANENTFLAGS (...)]`, capability changes after STARTTLS and AUTHENTICATE. They can arrive at any time, including during IDLE.
- **Sequence numbers vs UIDs**: every command that takes a sequence set can be prefixed by `UID`. EXPUNGE renumbers sequence numbers mid-session. UIDVALIDITY must stay stable for the life of a mailbox or clients will resync or discard caches.
- **IDLE**: must deliver unsolicited EXISTS/EXPUNGE/FETCH to the idle client when another session or the sync worker changes the mailbox, then accept `DONE` and return a tagged OK. Also needs a server-side keepalive or a timed `* OK`/BYE policy.
- **Pipelining**: clients send several commands without waiting; responses must be processed in order while a long FETCH streams.
- **BODYSTRUCTURE/ENVELOPE**: generated from MIME, must handle multipart, message/rfc822, malformed headers, and RFC 2047 encoded words; errors here cause client display bugs or sync loops.
- **APPEND**: multi-message APPEND, flags and internal date, literal size limits, quota/over-quota responses, and `APPENDUID` when UIDPLUS is advertised.
- **STARTTLS**: must reset all state, discard pre-TLS capabilities, and reject credentials sent before TLS if configured.
- **Mailbox hierarchy**: delimiter choice (`/` or `.`), `LIST "" "*"` and `LIST "" "%"` semantics, `\Noselect` and `\HasChildren`, subscribed vs existing mailboxes (`LSUB`), and case sensitivity (INBOX is case-insensitive).
- **SEARCH**: date comparisons are date-only in the mailbox timezone, header matching is substring and case-insensitive, `CHARSET` handling, and `ESEARCH` is optional.
- **Robustness**: line length limits, slowloris timeouts, max literal size, per-user connection limits, and TLS certificate reload.

Given the LumiSoft option, writing IMAP in-house is only worth it if the interop spike fails or the maintainer wants to own the protocol outright. POP3 in-house is reasonable either way.

## 5. Microsoft.Playwright for .NET

Verified facts:

- NuGet `Microsoft.Playwright` 1.66.1, published 2026-12-18, MIT, `lib/netstandard2.0`, 111 versions, 87,426,399 downloads. Repository `microsoft/playwright-dotnet`: 3,040 stars, MIT, 15 open issues, 146 commits in the last 12 months, last push 2026-12-18.
- Package contents (downloaded `.nupkg`, 231.27 MB, 144 entries): bundles the Node.js runtime for `win32_x64`, `linux-x64`, `linux-arm64`, `darwin-x64`, `darwin-arm64` and the Playwright driver under `.playwright/`, plus `build/playwright.ps1` and `build/Microsoft.Playwright.targets`. **Browsers are not in the package.**
- Browser install: `pwsh bin/Debug/netX/playwright.ps1 install`, or from code `Microsoft.Playwright.Program.Main(new[] {"install"})`. `install-deps` or `install --with-deps` installs Linux OS libraries. `--only-shell` installs only the Chromium headless shell; `--no-shell` installs full Chromium for the new headless mode.
- Browser location: `%USERPROFILE%\AppData\Local\ms-playwright` on Windows, `~/.cache/ms-playwright` on Linux. Override with `PLAYWRIGHT_BROWSERS_PATH` (both install and runtime must see the same value). `PLAYWRIGHT_DOWNLOAD_HOST` changes the download origin from Microsoft's CDN.
- System requirements (docs): Windows 11+, Windows Server 2019+ or WSL; Debian 12/13; Ubuntu 22.04/24.04/26.04 (x86-64 or arm64).
- Isolated profiles: `BrowserType.LaunchPersistentContextAsync(userDataDir, options)` returns a persistent context backed by `userDataDir` (cookies, local storage). Docs warn that browsers do not allow multiple instances on the same user data directory, and that as of Chrome 136 the default Chrome profile directory cannot be used by automation; use a dedicated directory per account.
- Headless is the default for `LaunchPersistentContextAsync` (`Headless` defaults to true).
- Licensing: Microsoft.Playwright is MIT. Chromium is open source. Browsers are downloaded from Microsoft's CDN (or a host you configure). The package includes third-party notices.

Known issues and caveats:

- **Windows Service (Session 0)**: Playwright docs do not state whether Chromium headless is supported under a Windows Service. Issue `microsoft/playwright#41339` (2026-06-17, closed as not planned on 2026-10-31) reports that Microsoft Edge ARM64 in headless mode exits immediately when an Azure DevOps agent runs as a Windows service, and works when run interactively; the reporter attributes it to the new headless mode and Session 0. That is ARM64 Edge, not bundled Chromium on x64, so it is not conclusive, but it is the closest public evidence. **Treat "Playwright under a Windows Service" as unverified until a spike passes.**
- **Profile and content root under a service**: a Windows Service runs with `C:\Windows\System32` as current directory (Microsoft docs for Windows Service hosting). Under LocalSystem, `%USERPROFILE%` is the system profile, so the default browser cache path is not where an operator would expect. Set `PLAYWRIGHT_BROWSERS_PATH` to an absolute machine path and pass absolute `userDataDir` paths (INFERRED from the docs above).
- **Linux headless**: headless Chromium without a desktop session is the standard CI and Docker case (Playwright publishes official Docker images and documents `install --with-deps`). The deployment cost is installing OS libraries as root at install time, and placing browsers in a shared path readable by the service user.
- **Webmail automation fragility**: the browser drives a third-party webmail UI. Selector drift, session expiry, MFA prompts, and bot challenges are operational risks independent of Playwright's quality (INFERRED).
- Reported issues around `launchPersistentContext` include relative `userDataDir` paths being resolved against the browser executable (`microsoft/playwright#34700`) and session cookies not persisting as documented (`microsoft/playwright#36139`). Use absolute paths and verify cookie persistence in the spike.

Verdict: **USE WITH CAVEATS**. Add a one-day spike that launches headless Chromium from a Windows Service (dedicated service account) on Windows x64 and from a systemd unit on Linux x64, logs in to the target webmail with a persistent profile, and restarts the service to confirm the profile survives.

## 6. MimeKit and MailKit

Verified facts:

- `MimeKit` 5.1.1 (2026-12-16, MIT) and `MailKit` 5.1.1 (2026-12-16, MIT). Both target `net10.0`, `net8.0`, `netstandard2.0`, `netstandard2.1`, `net462`, `net47`, `net48`.
- Repositories: `jstedfast/MimeKit` 2,019 stars, 10 open issues, 546 commits in 12 months, MIT. `jstedfast/MailKit` 6,885 stars, 7 open issues, 209 commits in 12 months, MIT.
- Dependency change in 5.x: `MailKit` 5.1.1 depends on `MimeKit.Core` 5.1.1 (not the full `MimeKit`). `MimeKit` 5.1.1 depends on `MimeKit.Core` 5.1.1 and `MimeKit.Cryptography` 5.1.1. Reference `MimeKit` explicitly if S/MIME or PGP APIs are needed; `MimeMessage` and the parser are in `MimeKit.Core`.
- MailKit 5.1.1 release notes: security fixes in HTTPS proxy SNI/certificate validation, SCRAM iteration cap, and SMTP disconnect on canceled authentication. MimeKit 5.1.1 updated `System.Security.Cryptography.Pkcs` to 10.0.16 for CVE-2026-128145 (DoS in JSON/CBOR validation).
- FAQ: "MimeKit and MailKit are both completely free and open source. They are both covered under the MIT license."
- **No server-side IMAP/POP3/SMTP**: the README describes MailKit as a "mail-client library". The `MailKit/Net` folder contains only `Imap`, `Pop3`, `Smtp`, `Proxy` and shared networking code; there are no server namespaces or server types. Do not assume MailKit can host a server.
- Client features relevant to destination migration (VERIFIED from docs and source):
  - `IMailFolder.AppendAsync(IAppendRequest, CancellationToken)` returning `UniqueId?`; `AppendRequest` accepts a `MimeMessage`, `MessageFlags`, keywords, and internal date.
  - UIDPLUS (RFC 4315) support, including `APPENDUID` and `COPYUID` handling.
  - `LIST`/`LSUB` via folder APIs (`GetFoldersAsync`, `GetSubfoldersAsync`, `ImapFolder` tree, `FolderNamespace` for `NAMESPACE`).
  - `UID SEARCH` via `SearchAsync`/`Search` with `SearchQuery` and `SearchOptions`; `UID FETCH` via `FetchAsync`.
  - `IDLE` via `CreateIdleSession()` and `ReadChangesAsync`, falling back to `NOOP` polling when the server lacks IDLE.
  - `MoveToAsync`, `CopyToAsync`, flag and keyword updates, `ExpungeAsync`.

Verdict: **USE** for both. They are the de facto standard, MIT, very actively maintained, and already on `net10.0`. Bus factor is one primary author (Jeffrey Stedfast), mitigated by MIT licensing and huge adoption (MailKit 315M downloads).

## 7. Other dependency categories

### 7.1 SQLite access

Verified facts:

- `Microsoft.Data.Sqlite` 10.0.16 (2026-12-08, MIT) is the latest 10.x; 11.0.1 (2026-12-08, MIT) is the latest overall for .NET 11. Use 10.0.16 on `net10.0`.
- `Microsoft.EntityFrameworkCore.Sqlite` 10.0.16 and `Microsoft.EntityFrameworkCore.Design` 10.0.16 (2026-12-08, MIT, `net10.0`).
- Microsoft docs ("Async limitations"): SQLite has no asynchronous I/O; async ADO.NET methods in Microsoft.Data.Sqlite execute synchronously. The docs recommend write-ahead logging via `PRAGMA journal_mode = 'wal'`, and note that WAL is enabled by default on databases created by EF Core.
- EF Core SQLite limitations: no schemas, no sequences, no database-generated concurrency tokens; `DateTimeOffset`, `TimeSpan`, and `ulong` are not natively supported for comparison/ordering; migrations use table rebuilds for `AlterColumn`, `DropColumn`, foreign key and constraint changes; idempotent migration scripts cannot be generated; EF 9+ uses a `__EFMigrationsLock` table that can stay locked after a crash.
- Migration tools: `dbup-core` 6.1.1 (2026-02-23, MIT) and `dbup-sqlite` 6.0.4 (2025-11-06, MIT; depends on `Microsoft.Data.Sqlite.Core` 9.0.10+ and `dbup-core` 6.0.15+). DbUp repository: 2,637 stars, 80 open issues, 2 commits in the last 12 months, last push 2026-02-23.

Assessment (INFERRED):

- For a background sync workload with a handful of tables (accounts, folders, message metadata, sync state, UID map) and raw `.ML` files on disk, `Microsoft.Data.Sqlite` with hand-written SQL is the simplest fit: no change tracker, explicit transactions, no ORM surprises, and `PRAGMA` control at connection open (`journal_mode=WAL`, `busy_timeout`, `foreign_keys=ON`, `synchronous=NORMAL`). ADR-0003 later refined the `synchronous` setting: it is `NORMAL` for bulk metadata and `FULL` for the queue, cursor and UID allocation writes, because those are the ones that must survive a power loss.
- EF Core adds LINQ, change tracking, and migrations, at the cost of generated SQL and the migration limits above. It is a reasonable choice if the team prefers it; the SQLite provider is actively maintained on the same 10.0.x train.
- Pick one owner of schema changes. Do not mix EF Core migrations and DbUp on the same database.
- Migration strategy options: (a) EF Core migrations if using EF Core, (b) DbUp if you want versioned SQL scripts, (c) a small custom runner (`schema_version` table plus embedded SQL scripts applied in a transaction) which is about 100 lines and has no extra dependency.
- WAL caveats: WAL works on local disks; it requires shared memory and does not work reliably on network filesystems (SQLite docs). MailBridge's data directory must be local. Enable `busy_timeout` to avoid `SQLITE_BUSY` between the sync worker and protocol server connections.

Verdict: **USE** `Microsoft.Data.Sqlite` 10.0.16. **DEFERRED**: EF Core SQLite 10.0.16 (optional), DbUp (optional; low activity).

### 7.2 Blazor (dashboard)

Verified facts (Microsoft Learn, .NET 10 versions of the pages):

- In .NET 8 and later, Blazor apps are "Blazor Web Apps" and are described by render mode: Static Server, Interactive Server, Interactive WebAssembly, Interactive Auto. "Interactive Server" is the Blazor Server hosting model (components run on the server over a SignalR circuit). The default render mode is Static; interactivity is enabled with `AddInteractiveServerComponents()` and `AddInteractiveServerRenderMode()`, and applied with `@rendermode InteractiveServer` or globally via `-ai|--all-interactive` (CLI) / "Interactivity location: Global" (VS).
- Prerendering is on by default for interactive render modes.
- The old "Blazor Server" template name is gone in .NET 8+; the template is "Blazor Web App".

Assessment (INFERRED):

- A locally hosted admin dashboard is the ideal case for Interactive Server: one server process, full .NET API access, no WebAssembly payload, no separate API layer, and the dashboard can talk directly to the same services the worker uses.
- Host the dashboard in the same ASP.NET Core / Generic Host process as the protocol servers and sync workers. `WebApplication.CreateBuilder` is a Generic Host; protocol servers and Playwright workers are registered with `AddHostedService`. Bind Kestrel to `localhost` by default.
- Share services with the CLI by putting registrations in a class library (for example `MailBridge.Core` with an `AddMailBridge(this IServiceCollection, IConfiguration)` extension) and calling it from both the web host and the CLI host. The CLI must not start the protocol listeners or the dashboard (INFERRED design guidance).
- Use `AddWindowsService()` (package `Microsoft.Extensions.Hosting.WindowsServices` 10.0.16) for Windows and `AddSystemd()` (`Microsoft.Extensions.Hosting.Systemd` 10.0.16) for Linux. Under a Windows Service the content root is set to `AppContext.BaseDirectory` and the current directory is `C:\Windows\system32`, so all data paths must be absolute or configuration-driven.
- Blazor Server uses ASP.NET Core Data Protection for antiforgery and circuit protection. When running as a service, persist the key ring to a known directory (`PersistKeysToFileSystem`) and protect it (`ProtectKeysWithDpapi` on Windows, file permissions or a certificate on Linux), otherwise keys may be regenerated or stored in a service-profile location (INFERRED).

Verdict: **Blazor Web App with Interactive Server**, global or per-page interactivity. No WebAssembly project.

### 7.3 CLI frameworks

Verified facts:

- `System.CommandLine` 2.0.16 and 3.0.1, both published 2026-12-08, MIT. 2.0.0 GA was released 2025-11-11; 3.0.0 GA 2026-11-10. NuGet lists MIT for every 2.x and 3.x version, including all 2.0.0-beta releases. Repository `dotnet/command-line-api`: LICENSE.md is MIT, "Copyright (c) .NET Foundation and Contributors"; 3,684 stars, 517 open issues, 91 commits in the last 12 months. 2.0.16 targets `net8.0` and `netstandard2.0`; 3.0.1 targets `net10.0` and `netstandard2.0`.
- The 2.0 line was a rewrite after beta4: the repository documents "Resetting System.CommandLine" (issue #2338) and "Announcing System.CommandLine 2.0.0-beta5 and our path to a stable release" (issue #2576), and the API changed substantially (`SetHandler` replaced by `SetAction`, per the migration guide in dotnet/docs).
- **License and ownership**: no license change was found. All published versions are MIT and the repository is under the .NET Foundation / `dotnet` organization. The claim that the license changed around 2.0 beta4 was not supported by the evidence I checked.
- `Spectre.Console` 0.57.2 (2026-07-02, MIT) and `Spectre.Console.Cli` 0.57.2 (2026-09-29, MIT). Repositories: `spectreconsole/spectre.console` 11,746 stars, 179 open issues, 189 commits in 12 months; `spectreconsole/spectre.console.cli` 84 stars, 56 open issues, last push 2026-09-29. Still 0.x.
- `CommandLineParser` 2.9.1 (2022-05-17, MIT). Repository last push 2024-02-29, 0 commits in 12 months, 322 open issues.

Verdict:

- **USE `System.CommandLine` 2.0.16** as the conservative default (stable line since Nov 2025, monthly patches, MIT, .NET team). **3.0.1** is the current major (GA Nov 2026, `net10.0` native); choose it only if you want the newest API and accept that it is three months old. Do not copy beta4-era samples: they do not compile against 2.0+.
- **OPTIONAL `Spectre.Console` 0.57.2** for tables and progress output; it composes with System.CommandLine. Prefer `Spectre.Console.Cli` only if you want its command model and accept 0.x API churn.
- **AVOID `CommandLineParser`**.

### 7.4 Credential protection

Requirements: protect the webmail provider password (and any destination IMAP password) at rest on Windows and Linux, in a Windows Service and a systemd unit, without an interactive desktop session.

Verified facts:

- Windows Credential Manager wrappers:
  - `Meziantou.Framework.Win32.CredentialManager` 3.0.14 (2026-11-29, MIT, `net10.0` and `net11.0`, 3.95M downloads). Repo `meziantou/Meziantou.Framework`: 961 stars, MIT, last push 2026-12-20. Wraps `CredWrite`/`CredRead`/`CredDelete`.
  - `AdysTech.CredentialManager` 3.1.0 (2026-02-27, MIT, `net8.0` and `netstandard2.0`, 1.51M downloads). Repo: 115 stars, MIT, last push 2026-02-27.
  - `CredentialManagement` 1.0.2 (2014-12-14, CodePlex license URL, no TFM metadata). Stale for 12 years.
  - `SharpCredentialManager`: not found on NuGet.
- Windows DPAPI: `System.Security.Cryptography.ProtectedData` 10.0.16 (2026-12-08, MIT, Windows only). `ProtectedData.Protect`/`Unprotect` with `DataProtectionScope.CurrentUser` or `LocalMachine`. In a service, scope is tied to the service account (or machine for `LocalMachine`).
- Cross-platform encrypted-at-rest: `Microsoft.AspNetCore.DataProtection` 10.0.16 (2026-12-08, MIT), part of the ASP.NET Core shared framework, with a persisted key ring on disk.
- Linux Secret Service (libsecret) bindings: `GirCore.Secret-1` 0.8.1 (2026-07-12, MIT, `net10.0`, 532-star repo) and `Tmds.DBus.Protocol` 0.95.2 (2026-10-27, MIT) as lower-level D-Bus access. No first-party Microsoft keyring API exists for .NET.
- Cross-platform wrappers found but not recommended: `Devlooped.CredentialManager` 2.7.0 (2026-03-04, packages Git Credential Manager), `Latchkey` 0.1.0, `Darkspyre.SecureStore`, `NativeSecrets` 1.0.1, `GnomeStack.Os.Secrets` 0.1.3, `keyring-dotnet` 1.2.0. All are small or new projects.

Assessment (INFERRED):

- A Windows Service typically runs as LocalSystem, a virtual service account, or a dedicated user. Windows Credential Manager entries are per-user; under LocalSystem or a dedicated service account they are stored in that account's profile, which works but is not visible to the logged-in administrator. DPAPI `LocalMachine` scope avoids the profile dependency but lets any local admin or process on the machine decrypt. Both are acceptable for a self-hosted single-machine product; document which one is used.
- A headless Linux systemd service usually has no D-Bus session and no unlocked keyring, so libsecret/Secret Service is typically unavailable (INFERRED from how systemd services and gnome-keyring work; not tested). The practical Linux options are: (a) a master key file readable only by the service user (`chmod 600`) that encrypts secrets with AES-GCM (`System.Security.Cryptography.AesGcm`), or a systemd credential passed via `LoadCredential=` and read from `$CREDENTIALS_DIRECTORY`; (b) ASP.NET Core Data Protection with the key ring persisted to a directory owned by the service user.
- Recommended design: an `ISecretStore` abstraction with three implementations: Windows Credential Manager (`Meziantou.Framework.Win32.CredentialManager`), Linux file-based store encrypted with a master key (file with 0600 or systemd credential), and a plain encrypted-file fallback for development. Keep DPAPI (`ProtectedData`) as the Windows alternative when the service account is not stable.

Verdict: **USE** `System.Security.Cryptography.ProtectedData` 10.0.16 (Windows) and `Microsoft.AspNetCore.DataProtection` 10.0.16 (cross-platform fallback). **OPTIONAL** `Meziantou.Framework.Win32.CredentialManager` 3.0.14. **AVOID** `CredentialManagement`. Do not depend on libsecret for the headless service path.

### 7.5 Logging

Verified facts:

- Built-in `Microsoft.Extensions.Logging` console provider ships in the shared framework (`Microsoft.Extensions.Logging.Console` 10.0.16 on NuGet, MIT).
- `Serilog` 4.4.2 (2026-12-04, Apache-2.0, `net10.0` included). Repo: 8,066 stars, 94 open issues, 258 commits in 12 months, last push 2026-12-16.
- `Serilog.Extensions.Hosting` 10.0.0 (2025-11-28) depends on `Microsoft.Extensions.*` 10.0.0; 11.0.1 (2026-12-04) depends on `Microsoft.Extensions.*` 11.0.0 on `net10.0` (it still targets `net10.0`, but NuGet will resolve 11.0.0 Microsoft.Extensions packages).
- `Serilog.Settings.Configuration` 10.0.1 (2026-06-15) depends on `Microsoft.Extensions.*` 10.0.0; 11.0.1 depends on 11.0.0.
- `Serilog.Sinks.Console` 6.1.2 (2026-12-04, Apache-2.0, depends on Serilog 4.4.2) and `Serilog.Sinks.File` 8.0.0 (2026-12-04, Apache-2.0, depends on Serilog 4.4.2).

Verdict: **USE Serilog** with `Serilog.Extensions.Hosting` 10.0.0, `Serilog.Settings.Configuration` 10.0.1, `Serilog.Sinks.Console` 6.1.2, and `Serilog.Sinks.File` 8.0.0. The 10.x integration packages keep Microsoft.Extensions dependencies aligned with .NET 10. The built-in console logger is fine for the CLI; Serilog gives file rotation, structured properties, and one configuration for service and CLI. Apache-2.0 is permissive and compatible.

### 7.6 Test stack

Verified facts:

- xUnit: `xunit` 2.9.3 (2025-01-08, Apache-2.0); `xunit.v3` 4.0.4 (2026-12-04, Apache-2.0, targets `net8.0` and `net472`, depends on `xunit.v3.mtp-v2` 4.0.4, i.e. Microsoft Testing Platform v2); `xunit.runner.visualstudio` 4.0.2 (2026-12-04, Apache-2.0). Repo `xunit/xunit`: 4,615 stars, active (last push 2026-12-19).
- NUnit: `NUnit` 5.0.0 (2026-09-27, MIT, `net10.0` included); `NUnit3TestAdapter` 6.4.0 (2026-12-02, MIT). Repo: 2,633 stars, 269 open issues, active.
- MSTest: `MSTest` 4.5.3 (2026-11-11, MIT). Repo `microsoft/testfx`: 1,066 stars, 44 open issues, active.
- `Microsoft.NET.Test.Sdk` 18.13.0 (2026-12-08, MIT).
- Playwright adapters (all 1.66.1, MIT, published 2026-12-18):
  - `Microsoft.Playwright.Xunit` depends on `xunit.extensibility.core` 2.8.0+ (xUnit v2).
  - `Microsoft.Playwright.Xunit.v3` depends on `xunit.v3.extensibility.core` 1.0.1+.
  - `Microsoft.Playwright.NUnit` depends on `NUnit` 3.13.2+ (NUnit 3 era; NUnit 5 compatibility not verified).
  - `Microsoft.Playwright.MSTest` depends on MSTest 2.2.7+; `Microsoft.Playwright.MSTest.v4` depends on MSTest.TestFramework 4.0.0+.
- OSV: no advisories for the listed versions.

Verdict: **USE xunit.v3 4.0.4 + xunit.runner.visualstudio 4.0.2 + Microsoft.NET.Test.Sdk 18.13.0 + Microsoft.Playwright.Xunit.v3 1.66.1**. Caveat: xunit.v3 4.x is built on Microsoft Testing Platform v2 and the Playwright adapter only requires `xunit.v3.extensibility.core` 1.0.1+; compatibility of the adapter with 4.0.4 was not tested. If `dotnet test` gives trouble, fall back to `xunit` 2.9.3 + `Microsoft.Playwright.Xunit` 1.66.1, or use MSTest 4.5.3 + `Microsoft.Playwright.MSTest.v4` 1.66.1, which is the most explicitly version-matched pair.

## 8. Blocking risks

1. **No boring, battle-tested, permissively licensed embedded IMAP server.** LumiSoft.Net.dll 10.8.0 is the only option that meets the license and activity bars, and it is a single-maintainer project with 3 stars and an IMAP server rewritten in October 2026. If it fails interop, the project must either implement IMAP in-house (6 to 12 weeks to credible interop, section 4), fork and maintain LumiSoft, or buy a commercial component. **Mitigation**: run a two-week interop spike with Thunderbird, Outlook desktop, iOS Mail, and Outlook mobile before building on it; pin the exact version; keep a thin internal interface (`IMailServerHost`) so the server can be swapped or wrapped.
2. **Playwright headless under a Windows Service (Session 0) is not documented as supported.** The only public issue found (`microsoft/playwright#41339`, Edge ARM64) shows a browser exiting immediately in a service session and working interactively; it was closed as not planned. **Mitigation**: spike the exact deployment (bundled Chromium headless shell on x64, dedicated service account, `PLAYWRIGHT_BROWSERS_PATH` set, absolute `userDataDir`). Fallbacks: run the browser worker as a scheduled task in an interactive user session, launch the browser in a child process with a different window station, or use the `chromium` channel with the new headless mode.
3. **Playwright on headless Linux** works without a desktop (standard CI/Docker) but requires root-time OS dependency installation (`install-deps` or `--with-deps`) and a shared browser path readable by the service user. This is deployment work, not a blocker, but the packaging and install script must cover it.
4. **SmtpServer has had no commits in 12 months.** It is feature-complete with 37 open issues, but security fixes depend on the maintainer returning. **Mitigation**: use it, and if it goes stale, switch to `Nager.SmtpServerCore` 12.2.0 (maintained fork) or LumiSoft's SMTP server.
5. **LumiSoft licensing history.** The 2026 code is MIT, but the legacy LumiSoft license was non-standard (the `Rnwood.LumiSoft.Net` fork still carries it). Do not copy code from older forks or 4.x/7.x packages; depend only on `LumiSoft.Net.dll` 10.x. If the project needs legal certainty, record the MIT license text from the 10.8.0 package in the third-party notices.
6. **Bus factor.** MailKit/MimeKit (one primary author), LumiSoft (one maintainer), SmtpServer (one primary maintainer). All are MIT, so the risk is maintenance cost, not legal lock-in.
7. **Webmail automation brittleness.** The Playwright worker depends on a third-party UI: selector drift, session expiry, MFA, and bot challenges can break sync at any time (INFERRED). Build health checks, re-auth flows, and clear error reporting into the worker.
8. **SQLite on network storage.** WAL mode needs local disk and shared memory; a data directory on SMB/NFS will misbehave (SQLite docs). Enforce a local data directory or fail fast at startup (INFERRED).

## 9. Recommended dependency set (initial solution)

> **Note:** This section records the recommended set as it stood before
> [ADR-0005](../decisions/ADR-0005-embedded-protocol-servers.md) was decided.
> ADR-0005 removes the embedded protocol server packages from this set: the
> IMAP, POP3 and SMTP servers are implemented in house. Read ADR-0005 for the
> current decision. The findings and evidence in the rest of this document
> remain valid.

All versions below were the latest stable on 2026-12-20 for the `net10.0` line.

### 9.1 Core runtime packages

| Package | Version | Purpose |
| --- | --- | --- |
| LumiSoft.Net.dll | 10.8.0 | IMAP and POP3 server (MIT) |
| SmtpServer | 11.1.0 | SMTP submission server on port 587 (MIT) |
| MailKit | 5.1.1 | IMAP client for destination migration, SMTP client (MIT) |
| MimeKit | 5.1.1 | MIME parsing of `.ML`/EML files, ENVELOPE data (MIT) |
| Microsoft.Playwright | 1.66.1 | Headless Chromium automation (MIT) |
| Microsoft.Data.Sqlite | 10.0.16 | SQLite metadata store (MIT) |
| Microsoft.Extensions.Hosting | 10.0.16 | Generic Host (usually implicit via SDK) |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.16 | Windows Service lifetime |
| Microsoft.Extensions.Hosting.Systemd | 10.0.16 | systemd lifetime |
| System.Security.Cryptography.ProtectedData | 10.0.16 | DPAPI on Windows |
| Meziantou.Framework.Win32.CredentialManager | 3.0.14 | Windows Credential Manager (optional) |
| Microsoft.AspNetCore.DataProtection | 10.0.16 | Key ring and encrypted-at-rest fallback (in ASP.NET Core shared framework) |

### 9.2 CLI

| Package | Version | Purpose |
| --- | --- | --- |
| System.CommandLine | 2.0.16 | Command parsing (MIT) |
| Spectre.Console | 0.57.2 | Tables and console output (optional) |

### 9.3 Logging

| Package | Version | Purpose |
| --- | --- | --- |
| Serilog | 4.4.2 | Structured logging (Apache-2.0) |
| Serilog.Extensions.Hosting | 10.0.0 | Host integration aligned to Microsoft.Extensions 10.x |
| Serilog.Settings.Configuration | 10.0.1 | Read configuration from appsettings |
| Serilog.Sinks.Console | 6.1.2 | Console sink |
| Serilog.Sinks.File | 8.0.0 | Rolling file sink |

### 9.4 Tests

| Package | Version | Purpose |
| --- | --- | --- |
| xunit.v3 | 4.0.4 | Test framework |
| xunit.runner.visualstudio | 4.0.2 | VSTest adapter |
| Microsoft.NET.Test.Sdk | 18.13.0 | Test host |
| Microsoft.Playwright.Xunit.v3 | 1.66.1 | Playwright browser fixtures for xUnit v3 |

Alternative test stack: `MSTest` 4.5.3, `Microsoft.Playwright.MSTest.v4` 1.66.1, `Microsoft.NET.Test.Sdk` 18.13.0.

### 9.5 Do not add yet

- `Microsoft.EntityFrameworkCore.Sqlite` 10.0.16 and `Microsoft.EntityFrameworkCore.Design` 10.0.16: only if the team chooses EF Core over raw ADO.NET.
- `dbup-core` 6.1.1 and `dbup-sqlite` 6.0.4: only if you want DbUp instead of a small custom runner.
- `Microsoft.Playwright.NUnit`, `Microsoft.Playwright.MSTest`, `Microsoft.Playwright.Xunit`: only with the matching test framework (NUnit 5 compatibility unverified).

## 10. Deferred / rejected

| Package or approach | Decision | Reason |
| --- | --- | --- |
| In-house IMAP4rev1 server | Adopted (ADR-0005) | The in-house implementation is now the decision; `LumiSoft.Net.dll` 10.8.0 is retained as the fallback behind the internal server abstraction |
| In-house POP3 server | Adopted (ADR-0005), deferred | The in-house implementation is the decision, deferred until the IMAP interop gate passes; `LumiSoft.Net.dll` 10.8.0 is retained as the fallback |
| In-house SMTP submission server | Accepted | ADR-0005 implements it in house, so the three protocol servers share one socket, TLS and authentication layer and one transaction boundary for the queue write. `Nager.SmtpServerCore` 12.2.0 is the retained fallback |
| Lakerfield.Pop3Server | Rejected | Author labels it a proof of concept, not recommended for internet-facing use, no commits in 12 months, no stable NuGet version |
| Hermex | Rejected | Development mail-capture tool, 0 stars, partial IMAP without IDLE/TLS/UIDPLUS, no production track record |
| Frimerki | Rejected | No license declared |
| Rnwood.LumiSoft.Net | Rejected | Old non-standard LumiSoft license, frozen 2024, superseded by LumiSoft.Net.dll 10.x |
| TauCode.MailServer, AspNetCore.MailPost | Rejected | Stale (2024, 2020), no documented protocol coverage |
| lsMailServer | Reference only | Application, not a library; useful example of LumiSoft usage |
| S22.Imap, OpenPop.NET, Pop3 (rfinochi), Mail.dll | Rejected as servers | Client libraries only |
| Commercial (CleverComponents, nsoftware, Aspose) | Deferred | Cost decision; feature coverage not verified |
| Microsoft.EntityFrameworkCore.Sqlite | Deferred | Viable if EF Core is preferred; raw Microsoft.Data.Sqlite is simpler for a sync worker |
| DbUp | Deferred | Low activity (2 commits in 12 months); a custom SQL migration runner is sufficient |
| CommandLineParser 2.9.1 | Rejected | No commits in 12 months, 322 open issues, last release 2022 |
| System.CommandLine 3.0.1 | Deferred | Current major (GA Nov 2026); 2.0.16 is the conservative choice |
| Spectre.Console.Cli | Deferred | 0.x API churn; use Spectre.Console alone with System.CommandLine |
| CredentialManagement 1.0.2 | Rejected | Last release 2014 |
| Devlooped.CredentialManager, Latchkey, Darkspyre.SecureStore, NativeSecrets, GnomeStack.Os.Secrets, keyring-dotnet | Deferred | Small or new projects; Git Credential Manager wrapper is heavy |
| libsecret / GirCore.Secret-1 / Tmds.DBus.Protocol | Deferred | Not usable from a headless systemd service without an unlocked keyring; file-based master key is simpler |
| Blazor WebAssembly | Rejected | No need for client-side .NET; Interactive Server is simpler for a local dashboard |
| Serilog 11.x integration packages | Deferred | They pull Microsoft.Extensions 11.0.0 on `net10.0`; 10.x-aligned versions keep dependencies uniform |

## 11. Open questions for the maintainer

1. **IMAP server choice**: accept LumiSoft.Net.dll 10.8.0 (MIT, single maintainer, recent rewrite) after an interop spike, or commit to an in-house IMAP server, or fund a commercial component? This is the single biggest decision in the project.
2. **SMTP submission**: SmtpServer 11.1.0 (quiet for 12 months), LumiSoft's SMTP server (same package as IMAP/POP3), or Nager.SmtpServerCore 12.2.0 (maintained fork)?
3. **POP3**: LumiSoft's POP3 server, or implement POP3 in-house (small, removes one dependency from a single-maintainer library)?
4. **Data access**: raw `Microsoft.Data.Sqlite` with hand-written SQL, or EF Core 10 SQLite? And schema migrations: EF migrations, DbUp, or a custom embedded-SQL runner?
5. **CLI parser**: System.CommandLine 2.0.16 (conservative) or 3.0.1 (current major), and is Spectre.Console wanted for output?
6. **Credential storage on Linux**: file-based master key (0600) with AES-GCM, systemd `LoadCredential`, or ASP.NET Core Data Protection key ring? And on Windows: Credential Manager (per service account), DPAPI `CurrentUser`, or DPAPI `LocalMachine`?
7. **Test framework**: xUnit v3 4.0.4 (with the compatibility caveat for `Microsoft.Playwright.Xunit.v3`) or MSTest 4.5.3 (explicitly matched `Microsoft.Playwright.MSTest.v4`)?
8. **Serilog integration versions**: stay on 10.0.0 / 10.0.1 (Microsoft.Extensions 10.x) or take 11.0.1 (pulls Microsoft.Extensions 11.0.0 on `net10.0`)?
9. **Windows Service account**: LocalSystem, a dedicated service user, or a virtual service account? This determines DPAPI scope, Credential Manager visibility, and file permissions for the Playwright browser cache and profiles.
10. **Playwright process model**: is the browser worker required to run inside the Windows Service in v1, or may it run as a scheduled task or separate helper in an interactive session if Session 0 proves unreliable?
11. **Dashboard and servers in one process**: confirm that the Blazor dashboard, protocol servers, sync workers, and Playwright worker share one Generic Host process (simplest) rather than separate processes.
12. **Commercial fallback**: is there budget for a commercial IMAP server component if LumiSoft fails interop? If yes, the maintainer should evaluate CleverComponents or nsoftware directly (pricing and IMAP server feature coverage were not verified here).

### 11.1 Alignment with sibling documents (read 2026-12-20)

The architecture and decision documents in `docs/` were being written in parallel with this research. At the time of reading they assume the following, which this evaluation supports:

- `docs/decisions/ADR-0003-storage-split.md`: `Microsoft.Data.Sqlite` with hand-written SQL and a small embedded migration runner; EF Core explicitly rejected. This matches section 7.1.
- `docs/decisions/ADR-0002-runtime-composition.md`: IMAP server as a `BackgroundService` on `127.0.0.1:993` (implicit TLS), and a separate Playwright persistent context with its own user data directory per account. This matches Playwright's documented rule that one user data directory cannot be opened by two browser instances at once.
- `docs/README.md`: OQ-02 asks whether a permissively licensed, maintained embedded IMAP server exists for modern .NET and points to an ADR-0005 that did not exist yet. This document answers OQ-02: no clean yes; `LumiSoft.Net.dll` 10.8.0 is the only permissive, active candidate, with the caveats in section 3; in-house implementation is the fallback with the effort estimate in section 4.
- `docs/architecture/roadmap.md`: describes an IMAP4rev1 baseline. LumiSoft announces `IMAP4rev2` and has no SORT/THREAD handlers, so the interop acceptance criteria should account for that.

## 12. Sources and verification log

NuGet metadata (registration and search APIs, fetched 2026-12-20):

- `https://api.nuget.org/v3/registration5-gz-semver2/<package-id>/index.json` for: MailKit, MimeKit, MimeKit.Core, SmtpServer, LumiSoft.Net.dll, Rnwood.LumiSoft.Net, Lakerfield.Pop3Server, Hermex, TauCode.MailServer, AspNetCore.MailPost, Nager.SmtpServerCore, Microsoft.Playwright, Microsoft.Data.Sqlite, Microsoft.EntityFrameworkCore.Sqlite, Microsoft.EntityFrameworkCore.Design, Serilog, Serilog.Extensions.Hosting, Serilog.Extensions.Logging, Serilog.Settings.Configuration, Serilog.Sinks.Console, Serilog.Sinks.File, System.CommandLine, Spectre.Console, Spectre.Console.Cli, CommandLineParser, xunit, xunit.v3, xunit.runner.visualstudio, NUnit, NUnit3TestAdapter, MSTest, Microsoft.NET.Test.Sdk, Microsoft.Playwright.Xunit, Microsoft.Playwright.Xunit.v3, Microsoft.Playwright.NUnit, Microsoft.Playwright.MSTest, Microsoft.Playwright.MSTest.v4, Microsoft.Extensions.Hosting, Microsoft.Extensions.Hosting.WindowsServices, Microsoft.Extensions.Hosting.Systemd, Microsoft.Extensions.Logging.Console, System.Security.Cryptography.ProtectedData, Microsoft.AspNetCore.DataProtection, Meziantou.Framework.Win32.CredentialManager, AdysTech.CredentialManager, CredentialManagement, Devlooped.CredentialManager, Tmds.DBus.Protocol, GirCore.Secret-1, dbup-core, dbup-sqlite, DbUp, Mail.dll, OpenPop.NET
- Package contents listed from `https://api.nuget.org/v3-flatcontainer/<id>/<version>/<id>.<version>.nupkg`: Microsoft.Playwright 1.66.1, LumiSoft.Net.dll 10.8.0, SmtpServer 11.1.0, MailKit 5.1.1
- `https://www.nuget.org/packages/LumiSoft.Net.dll/10.8.0/license` (MIT text)
- `https://azuresearch-usnc.nuget.org/query?q=...` for "imap server", "pop3 server", "smtp server", "greensocks", "lumisoft", "mailserver", "imap", "credential manager", "keyring", "libsecret", "secret service linux", "dpapi protecteddata", "Microsoft.Playwright"

GitHub REST API (fetched 2026-12-20):

- `https://api.github.com/repos/<owner>/<repo>` for: cosullivan/SmtpServer, jstedfast/MailKit, jstedfast/MimeKit, ivx675/LumiSoft.Net, ivx675/lsMailServer, rnwood/smtp4dev, microsoft/playwright-dotnet, serilog/serilog, dotnet/command-line-api, spectreconsole/spectre.console, spectreconsole/spectre.console.cli, commandlineparser/commandline, DbUp/DbUp, Hafthor/Frimerki, Lakerfield/Pop3Server, seanmcelroy/McNNTP, Nertti-Technologies/hermex, nager/Nager.SmtpServerCore, taucode/mailserver, meziantou/Meziantou.Framework, AdysTech/CredentialManager, xunit/xunit, nunit/nunit, microsoft/testfx, gircore/gir.core
- Commit counts since 2025-12-20 via `https://api.github.com/repos/<owner>/<repo>/commits?since=2025-12-20T00:00:00Z&per_page=1` (Link header last page)
- Contributors: `https://api.github.com/repos/ivx675/LumiSoft.Net/contributors`, `https://api.github.com/repos/cosullivan/SmtpServer/contributors`
- User: `https://api.github.com/users/ivx675` (display name "Ivar Lumi")
- Issue searches: `repo:microsoft/playwright "windows service"`, `repo:microsoft/playwright "session 0"`, `repo:microsoft/playwright-dotnet NUnit 4`, `repo:microsoft/playwright-dotnet "xunit v3" OR xunit.v3`, `repo:jstedfast/MailKit "server" in:title`
- Issue `https://api.github.com/repos/microsoft/playwright/issues/41339`
- Repository trees: `https://api.github.com/repos/seanmcelroy/McNNTP/git/trees/master`, `ivx675/LumiSoft.Net`, `cosullivan/SmtpServer`, `rnwood/smtp4dev`, `Hafthor/Frimerki`
- `https://api.github.com/repos/rnwood/smtp4dev/contents/imapserver/New.LumiSoft.Net/IMAP/Server`
- `https://api.github.com/repos/dotnet/command-line-api/releases?per_page=8`

Source files read via `raw.githubusercontent.com`:

- `cosullivan/SmtpServer/master/README.md`, `LICENSE`, `CHANGELOG.md`
- `ivx675/LumiSoft.Net/master/readme.md`, `changelog.md`, `license.txt`, `Net/IMAP/Server/IMAP_Session.cs`, `Examples/IMAP Server Console.cs`
- `ivx675/lsMailServer/master/README.md`
- `Lakerfield/Pop3Server/main/README.md`, `LICENSE`
- `Hafthor/Frimerki/main/README.md`
- `Nertti-Technologies/hermex/main/README.md`
- `seanmcelroy/McNNTP/master/README.md`
- `jstedfast/MailKit/master/README.md`, `FAQ.md`, `ReleaseNotes.md`
- `jstedfast/MimeKit/master/ReleaseNotes.md`
- `dotnet/command-line-api/main/LICENSE.md`
- `rnwood/smtp4dev/master/imapserver/New.LumiSoft.Net/license.txt`, `LICENSE.md`

Official documentation (fetched 2026-12-20):

- `https://playwright.dev/dotnet/docs/browsers`
- `https://playwright.dev/dotnet/docs/intro`
- `https://playwright.dev/dotnet/docs/api/class-browsertype` (via Context7: `LaunchPersistentContextAsync`)
- `https://learn.microsoft.com/en-us/aspnet/core/blazor/hosting-models?view=aspnetcore-10.0`
- `https://learn.microsoft.com/en-us/aspnet/core/blazor/components/render-modes?view=aspnetcore-10.0`
- `https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/windows-service?view=aspnetcore-10.0`
- `https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async`
- `https://learn.microsoft.com/en-us/ef/core/providers/sqlite/limitations`
- `https://www.rfc-editor.org/rfc/rfc3501.txt`, `rfc9051`, `rfc1939`, `rfc5321`, `rfc5322`, `rfc6409`, `rfc2034`, `rfc2177`, `rfc4315`, `rfc2342`, `rfc5161`, `rfc4959`, `rfc6851`, `rfc2971`, `rfc6154`, `rfc5256` (header lines checked for number and title)
- Context7 docs for MailKit (`/jstedfast/mailkit`): AppendRequest, `AppendAsync`, UIDPLUS RFC 4315 session, LSUB, `CreateIdleSession`

Vulnerability data:

- OSV API `https://api.osv.dev/v1/query` with ecosystem NuGet for the exact recommended versions listed in section 2: no advisories returned.

## 13. What could not be verified

- Actual IMAP/POP3/SMTP interop of LumiSoft.Net.dll 10.8.0 with Thunderbird, Outlook desktop, iOS Mail, or Outlook mobile. Not tested.
- Whether LumiSoft's MIT relicense covers every historical contributor's code. The repository license and NuGet license page both state MIT, copyright 2026 Ivar Lumi; the original LumiSoft code was by the same author, but no further confirmation exists.
- Whether Playwright headless Chromium runs reliably under a Windows Service (Session 0) on x64. Not tested; only one related ARM64 Edge issue found.
- Whether `Microsoft.Playwright.Xunit.v3` 1.66.1 works with `xunit.v3` 4.0.4 (Microsoft Testing Platform v2). Not tested.
- Whether `Microsoft.Playwright.NUnit` 1.66.1 works with NUnit 5.0.0. Its dependency is `NUnit 3.13.2+`; compatibility not tested.
- Commercial IMAP server feature coverage and pricing (CleverComponents, nsoftware, Aspose). Not evaluated.
- `Lakerfield.Pop3Server` NuGet version and target framework: the registration entry had no stable version and the package was not inspected.
- `TauCode.MailServer` and `AspNetCore.MailPost` protocol coverage: not inspected.
- Whether the names `GreenSocks.IMAP`, `jstedfast/ImapServer`, `Venego/MailServer`, and `SharpCredentialManager` refer to something that existed previously and was removed. They do not exist today on NuGet or GitHub as far as I could search.
