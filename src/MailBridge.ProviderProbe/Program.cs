using System.Globalization;
using System.Text.Json;
using MailBridge.ProviderProbe.Commands;
using MailBridge.ProviderProbe.Logging;

namespace MailBridge.ProviderProbe;

internal static class Program
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;
    private const int ExitCanceled = 130;

    private static readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase)
    {
        "headed",
        "allow-send",
        "no-javascript",
        "api-check",
        "dump-dom",
    };

    private static readonly Dictionary<string, string[]> _allowedOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["selftest"] = ["out"],
        ["capture"] = ["url", "profile-dir", "user", "wait-seconds", "out", "label", "headed", "allow-send", "no-javascript", "api-check", "dump-dom", "after-login-url", "dwell-seconds"],
        ["inspect"] = ["har", "out"],
    };

    private static async Task<int> Main(string[] args)
    {
        using CancellationTokenSource cancellation = new();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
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
        Console.CancelKeyPress += cancelHandler;

        try
        {
            if (args.Length == 0)
            {
                PrintUsage(Console.Error);
                return ExitUsage;
            }

            string command = args[0].ToLowerInvariant();
            if (command is "help" or "--help" or "-h")
            {
                PrintUsage(Console.Out);
                return ExitSuccess;
            }

            if (!_allowedOptions.ContainsKey(command))
            {
                Console.Error.WriteLine("error: unknown command '" + args[0] + "'. Expected selftest, capture or inspect.");
                PrintUsage(Console.Error);
                return ExitUsage;
            }

            Dictionary<string, string?> options = new(StringComparer.OrdinalIgnoreCase);
            string? parseError = ParseOptions(command, args.AsSpan(1), options);
            if (parseError is not null)
            {
                Console.Error.WriteLine("error: " + parseError);
                PrintUsage(Console.Error);
                return ExitUsage;
            }

            switch (command)
            {
                case "selftest":
                    return await SelftestCommand.RunAsync(new SelftestOptions(GetValue(options, "out")), cancellation.Token).ConfigureAwait(false);

                case "capture":
                {
                    string? url = GetValue(options, "url");
                    string? profileDir = GetValue(options, "profile-dir");
                    if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(profileDir))
                    {
                        Console.Error.WriteLine("error: capture requires --url <login-url> and --profile-dir <dir>.");
                        PrintUsage(Console.Error);
                        return ExitUsage;
                    }

                    int waitSeconds = 300;
                    string? waitText = GetValue(options, "wait-seconds");
                    if (waitText is not null
                        && (!int.TryParse(waitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out waitSeconds) || waitSeconds < 1 || waitSeconds > 86400))
                    {
                        Console.Error.WriteLine("error: --wait-seconds must be an integer between 1 and 86400.");
                        return ExitUsage;
                    }

                    int dwellSeconds = 0;
                    string? dwellText = GetValue(options, "dwell-seconds");
                    if (dwellText is not null
                        && (!int.TryParse(dwellText, NumberStyles.Integer, CultureInfo.InvariantCulture, out dwellSeconds) || dwellSeconds < 0 || dwellSeconds > 3600))
                    {
                        Console.Error.WriteLine("error: --dwell-seconds must be an integer between 0 and 3600.");
                        return ExitUsage;
                    }

                    string label = GetValue(options, "label") ?? "mail.com";
                    CaptureOptions capture = new(
                        url,
                        profileDir,
                        GetValue(options, "out"),
                        label,
                        HasFlag(options, "headed"),
                        GetValue(options, "user"),
                        waitSeconds,
                        HasFlag(options, "allow-send"),
                        HasFlag(options, "no-javascript"),
                        GetValue(options, "after-login-url"),
                        dwellSeconds,
                        HasFlag(options, "api-check"),
                        HasFlag(options, "dump-dom"));
                    return await CaptureCommand.RunAsync(capture, cancellation.Token).ConfigureAwait(false);
                }

                case "inspect":
                {
                    string? har = GetValue(options, "har");
                    if (string.IsNullOrWhiteSpace(har))
                    {
                        Console.Error.WriteLine("error: inspect requires --har <file.har>.");
                        PrintUsage(Console.Error);
                        return ExitUsage;
                    }

                    return await InspectCommand.RunAsync(new InspectOptions(har, GetValue(options, "out")), cancellation.Token).ConfigureAwait(false);
                }

                default:
                    Console.Error.WriteLine("error: unknown command '" + args[0] + "'.");
                    PrintUsage(Console.Error);
                    return ExitUsage;
            }
        }
        catch (OperationCanceledException)
        {
            ProbeLog.Warn("Probe", "Operation canceled by user.");
            return ExitCanceled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ProbeLog.Error("Probe", "Fatal: " + ex.Message);
            return ExitFailure;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static string? ParseOptions(string command, ReadOnlySpan<string> args, Dictionary<string, string?> options)
    {
        if (!_allowedOptions.TryGetValue(command, out string[]? allowed))
        {
            return "unknown command '" + command + "'.";
        }

        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (!argument.StartsWith("--", StringComparison.Ordinal) || argument.Length <= 2)
            {
                return "unexpected argument '" + argument + "'.";
            }

            string name = argument[2..].ToLowerInvariant();
            if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return "unknown option '--" + name + "' for command '" + command + "'.";
            }

            if (options.ContainsKey(name))
            {
                return "option '--" + name + "' was specified more than once.";
            }

            if (_flags.Contains(name))
            {
                options[name] = null;
                continue;
            }

            if (i + 1 >= args.Length)
            {
                return "option '--" + name + "' requires a value.";
            }

            options[name] = args[++i];
        }

        return null;
    }

    private static string? GetValue(Dictionary<string, string?> options, string name)
    {
        return options.TryGetValue(name, out string? value) ? value : null;
    }

    private static bool HasFlag(Dictionary<string, string?> options, string name)
    {
        return options.ContainsKey(name);
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("probe - MailBridge provider probe harness");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  probe selftest [--out <dir>]");
        writer.WriteLine("  probe capture --url <login-url> --profile-dir <dir> [--headed] [--user <email>] [--wait-seconds N] [--out <dir>] [--label <name>] [--allow-send] [--no-javascript] [--after-login-url <template>] [--dwell-seconds N]");
        writer.WriteLine("  probe inspect --har <file.har> [--out <dir>]");
        writer.WriteLine();
        writer.WriteLine("selftest  Runs unit checks and drives Chromium headless against a local fake webmail server.");
        writer.WriteLine("          No credentials, no internet. Writes artifacts and selftest-report.json to --out.");
        writer.WriteLine("capture   Launches Chromium with a persistent profile, waits for a human to log in, captures");
        writer.WriteLine("          traffic and explores the webmail UI generically. Use --headed for manual MFA/CAPTCHA.");
        writer.WriteLine("          The password is read only from the " + CaptureCommand.PasswordEnvironmentVariable + " environment variable.");
        writer.WriteLine("          --allow-send requires typing SEND at a prompt and the human sends the message manually.");
        writer.WriteLine("          --no-javascript disables JavaScript, which makes the browser request the provider's no-script fallback.");
        writer.WriteLine("          --after-login-url opens a page once the login is done. {sid} is replaced with the session id from the URL.");
        writer.WriteLine("          --dwell-seconds keeps the page open that long after that, so the application can do its own work while the recorder watches.");
        writer.WriteLine("inspect   Rebuilds the endpoint inventory from an existing network.har without a browser.");
        writer.WriteLine();
        writer.WriteLine("Exit codes: 0 success, 1 failure, 2 login not completed, 64 usage error, 130 canceled.");
        writer.Flush();
    }
}
