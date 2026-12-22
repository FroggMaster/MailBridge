using System.Globalization;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Logging;
using MailBridge.Storage;
using Microsoft.Data.Sqlite;

namespace MailBridge.Dashboard;

/// <summary>The outcome of an attempt to remove a backup archive from the backup folder.</summary>
internal enum BackupDeleteOutcome
{
    Removed,
    InvalidName,
    NotFound,
    Busy,
    Failed,
}

/// <summary>The outcome of removing a backup archive.</summary>
/// <param name="Outcome">Whether the archive was removed and, if not, why.</param>
/// <param name="Message">A human readable outcome message.</param>
internal sealed record BackupDeleteResult(BackupDeleteOutcome Outcome, string Message)
{
    internal bool Removed => Outcome == BackupDeleteOutcome.Removed;
}

/// <summary>The outcome of an attempt to start a backup or restore operation.</summary>
/// <param name="Started">Whether the operation started.</param>
/// <param name="Message">A human readable outcome message.</param>
/// <param name="Operation">The running operation or the most recent one.</param>
internal sealed record BackupStartResult(bool Started, string Message, BackupOperationView? Operation);

/// <summary>One archive in the backup folder as shown in the dashboard.</summary>
internal sealed class BackupListItemView
{
    public string Name { get; init; } = string.Empty;

    public string Path { get; init; } = string.Empty;

    public long SizeBytes { get; init; }

    public DateTimeOffset LastWriteUtc { get; init; }

    public DateTimeOffset? CreatedUtc { get; init; }

    public string? ApplicationVersion { get; init; }

    public BackupCounts? Counts { get; init; }

    public bool IncludesSecretsKey { get; init; }

    public bool IncludesSettings { get; init; }

    public string? Error { get; init; }
}

/// <summary>The operation state returned by the backup status endpoints.</summary>
internal sealed class BackupOperationView
{
    public Guid Id { get; init; }

    public string Kind { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public string Stage { get; init; } = string.Empty;

    public string ArchiveName { get; init; } = string.Empty;

    public string ArchivePath { get; init; } = string.Empty;

    public DateTimeOffset StartedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    public int FilesDone { get; init; }

    public int FilesTotal { get; init; }

    public long BytesDone { get; init; }

    public long BytesTotal { get; init; }

    public int Percent { get; init; }

    public string Message { get; init; } = string.Empty;

    public string? Error { get; init; }

    public BackupCounts? Counts { get; init; }

    public string? PreRestoreDirectory { get; init; }

    public bool ServiceRestarted { get; init; }

    public bool IncludesSecretsKey { get; init; }

    public bool IncludesSettings { get; init; }
}

/// <summary>The kind of dashboard operation that takes the shared exclusion gate.</summary>
internal enum OperationKind
{
    /// <summary>Creating a backup archive.</summary>
    Backup,

    /// <summary>Restoring an archive from disk or from an uploaded file.</summary>
    Restore,

    /// <summary>Copying the data directory to a new location.</summary>
    Migration,

    /// <summary>Deleting the previous data directory recorded after a move.</summary>
    CleanupPrevious,
}

/// <summary>
/// The single exclusion gate shared by the dashboard's backup, restore, upload restore, data directory
/// move and previous directory cleanup operations. Both managers lock <see cref="Gate"/> for their
/// operation state too, so checking what runs and reserving a new operation happen under the same lock.
/// </summary>
internal sealed class OperationCoordinator
{
    private object? _owner;
    private OperationKind? _kind;
    private bool _restartRequired;

    internal OperationCoordinator(object gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        Gate = gate;
    }

    /// <summary>The lock shared with the operation managers' state.</summary>
    internal object Gate { get; }

    /// <summary>Whether a migration completed and the dashboard has not restarted on the new directory yet.</summary>
    internal bool RestartRequired
    {
        get
        {
            lock (Gate)
            {
                return _restartRequired;
            }
        }

        set
        {
            lock (Gate)
            {
                _restartRequired = value;
            }
        }
    }

