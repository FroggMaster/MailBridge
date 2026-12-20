# mail.com mobile API (hsp2.mail.com, "Trinity") research for MailBridge

Research date: 2026-12-20
Author: Explorer subagent
Status: desk research from public sources plus unauthenticated first-hand probes. No account was used, no credentials were sent, no login was attempted, no mail was sent, no package was installed, and no project file was changed other than this document.

Scope: the JSON API on `hsp2.mail.com` that the unofficial TypeScript package `tanu360/maildotcom-sdk` (version 2.0.0, commit `2e609da`, pushed 2026-11-03) calls the "mail.com mobile API", together with the `oauth2.mail.com` authorization server it uses and the `settings-cats.mail.com` web-settings surface the same package uses for alias mutations. The package's provenance, the official Android app's version, and every unauthenticated observation made on 2026-12-20 are reported separately from mail.com's own statements.

Method: read the full SDK source, tests, docs and changelog from the pinned commit; read the public `Delitants/mailcom-bridge` repository (created 2026-12-20) as a second cross-reference; fetched mail.com Terms and official support pages; issued unauthenticated GET requests only, with no cookies from a user, no tokens and no credentials. Unauthenticated probes are listed in Appendix A.

Confidence legend (same convention as `docs/research/mailcom.md`):

| Label | Meaning |
| --- | --- |
| VERIFIED | Stated in official mail.com pages or legal terms, or observed first-hand on 2026-12-20 (Appendix A). |
| CROSS-REFERENCE | Read in third-party source code, package metadata or write-ups (including the SDK and the Delitants bridge). Second-hand and not confirmed by mail.com. |
| INFERRED | Reasoned from verified or cross-reference facts, not directly observed. |
| UNKNOWN | No information found anywhere. Not a claim. |

---

## 0. Executive summary

- **The host and the client are real and alive.** `hsp2.mail.com` answers an unauthenticated request with `401 application/problem+json` (VERIFIED, Appendix A). The OAuth client id `mailcom_mailapp_android` with the custom redirect scheme `com.mail.androidmail.redirect://authorization_code_grant` is still accepted: a `GET https://oauth2.mail.com/authorize` with those parameters returned `303` to `https://auth.mail.com/loginapp/oauth2?client_id=mailcom_mailapp_android&state=...&authcode-context=...&login_hint=...`, not an `invalid_client` error (VERIFIED, Appendix A).
- **The official app's identity is the whole authentication story.** The SDK obtains tokens by driving the app's OAuth authorization-code flow on `oauth2.mail.com`, logging in through the ordinary `login.mail.com/login` form, and exchanging the code with HTTP Basic auth whose password is a 40-character static secret embedded in the SDK's public source (CROSS-REFERENCE: S3 `constants.ts` L18-L22; S2 `client.ts` L906-L990). PKCE S256 is also used. No client attestation, device registration, Play Integrity token or push registration appears anywhere in the public flow (CROSS-REFERENCE: S2; S14).
- **The API surface is broad and structured.** The SDK exposes folders (list, create, update, move, expiry, delete), message search and folder listing, body as HTML or text, SSE body previews, read/star/spam/move/trash/delete batch updates, permanent delete and empty trash, drafts, send/reply/forward over SSE, attachment and thumbnail downloads, aliases, quota, settings and recipient validation (CROSS-REFERENCE: S2; S4).
- **There is no raw RFC 822 source anywhere in the public surface.** Message JSON carries a small `mailHeader` subset, an `attribute` block and attachment metadata. The body endpoint returns rendered HTML or text. Fidelity is `Reconstructed` only, in the sense of ADR-0007, never `OriginalMime` (CROSS-REFERENCE: S4 `types.ts`; S2 L517-L530).
- **Read state is probably controllable, but this is the key live unknown.** The SDK's `getBody()` marks a message read by issuing a separate `MailBatchUpdate` POST after the body GET; `markRead: false` skips that POST (CROSS-REFERENCE: S2 L517-L530, L656-L658). Whether the body GET itself changes state on the server cannot be determined from source and must be measured. Previews (`POST /Mail/bodypreviews`) are never followed by a read update (CROSS-REFERENCE: S2 L532-L547).
- **The surface is undocumented, single-maintainer and already drifting.** Media types are versioned by suffix (`folders-v5`, `batchupdate-v2`, `settings-v2`), there is no version in the path, and no rate limit was found in any public source (CROSS-REFERENCE: S3; UNKNOWN). The SDK embeds app version 9.8.0, while the Play Store listing for `com.mail.mobile.android.mail` shows version 9.23.4 (CROSS-REFERENCE: S3; VERIFIED, Appendix A). One of the SDK's three hosts, `mobsi.mail.com` (its token validation call), is NXDOMAIN (VERIFIED, Appendix A). No public evidence was found of mail.com blocking third-party clients or of mail.com permitting them.
- **Compliance exposure is concentrated in identity and derivation, not in volume.** Presenting the app's client id, static secret, User-Agent and `X-Ui-App` from a non-app program engages Terms 4.2.5.1(iii) (derivation from the object program), 4.2.6 (online software "designed to be used through the mail.com user interface"), 8.7 (scripts) and arguably 8.1 (VERIFIED quotes: S15). It also contradicts the recorded line in `docs/research/mailcom.md` section 7.3 item 3 ("No use of embedded app credentials ... not mailcom_mailapp_android").
- **Verdict: not a primary transport. At most an opt-in fallback**, and only after the maintainer explicitly amends the recorded no-app-credentials line and the live probe in section 7 passes. It buys structure, token sessions and independence from the SPA's DOM; it does not buy fidelity (still `Reconstructed`), it requires app impersonation, and its long-term acceptance by the provider is unknown.
- **Probe cost is small and bounded.** One operator-driven OAuth login (TOTP entered by the operator), one code exchange, one refresh, and three read-mostly API calls: folders, five inbox rows, and one synthetic body with a read-state comparison before and after. Stop rules match ADR-0011 and ADR-0010.

---

## 1. The OAuth flow in detail

### 1.1 Hosts, paths and first-hand status

| Host / path | Role | Evidence | Confidence |
| --- | --- | --- | --- |
| `https://oauth2.mail.com/authorize` | Authorization endpoint, authorization-code grant | S2 L916-L925; 400 `{"error":"invalid_request","error_description":"Missing or invalid parameters: redirect_uri"}` without params, 303 with the app parameters | VERIFIED (status and redirect), CROSS-REFERENCE (parameters) |
| `https://oauth2.mail.com/authcode` | Redirect target after the login form; bounces to the app redirect URI | S2 L940-L965; first-hand chain stops at the login page because no session exists | CROSS-REFERENCE |
| `https://oauth2.mail.com/token` | Token and refresh endpoint; also revoke (`DELETE`) | S2 L1026-L1044, L304-L320; unauthenticated GET returns 403 with empty `text/plain` body | VERIFIED (403 GET), CROSS-REFERENCE (token shape) |
| `https://auth.mail.com/loginapp/oauth2` | Login application page; receives `authcode-context` | S2 L927-L932; `302` to `https://support.mail.com/` without a session | VERIFIED (redirect), CROSS-REFERENCE (role) |
| `https://auth.mail.com/login/error` | `loginErrorURL` | S2 L944 | CROSS-REFERENCE |
| `https://login.mail.com/login` | Password form POST target | S2 L939-L958; prior research verified the 303 bare GET | CROSS-REFERENCE (mobile flow), VERIFIED (endpoint exists) |
| `https://login.mail.com/login/totp` | Two-factor form action (post password) | S14 `oauth-login.mjs` L60-L85, L133-L159; fixtures only | CROSS-REFERENCE |
| `https://hsp2.mail.com/service` | API base; whole prefix is behind auth | S3 L3; `GET /service/` returns 401 problem+json | VERIFIED (401), CROSS-REFERENCE (use) |
| `https://hsp2.mail.com/.well-known/oauth-protected-resource` | OAuth protected-resource metadata (RFC 9728) | 200 `{"resource":"http://hsp2.mail.com","bearer_methods_supported":["header"],"tls_client_certificate_bound_access_tokens":true}` | VERIFIED first-hand |
| `https://mobsi.mail.com/rest/MobSI/UserData` | SDK's token validation (`HEAD`) and user data | S2 L287-L302, L773-L779; NXDOMAIN | VERIFIED (NXDOMAIN), CROSS-REFERENCE (use) |

Notable first-hand detail: the 303 from `/authorize` sets the cookie `__Host.rts-rec` on `oauth2.mail.com` (Max-Age 15552000, Secure, HttpOnly, SameSite=None); the 401 from `hsp2.mail.com` does **not** carry a `WWW-Authenticate` header, whereas `settings-cats.mail.com` returns `WWW-Authenticate: Bearer resource_metadata="https://settings-cats.mail.com/.well-known/oauth-protected-resource"` (VERIFIED, Appendix A).

### 1.2 The Android authorization-code flow, step by step

All steps below are CROSS-REFERENCE to S2 `client.ts` L906-L990 unless marked otherwise.

