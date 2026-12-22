using System.Globalization;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using MailBridge.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace MailBridge.Dashboard;

/// <summary>The state returned by the storage endpoints for the running migration.</summary>
internal sealed class StorageMigrationView
{
    public Guid Id { get; init; }

    public string Status { get; init; } = "idle";

    public string Stage { get; init; } = string.Empty;

    public string TargetDirectory { get; init; } = string.Empty;

    public string SourceDirectory { get; init; } = string.Empty;

    public bool IncludeBackups { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    public int FilesDone { get; init; }

    public int FilesTotal { get; init; }

    public long BytesDone { get; init; }

    public long BytesTotal { get; init; }

    public int Percent { get; init; }

    public string Message { get; init; } = string.Empty;

    public string? Error { get; init; }

    public string? NewDataDirectory { get; init; }

    public bool CanRestartDashboard { get; init; }
}

/// <summary>What the old data directory still holds after a move.</summary>
/// <param name="Path">The recorded previous data directory.</param>
/// <param name="Exists">Whether the directory still exists.</param>
/// <param name="SizeBytes">The size of everything below it.</param>
/// <param name="FileCount">How many files it holds.</param>
/// <param name="BackupArchiveCount">How many backup archives remain in its backups folder.</param>
/// <param name="TopLevelItems">The names of the top-level files and folders.</param>
/// <param name="MoreTopLevelItems">How many further top-level entries were not listed.</param>
/// <param name="BlockedReason">Why the directory cannot be deleted, or null when it can.</param>
/// <param name="CanDelete">Whether the delete action is allowed.</param>
internal sealed record PreviousDirectoryView(
    string Path,
    bool Exists,
    long SizeBytes,
    int FileCount,
    int BackupArchiveCount,
    IReadOnlyList<string> TopLevelItems,
    int MoreTopLevelItems,
    string? BlockedReason,
    bool CanDelete);

/// <summary>The outcome of asking to start a migration.</summary>
internal enum StorageStartOutcome
{
    Started,
    Busy,
    BackupBusy,
    InvalidTarget,
    ServiceNotManaged,
}

/// <summary>The outcome of an attempt to start a migration.</summary>
internal sealed record StorageStartResult(StorageStartOutcome Outcome, string Message, StorageMigrationView? Operation);

/// <summary>
/// Runs a data directory move in the background: stops the sync service, copies the database through
/// SQLite's online backup API plus the data folders, verifies the copy, writes the data directory pointer
/// and leaves the old directory in place for a later confirmed cleanup.
/// </summary>
internal sealed class StorageOperationManager
{
    private const string StatusRunning = "running";
    private const string StatusSucceeded = "succeeded";
    private const string StatusFailed = "failed";

    private readonly object _gate = new();
    private readonly MailBridgePaths _paths;
    private readonly SettingsManager _settings;
    private readonly BackupOperationManager _backups;
    private readonly SyncServiceSupervisor _supervisor;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly CancellationToken _shutdownToken;
    private MigrationState? _current;
    private string? _pendingRestartDataDirectory;

    internal StorageOperationManager(
        MailBridgePaths paths,
        SettingsManager settings,
        BackupOperationManager backups,
        SyncServiceSupervisor supervisor,
        IHostApplicationLifetime lifetime,
        CancellationToken shutdownToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(backups);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(lifetime);
        _paths = paths;
        _settings = settings;
        _backups = backups;
        _supervisor = supervisor;
        _lifetime = lifetime;
        _shutdownToken = shutdownToken;
    }

    /// <summary>Whether a migration is running, including its copy and verify stages.</summary>
    internal bool IsMigrationRunning
    {
        get
        {
            lock (_gate)
            {
                return _current is { Status: StatusRunning };
            }
        }
    }

    /// <summary>The new data directory once the operator asked to restart the dashboard, or null.</summary>
    internal string? PendingRestartDataDirectory
    {
        get
        {
            lock (_gate)
            {
                return _pendingRestartDataDirectory;
            }
        }
    }

    internal StorageMigrationView? GetOperationView()
    {
        lock (_gate)
        {
            return _current?.Snapshot();
        }
    }

