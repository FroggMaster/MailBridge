# mail.com research for MailBridge

Research date: 2026-12-20
Author: Explorer subagent
Status: desk research plus unauthenticated first-hand probes. No account was used, no login was attempted, no mail was sent.

## 0. Scope, method and confidence legend

Scope: mail.com consumer webmail (mail.com, email.com and the other domains in the mail.com family) as operated by 1&1 Mail & Media Inc. (formerly GMX Internet Services Inc.), per mail.com Terms section 1.4. GMX and WEB.DE share the same platform family but were not researched here except where a cross-reference project covered them.

Method:
- Official pages: mail.com marketing pages, support.mail.com Help Center, mail.com General Terms and Conditions, mail.com robots.txt.
- Unauthenticated first-hand probes from the research machine on 2026-12-20 (DNS lookups, TCP connects, plain HTTP GET/HEAD, public HTML inspection). Recorded in Appendix C.
- Cross-reference: public open-source projects and community posts that talk to mail.com web or app endpoints. Recorded as CROSS-REFERENCE only, never as verified behaviour.

Confidence legend used throughout:

| Label | Meaning |
|---|---|
| VERIFIED | Stated in official mail.com / 1&1 documentation or legal terms, or directly observed first-hand on 2026-12-20 (Appendix C). |
| CROSS-REFERENCE | Read in third-party open-source code or community write-ups. Second-hand. Not confirmed by mail.com. |
| INFERRED | Reasoned from evidence but not directly observed. |
| UNVERIFIED | Asserted or guessed without a supporting source. Must be checked live. |
| UNKNOWN | No information found. |

---

## 1. Executive summary

- Official IMAP, POP3 and SMTP are a paid feature. mail.com states plainly that "the use of POP, IMAP and SMTP are mail.com Premium features only" (VERIFIED: support.mail.com/pop-imap/imap/imap.html, support.mail.com/pop-imap/toggle.html, support.mail.com/account/managing/export-data.html). Free accounts have webmail and the mail.com Mail app only. This is the single most decision-relevant finding: the mail.com bridge is not a convenience layer over an existing free protocol, it is the only way a free account gets a local IMAP/POP3/SMTP view.
- Even on Premium, POP3/IMAP is off by default, must be switched on in Settings > POP3 & IMAP, and is switched off again automatically after a long period of non-use for security (VERIFIED: support.mail.com/pop-imap/toggle.html).
- Server data (Premium): imap.mail.com:993 SSL/TLS, pop.mail.com:995 SSL/TLS, smtp.mail.com:587 STARTTLS or 465 SSL. Auth is full email address plus account password; SMTP authentication is required and SMTP-after-POP is not supported (VERIFIED: support.mail.com/pop-imap/setup-emailprogram-fails.html, support.mail.com/pop-imap/imap/outlook.html, support.mail.com/pop-imap/pop3/outlook.html). All five ports answered from the research machine (Appendix C).
- There is no public mail.com consumer developer API. No "mail.com API" or "mail.com Business API" was found in official sources. The hostname emailapi.mail.com does not resolve (VERIFIED first-hand, Appendix C). The only official machine access is POP3/IMAP/SMTP on Premium.
- The official data-portability answer is POP3 (Premium). Personal data (CSV), contacts and organizer export are also offered (VERIFIED: support.mail.com/account/managing/export-data.html). mail.com does not document an in-webmail "export mailbox" or "download original .eml" feature.
- The webmail login is a classic form POST: www.mail.com renders a form[data-mod-name="loginform"] whose action is https://login.mail.com/login (method POST, fields username and password plus hidden service, statistics, successURL, loginFailedURL, loginErrorURL, edition, lang, usertype, uasServiceID). The hidden successURL is https://$(clientName)-$(dataCenter).mail.com/login, which resolves to navigator-lxa.mail.com/login (VERIFIED first-hand: Appendix C; consistent with CROSS-REFERENCE mailcom-api).
- The logged-in webmail is served from navigator-lxa.mail.com (URL shape /mail?sid=..., CROSS-REFERENCE), a "navigator" SPA in the GMX/mail.com platform family. Its internal JSON endpoints are not documented anywhere I could find (UNVERIFIED). navigator-bs.mail.com (the backup data-centre host used by the Lightmailer flow) and lightmailer.mail.com no longer resolve in public DNS as of 2026-12-20 (VERIFIED first-hand and via Cloudflare DoH), so the "no-JavaScript Lightmailer" HTML endpoints described by two open-source projects (July/August 2026) appear to be stale.
- A separate mobile-app JSON/SSE API ("Trinity") exists on hsp2.mail.com and is documented only by an unofficial TypeScript SDK (CROSS-REFERENCE: tanu360/maildotcom-sdk). hsp2.mail.com is alive and returns 401 application/problem+json without a token (VERIFIED first-hand). Using it requires an embedded Android app OAuth client id/secret and an app User-Agent spoof. MailBridge should not use it (section 7).
- Web and mobile surfaces expose rendered HTML bodies, extracted text, attachment downloads, read/unread, star, move, trash, delete, drafts, send, folders, search and aliases, but no raw RFC822 source field was found in any cross-reference source (CROSS-REFERENCE, leaning "not available"; needs live confirmation). Header visibility in the web UI is limited to a Properties/info popup (CROSS-REFERENCE). MailBridge must therefore reconstruct MIME and declare the fidelity loss (section 6).
- Compliance risk is material. mail.com Terms 8.7 prohibits using "scripts, robots, web crawlers, or similar type of programs or applications" to misuse or overburden the service; 8.1 says only the account holder may use the account and forbids authorising a third party to access it on the holder's behalf; 4.2.5.1(iii) forbids reverse engineering the mail.com software (VERIFIED: www.mail.com/company/terms). A local, single-owner bridge that automates the user's own webmail is in tension with 8.7 and arguably with the Premium paywall, even though it is the user's own mailbox. The product must treat this as an explicit, user-visible choice and must not bypass CAPTCHA/MFA, spoof fingerprints, use app-internal credentials, or circumvent quotas (section 7).

---

## 2. Official access matrix

Legend for columns:
- "Official IMAP/SMTP": documented mail.com protocol access. All of it is Premium-only and off by default until toggled.
- "Web UI": capability visible in mail.com webmail per official help pages or cross-reference observation.
- "API": unofficial JSON surfaces seen in cross-reference code (mobile Trinity API and the web settings/CATS endpoints). "n/a" means no public API is documented. None of the API column is supported by mail.com for third-party use.

