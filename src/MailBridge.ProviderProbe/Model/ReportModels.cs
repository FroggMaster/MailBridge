namespace MailBridge.ProviderProbe.Model;

/// <summary>
/// Describes the persistent browser profile directory used for a live capture.
/// </summary>
/// <param name="Path">Absolute path of the browser user data directory.</param>
/// <param name="Sensitive">Always <see langword="true"/>: the directory holds authenticated session state and must not be committed or shared.</param>
public sealed record ProfileDirectoryInfo(string Path, bool Sensitive);

/// <summary>
/// Cookie metadata without the secret value, safe to include in <c>probe-report.json</c>.
/// </summary>
/// <param name="Name">Cookie name.</param>
/// <param name="Domain">Cookie domain.</param>
/// <param name="Path">Cookie path.</param>
/// <param name="ExpiresUtc">Expiry timestamp, or <see langword="null"/> for a session cookie.</param>
/// <param name="HttpOnly">Whether the cookie is HTTP only.</param>
/// <param name="Secure">Whether the cookie is limited to secure contexts.</param>
/// <param name="SameSite">SameSite attribute.</param>
public sealed record CookieSummary(
    string Name,
    string Domain,
    string Path,
    DateTimeOffset? ExpiresUtc,
    bool HttpOnly,
    bool Secure,
    string SameSite);

/// <summary>
/// One piece of evidence that the authenticated session expired or was rejected.
/// </summary>
/// <param name="Kind">Indicator kind: <c>http-status</c>, <c>login-form</c> or <c>login-url</c>.</param>
/// <param name="AtUtc">UTC timestamp when the indicator was observed.</param>
/// <param name="Detail">Human readable detail, with URLs already redacted.</param>
/// <param name="Status">HTTP status code for <c>http-status</c> indicators.</param>
/// <param name="Method">HTTP method for <c>http-status</c> indicators.</param>
/// <param name="Url">Redacted URL for <c>http-status</c> or <c>login-url</c> indicators.</param>
public sealed record SessionExpiryIndicator(
    string Kind,
    DateTimeOffset AtUtc,
    string Detail,
    int? Status = null,
    string? Method = null,
    string? Url = null);

/// <summary>
/// An artifact that contains sensitive data and must not be committed or shared.
/// </summary>
/// <param name="Path">Path relative to the capture output directory.</param>
/// <param name="Kind">Kind of sensitivity, for example <c>cookie-values</c>, <c>message-content</c> or <c>browser-traffic</c>.</param>
/// <param name="Note">Why the artifact is sensitive.</param>
public sealed record SensitiveArtifact(string Path, string Kind, string Note);

/// <summary>
/// Counts describing the captured network traffic.
/// </summary>
/// <param name="RequestCount">Number of recorded requests.</param>
/// <param name="ResponseCount">Number of recorded responses.</param>
/// <param name="StoredBodyCount">Number of response bodies written to <c>captured-bodies/</c>.</param>
/// <param name="MimeLikeCount">Number of response bodies classified as raw MIME or attachment.</param>
/// <param name="FailedRequestCount">Number of requests that failed without a response.</param>
public sealed record NetworkSummary(int RequestCount, int ResponseCount, int StoredBodyCount, int MimeLikeCount, int FailedRequestCount);

/// <summary>
/// Relative paths of the artifacts produced by a capture.
/// </summary>
/// <param name="Har">Sanitized HAR 1.2 file.</param>
/// <param name="InventoryJson">Endpoint inventory as JSON.</param>
/// <param name="InventoryMarkdown">Endpoint inventory as a Markdown table.</param>
/// <param name="RedactionReport">Report of every applied redaction.</param>
/// <param name="Cookies">Sensitive cookie value file inside <c>secrets/</c>.</param>
/// <param name="CapturedBodiesDirectory">Directory holding captured response bodies.</param>
public sealed record ArtifactPaths(
    string Har,
    string InventoryJson,
    string InventoryMarkdown,
    string RedactionReport,
    string Cookies,
    string CapturedBodiesDirectory);