    /// <summary>The kind of the operation currently holding the gate, or null when none is running.</summary>
    internal OperationKind? ActiveKind
    {
        get
        {
            lock (Gate)
            {
                return _owner is null ? null : _kind;
            }
        }
    }

    /// <summary>Reserves the gate for an operation when none is running and no restart is pending.</summary>
    /// <param name="owner">The operation state that owns the reservation.</param>
    /// <param name="kind">The kind of operation being reserved.</param>
    /// <returns>Whether the reservation was granted.</returns>
    internal bool TryReserve(object owner, OperationKind kind)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (Gate)
        {
            if (_owner is not null || _restartRequired)
            {
                return false;
            }

            _owner = owner;
            _kind = kind;
            return true;
        }
    }

    /// <summary>Releases the gate when the given owner holds it.</summary>
    /// <param name="owner">The operation state that owns the reservation.</param>
    internal void Release(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (Gate)
        {
            if (ReferenceEquals(_owner, owner))
            {
                _owner = null;
                _kind = null;
            }
        }
    }
}

/// <summary>Runs dashboard backup and restore operations one at a time in the background.</summary>
internal sealed class BackupOperationManager
{
    private const string BackupArchivePrefix = "mailbridge-backup-";
    private const string ArchiveExtension = ".zip";

    private readonly object _gate = new();
    private readonly OperationCoordinator _operations;
    private readonly BackupManager _backups;
    private readonly SettingsManager _settings;
    private readonly SqliteMailStore _store;
    private readonly SyncServiceSupervisor _supervisor;
    private readonly CancellationToken _shutdownToken;
    private OperationState? _current;

    internal BackupOperationManager(
        MailBridge.Core.Configuration.MailBridgePaths paths,
        SettingsManager settings,
        SqliteMailStore store,
        SyncServiceSupervisor supervisor,
        CancellationToken shutdownToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(supervisor);
        _backups = new BackupManager(paths.DataDirectory, paths.DatabasePath, paths.MessagesDirectory);
        _settings = settings;
        _store = store;
        _supervisor = supervisor;
        _shutdownToken = shutdownToken;
        _operations = new OperationCoordinator(_gate);
    }

    /// <summary>The exclusion gate shared with the storage operation manager.</summary>
    internal OperationCoordinator Operations => _operations;

    internal string BackupsDirectory => _settings.BackupDirectory;

    internal bool IsOperationRunning
    {
        get
        {
            lock (_gate)
            {
                return _current is { Status: OperationState.Running };
            }
        }
    }

    /// <summary>Whether a restore operation is currently running (including an upload still being received).</summary>
    internal bool IsRestoreInProgress
    {
        get
        {
            lock (_gate)
            {
                return _current is { Kind: OperationState.RestoreKind, Status: OperationState.Running };
            }
        }
    }

    internal BackupOperationView? GetOperation()
    {
        lock (_gate)
        {
            return _current?.Snapshot();
        }
    }

