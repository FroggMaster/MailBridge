# ADR-0011: Account survival policy

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Amends:** [ADR-0008](ADR-0008-compliance-posture.md),
  [ADR-0009](ADR-0009-credential-protection.md),
  [ADR-0010](ADR-0010-browser-posture.md)
- **Evidence:** [research/mailcom.md](../research/mailcom.md),
  [research/browser-detection.md](../research/browser-detection.md)

## Context

The maintainer's situation fixes the constraints that matter:

- The account is a **free tier** account, so there is no official IMAP, POP3
  or SMTP. The browser transport is the only transport.
- The account has **two-factor authentication** enabled, and it can be
  disabled in the account settings.
- There is **no external SMTP relay** and no second IMAP provider, so every
  outgoing message, whether a reply or a forwarded copy, is sent through the
  mail.com account itself.
- The account may be terminated. A free account that is not logged into for
  six months is terminated with its data erased, and the operator has
  already seen the provider restrict the account.

The operator's actual objective is therefore not only "expose IMAP". It is
**keep the mailbox usable and keep the account alive long enough to get the
mail out**. An archive that gets the account terminated is worth nothing.

The provider's documented defences are all behavioural and server-side: an
IP block after repeated wrong passwords, HTTP 429 on login, account blocks
for "irregular activity" meaning detected spam or phishing, VPN and address
range blocks at registration, and automatic session termination.

The earlier design had three properties that work against that objective:

1. It stored the provider password for automatic re-authentication, while
   also promising never to retry a failed login. Those cannot both hold.
2. It forwarded every stored message that matched a rule. With a rule
   enabled before a first synchronisation, that is every historical message
   in the mailbox, sent automatically through the account.
3. It made no distinction between a message that arrived and a message that
   was just downloaded, so a first backfill was indistinguishable from live
   traffic.

## Decision

### 1. The authentication state machine

An account is in exactly one authentication state, and the state is visible
in the dashboard and the CLI at all times.

```text
Unauthenticated
    -> Authenticating        (one attempt, bounded)
    -> NeedsOperator         (challenge, second factor, or failure)
    -> Authenticated         (session valid)
    -> SessionExpired        (the provider ended the session)
    -> NeedsOperator         (no automatic re-login)
```

Rules, all enforced in the provider adapter:

- **One login attempt at a time, per account.** There is no automatic
  retry after a failed login. A failed login means the credentials, the
  second factor or a challenge needs a human, and a retry loop is exactly
  what triggers the documented IP block.
- **No automatic re-login after a session expiry.** The session ends by
  design: mail.com terminates sessions automatically, a password change
  invalidates them, and the operator can terminate them from Manage
  Sessions. The account moves to `NeedsOperator` and waits.
- **An account with two-factor authentication never logs in unattended.**
  The provider cannot complete a second factor, so it does not try. The
  operator completes it in a headed browser. This is the account's current
  configuration and it is the recommended one.
- **The provider password is not stored by default.** It is only stored if
  the operator explicitly enables unattended re-authentication for that
  account, and the setting is refused for an account with two-factor
  authentication, because the password alone would not help.
- **Storing the password does not enable a retry loop.** Even with the
  password stored, a failed login stops the account. Unattended
  re-authentication is for the case where the session ended quietly and the
  operator has explicitly accepted the risk.

### 2. Two-factor authentication stays on

The operator can disable the second factor in the mail.com settings. The
project recommends against it, for a reason that is about the account rather
than about the bridge:

- With the second factor enabled, a stolen password alone does not grant
  access to the mailbox. Given that the account is under threat of
  restriction, that is the more valuable property.
- With it disabled, an unattended re-authentication becomes possible, which
  saves the operator an interactive login every few weeks.
- The cost of keeping it is an interactive login when the session ends. That
  is a few minutes, once every few weeks.

The design supports both. The state machine above is written for the
two-factor case, and the unattended case is an opt-in relaxation of it.

### 3. The initial synchronisation is bounded by default

A 65 GB mailbox cannot be backfilled through a web application at human
browsing pace in a reasonable time, and the attempt itself is the largest
single risk to the account.

- **The initial scope is date-limited by default**, to a configurable
  window, with a default of 12 months. The operator chooses the window.
- **A full backfill is an explicit, separately confirmed operation.** It
  runs at the backfill rate from ADR-0010, it can be paused and cancelled,
  and it reports progress.
- **Metadata first, bodies on demand.** The first pass fetches the folder
  structure and the message headers, so the operator can see what is there
  and choose what to fetch. Bodies are fetched by a paced background job,
  not by the first pass.
- **The archive is prioritised by age.** The newest messages are fetched
  first, so a partial backfill still leaves the operator with the mail
  that matters.

### 4. Forwarding has an activation watermark

**Forwarding applies to messages received after the rule is activated.**
Not to the historical archive, not to messages that were downloaded during a
backfill.

