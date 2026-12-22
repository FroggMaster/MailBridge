using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MailBridge.Core.Configuration;

/// <summary>When a changed setting takes effect.</summary>
public enum SettingApply
{
    /// <summary>The setting is read when the sync service starts; the service has to be restarted.</summary>
    RestartService,

    /// <summary>The dashboard applies the setting immediately.</summary>
    Immediate,
}

/// <summary>The kind of value a setting holds.</summary>
public enum SettingKind
{
    /// <summary>A whole number.</summary>
    Integer,

    /// <summary>One of a fixed list of words.</summary>
    Choice,

    /// <summary>A file system path.</summary>
    Path,
}

/// <summary>One editable instance setting.</summary>
/// <param name="Key">The configuration key relative to <c>MailBridge</c>, using colons between segments.</param>
/// <param name="Section">The dashboard section the setting is grouped in: synchronization, requestBudget, browser, mailServer, logging or storage.</param>
/// <param name="Label">The human readable field label.</param>
/// <param name="Kind">The kind of value.</param>
/// <param name="Unit">The unit shown next to the value, or null.</param>
/// <param name="Minimum">The smallest accepted integer, when the setting is an integer.</param>
/// <param name="Maximum">The largest accepted integer, when the setting is an integer.</param>
/// <param name="FallbackDefault">The code default used when no configuration file provides the key.</param>
/// <param name="Choices">The accepted values, when the setting is a choice.</param>
/// <param name="Applies">When a changed value takes effect.</param>
/// <param name="Hint">A short explanation shown under the field, or null.</param>
/// <param name="ServiceApplied">Whether the sync service reads the setting at start, so it is part of the restart fingerprint.</param>
public sealed record InstanceSettingDescriptor(
    string Key,
    string Section,
    string Label,
    SettingKind Kind,
    string? Unit,
    int? Minimum,
    int? Maximum,
    string FallbackDefault,
    IReadOnlyList<string>? Choices,
    SettingApply Applies,
    string? Hint,
    bool ServiceApplied);

/// <summary>One validation problem, tied to the setting that caused it.</summary>
/// <param name="Key">The setting key relative to <c>MailBridge</c>.</param>
/// <param name="Message">What is wrong and what is accepted.</param>
public sealed record InstanceSettingError(string Key, string Message);

/// <summary>Raised when the settings file cannot be read or written.</summary>
public sealed class InstanceSettingsException : Exception
{
    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public InstanceSettingsException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and an inner exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public InstanceSettingsException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The settings the dashboard can change, their validation and the restart fingerprint.</summary>
public static class InstanceSettingsCatalog
{
    /// <summary>The key of the synchronization interval setting.</summary>
    public const string IntervalSeconds = "Synchronization:IntervalSeconds";

    /// <summary>The key of the quick poll setting.</summary>
    public const string QuickPollSeconds = "Synchronization:QuickPollSeconds";

    /// <summary>The key of the initial window setting.</summary>
    public const string InitialWindowDays = "Synchronization:InitialWindowDays";

    /// <summary>The key of the maximum requests per minute setting.</summary>
    public const string MaxRequestsPerMinute = "Synchronization:MaxRequestsPerMinute";

    /// <summary>The key of the minimum request delay setting.</summary>
    public const string MinRequestDelayMilliseconds = "Synchronization:MinRequestDelayMilliseconds";

    /// <summary>The key of the maximum request delay setting.</summary>
    public const string MaxRequestDelayMilliseconds = "Synchronization:MaxRequestDelayMilliseconds";

    /// <summary>The key of the hourly backfill budget setting.</summary>
    public const string MaxBackfillRequestsPerHour = "Synchronization:MaxBackfillRequestsPerHour";

    /// <summary>The key of the consecutive failure limit setting.</summary>
    public const string MaxConsecutiveFailures = "Synchronization:MaxConsecutiveFailures";

    /// <summary>The key of the concurrent browser limit setting.</summary>
    public const string MaxConcurrentBrowsers = "Browser:MaxConcurrentBrowsers";

    /// <summary>The key of the browser operation timeout setting.</summary>
    public const string OperationTimeoutSeconds = "Browser:OperationTimeoutSeconds";

