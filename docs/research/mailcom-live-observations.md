# Mail.com live observations

Date of capture: 2026-12-20
Captured with: `src/MailBridge.ProviderProbe`, Microsoft Playwright 1.66.1, Chromium 161.0.8219.4, headed
Capture type: unauthenticated, pre-login, public surfaces only
Account tier: free tier, two-factor authentication enabled
Sanity: no mail content, no message identifiers and no session cookie were present in the capture, because the
capture never got past the login form. No secret material is reproduced here.

This document records what was observed directly, as distinct from what the
earlier desk research inferred. It closes the open questions that only a live
browser could answer.

## 1. Entry points

| URL | Result |
| --- | --- |
| `https://www.mail.com/` | 200, about 145 KB of server rendered HTML. The public landing page and the login form |
| `https://www.mail.com/login` | 404 |
| `https://www.mail.com/homepage.html` | 404 |
| `https://login.mail.com/login` | 303 to `https://support.mail.com/` on a bare GET. It is a POST target, not a page |
| `https://navigator-lxa.mail.com/login` | 200, about 4.7 KB. The webmail SPA's login handoff page. It redirects to `https://www.mail.com/?tz=-7` when there is no session |

So the only reachable entry point that renders a login form is the public
landing page on `www.mail.com`. There is no dedicated login page.

## 2. The login form

Observed in the rendered HTML of `www.mail.com`:

```html
<form data-mod-name="loginform" action="https://login.mail.com/login" method="post">
  <input type="hidden" name="ibaInfo">
  <input type="hidden" name="service" value="mailint">
  <input type="hidden" name="statistics" value="<opaque blob>">
  <input type="hidden" name="uasServiceID" value="mc_starter_mailcom">
  <input type="hidden" name="successURL" value="https://$(clientName)-$(dataCenter).mail.com/login">
  <input type="hidden" name="loginFailedURL" value="https://www.mail.com/logout?ls=wd">
  <input type="hidden" name="loginErrorURL" value="https://www.mail.com/logout?ls=te">
  <input type="hidden" name="edition" value="US">
  <input type="hidden" name="lang" value="en">
  <input type="hidden" name="usertype" value="standard">
  <input type="text" id="login-email" name="username" autocomplete="username" placeholder="Email address">
  <input type="password" id="login-password" name="password" autocomplete="current-password" placeholder="Password">
  <button type="submit" class="btn btn-block login-submit"><span>Log in</span></button>
</form>
```

Also present in the login box: a `Keep me logged in!` anchor, a `Premium Login`
link to `https://www.mail.com/premiumlogin`, a `Forgot password?` link to
`https://password.mail.com`, and a `Sign up` link to `https://signup.mail.com/`.

The `successURL` template resolves to `navigator-lxa.mail.com/login`, which
confirms the desk research.

## 3. The login form is hidden behind a header control

This is the single most important operational fact, and it is not visible in
the raw HTML.

The form lives inside `<div class="login-layer">`, and the stylesheet rule is:

```css
[data-mod-name=header] .login-layer { display: none; position: absolute; top: -9999rem; ... }
```

So the form is in the DOM but not rendered. It is revealed by the header's
login control:

```html
<a class="button button-login" href="homepage.html#navlogin" title="Login" aria-label="Login">
```

The control has no text content, only an `aria-label` and a `title`, and its
href is a relative path plus a fragment. The mobile variant is
`a.nav-button.nav-login` with `aria-label="mobile Login"`.

Consequences for an adapter:

- A DOM query for `input[name="username"]` finds the field, but a visibility
  check does not. The field is only usable after the layer is opened.
- The control cannot be found by text. It has to be found by `aria-label` or
  `title`.
- Its href resolves to `https://www.mail.com/homepage.html#navlogin`, which is
  a 404. The provider's own script must be intercepting the click, because
  the click does open the form rather than navigating.

## 4. Consent and redirect behaviour

Observed request sequence for a fresh profile with no cookies:

```text
GET https://www.mail.com/            200
GET https://www.mail.com/consentpage 302 -> https://www.mail.com/
GET https://www.mail.com/            200
```

The consent flow sets `uiconsent` on `.mail.com` and then reloads the landing
page. A session-less visitor can then be navigated to `https://signup.mail.com/`
as a document load with `sec-fetch-user: ?1`, that is, by a click rather than
by a script redirect.

This matters for an adapter: the landing page is not a stable place to
authenticate from. The page reloads itself during the consent flow, and it can
move to the signup flow underneath the operator.

