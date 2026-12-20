namespace MailBridge.Protocols;

/// <summary>A protocol listener that the host can start and stop without knowing the server internals.</summary>
public interface IProtocolListener
{
    /// <summary>The protocol name, for example <c>IMAP</c> or <c>SMTP</c>.</summary>
    string Protocol { get; }

    /// <summary>The bound endpoint as <c>host:port</c>.</summary>
    string Endpoint { get; }

    /// <summary>Whether the listener is currently accepting connections.</summary>
    bool IsRunning { get; }

    /// <summary>Starts the listener and waits until it is bound.</summary>
    /// <param name="cancellationToken">Cancels starting the listener.</param>
    /// <returns>A task that completes once the listener is accepting connections or is disabled.</returns>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Stops the listener, drains open connections and closes any that remain.</summary>
    /// <param name="cancellationToken">Cancels waiting for the drain.</param>
    /// <returns>A task that completes when the listener has stopped.</returns>
    Task StopAsync(CancellationToken cancellationToken);
}
