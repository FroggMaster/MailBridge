namespace MailBridge.Core.Configuration;

/// <summary>
/// The directories and files the service, the command line and the protocol self checks work in, resolved
/// the same way everywhere so that every entry point opens the same store.
/// </summary>
/// <param name="DataDirectory">The root directory.</param>
/// <param name="DatabasePath">The metadata database file.</param>
/// <param name="MessagesDirectory">The directory the stored message bytes live in.</param>
/// <param name="LogsDirectory">The directory the log files live in.</param>
/// <param name="ProfilesDirectory">The directory the browser profiles live in.</param>
public sealed record MailBridgePaths(
    string DataDirectory,
    string DatabasePath,
    string MessagesDirectory,
    string LogsDirectory,
    string ProfilesDirectory)
{
    /// <summary>The environment variable that can point every entry point at a data directory.</summary>
    public const string DataDirectoryEnvironmentVariable = "MAILBRIDGE_DATA_DIR";

    /// <summary>The command line option that overrides the data directory.</summary>
    public const string DataDirectoryOption = "--data-dir";

    /// <summary>Resolves the paths from the options and an optional data directory override.</summary>
    /// <param name="options">The bound configuration.</param>
    /// <param name="overrideDataDirectory">The data directory to use instead of the platform default.</param>
    /// <returns>The resolved paths, with every directory created when the options ask for it.</returns>
    public static MailBridgePaths Resolve(MailBridgeOptions options, string? overrideDataDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        string dataDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(overrideDataDirectory) ? DefaultDataDirectory() : overrideDataDirectory);
        string databasePath = Path.GetFullPath(
            string.IsNullOrWhiteSpace(options.Storage.Path) ? Path.Combine(dataDirectory, "mailbridge.db") : options.Storage.Path);
        string messagesDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(options.Messages.Path) ? Path.Combine(dataDirectory, "messages") : options.Messages.Path);
        string logsDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(options.Logs.Path) ? Path.Combine(dataDirectory, "logs") : options.Logs.Path);
        string profilesDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(options.Browser.ProfileRoot) ? Path.Combine(dataDirectory, "profiles") : options.Browser.ProfileRoot);

        MailBridgePaths paths = new(dataDirectory, databasePath, messagesDirectory, logsDirectory, profilesDirectory);
        paths.EnsureDirectories(options);
        return paths;
    }

    /// <summary>Creates the directories the configuration asks for.</summary>
    /// <param name="options">The bound configuration.</param>
    public void EnsureDirectories(MailBridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        Ensure(DataDirectory, true);
        Ensure(Path.GetDirectoryName(DatabasePath) ?? DataDirectory, true);
        Ensure(MessagesDirectory, options.Messages.CreateIfMissing);
        Ensure(LogsDirectory, options.Logs.CreateIfMissing);
        Ensure(ProfilesDirectory, true);
    }

    /// <summary>The data directory the platform uses when nothing overrides it.</summary>
    /// <returns>The absolute directory path.</returns>
    public static string DefaultDataDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MailBridge");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? ".";
        }

        string? xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdgDataHome))
        {
            return Path.Combine(xdgDataHome, "mailbridge");
        }

        return Path.Combine(home, ".local", "share", "mailbridge");
    }

    /// <summary>Finds the data directory option among the command line arguments.</summary>
    /// <param name="args">The command line arguments.</param>
    /// <returns>
    /// The directory named by <c>--data-dir &lt;dir&gt;</c> or <c>--data-dir=&lt;dir&gt;</c>, or null when
    /// it is not present.
    /// </returns>
    public static string? FindDataDirectoryArgument(string[] args)
    {
        if (args is null)
        {
            return null;
        }

        string prefix = DataDirectoryOption + "=";
        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (string.Equals(argument, DataDirectoryOption, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length)
                {
                    return args[i + 1];
                }

                continue;
            }

            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return argument[prefix.Length..];
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the data directory and reports how it was chosen: the <c>--data-dir</c> option, the
    /// <c>MAILBRIDGE_DATA_DIR</c> environment variable, the per-user pointer file written after a move, or
    /// the platform default.
    /// </summary>
    /// <param name="args">The command line arguments, which may contain <c>--data-dir</c>.</param>
    /// <param name="pointerPath">The pointer file path, or null for the per-user default.</param>
    /// <returns>The resolved data directory and its source.</returns>
    public static DataDirectoryResolution ResolveDataDirectoryWithSource(string[] args, string? pointerPath = null)
    {
        string? fromArguments = FindDataDirectoryArgument(args);
        if (!string.IsNullOrWhiteSpace(fromArguments))
        {
            return new DataDirectoryResolution(Path.GetFullPath(fromArguments), DataDirectorySource.Argument, null);
        }

        string? fromEnvironment = Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return new DataDirectoryResolution(Path.GetFullPath(fromEnvironment), DataDirectorySource.Environment, null);
        }

        DataDirectoryPointer? pointer = DataDirectoryPointer.Read(pointerPath);
        if (!string.IsNullOrWhiteSpace(pointer?.DataDirectory))
        {
            string? previous = string.IsNullOrWhiteSpace(pointer.PreviousDataDirectory)
                ? null
                : Path.GetFullPath(pointer.PreviousDataDirectory);
            return new DataDirectoryResolution(Path.GetFullPath(pointer.DataDirectory), DataDirectorySource.Pointer, previous);
        }

        return new DataDirectoryResolution(DefaultDataDirectory(), DataDirectorySource.Default, null);
    }

    /// <summary>Resolves the data directory from the command line, the environment, the per-user pointer or the platform default.</summary>
    /// <param name="args">The command line arguments, which may contain <c>--data-dir</c>.</param>
    /// <returns>The absolute data directory path.</returns>
    public static string ResolveDataDirectory(string[] args)
    {
        return ResolveDataDirectoryWithSource(args).DataDirectory;
    }

    private static void Ensure(string directory, bool create)
    {
        if (create && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