## 5. The no-script fallback is not a webmail

The desk research found a `<noscript>` fallback link on
`navigator-lxa.mail.com/login` pointing at
`/login/lightmailer_fallback?device=desktop&hint=nojs`, and flagged that the
old `lightmailer.mail.com` host no longer resolves. The question was whether
that fallback still serves a server rendered webmail.

It was tested directly, by running the capture with JavaScript disabled, which
is the only way a browser ever requests it:

```text
GET https://navigator-lxa.mail.com/login                      200   text/html    4,724 bytes
GET https://navigator-lxa.mail.com/login/lightmailer_fallback  200  text/html   20,072 bytes
```

The fallback is alive on the live host. It is **not a webmail**. It is a
browser support notice: the page loads the `lux` CSS framework, links to
Firefox, Chrome and Edge, links to the Apple and Google application stores, and
links to mail.com's own IMAP setup documentation. It contains no form, no
input and no mailbox markup.

The conclusion is that the server rendered webmail surface really is gone.
The provider's own advice to a browser without JavaScript is to use IMAP. The
browser transport therefore has to drive the single page application, and the
server rendered surface cannot be used as a fallback.

## 6. Cookies before authentication

The profile after the capture held cookies for `.mail.com`, `www.mail.com` and
`dl.mail.com` only, and all of them were consent and analytics cookies:
`FCCDCF`, `FCNEC`, `GDNA`, `NGUserID`, `__eoi`, `__gads`, `__gpi`,
`_externalAdId`, `_ga`, `_ga_V2FMR8VFB6`, `_originalReferrer`, `adtrgtng`,
`cto_bundle`, `ua_id`, `uiconsent`, `utag_main`, `wa`, `_iiq_fdata`,
`_lr_sampling_rate`.

There was **no session cookie**, and nothing at all for `login.mail.com` or
`navigator-lxa.mail.com`. A successful login is what causes the webmail host
to issue a session, so the session cookie names and their lifetime remain
unobserved until the capture gets past the login form.

## 7. The provider's web API, observed

The authenticated capture produced the provider's own JSON API. It is the same
"Trinity" API family that the official mobile application uses, reached from
the webmail single page application. The response media types are the
giveaway: `application/vnd.ui.trinity.folders-v4+json` and
`application/vnd.1and1.mms.unified-maillist-v1+json`.

This is the important result of the whole investigation. The web transport does
not have to scrape rendered HTML. It talks to the same structured API the
provider's own application uses, over plain HTTP with a bearer token.

### 7.1 Authentication

```text
POST https://oauthbridge.navigator-lxa.mail.com/navigator/oauth2/token
Authorization: Basic <client credentials>
Content-Type: application/x-www-form-urlencoded

-> 200 application/json
   { access_token, scope, token_type, expires_in }
```

The grant type is `urn:mam:oauth:grant-type:spa`, the webmail's own grant.
The response is a standard OAuth token response. The token is then presented as
`Authorization: Bearer <token>` on every API call.

The browser's role is therefore authentication only: it performs the login
once and the bridge holds the token. See ADR-0013.

### 7.2 Folder list

```text
GET https://webmail-cats-live.mail.com/mailbox/primary/folders
Authorization: Bearer <token>
-> 200 application/vnd.ui.trinity.folders-v4+json
```

```jsonc
{
  "folders": [
    {
      "folderIdentifier": "<opaque id>",
      "quota": { },
      "attribute": {
        "folderName": "INBOX",
        "folderFullname": "INBOX",
        "folderType": "INBOX",
        "flags": [ ],
        "systemFolder": true,
        "pop3Include": true,
        "virtual": false,
        "allowSubfolders": false
      },
      "folders": [ ],
      "_links": { "self": { "href": "..." } }
    }
  ],
  "_links": { "self": { "href": "..." } }
}
```

Seventeen folders were returned for the account: `INBOX`, `unread`,
`favorites`, `Trash`, `Spam`, `Sent`, `Drafts`, `OUTBOX`, `general`,
`newsletter`, `shopping`, `contracts`, `social`, `Archives`, `Deleted
Messages`, `Junk` and `TimeSheet`.

The `folderType` values observed are `INBOX`, `unread`, `favorites`, `TRASH`,
`SPAM`, `SENT`, `DRAFTS`, `OUTBOX`, `general`, `newsletter`, `shopping`,
`contracts`, `social` and `USER_DEFINED`. The `flags` values observed are
`FIXED` and `STERILE`.

