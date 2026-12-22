namespace MailBridge.Core.Configuration;

/// <summary>Every setting the application reads, bound from the configuration file.</summary>
public sealed class MailBridgeOptions
{
    /// <summary>The root section of the configuration file.</summary>
    public const string SectionName = "MailBridge";

    /// <summary>General settings.</summary>
    public ApplicationOptions Application { get; set; } = new();

    /// <summary>Where the metadata database lives.</summary>
    public StorageOptions Storage { get; set; } = new();

    /// <summary>Where the stored message bytes live.</summary>
    public StorageOptions Messages { get; set; } = new();

    /// <summary>Where the log files live.</summary>
    public StorageOptions Logs { get; set; } = new();

    /// <summary>The browser settings.</summary>
    public BrowserOptions Browser { get; set; } = new();

    /// <summary>The synchronisation settings.</summary>
    public SynchronizationOptions Synchronization { get; set; } = new();

    /// <summary>The IMAP server settings.</summary>
    public ImapOptions Imap { get; set; } = new();

    /// <summary>The POP3 server settings.</summary>
    public Pop3Options Pop3 { get; set; } = new();

    /// <summary>The SMTP server settings.</summary>
    public SmtpOptions Smtp { get; set; } = new();

    /// <summary>The dashboard settings.</summary>
    public DashboardOptions Dashboard { get; set; } = new();

    /// <summary>The internal control endpoint the sync service exposes to the dashboard.</summary>
    public ControlOptions Control { get; set; } = new();

    /// <summary>The forwarding settings.</summary>
    public ForwardingOptions Forwarding { get; set; } = new();

    /// <summary>The security settings.</summary>
    public SecurityOptions Security { get; set; } = new();

    /// <summary>The logging settings that are editable from the dashboard.</summary>
    public LogOptions Log { get; set; } = new();

    /// <summary>The backup settings that are editable from the dashboard.</summary>
    public BackupOptions Backup { get; set; } = new();
}

/// <summary>The logging settings that are editable from the dashboard.</summary>
public sealed class LogOptions
{
    /// <summary>The minimum severity written to the log file and the console: Debug, Info, Warning or Error.</summary>
    public string MinimumLevel { get; set; } = "Debug";
}

/// <summary>The backup settings that are editable from the dashboard.</summary>
public sealed class BackupOptions
{
    /// <summary>
    /// Where dashboard backups are written. Empty uses <c>&lt;data-dir&gt;/backups</c>; a relative path is
    /// resolved against the data directory.
    /// </summary>
    public string Directory { get; set; } = string.Empty;
}

/// <summary>General settings.</summary>
public sealed class ApplicationOptions
{
    /// <summary>The environment the service runs in.</summary>
    public string Environment { get; set; } = "Production";

    /// <summary>Whether the configuration is validated at startup.</summary>
    public bool ValidateOnStart { get; set; } = true;
}

/// <summary>Where a group of files lives.</summary>
public sealed class StorageOptions
{
    /// <summary>The directory the files live in.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Whether the directory is created if it does not exist.</summary>
    public bool CreateIfMissing { get; set; } = true;
}

/// <summary>The browser settings.</summary>
public sealed class BrowserOptions
{
    /// <summary>Whether the browser is used at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The engine: <c>playwright</c> or <c>patchright</c>.</summary>
    public string Engine { get; set; } = "playwright";

    /// <summary>Where the persistent profiles live.</summary>
    public string ProfileRoot { get; set; } = string.Empty;

    /// <summary>How long the browser stays open without an operation, in seconds.</summary>
    public int IdleTimeoutSeconds { get; set; } = 3600;

    /// <summary>How many browsers may run at once.</summary>
    public int MaxConcurrentBrowsers { get; set; } = 2;

    /// <summary>How long a single operation may take, in seconds.</summary>
    public int OperationTimeoutSeconds { get; set; } = 120;

    /// <summary>Whether the browser runs with a visible window.</summary>
    public bool Headed { get; set; } = true;
}

/// <summary>The synchronisation settings.</summary>
public sealed class SynchronizationOptions
{
    /// <summary>The interval between synchronisation passes, in seconds.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// How often the inbox and the Sent folder alone are polled between full passes, in seconds. Zero
    /// turns the short poll off. A shorter poll lets new mail and sent mail appear sooner at the cost
    /// of three requests per poll.
    /// </summary>
    public int QuickPollSeconds { get; set; } = 15;

