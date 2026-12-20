# ADR-0001: Record format for architecture decision records

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer

## Context

MailBridge touches many areas that are individually defensible but collectively
expensive to change: how the process is composed, where state lives, where the
provider boundary sits, how mail protocols are implemented, how credentials are
protected. Each of these has several plausible answers, and the specification
for this project explicitly asks for documented rationale and for unresolved
decisions to be surfaced rather than silently chosen.

Without a fixed format, decisions end up scattered across chat, commit
messages and the middle of design documents, and the reasoning behind a choice
is lost once the choice stops being obvious.

## Decision

Architecture decision records use a fixed, minimal format.

### File layout

```text
docs/decisions/
  README.md              Index of all records
  NNNN-short-slug.md     One file per decision, zero padded to four digits
```

### Required sections

Each record contains, in this order:

1. **Title.** A short noun phrase stating the decision, not the topic.
2. **Status.** One of `Proposed`, `Accepted`, `Deprecated`, `Superseded by ADR-NNNN`.
3. **Date.** The date the record reached its final status.
4. **Decision owners.** Who accepted the decision.
5. **Context.** The forces at play. What made this a decision rather than an
   implementation detail. Facts only, each traceable to a research document or
   an observation.
6. **Decision.** What is being done, stated in the active voice.
7. **Alternatives considered.** Every serious alternative, with the reason it
   was not chosen. An alternative that was not seriously considered is not
   listed.
8. **Consequences.** What becomes easier, what becomes harder, what is now
   forbidden, and what must be revisited later.
9. **Verification.** How the decision is checked, and by what artifact or test.

### Rules

- Records are immutable once `Accepted`. A change of mind is a new record whose
  status of the old one becomes `Superseded by ADR-NNNN`.
- The Context section may only contain facts that are `VERIFIED` or
  `CROSS-REFERENCE` in the research documents. Anything else must be labelled
  `OPEN` and moved out of the decision into an open question.
- A record that depends on a decision that has not been made yet is `Proposed`
  and must say so.
- Numbers are never reused. A withdrawn proposal keeps its number.

### Relationship to the specification

The project specification is a requirements document, not evidence. Where the
specification makes a factual claim about a provider or a library, that claim
is verified and the result is written into the research documents. Where the
specification and reality disagree, reality wins and the discrepancy is
recorded here.

## Consequences

- Every architectural choice has a written rationale that survives the author.
- Reviewing the decision directory gives an accurate picture of why the system
  looks the way it does, without reading the whole commit history.
- The cost is that decisions must actually be written down. A decision taken
  in chat and implemented immediately is a process failure, because the
  specification asked for the rationale to exist.
- Research documents can be revised as evidence improves. Decision records
  cannot, which is exactly the point: they record what was believed to be true
  at a specific moment, with a date attached.

## Verification

- Every ADR file contains all nine sections in the required order.
- `docs/decisions/README.md` lists every record with its status.
- No ADR contains the word "probably", "might work" or similar hedging about a
  fact, unless the fact is inside an explicitly labelled `OPEN` item.