1. **Prepare PKCE and state.** `code_verifier` is 48 random bytes, base64url encoded (64 characters). `code_challenge` is base64url(SHA-256(verifier)). `state` is 48 random bytes, base64url encoded.
2. **Start authorization.** `GET https://oauth2.mail.com/authorize` with query parameters, exactly: `client_id=mailcom_mailapp_android`, `redirect_uri=com.mail.androidmail.redirect://authorization_code_grant`, `response_type=code`, `state=<state>`, `code_challenge=<challenge>`, `login_hint=<account email>`, `code_challenge_method=S256`. No `scope` parameter is sent (CROSS-REFERENCE: S2 L916-L925; the parameter names and the 303 target are VERIFIED first-hand).
3. **Login application.** The 303 target is `https://auth.mail.com/loginapp/oauth2?client_id=mailcom_mailapp_android&state=...&authcode-context=<opaque>&login_hint=...` (VERIFIED first-hand; S2 reads only `authcode-context`). The SDK fetches that URL with a WebView User-Agent and a simple cookie jar, using manual redirects.
4. **Password login.** `POST https://login.mail.com/login`, `Content-Type: application/x-www-form-urlencoded`, with headers `Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8`, `Origin: https://auth.mail.com`, `Referer: <the login application URL>`. Form fields: `password`, `service=oauth2`, `successURL=https://oauth2.mail.com/authcode?authcode-context=<ctx>`, `loginFailedURL=https://auth.mail.com/loginapp/oauth2?status=login_failed&login_hint=<email>&authcode-context=<ctx>`, `loginErrorURL=https://auth.mail.com/login/error`, `statistics=` (empty), `username=<email>`. A failure redirect matching `status=login_failed`, `/login/error` or `loginerror` is raised as `MailComAuthError` ("login failed. Check the account email and password").
5. **Authorization code.** On success the login POST returns a redirect to `https://oauth2.mail.com/authcode?authcode-context=...` (the SDK test fixture also shows `auth_time` and `ott`, which are fixture values: S8 `client.test.ts` L969). Fetching it returns a redirect to `com.mail.androidmail.redirect://authorization_code_grant?code=<code>&state=<state>`. The SDK reads the `Location` header; it never follows the custom scheme.
6. **Code exchange.** `POST https://oauth2.mail.com/token`, headers: `Authorization: Basic <base64("mailcom_mailapp_android:" + 40-character static secret)>` (the SDK constant `DEFAULT_ANDROID_OAUTH_BASIC_AUTH`, described in section 1.3), `Accept: */*`, `Content-Type: application/x-www-form-urlencoded;charset="UTF-8"`, plus the app headers (`Accept-Charset: utf-8`, `Accept-Language: en-IN,en-GB;q=0.9,en;q=0.8`, the app User-Agent, `X-Ui-App: mailcom.android.androidmail/9.8.0`). Form: `grant_type=authorization_code`, `code`, `redirect_uri=com.mail.androidmail.redirect://authorization_code_grant`, `client_id=mailcom_mailapp_android`, `code_verifier`. The response is JSON with `access_token`, `refresh_token`, `expires_in`, `token_type`, `scope` (fields per S4 `OAuthTokenResponse`; test fixture values 3600 seconds: S8 `client.test.ts` L946).
7. **Immediate refresh.** The SDK does not use the code-grant access token directly. `loginWithAndroidOAuth()` ends with a call to `refresh(token.refresh_token, DEFAULT_ANDROID_OAUTH_BASIC_AUTH)` (S2 L989). The refresh POST uses the same Basic auth and headers with `grant_type=refresh_token`, `refresh_token=<token>`, and `scope=<FULL_ACCESS_SCOPE>`, defined verbatim as: `mailbox_user_full_access mailbox_user_status_access hsp_user_full_access onlinestorage_user_meta_read onlinestorage_user_meta_write foo bar` (S3 L24-L25). The test fixture shows the refreshed token replacing the first one (S8 `client.test.ts` L946-L951).
8. **Session.** Stored as `{accessToken, refreshToken, accountEmail, createdAt, updatedAt, expiresAt}` with `expiresAt = now + expires_in * 1000` when `expires_in` is present; file store writes JSON with owner-only permissions and a temp-file rename (CROSS-REFERENCE: S2 L1046-L1057; S6 `session-store.ts`).
9. **Refresh on 401.** The HTTP client retries an authorized request once after `onUnauthorized()`; if the refresh is rejected (400 `invalid_grant`) and a password is configured, the SDK deletes the stored session and runs a full password login again, then retries (CROSS-REFERENCE: S6 `http.ts` L56-L59; S2 L865-L874; S8 `auth-recovery.test.ts` L98-L120). This automatic password re-login conflicts with ADR-0011 and must not be replicated by any adapter.
10. **Logout.** `DELETE https://oauth2.mail.com/token` with header `refresh_token: <refresh token>` and no `Authorization`; the local session is cleared even when the revoke call fails (CROSS-REFERENCE: S2 L304-L320; S8 `client.test.ts` L1135-L1190).

### 1.3 Client identity and the secret

- **Client id:** `mailcom_mailapp_android` (CROSS-REFERENCE: S3 L18; VERIFIED first-hand: the authorize endpoint accepts it and redirects to the login application).
- **Redirect URI:** `com.mail.androidmail.redirect://authorization_code_grant` (CROSS-REFERENCE: S3 L19; the authorize endpoint accepted it on 2026-12-20, VERIFIED).
- **Secret:** the SDK ships a constant HTTP Basic value. Decoded locally, it is `mailcom_mailapp_android` plus a 40-character opaque secret. The secret is not reproduced in this document. A second public constant, `DEFAULT_WEB_OAUTH_BASIC_AUTH`, decodes to `mailcom_mailcheck_chrome` plus a 40-character secret, and `DEFAULT_SETTINGS_OAUTH_BASIC_AUTH` decodes to `mailcom_mailset_root_live:*******` literally (seven asterisks, a placeholder) (CROSS-REFERENCE: S3 L21-L22; S7 `web-aliases.ts` L9-L13).
- **Kind of client:** the flow carries a static Basic secret in every token request and also sends PKCE S256. This is the pattern of a distributed installed-app credential that the server may or may not verify: from the client side it is a secret embedded in an app, not true confidential-client security. Whether the token endpoint would accept the authorization-code exchange without the Basic secret, or with a wrong one, is UNKNOWN and was not tested (testing it would be an authentication attempt).
- **PKCE role:** the verifier is generated by whoever runs the client, so PKCE here proves continuity of the same script, not possession of the official app.
- **Origin of the credential:** the SDK does not document how the client id, secret, media types or paths were obtained. The public author's repository list is dominated by app reverse-engineering projects (WhatsApp private API, Facebook and Instagram SSL-pinning bypasses, Tutanota reverse engineering, Kiro and ChatJimmy reverse APIs) (CROSS-REFERENCE: S13). The inference that the credential was extracted from the mail.com Android app is INFERRED, not stated.
- **App version strings:** `APP_USER_AGENT` is `mailcom.android.androidmail/9.8.0 Dalvik/2.1.0 (Linux; U; Android 13; SM-S908E Build/TQ2B.230505.005.A1)`; `X-Ui-App` is `mailcom.android.androidmail/9.8.0`; the login leg uses a WebView UA containing `[APPNME/mailcom.android.androidmail;APPVS/9.8.0;APPTNME/andall]` (CROSS-REFERENCE: S3 L5-L16). The current Play Store listing is package `com.mail.mobile.android.mail`, version 9.23.4 (VERIFIED first-hand, Appendix A; APKMirror search snippets show the same package from 9.10.1 through 9.23.4 between June and December 2026, CROSS-REFERENCE: S21).

### 1.4 Scopes, grants, lifetimes

| Item | Value | Confidence |
| --- | --- | --- |
| Grants | `authorization_code`, `refresh_token` | CROSS-REFERENCE (S2 L972-L981, L264-L275) |
| Authorize scope | none sent | CROSS-REFERENCE (S2 L916-L925) |
| Refresh scope | `mailbox_user_full_access mailbox_user_status_access hsp_user_full_access onlinestorage_user_meta_read onlinestorage_user_meta_write foo bar` | CROSS-REFERENCE (S3 L24-L25) |
| Code-grant response | `access_token`, `refresh_token`, `expires_in`, `token_type`, `scope` | CROSS-REFERENCE (S4 L28-L36) |
| Access token lifetime | taken from `expires_in`; real value UNKNOWN (fixture: 3600) | CROSS-REFERENCE / UNKNOWN |
| Refresh token lifetime | UNKNOWN | UNKNOWN |
| Token rotation on refresh | UNKNOWN; SDK keeps the old refresh token when the response omits one | CROSS-REFERENCE (S2 L1046-L1057) / UNKNOWN |
| Revocation | `DELETE /token` with `refresh_token` header; reset of mobile logins in account settings | CROSS-REFERENCE (S2 L304-L320); VERIFIED (support page wording: S16, S18) |
| Refresh margin | none; refresh only after a 401 | CROSS-REFERENCE (S6 `http.ts` L56-L59) |
| Auth scheme on API | `Authorization: Bearer <access_token>` | CROSS-REFERENCE (S6 `http.ts` L47-L50) |

The literal `foo bar` in the scope list is reproduced as it appears in source; whether the server honours, rejects or ignores those tokens is UNKNOWN.

### 1.5 Attestation, device binding and push

- No Play Integrity, SafetyNet, DeviceCheck, hardware-backed key, device id, installation id, FCM/APNs token or push registration appears in the SDK, its tests, the Delitants flow, or any other public source reviewed (CROSS-REFERENCE: S2, S3, S8, S14; absence).
- The only app-shaped signals sent are: client id, the static Basic secret, PKCE, the WebView User-Agent on the login leg, and the app User-Agent plus `X-Ui-App` on token and API calls (CROSS-REFERENCE: S2 L992-L1010, L1026-L1044; S3 L11-L16).
- The hsp2 protected-resource metadata advertises `tls_client_certificate_bound_access_tokens: true`, but no client certificate is requested in practice: the SDK uses plain `fetch` and the unauthenticated probes completed over ordinary TLS (VERIFIED, Appendix A; CROSS-REFERENCE: S2). This is a capability flag, not evidence of a requirement.
- Push notifications are a feature of the mail.com Mail app (support pages mention them: S17; Play Store description: S20). Nothing in the public API flow requires push registration. Whether the provider silently checks IP, TLS or header consistency is UNKNOWN; a scripted client on a desktop OS with the Android User-Agent is the kind of mismatch such a check would see if one existed (INFERRED risk, not observed).

### 1.6 Two-factor authentication in this flow

- The operator's account has 2FA enabled (project context; live observations header). The SDK does not handle a TOTP page: `requiredLocation()` expects a `Location` header after the login POST and throws `Android OAuth login redirect did not include Location header (HTTP 200: ...)` when the server answers with an HTML page (CROSS-REFERENCE: S2 L1012-L1024).
- The third-party Delitants bridge extends the same flow: after the password POST, if a page is returned it parses a single form whose action is `https://login.mail.com/login/totp` and method is POST, collects its fields (for example `csrf`), adds `totp` (six digits) plus the submit button, and posts it, for up to three codes (CROSS-REFERENCE: S14 `oauth-login.mjs` L60-L85, L133-L159; mocked tests only). Its path names (`auth.mail.com/interception`) come from its own fixtures, not from a live capture (S14 `test/oauth-login.test.mjs` L23-L36).
- This is scripted submission of a TOTP code supplied by the operator. ADR-0011 says the operator completes the second factor and that an account with 2FA never logs in unattended; a script that prompts for the code is operator-present but is not a headed browser. The probe plan (section 7) uses the browser for the login leg instead.

### 1.7 Mobile app versus server-side client

| Capability | Official Android app | Server-side scripted client | Confidence |
| --- | --- | --- | --- |
| Use the embedded client credential without extracting it | Yes, by construction | No, must copy the static secret from the SDK or extract it | INFERRED |
| Run the login leg inside a real Android WebView | Yes | Only by sending a WebView User-Agent over HTTP | INFERRED |
| Handle the custom-scheme redirect natively | Yes | Reads the `Location` header instead | INFERRED / CROSS-REFERENCE |
| Receive push notifications | Yes (FCM assumed; support pages confirm push exists) | No | VERIFIED (push exists), INFERRED (FCM) |
| Play Integrity or equivalent | Unknown whether the app uses it | Cannot produce a genuine verdict | UNKNOWN |
| Refresh tokens and run without a device or screen | n/a | Yes | CROSS-REFERENCE (S2) |
| Read and send mail, folders, drafts, actions | Presumably, plus features not in the SDK | All SDK methods | CROSS-REFERENCE / UNKNOWN for app parity |
| Raw RFC 822 source | Not exposed by any public API surface found | Same | CROSS-REFERENCE / UNKNOWN |

---

## 2. The API surface

### 2.1 Conventions