| Capability | Official IMAP/SMTP | Web UI | API (unofficial, CROSS-REFERENCE) | Notes + source |
|---|---|---|---|---|
| Folders list | Yes (IMAP LIST) | Yes | Mobile: GET {mailbox}/folders. Lightmailer: GET /folderlist (stale) | Inbox, Spam/Junk, Sent, Trash/Deleted, Drafts, custom folders (folder keys in mailcom-api helpers.go). Sources: CROSS-REFERENCE mailcom-api, maildotcom-sdk. |
| Folder create | Yes (IMAP CREATE) | Yes (wrench menu / new folder) | Mobile: POST {mailbox}/Folder (Accept folder-v2, Content-Type folder.create) | CROSS-REFERENCE maildotcom-sdk client.ts L338. |
| Folder rename | Yes (IMAP RENAME) | Yes | Mobile: POST {mailbox}/Folder/{id} (folder.update) | CROSS-REFERENCE maildotcom-sdk L363. |
| Folder delete | Yes (IMAP DELETE) | Yes | Mobile: DELETE {mailbox}/Folder/{id}; folder expiry via setExpireDays | CROSS-REFERENCE maildotcom-sdk L376. Expiry maps to the web "storage time" feature (VERIFIED web feature: support.mail.com/email/folders/storagetime.html). |
| Message list / pagination | Yes (IMAP FETCH, UID ranges) | Yes | Mobile: POST {mailbox}/Mail/Query (mailquery MIME); GET {mailbox}/Folder/{id}/Mail?params | CROSS-REFERENCE maildotcom-sdk L394, L427. Pagination parameters not inspected (UNVERIFIED). |
| Message detail | Yes (IMAP FETCH headers/text) | Yes | Mobile: GET {mailbox}/Mail/{id}/Body?absoluteURI=false (Accept text/vnd.ui.insecure+html or text/plain); POST /Mail/bodypreviews (SSE) | CROSS-REFERENCE maildotcom-sdk L521, L538. |
| Raw MIME / RFC822 source | Yes (IMAP BODY[], BODY.PEEK[]) | Not documented. Only a Properties/headers popup seen in third-party how-tos | Not found in the mobile SDK | CROSS-REFERENCE: Cordial how-to (mail.com webmail "i" icon shows headers); mailcom-api parses "Properties" on Lightmailer detail. No raw-source field observed. Live check required (section 9). |
| Attachments | Yes (IMAP MIME parts) | Yes | Mobile: GET {mailbox}/Mail/{id}/Attachment/{attachmentId} ("original download"), plus thumbnail variant | CROSS-REFERENCE maildotcom-sdk L714, L710. Attachment metadata travels in message JSON. |
| Inline images | Yes | Yes (remote content is blocked until user allows it; VERIFIED support.mail.com/email/settings/externalcontent.html) | Unknown | Inline CID handling unknown. Live check required. |
| Read / unread | Yes (IMAP \Seen) | Yes | Mobile: POST {mailbox}/MailBatchUpdate; note getBody() marks read by default | CROSS-REFERENCE maildotcom-sdk L118, L521. |
| Flag / star | Yes (IMAP \Flagged) | Yes (star) | Mobile: MailBatchUpdate star/unstar; markSpam/markNotSpam | CROSS-REFERENCE maildotcom-sdk L120-L123, L639. |
| Move between folders | Yes (IMAP MOVE/COPY+EXPUNGE) | Yes | Mobile: MailBatchUpdate moveToFolder | CROSS-REFERENCE maildotcom-sdk L660. |
| Trash | Yes (Trash folder) | Yes (default storage time 1 day, customizable; VERIFIED support.mail.com/email/organizing-and-searching/trash.html) | Mobile: moveToTrash; emptyTrash = DELETE {mailbox}/Folder/TRASH/Mail?absoluteURI=false&moveToTrash=false | CROSS-REFERENCE maildotcom-sdk L672, L694. |
| Delete (permanent) | Yes (IMAP EXPUNGE) | Yes (delete in Trash / empty Trash; permanently deleted mail is unrecoverable; VERIFIED) | Mobile: POST {mailbox}/MailBatchDelete | CROSS-REFERENCE maildotcom-sdk L683. |
| Drafts | Yes (IMAP Drafts folder, APPEND) | Yes | Mobile: POST {mailbox}/Folder/DRAFTS/Mail; POST {mailbox}/Mail/{draftId}; delete | CROSS-REFERENCE maildotcom-sdk L603, L623. |
| Compose | n/a (client-side) | Yes | Mobile: Mailsubmission with minimalmailmessage payload (SSE response with success/error events) | CROSS-REFERENCE maildotcom-sdk L794-L805, sse.ts. |
| Send | Yes (SMTP smtp.mail.com:587 STARTTLS or 465 SSL, auth required; VERIFIED) | Yes | Mobile: POST {mailbox}/Mailsubmission (SSE); reply/forward helpers | CROSS-REFERENCE maildotcom-sdk L1084. Web SPA send request path UNVERIFIED. |
| Sent folder retrieval | Yes (IMAP Sent) | Yes | Mobile: folder list plus Mail/Query | CROSS-REFERENCE maildotcom-sdk. |
| Replies / forward | n/a (client composes) | Yes | Mobile: reply()/forward() build a payload from originalMail | CROSS-REFERENCE maildotcom-sdk GUIDE.md. |
| Search | Yes (IMAP SEARCH) | Yes (search box) | Mobile: Mail/Query with mailquery MIME; SDK escapes literal ":" in search text | CROSS-REFERENCE maildotcom-sdk README. Server-side search operator syntax UNVERIFIED. |
| Labels | No (IMAP keywords exist but mail.com uses folders) | No label UI documented; filters move mail into folders (VERIFIED mail.com/mail/) | Not seen | Treat as folders, not labels. UNKNOWN whether IMAP keywords are supported. |
| Contacts | No documented CardDAV; IMAP/SMTP have no contact store | Yes (Address Book, import/sync, CSV export; VERIFIED support.mail.com/account/managing/export-data.html) | Not in mobile SDK. Host AddressBook.navigator-lxa.mail.com seen in 2020 community list (CROSS-REFERENCE) | Out of scope unless maintainer wants contacts. |
| Account settings | n/a | Yes (Settings, POP3 & IMAP toggle, Manage Sessions, 2FA, folder storage time) | Mobile: massrv /MailAccount/accountId/Quota, /Setting, emailaddresses; web: settings-cats.mail.com /mailaccount/... | CROSS-REFERENCE maildotcom-sdk client.ts L227-L228, web-aliases.ts. |
| Aliases | n/a | Yes (up to 10 addresses on free; VERIFIED mail.com/mail/) | Mobile: list aliases, update display name. Web CATS addon: create/delete/default sender | CROSS-REFERENCE maildotcom-sdk README + web-aliases.ts. |
| Filter rules | n/a | Yes (VERIFIED mail.com/mail/) | Not seen | Web UI only, unless a SPA endpoint is found live. |
| 2FA | Not documented as separate from password login | Yes (TOTP authenticator app, 6-digit code; VERIFIED support.mail.com/security/2fa/) | Unknown for mobile OAuth | No app-specific passwords documented in pages reviewed (UNKNOWN). See section 4. |

---

## 3. Web application architecture observations

### 3.1 Public entry points and hosts

| Host | Role | Evidence | Confidence |
|---|---|---|---|
| www.mail.com | Marketing site plus login form; also hosts /logout?ls=wd and /logout?ls=te targets | First-hand (Appendix C); hidden fields loginFailedURL/loginErrorURL | VERIFIED |
| login.mail.com | Login endpoint. POST /login accepts the login form. GET /login without parameters returns 303 to support.mail.com | First-hand (form action, 303 observation); mailcom-api client.go posts form to https://login.mail.com/login | VERIFIED (form action); CROSS-REFERENCE (POST semantics) |
| mlogin.mail.com | Mobile login page with "Keep me logged in" checkbox and Forgot password link | Resolves to 74.208.232.8; page not retrieved from research machine (443 connect timed out); search snippet shows the page | VERIFIED DNS; page content UNVERIFIED |
| password.mail.com | Forgot-password link target in the login form | First-hand HTML | VERIFIED |
| signup.mail.com | Registration | First-hand HTML | VERIFIED |
| navigator-lxa.mail.com | Webmail SPA host (clientName=navigator, dataCenter=lxa). / and /mail redirect to www.mail.com when unauthenticated. Server header platform-mesh | First-hand 302; hidden successURL pattern; mailcom-api navigator hosts; 2020 community URL /mail?sid=... | VERIFIED host alive; role CROSS-REFERENCE |
| navigator-bs.mail.com | Backup data-centre webmail host referenced by mailcom-api | NXDOMAIN via system resolver and Cloudflare DoH on 2026-12-20 | VERIFIED NXDOMAIN |
| lightmailer.mail.com | No-JavaScript "Lightmailer" HTML webmail used by two open-source projects (July/Aug 2026) | NXDOMAIN via system resolver and Cloudflare DoH on 2026-12-20 | VERIFIED NXDOMAIN (endpoint list is therefore CROSS-REFERENCE and likely stale) |
| account.mail.com | Account portal (password change, personal data export). mailcom-api drives it as a server-rendered Wicket app with /ciss/ paths | First-hand DNS and TCP 443 open; mailcom-api password.go | VERIFIED host; flow CROSS-REFERENCE |
| oauth2.mail.com | OAuth2 authorize/token endpoint. GET /authorize without params returns 400 JSON | First-hand; maildotcom-sdk constants.ts | VERIFIED host; flow CROSS-REFERENCE |
| auth.mail.com | Login app OAuth2 helper (auth.mail.com/loginapp/oauth2, /login/error) | maildotcom-sdk client.ts L934-L944 | CROSS-REFERENCE |
| hsp2.mail.com | Mobile "Trinity" API base (/service/msgsrv/Mailbox/primaryMailbox, /service/massrv/...). Unauthenticated GET returns 401 application/problem+json | First-hand; maildotcom-sdk constants.ts | VERIFIED host alive; endpoint paths CROSS-REFERENCE |
| mobsi.mail.com | Mobile API UserData host | NXDOMAIN on 2026-12-20 | VERIFIED NXDOMAIN (CROSS-REFERENCE path /rest/MobSI/UserData) |
| settings-cats.mail.com | Web settings/CATS API (aliases, domains, address validation) | First-hand DNS and 443 open; maildotcom-sdk web-aliases.ts | VERIFIED host; paths CROSS-REFERENCE |
| oauthbridge.navigator-lxa.mail.com | Web settings OAuth bridge (/navigator/oauth2/token, grant type urn:mam:oauth:grant-type:spa) | maildotcom-sdk web-aliases.ts L17-L19 | CROSS-REFERENCE |
| emailapi.mail.com | Suggested in the research brief; does not exist in public DNS | NXDOMAIN via system resolver and Cloudflare DoH | VERIFIED NXDOMAIN |
| cats.navigator-lxa.mail.com, AddressBook.navigator-lxa.mail.com, ooEditor.mail.com, wa.mail.com, i0.mail.com, dl.mail.com, mailderef.mail.com | Sub-hosts named in a 2020 community host list for the webmail | jassweb mirror of StackOverflow 63253091 (dated) | CROSS-REFERENCE, dated |

