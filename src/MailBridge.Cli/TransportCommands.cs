using System.Globalization;
using MailBridge.Application;
using MailBridge.Browser;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Providers.MailCom;
using MailBridge.Sync;

namespace MailBridge.Cli;

/// <summary>The commands that talk to the provider: the interactive sign-in and a synchronisation run.</summary>
internal static class TransportCommands
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;

    /// <summary>Runs <c>login &lt;address&gt; [--headless]</c>: signs in, headed by default.</summary>
    /// <param name="options">The bound configuration.</param>
    /// <param name="services">The application services.</param>
    /// <param name="args">The arguments after <c>login</c>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> LoginAsync(MailBridgeOptions options, ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        string? reference = null;
        bool headless = false;
        foreach (string arg in args)
        {
            if (string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase))
            {
                headless = true;
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal) || reference is not null)
            {
                Console.Error.WriteLine("error: unexpected argument '" + arg + "'.");
                return ExitUsage;
            }
            else
            {
                reference = arg;
            }
        }

        if (reference is null)
        {
            Console.Error.WriteLine("error: usage: login <address> [--headless].");
            return ExitUsage;
        }

        Account? account = await Program.FindAccountAsync(services.Store, reference, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            Console.Error.WriteLine("error: no account matches '" + reference + "'.");
            return ExitFailure;
        }

        options.Browser.Headed = !headless;

        await using MailComTransportFactory provider = new(options);
        provider.BrowserSessions.EnvironmentProvider = (accountId, name, cancellationToken) =>
            services.Store.GetAccountEnvironmentValueAsync(accountId, name, cancellationToken);
        provider.BrowserSessions.CodeProvider = ConsoleCodeProvider();
        if (headless)
        {
            Console.WriteLine("Signing in to " + account.Address + " with a headless browser.");
            Console.WriteLine("When the second factor is requested, type the 6-digit code from your authenticator app here and press Enter. Press Ctrl+C to stop.");
        }
        else
        {
            Console.WriteLine("Opening a browser window for " + account.Address + ".");
            Console.WriteLine("Sign in there; the window closes by itself once the mailbox has loaded. Press Ctrl+C to stop.");
        }

        string? accountPassword = await services.Store
            .GetAccountEnvironmentValueAsync(account.Id, BrowserSession.PasswordEnvironmentVariable, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(accountPassword))
        {
            Console.WriteLine(
                "The password is filled from the account environment variable " + BrowserSession.PasswordEnvironmentVariable
                + ". It must be the mail.com account password; an app password is not accepted by the web login.");
        }
        else if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(BrowserSession.PasswordEnvironmentVariable)))
        {
            Console.WriteLine(
                "The password is not filled automatically because " + BrowserSession.PasswordEnvironmentVariable
                + " is not set for the account or the process; enter it in the window.");
        }
        else
        {
            Console.WriteLine("The password is filled from " + BrowserSession.PasswordEnvironmentVariable + ". It must be the mail.com account password; an app password is not accepted by the web login.");
        }

        try
        {
            BrowserSession session = await provider.BrowserSessions.GetOrCreateSessionAsync(
                account.Id,
                account.Address,
                operatorInitiated: true,
                cancellationToken).ConfigureAwait(false);

            Console.WriteLine("Signed in. The session is stored in the account's browser profile.");
            BrowserAccessToken? token = await WaitForTokenAsync(session, "mail_mailbox_r", TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (token is null)
            {
                Console.Error.WriteLine("warning: the mailbox loaded but no API token was observed within 30 seconds; the service may still need to renew the session.");
            }
            else
            {
                Console.WriteLine("The application's API token was observed, so the service can synchronise over HTTP.");
            }

            await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);

            Account stored = account with { LastHumanLoginUtc = DateTimeOffset.UtcNow };
            await services.Store.UpdateAccountAsync(stored, cancellationToken).ConfigureAwait(false);
            return ExitSuccess;
        }
        catch (BrowserAuthenticationRequiredException ex)
        {
            Console.Error.WriteLine("error: the sign-in was not completed: " + ex.Message);
            return ExitFailure;
        }
        catch (BrowserUnavailableException ex)
        {
            Console.Error.WriteLine("error: the browser could not be used: " + ex.Message);
            return ExitFailure;
        }
    }

    /// <summary>Runs <c>sync [address]</c>: runs one synchronisation pass in the foreground.</summary>
    /// <param name="options">The bound configuration.</param>
    /// <param name="services">The application services.</param>
    /// <param name="blobs">The payload store the messages are stored in.</param>
    /// <param name="args">The arguments after <c>sync</c>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> SyncAsync(
        MailBridgeOptions options,
        ApplicationServices services,
        IBlobStore blobs,
        string[] args,
        CancellationToken cancellationToken)
    {
        string? reference = null;
        int days = options.Synchronization.InitialWindowDays;
        int maxPerFolder = 500;
        bool? headed = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--days" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedDays):
                    days = parsedDays;
                    i++;
                    break;

                case "--max" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax):
                    maxPerFolder = Math.Max(1, parsedMax);
                    i++;
                    break;

                case "--headed":
                    headed = true;
                    break;

                case "--headless":
                    headed = false;
                    break;

                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal) || reference is not null)
                    {
                        Console.Error.WriteLine("error: unexpected argument '" + args[i] + "'.");
                        return ExitUsage;
                    }

                    reference = args[i];
                    break;
            }
        }

        List<Account> accounts = [];
        if (reference is not null)
        {
            Account? account = await Program.FindAccountAsync(services.Store, reference, cancellationToken).ConfigureAwait(false);
            if (account is null)
            {
                Console.Error.WriteLine("error: no account matches '" + reference + "'.");
                return ExitFailure;
            }

            accounts.Add(account);
        }
        else
        {
            foreach (Account account in await services.Store.ListAccountsAsync(cancellationToken).ConfigureAwait(false))
            {
                if (account.Enabled && !account.Paused)
                {
                    accounts.Add(account);
                }
            }
        }

        if (accounts.Count == 0)
        {
            Console.Error.WriteLine("error: there is no enabled account to synchronise.");
            return ExitFailure;
        }

        // Headless is the default for a synchronisation run; an operator passes --headed to watch it.
        options.Browser.Headed = headed ?? false;

        await using MailComTransportFactory provider = new(options);
        provider.BrowserSessions.EnvironmentProvider = (accountId, name, cancellationToken) =>
            services.Store.GetAccountEnvironmentValueAsync(accountId, name, cancellationToken);
        provider.BrowserSessions.CodeProvider = ConsoleCodeProvider();
        int exitCode = ExitSuccess;

        foreach (Account account in accounts)
        {
            IProviderTransport transport = provider.Create(account);
            SyncEngine engine = new(services.Store, blobs, transport);
            SyncScope scope = new(
                Since: days > 0 ? DateTimeOffset.UtcNow.AddDays(-days) : null,
                MaxMessagesPerFolder: maxPerFolder,
                FetchBodies: true,
                FetchAttachments: true);

            Console.WriteLine("Synchronising " + account.Address + " (window " + (days > 0 ? days.ToString(CultureInfo.InvariantCulture) + " days" : "all mail") + ").");
            SyncResult result = await engine.RunAsync(account.Id, scope, cancellationToken).ConfigureAwait(false);
            Console.WriteLine(
                (result.Completed ? "Finished" : "Stopped")
                + ": folders " + result.FoldersSeen.ToString(CultureInfo.InvariantCulture)
                + ", stored " + result.MessagesStored.ToString(CultureInfo.InvariantCulture)
                + ", updated " + result.MessagesUpdated.ToString(CultureInfo.InvariantCulture)
                + ", attachments " + result.AttachmentsStored.ToString(CultureInfo.InvariantCulture)
                + (result.Paused ? " (paused at the allowance)." : result.Completed ? "." : ": " + result.StopReason));

            if (!result.Completed)
            {
                exitCode = ExitFailure;
            }
        }

        return exitCode;
    }

    private static Func<Guid, CancellationToken, Task<string?>> ConsoleCodeProvider()
    {
        return async (_, cancellationToken) =>
        {
            Console.Error.Write("Enter the 6-digit code from your authenticator app: ");
            string? line = await Console.In.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            return line?.Trim();
        };
    }

    private static async Task<BrowserAccessToken?> WaitForTokenAsync(
        BrowserSession session,
        string scope,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            return await session.Tokens.WaitForTokenAsync(scope, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }
}