- Base URL: `https://hsp2.mail.com/service`; mailbox base: `https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox`; account base: `https://hsp2.mail.com/service/massrv` (CROSS-REFERENCE: S3 L3; S2 L1087-L1089, L765-L771).
- Every authorized request carries `Authorization: Bearer <access_token>`, `Accept-Charset: utf-8`, `Accept-Language: en-IN,en-GB;q=0.9,en;q=0.8`, the app User-Agent `mailcom.android.androidmail/9.8.0 ...` and `X-Ui-App: mailcom.android.androidmail/9.8.0` (CROSS-REFERENCE: S3 L11-L16; S6 `http.ts` L31-L50). JSON requests default to `Content-Type: application/json` when no vendor type is set.
- Vendor media types (CROSS-REFERENCE: S3 L32-L52): folders `application/vnd.ui.trinity.folders-v5+json`; folder `application/vnd.ui.trinity.folder-v2+json`; folder create `application/vnd.ui.trinity.folder.create+json; charset=utf-8`; folder update `application/vnd.ui.trinity.folder.update+json`; messages `application/vnd.ui.trinity.messages+json`; mail query `application/vnd.ui.trinity.mailquery+json`; minimal message `application/vnd.ui.trinity.minimalmailmessage+json`; minimal address `application/vnd.ui.trinity.minimalmailaddress-v3+json`; batch update `application/vnd.ui.trinity.message.batchupdate-v2+json`; batch update result `application/vnd.ui.trinity.message.batchupdate.result-v2+json`; validation request/response `application/vnd.ui.trinity.email-address-validation-request+json` / `-response+json`; settings `application/vnd.ui.trinity.settings-v2+json`; quotas `application/vnd.ui.trinity.quotas+json`; mail addresses `application/vnd.ui.trinity.mailaddress.list-v5+json`; HTML body `text/vnd.ui.insecure+html; removeCharsetMetaInfo=true`; preview SSE `text/event-stream; length=300; builder=html`; event stream `text/event-stream`; URI list `text/uri-list`.
- Resource identifiers: mail id is the `attribute.mailIdentifier` value or the last segment of `mailURI` after `Mail/`; relative mail URIs are `../../Mail/{id}`; folder URIs are `/Folder/{id}`; attachment id is taken from `attachmentURI` after `Attachment/` (CROSS-REFERENCE: S6 `id.ts`; S2 L24-L30, L1103-L1106).
- `absoluteURI=false` is passed on most calls (CROSS-REFERENCE: S2).
- Errors: any non-2xx becomes `MailComApiError` with the status, method, URL and a body snippet up to 300 characters (CROSS-REFERENCE: S6 `http.ts` L61-L74). A 401 on an authorized call triggers one refresh and retry (section 1.2 step 9).

### 2.2 Operation table

| Capability | Method and path (under `/service/msgsrv/Mailbox/primaryMailbox` unless noted) | Request | Response | Confidence |
| --- | --- | --- | --- | --- |
| Folder list | `GET /folders?absoluteURI=false` | `Accept: folders-v5` | `{folders: Folder[]}` | CROSS-REFERENCE (S2 L322-L329) |
| Folder create | `POST /Folder?absoluteURI=false` | `Accept: folder-v2`; `Content-Type: folder.create`; `{folderName, folderType}` (`folderType` defaults `USER_DEFINED`) | `Folder` | CROSS-REFERENCE (S2 L331-L347) |
| Folder update (rename, move, expiry) | `POST /Folder/{folderId}?absoluteURI=false` | `Accept: folder-v2`; `Content-Type: folder.update`; patch `{folderName?, parentFolderURI?, expire?}` | `Folder` | CROSS-REFERENCE (S2 L349-L372) |
| Folder delete | `DELETE /Folder/{folderId}?absoluteURI=false` | `Accept: application/json` | 2xx, no body read | CROSS-REFERENCE (S2 L374-L382) |
| Search / query | `POST /Mail/Query?absoluteURI=false` | `Accept: messages`; `Content-Type: mailquery`; `{amount, excludeFolderTypeOrId, include:[{conditions:[...]}], orderBy, preferAbsoluteURIs:false}` | `{mailsURI?, mail: MailMessage[], totalCount?, unreadCount?}` | CROSS-REFERENCE (S2 L384-L403) |
| Folder mail list | `GET /Folder/{folderId}/Mail?absoluteURI=false&orderBy=INTERNALDATE%20desc[&amount][&condition][&tagsShowAll]` | `Accept: messages` (JSON) or `text/uri-list` (URIs) | `MessagesResponse` or text URI list (`#` comments ignored) | CROSS-REFERENCE (S2 L417-L438; S6 `id.ts` L32-L38) |
| Delta sync | same list with `condition=mail.internaldate.after:<epoch ms>` and `Accept: text/uri-list` | as above | URI list of changed mail | CROSS-REFERENCE (S2 L497-L515) |
| Body (HTML) | `GET /Mail/{mailId}/Body?absoluteURI=false` | `Accept: text/vnd.ui.insecure+html; removeCharsetMetaInfo=true` | HTML text | CROSS-REFERENCE (S2 L517-L530) |
| Body (text) | same | `Accept: text/plain` | plain text | CROSS-REFERENCE (S2 L525) |
| Body previews | `POST /Mail/bodypreviews` | `Accept: text/event-stream; length=300; builder=html`; form `mailIdentifier=<id>&mailIdentifier=<id>...` | SSE; JSON data items `{mailIdentifier, preview}` | CROSS-REFERENCE (S2 L532-L547; S5 `sse.ts`) |
| Read / unread / star / unstar | `POST /MailBatchUpdate` | `Accept: batchupdate.result-v2`; `Content-Type: batchupdate-v2`; `{read?: bool, flagged?: bool, ...patch, mailURIs:[...]}` | map `{<mailId>: {status, detail?}}` (fixture `{"123":{"status":204,"detail":"SUCCESS"}}`) | CROSS-REFERENCE (S2 L639-L658; S8 `client.test.ts` L396) |
| Spam / not spam / move / trash | `POST /MailBatchUpdate` with `{folderType:"SPAM"|"INBOX"|"TRASH", flagged:false}` or `{folderURI:"/Folder/{id}"}` | as above | as above | CROSS-REFERENCE (S2 L660-L674) |
| Permanent delete | `POST /MailBatchDelete` | form `mailURI=../../Mail/{id}` (repeated) and `moveToTrash=false` | 2xx, no body read | CROSS-REFERENCE (S2 L676-L690) |
| Empty trash | `DELETE /Folder/TRASH/Mail?absoluteURI=false&moveToTrash=false` | `Accept: application/json` | 2xx, no body read | CROSS-REFERENCE (S2 L692-L700) |
| Attachment download | `GET /Mail/{mailId}/Attachment/{attachmentId}` | `Accept` default | binary; `Content-Type`, `Content-Disposition` | CROSS-REFERENCE (S2 L702-L729) |
| Attachment thumbnail | same path | `Accept: image/vnd.ui.trinity.thumbnail+jpg; width="100"; height="100";` | image | CROSS-REFERENCE (S2 L709-L711) |
| Drafts list | folder mail list for `DRAFTS` | as folder list | `MessagesResponse` | CROSS-REFERENCE (S2 L593-L597) |
| Draft create | `POST /Folder/DRAFTS/Mail?absoluteURI=false&MailSizeLimitExceededExceptionMapper.explicitCode=true` | `Accept: application/json`; `Content-Type: minimalmailmessage`; minimal message JSON | 201 with body or empty body plus `Location: ../../Mail/{id}` | CROSS-REFERENCE (S2 L599-L617, L831-L852) |
| Draft update | `POST /Mail/{draftId}?absoluteURI=false&MailSizeLimitExceededExceptionMapper.explicitCode=true` | `Accept: application/vnd.ui.trinity.message+json`; `Content-Type: minimalmailmessage` | as draft create | CROSS-REFERENCE (S2 L619-L637) |
| Draft delete | `POST /MailBatchUpdate` | JSON `{folderType:"TRASH", flagged:false, mailURIs:[...]}` | as batch update | CROSS-REFERENCE (S2 L202, L672-L674) |
| Send | `POST /Mailsubmission?@SUBMISSION-TRANSIENT-UUID=<uuid>&MailSizeLimitExceededExceptionMapper.explicitCode=true` | `Accept: text/event-stream`; `Content-Type: minimalmailmessage`; minimal message JSON | SSE: `event: success` with `data: ../uas/Mailsubmission/-1/<urlencoded Message-ID>`, or `event: error` with error text | CROSS-REFERENCE (S2 L549-L553, L794-L806, L1067-L1085; S5 L50-L68) |
| Reply | Submit with `@SUBMISSION-TRANSIENT-IN-REPLY-TO=<mailId>` plus the UUID and explicitCode parameters | payload built like send (optional `to` defaults to original `mailHeader.from`, subject prefixed `Re:` if needed) | as send | CROSS-REFERENCE (S2 L555-L575, L1154-L1158) |
| Forward | Submit with `@SUBMISSION-TRANSIENT-FORWARDED-ORIGINAL=<mailId>` plus the UUID and explicitCode parameters | payload built like send (subject prefixed `Fwd:` if needed) | as send | CROSS-REFERENCE (S2 L577-L591, L1160-L1164) |
| Aliases list | `GET /service/massrv/MailAccount/accountId/emailaddresses?absoluteURI=false&q.type.in=SENDER,MAIL_COLLECT&q.state.in=ACTIVE` | `Accept: mailaddress.list-v5` | `{mailaddresslist: Alias[]}` | CROSS-REFERENCE (S2 L731-L736) |
| Alias display name | `PUT /service/massrv/MailAccount/accountId/EmailAddress/{address}` (`@` left unencoded) | `Content-Type: minimalmailaddress-v3`; full alias object with new `displayName` | 2xx, no body read | CROSS-REFERENCE (S2 L738-L763, L1208-L1210) |
| Recipient validation | `POST /service/massrv/MailAccount/emailaddressvalidations` | `Accept: validation-response`; `Content-Type: validation-request`; JSON array of addresses | JSON object | CROSS-REFERENCE (S2 L781-L792) |
| Quota | `GET /service/massrv/MailAccount/accountId/Quota` | `Accept: quotas` | JSON object (shape UNKNOWN) | CROSS-REFERENCE (S2 L227) |
| Settings | `GET /service/massrv/MailAccount/accountId/Setting` | `Accept: settings-v2` | JSON object (shape UNKNOWN) | CROSS-REFERENCE (S2 L228) |
| User data | `GET https://mobsi.mail.com/rest/MobSI/UserData` | `Accept: application/json` | JSON object; host is NXDOMAIN | CROSS-REFERENCE (S2 L773-L779); VERIFIED NXDOMAIN |

The `accountId` segment is literal in the SDK's request paths (for example `/MailAccount/accountId/Quota`); the SDK does not substitute the account's real identifier (CROSS-REFERENCE: S2 L227-L228, L733, L745). Whether the server treats `accountId` as a magic placeholder is UNKNOWN.

### 2.3 Folders

Folder JSON fields declared in the SDK: `folderIdentifier`, `quota` (object), `attribute` with `folderName`, `folderFullname`, `folderType`, `systemFolder`, nested `folders` (recursive), and `_links` (CROSS-REFERENCE: S4 L139-L156). Folder type values named in SDK code: `INBOX`, `SPAM`, `TRASH`, `DRAFTS`, `OUTBOX`, `USER_DEFINED`. `SENT` appears only in the Delitants bridge (CROSS-REFERENCE: S14 `imap.mjs` L22-L30). Folder deletion uses `DELETE`; whether mail inside the deleted folder is recoverable is UNKNOWN. Trash itself is a folder whose mail is removed by the empty-trash call and whose provider retention rules are documented by mail.com (prior research; VERIFIED there). Folder expiry is set with the `expire` field (days) on update.

