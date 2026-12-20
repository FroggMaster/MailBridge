using System.Globalization;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;

namespace MailBridge.Cli;

/// <summary>The account and password commands.</summary>
internal static class AccountCommands
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;

    /// <summary>Runs an <c>account</c> subcommand.</summary>
    /// <param name="services">The application services.</param>
    /// <param name="args">The arguments after <c>account</c>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("error: account requires a subcommand: add, list, enable, disable or remove.");
            return ExitUsage;
        }

        string subcommand = args[0].ToLowerInvariant();
        switch (subcommand)
        {
            case "add":
                return await AddAsync(services, args[1..], cancellationToken).ConfigureAwait(false);

            case "list":
                return await ListAsync(services, cancellationToken).ConfigureAwait(false);

            case "enable":
            case "disable":
            case "remove":
                return await MutateAsync(services, subcommand, args[1..], cancellationToken).ConfigureAwait(false);

            default:
                Console.Error.WriteLine("error: unknown account subcommand '" + args[0] + "'.");
                return ExitUsage;
        }
    }

    /// <summary>Runs the <c>password set</c> command.</summary>
    /// <param name="services">The application services.</param>
    /// <param name="args">The arguments after <c>password</c>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> RunPasswordAsync(ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 2 && string.Equals(args[0], "set", StringComparison.OrdinalIgnoreCase))
        {
            return await SetPasswordAsync(services, args[1], cancellationToken).ConfigureAwait(false);
        }

        Console.Error.WriteLine("error: usage: password set <address>.");
        return ExitUsage;
    }

    private static async Task<int> AddAsync(ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("error: usage: account add <address> [--name <display name>] [--provider <provider>].");
            return ExitUsage;
        }

        string address = args[0];
        string? displayName = null;
        string? providerId = null;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--name" when i + 1 < args.Length:
                    displayName = args[++i];
                    break;

                case "--provider" when i + 1 < args.Length:
                    providerId = args[++i];
                    break;

                default:
                    Console.Error.WriteLine("error: unexpected argument '" + args[i] + "'.");
                    return ExitUsage;
            }
        }

        OperationResult result = await services.AddAccountAsync(new AddAccountRequest(address, displayName, providerId), cancellationToken).ConfigureAwait(false);
        return Report(result);
    }

    private static async Task<int> ListAsync(ApplicationServices services, CancellationToken cancellationToken)
    {
        IReadOnlyList<Account> accounts = await services.Store.ListAccountsAsync(cancellationToken).ConfigureAwait(false);
        if (accounts.Count == 0)
        {
            Console.WriteLine("No accounts.");
            return ExitSuccess;
        }

        foreach (Account account in accounts)
        {
            Console.WriteLine(
                account.Id.ToString("N", CultureInfo.InvariantCulture)
                + (account.Enabled ? "  enabled " : "  disabled")
                + (string.IsNullOrEmpty(account.LocalPasswordHash) ? "  no password " : "  password set ")
                + account.ProviderId
                + "  " + account.Address
                + (string.Equals(account.DisplayName, account.Address, StringComparison.Ordinal) ? string.Empty : "  (" + account.DisplayName + ")"));
        }

        return ExitSuccess;
    }

    private static async Task<int> MutateAsync(ApplicationServices services, string subcommand, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("error: usage: account " + subcommand + " <address>.");
            return ExitUsage;
        }

        Account? account = await Program.FindAccountAsync(services.Store, args[0], cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            Console.Error.WriteLine("error: no account matches '" + args[0] + "'.");
            return ExitFailure;
        }

        OperationResult result = subcommand switch
        {
            "enable" => await services.SetEnabledAsync(account.Id, true, cancellationToken).ConfigureAwait(false),
            "disable" => await services.SetEnabledAsync(account.Id, false, cancellationToken).ConfigureAwait(false),
            _ => await services.RemoveAccountAsync(account.Id, cancellationToken).ConfigureAwait(false),
        };
        return Report(result);
    }

    private static async Task<int> SetPasswordAsync(ApplicationServices services, string reference, CancellationToken cancellationToken)
    {
        Account? account = await Program.FindAccountAsync(services.Store, reference, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            Console.Error.WriteLine("error: no account matches '" + reference + "'.");
            return ExitFailure;
        }

        string? password = Program.ReadSecret("Local protocol password for " + account.Address + ": ");
        if (string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("error: no password was given. Set " + Program.PasswordEnvironmentVariable + " or run interactively.");
            return ExitFailure;
        }

        OperationResult result = await services.SetPasswordAsync(account.Id, password, cancellationToken).ConfigureAwait(false);
        return Report(result);
    }

    private static int Report(OperationResult result)
    {
        if (result.Succeeded)
        {
            Console.WriteLine(result.Message);
            return ExitSuccess;
        }

        Console.Error.WriteLine("error: " + result.Message);
        return ExitFailure;
    }
}
