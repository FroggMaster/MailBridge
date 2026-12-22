using System.Globalization;
using System.Text;

namespace MailBridge.Core.Logging;

/// <summary>The log format the specification asks for.</summary>
/// <remarks>
/// <c>yyyy-MM-dd HH:mm:ss.fff [PID:TID] [LEVEL] [Category] Message</c>
/// </remarks>
public static class MailBridgeLog
{
    private static readonly object Gate = new();

    /// <summary>The minimum severity written. Debug shows everything; the default.</summary>
    public static LogLevel MinimumLevel { get; set; } = LogLevel.Debug;

    /// <summary>Parses a level name, returning Debug when the value is missing or not recognised.</summary>
    /// <param name="value">The level name, case insensitive.</param>
    /// <returns>The parsed level, or <see cref="LogLevel.Debug"/>.</returns>
    public static LogLevel ParseLevel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return LogLevel.Debug;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "trace" => LogLevel.Trace,
            "debug" => LogLevel.Debug,
            "info" or "information" => LogLevel.Info,
            "warn" or "warning" => LogLevel.Warning,
            "error" => LogLevel.Error,
            "critical" or "fatal" => LogLevel.Critical,
            _ => LogLevel.Debug,
        };
    }

    /// <summary>Writes a line to the console and, when configured, to the log file.</summary>
    /// <param name="level">The severity.</param>
    /// <param name="category">The category, for example <c>Sync</c>.</param>
    /// <param name="message">The message. It must never contain a credential.</param>
    /// <param name="properties">Structured properties, written as key and value pairs.</param>
    public static void Write(LogLevel level, string category, string message, IReadOnlyDictionary<string, object?>? properties = null)
    {
        if (level < MinimumLevel)
        {
            return;
        }

        string line = Format(level, category, message, properties);
        lock (Gate)
        {
            Console.Out.WriteLine(line);
            LogFile?.WriteLine(line);
            LogFile?.Flush();
        }
    }

    /// <summary>Where the log file is written, when one is configured.</summary>
    public static StreamWriter? LogFile { get; set; }

    /// <summary>Formats one line in the required shape.</summary>
    public static string Format(LogLevel level, string category, string message, IReadOnlyDictionary<string, object?>? properties = null)
    {
        StringBuilder builder = new();
        builder.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        builder.Append(" [").Append(Environment.ProcessId).Append(':').Append(Environment.CurrentManagedThreadId).Append("] ");
        builder.Append('[').Append(level.ToString().ToUpperInvariant()).Append("] ");
        builder.Append('[').Append(category).Append("] ");
        builder.Append(message);

        if (properties is not null && properties.Count > 0)
        {
            builder.Append(" {");
            bool first = true;
            foreach (KeyValuePair<string, object?> property in properties)
            {
                if (!first)
                {
                    builder.Append(", ");
                }

                first = false;
                builder.Append(property.Key).Append('=').Append(property.Value);
            }

            builder.Append('}');
        }

        return builder.ToString();
    }

    /// <summary>Writes an informational line.</summary>
    public static void Info(string category, string message, IReadOnlyDictionary<string, object?>? properties = null)
        => Write(LogLevel.Info, category, message, properties);

    /// <summary>Writes a warning line.</summary>
    public static void Warn(string category, string message, IReadOnlyDictionary<string, object?>? properties = null)
        => Write(LogLevel.Warning, category, message, properties);

    /// <summary>Writes an error line.</summary>
    public static void Error(string category, string message, IReadOnlyDictionary<string, object?>? properties = null)
        => Write(LogLevel.Error, category, message, properties);

    /// <summary>Writes a debug line.</summary>
    public static void Debug(string category, string message, IReadOnlyDictionary<string, object?>? properties = null)
        => Write(LogLevel.Debug, category, message, properties);
}

/// <summary>The severities the application logs.</summary>
public enum LogLevel
{
    /// <summary>Detailed tracing.</summary>
    Trace,

    /// <summary>Diagnostic detail.</summary>
    Debug,

    /// <summary>Normal progress.</summary>
    Info,

    /// <summary>Something unexpected that did not stop the operation.</summary>
    Warning,

    /// <summary>An operation failed.</summary>
    Error,

    /// <summary>The service cannot continue.</summary>
    Critical,
}