    internal async Task<StorageStartResult> StartMigrationAsync(string? targetDirectory, bool includeBackups, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_current is { Status: StatusRunning })
            {
                return new StorageStartResult(StorageStartOutcome.Busy, "Another storage operation is already running.", _current.Snapshot());
            }

            if (_backups.IsOperationRunning)
            {
                return new StorageStartResult(
                    StorageStartOutcome.BackupBusy,
                    "A backup or restore operation is running. Wait for it to finish before moving the data directory.",
                    _current?.Snapshot());
            }
        }

        SyncServiceStatus? serviceStatus = await _supervisor.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (serviceStatus is not null && !_supervisor.IsChildRunning)
        {
            return new StorageStartResult(
                StorageStartOutcome.ServiceNotManaged,
                "The sync service is running but was not started by this dashboard. Stop it first, then try moving the data directory again.",
                GetOperationView());
        }

        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return new StorageStartResult(StorageStartOutcome.InvalidTarget, "Enter a destination folder.", GetOperationView());
        }

        DataDirectoryMigrator migrator = new(_paths, _settings.BackupDirectory);
        MigrationPlan plan = migrator.CreatePlan(includeBackups);
        long requiredBytes = migrator.EstimateBytes(plan);
        MigrationTargetValidation validation = DataDirectoryMigrator.ValidateTarget(_paths.DataDirectory, targetDirectory, requiredBytes);
        if (!validation.Valid || validation.ResolvedPath is null)
        {
            return new StorageStartResult(StorageStartOutcome.InvalidTarget, validation.Message, GetOperationView());
        }

        MigrationState state;
        lock (_gate)
        {
            if (_current is { Status: StatusRunning })
            {
                return new StorageStartResult(StorageStartOutcome.Busy, "Another storage operation is already running.", _current.Snapshot());
            }

            if (_backups.IsOperationRunning)
            {
                return new StorageStartResult(
                    StorageStartOutcome.BackupBusy,
                    "A backup or restore operation is running. Wait for it to finish before moving the data directory.",
                    _current?.Snapshot());
            }

            state = new MigrationState(validation.ResolvedPath, _paths.DataDirectory, includeBackups);
            _current = state;
        }

        _ = Task.Run(() => RunMigrationAsync(state, serviceStatus is not null));
        return new StorageStartResult(StorageStartOutcome.Started, "The data directory move started.", state.Snapshot());
    }

    internal OperationResult RequestDashboardRestart()
    {
        if (!Environment.UserInteractive)
        {
            return new OperationResult(
                false,
                "The dashboard is running as a service. Restart it with your service manager so it starts on the new data directory.");
        }

        DataDirectoryPointer? pointer = DataDirectoryPointer.Read();
        if (string.IsNullOrWhiteSpace(pointer?.DataDirectory))
        {
            return new OperationResult(false, "No moved data directory is recorded in the data directory pointer.");
        }

        string target = Path.GetFullPath(pointer.DataDirectory);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.TrimEndingDirectorySeparator(target), Path.TrimEndingDirectorySeparator(_paths.DataDirectory), comparison))
        {
            return new OperationResult(false, "The dashboard is already running on the recorded data directory.");
        }

        lock (_gate)
        {
            _pendingRestartDataDirectory = target;
        }

        MailBridgeLog.Info("Storage", "The dashboard is restarting on " + target + ".");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(800).ConfigureAwait(false);
            }
            finally
            {
                _lifetime.StopApplication();
            }
        });

        return new OperationResult(true, "The dashboard is restarting on " + target + ". Reconnect in a moment.");
    }

    internal PreviousDirectoryView? GetPreviousDirectoryInfo()
    {
        DataDirectoryPointer? pointer = DataDirectoryPointer.Read();
        if (string.IsNullOrWhiteSpace(pointer?.PreviousDataDirectory))
        {
            return null;
        }

        string previous;
        try
        {
            previous = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pointer.PreviousDataDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new PreviousDirectoryView(
                pointer.PreviousDataDirectory,
                false,
                0,
                0,
                0,
                [],
                0,
                "The recorded previous data directory is not a valid path.",
                false);
        }

        string? blocked = ValidatePreviousForCleanup(previous);
        bool exists = Directory.Exists(previous);
        if (!exists)
        {
            return new PreviousDirectoryView(previous, false, 0, 0, 0, [], 0, blocked, blocked is null);
        }

        DirectoryStats stats = StorageInspector.MeasureDirectory(previous);
        int backupCount = 0;
        HashSet<string> countedBackupDirectories = new(StringComparer.OrdinalIgnoreCase);
        void CountArchives(string directory)
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!countedBackupDirectories.Add(full))
            {
                return;
            }

            try
            {
                backupCount += Directory.EnumerateFiles(full, "*.zip", SearchOption.TopDirectoryOnly).Count();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Counting archives is informative only.
            }
        }

        CountArchives(Path.Combine(previous, "backups"));
        if (InstanceSettingsCatalog.IsSameOrUnder(_settings.BackupDirectory, _paths.DataDirectory)
            && !PathEquals(_settings.BackupDirectory, _paths.DataDirectory))
        {
            string relativeBackups = Path.GetRelativePath(_paths.DataDirectory, _settings.BackupDirectory);
            if (!string.IsNullOrEmpty(relativeBackups)
                && relativeBackups != "."
                && !relativeBackups.StartsWith("..", StringComparison.Ordinal))
            {
                CountArchives(Path.Combine(previous, relativeBackups));
            }
        }

        List<string> items = [];
        int more = 0;
        try
        {
            string[] entries = Directory.GetFileSystemEntries(previous)
                .OrderBy(static entry => Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase)
                .ToArray();
            for (int i = 0; i < entries.Length; i++)
            {
                if (i < 40)
                {
                    items.Add(Path.GetFileName(entries[i]) ?? entries[i]);
                }
                else
                {
                    more++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The listing is informative only.
        }

        return new PreviousDirectoryView(previous, true, stats.TotalBytes, stats.FileCount, backupCount, items, more, blocked, blocked is null);
    }

    internal OperationResult CleanupPrevious()
    {
        lock (_gate)
        {
            if (_current is { Status: StatusRunning })
            {
                return new OperationResult(false, "A storage operation is running. Wait for it to finish before cleaning up.");
            }
        }

        if (_backups.IsOperationRunning)
        {
            return new OperationResult(false, "A backup or restore operation is running. Wait for it to finish before cleaning up.");
        }

        DataDirectoryPointer? pointer = DataDirectoryPointer.Read();
        if (string.IsNullOrWhiteSpace(pointer?.PreviousDataDirectory))
        {
            return new OperationResult(false, "No previous data directory is recorded.");
        }

        string previous;
        try
        {
            previous = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pointer.PreviousDataDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new OperationResult(false, "The recorded previous data directory is not a valid path.");
        }

        string? blocked = ValidatePreviousForCleanup(previous);
        if (blocked is not null)
        {
            return new OperationResult(false, blocked);
        }

        if (Directory.Exists(previous))
        {
            try
            {
                Directory.Delete(previous, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new OperationResult(false, "The previous data directory could not be deleted: " + ex.Message);
            }
        }

        DataDirectoryPointer.ClearPreviousDirectory();
        MailBridgeLog.Info("Storage", "The previous data directory " + previous + " was deleted after the move.");
        return new OperationResult(true, "The previous data directory " + previous + " was deleted.");
    }

    private string? ValidatePreviousForCleanup(string previous)
    {
        string current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.DataDirectory));
        string backup = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_settings.BackupDirectory));
        string? root = Path.GetPathRoot(previous);
        if (!string.IsNullOrEmpty(root) && string.Equals(Path.TrimEndingDirectorySeparator(root), previous, Compare))
        {
            return "The recorded previous directory is a drive root, so it is not deleted.";
        }

        if (string.Equals(previous, current, Compare))
        {
            return "The recorded previous directory is the current data directory.";
        }

        if (string.Equals(previous, backup, Compare))
        {
            return "The recorded previous directory is the configured backup folder.";
        }

        if (InstanceSettingsCatalog.IsSameOrUnder(previous, current) || InstanceSettingsCatalog.IsSameOrUnder(current, previous))
        {
            return "The recorded previous directory overlaps the current data directory.";
        }

        if (InstanceSettingsCatalog.IsSameOrUnder(previous, backup) || InstanceSettingsCatalog.IsSameOrUnder(backup, previous))
        {
            return "The recorded previous directory overlaps the configured backup folder.";
        }

        return null;
    }

    private async Task RunMigrationAsync(MigrationState state, bool wasRunning)
    {
        bool restarted = false;
        try
        {
            SetStage(state, "Stopping the sync service", 0);
            OperationResult stop = await _supervisor.StopAsync(_shutdownToken).ConfigureAwait(false);
            if (!stop.Succeeded)
            {
                throw new InvalidOperationException("The sync service could not be stopped: " + stop.Message);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300), _shutdownToken).ConfigureAwait(false);
            SetStage(state, "Preparing the migration", 0);
            SqliteConnection.ClearAllPools();

            DataDirectoryMigrator migrator = new(_paths, _settings.BackupDirectory);
            IProgress<MigrationProgress> progress = new InlineProgress(item => ApplyProgress(state, item));
            MigrationResult result = await migrator
                .MigrateAsync(state.TargetDirectory, state.IncludeBackups, _shutdownToken, progress)
                .ConfigureAwait(false);

            SetStage(state, "Recording the new data directory", 100);
            DataDirectoryPointer pointer = DataDirectoryPointer.Read() ?? new DataDirectoryPointer();
            pointer.DataDirectory = result.TargetDataDirectory;
            pointer.PreviousDataDirectory = _paths.DataDirectory;
            pointer.MigratedUtc = DateTimeOffset.UtcNow;
            DataDirectoryPointer.Write(pointer);

            string message = "Data directory copied to " + result.TargetDataDirectory + " and verified ("
                + result.CopiedFiles.ToString("N0", CultureInfo.InvariantCulture) + " files, "
                + DataDirectoryMigrator.FormatBytes(result.CopiedBytes) + "). The dashboard must be restarted to use it. "
                + "The old directory was left in place at " + _paths.DataDirectory + " and can be deleted from the Settings tab after the restart.";
            foreach (string note in result.Notes)
            {
                message += " " + note;
            }

            lock (_gate)
            {
                if (ReferenceEquals(_current, state))
                {
                    state.Status = StatusSucceeded;
                    state.Stage = "Finished";
                    state.Percent = 100;
                    state.FinishedUtc = DateTimeOffset.UtcNow;
                    state.Message = message;
                    state.FilesDone = result.CopiedFiles;
                    state.FilesTotal = result.CopiedFiles;
                    state.BytesDone = result.CopiedBytes;
                    state.BytesTotal = result.CopiedBytes;
                    state.NewDataDirectory = result.TargetDataDirectory;
                    state.CanRestartDashboard = Environment.UserInteractive;
                }
            }

            MailBridgeLog.Info("Storage", message);
        }
        catch (OperationCanceledException)
        {
            if (wasRunning && await TryRestartAfterFailureAsync().ConfigureAwait(false))
            {
                restarted = true;
            }

            Fail(state, "The data directory move was cancelled because the dashboard is shutting down.", restarted);
        }
        catch (Exception ex)
        {
            if (wasRunning && await TryRestartAfterFailureAsync().ConfigureAwait(false))
            {
                restarted = true;
            }

            Fail(state, "The data directory move failed: " + ex.Message + (restarted ? " The sync service was restarted on the old directory." : string.Empty), restarted);
        }
    }

    private async Task<bool> TryRestartAfterFailureAsync()
    {
        try
        {
            OperationResult start = await _supervisor.StartAsync(CancellationToken.None).ConfigureAwait(false);
            if (!start.Succeeded)
            {
                MailBridgeLog.Warn("Storage", "The sync service could not be restarted after a failed migration: " + start.Message);
            }

            return start.Succeeded;
        }
        catch (Exception ex)
        {
            MailBridgeLog.Warn("Storage", "The sync service could not be restarted after a failed migration: " + ex.Message);
            return false;
        }
    }

    private void ApplyProgress(MigrationState state, MigrationProgress progress)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, state) || state.Status != StatusRunning)
            {
                return;
            }

            state.Stage = progress.Stage;
            state.FilesDone = Math.Max(0, progress.FilesDone);
            state.FilesTotal = Math.Max(0, progress.FilesTotal);
            state.BytesDone = Math.Max(0, progress.BytesDone);
            state.BytesTotal = Math.Max(0, progress.BytesTotal);
            if (progress.BytesTotal > 0)
            {
                state.Percent = ClampPercent(progress.BytesDone, progress.BytesTotal);
            }
            else if (progress.FilesTotal > 0)
            {
                state.Percent = ClampPercent(progress.FilesDone, progress.FilesTotal);
            }
        }
    }

    private void SetStage(MigrationState state, string stage, int percent)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, state) || state.Status != StatusRunning)
            {
                return;
            }

            state.Stage = stage;
            state.Percent = percent;
        }
    }

    private void Fail(MigrationState state, string message, bool serviceRestarted)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, state) && state.Status == StatusRunning)
            {
                state.Status = StatusFailed;
                state.Stage = "Failed";
                state.Error = message;
                state.Message = message;
                state.FinishedUtc = DateTimeOffset.UtcNow;
                state.ServiceRestarted = serviceRestarted;
            }
        }

        MailBridgeLog.Warn("Storage", message);
    }

    private static int ClampPercent(long done, long total)
    {
        if (total <= 0 || done <= 0)
        {
            return 0;
        }

        if (done >= total)
        {
            return 100;
        }

        double value = done * 100.0 / total;
        return Math.Clamp((int)value, 0, 100);
    }

    private sealed class InlineProgress : IProgress<MigrationProgress>
    {
        private readonly Action<MigrationProgress> _report;

        internal InlineProgress(Action<MigrationProgress> report)
        {
            _report = report;
        }

        public void Report(MigrationProgress value)
        {
            _report(value);
        }
    }

    private sealed class MigrationState
    {
        internal MigrationState(string targetDirectory, string sourceDirectory, bool includeBackups)
        {
            Id = Guid.NewGuid();
            Status = StatusRunning;
            Stage = "Starting the move";
            TargetDirectory = targetDirectory;
            SourceDirectory = sourceDirectory;
            IncludeBackups = includeBackups;
            StartedUtc = DateTimeOffset.UtcNow;
            Message = "Copying the data directory to " + targetDirectory + ".";
        }

        internal Guid Id { get; }

        internal string Status { get; set; }

        internal string Stage { get; set; }

        internal string TargetDirectory { get; }

        internal string SourceDirectory { get; }

        internal bool IncludeBackups { get; }

        internal DateTimeOffset StartedUtc { get; }

        internal DateTimeOffset? FinishedUtc { get; set; }

        internal int FilesDone { get; set; }

        internal int FilesTotal { get; set; }

        internal long BytesDone { get; set; }

        internal long BytesTotal { get; set; }

        internal int Percent { get; set; }

        internal string Message { get; set; }

        internal string? Error { get; set; }

        internal string? NewDataDirectory { get; set; }

        internal bool CanRestartDashboard { get; set; }

        internal bool ServiceRestarted { get; set; }

        internal StorageMigrationView Snapshot()
        {
            return new StorageMigrationView
            {
                Id = Id,
                Status = Status,
                Stage = Stage,
                TargetDirectory = TargetDirectory,
                SourceDirectory = SourceDirectory,
                IncludeBackups = IncludeBackups,
                StartedUtc = StartedUtc,
                FinishedUtc = FinishedUtc,
                FilesDone = FilesDone,
                FilesTotal = FilesTotal,
                BytesDone = BytesDone,
                BytesTotal = BytesTotal,
                Percent = Percent,
                Message = Message,
                Error = Error,
                NewDataDirectory = NewDataDirectory,
                CanRestartDashboard = CanRestartDashboard,
            };
        }
    }

    private static StringComparison Compare => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool PathEquals(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                Compare);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
