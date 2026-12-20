# ADR-0013: The browser's role in the mail.com transport

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Amends:** [ADR-0007](ADR-0007-transport-fidelity.md) and
  [ADR-0010](ADR-0010-browser-posture.md)
- **Evidence:** [research/mailcom-live-observations.md](../research/mailcom-live-observations.md)

## Context

The mail.com webmail was originally assumed to be a single page application
that would have to be driven through the DOM. Every design document before
this one assumed browser automation in the data path: a Chromium instance per
account, kept alive, navigating the application, reading rendered folders and
messages, and clicking controls to fetch attachments.

The authenticated capture of the real application showed that this assumption
is wrong, and that the correct design is materially better.

### What the application actually does

The webmail is a single page application, but it is a thin client. All of its
data comes from the provider's own JSON API over plain HTTP with a bearer
token:

| Concern | Observed endpoint |
| --- | --- |
| Bearer token | `POST oauthbridge.navigator-lxa.mail.com/navigator/oauth2/token`, grant `urn:mam:oauth:grant-type:spa`, response `{ access_token, scope, token_type, expires_in }` |
| Folder list | `GET webmail-cats-live.mail.com/mailbox/primary/folders`, media type `application/vnd.ui.trinity.folders-v4+json` |
| Message list | `POST maillist.mail.com/Mailbox/Mail`, media type `application/vnd.1and1.mms.unified-maillist-v1+json` |
| Quota, settings | `GET webmail-cats-live.mail.com/mailbox/primary/quota`, `GET webmail-cats-live.mail.com/mailaccount/primary/Setting` |
| Sidebar | `GET webmailer-confix.mail.com/sidebar`, `/list`, `/root`, server rendered |
| Synchronisation | `GET navigator-lxa.mail.com/service/sync`, answering `204` |

The media types place this in the same "Trinity" API family that the
provider's official mobile application uses, which is the same family
documented by the unofficial mobile SDK. The web transport and the mobile
transport therefore speak the same model.

The bearer token is obtained from the OAuth bridge, which is itself reached
with the login session. So the browser's necessary contribution is the login.

### What this changes

The original design implied a Chromium process alive for the lifetime of the
account, driving a UI, for every operation. That is the single most fragile
part of the system and the most expensive: DOM selectors drift, the
application can change its markup, the browser consumes memory and CPU, and a
browser crash stops the account.

None of that is needed for the data path. The data path is a bearer token
and an HTTP client.

## Decision

**The mail.com web transport is an HTTP JSON client. The browser is used for
authentication and session renewal, not for retrieving mail.**

### The transport

```text
┌──────────────────┐
│ Browser layer    │  one Chromium per account, launched only when a
│ (authentication) │  session must be established or renewed
└────────┬─────────┘
         │ produces a bearer token
         ▼
┌──────────────────┐
│ Web transport    │  plain HTTP + JSON against the provider's API,
│ (data path)      │  with a bearer token and no browser
└──────────────────┘
```

- The transport holds the bearer token and the token's expiry. It refreshes
  the token when the provider allows it, and otherwise asks the browser layer
  for a new session.
- Every data operation is an HTTP request against the documented endpoint,
  with the request budget from ADR-0010 and the account survival rules from
  ADR-0011 applied to it.
- The transport never parses rendered HTML. It consumes JSON.
- The transport falls back to the rendered surfaces only for what the JSON API
  does not expose, and only after the JSON path has been shown not to work.
  There is no DOM scraping in the first release.

### The browser's role

- The browser runs only when a session has to be established: at first
  synchronisation, after the token has expired and cannot be refreshed, or
  when the provider's second factor has to be completed by the operator.
- The browser is closed as soon as it has produced a token. The account's
  steady state has no Chromium process at all.
- The persistent profile per account remains, because it is what makes the
  login possible without re-entering the password every time, and because it
  is where the provider keeps its own session state.
- The interactive path is unchanged: when the second factor is required, the
  operator completes it in a headed window and the bridge takes over.

