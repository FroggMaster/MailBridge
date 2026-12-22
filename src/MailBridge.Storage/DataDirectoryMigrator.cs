using System.Globalization;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using Microsoft.Data.Sqlite;

namespace MailBridge.Storage;

/// <summary>The number of files and total size of a directory tree.</summary>
/// <param name="FileCount">How many files the directory holds, recursively.</param>
/// <param name="TotalBytes">The sum of the file sizes in bytes.</param>
public sealed record DirectoryStats(int FileCount, long TotalBytes);

/// <summary>Small read-only measurements used by the storage view and the data directory migration.</summary>
public static class StorageInspector
{
    /// <summary>Measures a directory tree, returning zero counts when the directory does not exist.</summary>
    /// <param name="path">The directory to measure.</param>
    /// <returns>The file count and total bytes.</returns>
    public static DirectoryStats MeasureDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new DirectoryStats(0, 0);
        }

        int files = 0;
        long bytes = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    files++;
                    bytes += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file that disappears or cannot be stat'ed still counts as an entry.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The caller shows the partial measurement; the directory listing error is not fatal.
        }

        return new DirectoryStats(files, bytes);
    }

    /// <summary>Returns the size of a file, or zero when it does not exist.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>The size in bytes.</returns>
    public static long MeasureFile(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}

/// <summary>Progress of a data directory migration.</summary>
/// <param name="Stage">The human readable stage name.</param>
/// <param name="FilesDone">How many files have been copied so far.</param>
/// <param name="FilesTotal">How many files will be copied.</param>
/// <param name="BytesDone">How many bytes have been copied so far.</param>
/// <param name="BytesTotal">How many bytes will be copied.</param>
public sealed record MigrationProgress(string Stage, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal);

/// <summary>What a migration will copy and what it will leave in place.</summary>
/// <param name="CopyDatabase">Whether the database lives at the default data directory location and is copied.</param>
/// <param name="CopyMessages">Whether the message directory lives under the data directory and is copied.</param>
/// <param name="CopyProfiles">Whether the browser profiles live under the data directory and are copied.</param>
/// <param name="CopySecrets">Whether <c>secrets/</c> exists and is copied.</param>
/// <param name="CopyCertificates">Whether <c>certs/</c> exists and is copied.</param>
/// <param name="CopySettings">Whether <c>settings.json</c> exists and is copied.</param>
/// <param name="CopyBackups">Whether the backup folder is inside the data directory and the caller asked to copy it.</param>
/// <param name="BackupDirectory">The resolved backup folder.</param>
/// <param name="BackupFolderInsideDataDirectory">Whether the backup folder is inside the data directory.</param>
public sealed record MigrationPlan(
    bool CopyDatabase,
    bool CopyMessages,
    bool CopyProfiles,
    bool CopySecrets,
    bool CopyCertificates,
    bool CopySettings,
    bool CopyBackups,
    string BackupDirectory,
    bool BackupFolderInsideDataDirectory);

/// <summary>The outcome of a data directory migration copy and verification.</summary>
/// <param name="TargetDataDirectory">The new data directory.</param>
/// <param name="CopiedFiles">How many files were copied.</param>
/// <param name="CopiedBytes">How many bytes were copied.</param>
/// <param name="Plan">What was copied and what was left in place.</param>
/// <param name="Notes">Human readable notes about folders that stayed where they were.</param>
public sealed record MigrationResult(
    string TargetDataDirectory,
    int CopiedFiles,
    long CopiedBytes,
    MigrationPlan Plan,
    IReadOnlyList<string> Notes);

/// <summary>The outcome of validating a migration target before it is started.</summary>
/// <param name="Valid">Whether the target can be used.</param>
/// <param name="Message">Why the target cannot be used, when it cannot.</param>
/// <param name="ResolvedPath">The absolute target path, when it could be resolved.</param>
public sealed record MigrationTargetValidation(bool Valid, string Message, string? ResolvedPath = null);

/// <summary>
/// Copies a MailBridge data directory to a new location through SQLite's online backup API and plain file
/// copies, then verifies the copied database and that the copied file counts and sizes match. The source
/// directory is left untouched; the caller stops the sync service first and writes the data directory
/// pointer only after this succeeds.
/// </summary>
public sealed class DataDirectoryMigrator
{
    private const string DatabaseFileName = "mailbridge.db";
    private const string MessagesDirectoryName = "messages";
    private const string ProfilesDirectoryName = "profiles";
    private const string SecretsDirectoryName = "secrets";
    private const string CertificatesDirectoryName = "certs";
    private const string SettingsFileName = "settings.json";
    private const string BackupsDirectoryName = "backups";
    private const int CopyBufferSize = 81920;
    private const long FreeSpaceMarginBytes = 16L * 1024 * 1024;