/// <summary>
/// Describes how credentials were handled during the login phase.
/// </summary>
/// <param name="UserSupplied">Whether <c>--user</c> was supplied on the command line.</param>
/// <param name="EmailFilled">Whether the probe filled an email or username field.</param>
/// <param name="PasswordFieldFound">Whether a visible password field was present when credential assistance ran.</param>
/// <param name="PasswordFilledFromEnv">Whether the password was filled from <c>MAILBRIDGE_PROBE_PASSWORD</c>.</param>
/// <param name="PathTaken">One of <c>human</c>, <c>assisted-email</c> or <c>assisted-email-and-password</c>.</param>
/// <param name="Note">Additional detail, never containing credential values.</param>
public sealed record LoginAssistInfo(
    bool UserSupplied,
    bool EmailFilled,
    bool PasswordFieldFound,
    bool PasswordFilledFromEnv,
    string PathTaken,
    string Note);

/// <summary>
/// The authentication state that was observed, and the markers that produced it.
/// </summary>
/// <param name="LoggedIn">Whether the probe considered the session authenticated.</param>
/// <param name="PasswordVisible">Whether a visible password field was on screen.</param>
/// <param name="Url">The page URL at the time of the observation.</param>
/// <param name="Markers">The individual markers that were matched, for example <c>strong:compose</c>.</param>
public sealed record LoginStateSummary(
    bool LoggedIn,
    bool PasswordVisible,
    string Url,
    IReadOnlyList<string> Markers);

/// <summary>
/// Summary of the generic exploration actions performed after authentication.
/// </summary>
/// <param name="CandidateActionsVisited">Number of generic link or button clicks performed.</param>
/// <param name="MessageRowOpened">Whether a message row was opened.</param>
/// <param name="DetailActionsVisited">Number of detail view actions (raw download, attachment, and similar) clicked.</param>
/// <param name="Actions">Chronological human readable descriptions of the clicked elements.</param>
public sealed record ExplorationSummary(
    int CandidateActionsVisited,
    bool MessageRowOpened,
    int DetailActionsVisited,
    IReadOnlyList<string> Actions);

/// <summary>
/// Describes whether the optional send step ran and who submitted it.
/// </summary>
/// <param name="Requested">Whether <c>--allow-send</c> was passed.</param>
/// <param name="Allowed">Whether sending was permitted and confirmed.</param>
/// <param name="Confirmed">Whether the typed human confirmation matched.</param>
/// <param name="Performed">Whether the human completed the send step during the capture.</param>
/// <param name="Note">Details about why the send step ran or was skipped.</param>
public sealed record SendInfo(bool Requested, bool Allowed, bool Confirmed, bool Performed, string Note);

/// <summary>
/// The capture metadata report written to <c>probe-report.json</c>. It never contains cookie values,
/// passwords, tokens or other credential material.
/// </summary>
public sealed class ProbeReportDocument
{
    /// <summary>
    /// Gets the report schema version, currently 1.
    /// </summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>
    /// Gets the tool name.
    /// </summary>
    public string Tool { get; init; } = "MailBridge.ProviderProbe";

    /// <summary>
    /// Gets the probe tool version.
    /// </summary>
    public string ToolVersion { get; init; } = "0.1.0";

    /// <summary>
    /// Gets the provider label supplied with <c>--label</c>.
    /// </summary>
    public string Provider { get; init; } = "unknown";

    /// <summary>
    /// Gets the run mode: <c>capture</c> or <c>selftest</c>.
    /// </summary>
    public string Mode { get; init; } = "capture";

    /// <summary>
    /// Gets the UTC timestamp when the run started.
    /// </summary>
    public DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when the run finished.
    /// </summary>
    public DateTimeOffset FinishedAtUtc { get; init; }

    /// <summary>
    /// Gets the target login URL, with sensitive URL parts redacted.
    /// </summary>
    public string TargetUrl { get; init; } = string.Empty;

    /// <summary>
    /// Gets the persistent profile directory information, or <see langword="null"/> for the selftest run.
    /// </summary>
    public ProfileDirectoryInfo? ProfileDirectory { get; init; }

    /// <summary>
    /// Gets a value indicating whether the browser window was visible.
    /// </summary>
    public bool Headed { get; init; }

    /// <summary>
    /// Gets the browser version reported by Playwright.
    /// </summary>
    public string BrowserVersion { get; init; } = "unknown";

    /// <summary>
    /// Gets a value indicating whether the session looked authenticated.
    /// </summary>
    public bool Authenticated { get; init; }

