using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailBridge.Core.Configuration;

/// <summary>How the data directory was chosen when an entry point resolved it.</summary>
public enum DataDirectorySource
{
    /// <summary>The <c>--data-dir</c> command line option.</summary>
    Argument,

    /// <summary>The <c>MAILBRIDGE_DATA_DIR</c> environment variable.</summary>
    Environment,

    /// <summary>The per-user pointer file written when the data directory is moved.</summary>
    Pointer,

    /// <summary>The platform default location.</summary>
    Default,
}

/// <summary>The result of resolving the data directory, with the source that decided it.</summary>
/// <param name="DataDirectory">The absolute data directory path.</param>
/// <param name="Source">How the directory was chosen.</param>
/// <param name="PreviouslyUsedDirectory">The directory recorded as the previous one after a move, when the pointer has one.</param>
public sealed record DataDirectoryResolution(
    string DataDirectory,
    DataDirectorySource Source,
    string? PreviouslyUsedDirectory);

/// <summary>
/// The per-user pointer file that records the data directory after a move. It lives outside the data directory
/// so that every entry point can find the current location after the old directory is deleted.
/// </summary>
public sealed class DataDirectoryPointer
{
    /// <summary>The pointer file name inside the per-user configuration folder.</summary>
    public const string FileName = "data-directory.json";

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The data directory the pointer points at.</summary>
    public string? DataDirectory { get; set; }

    /// <summary>The directory the instance used before the last move, kept until it is cleaned up.</summary>
    public string? PreviousDataDirectory { get; set; }

    /// <summary>When the last move was recorded.</summary>
    public DateTimeOffset? MigratedUtc { get; set; }

    /// <summary>The pointer file path for the current user and platform.</summary>
    /// <returns>The absolute pointer file path.</returns>
    public static string DefaultPath()
    {
        string directory;
        if (OperatingSystem.IsWindows())
        {
            directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "MailBridge");
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
            {
                home = Environment.GetEnvironmentVariable("HOME") ?? ".";
            }

            string? xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            directory = !string.IsNullOrWhiteSpace(xdgConfigHome)
                ? Path.Combine(xdgConfigHome, "mailbridge")
                : Path.Combine(home, ".config", "mailbridge");
        }

        return Path.Combine(directory, FileName);
    }

    /// <summary>Reads the pointer file, or returns null when it does not exist or cannot be read.</summary>
    /// <param name="pointerPath">The pointer file path, or null for <see cref="DefaultPath"/>.</param>
    /// <returns>The pointer, or null.</returns>
    public static DataDirectoryPointer? Read(string? pointerPath = null)
    {
        string path = pointerPath ?? DefaultPath();
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            string json = File.ReadAllText(path);
            DataDirectoryPointer? pointer = JsonSerializer.Deserialize<DataDirectoryPointer>(json, _json);
            return pointer is null || (string.IsNullOrWhiteSpace(pointer.DataDirectory) && string.IsNullOrWhiteSpace(pointer.PreviousDataDirectory))
                ? null
                : pointer;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Writes the pointer file atomically, replacing an existing one.</summary>
    /// <param name="pointer">The pointer to write.</param>
    /// <param name="pointerPath">The pointer file path, or null for <see cref="DefaultPath"/>.</param>
    public static void Write(DataDirectoryPointer pointer, string? pointerPath = null)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        string path = pointerPath ?? DefaultPath();
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(pointer, _json);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort cleanup; the original failure is more important.
            }

            throw;
        }
    }

    /// <summary>Clears the recorded previous directory while keeping the current one, deleting the file when nothing remains.</summary>
    /// <param name="pointerPath">The pointer file path, or null for <see cref="DefaultPath"/>.</param>
    /// <returns>The updated pointer, or null when the pointer file was removed.</returns>
    public static DataDirectoryPointer? ClearPreviousDirectory(string? pointerPath = null)
    {
        string path = pointerPath ?? DefaultPath();
        DataDirectoryPointer? pointer = Read(path);
        if (pointer is null)
        {
            return null;
        }

        pointer.PreviousDataDirectory = null;
        if (string.IsNullOrWhiteSpace(pointer.DataDirectory))
        {
            TryDelete(path);
            return null;
        }

        Write(pointer, path);
        return pointer;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort removal of an otherwise empty pointer file.
        }
    }
}