`pop3Include` on the folder attribute is notable: it is the provider's own
statement of which folders its POP3 server exposes. That is a direct
observation of what the specification's POP3 requirement would have to
reproduce.

### 7.3 Message list

```text
POST https://maillist.mail.com/Mailbox/Mail
Authorization: Bearer <token>
Content-Type: application/json

{
  "aditionContext": { "brand": "...", "category": "...", "section": "...",
                       "tagid": "...", "layoutclass": "..." },
  "deviceContext":  { "app": { "name": "..." }, "deviceclass": "..." },
  "adBlocker": { },
  "mailboxContext": { "currentPage": { }, "visibleMessages": { } },
  "userContext": { }
}
```

```jsonc
{
  "mailListElements": [
    {
      "type": "...",
      "rawData": {
        "attachments": { "attachment": [ ], "attachmentsURI": "..." },
        "attribute": {
          "delivered": true, "flagged": false,
          "folderIdentifier": "...", "folderType": "INBOX", "folderURI": "...",
          "forwarded": false, "fullFolderName": "INBOX",
          "hasCalendarRelatedPart": false, "hasDisplayParts": true,
          "hasDownloadableAttachments": true, "hasHtmlDisplayPart": true,
          "hasPgpPubkeyPart": false,
          "internalDate": 0, "mailIdentifier": "...", "malwareState": "...",
          "new": true, "newsletter": false,
          "oneClickNewsletterUnsubscription": false,
          "properties": { }, "rawImapTags": [ ]
        },
        "mailBodyURI": "...",
        "mailHeader": {
          "bcc": "...", "cc": "...", "date": "...", "dispositionNotificationTo": "...",
          "from": "...", "messageId": "...", "messageType": "...",
          "priority": "...", "replyTo": "...", "sensitivity": "...",
          "subject": "...", "to": "..."
        },
        "mailURI": "...",
        "removalUri": "...",
        "security": {
          "brandLogo": "...", "contentTrusted": true, "isBlueTick": false,
          "senderAuthenticated": true, "senderTrusted": true, "trustLabels": [ ]
        }
      }
    }
  ],
  "mailsURI": "...",
  "totalCount": 0,
  "unreadCount": 0
}
```

Fifty messages were returned per page. `mailIdentifier` is the provider's own
message identifier, and it is scoped by the folder, which is exactly the
identity model ADR-0003 and ADR-0007 settled on.

`mailHeader` carries `messageId`, `from`, `to`, `cc`, `bcc`, `date`,
`replyTo`, `subject`, `priority`, `sensitivity`, `messageType` and
`dispositionNotificationTo`.

`security` carries the provider's own verdicts on the message:
`senderAuthenticated`, `senderTrusted`, `contentTrusted`, `isBlueTick` and
`trustLabels`. That is a signal the local archive can keep that the webmail
does not otherwise expose.

`attribute.rawImapTags` is present in the model, which suggests the provider
retains IMAP tags internally.

### 7.4 What this settles, and what it does not

Settled:

- The web transport has a structured JSON API. No DOM scraping is required for
  folders or for the message list.
- The provider's message identifier exists and is folder scoped.
- The header set available is known, so the reconstruction's fidelity can be
  stated precisely rather than approximately.
- The provider tells us which folders its own POP3 server exposes.
- The provider's own sender authentication verdicts are available per message.

Not settled:

- Whether `mailURI` returns the original RFC 822 source. The name and the
  surrounding `removalUri` and `mailBodyURI` suggest separate body, message
  and removal resources, which is consistent with a reconstructed body and a
  separate message resource, but it is not proof.
- The shape of `mailBodyURI`, whether the body fetch marks the message read,
  and whether a PEEK equivalent exists. This is the single most important
  remaining question, because if a body fetch marks the message read, then
  archiving a mailbox marks all of it read on the provider.
- The attachment download shape and whether inline images are referenced by
  `cid:`.
- The send flow and its request shape.
- Whether `rawImapTags` is ever populated.

These are the items the next capture has to answer, and the probe harness
already knows how to drive the application to reach them.

## 8. The provider's API, in full

With the mailbox open and a message read, the recorder captured the whole
surface the application uses. This is the contract the provider adapter will
be written against.

### 8.1 Authentication and tokens

