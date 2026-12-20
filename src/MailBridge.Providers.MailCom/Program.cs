namespace MailBridge.Providers.MailCom;

/// <summary>The executable entry point used to run the provider self check.</summary>
internal static class Program
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;
    private const int ExitCanceled = 130;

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

            if (command == "selftest")
            {
                return await SelfCheck.RunAsync(cancellation.Token).ConfigureAwait(false);
            }

            Console.Error.WriteLine("error: unknown argument '" + args[0] + "'. Expected selftest.");
            PrintUsage(Console.Error);
            return ExitUsage;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Self check was canceled.");
            return ExitCanceled;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return ExitFailure;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("MailBridge.Providers.MailCom self check");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  MailBridge.Providers.MailCom selftest");
        writer.WriteLine();
        writer.WriteLine("selftest  Runs the model, request body and request budget assertions.");
        writer.WriteLine("          No browser, no network and no credentials are used.");
        writer.Flush();
    }
}