### 2.4 Message list, search and the `mailquery` format

- Query body: `amount` (default 25 in SDK), `excludeFolderTypeOrId` (default `["TRASH","DRAFTS","OUTBOX"]`; `NO_SPAM_EXCLUDED_FOLDERS` adds `"SPAM"`), `include: [{ conditions: ["mail.header:from,replyTo,cc,bcc,to,subject:<value>"] }]`, `orderBy` default `"INTERNALDATE desc"`, `preferAbsoluteURIs: false` (CROSS-REFERENCE: S2 L384-L403; S3 L29-L30).
- Query grammar seen in public code is a header search only: `mail.header:<comma-separated header names>:<value>`, and a date condition `mail.internaldate.after:<epoch milliseconds>` used for delta sync (CROSS-REFERENCE: S2 L504, L1108-L1113). There is no body search, no boolean operator and no other operator in any public source. The value escapes backslash to `\\`, colon to `\:`, and CR/LF to a space; without escaping a literal colon the server answers 400 "Illegal condition" (CROSS-REFERENCE: S2 L1108-L1113; S9 CHANGELOG 1.0.5).
- Message JSON declared in the SDK: `mailURI`, `removalUri?`, `attribute` (`mailIdentifier`, `folderIdentifier`, `folderType`, `read`, `flagged`, `hasDownloadableAttachments`), `mailHeader` (`messageType?`, `from`, `to[]`, `cc[]`, `bcc[]`, `subject`, `date` in milliseconds, `priority`, `sensitivity`, `dispositionNotificationTo[]`), `mailBodyURI?`, `attachments` (`attachmentsURI?`, `attachment: MailAttachment[]`), `security` (object), with open index signatures for unknown keys (CROSS-REFERENCE: S4 L88-L137). The Delitants bridge additionally reads `attribute.internalDate`, `attribute.size` and `attribute.estimatedSize`, which are not in the SDK's declared types (CROSS-REFERENCE: S14 `imap.mjs` L13-L16, L431).
- Attachment metadata fields: `attachmentURI`, `temporaryURIfactoryURI?`, `contentType`, `contentId`, `filename`, `estimatedSize`, `malwareState`, `inline`, `vcard`, `calendar`, `thumbnail`, `contentHash` (CROSS-REFERENCE: S4 L102-L116).
- Pagination: the SDK sends only `amount`. The Delitants bridge adds `offset` (string, zero based) to `GET /Folder/{id}/Mail` with `amount` up to 1000 and walks pages while `offset < totalCount`; it also reads `totalCount` and treats the page's last `attribute.internalDate` as the age cutoff (CROSS-REFERENCE: S14 `bridge.mjs` L14-L20; `imap.mjs` L115-L138). `offset` is therefore CROSS-REFERENCE only and must be verified with a synthetic mailbox; no cursor, `page` or `before` parameter appears anywhere (absence).
- `listIncoming()` in the SDK scans every non-excluded folder and reads up to five folders concurrently (CROSS-REFERENCE: S2 L76, L440-L495). That is a burst pattern a budget layer must serialise.

### 2.5 Body and raw source

- Body is a single text response: rendered HTML when `Accept: text/vnd.ui.insecure+html; removeCharsetMetaInfo=true`, or plain text when `Accept: text/plain`. The SDK returns only the body string and discards response headers, so any charset carried in `Content-Type` is not captured by the SDK (CROSS-REFERENCE: S2 L517-L530).
- No raw RFC 822 or MIME source endpoint, parameter or response field exists in the SDK, its types, its tests, or the Delitants bridge (CROSS-REFERENCE: absence across S2, S4, S8, S14). Whether mail.com has an undocumented raw endpoint is UNKNOWN; finding it would require analysing the app or fuzzing the service, which this research did not do.

### 2.6 Read state, star, spam, move, delete

- All state changes are `MailBatchUpdate` POSTs with `mailURIs` as relative `../../Mail/{id}` paths and one of: `read: true|false`, `flagged: true|false`, `folderURI: "/Folder/{id}"`, `folderType: "SPAM"|"INBOX"|"TRASH"` (spam, not-spam and trash also pass `flagged: false`). The response maps each mail id to `{status, detail?}` (CROSS-REFERENCE: S2 L639-L674; S8 `client.test.ts` L396, L410-L413).
- Permanent delete uses `MailBatchDelete` with form fields, not JSON, and `moveToTrash=false`; empty trash deletes the whole `TRASH` folder mail (CROSS-REFERENCE: S2 L676-L700).
- No label, keyword, pin, mute or snooze API appears in any public source (absence).

### 2.7 Drafts

- Create and update send the same minimal message JSON as send (method `buildPayload`), to the `DRAFTS` folder or to the draft's mail path. The response is either a JSON `MailMessage` body or an empty 201 with a `Location` header pointing at `../../Mail/{draftId}`; when empty, the SDK refetches the draft list and matches the id from `Location` (CROSS-REFERENCE: S2 L599-L637, L831-L852; S8 `client.test.ts` L1003-L1133).
- Draft deletion is a move to trash through `MailBatchUpdate` (CROSS-REFERENCE: S2 L202).

### 2.8 Send, reply, forward and the SSE format

- Request: `POST /Mailsubmission` with `Accept: text/event-stream`, `Content-Type: application/vnd.ui.trinity.minimalmailmessage+json`. Query parameters: `@SUBMISSION-TRANSIENT-UUID=<uuid>` (random UUID when not supplied), `MailSizeLimitExceededExceptionMapper.explicitCode=true`, and for replies `@SUBMISSION-TRANSIENT-IN-REPLY-TO=<mailId>` or for forwards `@SUBMISSION-TRANSIENT-FORWARDED-ORIGINAL=<mailId>` (CROSS-REFERENCE: S2 L549-L591, L1067-L1085).
- Payload: `{mailHeader: {from, to[], cc[], bcc[], subject, date (ms), priority (default "3"), dispositionNotificationTo?[]}, htmlBody, attachments: [{contentType, filename, base64data}]}`. `htmlBody` is required by the SDK's type; there is no plain-text-only send method. `from` defaults to the default-sender alias (a GET to the aliases endpoint precedes the send). Attachments are validated for exactly one of `data` or `base64data` and a total of at most 25 MB before any request is made (CROSS-REFERENCE: S2 L57-L74, L808-L829, L1133-L1206; S4 L38-L60).
- Response is `text/event-stream`. The parser splits events on blank lines, collects `id`, `event` and `data` fields, ignores comment lines starting with `:`. For submission: the first `event: error` with data is raised as a `MailComError("mail.com submission failed: <data>")`; otherwise the first `event: success` data is treated as a location, its last path segment is URL-decoded and returned as `messageId`. A response without a success event is an error (CROSS-REFERENCE: S5 `sse.ts` L9-L68; S8 `client.test.ts` L65, L100).
- The success location format is `../uas/Mailsubmission/-1/<urlencoded Message-ID>`; the decoded value in the test fixture is `<msg@host>` (CROSS-REFERENCE: S8 `client.test.ts` L65, L120).

### 2.9 Sent messages

- There is no Sent-specific endpoint. Sent is an ordinary folder in the folder list; the SDK includes it in `listIncoming()` because `SENT` is not in its default exclusions, and the Delitants bridge maps `folderType` `SENT` to the IMAP `\Sent` mailbox (CROSS-REFERENCE: S2 L29, L440-L495; S14 `imap.mjs` L22-L31).
- Whether a listed Sent message carries the Message-ID returned by submission, in `mailHeader` or elsewhere, is UNKNOWN; the SDK types contain no Message-ID field (CROSS-REFERENCE: S4). Reconciliation beyond the folder listing is therefore unproven until the probe checks it.

### 2.10 Account settings, aliases, quota and the web-settings addon

- Mobile: quota (`/Quota`, `quotas+json`) and settings (`/Setting`, `settings-v2+json`) are returned as generic JSON objects; their shapes are UNKNOWN. Aliases are listed and display names updated as in section 2.2. Recipient validation posts a JSON array of addresses.
- Web settings (separate surface, used only because the mobile API has no alias create/delete or default-sender change): the SDK's optional `MailComWebAliasAddon` logs in with a different client id, `mailcom_mailcheck_chrome`, and redirect `https://lpebgcnlaohcgdfhbffjajlnpifdkllg.chromiumapp.org/` (the Chrome extension id of mail.com MailCheck). It authorizes on `oauth2.mail.com/authorize` with scope `mailbox_user_status_access mailbox_user_full_access login`, posts an access token to `https://login.mail.com/oauth2login`, follows to `navigator-lxa.mail.com` `/halogin?tz=5.5` to obtain a `sid`, then posts to `https://oauthbridge.navigator-lxa.mail.com/navigator/oauth2/token?sid=<sid>` with Basic `mailcom_mailset_root_live:*******`, `grant_type=urn:mam:oauth:grant-type:spa` and scope `mail_mailbox_w webmailer_setting_r webmailer_setting_w mail_confix_w` (CROSS-REFERENCE: S7 `web-aliases.ts` L9-L20, L346-L464). It then calls `settings-cats.mail.com` with headers `Origin: https://mailset-root.mail.com`, `X-UI-App: mailcom.mailset-compose/1.0.5-build.322`, `X-Request-ID` and the bearer token: `GET /domains`, `GET/POST /mailaccount/primary/emailAddresses`, `POST /mailaccount/primary/emailAddressesRemovals/{address}/removals`, `PUT /emailAddresses/{id}`, `POST /mailaccount/emailAddressValidations` (CROSS-REFERENCE: S7 L162-L343). First-hand: `GET settings-cats.mail.com/domains?absoluteURI=false` returns 401 with `WWW-Authenticate: Bearer resource_metadata=...`; `GET oauthbridge.../navigator/oauth2/token` returns 405 with `Allow: POST` and `X-App-Version: 3.11.5` (VERIFIED, Appendix A). This addon is a web-settings surface, not the mobile API.

---

## 3. Robustness, rate limits and failure modes

### 3.1 Versioning and drift

- No version appears in any hsp2 path. Versioning is in the vendor media type suffix: `folders-v5`, `mailaddress.list-v5`, `message.batchupdate-v2`, `minimalmailaddress-v3`, `settings-v2`, `folder-v2` (CROSS-REFERENCE: S3). A server-side version bump would surface as a 406/415 or a changed shape (INFERRED).
- The OAuth bridge on the web side reports its own version (`X-App-Version: 3.11.5`, first-hand), and the navigator login page reported `X-App-Version: 28.69.2` in prior research; hsp2 and oauth2 responses carried only `Server: platform-mesh` (VERIFIED, Appendix A).
- Drift already visible in public sources: (a) `mobsi.mail.com` is NXDOMAIN, so the SDK's `validateToken()` and `account.userData()` cannot work, and the Delitants bridge replaces the SDK's `HEAD` validation with a folder GET (VERIFIED NXDOMAIN; CROSS-REFERENCE: S14 `sdk-fetch.mjs` L4-L16); (b) the SDK's changelog records fixes to observed behaviour: draft create/update returning empty 201 with a `Location` header (1.0.4, 2026-05-28), search separator escaping causing "Illegal condition" 400s (1.0.5, 2026-05-29), auth recovery on 401 and rate-limited logins returning 403/429 (2.0.0, 2026-11-03) (CROSS-REFERENCE: S9); (c) the SDK's web alias addon was migrated in 1.0.9 (2026-08-06) from a "retired Wicket settings page" to the bridge and CATS endpoints, showing the provider retires surfaces without notice on the same account platform (CROSS-REFERENCE: S9; S9 commit `9ae4443`).
- The app identity is stale: SDK app version 9.8.0 versus Play Store 9.23.4 (VERIFIED Play Store; CROSS-REFERENCE SDK). A server-side minimum-version rule, or attestation added to newer app builds, would not be visible to the SDK until it broke (INFERRED risk).
- The protected-resource metadata returns `"resource":"http://hsp2.mail.com"` over plain http in the JSON value while served over https, with no `authorization_servers` field (VERIFIED first-hand); the practical effect is unknown.

