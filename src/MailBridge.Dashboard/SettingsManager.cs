using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using CoreLogLevel = MailBridge.Core.Logging.LogLevel;

namespace MailBridge.Dashboard;

/// <summary>One setting as the Settings tab shows it.</summary>
internal sealed record SettingView(
    string Key,
    string Section,
    string Label,
    string Kind,
    string? Unit,
    int? Minimum,
    int? Maximum,
    string Value,
    string DefaultValue,
    string Source,
    string? OverrideName,
    bool ReadOnly,
    bool RestartRequired,
    string? Hint,
    IReadOnlyList<string>? Choices,
    bool Stored);

/// <summary>The outcome of saving settings.</summary>
/// <param name="Succeeded">Whether the settings were written.</param>
/// <param name="InvalidInput">Whether the failure was caused by the submitted values.</param>
/// <param name="Message">A human readable summary.</param>
/// <param name="Errors">The per-setting validation errors.</param>
internal sealed record SettingsSaveResult(
    bool Succeeded,
    bool InvalidInput,
    string Message,
    IReadOnlyList<InstanceSettingError> Errors);

/// <summary>
/// Owns the dashboard's view of the instance settings: it reads the effective values from the configuration
/// chain (service appsettings, settings.json, environment, command line), validates and saves changes to
/// <c>&lt;data-dir&gt;/settings.json</c>, resolves the backup folder and computes the fingerprint the sync
/// service reports so a pending restart can be shown.
/// </summary>
internal sealed class SettingsManager
{
    private readonly object _gate = new();
    private readonly IConfigurationRoot _configuration;
    private readonly MailBridgePaths _paths;
    private readonly InstanceSettingsFile _settingsFile;
    private readonly Dictionary<string, string> _baseline;
    private readonly Dictionary<string, bool> _baselineFromAppsettings;
    private readonly Dictionary<string, SettingSource> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _effective = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _stored = new(StringComparer.Ordinal);
    private List<InstanceSettingError> _issues = [];
    private string _backupDirectory;
    private string _baselineBackupDirectory;
    private string? _backupDirectoryError;
    private string _expectedFingerprint = string.Empty;
    private CoreLogLevel _logLevel = CoreLogLevel.Debug;
    private bool _useSettingsFile = true;

    internal SettingsManager(
        IConfigurationRoot configuration,
        MailBridgePaths paths,
        string dataDirectorySource,
        string? serviceExePath,
        string environmentName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(paths);
        _configuration = configuration;
        _paths = paths;
        _settingsFile = new InstanceSettingsFile(paths.DataDirectory);
        DataDirectorySource = dataDirectorySource;

        string serviceDirectory = serviceExePath is not null
            ? Path.GetDirectoryName(serviceExePath) ?? AppContext.BaseDirectory
            : AppContext.BaseDirectory;
        IConfigurationBuilder baselineBuilder = new ConfigurationBuilder();
        string appsettingsPath = Path.Combine(serviceDirectory, "appsettings.json");
        if (File.Exists(appsettingsPath))
        {
            baselineBuilder.AddJsonFile(appsettingsPath, optional: true, reloadOnChange: false);
        }

        string environmentAppsettings = Path.Combine(serviceDirectory, "appsettings." + environmentName + ".json");
        if (File.Exists(environmentAppsettings))
        {
            baselineBuilder.AddJsonFile(environmentAppsettings, optional: true, reloadOnChange: false);
        }

        IConfiguration baselineConfiguration = baselineBuilder.Build();
        MailBridgeOptions baselineOptions = baselineConfiguration.GetSection(MailBridgeOptions.SectionName).Get<MailBridgeOptions>() ?? new MailBridgeOptions();
        IReadOnlyDictionary<string, string> baselineValues = InstanceSettingsCatalog.EffectiveValues(baselineOptions);
        _baseline = new Dictionary<string, string>(baselineValues, StringComparer.Ordinal);
        _baselineFromAppsettings = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (InstanceSettingDescriptor descriptor in InstanceSettingsCatalog.All)
        {
            _baselineFromAppsettings[descriptor.Key] = baselineConfiguration[MailBridgeOptions.SectionName + ":" + descriptor.Key] is not null;
        }

        _baselineBackupDirectory = ResolveDisplayPath(_baseline[InstanceSettingsCatalog.BackupDirectory]);
        _backupDirectory = _baselineBackupDirectory;
        Recompute();
    }