- Each rule records its activation timestamp. A message is a forwarding
  candidate only if the provider's receive timestamp is after the
  activation timestamp.
- Historical forwarding is a separate operation: it has its own preview, a
  hard message count cap, the backfill rate, and a stop control. It is
  never a side effect of enabling a rule.
- A rule that is disabled and re-enabled keeps its original activation
  timestamp, so re-enabling does not forward the archive.

This is the single most important control in the document. A rule enabled
before a first synchronisation, with the historical behaviour, would send
every message in the mailbox through the account automatically, which is the
fastest route to an "irregular activity" block.

### 5. Sending is capped, and the caps are per account

With no external relay, every outgoing message is sent by the account. The
caps are therefore account-survival controls, not convenience settings.

| Control | Default |
| --- | --- |
| Messages per hour | 10 |
| Messages per day | 50 |
| Recipients per message | 20 |
| Attachments per message | 10 |
| Total attachment size | 20 MB, and never above the provider's free-tier limit of 30 MB |
| Automatic replies | never |
| Automatic forwards | at most 10 per hour and 50 per day, sharing the same counter with direct sends |
| Burst | at most 1 message per 10 seconds |

The direct sends and the forwarded messages share one counter. Forwarding
cannot be used to exceed the send budget.

When a cap is reached, the message is **queued, not dropped**. The operator
sees the queue depth, and the outgoing queue holds the message until the
window opens or until the operator resolves it. The queue is the same
durable queue used for SMTP submissions, so nothing is lost.

### 6. The account's own inactivity clock is tracked

The six-month inactivity rule is a termination condition, so the bridge
tracks it explicitly.

- The dashboard shows the date of the last **human** login, which is
  distinct from the last successful automated request.
- The bridge warns the operator at 150 days and again at 180 days, because
  the limit is six months and a holiday is a bad time to lose the mailbox.
- The warning names the consequence plainly: the account may be terminated
  and the data erased.

### 7. The provider's account-protection signals are surfaced

mail.com shows the operator warnings that the bridge cannot see: "irregular
activity" notices, security prompts, a blocked address. Those are rendered
by the webmail and the operator sees them in the headed browser.

- A login that returns an unexpected page, a body with protection wording,
  or a redirect to an account-status page puts the account into
  `NeedsOperator` immediately, before any retry.
- The provider adapter does not attempt to interpret or suppress those
  pages.

## Alternatives considered

**Store the provider password and re-authenticate automatically, with
retries.** Rejected. The documented consequence of repeated wrong passwords
is an IP block keyed to the address, which affects every account on that
connection and lasts hours. A retry loop is the one behaviour that reliably
turns a recoverable session expiry into an outage.

**Forward every matching message, including the archive.** Rejected, for the
reasons in section 4. It is the fastest route to a provider account block.

**Full backfill by default.** Rejected. It maximises the request volume at
the exact moment the provider is least likely to tolerate it, and it
delivers no value until it finishes, because the operator cannot read
messages that have not been fetched yet.

**Disable two-factor authentication so the bridge can log in unattended.**
Rejected as a recommendation, although the design supports it. The account
is under threat of restriction, and the second factor is what makes a
stolen password insufficient. The cost of keeping it is an interactive login
every few weeks.

**Send and forward without caps, and rely on the provider's limits.**
Rejected. The provider's published free-tier sending limit is unknown, and
the only documented trigger for an "irregular activity" block is sent
spam or phishing. Capping is the control.

**Queue messages that exceed a cap rather than refusing them.** Accepted
over refusal, because the specification requires that requested
functionality is not silently reduced. A message is never dropped; it
waits, visibly.

## Consequences

- The first release is safe to run against a real account. The worst
  behaviour it can produce is a slow archive, not a blocked address.
- The operator does an interactive login when the session ends, which with
  two-factor authentication is every few weeks. The bridge never pretends
  otherwise.
- The archive arrives gradually. That is the correct shape for a mailbox
  that may be terminated at any time: the newest mail is there first.
- Forwarding does not backfill. If the operator wants the history
  forwarded, that is an explicit job with a preview and a cap, which is
  also the only sane way to forward a large mailbox.
- Sending is bounded, which means a burst of activity, for example a
  mailing list reply, queues instead of sending immediately. The queue is
  visible and the operator can raise the caps.
- The account's inactivity clock becomes a first-class operational signal,
  which is the part of the provider's policy that the bridge can actually
  defend against.

## Verification

- A test asserts that a failed login produces exactly one attempt and then
  the state `NeedsOperator`.
- A test asserts that an expired session never triggers a login.
- A test asserts that an account with two-factor authentication never
  attempts a login without an operator present.
- A test asserts that a rule activated at time T forwards a message
  received after T and does not forward one received before T.
- A test asserts that the eleventh message in an hour is queued rather than
  sent, and that direct sends and forwards share one counter.
- A test asserts that the inactivity warning fires at 150 days.
