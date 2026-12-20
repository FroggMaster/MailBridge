using System.Globalization;
using System.Text;

namespace MailBridge.ProviderProbe.Fake;

internal sealed record FakeFolder(string Id, string Name, int Unread);

internal sealed record FakeMessageSummary(
    int Id,
    string Folder,
    string From,
    string To,
    string Subject,
    string Preview,
    int Size,
    string Date);

internal sealed record FakeAttachmentInfo(int Index, string FileName, int Size);

internal sealed record FakeMessageDetail(
    int Id,
    string Folder,
    string From,
    string To,
    string Subject,
    string Date,
    string Body,
    IReadOnlyList<FakeAttachmentInfo> Attachments);

/// <summary>
/// Static fixtures for the fake webmail server used by <c>probe selftest</c>. Every value here is synthetic
/// test data (reserved <c>.test</c> domain addresses and obviously fake secrets) and is not a credential.
/// </summary>
internal static class FakeMail
{
    public const string TestEmail = "probe-selftest@example.test";
    public const string TestPassword = "Selftest-Fake-Password-123!";
    public const string ChallengeCode = "123456";
    public const string ChallengeId = "chl_selftest_001";
    public const string SessionCookieName = "fake_session";

    // Obviously fake, non-functional values that exist only to exercise redaction rules.
    public const string SessionCookieValue = "Sg9x2Kp7Qm4Rt8Vw3Yz6Bc1Nd5Hf0Jk2Lm8Np4Qs7Tu1";
    public const string TokenJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJwcm9iZS1zZWxmdGVzdCIsImlhdCI6MTc2NzI2MDgwMCwiZXhwIjoxOTAwMDAwMDAwfQ.FakeSignatureForSelftestOnly_0123456789";

    public const string AttachmentZeroName = "selftest-attachment.bin";
    public const string AttachmentOneName = "notes.txt";

    private static readonly IReadOnlyList<FakeFolder> _folders =
    [
        new FakeFolder("INBOX", "Inbox", 2),
        new FakeFolder("Sent", "Sent", 0),
        new FakeFolder("Drafts", "Drafts", 1),
        new FakeFolder("Trash", "Trash", 0),
    ];

    private static readonly IReadOnlyList<FakeMessageSummary> _messages =
    [
        new FakeMessageSummary(
            1001,
            "INBOX",
            "Ada Lovelace <ada@example.test>",
            "Probe User <probe-selftest@example.test>",
            "Probe harness self test message",
            "Hello from the fake webmail server.",
            512,
            "2026-01-15T09:30:00Z"),
        new FakeMessageSummary(
            1002,
            "INBOX",
            "Grace Hopper <grace@example.test>",
            "Probe User <probe-selftest@example.test>",
            "Quarterly compiler notes",
            "The compiler assignment is on schedule.",
            384,
            "2026-01-14T08:15:00Z"),
        new FakeMessageSummary(
            1003,
            "INBOX",
            "Alan Turing <alan@example.test>",
            "Probe User <probe-selftest@example.test>",
            "Welcome to the fake webmail",
            "This mailbox exists only for the probe selftest.",
            256,
            "2026-01-13T07:00:00Z"),
        new FakeMessageSummary(
            2001,
            "Sent",
            "Probe User <probe-selftest@example.test>",
            "Ada Lovelace <ada@example.test>",
            "Re: Probe harness self test message",
            "Thanks, the harness captured this folder.",
            420,
            "2026-01-15T10:00:00Z"),
        new FakeMessageSummary(
            3001,
            "Drafts",
            "Probe User <probe-selftest@example.test>",
            "Grace Hopper <grace@example.test>",
            "Draft: probe notes",
            "Draft body that has not been sent.",
            180,
            "2026-01-12T06:00:00Z"),
    ];

    public static IReadOnlyList<FakeFolder> Folders => _folders;