    /// <summary>The window of history the first synchronisation covers, in days.</summary>
    public int InitialWindowDays { get; set; } = 365;

    /// <summary>Whether the first pass fetches only the headers.</summary>
    public bool MetadataFirst { get; set; } = true;

    /// <summary>The maximum number of requests per minute to the provider.</summary>
    public int MaxRequestsPerMinute { get; set; } = 60;

    /// <summary>The minimum delay between two requests, in milliseconds.</summary>
    public int MinRequestDelayMilliseconds { get; set; } = 150;

    /// <summary>The maximum delay between two requests, in milliseconds.</summary>
    public int MaxRequestDelayMilliseconds { get; set; } = 400;

    /// <summary>The maximum number of requests per hour during a backfill.</summary>
    public int MaxBackfillRequestsPerHour { get; set; } = 3600;

    /// <summary>How many consecutive failures stop the account.</summary>
    public int MaxConsecutiveFailures { get; set; } = 3;
}

/// <summary>A listener's settings.</summary>
public class ListenerOptions
{
    /// <summary>The address the listener binds to.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>The port the listener binds to.</summary>
    public int Port { get; set; }

    /// <summary>Whether the listener is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The certificate used for TLS, as a path to a PEM file.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>The password for the certificate, as an environment variable name.</summary>
    public string? CertificatePasswordEnvironmentVariable { get; set; }

    /// <summary>The maximum number of concurrent connections.</summary>
    public int MaxConnections { get; set; } = 20;

    /// <summary>How long an idle connection is held open, in seconds.</summary>
    public int IdleTimeoutSeconds { get; set; } = 300;
}

/// <summary>The IMAP server settings.</summary>
public sealed class ImapOptions : ListenerOptions
{
    /// <summary>The name the server announces.</summary>
    public string ServerName { get; set; } = "MailBridge";
}

/// <summary>The POP3 server settings.</summary>
public sealed class Pop3Options : ListenerOptions
{
}

/// <summary>The SMTP server settings.</summary>
public sealed class SmtpOptions : ListenerOptions
{
    /// <summary>The maximum size of an accepted message, in bytes.</summary>
    public int MaxMessageSizeBytes { get; set; } = 30 * 1024 * 1024;
}

/// <summary>The dashboard settings.</summary>
public sealed class DashboardOptions
{
    /// <summary>The address the dashboard binds to.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>The port the dashboard binds to.</summary>
    public int Port { get; set; } = 18080;

    /// <summary>Whether the dashboard is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The password that guards the dashboard.</summary>
    public string? AdministratorPassword { get; set; }

    /// <summary>The sync service executable the dashboard starts and stops, when it is not next to the dashboard.</summary>
    public string? ServiceExePath { get; set; }

    /// <summary>Whether the dashboard starts the sync service when it is not already running.</summary>
    public bool AutoStartService { get; set; } = true;
}

/// <summary>The internal control endpoint the sync service exposes to the dashboard on loopback.</summary>
public sealed class ControlOptions
{
    /// <summary>The address the control endpoint binds to.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>The port the control endpoint binds to.</summary>
    public int Port { get; set; } = 18081;

    /// <summary>Whether the control endpoint is enabled.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>The forwarding settings.</summary>
public sealed class ForwardingOptions
{
    /// <summary>Whether forwarding is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The maximum number of messages forwarded in an hour.</summary>
    public int MaxPerHour { get; set; } = 10;

    /// <summary>The maximum number of messages forwarded in a day.</summary>
    public int MaxPerDay { get; set; } = 50;
}

/// <summary>The security settings.</summary>
public sealed class SecurityOptions
{
    /// <summary>Where the master key lives.</summary>
    public string MasterKeyPath { get; set; } = string.Empty;

    /// <summary>Whether a self signed certificate is generated when none is configured.</summary>
    public bool GenerateSelfSignedCertificate { get; set; } = true;

    /// <summary>The number of iterations used for local password hashing.</summary>
    public int PasswordIterations { get; set; } = 600_000;
}