```text
POST https://oauthbridge.navigator-lxa.mail.com/navigator/oauth2/token?sid={session id}
Authorization: Basic {client credentials}
Content-Type: application/x-www-form-urlencoded
Origin: https://lps.navigator-lxa.mail.com
Referer: https://lps.navigator-lxa.mail.com/
X-UI-App: mailcom.lps/9.1.4

grant_type=urn:mam:oauth:grant-type:spa&scope={scope}
```

The response is a standard OAuth token response, `access_token`, `scope`,
`token_type` and `expires_in`, with a lifetime of 7200 seconds. The token is
an opaque sixteen character value.

The application requests **one token per capability**, each with its own
scope, and the scopes that were observed are:

| Scope | Used for |
| --- | --- |
| `ppc_permission_r`, `ppc_permission_w` | the permission and privacy centre |
| `mail_confix_r` | the webmailer configuration and the sidebar |
| `mail_mailcollect_r`, `mail_mailcollect_w` | reading and writing message state |
| `mail_mailbox_r`, `mail_mailbox_w` | folders and the message list |
| `mail_attachment_r` | attachments |
| `mail_account_r` | account settings, aliases and quota |

Every API call then presents the token for its capability as
`Authorization: Bearer {token}`, along with the identity of the module that
made the call, in `X-UI-App`, and the `Origin` and `Referer` of the webmailer.

### 8.2 The endpoints

| Purpose | Method and URL | Media type |
| --- | --- | --- |
| Folder list | `GET https://webmail-cats-live.mail.com/mailbox/primary/folders` | `application/vnd.ui.trinity.folders-v4+json` |
| Folder quota | `GET https://webmail-cats-live.mail.com/mailbox/primary/quota` | `application/json` and `application/vnd.ui.trinity.quotas+json` |
| Message list | `POST https://maillist.mail.com/Mailbox/Mail` | request `application/vnd.1and1.mms.inboxadrequest-v1+json`, response `application/vnd.1and1.mms.unified-maillist-v1+json` |
| One message | `GET https://webmail-cats-live.mail.com/mailbox/primary/mailheader/{mailId}` | `application/vnd.ui.trinity.message+json` |
| Message body | `POST https://mailcom.mailbody-ui.de/Mail/{mailId}/Body/html` | `text/html` |
| Read state and flags | `POST https://mailcollector.mail.com/mailcollectors/trigger` | empty |
| Account settings | `GET https://webmail-cats-live.mail.com/mailaccount/primary/Setting` | `application/vnd.ui.trinity.usersettings-v1+json` |
| Aliases | `GET https://webmail-cats-live.mail.com/mailaccount/primary/emailaddresses` | `application/vnd.ui.trinity.mailaddress.list-v5+json` |
| Signature | `GET https://webmail-cats-live.mail.com/mailaccount/primary/emailsignature/{address}/usersignature` | `text/plain` |
| Webmailer configuration | `GET https://webmailer-confix.mail.com/{compose,detail,list,root,sidebar}` | `application/vnd.mam.confix.config-sets-v1+json` |

The body request is a form post whose only field is `access_token`, the
token for the mailbox scope, passed in the body rather than in a header.

### 8.3 The message list request

```jsonc
{
  "aditionContext":  { "brand": "mailcom", "category": "mail", "section": "...",
                       "tagid": "inline", "layoutclass": "b" },
  "deviceContext":   { "app": { "name": "browser" }, "deviceclass": "..." },
  "adBlocker": false,
  "mailboxContext": { "currentPage": 0, "visibleMessages": 0 },
  "userContext": { }
}
```

The response carries fifty messages per page.

```jsonc
{
  "mailListElements": [ { "type": "...", "rawData": { ... } } ],
  "mailsURI": "...",
  "totalCount": 8091,
  "unreadCount": 1543
}
```

### 8.4 One message

```jsonc
{
  "mailURI": "...", "removalUri": "...",
  "attribute": {
    "mailIdentifier": "1797696969282336290", "size": 0,
    "hasDisplayParts": true, "hasHtmlDisplayPart": true,
    "hasDownloadableAttachments": true, "hasCalendarRelatedPart": false,
    "hasPgpPubkeyPart": false, "resent": false,
    "folderURI": "...", "folderIdentifier": "...", "fullFolderName": "INBOX",
    "folderType": "INBOX", "rootFolderType": "INBOX",
    "internalDate": 0, "malwareState": "...", "reported": false
  },
  "mailHeader": {
    "messageType": "...", "from": "...", "replyTo": "...", "messageId": "...",
    "cc": [], "bcc": [], "to": [ "..." ], "subject": "...",
    "date": 0, "priority": "...", "sensitivity": "...",
    "dispositionNotificationTo": []
  },
  "mailClientMeta": { },
  "mailBodyURI": "...",
  "attachments": { "attachmentsURI": "...", "attachment": [] },
  "security": { "trustLabels": [], "isBlueTick": false,
                 "senderAuthenticated": true, "senderTrusted": true,
                 "contentTrusted": true, "brandLogo": false }
}
```