### 3.2 Rate limits and abuse controls

- No per-endpoint rate limit, quota or `Retry-After` behaviour for hsp2 is documented by mail.com or by the SDK; the SDK, its tests and its docs contain no such mechanism and no public source states a limit (no rate limit found: UNKNOWN; CROSS-REFERENCE absence across S1-S11).
- The only observed throttle signals are at login: the SDK's `requiredLocation()` treats a missing `Location` with HTTP 403 or 429 as "mail.com blocked the login ... usually after repeated failed logins. Wait before retrying", and the 2.0.0 changelog notes "Login attempts that mail.com rate-limits (HTTP 403 'blocked' or 429)" (CROSS-REFERENCE: S2 L1012-L1020; S9; S11 troubleshooting). Its guidance is to wait 15+ minutes rather than loop (CROSS-REFERENCE: S11 skills troubleshooting).
- Community reports of HTTP 429 JSON on the ordinary login were recorded in the prior research (`docs/research/browser-detection.md` section 5); mail.com documents an IP block of "usually a few hours" after repeated wrong passwords (VERIFIED there).
- The SDK's own HTTP client performs no backoff, no retry on 429/5xx, and retries only the single 401 refresh (CROSS-REFERENCE: S6 `http.ts`). The SDK's `listIncoming()` fires up to five concurrent folder reads. Its README advises polling intervals of at least 3 seconds (CROSS-REFERENCE: S1 README Safety; S11).
- Terms 4.1.4 and 8.7 give mail.com the right to throttle, deny, delete or terminate for overburdening or misuse (VERIFIED: S15). Any adapter would have to impose ADR-0010 and ADR-0011 budgets (6 requests/min steady, 1 in flight, 10 sends/hour, 50/day, stop on 429/403) itself, because the SDK does not.

### 3.3 Error shapes

| Status | Where seen | Body / headers | Confidence |
| --- | --- | --- | --- |
| 401 | hsp2 any path without bearer | `application/problem+json`: `{"type":"urn:problem:hsp:unauthenticated","title":"Missing authorization","status":401,"requestid":"<uuid>"}`; no `WWW-Authenticate`; `Cache-Control: no-store, must-revalidate, no-cache, max-age=0`; `X-Frame-Options: DENY` | VERIFIED first-hand (Appendix A) |
| 401 | hsp2 with expired or revoked access token | same shape expected; SDK refreshes once and retries | CROSS-REFERENCE (S6 `http.ts` L56-L59; S8) |
| 403 | `GET oauth2.mail.com/token` | empty body, `text/plain; charset=UTF-8`, `Vary: Origin, ...` | VERIFIED first-hand |
| 403 or 429 | login POST leg (no `Location`) | SDK raises "blocked the login ... usually after repeated failed logins" | CROSS-REFERENCE (S2 L1015-L1019) |
| 400 | `GET oauth2.mail.com/authorize` without params | `{"error_description":"Missing or invalid parameters: redirect_uri","error":"invalid_request"}` | VERIFIED first-hand |
| 400 | `/token` with rejected grant | `{"error":"invalid_grant","error_description":"..."}` (fixture) | CROSS-REFERENCE (S8 `auth-recovery.test.ts` L81) |
| 400 | hsp2 API on a bad folder id | JSON with a `title`, fixture `{"title":"Ambiguous URI path separator"}`; message text includes only a 300-character body snippet | CROSS-REFERENCE (S8 `client.test.ts` L695-L720) |
| 400 | hsp2 query with unescaped colon | "Illegal condition" per changelog | CROSS-REFERENCE (S9 1.0.5) |
| 503 | any API (fixture) | `{"error":"temporary failure"}`; SDK wraps and throws | CROSS-REFERENCE (S8 `client.test.ts` L428) |
| 302 | `auth.mail.com/loginapp/oauth2` without a session | redirect to `https://support.mail.com/`; CSP allows CaptchaFox in `frame-src`, `connect-src`, `img-src`, `media-src` (`cdn.captchafox.com`, `mam-api.captchafox.com`) | VERIFIED first-hand |
| 405 | `GET oauthbridge.navigator-lxa.mail.com/navigator/oauth2/token` | `Allow: POST`, `X-App-Version: 3.11.5`, HTML error page | VERIFIED first-hand |
| 401 | `settings-cats.mail.com/domains` | `WWW-Authenticate: Bearer resource_metadata="https://settings-cats.mail.com/.well-known/oauth-protected-resource"`, empty body | VERIFIED first-hand |

Whether a 429 from hsp2 returns `application/problem+json`, plain text or something else is UNKNOWN; whether 403 from hsp2 means "forbidden client" or "forbidden scope" is UNKNOWN; no `Retry-After` header has been observed.

### 3.4 Is the provider blocking third-party clients?

- No public report, issue, changelog entry, support article or community post was found in which mail.com blocked or restricted an account or client for using the mobile API (absence). The SDK repository has zero issues and 8 stars, 3 forks, one contributor, 43 commits from 2026-05-27 to 2026-11-03, with a commit titled "fix: harden live-verified mail flows" on 2026-05-28 and the v2.0.0 release on 2026-11-03 (CROSS-REFERENCE: S13). npm shows 150 downloads in the last 30 days and 55 in the last 7 days; ten versions were published between 2026-05-27 and 2026-11-03 (CROSS-REFERENCE: S12). The Delitants bridge appeared on 2026-12-20 and states it reads and sends through the mobile API (CROSS-REFERENCE: S14 README).
- That is weak positive evidence of current acceptance for a small number of users. It is not evidence of permission, and the sample is tiny: a single account block or a silent flag would not necessarily be reported.
- The interface is app identity by design: `hsp2` demands a bearer token (401 without one) and the only token issuer in public source is the app's OAuth client. Any future enforcement of app integrity, app version or device binding would affect every non-app client at once (INFERRED).
- The MailCheck extension's own OAuth client is also embedded in public code (CROSS-REFERENCE: S7), and a third-party extension review's search-index summary states that MailCheck embeds reusable OAuth client credentials and sends them in token requests (CROSS-REFERENCE: S22; the fetched page body did not repeat that sentence). That indicates the practice exists in the mail.com ecosystem but says nothing about enforcement.

---

## 4. Fidelity

### 4.1 What the mobile API returns

- A message is metadata (`mailHeader`, `attribute`, `attachments`, `security`) plus a separately fetched rendered body (HTML or text) plus separately fetched attachment bytes (CROSS-REFERENCE: S2, S4). There is no raw source, no header block, no MIME tree, no encoding information and no `Received` chain in any declared field (CROSS-REFERENCE: absence in S4; S2).
- `mailHeader` exposes `from`, `to`, `cc`, `bcc`, `subject`, `date`, `priority`, `sensitivity`, `dispositionNotificationTo` and an optional `messageType`. It does not declare `Message-ID`, `In-Reply-To`, `References`, `Received`, `Return-Path`, `DKIM-Signature`, `ARC-*`, `Authentication-Results`, `List-*`, `Auto-Submitted` or custom `X-` headers (CROSS-REFERENCE: S4 L88-L100). The type has an open index signature, so unknown keys may exist in real responses; the probe must list the key names actually returned.
- The HTML body is requested with `removeCharsetMetaInfo=true`, so the server strips charset meta information from the body it returns; the HTTP `Content-Type` of the body response is the place where a charset could be carried, and the SDK does not capture it (CROSS-REFERENCE: S3 L48; S2 L517-L530; INFERRED on the charset field).
- The media type name `text/vnd.ui.insecure+html` and the shell's external-content blocking (prior research; VERIFIED support page) indicate the HTML is treated as untrusted rendered content; exactly what is rewritten or stripped (scripts, remote images, `cid:` links) is UNKNOWN and visible only in a live sample.

### 4.2 Against ADR-0007

- The mobile transport can only be declared `TransportFidelity.Reconstructed`. `OriginalMime` requires the genuine RFC 822 bytes, and no public endpoint returns them (ADR-0007 dated 2026-12-20, section "Fidelity levels"; CROSS-REFERENCE).
- Reconstruction would be: multipart/alternative or multipart/related/mixed assembled by the core MIME builder with `text/plain` (from the `format: "text"` fetch or derived from HTML) and `text/html` (the body bytes exactly as returned), attachments as base64 parts with filename and content type from attachment metadata or download headers, and `Content-ID` from `attachment.contentId` where present. Provenance headers exactly as ADR-0007 lists them, with `X-MailBridge-Source: mailcom-mobile`: `X-MailBridge-Fidelity: reconstructed`, `X-MailBridge-Provider: mailcom`, `X-MailBridge-Provider-Message-Id: <provider id>`, `X-MailBridge-Captured-At: <UTC>`, `X-MailBridge-Source: mailcom-mobile`.
- Never synthesized, per ADR-0007: `Received`, `DKIM-Signature`, `ARC-Seal`, `ARC-Message-Signature`, `Authentication-Results`, `Return-Path`. `Message-ID`: use the real value if one appears in the message JSON; otherwise use the documented stable synthetic id (for example `<mailcom.{providerId}@mailbridge.local>`); that is not an authentication header and is allowed by the ADR's reconstructed-message convention (prior research 6.3).
- Losses specific to this surface: exact original header bytes, order, folding and casing; trace headers and authentication results; MIME boundaries, part order and transfer encodings; the original `text/plain` alternative; charset declarations; `Message-ID`/`References`/`In-Reply-To` unless the JSON happens to expose them; inline `cid:` linkage; calendar (`text/calendar`) and vCard raw parts (metadata flags exist, raw parts are attachments only if downloadable); PGP/S/MIME signed content; HTML modifications made by the renderer. This matches the loss list already recorded in `docs/research/mailcom.md` section 6.2; the mobile API adds structured ids and flags, not original bytes.
- One thing it preserves better than DOM scraping: exact provider ids for folders, messages and attachments, flags (`read`, `flagged`), folder type, timestamps (millisecond `mailHeader.date`; `attribute.internalDate` per cross-reference) and attachment bytes with their own headers.

### 4.3 Does reading a body mark it read?