### Transport selection

This changes the transport set for mail.com:

| Transport | Mechanism | Fidelity | Used for |
| --- | --- | --- | --- |
| `web` | HTTP JSON client, bearer token, browser for login only | `Reconstructed` | Free tier accounts |
| `imap` | Official IMAP and SMTP via MailKit | `OriginalMime` | Accounts with protocol access |
| `mailcom-mobile` | Not built. Researched as an opt-in fallback only | `Reconstructed` | Not in the first release |

### What this does not change

- The transport is still `Reconstructed`. No raw RFC 822 source was observed,
  and the header set the API exposes is limited, so the fidelity contract in
  ADR-0007 is unchanged.
- The request budget, the send caps, the no automatic re-login rule and the
  inactivity tracking all apply exactly as they would to a browser driven
  transport. The budget is about what the account can absorb, not about how
  the requests are made.
- The account survival rules in ADR-0011 are unchanged. A token that has
  expired is not a licence to log in again: the account still goes to
  `NeedsOperator` after a failed attempt.

## Alternatives considered

**Keep the browser in the data path and use it for everything.** Rejected.
It is fragile in exactly the way the provider controls: the markup can change
at any time, and the endpoints behind it are not documented. The JSON API is
the same API the provider's own application uses, so it is at least as stable
as the application, and it returns typed data rather than markup that has to
be interpreted.

**Drive the JSON API directly, with no browser at all, by replaying the login
form.** Rejected. The login is a form POST to `login.mail.com/login` with
hidden parameters, and it involves the provider's second factor. Doing it
without a browser means owning the credential handling in a way the browser
already does safely, and the operator's password would have to be stored in
a form the bridge can replay. The browser approach keeps the credential in a
real browser session and keeps the second factor a human step.

**Use the mobile API as the primary transport instead.** Rejected, for the
reasons in [research/mailcom-mobile-api.md](../research/mailcom-mobile-api.md):
it authenticates with the official Android application's client identity and a
static secret, and it offers no fidelity gain. Notably, the web API and the
mobile API are the same API family, so the adapter written for the web
transport can be reused for the mobile one if the mobile transport is ever
adopted.

**Keep both, and choose per operation.** Rejected. One transport, used
consistently, is simpler to reason about and simpler to keep within the
request budget.

## Consequences

- The steady state of a running MailBridge has no browser process. CPU and
  memory use drop to that of an ordinary HTTP client, which matters for a
  service that is supposed to run for years.
- The fragile surface shrinks enormously. There is no selector to drift, no
  element to wait for, and no rendering to interpret. What can break is an
  API change, which the provider controls for every client including its own.
- A browser is still needed, so the interactive authentication path, the
  profile isolation and the crash recovery all stay. The difference is that
  they now happen a handful of times per session rather than continuously.
- The provider adapter becomes a JSON client with typed models, which is
  testable against recorded fixtures. That makes the provider development
  guide's fixture approach practical, and it means a provider change shows up
  as a schema mismatch rather than as a silently empty folder.
- The token is a recoverable secret and is stored under ADR-0009.
- The web transport's request pattern is now the provider's own application's
  request pattern, which is the closest thing to ordinary client traffic that
  a browser driven scraper could achieve, and it is reached without a browser
  at all.

## Verification

- A test asserts that the transport issues its data requests as HTTP calls
  to the provider's endpoints and that no request is made by a browser
  context.
- A test asserts that the transport returns typed folder and message models
  from recorded fixture responses, and that a response with an unexpected
  shape produces a provider changed error rather than an empty result.
- A test asserts that a token expiry results in a request to the browser
  layer for a new session and not in an automatic credential replay.
- A test asserts that the request budget from ADR-0010 and the send caps from
  ADR-0011 are enforced on the HTTP path.
- The live capture confirms the endpoint set and the response shapes. The
  remaining unknowns, the body resource, the attachment shape and the send
  flow, are recorded in the live observations document and are answered by
  the next capture.
