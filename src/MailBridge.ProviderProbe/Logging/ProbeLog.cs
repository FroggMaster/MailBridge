using System.Globalization;

namespace MailBridge.ProviderProbe.Logging;

/// <summary>
/// Severity levels written by <see cref="ProbeLog"/>.
/// </summary>
public enum ProbeLogLevel
{
    /// <summary>
    /// Detailed diagnostic information, disabled by default unless <see cref="ProbeLog.MinimumLevel"/> allows it.
    /// </summary>
    Debug,

    /// <summary>
    /// Normal operational progress information.
    /// </summary>
    Info,

    /// <summary>
    /// A recoverable problem or something the operator should notice.
    /// </summary>
    Warn,

    /// <summary>
    /// A failure that prevents part of the requested operation from completing.
    /// </summary>
    Error,
}

/// <summary>
/// Minimal structured console logger. Every line has the form
/// <c>yyyy-MM-dd HH:mm:ss.fff [PID:TID] [LEVEL] [Category] Message</c> and is written to standard error,
/// leaving standard output free for command results and reports.
/// </summary>
public static class ProbeLog
{
    private static readonly object _sync = new();
    private static readonly TextWriter _output = Console.Error;

    /// <summary>
    /// Gets or sets the minimum severity that is emitted. Defaults to <see cref="ProbeLogLevel.Info"/>.
    /// </summary>
    public static ProbeLogLevel MinimumLevel { get; set; } = ProbeLogLevel.Info;

    /// <summary>
    /// Writes a debug message for the given category.
    /// </summary>
    /// <param name="category">Log category, for example <c>Probe</c> or <c>Capture</c>.</param>
    /// <param name="message">Message text.</param>
    public static void Debug(string category, string message) => Write(ProbeLogLevel.Debug, category, message);

    /// <summary>
    /// Writes an informational message for the given category.
    /// </summary>
    /// <param name="category">Log category, for example <c>Probe</c> or <c>Capture</c>.</param>
    /// <param name="message">Message text.</param>
    public static void Info(string category, string message) => Write(ProbeLogLevel.Info, category, message);

    /// <summary>
    /// Writes a warning for the given category.
    /// </summary>
    /// <param name="category">Log category, for example <c>Probe</c> or <c>Capture</c>.</param>
    /// <param name="message">Message text.</param>
    public static void Warn(string category, string message) => Write(ProbeLogLevel.Warn, category, message);

    /// <summary>
    /// Writes an error for the given category.
    /// </summary>
    /// <param name="category">Log category, for example <c>Probe</c> or <c>Capture</c>.</param>
    /// <param name="message">Message text.</param>
    public static void Error(string category, string message) => Write(ProbeLogLevel.Error, category, message);

    /// <summary>
    /// Writes a message at the given level if it passes <see cref="MinimumLevel"/>.
    /// </summary>
    /// <param name="level">Severity of the message.</param>
    /// <param name="category">Log category.</param>
    /// <param name="message">Message text.</param>
    public static void Write(ProbeLogLevel level, string category, string message)
    {
        if (level < MinimumLevel)
        {
            return;
        }

        string line = Format(level, category, message, DateTimeOffset.Now, Environment.ProcessId, Environment.CurrentManagedThreadId);
        lock (_sync)
        {
            _output.WriteLine(line);
            _output.Flush();
        }
    }

    /// <summary>
    /// Formats a single log line in the project format.
    /// </summary>
    /// <param name="level">Severity of the message.</param>
    /// <param name="category">Log category.</param>
    /// <param name="message">Message text. Line breaks are collapsed to <c> | </c> so each record stays on one line.</param>
    /// <param name="timestamp">Local timestamp to render.</param>
    /// <param name="processId">Process identifier.</param>
    /// <param name="threadId">Managed thread identifier.</param>
    /// <returns>The formatted log line.</returns>
    public static string Format(ProbeLogLevel level, string category, string message, DateTimeOffset timestamp, int processId, int threadId)
    {
        string singleLine = (message ?? string.Empty)
            .Replace("\r\n", " | ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace("\n", " | ", StringComparison.Ordinal);
        string stamp = timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        string levelText = LevelToText(level);
        return $"{stamp} [{processId}:{threadId}] [{levelText}] [{category}] {singleLine}";
    }

    /// <summary>
    /// Gets the short uppercase text used for a log level.
    /// </summary>
    /// <param name="level">Severity level.</param>
    /// <returns>One of <c>DEBUG</c>, <c>INFO</c>, <c>WARN</c> or <c>ERROR</c>.</returns>
    public static string LevelToText(ProbeLogLevel level) => level switch
    {
        ProbeLogLevel.Debug => "DEBUG",
        ProbeLogLevel.Info => "INFO",
        ProbeLogLevel.Warn => "WARN",
        ProbeLogLevel.Error => "ERROR",
        _ => "INFO",
    };
}
