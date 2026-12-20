namespace MailBridge.Protocols;

/// <summary>The entry point used to run the protocol self check.</summary>
internal static class Program
{
    /// <summary>Runs the protocol self check and returns its exit code.</summary>
    /// <param name="args">The command line arguments.</param>
    /// <returns>Zero on success, non-zero on failure or bad usage.</returns>
    public static Task<int> Main(string[] args)
    {
        return SelfCheck.RunAsync(args, CancellationToken.None);
    }
}
