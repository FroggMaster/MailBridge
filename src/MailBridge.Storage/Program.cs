namespace MailBridge.Storage;

internal static class Program
{
    private const int ExitSuccess = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 64;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "selftest", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Usage: MailBridge.Storage selftest");
            return ExitUsage;
        }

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
            return await SelfCheck.RunAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("selftest canceled.");
            return ExitFailure;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
}