    internal async Task<IReadOnlyList<BackupListItemView>> ListBackupsAsync(CancellationToken cancellationToken)
    {
        string backupsDirectory = BackupsDirectory;
        if (!Directory.Exists(backupsDirectory))
        {
            return [];
        }

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(backupsDirectory)
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(static file => file.Extension.Equals(ArchiveExtension, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static file => file.LastWriteTimeUtc)
                .ThenBy(static file => file.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MailStoreException("The backup folder could not be read: " + ex.Message, ex);
        }

        List<BackupListItemView> items = new(files.Count);
        foreach (FileInfo file in files)
        {
            BackupArchiveInfo info;
            try
            {
                info = await _backups.InspectArchiveAsync(file.FullName, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MailStoreException)
            {
                info = new BackupArchiveInfo(file.FullName, file.Length, file.LastWriteTimeUtc, null, ex.Message);
            }

            BackupManifest? manifest = info.Manifest;
            items.Add(new BackupListItemView
            {
                Name = file.Name,
                Path = info.ArchivePath,
                SizeBytes = info.SizeBytes,
                LastWriteUtc = info.LastWriteUtc,
                CreatedUtc = manifest?.CreatedUtc,
                ApplicationVersion = manifest?.ApplicationVersion,
                Counts = manifest?.Counts,
                IncludesSecretsKey = manifest?.IncludesSecretsKey == true,
                IncludesSettings = manifest?.IncludesSettings == true,
                Error = info.Error,
            });
        }

        return items;
    }

    internal BackupStartResult StartBackup(bool includeSecrets, bool includeSettings = false)
    {
        OperationState operation;
        lock (_gate)
        {
            string? blocked = GetStartBlockedMessage();
            if (blocked is not null)
            {
                return new BackupStartResult(false, blocked, _current?.Snapshot());
            }

            string backupsDirectory = BackupsDirectory;
            try
            {
                Directory.CreateDirectory(backupsDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new BackupStartResult(false, "The backup folder could not be created: " + ex.Message, null);
            }

            string archiveName = NextArchiveName(backupsDirectory);
            string archivePath = Path.Combine(backupsDirectory, archiveName);
            operation = OperationState.Start(
                OperationState.BackupKind,
                archiveName,
                archivePath,
                "Starting backup",
                includeSecrets
                    ? "Backup started, including the account secrets key."
                    : "Backup started.");
            operation.IncludesSecretsKey = includeSecrets;
            operation.IncludesSettings = includeSettings;
            if (!_operations.TryReserve(operation, OperationKind.Backup))
            {
                return new BackupStartResult(
                    false,
                    GetStartBlockedMessage() ?? "Another backup or restore operation is already running.",
                    _current?.Snapshot());
            }

            _current = operation;
        }

        _ = Task.Run(() => RunBackupAsync(operation));
        return new BackupStartResult(true, "Backup started.", operation.Snapshot());
    }

    internal bool TryResolveBackupName(string? name, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string trimmed = name.Trim();
        if (!string.Equals(trimmed, Path.GetFileName(trimmed), StringComparison.Ordinal)
            || trimmed is "." or ".."
            || !trimmed.EndsWith(ArchiveExtension, StringComparison.OrdinalIgnoreCase)
            || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        string backupsDirectory = BackupsDirectory;
        string candidate = Path.GetFullPath(Path.Combine(backupsDirectory, trimmed));
        string directoryPrefix = Path.TrimEndingDirectorySeparator(backupsDirectory) + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(directoryPrefix, comparison))
        {
            return false;
        }

        path = candidate;
        return true;
    }

    internal BackupDeleteResult DeleteBackup(string? name)
    {
        if (!TryResolveBackupName(name, out string archivePath))
        {
            return new BackupDeleteResult(BackupDeleteOutcome.InvalidName, "The backup name is not valid.");
        }

        lock (_gate)
        {
            if (_operations.RestartRequired)
            {
                return new BackupDeleteResult(
                    BackupDeleteOutcome.Busy,
                    "The data directory was moved. Restart the dashboard before removing backups.");
            }

            if (_operations.ActiveKind is { } active)
            {
                string blocked = active switch
                {
                    OperationKind.Migration => "A data directory move is running. Wait for it to finish before removing backups.",
                    OperationKind.CleanupPrevious => "The previous data directory is being deleted. Wait for it to finish before removing backups.",
                    _ => "Another backup or restore operation is already running.",
                };
                return new BackupDeleteResult(BackupDeleteOutcome.Busy, blocked);
            }

            if (_current is { Status: OperationState.Running })
            {
                return new BackupDeleteResult(BackupDeleteOutcome.Busy, "Another backup or restore operation is already running.");
            }

            if (!File.Exists(archivePath))
            {
                return new BackupDeleteResult(BackupDeleteOutcome.NotFound, "The backup archive was not found.");
            }

            try
            {
                File.Delete(archivePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new BackupDeleteResult(BackupDeleteOutcome.Failed, "The backup archive could not be removed: " + ex.Message);
            }
        }

        MailBridgeLog.Info("Backup", "Dashboard backup removed " + archivePath + ".");
        return new BackupDeleteResult(BackupDeleteOutcome.Removed, "Backup removed: " + Path.GetFileName(archivePath) + ".");
    }

    internal BackupStartResult StartRestoreFromArchive(string archivePath, string archiveName)
    {
        OperationState operation;
        lock (_gate)
        {
            string? blocked = GetStartBlockedMessage();
            if (blocked is not null)
            {
                return new BackupStartResult(false, blocked, _current?.Snapshot());
            }

            if (!File.Exists(archivePath))
            {
                return new BackupStartResult(false, "The backup archive was not found.", _current?.Snapshot());
            }

            operation = OperationState.Start(
                OperationState.RestoreKind,
                archiveName,
                archivePath,
                "Waiting to stop the sync service",
                "Restore started.");
            if (!_operations.TryReserve(operation, OperationKind.Restore))
            {
                return new BackupStartResult(
                    false,
                    GetStartBlockedMessage() ?? "Another backup or restore operation is already running.",
                    _current?.Snapshot());
            }

            _current = operation;
        }

        _ = Task.Run(() => RunRestoreAsync(operation, deleteSourceAfter: false));
        return new BackupStartResult(true, "Restore started.", operation.Snapshot());
    }

    internal BackupStartResult BeginUpload()
    {
        lock (_gate)
        {
            string? blocked = GetStartBlockedMessage();
            if (blocked is not null)
            {
                return new BackupStartResult(false, blocked, _current?.Snapshot());
            }

            OperationState operation = OperationState.Start(
                OperationState.RestoreKind,
                string.Empty,
                string.Empty,
                "Receiving the uploaded archive",
                "Uploading the backup archive.");
            if (!_operations.TryReserve(operation, OperationKind.Restore))
            {
                return new BackupStartResult(
                    false,
                    GetStartBlockedMessage() ?? "Another backup or restore operation is already running.",
                    _current?.Snapshot());
            }

            _current = operation;
            return new BackupStartResult(true, "Uploading the backup archive.", operation.Snapshot());
        }
    }

    internal BackupStartResult AbortUpload(Guid operationId, string message)
    {
        lock (_gate)
        {
            if (_current is { } operation && operation.Id == operationId && operation.Status == OperationState.Running)
            {
                operation.Fail(message);
                _operations.Release(operation);
                return new BackupStartResult(false, message, operation.Snapshot());
            }

            return new BackupStartResult(false, message, _current?.Snapshot());
        }
    }

    internal BackupStartResult LaunchUploadedRestore(Guid operationId, string temporaryPath, string archiveName)
    {
        OperationState operation;
        lock (_gate)
        {
            if (_current is not { } current || current.Id != operationId || current.Status != OperationState.Running)
            {
                return new BackupStartResult(false, "The upload operation is no longer active.", _current?.Snapshot());
            }

            current.ArchiveName = archiveName;
            current.ArchivePath = temporaryPath;
            current.Stage = "Waiting to stop the sync service";
            current.Message = "The archive was uploaded. Restore is starting.";
            operation = current;
        }

        _ = Task.Run(() => RunRestoreAsync(operation, deleteSourceAfter: true));
        return new BackupStartResult(true, "Restore started from the uploaded archive.", operation.Snapshot());
    }

    private string? GetStartBlockedMessage()
    {
        if (_operations.RestartRequired)
        {
            return "The data directory was moved. Restart the dashboard before starting a backup or restore.";
        }

        return _operations.ActiveKind switch
        {
            OperationKind.Migration => "A data directory move is already running. Wait for it to finish before starting a backup or restore.",
            OperationKind.CleanupPrevious => "The previous data directory is being deleted. Wait for it to finish before starting a backup or restore.",
            OperationKind.Backup or OperationKind.Restore => "Another backup or restore operation is already running.",
            null when _current is { Status: OperationState.Running } => "Another backup or restore operation is already running.",
            _ => null,
        };
    }

    private async Task RunBackupAsync(OperationState operation)
    {
        try
        {
            bool includeSecretsRequested = operation.IncludesSecretsKey;
            bool includeSettingsRequested = operation.IncludesSettings;
            IProgress<BackupProgress> progress = new InlineProgress(item => ApplyProgress(operation, item));
            BackupSummary summary = await _backups
                .CreateAsync(
                    operation.ArchivePath,
                    overwrite: false,
                    ApplicationServices.ProductVersion,
                    _shutdownToken,
                    progress,
                    includeSecretsRequested,
                    includeSettingsRequested)
                .ConfigureAwait(false);
            lock (_gate)
            {
                if (!ReferenceEquals(_current, operation))
                {
                    return;
                }

                bool includesSecretsKey = summary.Manifest.IncludesSecretsKey;
                bool includesSettings = summary.Manifest.IncludesSettings;
                operation.Status = OperationState.Succeeded;
                operation.Stage = "Finished";
                operation.Percent = 100;
                operation.FinishedUtc = DateTimeOffset.UtcNow;
                operation.Counts = summary.Manifest.Counts;
                operation.IncludesSecretsKey = includesSecretsKey;
                operation.IncludesSettings = includesSettings;
                string message = "Backup created: " + summary.ArchivePath + " (" + FormatBytes(summary.ArchiveBytes) + ").";
                if (includesSecretsKey)
                {
                    message += " The archive includes the account secrets key, so anyone who has it can decrypt stored environment variables, including the mail.com password. Store it securely.";
                }
                else if (includeSecretsRequested)
                {
                    message += " The account secrets key was requested but no key exists in the data directory yet, so the archive does not include one. Store the archive securely because it contains account settings and certificates.";
                }
                else
                {
                    message += " Store the archive securely because it contains account settings and certificates.";
                }

                if (includesSettings)
                {
                    message += " The archive includes the dashboard settings file.";
                }
                else if (includeSettingsRequested)
                {
                    message += " Settings were requested but no settings.json exists in the data directory yet, so the archive does not include settings.";
                }

                operation.Message = message;
            }

            MailBridgeLog.Info(
                "Backup",
                "Dashboard backup created " + summary.ArchivePath + " (" + FormatBytes(summary.ArchiveBytes) + ", "
                + summary.Manifest.Counts.Messages.ToString("N0", CultureInfo.InvariantCulture) + " messages).");
        }
        catch (OperationCanceledException)
        {
            FailOperation(operation, "The backup was cancelled because the dashboard is shutting down.");
        }
        catch (Exception ex)
        {
            FailOperation(operation, "The backup failed: " + ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                _operations.Release(operation);
            }
        }
    }

    private async Task RunRestoreAsync(OperationState operation, bool deleteSourceAfter)
    {
        bool wasRunning = false;
        bool restarted = false;
        try
        {
            SyncServiceStatus? before = await _supervisor.GetStatusAsync(_shutdownToken).ConfigureAwait(false);
            if (before is not null && !_supervisor.IsChildRunning)
            {
                // Stopping a sync service this dashboard did not start, then restarting it as a child,
                // would fight its real service manager while the restore replaces the files underneath it.
                throw new InvalidOperationException(
                    "The sync service is running but was not started by this dashboard. Stop it first, then try the restore again.");
            }

            wasRunning = before is not null;
            SetStage(operation, "Stopping the sync service", 0);
            OperationResult stop = await _supervisor.StopAsync(_shutdownToken).ConfigureAwait(false);
            if (!stop.Succeeded)
            {
                throw new InvalidOperationException("The sync service could not be stopped: " + stop.Message);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), _shutdownToken).ConfigureAwait(false);
            SetStage(operation, "Preparing restore", 0);
            SqliteConnection.ClearAllPools();

            IProgress<BackupProgress> progress = new InlineProgress(item => ApplyProgress(operation, item));
            RestoreSummary summary = await _backups
                .RestoreAsync(operation.ArchivePath, force: true, _shutdownToken, progress)
                .ConfigureAwait(false);

            // A backup made by an older build may not yet have the migrations this build knows.
            await _store.InitializeAsync(_shutdownToken).ConfigureAwait(false);
            _settings.Reload();

            string message = "Backup restored: "
                + summary.Manifest.Counts.Messages.ToString("N0", CultureInfo.InvariantCulture) + " messages, "
                + summary.Manifest.Counts.Attachments.ToString("N0", CultureInfo.InvariantCulture) + " attachments and "
                + summary.Manifest.Counts.Folders.ToString("N0", CultureInfo.InvariantCulture) + " folders.";
            if (summary.PreRestoreDirectory is not null)
            {
                message += " The previous data was moved to " + summary.PreRestoreDirectory + ".";
            }

            if (summary.Manifest.IncludesSecretsKey)
            {
                message += " The archive's account secrets key replaced the local key, so stored environment variables from the backup are readable again.";
            }

            if (summary.Manifest.IncludesSettings)
            {
                message += " The archive's settings file replaced settings.json; the dashboard's log level follows on the next dashboard start.";
            }

            SetStage(operation, "Restarting the sync service", 100);
            if (wasRunning)
            {
                OperationResult start = await _supervisor.StartAsync(_shutdownToken).ConfigureAwait(false);
                if (start.Succeeded)
                {
                    restarted = true;
                    message += " The sync service was restarted.";
                }
                else
                {
                    message += " The sync service could not be restarted: " + start.Message;
                }
            }
            else
            {
                message += " The sync service was not running before the restore and was left stopped.";
            }

            lock (_gate)
            {
                if (!ReferenceEquals(_current, operation))
                {
                    return;
                }

                operation.Status = OperationState.Succeeded;
                operation.Stage = "Finished";
                operation.Percent = 100;
                operation.FinishedUtc = DateTimeOffset.UtcNow;
                operation.Counts = summary.Manifest.Counts;
                operation.PreRestoreDirectory = summary.PreRestoreDirectory;
                operation.ServiceRestarted = restarted;
                operation.IncludesSecretsKey = summary.Manifest.IncludesSecretsKey;
                operation.IncludesSettings = summary.Manifest.IncludesSettings;
                operation.Message = message;
            }

            MailBridgeLog.Info("Backup", "Dashboard restore finished from " + summary.ArchivePath + ". " + message);
        }
        catch (OperationCanceledException)
        {
            string cancelled = "The restore was cancelled because the dashboard is shutting down.";
            if (wasRunning && await TryRestartAfterFailureAsync().ConfigureAwait(false))
            {
                restarted = true;
            }

            FailOperation(operation, cancelled, restarted);
        }
        catch (Exception ex)
        {
            if (wasRunning && await TryRestartAfterFailureAsync().ConfigureAwait(false))
            {
                restarted = true;
            }

            FailOperation(operation, "The restore failed: " + ex.Message, restarted);
        }
        finally
        {
            try
            {
                if (deleteSourceAfter)
                {
                    TryDeleteFile(operation.ArchivePath);
                }
            }
            finally
            {
                lock (_gate)
                {
                    _operations.Release(operation);
                }
            }
        }
    }

    private async Task<bool> TryRestartAfterFailureAsync()
    {
        try
        {
            OperationResult start = await _supervisor.StartAsync(CancellationToken.None).ConfigureAwait(false);
            if (!start.Succeeded)
            {
                MailBridgeLog.Warn("Backup", "The sync service could not be restarted after a failed restore: " + start.Message);
            }

            return start.Succeeded;
        }
        catch (Exception ex)
        {
            MailBridgeLog.Warn("Backup", "The sync service could not be restarted after a failed restore: " + ex.Message);
            return false;
        }
    }

    private void ApplyProgress(OperationState operation, BackupProgress progress)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, operation) || operation.Status != OperationState.Running)
            {
                return;
            }

            operation.Stage = progress.Stage;
            operation.FilesDone = Math.Max(0, progress.FilesDone);
            operation.FilesTotal = Math.Max(0, progress.FilesTotal);
            operation.BytesDone = Math.Max(0, progress.BytesDone);
            operation.BytesTotal = Math.Max(0, progress.BytesTotal);
            if (progress.BytesTotal > 0)
            {
                operation.Percent = ClampPercent(progress.BytesDone, progress.BytesTotal);
            }
            else if (progress.FilesTotal > 0)
            {
                operation.Percent = ClampPercent(progress.FilesDone, progress.FilesTotal);
            }
            else
            {
                operation.Percent = 0;
            }
        }
    }

    private void SetStage(OperationState operation, string stage, int percent)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, operation) || operation.Status != OperationState.Running)
            {
                return;
            }

            operation.Stage = stage;
            operation.Percent = percent;
        }
    }

    private void FailOperation(OperationState operation, string message, bool serviceRestarted = false)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, operation) && operation.Status == OperationState.Running)
            {
                operation.Fail(message);
                operation.ServiceRestarted = serviceRestarted;
            }
        }

        MailBridgeLog.Warn("Backup", message);
    }

    private string NextArchiveName(string backupsDirectory)
    {
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string candidate = BackupArchivePrefix + stamp + ArchiveExtension;
        int suffix = 1;
        while (File.Exists(Path.Combine(backupsDirectory, candidate)))
        {
            candidate = BackupArchivePrefix + stamp + "-" + suffix.ToString(CultureInfo.InvariantCulture) + ArchiveExtension;
            suffix++;
        }

        return candidate;
    }

    private static int ClampPercent(long done, long total)
    {
        if (total <= 0)
        {
            return 0;
        }

        if (done <= 0)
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

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup of the uploaded temporary archive.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup of the uploaded temporary archive.
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? bytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes"
            : value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private sealed class InlineProgress : IProgress<BackupProgress>
    {
        private readonly Action<BackupProgress> _report;

        internal InlineProgress(Action<BackupProgress> report)
        {
            _report = report;
        }

        public void Report(BackupProgress value)
        {
            _report(value);
        }
    }

    private sealed class OperationState
    {
        internal const string BackupKind = "backup";
        internal const string RestoreKind = "restore";
        internal const string Running = "running";
        internal const string Succeeded = "succeeded";
        internal const string Failed = "failed";

        private OperationState(string kind, string archiveName, string archivePath, string stage, string message)
        {
            Id = Guid.NewGuid();
            Kind = kind;
            Status = Running;
            Stage = stage;
            ArchiveName = archiveName;
            ArchivePath = archivePath;
            StartedUtc = DateTimeOffset.UtcNow;
            Message = message;
        }

        internal Guid Id { get; }

        internal string Kind { get; }

        internal string Status { get; set; }

        internal string Stage { get; set; }

        internal string ArchiveName { get; set; }

        internal string ArchivePath { get; set; }

        internal DateTimeOffset StartedUtc { get; }

        internal DateTimeOffset? FinishedUtc { get; set; }

        internal int FilesDone { get; set; }

        internal int FilesTotal { get; set; }

        internal long BytesDone { get; set; }

        internal long BytesTotal { get; set; }

        internal int Percent { get; set; }

        internal string Message { get; set; }

        internal string? Error { get; set; }

        internal BackupCounts? Counts { get; set; }

        internal string? PreRestoreDirectory { get; set; }

        internal bool ServiceRestarted { get; set; }

        internal bool IncludesSecretsKey { get; set; }

        internal bool IncludesSettings { get; set; }

        internal static OperationState Start(string kind, string archiveName, string archivePath, string stage, string message)
        {
            return new OperationState(kind, archiveName, archivePath, stage, message);
        }

        internal void Fail(string message)
        {
            Status = Failed;
            Stage = "Failed";
            Error = message;
            Message = message;
            FinishedUtc = DateTimeOffset.UtcNow;
        }

        internal BackupOperationView Snapshot()
        {
            return new BackupOperationView
            {
                Id = Id,
                Kind = Kind,
                Status = Status,
                Stage = Stage,
                ArchiveName = ArchiveName,
                ArchivePath = ArchivePath,
                StartedUtc = StartedUtc,
                FinishedUtc = FinishedUtc,
                FilesDone = FilesDone,
                FilesTotal = FilesTotal,
                BytesDone = BytesDone,
                BytesTotal = BytesTotal,
                Percent = Percent,
                Message = Message,
                Error = Error,
                Counts = Counts,
                PreRestoreDirectory = PreRestoreDirectory,
                ServiceRestarted = ServiceRestarted,
                IncludesSecretsKey = IncludesSecretsKey,
                IncludesSettings = IncludesSettings,
            };
        }
    }
}
