using System.Globalization;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Storage;

namespace MailBridge.Cli;

/// <summary>The per-account environment variable commands.</summary>
internal static class EnvironmentCommands
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;

    /// <summary>The environment variable that supplies the value to <c>env set</c> in scripts.</summary>
    public const string ValueEnvironmentVariable = "MAILBRIDGE_ENV_VALUE";

    /// <summary>Runs an <c>env</c> subcommand.</summary>
    /// <param name="services">The application services.</param>
    /// <param name="args">The arguments after <c>env</c>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("error: env requires a subcommand: list, set or remove.");
            return ExitUsage;
        }

        string subcommand = args[0].ToLowerInvariant();
        switch (subcommand)
        {
            case "list":
                return await ListAsync(services, args[1..], cancellationToken).ConfigureAwait(false);

            case "set":
                return await SetAsync(services, args[1..], cancellationToken).ConfigureAwait(false);

            case "remove":
                return await RemoveAsync(services, args[1..], cancellationToken).ConfigureAwait(false);

            default:
                Console.Error.WriteLine("error: unknown env subcommand '" + args[0] + "'.");
                return ExitUsage;
        }
    }

    private static async Task<int> ListAsync(ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("error: usage: env list <address>.");
            return ExitUsage;
        }

        Account? account = await Program.FindAccountAsync(services.Store, args[0], cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            Console.Error.WriteLine("error: no account matches '" + args[0] + "'.");
            return ExitFailure;
        }

        IReadOnlyList<AccountEnvironmentEntry> entries = await services.Store
            .ListAccountEnvironmentAsync(account.Id, cancellationToken)
            .ConfigureAwait(false);
        if (entries.Count == 0)
        {
            Console.WriteLine("No environment variables are set for " + account.Address + ".");
            Console.WriteLine("Set the provider password with: mailbridge-cli env set " + account.Address + " MAILBRIDGE_PROBE_PASSWORD");
            return ExitSuccess;
        }

        foreach (AccountEnvironmentEntry entry in entries)
        {
            Console.WriteLine(
                entry.Name
                + (entry.Readable ? "  set" : "  needs re-entry (encrypted by another instance)")
                + "  " + entry.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        }

        return ExitSuccess;
    }

    private static async Task<int> SetAsync(ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("error: usage: env set <address> <NAME>.");
            return ExitUsage;
        }

        Account? account = await Program.FindAccountAsync(services.Store, args[0], cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            Console.Error.WriteLine("error: no account matches '" + args[0] + "'.");
            return ExitFailure;
        }

        if (!SqliteMailStore.IsValidAccountEnvironmentName(args[1]))
        {
            Console.Error.WriteLine(
                "error: '" + args[1] + "' is not a valid environment variable name. Use letters, digits and underscores, starting with a letter or underscore.");
            return ExitUsage;
        }

        string name = args[1].Trim().ToUpperInvariant();
        string? value = Program.ReadSecret("Value for " + name + " (" + account.Address + "): ", ValueEnvironmentVariable);
        if (string.IsNullOrEmpty(value))
        {
            Console.Error.WriteLine("error: no value was given. Set " + ValueEnvironmentVariable + " or run interactively.");
            return ExitFailure;
        }

        await services.Store.SetAccountEnvironmentAsync(account.Id, name, value, cancellationToken).ConfigureAwait(false);
        Console.WriteLine("The environment variable " + name + " was set for " + account.Address + ".");
        return ExitSuccess;
    }

    private static async Task<int> RemoveAsync(ApplicationServices services, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("error: usage: env remove <address> <NAME>.");
            return ExitUsage;
        }

        Account? account = await Program.FindAccountAsync(services.Store, args[0], cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            Console.Error.WriteLine("error: no account matches '" + args[0] + "'.");
            return ExitFailure;
        }

        if (!SqliteMailStore.IsValidAccountEnvironmentName(args[1]))
        {
            Console.Error.WriteLine(
                "error: '" + args[1] + "' is not a valid environment variable name. Use letters, digits and underscores, starting with a letter or underscore.");
            return ExitUsage;
        }

        string name = args[1].Trim().ToUpperInvariant();
        bool removed = await services.Store.RemoveAccountEnvironmentAsync(account.Id, name, cancellationToken).ConfigureAwait(false);
        if (!removed)
        {
            Console.Error.WriteLine("error: the environment variable " + name + " is not set for " + account.Address + ".");
            return ExitFailure;
        }

        Console.WriteLine("The environment variable " + name + " was removed from " + account.Address + ".");
        return ExitSuccess;
    }
}
