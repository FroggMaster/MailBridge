using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Storage;

namespace MailBridge.Cli;

/// <summary>
/// The command line entry point. It opens the same store as the service, so the account, password and
/// status commands work whether or not the service is running.
/// </summary>
internal static class Program
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;

    private static async Task<int> Main(string[] args)
    {
        using CancellationTokenSource cancellation = new();
        ConsoleCancelEventHandler handler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };
        Console.CancelKeyPress += handler;

        try
        {
            string[] arguments = WithoutDataDirectoryOption(args);
            if (arguments.Length == 0 || IsHelp(arguments[0]))
            {
                PrintUsage(arguments.Length == 0 ? Console.Error : Console.Out);
                return arguments.Length == 0 ? ExitUsage : ExitSuccess;
            }

            MailBridgeOptions options = new();
            string dataDirectory = MailBridgePaths.ResolveDataDirectory(args);
            MailBridgePaths paths = MailBridgePaths.Resolve(options, dataDirectory);
            if (string.IsNullOrWhiteSpace(options.Browser.ProfileRoot))
            {
                options.Browser.ProfileRoot = paths.ProfilesDirectory;
            }

            // The command line writes to the same log file as the service, so the sign-in and sync
            // history is in one place.
            MailBridge.Core.Logging.MailBridgeLog.LogFile = new StreamWriter(new FileStream(
                Path.Combine(paths.LogsDirectory, "mailbridge.log"),
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite))
            {
                AutoFlush = true,
            };

            string command = arguments[0].ToLowerInvariant();
            if (command == "version")
            {
                Console.WriteLine(ApplicationServices.ProductVersion);
                return ExitSuccess;
            }

            if (command == "backup")
            {
                // The backup commands work on the data directory files directly; a restore must not open or
                // initialize the target database before replacing it.
                return await BackupCommands.RunAsync(options, paths, arguments[1..], cancellation.Token).ConfigureAwait(false);
            }

            BlobStore blobs = new(paths.MessagesDirectory);
            SqliteMailStore store = new(paths.DatabasePath, blobs);
            await store.InitializeAsync(cancellation.Token).ConfigureAwait(false);
            ApplicationServices services = new(store, new AccountStateTracker());

            switch (command)
            {
                case "account":
                    return await AccountCommands.RunAsync(services, arguments[1..], cancellation.Token).ConfigureAwait(false);

                case "password":
                    return await AccountCommands.RunPasswordAsync(services, arguments[1..], cancellation.Token).ConfigureAwait(false);

                case "status":
                    return await StatusAsync(services, paths, cancellation.Token).ConfigureAwait(false);

                case "sync":
                    return await TransportCommands.SyncAsync(options, services, blobs, arguments[1..], cancellation.Token).ConfigureAwait(false);

                case "login":
                    return await TransportCommands.LoginAsync(options, services, arguments[1..], cancellation.Token).ConfigureAwait(false);

                case "code":
                    return await SendCodeAsync(services, options, arguments[1..], cancellation.Token).ConfigureAwait(false);

                case "env":
                    return await EnvironmentCommands.RunAsync(services, arguments[1..], cancellation.Token).ConfigureAwait(false);

                default:
                    Console.Error.WriteLine("error: unknown command '" + arguments[0] + "'.");
                    PrintUsage(Console.Error);
                    return ExitUsage;
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Canceled.");
            return ExitFailure;
        }
        catch (MailStoreException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return ExitFailure;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    /// <summary>Finds an account by its address or its identifier.</summary>
    /// <param name="store">The store.</param>
    /// <param name="reference">The address or the identifier.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The account, or null.</returns>
    internal static async Task<Account?> FindAccountAsync(IMailStore store, string reference, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(reference, out Guid id))
        {
            Account? byId = await store.GetAccountAsync(id, cancellationToken).ConfigureAwait(false);
            if (byId is not null)
            {
                return byId;
            }
        }

        return await store.FindAccountByAddressAsync(reference, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> SendCodeAsync(ApplicationServices services, MailBridgeOptions options, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("error: usage: code <email> <2facode>.");
            return ExitUsage;
        }

        Account? account = await FindAccountAsync(services.Store, args[0], cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            Console.Error.WriteLine("error: no account matches '" + args[0] + "'.");
            return ExitFailure;
        }

        string bind = options.Dashboard.BindAddress;
        string host = string.IsNullOrWhiteSpace(bind) || bind is "0.0.0.0" or "::" or "*" or "+" ? "127.0.0.1" : bind;
        Uri baseUri = new("http://" + host + ":" + options.Dashboard.Port.ToString(CultureInfo.InvariantCulture) + "/");

        using HttpClient client = new() { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using HttpResponseMessage response = await client
                .PostAsJsonAsync("api/v1/accounts/" + account.Id.ToString("N", CultureInfo.InvariantCulture) + "/code", new SetCodeRequest(args[1]), cancellationToken)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                Console.WriteLine("The code was passed to the service.");
                return ExitSuccess;
            }

            Console.Error.WriteLine("error: the service refused the code (HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + "): " + body);
            return ExitFailure;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine("error: the service could not be reached at " + baseUri + " (" + ex.Message + "). Is it running?");
            return ExitFailure;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("error: the service did not answer at " + baseUri + ".");
            return ExitFailure;
        }
    }

    private static async Task<int> StatusAsync(ApplicationServices services, MailBridgePaths paths, CancellationToken cancellationToken)
    {
        ServiceStatus status = await services.GetStatusAsync(DateTimeOffset.UtcNow, [], cancellationToken).ConfigureAwait(false);
        StringBuilder text = new();
        text.Append("MailBridge ").Append(status.Version).AppendLine();
        text.Append("Data directory: ").AppendLine(paths.DataDirectory);
        text.Append("Stored messages: ").Append(status.StoredMessages.ToString("N0", CultureInfo.InvariantCulture))
            .Append(", queued outgoing: ").Append(status.QueuedMessages.ToString("N0", CultureInfo.InvariantCulture)).AppendLine();

        foreach (AccountStatus account in status.Accounts)
        {
            text.Append("  ").Append(account.Address)
                .Append(account.Enabled ? " [enabled]" : " [disabled]")
                .Append(account.Paused ? " [paused]" : string.Empty)
                .Append(", ").Append(account.AuthenticationState)
                .Append(", ").Append(account.MessagesStored.ToString("N0", CultureInfo.InvariantCulture)).Append(" messages in ")
                .Append(account.Folders.ToString(CultureInfo.InvariantCulture)).Append(" folders");
            if (account.LastHumanLoginUtc is { } login)
            {
                text.Append(", last sign-in ").Append(login.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrEmpty(account.LastError))
            {
                text.Append(", error: ").Append(account.LastError);
            }

            text.AppendLine();
        }

        Console.Write(text.ToString());
        return ExitSuccess;
    }

    private static string[] WithoutDataDirectoryOption(string[] args)
    {
        string prefix = MailBridgePaths.DataDirectoryOption + "=";
        List<string> result = [];
        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (string.Equals(argument, MailBridgePaths.DataDirectoryOption, StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(argument);
        }

        return [.. result];
    }

    private static bool IsHelp(string argument)
    {
        return argument is "help" or "--help" or "-h" or "-?";
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("mailbridge-cli - manage the MailBridge service");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  mailbridge-cli version");
        writer.WriteLine("  mailbridge-cli status");
        writer.WriteLine("  mailbridge-cli account add <address> [--name <display name>] [--provider <provider>]");
        writer.WriteLine("  mailbridge-cli account list");
        writer.WriteLine("  mailbridge-cli account enable <address>");
        writer.WriteLine("  mailbridge-cli account disable <address>");
        writer.WriteLine("  mailbridge-cli account remove <address>");
        writer.WriteLine("  mailbridge-cli password set <address>");
        writer.WriteLine("  mailbridge-cli sync [<address>] [--max <messages per folder>] [--days <initial window>]");
        writer.WriteLine("  mailbridge-cli login <address> [--headless]");
        writer.WriteLine("  mailbridge-cli code <email> <2facode>");
        writer.WriteLine("  mailbridge-cli backup create <archive.zip> [--force] [--include-secrets] [--include-settings]");
        writer.WriteLine("  mailbridge-cli backup restore <archive.zip> [--force]");
        writer.WriteLine("  mailbridge-cli backup verify <archive.zip>");
        writer.WriteLine("  mailbridge-cli env list <address>");
        writer.WriteLine("  mailbridge-cli env set <address> <NAME>");
        writer.WriteLine("  mailbridge-cli env remove <address> <NAME>");
        writer.WriteLine();
        writer.WriteLine("Global option:");
        writer.WriteLine("  --data-dir <dir>   The data directory. Defaults to " + MailBridgePaths.DataDirectoryEnvironmentVariable + " or the platform location.");
        writer.WriteLine("                     Also accepted as --data-dir=<dir>.");
        writer.WriteLine();
        writer.WriteLine("backup create can run while the service is running. backup restore requires the service and dashboard to be stopped,");
        writer.WriteLine("replaces the database, stored mail and certificates in the data directory, and moves any existing data to a");
        writer.WriteLine("pre-restore folder first. Browser profiles and logs are not included in a backup.");
        writer.WriteLine("Backups leave out the per-instance account secrets key unless backup create is given --include-secrets;");
        writer.WriteLine("an archive with that key can decrypt stored environment variables, including the mail.com password, and restoring");
        writer.WriteLine("it replaces the local key so the archive's environment values are readable again.");
        writer.WriteLine("Backups also leave out the dashboard settings file unless backup create is given --include-settings; restoring");
        writer.WriteLine("an archive with that file replaces settings.json in the target data directory.");
        writer.WriteLine();
        writer.WriteLine("The local protocol password is read from " + PasswordEnvironmentVariable + " when set, otherwise prompted for.");
        writer.WriteLine("The env set value is read from " + EnvironmentCommands.ValueEnvironmentVariable + " when set, otherwise prompted for.");
        writer.WriteLine("MAILBRIDGE_PROBE_PASSWORD is the mail.com account password used to fill the sign-in form.");
        writer.WriteLine("The account address may be given as the address or as the account identifier.");
        writer.Flush();
    }

    /// <summary>The environment variable that supplies the local protocol password to <c>password set</c>.</summary>
    public const string PasswordEnvironmentVariable = "MAILBRIDGE_LOCAL_PASSWORD";

    /// <summary>Reads a secret the way the commands expect: from the environment, or from a masked prompt.</summary>
    /// <param name="prompt">The prompt shown when input is interactive.</param>
    /// <param name="environmentVariable">The environment variable to read, or the local password variable when omitted.</param>
    /// <returns>The secret, or null when none was given.</returns>
    internal static string? ReadSecret(string prompt, string? environmentVariable = null)
    {
        string? fromEnvironment = Environment.GetEnvironmentVariable(environmentVariable ?? PasswordEnvironmentVariable);
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            return fromEnvironment;
        }

        if (Console.IsInputRedirected)
        {
            return null;
        }

        Console.Error.Write(prompt);
        StringBuilder secret = new();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (secret.Length > 0)
                {
                    secret.Length--;
                    Console.Error.Write("\b \b");
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                secret.Append(key.KeyChar);
                Console.Error.Write('*');
            }
        }

        return secret.ToString();
    }
}
