using System.Globalization;
using System.Net;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using MailBridge.Dashboard;
using MailBridge.Storage;

namespace MailBridge.Dashboard;

/// <summary>The entry point of the MailBridge dashboard.</summary>
public static class Program
{
    /// <summary>Builds and runs the dashboard host.</summary>
    /// <param name="args">The command line arguments. <c>--data-dir</c> overrides the data directory.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        using CancellationTokenSource shutdown = new();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            try
            {
                shutdown.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            return await RunAsync(args, shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        MailBridgeOptions options = builder.Configuration.GetSection(MailBridgeOptions.SectionName).Get<MailBridgeOptions>() ?? new MailBridgeOptions();
        string dataDirectory = MailBridgePaths.ResolveDataDirectory(args);
        MailBridgePaths paths = MailBridgePaths.Resolve(options, dataDirectory);

        StreamWriter logFile = new(new FileStream(
            Path.Combine(paths.LogsDirectory, "mailbridge.log"),
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite))
        {
            AutoFlush = true,
        };
        MailBridgeLog.LogFile = logFile;
        MailBridgeLog.Info(
            "Dashboard",
            "MailBridge dashboard starting. Version " + ApplicationServices.ProductVersion
            + ", data directory " + paths.DataDirectory + ", process " + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".");

        BlobStore blobs = new(paths.MessagesDirectory);
        SqliteMailStore store = new(paths.DatabasePath, blobs);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        ApplicationServices services = new(store, new AccountStateTracker());
        SyncServiceSupervisor supervisor = new(options, dataDirectory);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (options.Dashboard.Enabled)
            {
                IPAddress address = options.Dashboard.BindAddress is null or "" or "localhost"
                    ? IPAddress.Loopback
                    : IPAddress.Parse(options.Dashboard.BindAddress);
                kestrel.Listen(address, options.Dashboard.Port);
            }

            // Backup archives can be several gigabytes, so an uploaded restore must not hit the
            // 30 MB default request body limit.
            kestrel.Limits.MaxRequestBodySize = 16L * 1024 * 1024 * 1024;
        });

        builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(form =>
        {
            form.MultipartBodyLengthLimit = 16L * 1024 * 1024 * 1024;
            form.ValueLengthLimit = 1024 * 1024;
        });

        builder.Services.AddSingleton(services);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(supervisor);
        builder.Services.AddHostedService(sp => new SupervisorHostedService(sp.GetRequiredService<SyncServiceSupervisor>()));

        if (OperatingSystem.IsWindows() && !Environment.UserInteractive)
        {
            builder.Host.UseWindowsService();
        }
        else if (OperatingSystem.IsLinux())
        {
            builder.Host.UseSystemd();
        }

        WebApplication app = builder.Build();

        app.UseDefaultFiles();
        app.UseStaticFiles();
        DashboardApi.Map(app, services, store, supervisor, startedUtc, paths);

        app.Lifetime.ApplicationStopping.Register(() =>
        {
            MailBridgeLog.Info("Dashboard", "MailBridge dashboard stopping.");
        });
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            MailBridgeLog.Info("Dashboard", "MailBridge dashboard stopped.");
            MailBridgeLog.LogFile?.Flush();
        });

        MailBridgeLog.Info("Dashboard", "MailBridge dashboard listening on http://" + options.Dashboard.BindAddress + ":" + options.Dashboard.Port.ToString(CultureInfo.InvariantCulture) + "/.");

        await app.RunAsync(cancellationToken).ConfigureAwait(false);
        MailBridgeLog.LogFile = null;
        await logFile.DisposeAsync().ConfigureAwait(false);
        return 0;
    }
}

/// <summary>Starts the sync service on dashboard startup when it is configured to auto-start and is not running.</summary>
internal sealed class SupervisorHostedService : BackgroundService
{
    private readonly SyncServiceSupervisor _supervisor;

    public SupervisorHostedService(SyncServiceSupervisor supervisor)
    {
        _supervisor = supervisor;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_supervisor.AutoStart)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken).ConfigureAwait(false);
            if (await _supervisor.GetStatusAsync(stoppingToken).ConfigureAwait(false) is null)
            {
                MailBridgeLog.Info("Dashboard", "The sync service is not running; starting it.");
                OperationResult result = await _supervisor.StartAsync(stoppingToken).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    MailBridgeLog.Info("Dashboard", result.Message);
                }
                else
                {
                    MailBridgeLog.Warn("Dashboard", "The sync service could not be started automatically: " + result.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            MailBridgeLog.Warn("Dashboard", "The automatic start of the sync service failed: " + ex.Message);
        }
    }
}