Other first-hand network facts (2026-12-20, Appendix C):
- imap.mail.com resolves to 74.208.114.69, pop.mail.com to 74.208.114.70, smtp.mail.com to 74.208.114.75. Ports 993, 143, 995, 110, 587 and 465 accept TCP. Port 25 timed out (likely filtered).
- www.mail.com sets a 30-day GDNA=true cookie (Domain=mail.com) on the landing page, sends HSTS (max-age 31536000), and a Content-Security-Policy-Report-Only header that allows connect-src to *.mail.com and many ad/tracking hosts.
- login.mail.com sets a 6-month __Host-ls.rec cookie (Secure, HttpOnly, SameSite=None) on the 303 response. This is a load-balancer/recording cookie, not a session.
- robots.txt disallows /ajax/, /Site/, /*?ls=*, /*?localePreference=*, /*;jsessionid=*, /*;kid=*, and names many crawlers including Python-urllib.

### 3.2 Webmail front end shape

Evidence points to two web surfaces plus one mobile API:

1. The navigator SPA on navigator-lxa.mail.com. The login form's successURL template, the mailcom-api "navigator" hosts, the 2020 /mail?sid=... URL shape, and the maildotcom-sdk web-aliases flow (login.mail.com/oauth2login then /halogin?tz=... then a sid on navigator-lxa, then an OAuth bridge token with scopes "mail_mailbox_w webmailer_setting_r webmailer_setting_w mail_confix_w") all indicate an SPA with session id in the URL at start and token-based backend calls. The SPA's own JSON paths were not found in any public source. Confidence: architecture INFERRED from CROSS-REFERENCE; paths UNVERIFIED.
2. The Lightmailer no-JS HTML fallback on lightmailer.mail.com (server-rendered pages). Now NXDOMAIN. Endpoints are CROSS-REFERENCE only.
3. The mobile Trinity API on hsp2.mail.com (JSON with vendor media types application/vnd.ui.trinity.*, plus SSE for body previews and message submission). CROSS-REFERENCE from one SDK. Host alive. Not recommended for use (section 7).

### 3.3 Endpoint inventory

Confidence applies to the path existing as described. "Stale" marks Lightmailer rows whose host no longer resolves.

| Method | Path | Purpose | Auth | Evidence | Confidence |
|---|---|---|---|---|---|
| GET | https://www.mail.com/ | Landing page with login form | none | First-hand Appendix C | VERIFIED |
| POST | https://login.mail.com/login | Login submit (username, password, hidden service/statistics/successURL/loginFailedURL/loginErrorURL/edition/lang/usertype/uasServiceID, ibaInfo) | form fields, Referer/Origin www.mail.com | First-hand form; mailcom-api client.go | VERIFIED (form); POST response CROSS-REFERENCE |
| GET | https://navigator-lxa.mail.com/login | Post-login handoff target | session cookies | First-hand successURL template; mailcom-api | CROSS-REFERENCE |
| GET | https://navigator-lxa.mail.com/mail?sid=... | Webmail SPA entry | sid query plus cookies | 2020 community URL; maildotcom-sdk /halogin sid | CROSS-REFERENCE |
| POST | https://login.mail.com/oauth2login | Web OAuth login helper (successURL https://navigator-lxa.mail.com/login) | login cookies | maildotcom-sdk web-aliases.ts L410-L419 | CROSS-REFERENCE |
| GET | https://navigator-lxa.mail.com/halogin?tz=... | Returns redirect with sid | login cookies | maildotcom-sdk web-aliases.ts L428-L435 | CROSS-REFERENCE |
| POST | https://oauthbridge.navigator-lxa.mail.com/navigator/oauth2/token | SPA settings token (grant_type urn:mam:oauth:grant-type:spa) | Basic client auth plus login session | maildotcom-sdk web-aliases.ts L17-L19, L440-L461 | CROSS-REFERENCE |
| * | https://settings-cats.mail.com/mailaccount/... (/domains, /emailAddresses/{id}, /emailAddressValidations, /mailaccount/primary/emailAddresses...) | Alias/domain/settings operations | Bearer token, Origin https://mailset-root.mail.com | maildotcom-sdk web-aliases.ts | CROSS-REFERENCE |
| GET | https://lightmailer.mail.com/start?hint=nojs or ?device=desktop&ott={ott} | Start Lightmailer session | login session | mailcom-api client.go; ChinaXin-xin start.py L44 | CROSS-REFERENCE (stale, host NXDOMAIN) |
| GET | https://lightmailer.mail.com/folderlist | Folder list HTML (links to /messagelist?folderId=) | Lightmailer session | mailcom-api mailbox.go | CROSS-REFERENCE (stale) |
| GET | https://lightmailer.mail.com/messagelist?folderId={id} | Message list HTML (links to /messagedetail?mailId=; next-page link) | Lightmailer session | mailcom-api mailbox.go; ChinaXin-xin start.py | CROSS-REFERENCE (stale) |
| GET | https://lightmailer.mail.com/messagedetail?mailId={id} | Detail HTML; shows Subject/From/Received/Properties and an iframe to /mailbody/... | Lightmailer session | mailcom-api mailbox.go | CROSS-REFERENCE (stale) |
| GET | https://lightmailer.mail.com/mailbody/... | Rendered body HTML | Lightmailer session | mailcom-api mailbox.go | CROSS-REFERENCE (stale) |
| GET | https://navigator-lxa.mail.com/ (unauthenticated) | 302 to https://www.mail.com | none | First-hand | VERIFIED |
| GET | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/folders?absoluteURI=false (unauthenticated) | 401 application/problem+json | Bearer | First-hand | VERIFIED (401) |
| GET | https://oauth2.mail.com/authorize (no params) | 400 JSON | client params | First-hand | VERIFIED (400) |
| POST | https://oauth2.mail.com/token | Mobile/web OAuth token | Basic client auth, form | maildotcom-sdk constants.ts, client.ts L1026 | CROSS-REFERENCE |
| GET | https://oauth2.mail.com/authorize?client_id=mailcom_mailapp_android&... | Mobile app login start | Android app client | maildotcom-sdk client.ts L916 | CROSS-REFERENCE (do not use) |
| GET | https://mobsi.mail.com/rest/MobSI/UserData | Mobile user data | Bearer | maildotcom-sdk client.ts L290 | CROSS-REFERENCE (host NXDOMAIN) |
| GET | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/folders?absoluteURI=false | Folder list | Bearer | maildotcom-sdk client.ts L324 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Folder | Create folder | Bearer | maildotcom-sdk L338 | CROSS-REFERENCE |
| POST / DELETE | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Folder/{folderId} | Rename / delete folder | Bearer | maildotcom-sdk L363, L376 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mail/Query?absoluteURI=false | Search/list messages | Bearer | maildotcom-sdk L394 | CROSS-REFERENCE |
| GET | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Folder/{folderId}/Mail?params | List messages in folder | Bearer | maildotcom-sdk L427 | CROSS-REFERENCE |
| GET | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mail/{mailId}/Body?absoluteURI=false | Rendered body (HTML or text) | Bearer | maildotcom-sdk L521 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mail/bodypreviews | Body previews via SSE | Bearer | maildotcom-sdk L538 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/MailBatchUpdate | Read/unread, star, spam, move | Bearer | maildotcom-sdk L642 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/MailBatchDelete | Permanent delete | Bearer | maildotcom-sdk L683 | CROSS-REFERENCE |
| DELETE | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Folder/TRASH/Mail?absoluteURI=false&moveToTrash=false | Empty trash | Bearer | maildotcom-sdk L694 | CROSS-REFERENCE |
| GET | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mail/{mailId}/Attachment/{attachmentId} | Original attachment download | Bearer | maildotcom-sdk L714 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mailsubmission | Send message (SSE success/error) | Bearer | maildotcom-sdk L1084, L794 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Folder/DRAFTS/Mail | Create draft | Bearer | maildotcom-sdk L603 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mail/{id} | Update draft | Bearer | maildotcom-sdk L623 | CROSS-REFERENCE |
| GET | https://hsp2.mail.com/service/massrv/MailAccount/accountId/Quota, /Setting | Quota and settings | Bearer | maildotcom-sdk L227-L228 | CROSS-REFERENCE |
| GET / PUT | https://hsp2.mail.com/service/massrv/MailAccount/accountId/emailaddresses, /EmailAddress/{addr} | Aliases list / display name | Bearer | maildotcom-sdk L733, L745 | CROSS-REFERENCE |
| POST | https://hsp2.mail.com/service/massrv/MailAccount/emailaddressvalidations | Recipient validation | Bearer | maildotcom-sdk L783 | CROSS-REFERENCE |
| * | https://account.mail.com/ciss/... (Wicket portal) | Password change, account portal | login.mail.com session | mailcom-api password.go | CROSS-REFERENCE |
| * | navigator-lxa.mail.com SPA XHR/JSON endpoints (message list, detail, send, flags) | Core webmail operations | cookies/token | Not found in any public source | UNVERIFIED (must be captured live, section 9) |

---

## 4. Authentication and session model

### 4.1 Login flow (first-hand plus cross-reference)

1. GET https://www.mail.com/. The HTML contains form[data-mod-name="loginform"] action="https://login.mail.com/login" method="post" with hidden inputs ibaInfo, service=mailint, statistics (opaque blob), uasServiceID=mc_starter_mailcom, successURL=https://$(clientName)-$(dataCenter).mail.com/login, loginFailedURL=https://www.mail.com/logout?ls=wd, loginErrorURL=https://www.mail.com/logout?ls=te, edition=US, lang=en, usertype=standard; visible inputs username and password. A "Keep me logged in" control is an anchor (href="#", class keep-login) toggled by page script; the parameter it sets is UNVERIFIED. "Premium Login" links to https://www.mail.com/premiumlogin (VERIFIED first-hand).
2. POST to https://login.mail.com/login. mailcom-api sends the hidden fields plus username and password as application/x-www-form-urlencoded with Origin https://www.mail.com and Referer https://www.mail.com/ (CROSS-REFERENCE). It expects 302/303 and reads the Location. It then follows to the mailbox host /login page, which contains a handoff link (historically to lightmailer.mail.com/start). With Lightmailer gone (NXDOMAIN today), the expected handoff is directly into navigator-lxa.mail.com; this is UNVERIFIED and must be observed live.
3. Failure handling seen in cross-reference: mailcom-api regex-matches "incorrect|wrong password|login failed" on the returned page. mail.com's own help says repeated wrong passwords block the IP for a few hours (VERIFIED: www.mail.com/blog/posts/cannot-sign-in/106). This is a hard constraint on retry logic.
4. GET https://login.mail.com/login with no parameters returns 303 to https://support.mail.com/ (VERIFIED first-hand). The endpoint is not a browsable page on its own.

### 4.2 Cookies, tokens and session lifetime

- No session cookie names were verified. mailcom-api exports all cookies from its jar generically and restores them by host (www.mail.com, login.mail.com, lightmailer.mail.com, navigator-lxa.mail.com, navigator-bs.mail.com) (CROSS-REFERENCE: session.go). A 2017 StackOverflow question about scripting mail.com login mentions cookieKID, cookiePartner and ushallpass cookies; that is dated and UNVERIFIED.
- Observed non-session cookies (first-hand): GDNA=true on www.mail.com (30 days, Domain=mail.com); __Host-ls.rec on login.mail.com (6 months, HttpOnly, Secure, SameSite=None).
- The SPA carries a sid in the URL after login (CROSS-REFERENCE: /halogin returns a sid, navigator-lxa.mail.com/mail?sid=...; 2020 community URL). Whether the sid is also a cookie or only a URL parameter is UNVERIFIED.
- The SPA settings bridge issues an OAuth-style bearer token (grant_type urn:mam:oauth:grant-type:spa, scope "mail_mailbox_w webmailer_setting_r webmailer_setting_w mail_confix_w") (CROSS-REFERENCE: maildotcom-sdk web-aliases.ts). Token lifetime is UNKNOWN.
- mail.com auto-terminates login sessions after some time (VERIFIED wording: "After some time, each login session is automatically terminated for security reasons"). Users can see and kill sessions in Settings > Manage Sessions; "Terminate all sessions" ends every session (mobile sessions may take up to 35 minutes to drop); "Reset auto-login" resets mobile logins (VERIFIED: support.mail.com/security/general/view-and-terminate-sessions.html). Changing the password invalidates sessions (CROSS-REFERENCE mailcom-api password flow; INFERRED for webmail).
- The Lightmailer path used a self-chosen 30-minute refresh age (MAILCOM_SESSION_TTL default 1800) and treated redirects to login.mail.com/login, 401/403, or an expired-login form as session expiry (CROSS-REFERENCE client.go). That TTL is a client policy, not a provider lifetime.
- Reuse across browser restarts: a Chromium persistent user-data-dir will keep cookies with Expires/Max-Age. The "Keep me logged in" option exists on the login page (VERIFIED mlogin page snippet; www.mail.com anchor), which implies a persistent option, but the actual cookie lifetime is UNVERIFIED and must be measured (checklist step 9). Session reuse is plausible (INFERRED) and is how mailcom-api restores sessions across restarts (CROSS-REFERENCE).

### 4.3 MFA / 2FA, CAPTCHA and device trust

- 2FA is optional and user-activated: Account > Security Options > Activate two-factor authentication. Setup requires a verified mobile number (SMS code) and a TOTP authenticator app (QR or manual key), then a 6-digit code; a secret key PDF is provided for emergency access. After activation: "If you use the mail.com Mail app, mail.com MailCheck and/or access your mail via POP3/IMAP, you need to log in again once" (VERIFIED: support.mail.com/security/2fa/setup-twofactor.html). That sentence implies 2FA applies to protocol clients too, and no app-specific password scheme was documented in the pages reviewed (UNKNOWN whether one exists).
- Login with 2FA: email plus password, then a page asking for the TOTP confirmation code (VERIFIED: support.mail.com/security/2fa/login.html). For MailBridge this means an automated login on a 2FA account will stop at the code prompt. The legitimate handling is a headed browser where the user types the code (or approves in their authenticator), never extraction of the TOTP secret and never a code-generation bot.
- CAPTCHA: the public www.mail.com landing HTML contains no captcha/recaptcha/hcaptcha/turnstile markers (first-hand grep, Appendix C). Whether a CAPTCHA is shown after suspicious login attempts or from unusual IPs is UNKNOWN (not documented; community reports mention "security check" prompts). Do not assume it never appears.
- Device trust: not documented. Manage Sessions shows active sessions; no "trusted device" prompt was found in official pages (UNKNOWN).
- Account blocks: "irregular activity" (spam/phishing sent, account hacked) leads to blocks and possible ID verification (VERIFIED: support.mail.com/security/why-account-blocked.html, Terms 8.19). VPN use during registration and some IP ranges/countries are blocked (VERIFIED: same page). This matters if MailBridge runs behind a VPN or cloud egress.

---

## 5. Constraints, quotas and limits

| Limit | Value | Source | Confidence |
|---|---|---|---|
| Free email storage | 65 GB (marketing says about 500,000 emails) | www.mail.com/mail/email-storage/ | VERIFIED |
| Free cloud storage | 2 GB (upgrades 25 to 250 GB) | www.mail.com/mail/, www.mail.com/cloud/upgrade/ | VERIFIED |
| Premium cloud | 10 GB included, or "Premium + 110 GB Cloud" | www.mail.com/mail/premium/ | VERIFIED |
| Free attachment size | 30 MB per www.mail.com/mail/attachments; support page says free accounts trying more than 50 MB get a "size exceeded" notice | www.mail.com/mail/attachments vs support.mail.com/premium/email/file-attachment.html | VERIFIED (inconsistent; treat 30 MB as the documented free limit) |
| Premium attachment size | 100 MB total message size | support.mail.com/premium/email/file-attachment.html, www.mail.com/mail/premium/ | VERIFIED |
| Aliases | Up to 10 addresses per login | www.mail.com/mail/ | VERIFIED |
| Spam auto-deletion | After 30 days by default; deleting from Spam is permanent, not moved to Trash | www.mail.com/mail/email-storage/, support.mail.com/email/organizing-and-searching/trash.html | VERIFIED |
| Trash auto-deletion | Support page: default storage time for Trash is 1 day and customizable. Marketing page: Trash auto-deleted after 90 days | support.mail.com/email/organizing-and-searching/trash.html vs www.mail.com/mail/email-storage/ | VERIFIED (inconsistent; assume the shorter timer until observed live) |
| Inbox and custom folder storage time | "unlimited" by default; per-folder timer moves mail to Trash, then Trash rules apply | www.mail.com/mail/email-storage/, support.mail.com/email/folders/storagetime.html | VERIFIED |
| Account inactivity | Free accounts must log in at least once every six months or may be terminated with data erased | Terms 2.4; www.mail.com/blog/posts/cannot-sign-in/106 | VERIFIED |
| Quota enforcement | mail.com may return mail to sender, deny uploads, delete data, and terminate for usage over limits | Terms 4.1.4 | VERIFIED |
| Message download/sync limits | No published per-day download, sync or API call limit found | none found | UNKNOWN |
| Rate limiting | Not documented. Documented adjacent controls: IP temporarily blocked (usually a few hours) after repeated wrong passwords; account blocks for irregular activity; Manage Sessions visibility; POP3/IMAP auto-disable after long non-use | www.mail.com/blog/posts/cannot-sign-in/106, support.mail.com/pop-imap/toggle.html | VERIFIED |
| Premium price | Not shown on the Premium page fetched (it says upgrades are available as in-app purchases). Third-party: 9.99 USD for 3 months, 29.99 USD/year, 47.87 USD/year with 110 GB cloud | www.mail.com/mail/premium/; canarymail.io/blog/mail-com-alternatives | UNVERIFIED (third-party figure) |
| Premium feature set | Ad-free inbox, POP3/IMAP, phone support, email forwarding, cloud storage, 100 MB attachments, scheduled sending, office templates | www.mail.com/mail/premium/ | VERIFIED |
| Data portability | Personal data CSV export; e-mails via POP3 (Premium); contacts export; organizer export | support.mail.com/account/managing/export-data.html | VERIFIED |

Why a user would still want a bridge when official IMAP exists:
- The target user has a free account, where IMAP/POP3/SMTP simply do not exist. This is the primary case.
- A Premium account whose POP3/IMAP toggle was auto-disabled after non-use (VERIFIED behaviour) or whose owner does not want to keep paying.
- One local endpoint across several providers, preserving the original mail in a local archive that outlives the account (free accounts can be terminated after 6 months inactivity, Terms 2.4).
- POP3 is destructive by default (mail.com help warns that mail is usually removed from the server after POP3 download unless the client changes that setting; VERIFIED support.mail.com/pop-imap/missing-emails.html), so users who want a local copy without losing server state need IMAP (Premium) or a read-only web bridge.
- Forwarding incoming mail is a Premium feature (VERIFIED), so a local bridge is also a way to get unified access without mail.com-side forwarding.
- Provider outage of the web UI does not affect a bridge that has already cached mail locally; and a local archive is immune to folder storage-time auto-deletion.

---

## 6. Message fidelity assessment and reconstruction strategy

### 6.1 What is available

- With Premium IMAP: full RFC822 fidelity via FETCH BODY[] / BODY.PEEK[] (headers, Received chain, DKIM/ARC/Authentication-Results as stored, MIME boundaries, encodings, text/plain alternative, calendar and PGP/S/MIME parts, attachment bytes). This is the reference baseline. VERIFIED that IMAP exists on Premium; standard IMAP semantics INFERRED from the protocol.
- Via web/mobile surfaces (CROSS-REFERENCE): rendered HTML body (mobile: Accept text/vnd.ui.insecure+html or text/plain; Lightmailer: iframe HTML), extracted text, subject, sender, received timestamp (Lightmailer detail page regexes for Subject, From, Received, Properties), attachment metadata with original attachment download, read/star state, folder, and provider message and attachment IDs. The Lightmailer detail page has a "Properties" region (CROSS-REFERENCE mailcom-api). A third-party header guide says mail.com webmail shows headers via an "i" icon next to the timestamp (CROSS-REFERENCE cordial.com how-to). No source shows a raw RFC822 / .eml download or a raw field in JSON.
- Mobile SDK search index says getBody returns HTML or text and marks read; no raw variant is listed. UNVERIFIED whether the SPA offers "show original" or "download .eml"; this is the top live-check item (section 9, step 6).

### 6.2 Fidelity loss if only rendered HTML plus attachments is available

Assume the worst case (no raw source). The following are lost or altered:
- Exact header bytes, order, folding and casing; Bcc (not delivered anyway); custom X- headers; List-*, Precedence, Auto-Submitted; Return-Path.
- Received chain, and provider-added Authentication-Results, DKIM-Signature, ARC-Seal/ARC-Message-Signature. Without these, DKIM verification and provenance tracing cannot be reproduced.
- MIME structure: boundary strings, part ordering, Content-Transfer-Encoding (base64/quoted-printable), original charsets, and the original text/plain alternative (mailcom-api derives text by stripping HTML).
- Exact Message-ID, In-Reply-To and References unless the Properties popup exposes them; threading in a local IMAP client then depends on synthesized IDs and subject matching.
- Inline (cid:) images: rewritten to remote or attachment URLs; the cid to part linkage is lost.
- Calendar parts (text/calendar): may be rendered as a card; whether the raw .ics is downloadable as an attachment is UNKNOWN.
- PGP/MIME and S/MIME: signatures cannot be verified after re-encoding; encrypted parts may be rendered as attachments only.
- Original attachment headers and filename encoding (RFC 2231/2047) may be normalized; content type may be inferred from metadata rather than stored MIME.
- Original size, line endings, and any content the web renderer sanitizes or rewrites (scripts removed, external content blocked, tracking pixels stripped or proxied).
- Read/star/flag state is provider state, not header data; IMAP flags must be mapped from provider state.

### 6.3 Reconstruction strategy (proposed)

1. Source selection: if the account is Premium and IMAP is enabled, use IMAP as the primary transport for that account and skip reconstruction. Use the web transport only when IMAP is unavailable (free tier or toggle off) and the user has opted in.
2. Transport: Playwright persistent Chromium profile per account, headed for first login and for any 2FA prompt. After login, capture the SPA's own responses (response listener on navigator-lxa.mail.com JSON) for structured fields; fall back to DOM extraction if shapes change. Do not call the mobile Trinity API or app OAuth clients.
3. Storage model: store provider message id, folder id, attachment ids, read/star state, rendered HTML, extracted text, attachment bytes, and any header fields the UI exposes (Properties popup) in the local store. Keep the rendered HTML byte-exact as received.
4. RFC822 synthesis for IMAP/POP3 serving:
   - Multipart/alternative (text/plain from extracted text, text/html as received) or multipart/mixed when attachments exist. Preserve the original HTML bytes as the text/html part.
   - Attachments: original bytes from the attachment download endpoint, base64 transfer encoding, filename and content type from attachment metadata, Content-Disposition attachment (or inline for known inline images).
   - Headers: Date (from provider timestamp), From, To, Cc, Subject (RFC 2047 encoded), Message-ID (use the real one if exposed; otherwise a stable synthetic id such as `<mailcom.{providerId}@mailbridge.local>`), MIME-Version, Content-Type with a boundary, and explicit provenance headers: X-MailBridge-Source: mail.com-web, X-MailBridge-Provider-Id, X-MailBridge-Fidelity: reconstructed, X-MailBridge-Captured-At.
   - Mark synthesized headers clearly; never fabricate DKIM-Signature, Received, or Authentication-Results.
5. IMAP semantics: stable UIDs from a local mapping table keyed by provider id (never by subject); INTERNALDATE from provider timestamp; flags from provider read/star state; BODYSTRUCTURE generated from the reconstructed MIME tree; FETCH BODY[] returns the reconstructed message; FETCH BODY[HEADER.FIELDS (...)] works from synthesized headers. SEARCH runs against the local index only; do not claim server-side search parity.
6. POP3: UIDL from the provider id, LIST size from the reconstructed message size, RETR returns the reconstructed message. Remember mail.com POP3 semantics (client decides whether to delete on server); MailBridge must never delete provider mail implicitly.
7. Honesty to the user: expose the fidelity level in the local UI and via the X-MailBridge-Fidelity header so a downstream client or archive can tell reconstructed mail from IMAP-origin mail.

### 6.4 Explicit limitations of the reconstruction

- It is not a byte-identical copy; it is a faithful rendering plus attachments plus partial headers.
- Cryptographic verification (DKIM, ARC, S/MIME, PGP) cannot be re-established; signatures will not validate.
- Threading may be wrong when Message-ID/References are absent.
- Calendar and PGP/MIME behaviour depends on what the UI exposes (UNKNOWN until live).
- Re-encoded attachments may differ in filename encoding and MIME parameters.
- If the SPA's JSON responses already contain header fields or raw parts, fidelity improves; that is exactly what the live HAR capture must establish.

---

## 7. Terms of service and compliance boundaries

Source: mail.com General Terms and Conditions, https://www.mail.com/company/terms (copyright 1&1 Mail and Media Inc., 2021). Quotations are from the fetched text.

Relevant clauses (VERIFIED quotes):
- 8.7: "You agree and warrant that you shall not damage, disable, overburden, or impair the mail.com Services or misuse them in any way; use scripts, robots, web crawlers, or similar type of programs or applications; interfere with anyone else's use or enjoyment of the mail.com Services; or interfere with, defame, or abuse mail.com or its officers, employees, or agents."
- 8.1: "You acknowledge that only you may use your account and you agree and warrant that you shall not permit anyone else to use your account or authorize any third party to access your account on your behalf."
- 4.2.5.1(iii): the user will not "create or attempt to create, or permit others to create or attempt to create, by disassembling, reverse engineering or otherwise, the source programs or any part thereof from the object program or from other information ... made available to you under this Agreement."
- 2.4: free accounts must log in at least once every six months; mail.com may terminate or suspend and erase data for inactivity or breach of sections 3 or 8.
- 4.1.4: use must not exceed the limits specified for the service; mail.com may return mail, deny uploads, delete data, or terminate for excess usage.
- 4.1.6: "You are responsible for backing up your Data on your own computer." mail.com does not guarantee backup.
- 8.13: no reselling or redistributing the services or any part, including the mail.com address or Cloud account, and no unauthorised means to modify or reroute the services.
- 8.19: mail.com may request ID verification on suspension.
- 14.3: the user's IP address is transmitted and recorded with each message sent.
- 19: accounts and subaccounts may not be sold; the agreement is not assignable without consent.
- 23.1: terms may be altered by posting a new version at www.mail.com, effective on posting.
- 4.1.5 and 18.2: mail.com may alter, suspend or discontinue services at any time.
- robots.txt (first-hand): disallows /ajax/, /Site/, /*?ls=*, /*?localePreference=*, /*;jsessionid=*, /*;kid=*, and names many bots including Python-urllib.

### 7.1 What is clearly permitted

- Using mail.com's documented protocol access as a Premium customer: IMAP, POP3, SMTP with an ordinary mail client (support.mail.com/pop-imap/*). This is the supported integration path.
- Personal archiving through POP3/IMAP, which mail.com itself points to as the e-mail data-portability route (support.mail.com/account/managing/export-data.html).
- Exporting personal data CSV, contacts and organizer data through the provided export features.
- A human using the official web UI or the official Mail app normally.

### 7.2 What is restricted or high risk

- Automated access to the web UI with scripts or robots (8.7). A Playwright-driven browser is a script-driven program even though it renders the real UI.
- Having a third party access the account on the holder's behalf (8.1). A single-owner local bridge that the account holder runs on their own machine is distinguishable from a hosted or shared service, but a multi-tenant or hosted MailBridge deployment would squarely raise 8.1.
- Reverse engineering the mail.com software (4.2.5.1). Using the embedded OAuth client credentials or private endpoints extracted from the Android app or the MailCheck extension falls in this category.
- Using automation to obtain protocol-style access without buying Premium. This is not a named clause, but it is the practical effect of bypassing a paid feature, and it weakens any argument that 8.7 does not apply.
- Reselling or redistributing the service (8.13), sharing accounts, scraping mailboxes the user does not own, and bulk operations that "overburden" the service (8.7).
- Circumventing quotas, storage timers, spam/trash retention, rate limits, IP blocks, VPN/geo restrictions, CAPTCHA or 2FA.

### 7.3 Lines MailBridge will deliberately NOT cross

1. No CAPTCHA solving, no CAPTCHA-farming services, no 2FA bypass, no TOTP secret extraction or code bots, no session-token theft from other devices. 2FA is completed by the user in a headed browser.
2. No forged identity and no copied app credentials: an honest User-Agent and honest client hints, no canvas or WebGL spoofing, no forged `Sec-` headers, and no use of the mobile SDK's Android User-Agent or `X-Ui-App` header. A per-account engine that reduces the automation signals a fingerprint based check could look for, and a request budget below human browsing pace, are available under ADR-0010. They are availability controls for the account owner, not an identity forgery.
3. No use of embedded app credentials: not mailcom_mailapp_android, not mailcom_mailcheck_chrome, not mailcom_mailset_root_live, and no direct calls to hsp2.mail.com/mobsi.mail.com or the private settings OAuth bridge.
4. No quota or timer circumvention: do not extend folder storage time to dodge limits, do not bulk-delete to make room for the bridge, do not auto-empty Trash or Spam to reclaim quota, do not work around attachment limits.
5. No credential sharing, no multi-tenant relay of one mailbox, no account creation automation, no scraping of other users' mailboxes, no use with accounts the operator does not own.
6. No evasive networking: no proxy rotation, VPN hopping or IP switching to escape blocks or geo restrictions; no retry storms after a block.
7. No marketing of MailBridge as a way to avoid Premium. The web transport is an explicit, warned, opt-in mode for the account owner's own mailbox, and the preferred path when a Premium account is available is official IMAP/SMTP.

Recommended product posture (INFERRED, needs maintainer sign-off): a first-run notice that cites Terms 8.7 and 8.1, states that mail.com offers IMAP only on Premium, and asks the user to confirm they own the account and accept the risk; default transport = IMAP when available; web transport enabled only by explicit choice.

---

## 8. Risks and how they change the architecture

| # | Risk | Evidence | Architectural response |
|---|---|---|---|
| R1 | Lightmailer HTML host is gone (NXDOMAIN) | VERIFIED first-hand 2026-12-20; both open-source Lightmailer projects are 4-5 months old | Do not build on Lightmailer endpoints. Target navigator-lxa.mail.com through Playwright. Keep the transport behind an interface so a future no-JS surface can be added. |
| R2 | SPA internals undocumented and unstable | Endpoint paths UNVERIFIED; mail.com may change on any deploy (Terms 4.1.5, 18.2) | Prefer observing the SPA's own XHR/JSON responses for structured data; keep a DOM-extraction fallback; contract tests against recorded fixtures; explicit "provider changed" error and pause instead of guessing. |
| R3 | 2FA stops automated login | VERIFIED support page; no app passwords found | Headed browser for login; user enters the code; persist profile so re-auth is rare; surface a re-auth request to the user; never store TOTP secrets. |
| R4 | Sessions die unexpectedly (auto-termination, Manage Sessions kill, password change, auto-logout) | VERIFIED session page; CROSS-REFERENCE password flow | Detect login redirect/401 and stop; require manual re-auth; never loop logins. Store session state encrypted at rest. |
| R5 | Account or IP blocks | VERIFIED blog and support pages | Single login attempt at a time; exponential backoff; stop after a small number of failures; no parallel sessions; no VPN/proxy rotation; low request rate below human browsing pace. |
| R6 | Terms 8.7 / 8.1 and paywall tension | VERIFIED terms | Default to IMAP on Premium; web transport opt-in with warning; single-owner local deployment only; no hosted multi-user mode for mail.com without legal review; document the risk in README. |
| R7 | Fidelity loss on reconstructed mail | Section 6 | Synthesized RFC822 with X-MailBridge-Fidelity headers; never fabricate authentication headers; expose fidelity in the local UI; prefer IMAP where available. |
| R8 | Short retention timers (Trash 1 day per help center; Spam 30 days) and POP3 delete-on-download | VERIFIED | Local archive is the durable copy; sync frequently; treat Trash as ephemeral; never delete provider mail from the bridge. |
| R9 | Sending through web compose is the most abuse-sensitive and fragile path | Terms 8.7, 8.3; "irregular activity" blocks; mobile API uses SSE submission | Rate-limit and require explicit user confirmation for sends; no bulk or automated sends; consider Premium SMTP-only sending for mail.com; log every send. |
| R10 | Quota and inactivity termination | VERIFIED Terms 2.4, 4.1.4 | Warn the user before 65 GB and before 6 months of no human login; never auto-prune provider mail. |
| R11 | Terms change by posting | VERIFIED 23.1 | Re-review terms at release; record the terms date in docs. |
| R12 | IP address is recorded with every sent message | VERIFIED 14.3 | Run on the user's own network by default; do not send through cloud egress. |

Net architecture effect: MailBridge needs a transport abstraction with (a) an IMAP/SMTP pass-through transport for Premium accounts, and (b) a Playwright webmail transport for free or IMAP-disabled accounts. The web transport should be built around a persistent Chromium profile, response interception on navigator-lxa.mail.com, a DOM fallback, a local store that keeps rendered HTML and attachments, and a MIME reconstruction layer that labels its output. Sending should be gated and rate-limited, or deferred to Premium SMTP.

---

## 9. Live observation checklist (executable, secret-free)

Preconditions:
- Use a mail.com account owned by the maintainer. Record tier (free or Premium), whether 2FA is on, and whether POP3/IMAP is toggled (Premium only).
- Use a dedicated Playwright persistent profile outside the repo, for example C:\Users\Dom\AppData\Local\Temp\opencode\mailcom-profile. Never commit it.
- Put captured artifacts in a gitignored folder outside the repo (for example C:\Users\Dom\AppData\Local\Temp\opencode\mailcom-capture). Only sanitized summaries go into docs/research.
- Record date, time zone, browser and Playwright versions, and mail.com UI language. Do not record IP addresses, cookies, tokens or third-party addresses.
- Keep the test account's mailbox populated with synthetic test mail (self-sent, with a plain text part, an HTML part, an inline image, a normal attachment, a .ics invite, and a non-ASCII subject).

Sanitization rules for everything captured:
- Redact values of Cookie, Set-Cookie, Authorization, and any query or body field named sid, token, access_token, refresh_token, authcode, authcode-context, state, code, password, statistics, ibaInfo, or similar. Keep the names, replace values with <REDACTED>.
- Redact email addresses other than the test account's own synthetic alias, and redact message bodies except short synthetic samples.
- Use Playwright recordHar with content: "omit" (or "attach" only into the gitignored capture folder) and then run the sanitizer; never commit a raw HAR.

Steps:
1. Launch Chromium via Playwright with a persistent context at the profile path, headed, and attach a response listener that writes one JSONL line per request/response to the capture folder: timestamp, method, URL with redacted query values, request header names plus redacted values, status, content-type, response body size, and for JSON a schema summary (key paths and types, array lengths, first-item key set) with values redacted.
2. Navigate to https://www.mail.com/. Record: form action, hidden field names (not values), whether "Keep me logged in" is a checkbox, link, or script toggle, and what request or cookie it produces when clicked. Record all cookies as name, domain, path, expires, HttpOnly, Secure, SameSite with values redacted.
2a. Request `https://navigator-lxa.mail.com/login/lightmailer_fallback?device=desktop&hint=nojs`. The SPA login page carries a `<noscript>` fallback to that path (VERIFIED in the page source on 2026-12-20, from research/browser-detection.md section 5.1). If it returns server-rendered HTML, it is a no-JavaScript surface on a live host, which would be a far more robust transport than DOM automation of the SPA. Record the status, the redirect chain, whether it requires an existing session, and what the folder list, message list and message detail pages look like if it renders. If it returns a redirect to the SPA, record that and move on.

> **Answered on 2026-12-20.** The fallback is alive, 200, about 20 KB, and it is a browser support notice, not a webmail: it links to Firefox, Chrome and Edge, to the application stores, and to mail.com's own IMAP documentation. It has no form and no mailbox markup. A browser only requests it with JavaScript disabled, so the probe needs the `--no-javascript` flag to see it. The server rendered webmail surface is gone. Details in [mailcom-live-observations.md](mailcom-live-observations.md) section 5.
3. Log in with username and password. Record the full redirect chain (login.mail.com/login status and Location, then each hop) and the final URL with the sid value redacted. If a 2FA prompt appears, record its URL and DOM structure, complete it manually, and note the steps. If a CAPTCHA or "security check" appears, screenshot it, do not solve it programmatically, and note the vendor.
4. On landing in the webmail, record: localStorage and sessionStorage key names, IndexedDB database names, service worker registrations, and the URL shape. Wait two minutes idle and record any polling requests (paths and intervals).
5. For each action below, trigger it once in the UI, then record from the JSONL capture: method, path template (replace ids with {id}), query parameter names, request content-type and body key schema, response status, response key schema, pagination fields (offset, cursor, total), and whether the response is JSON, HTML, or SSE:
   a. Inbox message list and scroll/next page.
   b. Open a message (note whether it marks read; find the mark-read request).
   c. Mark unread, star, unstar, mark as spam, mark not spam.
   d. Move a message to a folder, move to Trash, restore from Trash, delete permanently.
   e. Search (sender, subject, literal colon text).
   f. Create a folder, rename it, delete it, change folder storage time.
   g. Open compose, add a 1 MB attachment and a small inline image, save as draft, reopen draft, delete draft.
   h. Send a message to the test account itself. Record the submission request path, content-type, SSE event sequence, and how long until it appears in Sent and Inbox.
   i. Reply and forward to the test account; record how the original is referenced (ids, quoted body, attachments).
   j. Open Contacts and Settings; record request paths and whether they are on the same host.
   k. Log out; record which requests fire and what cookies are cleared.
6. Raw source check: in an open message, inspect every menu, icon and context action (the "i" info icon, three-dot or kebab menu, Print, Save, Download, Show original, Properties, View source, Export). For each, record the resulting request and response: does any endpoint return the full RFC822 (text/plain with Received/DKIM-Signature headers), or only a header popup, or nothing? Capture one synthetic sample with PII redacted. This determines whether MailBridge can achieve full fidelity.
7. Attachment check: download one attachment and one inline image; record the URL pattern, whether cookies are required, Content-Disposition and filename encoding, and whether inline cid images are fetched from a separate host. Open the .ics invite and record whether the raw text/calendar part is retrievable.
8. Message identity check: record which fields are present in message JSON (Message-ID, References, In-Reply-To, size, flags, labels). If Message-ID is absent, record the provider message id shape.
9. Session persistence: close the browser, reopen with the same profile, and check whether the webmail opens without login. Then, in a second run, log in with "Keep me logged in" off and repeat. Record cookie expiry values (redacted). Idle the session 30 and 60 minutes and re-check. Open Settings > Manage Sessions and record whether the automation session appears (device, browser, location) and what happens after "Terminate all sessions".
10. Limits and protection behaviour: record response headers for any rate-limit hints (Retry-After, 429, 403) during normal use. Do not stress test. Note any warning banners ("irregular activity", "unusual login"). Record the time and wording if a login is ever throttled, then stop for the day.
11. IMAP comparison (Premium test account only): connect with a standard client, confirm LIST, FETCH BODY[], BODYSTRUCTURE, flags and Sent folder, and record how read/star state changed on the web side maps to IMAP flags and back. This is the ground truth for section 6.
12. Write up: add a new file docs/research/mailcom-live-observations.md (sanitized) containing date, tier, browser versions, the endpoint table with confidence updated to VERIFIED, JSON schema samples (redacted), cookie name table, the raw-source verdict, the noscript-fallback verdict, the send-flow verdict, and screenshots with PII blurred. Keep the raw capture folder out of git and record only its SHA-256 hash and the sanitizer script version.

---

## 10. Open questions for the maintainer

1. Tier strategy: is the primary target the free account (the only case where a bridge is strictly required), or Premium accounts with IMAP disabled? This decides whether web transport is the default or the fallback.
2. Compliance posture: are we willing to ship web automation against Terms 8.7 for the user's own mailbox, with an opt-in warning? Is a hosted or multi-account mode ever planned (8.1)?
3. Extraction method for the SPA: intercept the navigator JSON responses (better fidelity, more brittle, closer to API extraction) or scrape the DOM (closer to human use, lossier, slower)? Can we do response interception with DOM fallback?
4. Is sending in scope for free accounts, given Terms 8.3 and "irregular activity" blocks, or should sending be Premium-SMTP-only or disabled by default?
5. What is the accepted fidelity baseline for IMAP FETCH BODY[] on free accounts: reconstructed MIME with X-MailBridge-* provenance headers, and should BODYSTRUCTURE report the reconstructed tree?
6. Trash and Spam handling: fetch them by default (short retention timers) or only on request? Never delete on the provider, correct?
7. Session storage: encrypted persistent Chromium profile per account, or a Playwright storageState file? How should re-auth be requested from the user when 2FA or session expiry hits?
8. Rate budget: maximum requests per minute and messages per hour for backfill and polling, and the stop-after-N-failures threshold.
9. Should MailBridge auto-detect Premium + IMAP and switch transport, or leave transport selection to the user?
10. Scope of non-mail data: contacts and calendar are separate mail.com features with their own export paths. In scope or not?
11. How do we handle the next Lightmailer-style disappearance: is the fallback "pause and tell the user" or "attempt DOM scraping of whatever page appears"?
12. Do we need a first-run consent screen citing Terms 8.7/8.1 and the Premium-IMAP alternative, and should it be logged?
13. Local archive retention versus mail.com quota: confirm we never auto-delete provider mail to free space (section 7.3 item 4).

---

## Appendix A: Official sources consulted

| Topic | URL |
|---|---|
| POP, IMAP and SMTP are Premium features | https://support.mail.com/pop-imap/imap/imap.html |
| Activate or deactivate POP3 and IMAP (off by default, auto-off after non-use) | https://support.mail.com/pop-imap/toggle.html |
| Server data, SMTP auth, no SMTP-after-POP | https://support.mail.com/pop-imap/setup-emailprogram-fails.html |
| Outlook IMAP setup (imap.mail.com:993, smtp.mail.com:587) | https://support.mail.com/pop-imap/imap/outlook.html |
| Outlook POP3 setup (pop.mail.com:995, Premium only) | https://support.mail.com/pop-imap/pop3/outlook.html |
| POP3 default removes mail from server | https://support.mail.com/pop-imap/missing-emails.html |
| Data portability (POP3 for e-mail, CSV, contacts, organizer) | https://support.mail.com/account/managing/export-data.html |
| Premium features | https://www.mail.com/mail/premium/ |
| Free features (65 GB, 2 GB cloud, 10 aliases, 30 MB attachments) | https://www.mail.com/mail/ |
| Storage limits and retention defaults | https://www.mail.com/mail/email-storage/ |
| Trash default storage time 1 day | https://support.mail.com/email/organizing-and-searching/trash.html |
| Setting the storage time | https://support.mail.com/email/folders/storagetime.html |
| Attachment size (Premium 100 MB; free >50 MB notice) | https://support.mail.com/premium/email/file-attachment.html |
| 2FA setup (TOTP, SMS, re-login note) | https://support.mail.com/security/2fa/setup-twofactor.html |
| 2FA login (6-digit code) | https://support.mail.com/security/2fa/login.html |
| Manage Sessions | https://support.mail.com/security/general/view-and-terminate-sessions.html |
| Why is my account blocked | https://support.mail.com/security/why-account-blocked.html |
| Login troubleshooting (IP temporarily blocked, 6-month inactivity) | https://www.mail.com/blog/posts/cannot-sign-in/106 |
| General Terms and Conditions | https://www.mail.com/company/terms |
| External content blocked until allowed | https://support.mail.com/email/settings/externalcontent.html |
| robots.txt | https://www.mail.com/robots.txt |
| IMAP/POP/SMTP only with Premium (blog) | https://mail.com/blog/posts/what-is-imap-pop3/86 |

## Appendix B: Cross-reference projects and community sources (second-hand)

| Source | What it shows | Date signal | URL |
|---|---|---|---|
| fuergaosi233/mailcom-api (Go, MIT) | Login form POST to login.mail.com/login; navigator-lxa/navigator-bs /login handoff; Lightmailer /start?hint=nojs, /folderlist, /messagelist?folderId=, /messagedetail?mailId=, iframe /mailbody/; Properties/Subject/From/Received parsing; cookie export/restore; account.mail.com password change | Created 2026-07-23, last push 2026-08-08 | https://github.com/fuergaosi233/mailcom-api |
| ChinaXin-xin/mail.com.helper (Python) | Same Lightmailer flow with requests; /start?device=desktop&ott={ott}; pagination via next link; body iframe | Created and pushed 2026-06-28 | https://github.com/ChinaXin-xin/mail.com.helper |
| tanu360/maildotcom-sdk (TypeScript, MIT) | Mobile Trinity API on hsp2.mail.com and mobsi.mail.com; OAuth2 on oauth2.mail.com with client mailcom_mailapp_android; Trinity media types; SSE body previews and submission; web OAuth flow and settings-cats endpoints; web client mailcom_mailcheck_chrome | Created 2026-05-27, last push 2026-11-03 | https://github.com/tanu360/maildotcom-sdk |
| IanShaw027/openmail (MIT) | Treats mail.com as a cookie-based provider; fetch works, send "limited / provider rules" | Last push 2026-11-03 | https://github.com/IanShaw027/openmail |
| StackOverflow 45357884 (2017) | Python login attempt; mentions cookies cookieKID, cookiePartner, ushallpass; "must enable cookies" page | 2017, dated | https://stackoverflow.com/questions/45357884/ (page blocked by Cloudflare from the research machine; cited from search index) |
| jassweb mirror of StackOverflow 63253091 (2020) | Host list for mail.com webmail: navigator-lxa, cats.navigator-lxa, account-lxa, AddressBook.navigator-lxa, ooEditor.mail.com, wa.mail.com, i0.mail.com, dl.mail.com, mailderef.mail.com, plus non-ASCII clientName note | 2020, dated | https://jassweb.com/solved/solved-access-webmaili-email-com-emails-over-basic-html-version-website-from-basic-tb-webbrowser-closed/ |
| Cordial how-to (header viewing) | mail.com webmail: "i" icon next to the timestamp opens a popup with headers | undated | https://support.cordial.com/hc/en-us/articles/360043385492-View-headers-of-an-email-message |
| Community extension audit page | navigator-lxa.mail.com described as backend for mail-check | undated | https://is-extension-safe.online/gmx-mailcheck |
| canarymail blog | Premium price figures (9.99 USD/3 months, 29.99 USD/year, 47.87 USD/year with 110 GB) | undated | https://canarymail.io/blog/mail-com-alternatives |
| Third-party IMAP settings pages | Corroborate Premium-only IMAP, off by default | various | https://emailna.net/email-settings/mail-com, https://bluemail.me/help/mail-com-account, https://gotemail.net/email-settings/mail-com |

## Appendix C: First-hand unauthenticated observation log (2026-12-20)

All probes were unauthenticated GET/TCP/DNS checks. No credentials were used.

DNS (system resolver and Cloudflare DoH at cloudflare-dns.com, type A):
- Resolve: mail.com (217.72.199.107, .108), www.mail.com, login.mail.com (74.208.232.211), navigator-lxa.mail.com (74.208.232.215), mlogin.mail.com (74.208.232.8), hsp2.mail.com (74.208.232.223), oauth2.mail.com (74.208.232.226), auth.mail.com (74.208.232.226), account.mail.com (74.208.232.9), settings-cats.mail.com (74.208.232.200), imap.mail.com (74.208.114.69), pop.mail.com (74.208.114.70), smtp.mail.com (74.208.114.75).
- NXDOMAIN (system resolver and Cloudflare DoH): lightmailer.mail.com, navigator-bs.mail.com, mobsi.mail.com, emailapi.mail.com.

TCP connect:
- Open: imap.mail.com 993 and 143; pop.mail.com 995 and 110; smtp.mail.com 587 and 465; www.mail.com 443; login.mail.com 443; navigator-lxa.mail.com 443; hsp2.mail.com 443; oauth2.mail.com 443; account.mail.com 443; settings-cats.mail.com 443.
- Timed out: smtp.mail.com 25; mlogin.mail.com 443 (host resolves; connection did not complete within 4 s).

HTTP:
- GET https://www.mail.com/ returns 200, Server nginx, HSTS max-age 31536000, Content-Security-Policy-Report-Only (connect-src includes *.mail.com), Set-Cookie GDNA=true (Max-Age 2592000, Domain=mail.com). HTML contains exactly one form[data-mod-name="loginform"], action https://login.mail.com/login, method post, hidden fields listed in section 4.1, inputs username and password, anchor.keep-login "Keep me logged in", link https://www.mail.com/premiumlogin, link https://password.mail.com. Grep of the HTML found zero occurrences of captcha, recaptcha, hcaptcha, turnstile.
- GET https://login.mail.com/login returns 303 See Other, Location https://support.mail.com/, Server nginx, Set-Cookie __Host-ls.rec (Max-Age 15768000, Secure, HttpOnly, SameSite=None).
- GET https://navigator-lxa.mail.com/ and /mail return 302 Found, Location https://www.mail.com, Server platform-mesh, X-Request-Id header.
- GET https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/folders?absoluteURI=false returns 401 Unauthorized, content-type application/problem+json.
- GET https://oauth2.mail.com/authorize returns 400 Bad Request, content-type application/json, Server platform-mesh.
- GET https://www.mail.com/robots.txt: Disallow /ajax/, /Site/, /*?ls=*, /*?localePreference=*, /*;jsessionid=*, /*;kid=*, plus named bot blocks including Python-urllib.
