# ADR-0008: Compliance posture for automated webmail access

- **Status:** Accepted. Commitments 6 and 7 are amended by
  [ADR-0010](ADR-0010-browser-posture.md).
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Supersedes:** the Proposed version of this record, 2026-12-20
- **Amended by:** the maintainer's decision of 2026-12-20, recorded in section 6,
  and [ADR-0010](ADR-0010-browser-posture.md)

## Context

MailBridge's web transport drives a real browser against a real mail.com
webmail session belonging to the account owner. The relevant facts:

- **IMAP, POP3 and SMTP are a paid Premium feature on mail.com.** Official
  protocol access does not exist for a free account (VERIFIED:
  support.mail.com/pop-imap/imap/imap.html). Free accounts are the primary
  target of this project, so for them there is no official protocol path.
- **The terms restrict automated web access.** Clause 8.7 forbids "use of
  scripts, robots, web crawlers, or similar type of programs or
  applications" that misuse or overburden the service; clause 8.1 states that
  only the account holder may use the account; clause 4.2.5.1(iii) forbids
  reverse engineering the mail.com software (VERIFIED quotes:
  www.mail.com/company/terms, retrieved 2026-12-20).
- **The operator is the account owner.** The use case is a person who owns a
  long-standing mail.com address, has lost or is losing direct access to it,
  and wants their mail to keep working in their own mail client, plus their
  mail forwarded elsewhere.
- **The project's own specification forbids defeating authentication
  challenges** and requires that provider terms be reviewed as part of
  milestone 1.
- **Terms can change unilaterally** (clause 23.1), so this posture is
  re-examined at each release.

## Decision

**The web transport is a first-class, supported transport. The operator is the
account owner and accepts the provider's terms risk for their own account.
MailBridge does not block on a legal ceremony, and the terms conflict is
stated once, plainly, in the operator-facing documentation.**

### What this means concretely

1. **The web transport is enabled for the operator's own accounts** and is a
   normal, supported mode. It is not a hidden or experimental path.
2. **Official protocol access is still preferred when it exists.** For a
   Premium account with POP3 and IMAP enabled, the IMAP transport is the
   better engineering choice: byte-exact MIME, bidirectional flags and moves,
   and no browser in the loop. The provider uses it by default. This is a
   capability and reliability preference, and it also keeps the account's
   traffic looking like ordinary client traffic, which is the lowest risk
   posture for the account.
3. **The restriction is documented, once, where the operator will meet it.**
   The README, the provider documentation and the dashboard's web transport
   section state that mail.com restricts automated webmail access, quote the
   relevant clauses, and point at the official IMAP, POP3 and SMTP alternative
   for Premium accounts. There is no separate blocking consent step and no
   recurring warning.
4. **Sending through the web surface is supported and enabled by default**,
   because sending and replying from the original address is an explicit
   acceptance criterion for the product. It is rate limited, individually
   configurable per account, and fully logged. Bulk or unattended sending is
   not a use case and is not offered.
5. **The deployment is a local, single-operator installation.** MailBridge is
   a self-hosted tool for the operator's own accounts. A hosted service
   acting for accounts the operator does not own is out of scope for the
   product.
6. **Automation detectability is treated as a reliability problem.** The
   browser layer supports the configuration options that make an automated
   session look and behave like an ordinary one, and the provider adapter
   keeps request volume at a level that does not attract attention. The
   configuration, the engine choice and the request budget are set out in
   [ADR-0010](ADR-0010-browser-posture.md), and the research behind it is in
   [research/browser-detection.md](../research/browser-detection.md).
7. **The lines that protect the account are kept, for the account's sake.**
   Authentication challenges are completed by the operator in a headed
   browser; MailBridge does not solve CAPTCHAs, does not bypass or
   automate a second factor, does not extract or store one-time-password
   secrets, and does not attempt to access accounts the operator does not
   own. Beyond the account-safety reason, a challenge-solving component is
   the single fastest way to get an account terminated and its archive
   deleted, which defeats the purpose of the project. The full set of kept
   lines, and the ones that are deliberately not kept, is in
   [ADR-0010](ADR-0010-browser-posture.md).
8. **The terms are re-read at each release**, and the date of the review is
   recorded in the provider documentation.

## Alternatives considered

**Block the web transport behind an explicit consent ceremony citing the
clauses.** Rejected. The operator is the account owner, the risk is theirs
and known, and a blocking ceremony adds a step to every account without
changing what the operator does.

**Ship only the official IMAP and SMTP transports and drop browser automation
for mail.com.** Rejected as the product's direction, retained as the
recommended configuration for any Premium account. It would leave free
accounts, which are the case where a bridge is strictly required, with no
local protocol access at all.

**Build a hosted, multi-tenant MailBridge service.** Out of scope for this
product. It is also the configuration that clause 8.1 most directly
addresses, and it changes the product from a personal tool into a service
with a different legal and security profile.

**Seek written permission from mail.com before shipping.** Not pursued for
the first release. It remains a reasonable step and is recorded here so that
it is a conscious omission rather than an oversight.

## Consequences

- The product does what it was built to do: a free mail.com account keeps
  working in Thunderbird or Outlook, and its mail can be forwarded
  elsewhere, with the provider's IMAP used instead whenever it is available.
- The operator carries the terms risk for their own account, and knows it.
- The operator's real risk is account loss, and the design is oriented toward
  minimising it: low request volume, no repeated logins, no bulk actions, no
  challenge solving, no aggressive retry, and a local archive that survives
  even if the provider eventually closes the account.
- A hosted or multi-user product built on this transport would need a
  separate legal and security review. That is a new product, not a
  configuration of this one.
- Because the webmail surface is undocumented and can change without notice,
  the provider adapter must fail loudly and pause rather than guess. That is
  a robustness requirement, not a compliance one, and it is in the provider
  design.

## Verification

- No automated test contacts a mail.com endpoint outside the live capture
  procedure the operator runs deliberately.
- The request budget is enforced in the provider adapter and covered by a
  test that asserts the rate ceiling and the stop-after-N-failures behaviour.
- The archive contains no evidence that a challenge was bypassed: the only
  path to an authenticated session is a session the operator established.

## 6. Amendment record

The maintainer was presented with the findings above, including the clause
conflict and the fact that official protocol access is Premium only, and
decided on 2026-12-20 that the web transport is to be built as a first-class
capability for the operator's own free-tier account, with the protocol
transport also built for accounts that have it, and with the technical
measures needed to keep the automated session working. The Proposed version of
this record, which would have made the web transport an opt-in mode behind a
recorded consent, is superseded by this one.