    internal MailBridgePaths Paths => _paths;

    internal string DataDirectory => _paths.DataDirectory;

    internal string SettingsPath => _settingsFile.Path;

    internal string DataDirectorySource { get; }

    internal string BackupDirectory
    {
        get
        {
            lock (_gate)
            {
                return _backupDirectory;
            }
        }
    }

    internal string? BackupDirectoryError
    {
        get
        {
            lock (_gate)
            {
                return _backupDirectoryError;
            }
        }
    }

    internal string ExpectedFingerprint
    {
        get
        {
            lock (_gate)
            {
                return _expectedFingerprint;
            }
        }
    }

    internal CoreLogLevel LogLevel
    {
        get
        {
            lock (_gate)
            {
                return _logLevel;
            }
        }
    }

    internal IReadOnlyList<InstanceSettingError> Issues
    {
        get
        {
            lock (_gate)
            {
                return [.. _issues];
            }
        }
    }

    internal IReadOnlyList<SettingView> GetViews()
    {
        lock (_gate)
        {
            List<SettingView> views = new(InstanceSettingsCatalog.All.Count);
            foreach (InstanceSettingDescriptor descriptor in InstanceSettingsCatalog.All)
            {
                SettingSource source = _sources[descriptor.Key];
                string value = descriptor.Key == InstanceSettingsCatalog.BackupDirectory
                    ? ResolveDisplayPath(_effective[descriptor.Key])
                    : _effective[descriptor.Key];
                string defaultValue = descriptor.Key == InstanceSettingsCatalog.BackupDirectory
                    ? _baselineBackupDirectory
                    : _baseline[descriptor.Key];
                views.Add(new SettingView(
                    descriptor.Key,
                    descriptor.Section,
                    descriptor.Label,
                    descriptor.Kind.ToString().ToLowerInvariant(),
                    descriptor.Unit,
                    descriptor.Minimum,
                    descriptor.Maximum,
                    value,
                    defaultValue,
                    source.Kind,
                    source.OverrideName,
                    source.Kind is "environment" or "commandline",
                    descriptor.Applies == SettingApply.RestartService,
                    descriptor.Hint,
                    descriptor.Choices,
                    _stored.ContainsKey(descriptor.Key)));
            }

            return views;
        }
    }

    /// <summary>Re-reads the settings file from disk and recomputes the effective values.</summary>
    internal void Reload()
    {
        lock (_gate)
        {
            try
            {
                _configuration.Reload();
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException)
            {
                MailBridgeLog.Warn("Settings", "The settings could not be reloaded: " + ex.Message);
            }

            Recompute();
        }
    }