- In the SDK, `getBody()` performs the body GET, then, unless the caller passed `markRead: false`, calls `markReadAfterBodyFetch(mailId)`, which posts `MailBatchUpdate` with `{read: true, mailURIs: ["../../Mail/{id}"]}`. A failure of that mark-read POST is swallowed and the body is still returned ("best effort"). With `markRead: false` only the body GET is sent (CROSS-REFERENCE: S2 L517-L530, L656-L658; S8 `client.test.ts` L384-L473).
- Therefore the SDK does not prove that the body GET mutates state; it deliberately sends a separate mutation when it wants read state to change. If the server's body GET were already marking read, `markRead: false` would still mark read, and the SDK's explicit POST would be redundant (INFERRED reasoning, not observed).
- Previews (`POST /Mail/bodypreviews`) have no read mutation anywhere in the SDK and are described as "fast preview ... does not mark read" (CROSS-REFERENCE: S2 L532-L547; S10 GUIDE; S11 troubleshooting).
- For MailBridge this is the decisive field question:
  - If a body GET leaves `attribute.read` unchanged, the mobile API has a PEEK equivalent at the client layer (simply never send `MailBatchUpdate read:true`), and archiving can fetch full bodies without touching the provider's read state. That matches ADR-0011's rule that a first backfill must not look like the operator reading everything.
  - If a body GET flips `attribute.read` to true, the mobile API has no PEEK: every body fetch would mark mail read on the provider, which breaks the archive invariant and is disqualifying for a backfill transport. Restoring with a `read:false` POST would be a second write, a race with the real client and an extra request per message.
- The probe (section 7, step 5) tests this with one synthetic message, one body GET and no mutation POST.

---

## 5. Compliance and risk

### 5.1 Terms text (VERIFIED: S15, fetched 2026-12-20, copyright notice 1&1 Mail and Media Inc., 2021)

- **4.2.5.1(iii):** the user will not "create or attempt to create, or permit others to create or attempt to create, by disassembling, reverse engineering or otherwise, the source programs or any part thereof from the object program or from other information (whether oral, written, tangible or intangible) made available to you under this Agreement".
- **4.2.6:** "Certain mail.com Software is provided for online use ... The mail.com Online Software is hosted software which runs directly on mail.com's servers ... You agree not in any way to translate, decompile, reverse engineer, disassemble, modify, reproduce, rent, lease, lend, license, distribute, market or otherwise dispose of any portion of the mail.com Online Software ... The mail.com Online Software is designed to be used through the mail.com user interface and, as such, may be utilized by any authorized user from any computer or workstation."
- **4.2.5:** "You shall not permit any third party to use the mail.com Software or allow access to the mail.com Software from sites outside of your home or business premises except as specifically authorized in writing by mail.com."
- **8.7:** "You agree and warrant that you shall not damage, disable, overburden, or impair the mail.com Services or misuse them in any way; use scripts, robots, web crawlers, or similar type of programs or applications; interfere with anyone else's use or enjoyment of the mail.com Services; or interfere with, defame, or abuse mail.com or its officers, employees, or agents."
- **8.1:** "You acknowledge that only you may use your account and you agree and warrant that you shall not permit anyone else to use your account or authorize any third party to access your account on your behalf."
- **1.7:** "mail.com Software" means "any software provided by mail.com at any given time, whether downloaded to your computer or utilized online as part of the mail.com Services".
- **8.13:** no resale or redistribution of the services "or use any unauthorized means to modify or reroute the mail.com Services". **18.2 and 4.1.5:** services may be modified or discontinued at any time. **14.3:** the user's IP address is transmitted and recorded with each sent message. **23.1:** terms may change by posting.

### 5.2 What using the mobile app's own client identity means against these clauses

This is a factual mapping for the operator's own account. It is not legal advice and it is not an argument for or against adoption.

| Clause | What the mobile flow does | Assessment | Confidence |
| --- | --- | --- | --- |
| 4.2.5.1(iii) | Uses a client id, static secret, redirect scheme, vendor media types and endpoints that mail.com does not publish; the public SDK author's portfolio is app reverse engineering, and the flow is the app's own. The operator running the SDK does not personally decompile the app, but the method depends on someone having derived this from the app or its traffic. | Direct tension. It is the clause the flow engages most concretely. | VERIFIED text; INFERRED application |
| 4.2.6 | Calls the backend directly with the app's headers, not through the mail.com user interface; the app is a user interface, a scripted client that copies its identity is not. | Direct tension. | VERIFIED text; INFERRED application |
| 4.2.5 | The user's own machine is inside the home or business premises; a hosted or shared deployment would be access from outside and from a third party. | Neutral for single-operator local use; conflicting for any hosted mode. | VERIFIED text; INFERRED application |
| 8.7 | A program issues automated requests; whether it "misuses" or "overburdens" depends on volume and behaviour, and it bypasses the UI. | Engaged by any automation; severity scales with rate and volume. | VERIFIED text; INFERRED application |
| 8.1 | The operator is the account owner and the program runs on their own machine; the account is accessed under the app's identity, not as another person. | Not squarely a third-party access; a hosted or multi-user service would engage it directly. | VERIFIED text; INFERRED application |
| Paywall (Premium-only IMAP/POP3/SMTP) | The mobile API is not a Premium feature and is not IMAP/SMTP; the Mail app is offered on free accounts. | Does not bypass the Premium protocol paywall; it is an app-only surface. | VERIFIED (free app, Premium protocols per prior research) |
| 8.13 / 19 | No resale; the SDK is MIT-licensed third-party code, not a redistribution of the service. | Neutral for personal use. | VERIFIED text |

Two features of the flow deserve to be stated plainly because they define the character of the act:

1. **Borrowed identity.** The program presents itself as `mailcom.android.androidmail/9.8.0` (User-Agent, `X-Ui-App`) and authenticates as client `mailcom_mailapp_android` with the app's static secret and the app's custom redirect scheme, from a machine that is not the app and does not run on Android (CROSS-REFERENCE: S2, S3).
2. **Derived material.** None of the paths, media types, client id, secret or redirect scheme is published by mail.com for third-party use. They are known only because someone analysed the client (CROSS-REFERENCE: S3; INFERRED provenance).

By contrast, the browser transport already adopted under ADR-0008 uses the webmail UI with the operator's own session and an honest browser identity; the mobile transport replaces that with the app's identity. That difference is the reason the earlier research drew the line at "no use of embedded app credentials" in `mailcom.md` section 7.3 item 3.

### 5.3 Practical account risk

What mail.com documents about account and session protection:

- Repeated wrong passwords: the IP address is temporarily blocked, "usually for a few hours" (VERIFIED: prior research in `mailcom.md` section 4.3, quoting www.mail.com/blog/posts/cannot-sign-in/106).
- Login rate limiting returns 429 JSON to some users (CROSS-REFERENCE, prior research); the SDK treats 403 or 429 on the login leg as a block (CROSS-REFERENCE: S2 L1015-L1019).
- "Irregular activity" account blocks are about detected spam or phishing sent from the account, and about compromised accounts; VPN use and some IP ranges are restricted (VERIFIED: support page in prior research).
- Sessions are auto-terminated after some time; Manage Sessions lists active sessions; "Reset auto-login" resets access to the mail.com apps, mobile webmail and all MailCheck logins, and may take up to 35 minutes to end mobile sessions, with Mail app push notifications possibly continuing for longer (VERIFIED: S16, S18).
- After enabling 2FA, users of the Mail app, MailCheck and POP3/IMAP must log in again once (VERIFIED: S17).

What is known about traffic that looks like the app but is not:

- No public evidence was found of mail.com flagging, blocking or challenging an account for mobile-API use (section 3.4).
- If the provider added an app-integrity or device check, the failure point would be the OAuth login leg or the first hsp2 call; the account would most likely be refused or challenged, not silently damaged, but this is UNKNOWN.
- The SDK's app version is fifteen release trains behind the current Play Store build (9.8.0 versus 9.23.4; VERIFIED Play Store, CROSS-REFERENCE SDK). Old clients are the first thing a version floor removes (INFERRED risk).
- An automated client that logs in with the operator's password from a desktop IP, holding a static secret that is public, is indistinguishable from an attacker who has read the same SDK (INFERRED). The operator's own refresh token becomes a recoverable secret of the same sensitivity as the password under ADR-0009.
- The account survival constraints of ADR-0011 apply unchanged: one login attempt at a time, no automatic re-login after failure or expiry, 2FA stays on, send caps, and the 6-month human login duty. The SDK's default recovery path (automatic password login after a rejected refresh) would violate ADR-0011 if used as shipped.

---

## 6. Verdict

**Not a primary transport. At most an opt-in fallback, conditional on a maintainer decision that reverses the recorded no-app-credentials line, and on the live probe in section 7 passing.**

Why not primary:

1. **It is the official app's identity used from outside the app.** That is the specific act the earlier research excluded (`mailcom.md` 7.3 item 3) and it is the clause-4.2.5.1(iii)/4.2.6 exposure (section 5.2). A primary transport becomes the default for every account, which is a larger commitment than an opt-in fallback.
2. **It does not improve fidelity.** It is `Reconstructed` only, exactly like the web transport; it trades a scrape of the SPA's undocumented DOM or JSON for an undocumented private API with the same missing original MIME.
3. **It is not demonstrably more durable.** It is single-source, single-maintainer, has never been acknowledged by mail.com, already has one dead host (`mobsi.mail.com`) and a stale app version, and its credential is a shared secret that mail.com can rotate by shipping a new app (INFERRED).
4. **It is a different dependency shape.** The SDK is a Node.js package; MailBridge is .NET. Adopting it means reimplementing the flow in C# or adding a Node sidecar, either way owning an undocumented protocol.

Why it may still be worth having as a fallback:

- Structured JSON with ids, flags, counts and attachment metadata, token refresh instead of a browser session, no Chromium in the loop, no DOM fragility, header search and SSE send, and independence from whatever the SPA does next. If the SPA's internals change or break, this is a second path to the same mailbox on the same free-tier account.
- The read-state question probably has a favourable answer (the SDK marks read with a separate call); if the probe confirms it, a read-only fallback is operationally clean.

What would have to be true for adoption:

