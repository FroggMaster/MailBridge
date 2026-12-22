using System.Globalization;
using System.Text;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Core.Security;
using MailBridge.Protocols;
using MailBridge.Service;
using MailBridge.Storage;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

namespace MailBridge.Service;

/// <summary>The entry point of the MailBridge service.</summary>
public static class Program
{
    /// <summary>Builds and runs the service host.</summary>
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
        string dataDirectory = MailBridgePaths.ResolveDataDirectory(args);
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
        MailBridgeLog.MinimumLevel = MailBridgeLog.ParseLevel(options.Log.MinimumLevel);
        string settingsFingerprint = InstanceSettingsCatalog.ComputeFingerprint(options);
        MailBridgePaths paths = MailBridgePaths.Resolve(options, dataDirectory);
        if (string.IsNullOrWhiteSpace(options.Browser.ProfileRoot))
        {
            // The browser layer must use the same data directory as the store, including --data-dir.
            options.Browser.ProfileRoot = paths.ProfilesDirectory;
        }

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
            "Init",
            "MailBridge service starting. Version " + ApplicationServices.ProductVersion
            + ", data directory " + paths.DataDirectory + ", process " + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".");
        foreach (string warning in settingsFileWarnings)
        {
            MailBridgeLog.Warn("Init", warning);
        }

        foreach (string warning in sanitizeWarnings)
        {
            MailBridgeLog.Warn("Init", warning);
        }

        MailBridgeLog.Info("Init", "Effective settings: " + DescribeEffectiveSettings(options) + ".");

        BlobStore blobs = new(paths.MessagesDirectory);
        SqliteMailStore store = new(paths.DatabasePath, blobs);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);

        RuntimeState runtime = new(store, blobs, startedUtc);
        AccountStateTracker tracker = new();
        ChallengeCoordinator challenges = new();
        MailBridge.Providers.MailCom.MailComTransportFactory mailCom = new(options);
        mailCom.BrowserSessions.EnvironmentProvider = (accountId, name, cancellationToken) =>
            store.GetAccountEnvironmentValueAsync(accountId, name, cancellationToken);
        mailCom.BrowserSessions.CodeProvider = async (accountId, cancellationToken) =>
        {
            // A headless sign-in reached a challenge page. The code comes from the operator through the
            // management API or the command line; the bridge only types it into the page.
            tracker.SetAuthentication(accountId, "code required");
            MailBridgeLog.Warn(
                "Auth",
                "A second factor code is required for a sign-in. Submit it with POST /api/v1/accounts/" + accountId.ToString("N", CultureInfo.InvariantCulture)
                + "/code, or run mailbridge-cli code <email> <2facode>.");
            try
            {
                return await challenges.RequestCodeAsync(accountId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                tracker.SetAuthentication(accountId, "connecting");
            }
        };
        runtime.RegisterFactory(mailCom.ProviderId, mailCom.Create);
        runtime.RegisterShutdown(mailCom.DisposeAsync);

        ApplicationServices services = new(store, tracker);

        // The protocol servers verify the local credentials against the account rows. The store is
        // synchronous on this path because the servers call the delegates from their connection handlers.
        bool Authenticate(string address, string password)
        {
            if (string.IsNullOrWhiteSpace(address) || string.IsNullOrEmpty(password))
            {
                return false;
            }

            Account? account = store.FindAccountByAddressAsync(address.Trim(), CancellationToken.None).GetAwaiter().GetResult();
            if (account is null
                || !account.Enabled
                || string.IsNullOrEmpty(account.LocalPasswordHash)
                || string.IsNullOrEmpty(account.LocalPasswordSalt)
                || account.LocalPasswordIterations <= 0)
            {
                return false;
            }

            return PasswordHasher.Verify(password, account.LocalPasswordHash, account.LocalPasswordSalt, account.LocalPasswordIterations);
        }

        bool SenderAllowed(string authenticatedAddress, string senderAddress)
        {
            // The envelope sender has to be the address the session authenticated as. Accepting anything
            // else would let one local account send under another account's address.
            return !string.IsNullOrWhiteSpace(senderAddress)
                && string.Equals(authenticatedAddress, senderAddress, StringComparison.OrdinalIgnoreCase);
        }

        List<IProtocolListener> listeners = [];
        if (options.Imap.Enabled)
        {
            listeners.Add(new ImapServer(store, blobs, options.Imap, Authenticate, options.Security, paths.DataDirectory));
        }

        if (options.Smtp.Enabled)
        {
            listeners.Add(new SmtpServer(store, blobs, options.Smtp, Authenticate, SenderAllowed, options.Security, paths.DataDirectory));
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (options.Control.Enabled)
            {
                System.Net.IPAddress address = options.Control.BindAddress is "localhost" or null or ""
                    ? System.Net.IPAddress.Loopback
                    : System.Net.IPAddress.Parse(options.Control.BindAddress);
                kestrel.Listen(address, options.Control.Port);
            }
        });

        builder.Services.AddSingleton<IMailStore>(store);
        builder.Services.AddSingleton<IBlobStore>(blobs);
        builder.Services.AddSingleton(services);
        builder.Services.AddSingleton(runtime);
        builder.Services.AddSingleton(tracker);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(options.Synchronization);
        builder.Services.AddSingleton<SyncWindows>();
        builder.Services.AddSingleton<IReadOnlyList<IProtocolListener>>(listeners);
        builder.Services.AddSingleton(challenges);
        builder.Services.AddSingleton<SyncWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncWorker>());
        builder.Services.AddHostedService(sp => new ProtocolHost(sp.GetRequiredService<IReadOnlyList<IProtocolListener>>()));
        builder.Services.AddHostedService<OutgoingQueueWorker>();

        if (OperatingSystem.IsWindows() && !Environment.UserInteractive)
        {
            builder.Host.UseWindowsService();
        }
        else if (OperatingSystem.IsLinux())
        {
            builder.Host.UseSystemd();
        }

        WebApplication app = builder.Build();

        ControlApi.Map(app, services, runtime, app.Services.GetRequiredService<SyncWorker>(), challenges, listeners, paths.DataDirectory, settingsFingerprint);

        app.Lifetime.ApplicationStopping.Register(() =>
        {
            MailBridgeLog.Info("Init", "MailBridge service stopping.");
        });
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            MailBridgeLog.Info("Init", "MailBridge service stopped.");
            MailBridgeLog.LogFile?.Flush();
        });

        MailBridgeLog.Info("Init", "MailBridge service initialized.");

        await app.RunAsync(cancellationToken).ConfigureAwait(false);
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

    private static string DescribeEffectiveSettings(MailBridgeOptions options)
    {
        IReadOnlyDictionary<string, string> values = InstanceSettingsCatalog.EffectiveValues(options);
        StringBuilder text = new();
        bool first = true;
        foreach (InstanceSettingDescriptor descriptor in InstanceSettingsCatalog.All)
        {
            if (!descriptor.ServiceApplied)
            {
                continue;
            }

            if (!first)
            {
                text.Append(", ");
            }

            first = false;
            text.Append(descriptor.Key).Append('=').Append(values[descriptor.Key]);
        }

        return text.ToString();
    }
}