    internal SettingsSaveResult Save(IReadOnlyDictionary<string, string?> submitted)
    {
        ArgumentNullException.ThrowIfNull(submitted);
        lock (_gate)
        {
            List<InstanceSettingError> errors = [];
            Dictionary<string, string?> candidate = new(StringComparer.Ordinal);
            foreach (InstanceSettingDescriptor descriptor in InstanceSettingsCatalog.All)
            {
                candidate[descriptor.Key] = _effective[descriptor.Key];
            }

            List<(InstanceSettingDescriptor Descriptor, string? Value)> requests = [];
            foreach (KeyValuePair<string, string?> pair in submitted)
            {
                InstanceSettingDescriptor? descriptor = InstanceSettingsCatalog.Find(pair.Key);
                if (descriptor is null)
                {
                    errors.Add(new InstanceSettingError(pair.Key, "This setting is not editable."));
                    continue;
                }

                SettingSource source = _sources[descriptor.Key];
                if (source.Kind == "environment")
                {
                    errors.Add(new InstanceSettingError(
                        descriptor.Key,
                        "This setting is overridden by the environment variable " + (source.OverrideName ?? string.Empty) + "."));
                    continue;
                }

                if (source.Kind == "commandline")
                {
                    errors.Add(new InstanceSettingError(
                        descriptor.Key,
                        "This setting is overridden by the command line option " + (source.OverrideName ?? string.Empty) + "."));
                    continue;
                }

                string? raw = pair.Value?.Trim();
                if (string.IsNullOrEmpty(raw))
                {
                    candidate[descriptor.Key] = _baseline[descriptor.Key];
                    requests.Add((descriptor, null));
                    continue;
                }

                if (!InstanceSettingsCatalog.TryNormalize(descriptor, raw, out string normalized, out string? error))
                {
                    errors.Add(new InstanceSettingError(descriptor.Key, error ?? "The value is not valid."));
                    continue;
                }

                candidate[descriptor.Key] = normalized;
                requests.Add((descriptor, normalized));
            }

            if (errors.Count == 0)
            {
                IReadOnlyDictionary<string, string?> validateValues = candidate.ToDictionary(
                    static pair => pair.Key,
                    static pair => (string?)pair.Value,
                    StringComparer.Ordinal);
                errors.AddRange(InstanceSettingsCatalog.Validate(validateValues));
                if (errors.Count == 0)
                {
                    string? backupResolved = InstanceSettingsCatalog.ResolveBackupDirectory(
                        validateValues[InstanceSettingsCatalog.BackupDirectory],
                        _paths,
                        out string? backupError);
                    if (backupResolved is null)
                    {
                        errors.Add(new InstanceSettingError(
                            InstanceSettingsCatalog.BackupDirectory,
                            backupError ?? "The backup folder is not valid."));
                    }
                }
            }

            if (errors.Count > 0)
            {
                return new SettingsSaveResult(
                    false,
                    true,
                    "The settings were not saved: " + errors[0].Message,
                    errors);
            }

            try
            {
                Dictionary<string, string?> currentStored;
                bool existingValid = true;
                try
                {
                    currentStored = new Dictionary<string, string?>(_settingsFile.ReadValues(), StringComparer.Ordinal);
                    if (InstanceSettingsCatalog.Validate(currentStored).Count > 0)
                    {
                        existingValid = false;
                    }
                }
                catch (InstanceSettingsException)
                {
                    currentStored = new Dictionary<string, string?>(StringComparer.Ordinal);
                    existingValid = false;
                }

                if (!existingValid)
                {
                    currentStored.Clear();
                }

                Dictionary<string, string?> changes = new(StringComparer.Ordinal);
                foreach ((InstanceSettingDescriptor descriptor, string? value) in requests)
                {
                    bool isStored = currentStored.TryGetValue(descriptor.Key, out string? storedValue);
                    if (value is null)
                    {
                        if (isStored)
                        {
                            changes[descriptor.Key] = null;
                        }

                        continue;
                    }

                    if (MatchesBaseline(descriptor.Key, value))
                    {
                        if (isStored)
                        {
                            changes[descriptor.Key] = null;
                        }

                        continue;
                    }

                    if (!isStored || !string.Equals(storedValue, value, StringComparison.Ordinal))
                    {
                        changes[descriptor.Key] = value;
                    }
                }

                if (changes.Count > 0 || !existingValid)
                {
                    // A file that was invalid at startup was ignored; once the operator saves, replace it
                    // with a clean file holding only the accepted changes so the next reload uses it.
                    _settingsFile.ApplyChanges(changes, replaceExisting: !existingValid);
                    try
                    {
                        _configuration.Reload();
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException)
                    {
                        return new SettingsSaveResult(false, false, "The settings were written but could not be reloaded: " + ex.Message, []);
                    }

                    Recompute();
                    MailBridgeLog.MinimumLevel = _logLevel;
                    if (changes.Count > 0)
                    {
                        MailBridgeLog.Info("Settings", "Dashboard settings updated in " + _settingsFile.Path + ".");
                    }

                    return new SettingsSaveResult(true, false, changes.Count > 0 ? "Settings saved." : "No changes to save.", []);
                }

                Recompute();
                MailBridgeLog.MinimumLevel = _logLevel;
                return new SettingsSaveResult(true, false, "No changes to save.", []);
            }
            catch (InstanceSettingsException ex)
            {
                return new SettingsSaveResult(false, false, ex.Message, []);
            }
        }
    }