1. The maintainer records a new decision (amending ADR-0008 and superseding `mailcom.md` 7.3 item 3) that accepts, for the operator's own account, use of the app's client id, static secret and headers, knowing the clause mapping in section 5.2.
2. The live probe passes on the free-tier account: token exchange and refresh work; folders, list and body work; no CAPTCHA or block beyond the operator's TOTP; read state is unchanged by a body GET without a mutation call (or the transport is explicitly limited to previews and metadata).
3. Token lifetime and refresh behaviour are measured over at least one expiry cycle; refresh works without a password; revocation is clean (`DELETE /token` and the account's Reset auto-login).
4. The adapter owns the protocol (no third-party SDK at runtime, or the SDK vendored and pinned), never performs the SDK's automatic password re-login, enforces ADR-0010/ADR-0011 budgets and stop rules, maps errors by status, and stores the refresh token as a recoverable secret under ADR-0009.
5. Capability gaps are confirmed and declared: no raw source; no labels; Sent reconciliation and threading fields confirmed or marked absent.
6. A conformance test (below) passes.

What would have to be verified live (minimum):

- The OAuth redirect chain end to end with the app client id, including the TOTP step and the callback parameters.
- Token response `expires_in`, `scope`, `token_type`; refresh response; whether the refresh token rotates; whether the code-grant token works on hsp2 without the immediate refresh.
- Whether hsp2 requires the app User-Agent and `X-Ui-App` on API calls, or only the bearer token.
- That a body GET with no `MailBatchUpdate` leaves `attribute.read` unchanged (PEEK), and the same for `format=text` and for previews.
- Which header names `mailHeader` really contains (Message-ID, References, In-Reply-To, Received, any `X-`), and whether `attribute.internalDate` and `size` exist.
- Whether inline images are referenced by `cid:` and whether `attachment.contentId` matches them.
- Whether a Sent message carries the Message-ID returned by the SSE success event.
- Whether the session appears in Manage Sessions or only under Reset auto-login.

What it changes in ADR-0007 (if adopted):

- **Nothing structural.** ADR-0007 already models multiple transports per provider, per-transport capability interfaces, and per-message fidelity. The mobile API becomes a third mail.com transport descriptor:

```text
TransportId:  "mailcom-mobile"
Fidelity:     TransportFidelity.Reconstructed
Capabilities: folders (list, create, update, delete)
              messages (list, query, header search, delta)
              reader (body html/text, previews, attachment download, thumbnails)
              state (read/unread, star/unstar)
              organiser (move, spam/not-spam, trash, delete, empty trash)
              drafts (list, create, update, delete)
              sent (folder listing)
              submitter (send, reply, forward over SSE)
              health (401/problem detection; no mobsi validation)
```

- The selection policy sentence in ADR-0007 ("official IMAP and SMTP are preferred ..., and the web transport is used otherwise") is amended to name the fallback explicitly and only when the operator enables it, for example: IMAP (Premium) > web SPA (default for free) > `mailcom-mobile` (opt-in fallback).
- Fidelity record and provenance headers are unchanged; `X-MailBridge-Source` takes the value `mailcom-mobile`. The provider reconstruction policy (what enters the description) stays in `MailBridge.Providers.MailCom`.
- Provider identity: the key is `attribute.mailIdentifier` scoped as ADR-0007/ADR-0003 decide for web identifiers; whether the same identifier is used by the SPA and the mobile API is UNKNOWN and must not be assumed. One local message must survive a transport switch without duplication (ADR-0007 verification).
- The MIME builder is the existing core one; the mobile policy supplies body bytes, attachments and the allowed header subset only.

Conformance test if adopted (beyond ADR-0007's existing verification list):

- The transport declares `TransportId = "mailcom-mobile"`, `Fidelity = Reconstructed`, and a capability set that exactly matches the interfaces its session exposes; the registry's startup check passes.
- A stored message carries the five provenance headers, contains no `DKIM-Signature`, `Received`, `Authentication-Results`, `ARC-Seal` or `Return-Path` header, parses as valid MIME, and its attachments are byte-identical to the downloaded bytes.
- Against a fake HTTP endpoint: `getBody` equivalent issues exactly one GET to `/Mail/{id}/Body` and no `MailBatchUpdate`; if the live probe showed a server-side read side effect, the test asserts the transport either refuses full body reads in backfill or marks them as state-changing with operator confirmation.
- Submission parser tests: `success` event yields the decoded Message-ID; `error` event raises; missing success raises; no success is inferred.
- Auth tests: a 401 triggers at most one refresh; a rejected refresh moves the account to `NeedsOperator` and never posts `login.mail.com/login` or the TOTP form.
- Budget tests: one in-flight request per account, ADR-0010 rate ceilings, stop after two consecutive 429s or three consecutive failures, 403/429 block wording stops the account, and send caps from ADR-0011 are shared with other transports.
- Secret tests: no access token, refresh token, code, verifier or the static client secret appears in logs, diagnostic exports or the metadata database in plaintext.
- Live acceptance (operator-run once): the probe in section 7 recorded in `mailcom-live-observations.md`, including the read-state result and the header-name list.

---

## 7. Concrete probe plan

Purpose: determine, with the operator's own free-tier account (2FA enabled), whether the mobile API is usable for reading without state side effects. It is operator-run, once, on the operator's own machine and network, with no proxy or VPN. It is not an automated login and must not be scheduled.

Preconditions and safety:

- Read ADR-0011 and ADR-0010 first. One login attempt at a time; no retry after a failed login or TOTP rejection; no automatic re-login; 2FA stays on; stop for the day on any 403, 429, "blocked", CAPTCHA or unexpected challenge.
- Use a test account mailbox containing at least one synthetic message the operator sent to themselves (plain text, HTML, one inline image, one normal attachment, a non-ASCII subject). Do not open third-party mail during the probe.
- Prepare a private working folder outside the repository (for example `C:\Users\Dom\AppData\Local\Temp\opencode\mailcom-mobile-probe`). Never commit tokens, codes, cookies, message bodies or addresses. Do not record the static client secret in any artifact; refer to it only as "the SDK constant".
- Work from a local script in that folder (or the SDK in a throwaway Node environment outside the repo). Do not add a project dependency.
- Record date, time, host OS, browser and version, script version, SDK version and commit, and whether the egress IP is the operator's normal home IP (yes/no only; do not record the address).

Step 1: Authorization leg, operator in a headed browser.

- Local script generates `state`, `code_verifier` (48 random bytes base64url) and `code_challenge` (base64url SHA-256 of the verifier), prints the authorize URL and keeps the verifier and state in memory only. Authorize URL: `https://oauth2.mail.com/authorize?client_id=mailcom_mailapp_android&redirect_uri=com.mail.androidmail.redirect%3A%2F%2Fauthorization_code_grant&response_type=code&state=<state>&code_challenge=<challenge>&code_challenge_method=S256&login_hint=<account email>`.
- Open that URL in a normal headed browser with DevTools open on the Network tab (Preserve log enabled). The operator logs in and enters the TOTP code from their authenticator app.
- Record (redacted): each hop's host and path template; whether the login page loaded or redirected; whether any CAPTCHA (CaptchaFox, reCAPTCHA) or extra challenge appeared; the TOTP page URL and form field names; the final redirect URI and the query parameter names in it (`code`, `state`); whether the returned `state` equals the generated one (true/false).
- Outcome: if a CAPTCHA, unexpected challenge or block message appears, stop and record it. If the callback shows `code` and matching `state`, continue. If the browser refuses to navigate to the custom scheme and hides the URL, read the redirect from the DevTools Network entry for `https://oauth2.mail.com/authcode`. Fallback if the browser leg cannot complete: the SDK/Delitants flow over HTTP (WebView User-Agent, cookie jar, form POST with the operator typing the TOTP code), noting that this uses scripted TOTP submission.
- Do not record `code`, `state`, `authcode-context`, cookies or the TOTP value anywhere.

Step 2: Token requests.

- 2a, code exchange: in the local script, `POST https://oauth2.mail.com/token` with headers `Authorization: Basic <the SDK's DEFAULT_ANDROID_OAUTH_BASIC_AUTH>` (read from the SDK's constants at run time; not printed), `Accept: */*`, `Content-Type: application/x-www-form-urlencoded;charset="UTF-8"`, `User-Agent` and `X-Ui-App` as in the SDK; form `grant_type=authorization_code`, `code=<from the browser URL>`, `redirect_uri=com.mail.androidmail.redirect://authorization_code_grant`, `client_id=mailcom_mailapp_android`, `code_verifier=<from step 1>`.
- Record: status, `Content-Type`, response time, the JSON key names, `token_type`, `scope` (verbatim string), `expires_in` (value), whether `refresh_token` is present (present/absent only).
- 2b, refresh (same as the SDK does before first use): `POST https://oauth2.mail.com/token` with the same headers and Basic, form `grant_type=refresh_token`, `refresh_token=<from 2a>`, `scope=mailbox_user_full_access mailbox_user_status_access hsp_user_full_access onlinestorage_user_meta_read onlinestorage_user_meta_write foo bar`.
- Record the same fields for 2b, plus whether the refresh token value changed (same/rotated, by comparing hashes locally) and whether the new `expires_in` matches.
- Meaning: 2a 200 with tokens means the app client credential and PKCE are accepted by the token endpoint. 2a 400 `invalid_grant` means code, verifier, redirect or client was rejected; check state and redirect first, then stop. 401 or 403 means the client credential itself was refused. 429 means rate limited: stop for the day. A 2b failure with a 2a success means the session cannot outlive the first access token.

Step 3: Call A, folder list.

- `GET https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/folders?absoluteURI=false` with `Authorization: Bearer <2b access token>` and `Accept: application/vnd.ui.trinity.folders-v5+json`. First attempt sends no app User-Agent or `X-Ui-App` (the script's own neutral User-Agent), to learn whether the bearer token alone is enough.
- Record: status, `Content-Type`, `Server`, response time, body size, top-level key names, number of top-level and nested folders, each folder's attribute key names and the set of distinct `folderType` values, whether `quota` and `_links` are present, and whether `folderIdentifier` values look opaque. Redact all values except type names and booleans.
- If and only if this call returns 401 or 403, repeat it once with the SDK's app `User-Agent` and `X-Ui-App` headers and record whether the status changes (one extra request; stop there). Meaning: 200 on the first try means the API is bearer-only and does not require app headers; 200 only with the app headers means header identity is enforced; 401 with the app headers means the refresh token or client is not accepted for hsp2 (record the problem `type` and `title`); 403 means forbidden (record body type and whether `WWW-Authenticate` is present); 429 means stop.

Step 4: Call B, five inbox rows.

- Pick the `INBOX` folder id from step 3. `GET https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Folder/<inboxId>/Mail?absoluteURI=false&orderBy=INTERNALDATE%20desc&amount=5` with `Accept: application/vnd.ui.trinity.messages+json`.
- Record: status, `Content-Type`, top-level key names and the values (not contents) of `totalCount` and `unreadCount` as presence/boolean; the key names on one message (`mailURI`, `attribute.*`, `mailHeader.*`, `attachments.*`, `security.*`, any unknown top-level key); the exact list of `mailHeader` key names (this answers the Message-ID/References/Received question); whether `attribute.internalDate`, `attribute.size` or `attribute.estimatedSize` exist; `read` and `flagged` values for the synthetic test message; attachment key names for the synthetic message; whether `offset=5` is accepted by one extra call only if needed later (not part of the minimal probe).
- Meaning: 200 with a `mail` array means listing works and the schema is captured. A 400 with a JSON `title` means a parameter or id shape is wrong (record it; do not iterate more than once). 404 means the folder id form is wrong. 401 after a successful step 3 means the token expired quickly or scope is insufficient (record; stop).

Step 5: Call C, one synthetic body and the read-state test.

- From step 4, note the synthetic message's id and its current `attribute.read` value (before).
- `GET https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mail/<mailId>/Body?absoluteURI=false` with `Accept: text/vnd.ui.insecure+html; removeCharsetMetaInfo=true`. Send no `MailBatchUpdate` and no other write.
- Record: status, the response `Content-Type` header (including any charset parameter) and `Content-Length`/size, the first 300 characters of the synthetic body after redacting the operator's own address, whether the body contains `<meta charset`, whether it contains `cid:` references, whether it contains `http(s)://` image sources or attachment-style URLs, whether it contains `<script` or `<form`, and the body length.
- Immediately re-run the step 4 list (one more GET with `amount=5`) and record the synthetic message's `attribute.read` value (after).
- Meaning: `read` unchanged means the body GET is a PEEK equivalent and the mobile API can backfill without touching read state. `read` changed to true means the body GET marks read server-side; then, only if the operator wants the answer, one optional call D: `POST /Mail/bodypreviews` with `Accept: text/event-stream; length=300; builder=html` and form `mailIdentifier=<mailId>` repeated, then re-list once and record whether `read` changed; record the SSE event count, data key names and whether the preview is HTML or text. If both body and preview change read state, the transport cannot be a backfill transport.

Optional step 6 (only if steps 1 to 5 pass and the operator wants send evidence): send one message from the test account to itself through the SDK or a hand-built `POST /Mailsubmission` as in section 2.8, respecting the 10/hour and 50/day caps. Record the SSE event names, the `data` shape of `success` (path template, decoded Message-ID form) and whether the message appears in the Sent folder with any field equal to that Message-ID. Do not send to any third party. This step is not needed for the transport verdict.

Stop rules: any 403, 429, block wording, CAPTCHA, unexpected challenge, wrong-password redirect, TOTP rejection, or three consecutive failures of any kind ends the probe for the day. No retries, no IP change, no second login.

What to record for `docs/research/mailcom-live-observations.md` (same sanitised style as that file):

- Header block: date, machine/browser/script versions, SDK version and commit, "operator present, headed browser for login", account tier (free), 2FA enabled (yes), "no token, code, cookie or address reproduced".
- A request table: step, method, path template with ids replaced by `{id}` (never real ids), query parameter names only, request headers used (names and whether app headers were sent: yes/no), status, `Content-Type`, response size, one-line note.
- OAuth observations: redirect chain as host and path templates with query parameter names; login page form field names; TOTP page URL template and field names; whether a CAPTCHA was shown (yes/no and vendor if any); cookie names set (names only).
- Token observations: response key names; `token_type`; `scope` string; `expires_in` number; refresh token rotated yes/no; the same for the refresh response.
- JSON schema summaries: key paths and types, array lengths, distinct type values, first-item key set; all values redacted. Specifically include the `mailHeader` key list, the `attribute` key list, attachment metadata key list, and the presence of `internalDate`/`size`.
- Read-state result: before/after booleans and which calls were issued between them; body `Content-Type`; the inline-image linkage observation (yes/no for `cid:`).
- Verdict lines: raw source available (no); PEEK equivalent (yes/no); app headers required (yes/no/unknown); token lifetime (measured value); any drift from the SDK's documented shapes (list).
- Capture hygiene: raw captures kept outside the repo, sanitizer run, SHA-256 of the raw capture folder recorded; screenshots with addresses and subjects blurred; this document updated only with the sanitised summary.

---

## Appendix A: first-hand unauthenticated probe log (2026-12-20)

All requests were unauthenticated GETs with no user cookies, no bearer token and no client secret. No authentication was attempted.

| Request | Result |
| --- | --- |
| `GET https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/folders?absoluteURI=false` | 401, `application/problem+json`, `{"type":"urn:problem:hsp:unauthenticated","title":"Missing authorization","status":401,"requestid":"<uuid>"}`; `Server: platform-mesh`; no `WWW-Authenticate`; `X-Frame-Options: DENY`; `Cache-Control: no-store, must-revalidate, no-cache, max-age=0` |
| `GET https://hsp2.mail.com/service/msgsrv/Mailbox/primaryMailbox/Mail/Query?absoluteURI=false` | 401, same problem shape |
| `GET https://hsp2.mail.com/service/` | 401, same problem shape |
| `GET https://hsp2.mail.com/.well-known/oauth-protected-resource` | 200, `application/json`, `{"resource":"http://hsp2.mail.com","bearer_methods_supported":["header"],"tls_client_certificate_bound_access_tokens":true}` |
| `GET https://hsp2.mail.com/.well-known/oauth-authorization-server` | 401, empty body |
| `GET https://oauth2.mail.com/authorize` (no params) | 400, `application/json; charset=UTF-8`, `{"error_description":"Missing or invalid parameters: redirect_uri","error":"invalid_request"}`; HSTS; `Server: platform-mesh` |
| `GET https://oauth2.mail.com/authorize?client_id=mailcom_mailapp_android&redirect_uri=com.mail.androidmail.redirect%3A%2F%2Fauthorization_code_grant&response_type=code&state=<opaque>&code_challenge=<43-char>&code_challenge_method=S256&login_hint=<non-existent address>` | 303 to `https://auth.mail.com/loginapp/oauth2?client_id=mailcom_mailapp_android&state=<opaque>&authcode-context=<opaque>&login_hint=<address>`; `Set-Cookie: __Host.rts-rec` (Max-Age 15552000, Secure, HttpOnly, SameSite=None) |
| `GET https://oauth2.mail.com/token` | 403, empty body, `text/plain; charset=UTF-8`, `Vary: Origin, Access-Control-Request-Method, Access-Control-Request-Headers` |
| `GET https://oauth2.mail.com/.well-known/oauth-authorization-server` and `/.well-known/openid-configuration` | 403, empty `text/plain` |
| `GET https://auth.mail.com/loginapp/oauth2` (no cookies) | 302 to `https://support.mail.com/`; CSP includes `frame-src 'self' *.ui-portal.de/ *.mail.com/ https://cdn.captchafox.com` and `connect-src ... https://mam-api.captchafox.com ...`; `script-src` lists only self, mail.com and uicdn |
| `GET https://mobsi.mail.com/rest/MobSI/UserData` | DNS: no such host (NXDOMAIN) |
| `GET https://settings-cats.mail.com/.well-known/oauth-protected-resource` | 200, `{"resource":"https://settings-cats.mail.com","bearer_methods_supported":["header"],"tls_client_certificate_bound_access_tokens":true}` |
| `GET https://settings-cats.mail.com/domains?absoluteURI=false` | 401, empty body, `WWW-Authenticate: Bearer resource_metadata="https://settings-cats.mail.com/.well-known/oauth-protected-resource"` |
| `GET https://oauthbridge.navigator-lxa.mail.com/navigator/oauth2/token` | 405, `Allow: POST`, `X-App-Version: 3.11.5`, `X-App-Dc: lxa`, HTML error page |
| `GET https://play.google.com/store/apps/details?hl=en_US&id=com.mail.mobile.android.mail` | Page embeds package `com.mail.mobile.android.mail`, version `9.23.4`, developer "1&1 Mail & Media Inc" |
| `GET https://www.mail.com/company/terms/` | 200; clauses 4.2.5, 4.2.5.1, 4.2.6, 8.1, 8.7, 1.7, 8.13, 14.3, 18.2, 23.1 present as quoted in section 5.1 |

Prior first-hand facts carried forward from `docs/research/mailcom.md` and `docs/research/browser-detection.md` (2026-12-20): `login.mail.com/login` bare GET returns 303 to support.mail.com; `navigator-lxa.mail.com/login` is the SPA login handoff; `navigator-bs.mail.com` and `lightmailer.mail.com` are NXDOMAIN; the landing page login form posts to `login.mail.com/login`.

## Sources

| ID | Source | Used for |
| --- | --- | --- |
| S1 | https://github.com/tanu360/maildotcom-sdk (README, GUIDE, CHANGELOG, skills, commit `2e609da`) | SDK surface, usage rules, safety notes |
| S2 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/src/client.ts | Every endpoint, parameter, OAuth step and SDK behaviour cited with line numbers |
| S3 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/src/constants.ts | Hosts, headers, client id, redirect URI, Basic constants (not reproduced), scope, media types |
| S4 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/src/types.ts | JSON shapes for sessions, folders, messages, headers, attachments, aliases |
| S5 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/src/sse.ts | SSE parser and submission result parser |
| S6 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/src/http.ts, `/errors.ts`, `/id.ts`, `/session-store.ts` | HTTP auth/retry, error wrapping, id normalisation, session storage |
| S7 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/src/web-aliases.ts and `/web-alias-domains.ts` | Web settings alias addon flow and endpoints |
| S8 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/tests/client.test.ts, `/auth-recovery.test.ts`, `/web-aliases.test.ts`, `/sse.test.ts` | Mocked tests documenting expected request and response shapes |
| S9 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/CHANGELOG.md and the commit list | Observed API fixes and drift |
| S10 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/GUIDE.md | Parameter tables and example behaviour |
| S11 | https://raw.githubusercontent.com/tanu360/maildotcom-sdk/2e609daf3ba7a6679ee43b8e9f61d88b243eb0ff/README.md and `skills/maildotcom-sdk/references/troubleshooting.md` | Polling guidance, mark-read default, rate-limit wording |
| S12 | https://registry.npmjs.org/maildotcom-sdk; https://api.npmjs.org/downloads/point/last-month/maildotcom-sdk; https://api.npmjs.org/downloads/point/last-week/maildotcom-sdk | Version history and download counts (150 last 30 days, 55 last 7 days, 2026-12-20) |
| S13 | https://api.github.com/repos/tanu360/maildotcom-sdk (and `/commits`, `/issues`, `/users/tanu360/repos`) | Repo metadata (created 2026-05-27, pushed 2026-11-03, 8 stars, 3 forks, 0 issues, 1 contributor), commit titles, author repo list |
| S14 | https://github.com/Delitants/mailcom-bridge (README, `src/oauth-login.mjs`, `src/sdk-fetch.mjs`, `src/imap.mjs`, `src/bridge.mjs`, `test/oauth-login.test.mjs`) | Second cross-reference: TOTP form handling, `offset` pagination, `attribute.internalDate`/`size`, `SENT` folder type, NXDOMAIN workaround |
| S15 | https://www.mail.com/company/terms/ | Terms 1.7, 4.2.5, 4.2.5.1, 4.2.6, 8.1, 8.7, 8.13, 14.3, 18.2, 23.1 |
| S16 | https://support.mail.com/security/general/view-and-terminate-sessions.html | Session auto-termination, Manage Sessions, Reset auto-login, mobile sessions up to 35 minutes, push lingering |
| S17 | https://support.mail.com/security/2fa/setup-twofactor.html | 2FA re-login requirement for Mail app, MailCheck, POP3/IMAP |
| S18 | https://support.mail.com/account/account-details/reset-mobile-access.html | Reset auto-login resets apps, mobile webmail and MailCheck logins |
| S19 | https://support.mail.com/mailcheck/chrome/permissions.html | MailCheck extension role and permissions |
| S20 | https://play.google.com/store/apps/details?hl=en_US&id=com.mail.mobile.android.mail | Official Android app package and current version 9.23.4 (first-hand page fetch) |
| S21 | https://apkmirror.com/apk/11-mail-media-inc/mail-com-mail/ | Version history snippets for package `com.mail.mobile.android.mail` (search index only, CROSS-REFERENCE) |
| S22 | https://amibeingpwned.com/extensions/mailcom-mailcheck | Third-party extension review; its search-index summary mentions embedded OAuth client credentials in MailCheck, not repeated in the fetched page body (CROSS-REFERENCE) |

This document: `docs/research/mailcom-mobile-api.md`, research date 2026-12-20. No credentials, tokens, cookies, addresses or message contents are reproduced.
