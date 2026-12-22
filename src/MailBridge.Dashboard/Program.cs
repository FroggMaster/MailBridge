using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using MailBridge.Dashboard;
using MailBridge.Storage;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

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
        DataDirectoryResolution resolution = MailBridgePaths.ResolveDataDirectoryWithSource(args);
        string dataDirectory = resolution.DataDirectory;
        InstanceSettingsFile settingsFile = new(dataDirectory);
        List<string> settingsFileWarnings = [];
        bool useSettingsFile = true;
        if (settingsFile.Exists)
        {
            try
            {
                IReadOnlyDictionary<string, string?> stored = settingsFile.ReadValues();
                IReadOnlyList<InstanceSettingError> errors = InstanceSettingsCatalog.Validate(stored);
                if (errors.Count > 0)
                {
                    useSettingsFile = false;
                    foreach (InstanceSettingError error in errors)
                    {
                        settingsFileWarnings.Add(
                            "The settings file value for " + error.Key + " is invalid (" + error.Message + "); the settings file was ignored.");
                    }
                }
            }
            catch (InstanceSettingsException ex)
            {
                useSettingsFile = false;
                settingsFileWarnings.Add("The settings file could not be read (" + ex.Message + "); the settings file was ignored.");
            }
        }

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });
        if (useSettingsFile)
        {
            InsertSettingsSource(builder.Configuration, settingsFile.Path);
        }

        MailBridgeOptions options = builder.Configuration.GetSection(MailBridgeOptions.SectionName).Get<MailBridgeOptions>() ?? new MailBridgeOptions();
        IReadOnlyList<string> sanitizeWarnings = InstanceSettingsCatalog.Sanitize(options);
        MailBridgePaths paths = MailBridgePaths.Resolve(options, dataDirectory);
        string? serviceExePath = SyncServiceSupervisor.FindServiceExePath(options);
        SettingsManager settings = new(
            builder.Configuration,
            paths,
            DescribeSource(resolution.Source),
            serviceExePath,
            builder.Environment.EnvironmentName,
            settingsFileWarnings);
        MailBridgeLog.MinimumLevel = settings.LogLevel;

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
            + ", data directory " + paths.DataDirectory + " (" + DescribeSource(resolution.Source) + "), process "
            + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".");
        foreach (string warning in settingsFileWarnings)
        {
            MailBridgeLog.Warn("Dashboard", warning);
        }

        foreach (string warning in sanitizeWarnings)
        {
            MailBridgeLog.Warn("Dashboard", warning);
        }

        BlobStore blobs = new(paths.MessagesDirectory);
        SqliteMailStore store = new(paths.DatabasePath, blobs);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        ApplicationServices services = new(store, new AccountStateTracker());
        SyncServiceSupervisor supervisor = new(options, dataDirectory, ExtractSettingsArguments(args));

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
        BackupOperationManager backups = new(paths, settings, store, supervisor, app.Lifetime.ApplicationStopping);
        StorageOperationManager storage = new(
            paths,
            settings,
            backups,
            supervisor,
            app.Lifetime,
            app.Lifetime.ApplicationStopping);

        app.UseDefaultFiles();
        app.UseStaticFiles();
        DashboardApi.Map(app, services, store, supervisor, startedUtc, paths, settings, backups, storage, resolution.Source);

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
        string? restartDirectory = storage.PendingRestartDataDirectory;
        if (!string.IsNullOrWhiteSpace(restartDirectory))
        {
            StartRestartedDashboard(restartDirectory, args);
        }

        MailBridgeLog.LogFile = null;
        await logFile.DisposeAsync().ConfigureAwait(false);
        return 0;
    }

    private static void InsertSettingsSource(ConfigurationManager configuration, string settingsPath)
    {
        string? directory = Path.GetDirectoryName(settingsPath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        JsonConfigurationSource source = new()
        {
            FileProvider = new PhysicalFileProvider(directory),
            Path = Path.GetFileName(settingsPath),
            Optional = true,
            ReloadOnChange = false,
        };

        // Precedence: defaults < appsettings.json < settings.json < environment < command line. The
        // builder also adds a host environment source before appsettings, so find the appsettings JSON
        // sources first and insert after them, before the application environment and command line sources.
        int lastAppsettingsIndex = -1;
        for (int i = 0; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is JsonConfigurationSource json
                && json.Path is not null
                && json.Path.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
            {
                lastAppsettingsIndex = i;
            }
        }

        int insertIndex = -1;
        for (int i = lastAppsettingsIndex + 1; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is EnvironmentVariablesConfigurationSource or CommandLineConfigurationSource)
            {
                insertIndex = i;
                break;
            }
        }

        if (insertIndex >= 0)
        {
            configuration.Sources.Insert(insertIndex, source);
        }
        else if (lastAppsettingsIndex >= 0)
        {
            configuration.Sources.Insert(lastAppsettingsIndex + 1, source);
        }
        else
        {
            configuration.Sources.Add(source);
        }
    }

    private static string DescribeSource(DataDirectorySource source)
    {
        return source switch
        {
            DataDirectorySource.Argument => "argument",
            DataDirectorySource.Environment => "environment",
            DataDirectorySource.Pointer => "pointer",
            _ => "default",
        };
    }

    private static IReadOnlyList<string> ExtractSettingsArguments(string[] args)
    {
        List<string> forwarded = [];
        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (argument.StartsWith("--", StringComparison.Ordinal) || (argument.StartsWith('/') && argument.Length > 1))
            {
                string body = argument.StartsWith("--", StringComparison.Ordinal) ? argument[2..] : argument[1..];
                int equals = body.IndexOf('=', StringComparison.Ordinal);
                string key = equals >= 0 ? body[..equals] : body;
                if (key.StartsWith(MailBridgeOptions.SectionName + ":", StringComparison.OrdinalIgnoreCase))
                {
                    forwarded.Add(argument);
                    if (equals < 0 && i + 1 < args.Length)
                    {
                        forwarded.Add(args[++i]);
                    }
                }
            }
            else if (argument.StartsWith(MailBridgeOptions.SectionName + ":", StringComparison.OrdinalIgnoreCase)
                && argument.Contains('=', StringComparison.Ordinal))
            {
                forwarded.Add(argument);
            }
        }

        return forwarded;
    }

    private static void StartRestartedDashboard(string dataDirectory, string[] originalArgs)
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            MailBridgeLog.Warn("Dashboard", "The dashboard could not be restarted because its executable path is unknown.");
            return;
        }

        List<string> arguments = [];
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string? entry = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrEmpty(entry))
            {
                arguments.Add(entry);
            }
        }

        for (int i = 0; i < originalArgs.Length; i++)
        {
            if (string.Equals(originalArgs[i], MailBridgePaths.DataDirectoryOption, StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (originalArgs[i].StartsWith(MailBridgePaths.DataDirectoryOption + "=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            arguments.Add(originalArgs[i]);
        }

        arguments.Add(MailBridgePaths.DataDirectoryOption);
        arguments.Add(dataDirectory);
        ProcessStartInfo info = new(processPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            Process.Start(info);
            MailBridgeLog.Info("Dashboard", "Started the dashboard again on " + dataDirectory + ".");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            MailBridgeLog.Warn("Dashboard", "The dashboard could not be restarted automatically: " + ex.Message);
        }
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