    private static readonly string[] _countedTables =
    [
        "accounts",
        "folders",
        "messages",
        "attachments",
        "message_blobs",
        "outgoing_queue",
        "forwarding_rules",
        "forwarding_deliveries",
        "sync_state",
        "account_environment",
    ];

    private readonly MailBridgePaths _paths;
    private readonly string _backupDirectory;
    private readonly string _root;
    private readonly string _defaultDatabasePath;
    private readonly string _defaultMessagesDirectory;
    private readonly string _defaultProfilesDirectory;

    /// <summary>Creates a migrator for the given layout.</summary>
    /// <param name="paths">The resolved source paths.</param>
    /// <param name="backupDirectory">The resolved backup folder.</param>
    public DataDirectoryMigrator(MailBridgePaths paths, string backupDirectory)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        _paths = paths;
        _backupDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory));
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.DataDirectory));
        _defaultDatabasePath = Path.Combine(_root, DatabaseFileName);
        _defaultMessagesDirectory = Path.Combine(_root, MessagesDirectoryName);
        _defaultProfilesDirectory = Path.Combine(_root, ProfilesDirectoryName);
    }

    /// <summary>The source data directory.</summary>
    public string SourceDataDirectory => _root;

    /// <summary>Computes what a migration will copy.</summary>
    /// <param name="includeBackups">Whether the backup folder is copied when it is inside the data directory.</param>
    /// <returns>The plan.</returns>
    public MigrationPlan CreatePlan(bool includeBackups)
    {
        bool backupInside = InstanceSettingsCatalog.IsSameOrUnder(_backupDirectory, _root)
            && !string.Equals(_backupDirectory, _root, Compare);
        return new MigrationPlan(
            CopyDatabase: string.Equals(Path.GetFullPath(_paths.DatabasePath), _defaultDatabasePath, Compare),
            CopyMessages: string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.MessagesDirectory)), _defaultMessagesDirectory, Compare),
            CopyProfiles: string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.ProfilesDirectory)), _defaultProfilesDirectory, Compare),
            CopySecrets: Directory.Exists(Path.Combine(_root, SecretsDirectoryName)),
            CopyCertificates: Directory.Exists(Path.Combine(_root, CertificatesDirectoryName)),
            CopySettings: File.Exists(Path.Combine(_root, SettingsFileName)),
            CopyBackups: includeBackups && backupInside,
            BackupDirectory: _backupDirectory,
            BackupFolderInsideDataDirectory: backupInside);
    }

    /// <summary>Estimates how many bytes a migration with the given plan will copy.</summary>
    /// <param name="plan">The plan.</param>
    /// <returns>The approximate byte count.</returns>
    public long EstimateBytes(MigrationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        long total = 0;
        if (plan.CopyDatabase)
        {
            total += StorageInspector.MeasureFile(_paths.DatabasePath);
            total += StorageInspector.MeasureFile(_paths.DatabasePath + "-wal");
        }

        if (plan.CopyMessages)
        {
            total += StorageInspector.MeasureDirectory(_paths.MessagesDirectory).TotalBytes;
        }

        if (plan.CopyProfiles)
        {
            total += StorageInspector.MeasureDirectory(_paths.ProfilesDirectory).TotalBytes;
        }

        if (plan.CopySecrets)
        {
            total += StorageInspector.MeasureDirectory(Path.Combine(_root, SecretsDirectoryName)).TotalBytes;
        }

        if (plan.CopyCertificates)
        {
            total += StorageInspector.MeasureDirectory(Path.Combine(_root, CertificatesDirectoryName)).TotalBytes;
        }

        if (plan.CopySettings)
        {
            total += StorageInspector.MeasureFile(Path.Combine(_root, SettingsFileName));
        }

        if (plan.CopyBackups)
        {
            total += StorageInspector.MeasureDirectory(_backupDirectory).TotalBytes;
        }

        return total;
    }

    /// <summary>Validates that a destination can receive the data directory.</summary>
    /// <param name="sourceDirectory">The current data directory.</param>
    /// <param name="targetDirectory">The requested destination.</param>
    /// <param name="requiredBytes">The estimated number of bytes to copy.</param>
    /// <returns>The validation result.</returns>
    public static MigrationTargetValidation ValidateTarget(string sourceDirectory, string targetDirectory, long requiredBytes)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return new MigrationTargetValidation(false, "Enter a destination folder.");
        }

        string trimmed = targetDirectory.Trim();
        if (!Path.IsPathRooted(trimmed))
        {
            return new MigrationTargetValidation(false, "Enter an absolute path for the destination folder.");
        }

        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        string target;
        try
        {
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new MigrationTargetValidation(false, "The destination is not a valid path.");
        }

        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(target, source, comparison))
        {
            return new MigrationTargetValidation(false, "The destination is the current data directory.");
        }

        if (InstanceSettingsCatalog.IsSameOrUnder(target, source))
        {
            return new MigrationTargetValidation(false, "The destination cannot be inside the current data directory.", target);
        }

        if (InstanceSettingsCatalog.IsSameOrUnder(source, target))
        {
            return new MigrationTargetValidation(false, "The destination cannot contain the current data directory.", target);
        }

        if (File.Exists(target))
        {
            return new MigrationTargetValidation(false, "A file already exists at the destination path.", target);
        }

        bool created = false;
        try
        {
            if (Directory.Exists(target))
            {
                if (Directory.EnumerateFileSystemEntries(target).Any())
                {
                    return new MigrationTargetValidation(false, "The destination folder is not empty.", target);
                }
            }
            else
            {
                Directory.CreateDirectory(target);
                created = true;
            }

            string probe = Path.Combine(target, ".mailbridge-write-test-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
            File.WriteAllBytes(probe, []);
            File.Delete(probe);

            if (requiredBytes > 0)
            {
                string? root = Path.GetPathRoot(target);
                if (!string.IsNullOrEmpty(root))
                {
                    DriveInfo drive = new(root);
                    if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes + FreeSpaceMarginBytes)
                    {
                        DeleteIfCreatedEmpty(target, created);
                        return new MigrationTargetValidation(
                            false,
                            "The destination drive has " + FormatBytes(drive.AvailableFreeSpace) + " free, which is less than the "
                            + FormatBytes(requiredBytes) + " to copy plus a small margin.",
                            target);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            DeleteIfCreatedEmpty(target, created);
            return new MigrationTargetValidation(false, "The destination cannot be written: " + ex.Message, target);
        }

        if (created)
        {
            try
            {
                Directory.Delete(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The empty destination is harmless; the migration creates it again.
            }
        }

        return new MigrationTargetValidation(true, "The destination is ready.", target);
    }

    /// <summary>Copies the data directory to the target and verifies the copy.</summary>
    /// <param name="targetDirectory">The destination, already validated by <see cref="ValidateTarget"/>.</param>
    /// <param name="includeBackups">Whether the backup folder is copied when it is inside the data directory.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <param name="progress">Optional progress sink.</param>
    /// <returns>What was copied and notes about what stayed behind.</returns>
    public async Task<MigrationResult> MigrateAsync(
        string targetDirectory,
        bool includeBackups,
        CancellationToken cancellationToken,
        IProgress<MigrationProgress>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        MigrationTargetValidation validation = ValidateTarget(_root, target, 0);
        if (!validation.Valid)
        {
            throw new MailStoreException("DataDirectoryMigrator.MigrateAsync: " + validation.Message);
        }

        MigrationPlan plan = CreatePlan(includeBackups);
        List<string> notes = [];
        if (!plan.CopyDatabase)
        {
            notes.Add("The database is configured outside the data directory and stays at " + _paths.DatabasePath + ".");
        }

        if (!plan.CopyMessages)
        {
            notes.Add("The messages folder is configured outside the data directory and stays at " + _paths.MessagesDirectory + ".");
        }

        if (!plan.CopyProfiles)
        {
            notes.Add("The browser profiles folder is configured outside the data directory and stays at " + _paths.ProfilesDirectory + ".");
        }

        if (!plan.BackupFolderInsideDataDirectory)
        {
            notes.Add("The backup folder is outside the data directory and stays at " + _backupDirectory + ".");
        }
        else if (includeBackups && !plan.CopyBackups)
        {
            notes.Add("The backup folder was not copied.");
        }

        List<(string Source, string Destination, long Size)> copies = [];
        if (plan.CopyMessages)
        {
            AddDirectoryCopies(_paths.MessagesDirectory, Path.Combine(target, MessagesDirectoryName), copies);
        }

        if (plan.CopyProfiles)
        {
            AddDirectoryCopies(_paths.ProfilesDirectory, Path.Combine(target, ProfilesDirectoryName), copies);
        }

        if (plan.CopySecrets)
        {
            AddDirectoryCopies(Path.Combine(_root, SecretsDirectoryName), Path.Combine(target, SecretsDirectoryName), copies);
        }

        if (plan.CopyCertificates)
        {
            AddDirectoryCopies(Path.Combine(_root, CertificatesDirectoryName), Path.Combine(target, CertificatesDirectoryName), copies);
        }

        if (plan.CopySettings)
        {
            string settingsSource = Path.Combine(_root, SettingsFileName);
            copies.Add((settingsSource, Path.Combine(target, SettingsFileName), StorageInspector.MeasureFile(settingsSource)));
        }

        if (plan.CopyBackups)
        {
            string relativeBackups = Path.GetRelativePath(_root, _backupDirectory);
            AddDirectoryCopies(_backupDirectory, Path.Combine(target, relativeBackups), copies);
        }

        int totalFiles = (plan.CopyDatabase ? 1 : 0) + copies.Count;
        long totalBytes = copies.Sum(static copy => copy.Size) + (plan.CopyDatabase ? StorageInspector.MeasureFile(_paths.DatabasePath) : 0);
        int filesDone = 0;
        long bytesDone = 0;
        progress?.Report(new MigrationProgress("Creating the destination", 0, totalFiles, 0, totalBytes));
        Directory.CreateDirectory(target);

        if (plan.CopyDatabase)
        {
            progress?.Report(new MigrationProgress("Copying the database", filesDone, totalFiles, bytesDone, totalBytes));
            string destinationDatabase = Path.Combine(target, DatabaseFileName);
            await SnapshotDatabaseAsync(_paths.DatabasePath, destinationDatabase, cancellationToken).ConfigureAwait(false);
            long databaseBytes = StorageInspector.MeasureFile(destinationDatabase);
            filesDone++;
            bytesDone += databaseBytes;
            totalBytes = Math.Max(totalBytes, bytesDone + copies.Sum(static copy => copy.Size));
            progress?.Report(new MigrationProgress("Copying files", filesDone, totalFiles, bytesDone, totalBytes));
        }

        foreach ((string source, string destination, long size) in copies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await CopyFileAsync(source, destination, cancellationToken).ConfigureAwait(false);
            filesDone++;
            bytesDone += size;
            progress?.Report(new MigrationProgress("Copying files", filesDone, totalFiles, bytesDone, Math.Max(totalBytes, bytesDone)));
        }

        progress?.Report(new MigrationProgress("Verifying the copy", filesDone, totalFiles, bytesDone, Math.Max(totalBytes, bytesDone)));
        await VerifyCopyAsync(target, plan, copies, cancellationToken).ConfigureAwait(false);

        MailBridgeLog.Info(
            "Storage",
            "Data directory copied to " + target + " (" + filesDone.ToString("N0", CultureInfo.InvariantCulture) + " files, "
            + FormatBytes(bytesDone) + "); the copy was verified.");
        return new MigrationResult(target, filesDone, bytesDone, plan, notes);
    }

    private async Task VerifyCopyAsync(
        string target,
        MigrationPlan plan,
        IReadOnlyList<(string Source, string Destination, long Size)> copies,
        CancellationToken cancellationToken)
    {
        if (plan.CopyDatabase)
        {
            string destinationDatabase = Path.Combine(target, DatabaseFileName);
            if (!File.Exists(destinationDatabase))
            {
                throw new MailStoreException("The copied database is missing.");
            }

            await CheckQuickCheckAsync(destinationDatabase, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<(string Table, long Count)> sourceCounts = await ReadTableCountsAsync(_paths.DatabasePath, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<(string Table, long Count)> targetCounts = await ReadTableCountsAsync(destinationDatabase, cancellationToken).ConfigureAwait(false);
            if (sourceCounts.Count != targetCounts.Count || sourceCounts.Where((item, index) => item != targetCounts[index]).Any())
            {
                throw new MailStoreException("The copied database row counts do not match the source database.");
            }
        }

        foreach ((string source, string destination, long size) in copies)
        {
            if (!File.Exists(destination))
            {
                throw new MailStoreException("The copied file '" + destination + "' is missing.");
            }

            long copiedSize = new FileInfo(destination).Length;
            if (copiedSize != size)
            {
                throw new MailStoreException(
                    "The copied file '" + destination + "' is " + copiedSize.ToString(CultureInfo.InvariantCulture)
                    + " bytes instead of " + size.ToString(CultureInfo.InvariantCulture) + ".");
            }
        }

        if (plan.CopyMessages)
        {
            VerifyDirectoryStats(_paths.MessagesDirectory, Path.Combine(target, MessagesDirectoryName), "messages");
        }

        if (plan.CopyProfiles)
        {
            VerifyDirectoryStats(_paths.ProfilesDirectory, Path.Combine(target, ProfilesDirectoryName), "profiles");
        }

        if (plan.CopySecrets)
        {
            VerifyDirectoryStats(Path.Combine(_root, SecretsDirectoryName), Path.Combine(target, SecretsDirectoryName), "secrets");
        }

        if (plan.CopyCertificates)
        {
            VerifyDirectoryStats(Path.Combine(_root, CertificatesDirectoryName), Path.Combine(target, CertificatesDirectoryName), "certificates");
        }

        if (plan.CopyBackups)
        {
            string relativeBackups = Path.GetRelativePath(_root, _backupDirectory);
            VerifyDirectoryStats(_backupDirectory, Path.Combine(target, relativeBackups), "backups");
        }
    }

    private static void VerifyDirectoryStats(string source, string destination, string label)
    {
        DirectoryStats sourceStats = StorageInspector.MeasureDirectory(source);
        DirectoryStats destinationStats = StorageInspector.MeasureDirectory(destination);
        if (sourceStats.FileCount != destinationStats.FileCount || sourceStats.TotalBytes != destinationStats.TotalBytes)
        {
            throw new MailStoreException(
                "The copied " + label + " folder does not match: source has "
                + sourceStats.FileCount.ToString("N0", CultureInfo.InvariantCulture) + " files ("
                + FormatBytes(sourceStats.TotalBytes) + "), the copy has "
                + destinationStats.FileCount.ToString("N0", CultureInfo.InvariantCulture) + " files ("
                + FormatBytes(destinationStats.TotalBytes) + ").");
        }
    }

    private static void AddDirectoryCopies(string sourceDirectory, string destinationDirectory, List<(string Source, string Destination, long Size)> copies)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            return;
        }

        string sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        foreach (string file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceRoot, file);
            copies.Add((file, Path.Combine(destinationDirectory, relative), StorageInspector.MeasureFile(file)));
        }
    }

    private static async Task CopyFileAsync(string source, string destination, CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream input = new(
                source,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using FileStream output = new(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(output, CopyBufferSize, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MailStoreException("The file '" + source + "' could not be copied: " + ex.Message, ex);
        }
    }

    private static async Task SnapshotDatabaseAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        SqliteConnectionStringBuilder sourceBuilder = new()
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        SqliteConnectionStringBuilder destinationBuilder = new()
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };

        try
        {
            await using SqliteConnection source = new(sourceBuilder.ToString());
            await source.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (SqliteCommand timeout = source.CreateCommand())
            {
                timeout.CommandText = "PRAGMA busy_timeout=5000;";
                await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using SqliteConnection destination = new(destinationBuilder.ToString());
            await destination.OpenAsync(cancellationToken).ConfigureAwait(false);
            source.BackupDatabase(destination);

            await using SqliteCommand journal = destination.CreateCommand();
            journal.CommandText = "PRAGMA journal_mode=DELETE;";
            await journal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw new MailStoreException("The database could not be copied: " + ex.Message, ex);
        }
    }

    private static async Task CheckQuickCheckAsync(string databasePath, CancellationToken cancellationToken)
    {
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };

        try
        {
            await using SqliteConnection connection = new(builder.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check;";
            object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(result as string, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new MailStoreException("The copied database quick_check failed: " + (result?.ToString() ?? "no result"));
            }
        }
        catch (SqliteException ex)
        {
            throw new MailStoreException("The copied database could not be verified: " + ex.Message, ex);
        }
    }

    private static async Task<IReadOnlyList<(string Table, long Count)>> ReadTableCountsAsync(string databasePath, CancellationToken cancellationToken)
    {
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };

        string sql = "SELECT " + string.Join(", ", _countedTables.Select(static table => "(SELECT COUNT(*) FROM " + table + ")")) + ";";
        try
        {
            await using SqliteConnection connection = new(builder.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new MailStoreException("The database counts could not be read.");
            }

            List<(string Table, long Count)> counts = new(_countedTables.Length);
            for (int i = 0; i < _countedTables.Length; i++)
            {
                counts.Add((_countedTables[i], reader.GetInt64(i)));
            }

            return counts;
        }
        catch (SqliteException ex)
        {
            throw new MailStoreException("The database counts could not be read: " + ex.Message, ex);
        }
    }

    private static void DeleteIfCreatedEmpty(string path, bool created)
    {
        if (!created)
        {
            return;
        }

        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The empty destination folder is harmless.
        }
    }

    private static StringComparison Compare => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Formats a byte count for a message.</summary>
    /// <param name="bytes">The size in bytes.</param>
    /// <returns>A short human readable size.</returns>
    public static string FormatBytes(long bytes)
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
}
