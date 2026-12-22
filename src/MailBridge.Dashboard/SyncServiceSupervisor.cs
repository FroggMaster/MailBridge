using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;

namespace MailBridge.Dashboard;

/// <summary>
/// Starts, stops and inspects the MailBridge sync service. The sync service is a separate process that
/// hosts the workers and the IMAP and SMTP listeners; the dashboard reaches it through its loopback control
/// endpoint and starts it as a child process when it is not running.
/// </summary>
public sealed class SyncServiceSupervisor
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly string _dataDirectory;
    private readonly string? _configuredExePath;
    private readonly IReadOnlyList<string> _additionalArguments;
    private readonly object _gate = new();
    private Process? _child;

    /// <summary>Creates the supervisor.</summary>
    /// <param name="options">The bound configuration.</param>
    /// <param name="dataDirectory">The data directory shared with the sync service.</param>
    /// <param name="additionalArguments">Command line arguments passed through to the sync service, such as settings overrides.</param>
    public SyncServiceSupervisor(MailBridgeOptions options, string dataDirectory, IReadOnlyList<string>? additionalArguments = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        string bind = options.Control.BindAddress is null or "" or "localhost" or "0.0.0.0" or "::" or "*"
            ? "127.0.0.1"
            : options.Control.BindAddress;
        Endpoint = "http://" + bind + ":" + options.Control.Port.ToString(CultureInfo.InvariantCulture);
        _http = new HttpClient { BaseAddress = new Uri(Endpoint + "/"), Timeout = TimeSpan.FromSeconds(3) };
        _dataDirectory = dataDirectory;
        _configuredExePath = options.Dashboard.ServiceExePath;
        _additionalArguments = additionalArguments ?? [];
        AutoStart = options.Dashboard.AutoStartService;
    }

    /// <summary>The base address of the sync service control endpoint.</summary>
    public string Endpoint { get; }

    /// <summary>Whether the dashboard starts the sync service when it is not running.</summary>
    public bool AutoStart { get; }

    /// <summary>Whether the sync service process currently running was started by this dashboard.</summary>
    public bool IsChildRunning
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _child is { HasExited: false };
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }
    }

    /// <summary>Reads the sync service status, or null when it is not running.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The status, or null.</returns>
    public async Task<SyncServiceStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpResponseMessage response = await _http.GetAsync("control/status", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<SyncServiceStatus>(body, _json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Sends a JSON request to the control endpoint.</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The relative path on the control endpoint.</param>
    /// <param name="jsonBody">An optional JSON body.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome the control endpoint reported, or a failure result when it could not be reached.</returns>
    public async Task<OperationResult> SendAsync(string method, string path, string? jsonBody, CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpRequestMessage request = new(new HttpMethod(method), path);
            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
            }

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            OperationResult? result = null;
            try
            {
                result = JsonSerializer.Deserialize<OperationResult>(body, _json);
            }
            catch (JsonException)
            {
            }

            if (result is not null)
            {
                return result;
            }

            return new OperationResult(response.IsSuccessStatusCode, response.IsSuccessStatusCode ? "Done." : "The sync service answered HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ".");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new OperationResult(false, "The sync service is not reachable.");
        }
    }

    /// <summary>Starts the sync service when it is not running.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<OperationResult> StartAsync(CancellationToken cancellationToken = default)
    {
        if (await GetStatusAsync(cancellationToken).ConfigureAwait(false) is { } running)
        {
            return new OperationResult(true, "The sync service is already running (pid " + running.ProcessId.ToString(CultureInfo.InvariantCulture) + ").");
        }

        string? exe = ResolveExePath();
        if (exe is null)
        {
            return new OperationResult(false, "The sync service executable was not found. Set MailBridge:Dashboard:ServiceExePath in the dashboard's appsettings.json.");
        }

        try
        {
            ProcessStartInfo info = new(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            foreach (string argument in _additionalArguments)
            {
                info.ArgumentList.Add(argument);
            }

            info.ArgumentList.Add("--data-dir");
            info.ArgumentList.Add(_dataDirectory);
            lock (_gate)
            {
                _child = Process.Start(info);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new OperationResult(false, "The sync service could not be started: " + ex.Message);
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (await GetStatusAsync(cancellationToken).ConfigureAwait(false) is { } started)
            {
                return new OperationResult(true, "The sync service started (pid " + started.ProcessId.ToString(CultureInfo.InvariantCulture) + ").");
            }
        }

        return new OperationResult(false, "The sync service was started but its control endpoint did not answer within 30 seconds.");
    }

    /// <summary>Stops the sync service, asking it to shut down cleanly and terminating the child process if it does not.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<OperationResult> StopAsync(CancellationToken cancellationToken = default)
    {
        SyncServiceStatus? status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (status is null)
        {
            CleanupChild();
            return new OperationResult(true, "The sync service is not running.");
        }

        _ = await SendAsync("POST", "control/stop", null, cancellationToken).ConfigureAwait(false);

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (await GetStatusAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                await WaitForChildExitAsync(cancellationToken).ConfigureAwait(false);
                CleanupChild();
                return new OperationResult(true, "The sync service stopped.");
            }
        }

        lock (_gate)
        {
            if (_child is { HasExited: false })
            {
                try
                {
                    _child.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
            }
        }

        await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        return await GetStatusAsync(cancellationToken).ConfigureAwait(false) is null
            ? new OperationResult(true, "The sync service was terminated.")
            : new OperationResult(false, "The sync service did not stop within 20 seconds.");
    }

    /// <summary>Stops the sync service and starts it again.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome.</returns>
    public async Task<OperationResult> RestartAsync(CancellationToken cancellationToken = default)
    {
        OperationResult stop = await StopAsync(cancellationToken).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            return stop;
        }

        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        return await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForChildExitAsync(CancellationToken cancellationToken)
    {
        Process? child;
        lock (_gate)
        {
            child = _child;
        }

        if (child is null)
        {
            return;
        }

        try
        {
            if (child.HasExited)
            {
                return;
            }

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or TimeoutException)
            {
            }
        }
        catch (InvalidOperationException)
        {
            // The process object is no longer associated with a running process.
        }
    }

    private void CleanupChild()
    {
        lock (_gate)
        {
            if (_child is not null)
            {
                _child.Dispose();
                _child = null;
            }
        }
    }

    /// <summary>Finds the sync service executable near the dashboard or at the configured path.</summary>
    /// <param name="options">The bound dashboard configuration.</param>
    /// <returns>The executable path, or null when it cannot be found.</returns>
    public static string? FindServiceExePath(MailBridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string exeName = OperatingSystem.IsWindows() ? "mailbridge.exe" : "mailbridge";
        List<string> candidates = [];
        if (!string.IsNullOrWhiteSpace(options.Dashboard.ServiceExePath))
        {
            string configured = options.Dashboard.ServiceExePath;
            candidates.Add(Path.IsPathRooted(configured)
                ? configured
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configured)));
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, exeName));
        string baseDirectory = AppContext.BaseDirectory;
        foreach (string configuration in new[] { "Release", "Debug" })
        {
            candidates.Add(Path.GetFullPath(Path.Combine(
                baseDirectory, "..", "..", "..", "..", "MailBridge.Service", "bin", configuration, "net10.0", exeName)));
        }

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private string? ResolveExePath()
    {
        MailBridgeOptions options = new() { Dashboard = { ServiceExePath = _configuredExePath } };
        return FindServiceExePath(options);
    }
}