    /// <summary>The key of the SMTP maximum message size setting.</summary>
    public const string SmtpMaxMessageSizeBytes = "Smtp:MaxMessageSizeBytes";

    /// <summary>The key of the log level setting.</summary>
    public const string LogMinimumLevel = "Log:MinimumLevel";

    /// <summary>The key of the backup folder setting.</summary>
    public const string BackupDirectory = "Backup:Directory";

    private static readonly IReadOnlyList<string> _logLevels = ["Debug", "Info", "Warning", "Error"];

    private static readonly IReadOnlyList<InstanceSettingDescriptor> _all =
    [
        new(
            IntervalSeconds,
            "synchronization",
            "Sync interval",
            SettingKind.Integer,
            "seconds",
            5,
            3600,
            "60",
            null,
            SettingApply.RestartService,
            "How long to wait between full synchronisation passes.",
            true),
        new(
            QuickPollSeconds,
            "synchronization",
            "Quick poll interval",
            SettingKind.Integer,
            "seconds",
            0,
            600,
            "15",
            null,
            SettingApply.RestartService,
            "Polls the inbox and Sent folder between full passes. 0 turns the short poll off; otherwise 5 to 600 seconds.",
            true),
        new(
            InitialWindowDays,
            "synchronization",
            "First sync window",
            SettingKind.Integer,
            "days",
            0,
            3650,
            "365",
            null,
            SettingApply.RestartService,
            "How much history the first sync covers. 0 covers all mail. A change applies from the next restart and does not delete stored messages.",
            true),
        new(
            MaxConsecutiveFailures,
            "synchronization",
            "Consecutive failures before pausing",
            SettingKind.Integer,
            "attempts",
            1,
            100,
            "3",
            null,
            SettingApply.RestartService,
            "How many failed requests in a row stop the account until it is resumed.",
            true),
        new(
            MaxRequestsPerMinute,
            "requestBudget",
            "Request budget",
            SettingKind.Integer,
            "requests per minute",
            1,
            600,
            "60",
            null,
            SettingApply.RestartService,
            "The maximum number of requests to mail.com in any rolling minute.",
            true),
        new(
            MinRequestDelayMilliseconds,
            "requestBudget",
            "Minimum delay between requests",
            SettingKind.Integer,
            "milliseconds",
            0,
            60000,
            "150",
            null,
            SettingApply.RestartService,
            "The shortest pause between two provider requests.",
            true),
        new(
            MaxRequestDelayMilliseconds,
            "requestBudget",
            "Maximum delay between requests",
            SettingKind.Integer,
            "milliseconds",
            0,
            600000,
            "400",
            null,
            SettingApply.RestartService,
            "The longest pause between two provider requests. Must be at least the minimum delay.",
            true),
        new(
            MaxBackfillRequestsPerHour,
            "requestBudget",
            "Backfill budget",
            SettingKind.Integer,
            "requests per hour",
            1,
            100000,
            "3600",
            null,
            SettingApply.RestartService,
            "The hourly allowance for fetching message bodies and attachments during a backfill.",
            true),
        new(
            MaxConcurrentBrowsers,
            "browser",
            "Concurrent browsers",
            SettingKind.Integer,
            "browsers",
            1,
            16,
            "2",
            null,
            SettingApply.RestartService,
            "How many browser sessions may run at the same time.",
            true),
        new(
            OperationTimeoutSeconds,
            "browser",
            "Browser operation timeout",
            SettingKind.Integer,
            "seconds",
            10,
            3600,
            "120",
            null,
            SettingApply.RestartService,
            "How long a single browser operation may take before it is abandoned.",
            true),
        new(
            SmtpMaxMessageSizeBytes,
            "mailServer",
            "Maximum message size",
            SettingKind.Integer,
            "MiB",
            1 * 1024 * 1024,
            100 * 1024 * 1024,
            (30 * 1024 * 1024).ToString(CultureInfo.InvariantCulture),
            null,
            SettingApply.RestartService,
            "The largest message the local SMTP server accepts, from 1 to 100 MiB.",
            true),
        new(
            LogMinimumLevel,
            "logging",
            "Log level",
            SettingKind.Choice,
            null,
            null,
            null,
            "Debug",
            _logLevels,
            SettingApply.RestartService,
            "The dashboard applies a change immediately; the sync service applies it after a restart. Debug writes every line.",
            true),
        new(
            BackupDirectory,
            "storage",
            "Backup folder",
            SettingKind.Path,
            null,
            null,
            null,
            string.Empty,
            null,
            SettingApply.Immediate,
            "Absolute, or relative to the data directory. Leave empty for <data dir>/backups. It cannot overlap the data directory, messages, profiles, logs, secrets or certificates folders, or the database.",
            false),
    ];