    /// <summary>
    /// Gets a value indicating whether an authentication challenge was detected.
    /// </summary>
    public bool AuthChallengeDetected { get; init; }

    /// <summary>
    /// Gets the observed challenge markers.
    /// </summary>
    public IReadOnlyList<string> AuthChallengeDetails { get; init; } = [];

    /// <summary>
    /// Gets how credentials were handled during login.
    /// </summary>
    public LoginAssistInfo LoginAssist { get; init; } = new(false, false, false, false, "human", string.Empty);

    /// <summary>
    /// Gets the observed authentication state, with the markers that produced it, so that a capture can be
    /// audited without re-running it.
    /// </summary>
    public LoginStateSummary? LoginState { get; init; }

    /// <summary>
    /// Gets a value indicating whether the session expired during the capture.
    /// </summary>
    public bool SessionExpired { get; init; }

    /// <summary>
    /// Gets every indicator that suggested an expired session.
    /// </summary>
    public IReadOnlyList<SessionExpiryIndicator> SessionExpiryIndicators { get; init; } = [];

    /// <summary>
    /// Gets cookie names, expiry and attributes without values.
    /// </summary>
    public IReadOnlyList<CookieSummary> Cookies { get; init; } = [];

    /// <summary>
    /// Gets the artifacts that contain sensitive data.
    /// </summary>
    public IReadOnlyList<SensitiveArtifact> SensitiveArtifacts { get; init; } = [];

    /// <summary>
    /// Gets counts describing the captured network traffic.
    /// </summary>
    public NetworkSummary Network { get; init; } = new(0, 0, 0, 0, 0);

    /// <summary>
    /// Gets the relative artifact paths.
    /// </summary>
    public ArtifactPaths Artifacts { get; init; } = new(
        "network.har",
        "endpoint-inventory.json",
        "endpoint-inventory.md",
        "redaction-report.json",
        "secrets/cookies.json",
        "captured-bodies");

    /// <summary>
    /// Gets a summary of the generic exploration phase.
    /// </summary>
    public ExplorationSummary Exploration { get; init; } = new(0, false, 0, []);

    /// <summary>
    /// Gets the send step status.
    /// </summary>
    public SendInfo Send { get; init; } = new(false, false, false, false, "Send step not requested.");

    /// <summary>
    /// Gets a value indicating whether the run was canceled with Ctrl+C.
    /// </summary>
    public bool Canceled { get; init; }

    /// <summary>
    /// Gets operator facing notes about the run.
    /// </summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// One assertion evaluated by the selftest.
/// </summary>
/// <param name="Name">Stable assertion name.</param>
/// <param name="Passed">Whether the assertion passed.</param>
/// <param name="Detail">Supporting detail. Never contains secret values.</param>
public sealed record SelfTestAssertion(string Name, bool Passed, string Detail);

/// <summary>
/// The result report written to <c>selftest-report.json</c>.
/// </summary>
public sealed class SelfTestReportDocument
{
    /// <summary>
    /// Gets the report schema version, currently 1.
    /// </summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>
    /// Gets the overall result: <c>PASS</c> or <c>FAIL</c>.
    /// </summary>
    public string Result { get; init; } = "FAIL";

    /// <summary>
    /// Gets the number of passed assertions.
    /// </summary>
    public int Passed { get; init; }

    /// <summary>
    /// Gets the number of failed assertions.
    /// </summary>
    public int Failed { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when the selftest started.
    /// </summary>
    public DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when the selftest finished.
    /// </summary>
    public DateTimeOffset FinishedAtUtc { get; init; }

    /// <summary>
    /// Gets the absolute path of the output directory.
    /// </summary>
    public string OutDir { get; init; } = string.Empty;

    /// <summary>
    /// Gets the observed endpoints in the form <c>METHOD path</c>.
    /// </summary>
    public IReadOnlyList<string> ObservedEndpoints { get; init; } = [];

    /// <summary>
    /// Gets the number of endpoint inventory entries.
    /// </summary>
    public int InventoryEntryCount { get; init; }

    /// <summary>
    /// Gets the individual assertion results.
    /// </summary>
    public IReadOnlyList<SelfTestAssertion> Assertions { get; init; } = [];
}
