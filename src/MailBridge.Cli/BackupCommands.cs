using System.Globalization;
using System.Text.Json;
using MailBridge.Application;
using MailBridge.Core.Configuration;
using MailBridge.Storage;

namespace MailBridge.Cli;

/// <summary>The backup, restore and verify commands.</summary>
internal static class BackupCommands
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;

    /// <summary>Runs a <c>backup</c> subcommand.</summary>
    /// <param name="options">The bound configuration.</param>
    /// <param name="paths">The resolved data directory layout.</param>
    /// <param name="args">The arguments after <c>backup</c>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(
        MailBridgeOptions options,
        MailBridgePaths paths,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("error: backup requires a subcommand: create, restore or verify.");
            return ExitUsage;
        }

        string subcommand = args[0].ToLowerInvariant();
        BackupManager manager = new(paths.DataDirectory, paths.DatabasePath, paths.MessagesDirectory);
        switch (subcommand)
        {
            case "create":
                return await CreateAsync(manager, paths, args[1..], cancellationToken).ConfigureAwait(false);

            case "restore":
                return await RestoreAsync(manager, options, paths, args[1..], cancellationToken).ConfigureAwait(false);

            case "verify":
                return await VerifyAsync(manager, args[1..], cancellationToken).ConfigureAwait(false);

            default:
                Console.Error.WriteLine("error: unknown backup subcommand '" + args[0] + "'.");
                return ExitUsage;
        }
    }

    private static async Task<int> CreateAsync(
        BackupManager manager,
        MailBridgePaths paths,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!TryParseArchiveArguments(args, allowIncludeSecrets: true, allowIncludeSettings: true, out string? archive, out bool force, out bool includeSecrets, out bool includeSettings))
        {
            Console.Error.WriteLine("error: usage: backup create <archive.zip> [--force] [--include-secrets] [--include-settings].");
            return ExitUsage;
        }

        // Make sure a data directory that has never been opened still produces a valid, empty archive.
        BlobStore blobs = new(paths.MessagesDirectory);
        SqliteMailStore store = new(paths.DatabasePath, blobs);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);

        BackupSummary summary = await manager
            .CreateAsync(archive!, force, ApplicationServices.ProductVersion, cancellationToken, includeSecrets: includeSecrets, includeSettings: includeSettings)
            .ConfigureAwait(false);
        BackupManifest manifest = summary.Manifest;
        Console.WriteLine("Backup written to " + summary.ArchivePath + " (" + FormatBytes(summary.ArchiveBytes) + ").");
        Console.WriteLine(
            "Created " + manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            + " from MailBridge " + manifest.ApplicationVersion + ": "
            + manifest.Counts.Accounts.ToString("N0", CultureInfo.InvariantCulture) + " account(s), "
            + manifest.Counts.Folders.ToString("N0", CultureInfo.InvariantCulture) + " folders, "
            + manifest.Counts.Messages.ToString("N0", CultureInfo.InvariantCulture) + " messages, "
            + manifest.Counts.Attachments.ToString("N0", CultureInfo.InvariantCulture) + " attachments, "
            + manifest.Counts.OutgoingMessages.ToString("N0", CultureInfo.InvariantCulture) + " queued outgoing, "
            + manifest.Counts.BlobFiles.ToString("N0", CultureInfo.InvariantCulture) + " payload files ("
            + FormatBytes(manifest.Counts.BlobBytes) + "), "
            + manifest.Counts.CertificateFiles.ToString("N0", CultureInfo.InvariantCulture) + " certificate file(s).");
        if (manifest.IncludesSecretsKey)
        {
            Console.WriteLine(
                "The archive contains your mail, account settings, the server certificate private key and the per-instance account secrets key. "
                + "Anyone with this archive can decrypt stored environment variables, including the mail.com password. "
                + "Browser profiles and logs are not included. Store the archive securely.");
        }
        else
        {
            Console.WriteLine(
                "The archive contains your mail, account settings (including the local protocol password hash) and the server certificate private key. "
                + "Browser profiles and logs are not included. Store the archive securely.");
            if (includeSecrets)
            {
                Console.WriteLine(
                    "No per-instance account secrets key exists in this data directory yet, so the archive does not include one.");
            }
        }

        if (manifest.IncludesSettings)
        {
            Console.WriteLine("The archive includes the dashboard settings file (settings.json).");
        }
        else if (includeSettings)
        {
            Console.WriteLine("No settings.json exists in this data directory yet, so the archive does not include settings.");
        }

        return ExitSuccess;
    }

    private static async Task<int> RestoreAsync(
        BackupManager manager,
        MailBridgeOptions options,
        MailBridgePaths paths,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!TryParseArchiveArguments(args, allowIncludeSecrets: false, allowIncludeSettings: false, out string? archive, out bool force, out _, out _))
        {
            Console.Error.WriteLine("error: usage: backup restore <archive.zip> [--force].");
            return ExitUsage;
        }

        string? running = await FindRunningInstanceAsync(options, paths.DataDirectory, cancellationToken).ConfigureAwait(false);
        if (running is not null)
        {
            Console.Error.WriteLine("error: " + running + " Stop the MailBridge service and dashboard before restoring.");
            return ExitFailure;
        }

        RestoreSummary summary = await manager.RestoreAsync(archive!, force, cancellationToken).ConfigureAwait(false);
        BackupManifest manifest = summary.Manifest;
        Console.WriteLine(
            "Restored " + manifest.Counts.Messages.ToString("N0", CultureInfo.InvariantCulture) + " messages, "
            + manifest.Counts.Attachments.ToString("N0", CultureInfo.InvariantCulture) + " attachments, "
            + manifest.Counts.Folders.ToString("N0", CultureInfo.InvariantCulture) + " folders and "
            + manifest.Counts.Accounts.ToString("N0", CultureInfo.InvariantCulture) + " account(s) into "
            + paths.DataDirectory + " from a backup created "
            + manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            + " by MailBridge " + manifest.ApplicationVersion + ".");
        if (summary.PreRestoreDirectory is not null)
        {
            Console.WriteLine("The previous data was moved to " + summary.PreRestoreDirectory + ".");
        }

        if (manifest.IncludesSecretsKey)
        {
            Console.WriteLine(
                "The archive's per-instance account secrets key replaced the local key, so stored environment variables from the backup are readable again.");
        }

        if (manifest.IncludesSettings)
        {
            Console.WriteLine(
                "The archive's settings file replaced the local settings.json; the previous file is kept with the pre-restore data when one was made.");
        }

        Console.WriteLine(
            "Browser profiles are not part of the backup. If this instance has no signed-in session, run: mailbridge-cli login <address>");
        return ExitSuccess;
    }

    private static async Task<int> VerifyAsync(BackupManager manager, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 1 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("error: usage: backup verify <archive.zip>.");
            return ExitUsage;
        }

        BackupSummary summary = await manager.VerifyAsync(args[0], cancellationToken).ConfigureAwait(false);
        BackupManifest manifest = summary.Manifest;
        Console.WriteLine(
            "Backup is valid: " + summary.ArchivePath + " (" + FormatBytes(summary.ArchiveBytes) + ").");
        Console.WriteLine(
            "Created " + manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            + " by MailBridge " + manifest.ApplicationVersion + ": "
            + manifest.Counts.Accounts.ToString("N0", CultureInfo.InvariantCulture) + " account(s), "
            + manifest.Counts.Folders.ToString("N0", CultureInfo.InvariantCulture) + " folders, "
            + manifest.Counts.Messages.ToString("N0", CultureInfo.InvariantCulture) + " messages, "
            + manifest.Counts.Attachments.ToString("N0", CultureInfo.InvariantCulture) + " attachments, "
            + manifest.Counts.BlobFiles.ToString("N0", CultureInfo.InvariantCulture) + " payload files ("
            + FormatBytes(manifest.Counts.BlobBytes) + "), "
            + manifest.Counts.CertificateFiles.ToString("N0", CultureInfo.InvariantCulture) + " certificate file(s).");
        if (manifest.IncludesSecretsKey)
        {
            Console.WriteLine(
                "The archive includes the per-instance account secrets key under secrets/account-secrets.key. Anyone with it can decrypt stored environment variables.");
        }

        if (manifest.IncludesSettings)
        {
            Console.WriteLine(
                "The archive includes the dashboard settings file under settings/settings.json. Restoring it replaces the target's settings.json.");
        }

        return ExitSuccess;
    }

    private static bool TryParseArchiveArguments(
        string[] args,
        bool allowIncludeSecrets,
        bool allowIncludeSettings,
        out string? archive,
        out bool force,
        out bool includeSecrets,
        out bool includeSettings)
    {
        archive = null;
        force = false;
        includeSecrets = false;
        includeSettings = false;
        foreach (string argument in args)
        {
            if (string.Equals(argument, "--force", StringComparison.OrdinalIgnoreCase))
            {
                force = true;
            }
            else if (allowIncludeSecrets && string.Equals(argument, "--include-secrets", StringComparison.OrdinalIgnoreCase))
            {
                includeSecrets = true;
            }
            else if (allowIncludeSettings && string.Equals(argument, "--include-settings", StringComparison.OrdinalIgnoreCase))
            {
                includeSettings = true;
            }
            else if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("error: unexpected option '" + argument + "'.");
                return false;
            }
            else if (archive is null)
            {
                archive = argument;
            }
            else
            {
                Console.Error.WriteLine("error: unexpected argument '" + argument + "'.");
                return false;
            }
        }

        return !string.IsNullOrWhiteSpace(archive);
    }

    private static async Task<string?> FindRunningInstanceAsync(
        MailBridgeOptions options,
        string targetDataDirectory,
        CancellationToken cancellationToken)
    {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDataDirectory));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        List<string> probes = [];
        if (options.Control.Enabled)
        {
            probes.Add("http://" + LoopbackHost(options.Control.BindAddress) + ":"
                + options.Control.Port.ToString(CultureInfo.InvariantCulture) + "/control/status");
        }

        if (options.Dashboard.Enabled)
        {
            probes.Add("http://" + LoopbackHost(options.Dashboard.BindAddress) + ":"
                + options.Dashboard.Port.ToString(CultureInfo.InvariantCulture) + "/api/v1/status");
        }

        foreach (string probe in probes)
        {
            using HttpClient client = new() { Timeout = TimeSpan.FromMilliseconds(1500) };
            try
            {
                using HttpResponseMessage response = await client.GetAsync(probe, cancellationToken).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!TryReadInstanceDataDirectory(body, out string? instanceDataDirectory))
                {
                    // Something else is listening on the port; it is not a MailBridge instance to protect.
                    continue;
                }

                if (instanceDataDirectory is null)
                {
                    // An older instance that does not report its data directory is assumed to be the target.
                    return "The MailBridge service or dashboard answered at " + probe + ".";
                }

                string instance = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instanceDataDirectory));
                if (string.Equals(instance, target, comparison))
                {
                    return "The MailBridge instance using " + target + " answered at " + probe + ".";
                }
            }
            catch (HttpRequestException)
            {
                // Nothing is listening there.
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The probe timed out, so nothing healthy is listening there.
            }
        }

        return null;
    }

    private static bool TryReadInstanceDataDirectory(string body, out string? dataDirectory)
    {
        dataDirectory = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("version", out _)
                || !document.RootElement.TryGetProperty("accounts", out _))
            {
                return false;
            }

            if (document.RootElement.TryGetProperty("dataDirectory", out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                dataDirectory = value.GetString();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string LoopbackHost(string? bindAddress)
    {
        return string.IsNullOrWhiteSpace(bindAddress) || bindAddress is "0.0.0.0" or "::" or "*" or "+" or "localhost"
            ? "127.0.0.1"
            : bindAddress;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? bytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes"
            : value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