    /// <summary>Every editable setting, in display order.</summary>
    public static IReadOnlyList<InstanceSettingDescriptor> All => _all;

    /// <summary>Finds a setting by its key.</summary>
    /// <param name="key">The key relative to <c>MailBridge</c>, case insensitive.</param>
    /// <returns>The descriptor, or null when the key is not editable.</returns>
    public static InstanceSettingDescriptor? Find(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        string trimmed = key.Trim();
        return _all.FirstOrDefault(descriptor => string.Equals(descriptor.Key, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Normalizes one value and checks it against the setting's rules.</summary>
    /// <param name="descriptor">The setting.</param>
    /// <param name="raw">The raw value.</param>
    /// <param name="normalized">The canonical value, when valid.</param>
    /// <param name="error">What is wrong, when invalid.</param>
    /// <returns>Whether the value is valid.</returns>
    public static bool TryNormalize(InstanceSettingDescriptor descriptor, string? raw, out string normalized, out string? error)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        normalized = string.Empty;
        error = null;
        string text = raw?.Trim() ?? string.Empty;

        if (descriptor.Kind == SettingKind.Integer)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                error = "Enter a whole number.";
                return false;
            }

            if (string.Equals(descriptor.Key, QuickPollSeconds, StringComparison.Ordinal)
                && value != 0
                && (value < 5 || value > 600))
            {
                error = "Use 0 to turn the short poll off, or a value from 5 to 600 seconds.";
                return false;
            }

            if (descriptor.Minimum is { } minimum && value < minimum)
            {
                error = "Must be at least " + minimum.ToString(CultureInfo.InvariantCulture) + ".";
                return false;
            }

            if (descriptor.Maximum is { } maximum && value > maximum)
            {
                error = "Must be at most " + maximum.ToString(CultureInfo.InvariantCulture) + ".";
                return false;
            }

            normalized = value.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (descriptor.Kind == SettingKind.Choice)
        {
            IReadOnlyList<string> choices = descriptor.Choices ?? [];
            foreach (string choice in choices)
            {
                if (string.Equals(choice, text, StringComparison.OrdinalIgnoreCase))
                {
                    normalized = choice;
                    return true;
                }
            }

            error = "Choose one of: " + string.Join(", ", choices) + ".";
            return false;
        }

        if (text.Length > 1024)
        {
            error = "The path is too long.";
            return false;
        }

        foreach (char character in text)
        {
            if (char.IsControl(character))
            {
                error = "The path contains a control character.";
                return false;
            }
        }

        normalized = text;
        return true;
    }

    /// <summary>
    /// Validates a set of raw values, including the rule that the maximum request delay is at least the
    /// minimum delay. Values not present fall back to <paramref name="fallback"/> and then to the code default.
    /// </summary>
    /// <param name="values">The values to check, keyed by setting key.</param>
    /// <param name="fallback">Optional effective values used for missing keys during the cross-field check.</param>
    /// <returns>The problems found; empty when every value is valid.</returns>
    public static IReadOnlyList<InstanceSettingError> Validate(
        IReadOnlyDictionary<string, string?> values,
        IReadOnlyDictionary<string, string?>? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        List<InstanceSettingError> errors = [];
        foreach (KeyValuePair<string, string?> pair in values)
        {
            InstanceSettingDescriptor? descriptor = Find(pair.Key);
            if (descriptor is null)
            {
                errors.Add(new InstanceSettingError(pair.Key, "This setting is not editable."));
                continue;
            }

            if (!TryNormalize(descriptor, pair.Value, out _, out string? error))
            {
                errors.Add(new InstanceSettingError(descriptor.Key, error ?? "The value is not valid."));
            }
        }

        bool delaysValid = errors.All(static item =>
            item.Key != MinRequestDelayMilliseconds && item.Key != MaxRequestDelayMilliseconds);
        if (delaysValid)
        {
            string minText = ResolveText(MinRequestDelayMilliseconds, values, fallback);
            string maxText = ResolveText(MaxRequestDelayMilliseconds, values, fallback);
            if (int.TryParse(minText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minDelay)
                && int.TryParse(maxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxDelay)
                && maxDelay < minDelay)
            {
                string message = "Must be at least the minimum delay (" + minDelay.ToString(CultureInfo.InvariantCulture) + " ms).";
                errors.Add(new InstanceSettingError(MaxRequestDelayMilliseconds, message));
                if (values.ContainsKey(MinRequestDelayMilliseconds) && !values.ContainsKey(MaxRequestDelayMilliseconds))
                {
                    errors.Add(new InstanceSettingError(MinRequestDelayMilliseconds, "Must be at most the maximum delay (" + maxDelay.ToString(CultureInfo.InvariantCulture) + " ms)."));
                }
            }
        }

        return errors;
    }

    /// <summary>Reads the raw value of a setting from the bound options.</summary>
    /// <param name="options">The bound options.</param>
    /// <param name="key">The setting key.</param>
    /// <returns>The value as text.</returns>
    public static string GetRawValue(MailBridgeOptions options, string key)
    {
        ArgumentNullException.ThrowIfNull(options);
        return key switch
        {
            IntervalSeconds => options.Synchronization.IntervalSeconds.ToString(CultureInfo.InvariantCulture),
            QuickPollSeconds => options.Synchronization.QuickPollSeconds.ToString(CultureInfo.InvariantCulture),
            InitialWindowDays => options.Synchronization.InitialWindowDays.ToString(CultureInfo.InvariantCulture),
            MaxConsecutiveFailures => options.Synchronization.MaxConsecutiveFailures.ToString(CultureInfo.InvariantCulture),
            MaxRequestsPerMinute => options.Synchronization.MaxRequestsPerMinute.ToString(CultureInfo.InvariantCulture),
            MinRequestDelayMilliseconds => options.Synchronization.MinRequestDelayMilliseconds.ToString(CultureInfo.InvariantCulture),
            MaxRequestDelayMilliseconds => options.Synchronization.MaxRequestDelayMilliseconds.ToString(CultureInfo.InvariantCulture),
            MaxBackfillRequestsPerHour => options.Synchronization.MaxBackfillRequestsPerHour.ToString(CultureInfo.InvariantCulture),
            MaxConcurrentBrowsers => options.Browser.MaxConcurrentBrowsers.ToString(CultureInfo.InvariantCulture),
            OperationTimeoutSeconds => options.Browser.OperationTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            SmtpMaxMessageSizeBytes => options.Smtp.MaxMessageSizeBytes.ToString(CultureInfo.InvariantCulture),
            LogMinimumLevel => options.Log.MinimumLevel ?? string.Empty,
            BackupDirectory => options.Backup.Directory ?? string.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown setting key."),
        };
    }

    /// <summary>Writes a normalized value into the bound options.</summary>
    /// <param name="options">The bound options.</param>
    /// <param name="key">The setting key.</param>
    /// <param name="value">The normalized value.</param>
    public static void SetValue(MailBridgeOptions options, string key, string value)
    {
        ArgumentNullException.ThrowIfNull(options);
        switch (key)
        {
            case IntervalSeconds:
                options.Synchronization.IntervalSeconds = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case QuickPollSeconds:
                options.Synchronization.QuickPollSeconds = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case InitialWindowDays:
                options.Synchronization.InitialWindowDays = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case MaxConsecutiveFailures:
                options.Synchronization.MaxConsecutiveFailures = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case MaxRequestsPerMinute:
                options.Synchronization.MaxRequestsPerMinute = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case MinRequestDelayMilliseconds:
                options.Synchronization.MinRequestDelayMilliseconds = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case MaxRequestDelayMilliseconds:
                options.Synchronization.MaxRequestDelayMilliseconds = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case MaxBackfillRequestsPerHour:
                options.Synchronization.MaxBackfillRequestsPerHour = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case MaxConcurrentBrowsers:
                options.Browser.MaxConcurrentBrowsers = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case OperationTimeoutSeconds:
                options.Browser.OperationTimeoutSeconds = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case SmtpMaxMessageSizeBytes:
                options.Smtp.MaxMessageSizeBytes = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case LogMinimumLevel:
                options.Log.MinimumLevel = value;
                break;
            case BackupDirectory:
                options.Backup.Directory = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown setting key.");
        }
    }

    /// <summary>Returns the canonical values of every editable setting from the bound options.</summary>
    /// <param name="options">The bound options.</param>
    /// <returns>The values keyed by setting key.</returns>
    public static IReadOnlyDictionary<string, string> EffectiveValues(MailBridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (InstanceSettingDescriptor descriptor in _all)
        {
            string raw = GetRawValue(options, descriptor.Key);
            values[descriptor.Key] = TryNormalize(descriptor, raw, out string normalized, out _)
                ? normalized
                : raw.Trim();
        }

        return values;
    }

    /// <summary>
    /// Checks every editable setting against the bound options and replaces invalid ones with their code
    /// default, so a bad environment override or hand-edited file cannot stop the service.
    /// </summary>
    /// <param name="options">The bound options, updated in place.</param>
    /// <returns>A description of each setting that had to be replaced.</returns>
    public static IReadOnlyList<string> Sanitize(MailBridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        List<string> warnings = [];
        Dictionary<string, string?> values = new(StringComparer.Ordinal);
        foreach (InstanceSettingDescriptor descriptor in _all)
        {
            string raw = GetRawValue(options, descriptor.Key);
            values[descriptor.Key] = raw;
            if (!TryNormalize(descriptor, raw, out string normalized, out string? error))
            {
                SetValue(options, descriptor.Key, descriptor.FallbackDefault);
                warnings.Add("The setting " + descriptor.Key + " has an invalid value (" + error + "); using "
                    + (descriptor.FallbackDefault.Length == 0 ? "the default" : descriptor.FallbackDefault) + ".");
            }
            else if (!string.Equals(raw, normalized, StringComparison.Ordinal))
            {
                SetValue(options, descriptor.Key, normalized);
            }
        }

        string minText = GetRawValue(options, MinRequestDelayMilliseconds);
        string maxText = GetRawValue(options, MaxRequestDelayMilliseconds);
        if (int.TryParse(minText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minDelay)
            && int.TryParse(maxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxDelay)
            && maxDelay < minDelay)
        {
            SetValue(options, MaxRequestDelayMilliseconds, minDelay.ToString(CultureInfo.InvariantCulture));
            warnings.Add("The setting " + MaxRequestDelayMilliseconds + " was smaller than the minimum delay; using "
                + minDelay.ToString(CultureInfo.InvariantCulture) + " ms.");
        }

        return warnings;
    }

    /// <summary>Computes the fingerprint of the settings the sync service reads at start.</summary>
    /// <param name="options">The bound options.</param>
    /// <returns>A lowercase hexadecimal SHA-256 over the canonical service settings.</returns>
    public static string ComputeFingerprint(MailBridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        IReadOnlyDictionary<string, string> values = EffectiveValues(options);
        StringBuilder canonical = new();
        foreach (InstanceSettingDescriptor descriptor in _all)
        {
            if (!descriptor.ServiceApplied)
            {
                continue;
            }

            canonical.Append(descriptor.Key).Append('=').Append(values[descriptor.Key]).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    /// <summary>
    /// Resolves the backup folder from its configured value and checks it cannot overlap the data,
    /// database, messages, profiles, logs, secrets or certificates paths.
    /// </summary>
    /// <param name="configured">The configured value; empty uses <c>&lt;data-dir&gt;/backups</c>.</param>
    /// <param name="paths">The resolved instance paths the backup folder must not overlap.</param>
    /// <param name="error">Why the value is not accepted, when it is not.</param>
    /// <returns>The absolute backup folder, or null when the value is not accepted.</returns>
    public static string? ResolveBackupDirectory(
        string? configured,
        MailBridgePaths paths,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return ResolveBackupDirectory(
            configured,
            paths.DataDirectory,
            paths.MessagesDirectory,
            paths.ProfilesDirectory,
            out error,
            paths.LogsDirectory,
            paths.DatabasePath);
    }

    /// <summary>
    /// Resolves the backup folder from its configured value and checks it cannot overlap the data,
    /// database, messages, profiles, logs, secrets or certificates paths.
    /// </summary>
    /// <param name="configured">The configured value; empty uses <c>&lt;data-dir&gt;/backups</c>.</param>
    /// <param name="dataDirectory">The data directory.</param>
    /// <param name="messagesDirectory">The message bytes directory.</param>
    /// <param name="profilesDirectory">The browser profiles directory.</param>
    /// <param name="error">Why the value is not accepted, when it is not.</param>
    /// <param name="logsDirectory">The log directory, or null for <c>&lt;data-dir&gt;/logs</c>.</param>
    /// <param name="databasePath">The database file, or null for <c>&lt;data-dir&gt;/mailbridge.db</c>.</param>
    /// <returns>The absolute backup folder, or null when the value is not accepted.</returns>
    public static string? ResolveBackupDirectory(
        string? configured,
        string dataDirectory,
        string messagesDirectory,
        string profilesDirectory,
        out string? error,
        string? logsDirectory = null,
        string? databasePath = null)
    {
        error = null;
        string root = NormalizePath(dataDirectory);
        string text = configured?.Trim() ?? string.Empty;
        string resolved;
        try
        {
            string combined = text.Length == 0
                ? Path.Combine(root, "backups")
                : Path.IsPathRooted(text)
                    ? text
                    : Path.Combine(root, text);
            resolved = NormalizePath(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "The backup folder is not a valid path.";
            return null;
        }

        if (string.Equals(resolved, root, Compare))
        {
            error = "The backup folder cannot be the data directory itself.";
            return null;
        }

        // A backup folder that contains the data directory is as dangerous as one inside it:
        // migrating or cleaning it could touch the live store.
        if (IsSameOrUnder(root, resolved))
        {
            error = "The backup folder cannot contain the data directory.";
            return null;
        }

        string resolvedMessages = NormalizePath(messagesDirectory);
        string resolvedProfiles = NormalizePath(profilesDirectory);
        string resolvedLogs = string.IsNullOrWhiteSpace(logsDirectory)
            ? Path.Combine(root, "logs")
            : NormalizePath(logsDirectory);
        string resolvedDatabase = string.IsNullOrWhiteSpace(databasePath)
            ? Path.Combine(root, "mailbridge.db")
            : Path.GetFullPath(databasePath);

        // The default locations inside the data directory stay protected even when a custom path
        // outside it is configured for the same kind of data, so neither layout can be clobbered.
        (string Path, string Label)[] protectedDirectories =
        [
            (Path.Combine(root, "messages"), "messages"),
            (Path.Combine(root, "profiles"), "browser profiles"),
            (Path.Combine(root, "logs"), "logs"),
            (Path.Combine(root, "secrets"), "secrets"),
            (Path.Combine(root, "certs"), "certificates"),
            (resolvedMessages, "messages"),
            (resolvedProfiles, "browser profiles"),
            (resolvedLogs, "logs"),
        ];

        foreach ((string protectedPath, string label) in protectedDirectories)
        {
            string directory = NormalizePath(protectedPath);
            if (string.Equals(resolved, directory, Compare))
            {
                error = "The backup folder cannot be the " + label + " folder.";
                return null;
            }

            if (IsSameOrUnder(resolved, directory))
            {
                error = "The backup folder cannot be inside the " + label + " folder.";
                return null;
            }

            if (IsSameOrUnder(directory, resolved))
            {
                error = "The backup folder cannot contain the " + label + " folder.";
                return null;
            }
        }

        if (IsSameOrUnder(resolvedDatabase, resolved))
        {
            error = "The backup folder cannot contain the database file.";
            return null;
        }

        return resolved;
    }

    private static string NormalizePath(string path)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    /// <summary>Whether a path is the same as, or inside, a directory.</summary>
    /// <param name="path">The path to test.</param>
    /// <param name="directory">The containing directory.</param>
    /// <returns>True when the path equals the directory or is below it.</returns>
    public static bool IsSameOrUnder(string path, string directory)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(fullPath, fullDirectory, Compare))
        {
            return true;
        }

        string prefix = fullDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? fullDirectory
            : fullDirectory + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, Compare);
    }

    private static StringComparison Compare => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string ResolveText(
        string key,
        IReadOnlyDictionary<string, string?> values,
        IReadOnlyDictionary<string, string?>? fallback)
    {
        if (values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }

        if (fallback is not null && fallback.TryGetValue(key, out string? fallbackValue) && !string.IsNullOrWhiteSpace(fallbackValue))
        {
            return fallbackValue.Trim();
        }

        return Find(key)?.FallbackDefault ?? string.Empty;
    }
}

/// <summary>
/// Reads and writes <c>&lt;data-dir&gt;/settings.json</c>. The file has the same shape as
/// <c>appsettings.json</c> (a <c>MailBridge</c> root) and holds only the keys the operator has changed.
/// </summary>
public sealed class InstanceSettingsFile
{
    private const string RootSection = "MailBridge";

    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        WriteIndented = true,
    };