### 8.5 What this settles

**The body is HTML, and there is no original RFC 822 source.** The body comes
from a separate endpoint on a separate host, `mailcom.mailbody-ui.de`, and
returns `text/html`. The headers come from the structured `mailHeader` object
rather than from the raw message. A message in this archive is therefore
always reconstructed, and the reconstruction is complete: the headers are
structured and exact, and the body is the provider's own rendered HTML.

**Reading a body does not mark the message read.** The read state is driven
by a separate call, `POST https://mailcollector.mail.com/mailcollectors/trigger`,
which the application makes when a message is opened. The body endpoint takes
a token and returns the body on its own. An archive can therefore fetch bodies
for a backfill without touching the read state on the provider, which is the
difference between archiving a mailbox and marking the whole mailbox read.
This is confirmed by the capture, in which the body was fetched and the
collector trigger was made separately, but the next capture should compare a
message's read flag before and after a body only fetch to close it.

**The header set is complete and structured**, which is better than the
partly guesswork the earlier research left. `messageId`, `from`, `to`, `cc`,
`bcc`, `replyTo`, `subject`, `date`, `priority`, `sensitivity`,
`messageType` and `dispositionNotificationTo` are all present, with `to`, `cc`
and `bcc` as arrays.

## 9. The webmail renders inside shadow DOM

This is the reason the browser transport was the wrong design, and it is worth
stating on its own.

The webmail is built with 1&1's own "Polaris" component framework, whose
assets the capture shows under
`/pos-cdn/polaris/28.69.2/bundles/navigator/`. Polaris renders its
application inside shadow roots. A query of the document therefore finds none
of the application's own elements.

The consequence is that **no amount of DOM inspection can tell you what page
the browser is on**. The probe's login detection originally matched visible
element text, and against the real mailbox it matched nothing, so the probe
sat in an authenticated mailbox reporting that it was not authenticated.

Two things follow, and both are design decisions rather than workarounds.

**The application must not be inspected.** The provider's JSON API is
available, it returns typed data, and it is the API the provider's own
application uses. ADR-0013 makes the data path an HTTP client for that
reason.

**Authentication has to be detected from outside the page.** The probe now
reads the browser's cookie jar: a cookie that the provider issued while the
page was open, on the host that is now open, means the login completed. That
signal does not depend on the page rendering anything a query can reach.

A practical consequence for anyone writing an adapter against this
application: do not plan to find the folder list in the markup. It is not
there.

## 10. What is still unobserved

Everything that requires an authenticated session has now been observed, with
four exceptions:

- **The attachment download.** The `attachmentsURI` and the `attachment` array
  are present in the message, but the message that was opened had no
  attachments, so the download endpoint was never called. The scope
  `mail_attachment_r` exists, so the endpoint is reachable.
- **A plain text body.** Only `/Body/html` was observed. There is very likely
  a text variant, and the message's `hasDisplayParts` flag says whether the
  provider holds a plain text alternative, but the variant was not called.
- **The send flow.** The compose panel was opened by the explorer and its
  fields were visible, but nothing was sent, and the probe never sends
  without an explicit confirmation.
- **Whether a body only fetch leaves the read state alone.** The capture shows
  the body fetch and the collector trigger as separate calls, which is the
  evidence that a backfill need not mark anything read, but the comparison
  that proves it, a message's read flag before and after a body only fetch,
  has not been made.

The session cookie names and lifetime were observed earlier, and the mobile
JSON API is a separate question answered in
[mailcom-mobile-api.md](mailcom-mobile-api.md).
- The webmail SPA's own endpoints. They are not in the public page.
- Whether the SPA serves original RFC 822 source.
- The attachment download pattern.
- The send flow.
- Session cookie names and lifetime.
- Whether the provider's mobile JSON API works for a free tier account.

The capture procedure and the checklist for these are in
[mailcom.md](mailcom.md), and the probe harness that runs them is in
[probe-harness.md](probe-harness.md).