    public static IReadOnlyList<FakeMessageSummary> GetMessages(string folder, DateTimeOffset? since)
    {
        List<FakeMessageSummary> result = [];
        foreach (FakeMessageSummary message in _messages)
        {
            if (!string.Equals(message.Folder, folder, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (since is not null)
            {
                DateTimeOffset date = DateTimeOffset.Parse(message.Date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
                if (date <= since.Value)
                {
                    continue;
                }
            }

            result.Add(message);
        }

        return result;
    }

    public static FakeMessageDetail? GetMessageDetail(int id)
    {
        FakeMessageSummary? summary = FindMessage(id);
        if (summary is null)
        {
            return null;
        }

        return new FakeMessageDetail(
            summary.Id,
            summary.Folder,
            summary.From,
            summary.To,
            summary.Subject,
            summary.Date,
            $"Hello from the fake webmail server.\r\nThis is the body of message {summary.Id}.\r\n",
            GetAttachmentInfos(summary.Id));
    }

    public static string? GetRawMessage(int id)
    {
        FakeMessageSummary? summary = FindMessage(id);
        if (summary is null)
        {
            return null;
        }

        StringBuilder builder = new();
        builder.Append("From: ").Append(summary.From).Append("\r\n");
        builder.Append("To: ").Append(summary.To).Append("\r\n");
        builder.Append("Subject: ").Append(summary.Subject).Append("\r\n");
        builder.Append("Date: ").Append(FormatRfc2822(summary.Date)).Append("\r\n");
        builder.Append("Message-ID: <selftest-").Append(summary.Id.ToString(CultureInfo.InvariantCulture)).Append("@example.test>\r\n");
        builder.Append("MIME-Version: 1.0\r\n");
        builder.Append("Content-Type: text/plain; charset=utf-8\r\n");
        builder.Append("Content-Transfer-Encoding: 7bit\r\n");
        builder.Append("\r\n");
        builder.Append("Hello from the fake webmail server.\r\n");
        builder.Append("This is the raw MIME body of message ").Append(summary.Id.ToString(CultureInfo.InvariantCulture)).Append(".\r\n");
        return builder.ToString();
    }

    public static byte[]? GetAttachment(int id, int index)
    {
        if (FindMessage(id) is null || index is < 0 or > 1)
        {
            return null;
        }

        byte[] prefix = Encoding.UTF8.GetBytes(
            "MailBridge probe selftest attachment\r\nmessageId=" + id.ToString(CultureInfo.InvariantCulture) + "\r\nindex=" + index.ToString(CultureInfo.InvariantCulture) + "\r\n");
        byte[] suffix = index == 0
            ? [0x00, 0x01, 0x02, 0x7F, 0x80, 0xFE, 0xFF, 0x0A, 0x0D, 0xAB, 0xCD, 0xEF]
            : Encoding.UTF8.GetBytes("plain text attachment body\r\n");
        byte[] combined = new byte[prefix.Length + suffix.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(suffix, 0, combined, prefix.Length, suffix.Length);
        return combined;
    }

    public static string? GetAttachmentFileName(int id, int index)
    {
        if (FindMessage(id) is null || index is < 0 or > 1)
        {
            return null;
        }

        return index == 0 ? AttachmentZeroName : AttachmentOneName;
    }

    public static IReadOnlyList<FakeAttachmentInfo> GetAttachmentInfos(int id)
    {
        List<FakeAttachmentInfo> result = [];
        for (int index = 0; index <= 1; index++)
        {
            byte[]? bytes = GetAttachment(id, index);
            string? name = GetAttachmentFileName(id, index);
            if (bytes is not null && name is not null)
            {
                result.Add(new FakeAttachmentInfo(index, name, bytes.Length));
            }
        }

        return result;
    }

    public static bool IsKnownMessage(int id) => FindMessage(id) is not null;

    private static FakeMessageSummary? FindMessage(int id)
    {
        foreach (FakeMessageSummary message in _messages)
        {
            if (message.Id == id)
            {
                return message;
            }
        }

        return null;
    }

    private static string FormatRfc2822(string isoDate)
    {
        DateTimeOffset date = DateTimeOffset.Parse(isoDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        return date.ToUniversalTime().ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture);
    }

    public const string LoginPageHtml = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <title>Fake Webmail - Sign in</title>
        <link rel="icon" href="data:,">
        </head>
        <body>
        <main>
        <h1>Fake Webmail</h1>
        <form id="login-form">
          <label for="email">Email</label>
          <input id="email" name="email" type="email" autocomplete="username" required>
          <label for="password">Password</label>
          <input id="password" name="password" type="password" autocomplete="current-password" required>
          <button id="sign-in-button" type="submit">Sign in</button>
          <p id="login-error" role="alert"></p>
        </form>
        <section id="challenge-step" hidden>
          <h2>Two-factor verification</h2>
          <p>Enter the 6-digit verification code shown in your authenticator app.</p>
          <label for="challenge-code">Verification code</label>
          <input id="challenge-code" name="code" inputmode="numeric" autocomplete="one-time-code">
          <button id="challenge-verify" type="button">Verify</button>
          <p id="challenge-error" role="alert"></p>
        </section>
        </main>
        <script>
        (function () {
          let authToken = null;
          let challengeId = null;
          const loginForm = document.getElementById('login-form');
          const challengeStep = document.getElementById('challenge-step');
          loginForm.addEventListener('submit', async function (event) {
            event.preventDefault();
            const email = document.getElementById('email').value;
            const password = document.getElementById('password').value;
            const response = await fetch('/api/login', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ email: email, password: password })
            });
            if (!response.ok) {
              document.getElementById('login-error').textContent = 'Sign in failed';
              return;
            }
            const data = await response.json();
            authToken = data.token;
            sessionStorage.setItem('fake_token', authToken);
            const challengeResponse = await fetch('/api/challenge', {
              headers: { 'Authorization': 'Bearer ' + authToken }
            });
            const challengeData = await challengeResponse.json();
            challengeId = challengeData.challengeId;
            loginForm.hidden = true;
            challengeStep.hidden = false;
          });
          document.getElementById('challenge-verify').addEventListener('click', async function () {
            const code = document.getElementById('challenge-code').value;
            const response = await fetch('/api/challenge/verify', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + authToken },
              body: JSON.stringify({ challengeId: challengeId, code: code })
            });
            if (!response.ok) {
              document.getElementById('challenge-error').textContent = 'Verification failed';
              return;
            }
            window.location.href = '/app';
          });
        })();
        </script>
        </body>
        </html>
        """;

    /// <summary>
    /// A public marketing page that mimics the shape of a real provider landing page: it mentions mail
    /// vocabulary in its copy, it has a newsletter text input, and it hides the login form in a collapsed
    /// layer behind a Log in control. It exists so the self test can prove that such a page is not
    /// mistaken for an authenticated mailbox and that the hidden login form is found and opened.
    /// </summary>
    public const string PublicLandingPageHtml = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <title>Fake Provider - Mail and News</title>
        <link rel="icon" href="data:,">
        </head>
        <body>
        <header>
          <h1>Fake Provider</h1>
          <nav>
            <a href="/landing#news">News</a>
            <a href="/landing#pricing">Pricing</a>
            <a class="button button-login" href="/landing#navlogin" title="Login" aria-label="Login">Log in</a>
            <a href="https://signup.example.invalid/">Sign up</a>
          </nav>
        </header>
        <section class="marketing">
          <h2>Your inbox, everywhere</h2>
          <p>Read your inbox on the go. Sent and received mail is kept in sync, drafts are saved
             automatically, every folder is available on every device, and spam is filtered so trash stays
             empty.</p>
          <form id="newsletter">
            <label for="newsletter-email">Your email address</label>
            <input id="newsletter-email" name="email" type="text" placeholder="Your email address">
            <button type="submit">Subscribe</button>
          </form>
        </section>
        <div class="login-layer" style="display:none">
          <div class="login-box">
            <form data-mod-name="loginform" action="/api/login" method="post">
              <label for="login-email">Email address</label>
              <input type="text" id="login-email" name="username" autocomplete="username" placeholder="Email address">
              <label for="login-password">Password</label>
              <input type="password" id="login-password" name="password" autocomplete="current-password" placeholder="Password">
              <button type="submit" class="login-submit">Log in</button>
            </form>
          </div>
        </div>
        <script>
        (function () {
          const layer = document.querySelector('.login-layer');
          const opener = document.querySelector('.button-login');
          if (opener && layer) {
            opener.addEventListener('click', function (event) {
              event.preventDefault();
              layer.style.display = 'block';
            });
          }
        })();
        </script>
        </body>
        </html>
        """;
    public const string AppPageHtml = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <title>Fake Webmail - Mailbox</title>
        <link rel="icon" href="data:,">
        </head>
        <body>
        <header>
          <h1>Fake Webmail</h1>
          <button id="compose-button" type="button">Compose</button>
          <button id="refresh-button" type="button">Refresh</button>
        </header>
        <nav aria-label="Folders">
          <ul id="folder-list"></ul>
        </nav>
        <main>
          <section id="message-panel">
            <h2 id="current-folder">Select a folder</h2>
            <ul id="message-list"></ul>
            <div id="message-detail" hidden></div>
          </section>
          <section id="compose-panel" hidden>
            <h2>Compose</h2>
            <form id="compose-form">
              <label for="compose-to">To</label>
              <input id="compose-to" name="to" type="email" required>
              <label for="compose-subject">Subject</label>
              <input id="compose-subject" name="subject" type="text">
              <label for="compose-body">Message</label>
              <textarea id="compose-body" name="body"></textarea>
              <button id="compose-send" type="submit">Send</button>
            </form>
            <p id="compose-status" role="status"></p>
          </section>
        </main>
        <script>
        (function () {
          const authToken = sessionStorage.getItem('fake_token');
          const folderList = document.getElementById('folder-list');
          const messageList = document.getElementById('message-list');
          const messageDetail = document.getElementById('message-detail');
          const messagePanel = document.getElementById('message-panel');
          const composePanel = document.getElementById('compose-panel');
          const currentFolderLabel = document.getElementById('current-folder');
          let currentFolder = null;
          let lastLoadedAt = null;

          function authHeaders(extra) {
            const headers = { 'Authorization': 'Bearer ' + authToken };
            if (extra) {
              Object.keys(extra).forEach(function (key) { headers[key] = extra[key]; });
            }
            return headers;
          }

          function triggerDownload(blob, fileName) {
            const url = URL.createObjectURL(blob);
            const anchor = document.createElement('a');
            anchor.href = url;
            anchor.download = fileName;
            document.body.appendChild(anchor);
            anchor.click();
            anchor.remove();
            setTimeout(function () { URL.revokeObjectURL(url); }, 2000);
          }

          async function loadFolders() {
            const response = await fetch('/api/folders', { headers: authHeaders() });
            const folders = await response.json();
            folderList.textContent = '';
            folders.forEach(function (folder) {
              const item = document.createElement('li');
              const button = document.createElement('button');
              button.type = 'button';
              button.className = 'folder-item';
              button.dataset.folder = folder.id;
              button.textContent = folder.name + ' (' + folder.unread + ')';
              button.addEventListener('click', function () { showMessages(folder.id); });
              item.appendChild(button);
              folderList.appendChild(item);
            });
          }

          async function showMessages(folder, since) {
            composePanel.hidden = true;
            messagePanel.hidden = false;
            const params = new URLSearchParams();
            params.set('folder', folder);
            if (since) {
              params.set('since', since);
            }
            const response = await fetch('/api/messages?' + params.toString(), { headers: authHeaders() });
            const messages = await response.json();
            if (since && messages.length === 0) {
              return;
            }
            if (!since) {
              lastLoadedAt = null;
            }
            currentFolder = folder;
            currentFolderLabel.textContent = folder;
            messageList.textContent = '';
            messageDetail.hidden = true;
            messageDetail.textContent = '';
            messages.forEach(function (message) {
              const item = document.createElement('li');
              item.className = 'message-row';
              item.dataset.messageId = String(message.id);
              const button = document.createElement('button');
              button.type = 'button';
              button.className = 'open-message';
              button.dataset.id = String(message.id);
              button.textContent = message.subject + ' - ' + message.from;
              button.addEventListener('click', function () { openMessage(message.id); });
              item.appendChild(button);
              messageList.appendChild(item);
              if (!lastLoadedAt || message.date > lastLoadedAt) {
                lastLoadedAt = message.date;
              }
            });
          }

          async function openMessage(id) {
            const response = await fetch('/api/message/' + id, { headers: authHeaders() });
            const message = await response.json();
            messageDetail.textContent = '';
            const title = document.createElement('h3');
            title.textContent = message.subject;
            messageDetail.appendChild(title);
            const meta = document.createElement('p');
            meta.textContent = 'From: ' + message.from + ' | To: ' + message.to + ' | Date: ' + message.date;
            messageDetail.appendChild(meta);
            const body = document.createElement('pre');
            body.textContent = message.body;
            messageDetail.appendChild(body);
            const rawButton = document.createElement('button');
            rawButton.type = 'button';
            rawButton.id = 'raw-download';
            rawButton.textContent = 'Download raw (.eml)';
            rawButton.addEventListener('click', async function () {
              const rawResponse = await fetch('/api/message/' + id + '/raw', { headers: authHeaders() });
              const blob = await rawResponse.blob();
              triggerDownload(blob, 'message-' + id + '.eml');
            });
            messageDetail.appendChild(rawButton);
            const list = document.createElement('ul');
            list.id = 'attachment-list';
            message.attachments.forEach(function (attachment) {
              const item = document.createElement('li');
              const button = document.createElement('button');
              button.type = 'button';
              button.className = 'attachment-download';
              button.id = 'attachment-' + attachment.index;
              button.dataset.index = String(attachment.index);
              button.textContent = 'Download ' + attachment.fileName;
              button.addEventListener('click', async function () {
                const attachmentResponse = await fetch('/api/message/' + id + '/attachment/' + attachment.index, { headers: authHeaders() });
                const blob = await attachmentResponse.blob();
                triggerDownload(blob, attachment.fileName);
              });
              item.appendChild(button);
              list.appendChild(item);
            });
            messageDetail.appendChild(list);
            messageDetail.hidden = false;
          }

          document.getElementById('compose-button').addEventListener('click', function () {
            composePanel.hidden = false;
            messagePanel.hidden = true;
          });

          document.getElementById('refresh-button').addEventListener('click', function () {
            if (currentFolder) {
              showMessages(currentFolder, lastLoadedAt);
            }
          });

          document.getElementById('compose-form').addEventListener('submit', async function (event) {
            event.preventDefault();
            const payload = {
              to: document.getElementById('compose-to').value,
              subject: document.getElementById('compose-subject').value,
              body: document.getElementById('compose-body').value
            };
            const response = await fetch('/api/send', {
              method: 'POST',
              headers: authHeaders({ 'Content-Type': 'application/json' }),
              body: JSON.stringify(payload)
            });
            const result = await response.json();
            document.getElementById('compose-status').textContent = response.ok
              ? ('Message ' + result.messageId + ' ' + result.status)
              : 'Send failed';
          });

          loadFolders();
        })();
        </script>
        </body>
        </html>
        """;
}