    private readonly object _gate = new();

    /// <summary>Creates a reader and writer for a data directory.</summary>
    /// <param name="dataDirectory">The data directory holding <c>settings.json</c>.</param>
    public InstanceSettingsFile(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        Path = System.IO.Path.Combine(System.IO.Path.GetFullPath(dataDirectory), "settings.json");
    }

    /// <summary>The absolute path of the settings file.</summary>
    public string Path { get; }

    /// <summary>Whether the settings file exists.</summary>
    public bool Exists => File.Exists(Path);

    /// <summary>Reads the stored values of the editable settings, ignoring keys outside the catalogue.</summary>
    /// <returns>The stored values keyed by setting key; keys not stored are omitted.</returns>
    /// <exception cref="InstanceSettingsException">The file cannot be read or is not valid JSON.</exception>
    public IReadOnlyDictionary<string, string?> ReadValues()
    {
        Dictionary<string, string?> values = new(StringComparer.Ordinal);
        if (!File.Exists(Path))
        {
            return values;
        }

        JsonObject root = ReadRoot();
        if (!TryGetProperty(root, RootSection, out JsonNode? sectionNode) || sectionNode is not JsonObject mailBridge)
        {
            return values;
        }

        foreach (InstanceSettingDescriptor descriptor in InstanceSettingsCatalog.All)
        {
            string[] segments = descriptor.Key.Split(':');
            JsonObject? current = mailBridge;
            JsonNode? node = null;
            bool found = true;
            foreach (string segment in segments)
            {
                if (current is null || !TryGetProperty(current, segment, out node))
                {
                    found = false;
                    break;
                }

                current = node as JsonObject;
            }

            if (!found || node is null)
            {
                continue;
            }

            if (node is JsonValue value)
            {
                if (value.TryGetValue(out string? text))
                {
                    values[descriptor.Key] = text;
                }
                else if (value.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    values[descriptor.Key] = node.ToJsonString();
                }
            }
        }

        return values;
    }

