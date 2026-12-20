using MailBridge.Core.Logging;
using MailBridge.Protocols;

namespace MailBridge.Service;

/// <summary>
/// Starts the protocol listeners with the host and stops them with it. A listener that fails to start is
/// logged and does not prevent the other listeners, the synchronisation worker or the dashboard from running.
/// </summary>
internal sealed class ProtocolHost : BackgroundService
{
    private readonly IReadOnlyList<IProtocolListener> _listeners;

    public ProtocolHost(IReadOnlyList<IProtocolListener> listeners)
    {
        _listeners = listeners;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (IProtocolListener listener in _listeners)
        {
            try
            {
                await listener.StartAsync(stoppingToken).ConfigureAwait(false);
                MailBridgeLog.Info(listener.Protocol, listener.Protocol + " listener started on " + listener.Endpoint + ".");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                MailBridgeLog.Error(listener.Protocol, listener.Protocol + " listener could not start on " + listener.Endpoint + ": " + ex.Message);
            }
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (IProtocolListener listener in _listeners)
        {
            try
            {
                await listener.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                MailBridgeLog.Warn(listener.Protocol, listener.Protocol + " listener could not stop cleanly: " + ex.Message);
            }
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