    private void Recompute()
    {
        _sources.Clear();
        _effective.Clear();
        _issues = [];
        _stored.Clear();
        bool settingsFileValid = true;
        try
        {
            IReadOnlyDictionary<string, string?> stored = _settingsFile.ReadValues();
            foreach (KeyValuePair<string, string?> pair in stored)
            {
                _stored[pair.Key] = pair.Value;
            }

            IReadOnlyList<InstanceSettingError> storedErrors = InstanceSettingsCatalog.Validate(_stored);
            if (storedErrors.Count > 0)
            {
                settingsFileValid = false;
                _stored.Clear();
                foreach (InstanceSettingError error in storedErrors)
                {
                    _issues.Add(new InstanceSettingError(
                        error.Key,
                        "The settings file value for " + error.Key + " is invalid (" + error.Message + "); the settings file was ignored."));
                }
            }
        }
        catch (InstanceSettingsException ex)
        {
            settingsFileValid = false;
            _stored.Clear();
            _issues.Add(new InstanceSettingError(
                string.Empty,
                "The settings file could not be read (" + ex.Message + "); the settings file was ignored."));
        }

        _useSettingsFile = settingsFileValid;
        MailBridgeOptions effectiveOptions = new();
        foreach (InstanceSettingDescriptor descriptor in InstanceSettingsCatalog.All)
        {
            SettingSource source = ResolveSource(descriptor, out string? raw);
            string canonical;
            string? error = null;
            if (raw is not null && InstanceSettingsCatalog.TryNormalize(descriptor, raw, out string normalized, out error))
            {
                canonical = normalized;
            }
            else
            {
                canonical = raw?.Trim() ?? _baseline[descriptor.Key];
                if (raw is not null)
                {
                    _issues.Add(new InstanceSettingError(descriptor.Key, error ?? "The value is not valid."));
                }
            }

            _sources[descriptor.Key] = source;
            _effective[descriptor.Key] = raw is null ? _baseline[descriptor.Key] : canonical;

            if (_issues.All(issue => !string.Equals(issue.Key, descriptor.Key, StringComparison.Ordinal)))
            {
                InstanceSettingsCatalog.SetValue(effectiveOptions, descriptor.Key, _effective[descriptor.Key]);
            }
        }

        _expectedFingerprint = InstanceSettingsCatalog.ComputeFingerprint(effectiveOptions);
        _logLevel = MailBridgeLog.ParseLevel(_effective[InstanceSettingsCatalog.LogMinimumLevel]);

        string? resolved = InstanceSettingsCatalog.ResolveBackupDirectory(
            _effective[InstanceSettingsCatalog.BackupDirectory],
            _paths,
            out string? backupError);
        if (resolved is null)
        {
            _backupDirectoryError = backupError;
            _backupDirectory = Path.Combine(_paths.DataDirectory, "backups");
            _issues.Add(new InstanceSettingError(InstanceSettingsCatalog.BackupDirectory, backupError ?? "The backup folder is not valid."));
        }
        else
        {
            _backupDirectoryError = null;
            _backupDirectory = resolved;
        }
    }

    private SettingSource ResolveSource(InstanceSettingDescriptor descriptor, out string? raw)
    {
        string fullKey = MailBridgeOptions.SectionName + ":" + descriptor.Key;
        raw = null;
        foreach (IConfigurationProvider provider in _configuration.Providers.Reverse())
        {
            if (!provider.TryGet(fullKey, out string? providerValue))
            {
                continue;
            }

            if (provider is EnvironmentVariablesConfigurationProvider)
            {
                raw = providerValue;
                return new SettingSource("environment", fullKey.Replace(":", "__", StringComparison.Ordinal));
            }

            if (provider is CommandLineConfigurationProvider)
            {
                raw = providerValue;
                return new SettingSource("commandline", "--" + fullKey);
            }

            // The settings file is read from the validated stored values below, so a source that
            // was not inserted because the file was invalid at startup still refreshes after a
            // save, and a lower provider with the key ends the provider scan.
            break;
        }

        if (_useSettingsFile && _stored.TryGetValue(descriptor.Key, out string? storedValue))
        {
            raw = storedValue;
            return new SettingSource("dashboard", null);
        }

        raw = _baseline[descriptor.Key];
        return _baselineFromAppsettings[descriptor.Key]
            ? new SettingSource("appsettings", null)
            : new SettingSource("default", null);
    }

    private bool MatchesBaseline(string key, string normalized)
    {
        if (string.Equals(_baseline[key], normalized, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(key, InstanceSettingsCatalog.BackupDirectory, StringComparison.Ordinal))
        {
            string resolved = ResolveDisplayPath(normalized);
            StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(_baselineBackupDirectory, resolved, comparison);
        }

        return false;
    }

    private string ResolveDisplayPath(string configured)
    {
        string? resolved = InstanceSettingsCatalog.ResolveBackupDirectory(
            configured,
            _paths,
            out _);
        return resolved ?? (string.IsNullOrWhiteSpace(configured) ? Path.Combine(_paths.DataDirectory, "backups") : configured);
    }

    private sealed record SettingSource(string Kind, string? OverrideName);
}