    /// <summary>
    /// Applies changes to the settings file atomically. A null value removes the key from the file so the
    /// setting falls back to the configuration files and code default below it.
    /// </summary>
    /// <param name="changes">The values to store or remove, keyed by setting key.</param>
    /// <param name="replaceExisting">
    /// Whether to discard the existing file contents first, so a file that was ignored as invalid is
    /// replaced with only the changes instead of keeping its broken keys.
    /// </param>
    /// <exception cref="InstanceSettingsException">The key is not editable, or the file cannot be written.</exception>
    public void ApplyChanges(IReadOnlyDictionary<string, string?> changes, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(changes);
        lock (_gate)
        {
            JsonObject root;
            if (replaceExisting)
            {
                root = [];
            }
            else
            {
                try
                {
                    root = ReadRoot();
                }
                catch (InstanceSettingsException)
                {
                    root = [];
                }
            }

            if (!TryGetProperty(root, RootSection, out JsonNode? sectionNode))
            {
                sectionNode = new JsonObject();
                root[RootSection] = sectionNode;
            }

            if (sectionNode is not JsonObject mailBridge)
            {
                mailBridge = new JsonObject();
                root[RootSection] = mailBridge;
            }

            foreach (KeyValuePair<string, string?> change in changes)
            {
                InstanceSettingDescriptor? descriptor = InstanceSettingsCatalog.Find(change.Key);
                if (descriptor is null)
                {
                    throw new InstanceSettingsException("The setting '" + change.Key + "' is not editable.");
                }

                string[] segments = descriptor.Key.Split(':');
                JsonObject current = mailBridge;
                for (int i = 0; i < segments.Length - 1; i++)
                {
                    if (!TryGetProperty(current, segments[i], out JsonNode? child) || child is not JsonObject childObject)
                    {
                        childObject = new JsonObject();
                        SetProperty(current, segments[i], childObject);
                    }

                    current = childObject;
                }

                string name = segments[^1];
                if (change.Value is null)
                {
                    RemoveProperty(current, name);
                }
                else if (descriptor.Kind == SettingKind.Integer)
                {
                    if (!int.TryParse(change.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
                    {
                        throw new InstanceSettingsException("The setting '" + descriptor.Key + "' must be a whole number.");
                    }

                    SetProperty(current, name, JsonValue.Create(number));
                }
                else
                {
                    SetProperty(current, name, JsonValue.Create(change.Value));
                }
            }

            // Drop section objects that became empty so the file only lists keys that are set.
            RemoveEmptySections(mailBridge);
            if (mailBridge.Count == 0)
            {
                root.Remove(RootSection);
            }

            string? directory = System.IO.Path.GetDirectoryName(Path);
            string temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(temporary, root.ToJsonString(_writeOptions));
                File.Move(temporary, Path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    // Best effort cleanup; the original failure is more important.
                }

                throw new InstanceSettingsException("The settings file could not be written: " + ex.Message, ex);
            }
        }
    }

    private JsonObject ReadRoot()
    {
        if (!File.Exists(Path))
        {
            return [];
        }

        string json;
        try
        {
            json = File.ReadAllText(Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InstanceSettingsException("The settings file could not be read: " + ex.Message, ex);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            JsonNode? node = JsonNode.Parse(json);
            if (node is null)
            {
                return [];
            }

            if (node is not JsonObject root)
            {
                throw new InstanceSettingsException("The settings file must contain a JSON object.");
            }

            return root;
        }
        catch (JsonException ex)
        {
            throw new InstanceSettingsException("The settings file is not valid JSON: " + ex.Message, ex);
        }
    }

    private static bool TryGetProperty(JsonObject value, string name, out JsonNode? node)
    {
        foreach (KeyValuePair<string, JsonNode?> property in value)
        {
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                node = property.Value;
                return true;
            }
        }

        node = null;
        return false;
    }

    private static void SetProperty(JsonObject value, string name, JsonNode? node)
    {
        string? existing = null;
        foreach (KeyValuePair<string, JsonNode?> property in value)
        {
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                existing = property.Key;
                break;
            }
        }

        value[existing ?? name] = node;
    }

    private static void RemoveProperty(JsonObject value, string name)
    {
        string? existing = null;
        foreach (KeyValuePair<string, JsonNode?> property in value)
        {
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                existing = property.Key;
                break;
            }
        }

        if (existing is not null)
        {
            value.Remove(existing);
        }
    }

    private static void RemoveEmptySections(JsonObject mailBridge)
    {
        List<string> empty = [];
        foreach (KeyValuePair<string, JsonNode?> property in mailBridge)
        {
            if (property.Value is JsonObject child && child.Count == 0)
            {
                empty.Add(property.Key);
            }
        }

        foreach (string key in empty)
        {
            mailBridge.Remove(key);
        }
    }
}
