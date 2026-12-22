using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailBridge.Core.Logging;
using Microsoft.Data.Sqlite;

namespace MailBridge.Storage;

/// <summary>The counts of the records and files held in a backup archive.</summary>
/// <param name="Accounts">The number of account rows.</param>
/// <param name="Folders">The number of folder rows.</param>
/// <param name="Messages">The number of message rows, including locally deleted tombstones.</param>
/// <param name="Attachments">The number of attachment rows.</param>
/// <param name="OutgoingMessages">The number of outgoing queue rows.</param>
/// <param name="BlobFiles">The number of stored payload files under <c>messages/</c>.</param>
/// <param name="BlobBytes">The total size of the stored payload files in bytes.</param>
/// <param name="CertificateFiles">The number of certificate files under <c>certs/</c>.</param>
public sealed record BackupCounts(
    int Accounts,
    int Folders,
    int Messages,
    int Attachments,
    int OutgoingMessages,
    int BlobFiles,
    long BlobBytes,
    int CertificateFiles);

/// <summary>One file stored in a backup archive.</summary>
/// <param name="Path">The archive relative path, using forward slashes.</param>
/// <param name="SizeBytes">The size of the file in bytes.</param>
/// <param name="Sha256">The lowercase hexadecimal SHA-256 of the file.</param>
public sealed record BackupEntry(string Path, long SizeBytes, string Sha256);

/// <summary>The manifest stored as <c>manifest.json</c> at the root of a backup archive.</summary>
/// <param name="Format">The archive format name, <see cref="BackupManager.FormatName"/>.</param>
/// <param name="FormatVersion">The archive format version.</param>
/// <param name="CreatedUtc">When the archive was created.</param>
/// <param name="ApplicationVersion">The MailBridge version that created the archive.</param>
/// <param name="Migrations">The schema migrations recorded in the snapshotted database, in order.</param>
/// <param name="Counts">The counts of the records and files in the archive.</param>
/// <param name="Entries">Every file in the archive except the manifest itself.</param>
public sealed record BackupManifest(
    string Format,
    int FormatVersion,
    DateTimeOffset CreatedUtc,
    string ApplicationVersion,
    IReadOnlyList<string> Migrations,
    BackupCounts Counts,
    IReadOnlyList<BackupEntry> Entries)
{
    /// <summary>Whether the archive includes the per-instance account secrets key under <c>secrets/account-secrets.key</c>.</summary>
    [JsonIgnore]
    public bool IncludesSecretsKey => Entries is not null
        && Entries.Any(static entry => entry is not null && string.Equals(entry.Path, BackupManager.SecretsKeyEntryName, StringComparison.Ordinal));

    /// <summary>Whether the archive includes the dashboard settings file under <c>settings/settings.json</c>.</summary>
    [JsonIgnore]
    public bool IncludesSettings => Entries is not null
        && Entries.Any(static entry => entry is not null && string.Equals(entry.Path, BackupManager.SettingsEntryName, StringComparison.Ordinal));
}

/// <summary>The outcome of creating or verifying a backup archive.</summary>
/// <param name="ArchivePath">The absolute path of the archive.</param>
/// <param name="ArchiveBytes">The size of the archive file in bytes.</param>
/// <param name="Manifest">The validated manifest of the archive.</param>
public sealed record BackupSummary(string ArchivePath, long ArchiveBytes, BackupManifest Manifest);

/// <summary>The outcome of restoring a backup archive.</summary>
/// <param name="ArchivePath">The absolute path of the restored archive.</param>
/// <param name="Manifest">The validated manifest of the restored archive.</param>
/// <param name="PreRestoreDirectory">
/// The directory the replaced data was moved to, or null when the target held no data.
/// </param>
public sealed record RestoreSummary(string ArchivePath, BackupManifest Manifest, string? PreRestoreDirectory);

/// <summary>Progress of a backup, verify or restore operation.</summary>
/// <param name="Stage">The human readable stage name.</param>
/// <param name="FilesDone">How many files have been processed so far.</param>
/// <param name="FilesTotal">How many files the operation will process.</param>
/// <param name="BytesDone">How many bytes have been processed so far.</param>
/// <param name="BytesTotal">How many bytes the operation will process.</param>
public sealed record BackupProgress(string Stage, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal);

/// <summary>What can be read from a backup archive without extracting it.</summary>
/// <param name="ArchivePath">The absolute path of the archive.</param>
/// <param name="SizeBytes">The size of the archive file in bytes.</param>
/// <param name="LastWriteUtc">When the archive file was last written.</param>
/// <param name="Manifest">The validated manifest, or null when the archive could not be read.</param>
/// <param name="Error">Why the archive could not be read, or null when it could be read.</param>
public sealed record BackupArchiveInfo(
    string ArchivePath,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    BackupManifest? Manifest,
    string? Error);

/// <summary>
/// Creates, verifies and restores portable backup archives of a MailBridge data directory.
/// </summary>
/// <remarks>
/// An archive is a zip file with <c>manifest.json</c> at its root, a consistent snapshot of the metadata
/// database as <c>mailbridge.db</c>, every stored payload under <c>messages/</c> and the server
/// certificates under <c>certs/</c>. The per-instance account secrets key under <c>secrets/</c> is included
/// only when explicitly requested, because an archive containing it can decrypt stored environment values.
/// The dashboard settings file is included as <c>settings/settings.json</c> only when explicitly requested.
/// Browser profiles and logs are not included. The database snapshot is
/// taken through SQLite's online backup API, so a backup can be created while the service is running.
/// Restoring replaces the database, the payloads and the certificates, and requires the service and the
/// dashboard to be stopped. When the archive includes the account secrets key, restoring replaces that key
/// too and moves the previous key into the pre-restore directory with the replaced data. When the archive
/// includes the settings file, restoring replaces <c>settings.json</c> and moves the previous file into the
/// pre-restore directory; an archive without it leaves the current settings file untouched.
/// </remarks>
public sealed class BackupManager
{
    /// <summary>The format name written to every manifest.</summary>
    public const string FormatName = "mailbridge-backup";

    /// <summary>The archive format version this build writes and accepts.</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>The archive entry name of the per-instance account secrets key, included only when requested.</summary>
    public const string SecretsKeyEntryName = "secrets/account-secrets.key";

    /// <summary>The archive entry name of the dashboard settings file, included only when requested.</summary>
    public const string SettingsEntryName = "settings/settings.json";

    private const string ManifestEntryName = "manifest.json";
    private const string DatabaseEntryName = "mailbridge.db";
    private const string MessagesDirectoryName = "messages";
    private const string CertificatesDirectoryName = "certs";
    private const string SecretsDirectoryName = "secrets";
    private const string SecretsKeyFileName = "account-secrets.key";
    private const string SettingsFileName = "settings.json";
    private const string SettingsDirectoryName = "settings";
    private const string MessagesPrefix = MessagesDirectoryName + "/";
    private const string CertificatesPrefix = CertificatesDirectoryName + "/";
    private const int CopyBufferSize = 81920;
    private const long MaximumManifestBytes = 64L * 1024 * 1024;

    private static readonly JsonSerializerOptions _manifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _dataDirectory;
    private readonly string _databasePath;
    private readonly string _messagesDirectory;
    private readonly string _certificatesDirectory;
    private readonly string _secretsDirectory;
    private readonly string _secretsKeyPath;
    private readonly string _settingsPath;

    /// <summary>Initializes a manager over the given data directory layout.</summary>
    /// <param name="dataDirectory">The root data directory.</param>
    /// <param name="databasePath">The metadata database file.</param>
    /// <param name="messagesDirectory">The directory the stored payloads live in.</param>
    public BackupManager(string dataDirectory, string databasePath, string messagesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(messagesDirectory);
        _dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        _databasePath = Path.GetFullPath(databasePath);
        _messagesDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(messagesDirectory));
        _certificatesDirectory = Path.Combine(_dataDirectory, CertificatesDirectoryName);
        _secretsDirectory = Path.Combine(_dataDirectory, SecretsDirectoryName);
        _secretsKeyPath = Path.Combine(_secretsDirectory, SecretsKeyFileName);
        _settingsPath = Path.Combine(_dataDirectory, SettingsFileName);
    }

    /// <summary>The root data directory the manager reads and restores.</summary>
    public string DataDirectory => _dataDirectory;

    /// <summary>
    /// Writes a backup archive. The database is snapshotted online, so the service may keep running while
    /// the archive is written. The archive is written to a temporary file and moved into place only when
    /// it is complete.
    /// </summary>
    /// <param name="archivePath">The path of the archive to write.</param>
    /// <param name="overwrite">Whether an existing archive at the path may be replaced.</param>
    /// <param name="applicationVersion">The MailBridge version recorded in the manifest.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <param name="progress">Optional progress sink for the snapshot and archive stages.</param>
    /// <param name="includeSecrets">
    /// Whether to include the per-instance account secrets key (<c>secrets/account-secrets.key</c>) when it
    /// exists, so stored environment values stay readable after restoring on another instance.
    /// </param>
    /// <param name="includeSettings">
    /// Whether to include the dashboard settings file (<c>settings/settings.json</c>) when it exists.
    /// </param>
    /// <returns>The written archive and its manifest.</returns>
    public async Task<BackupSummary> CreateAsync(
        string archivePath,
        bool overwrite,
        string applicationVersion,
        CancellationToken cancellationToken,
        IProgress<BackupProgress>? progress = null,
        bool includeSecrets = false,
        bool includeSettings = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationVersion);
        cancellationToken.ThrowIfCancellationRequested();

        string target = Path.GetFullPath(archivePath);
        if (File.Exists(target) && !overwrite)
        {
            throw new MailStoreException(
                "BackupManager.CreateAsync: '" + target + "' already exists. Choose another path or pass --force to overwrite it.");
        }

        if (!File.Exists(_databasePath))
        {
            throw new MailStoreException(
                "BackupManager.CreateAsync: the database '" + _databasePath + "' does not exist. Start MailBridge or initialize the data directory first.");
        }

        string? targetDirectory = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(targetDirectory))
        {
            Directory.CreateDirectory(targetDirectory);
        }

        string stagingDirectory = Path.Combine(
            Path.GetTempPath(),
            "mailbridge-backup-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        string temporaryArchive = target + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            progress?.Report(new BackupProgress("Snapshotting database", 0, 1, 0, 0));
            string snapshotPath = Path.Combine(stagingDirectory, DatabaseEntryName);
            await SnapshotDatabaseAsync(_databasePath, snapshotPath, cancellationToken).ConfigureAwait(false);
            (BackupCounts databaseCounts, IReadOnlyList<string> migrations) = await ReadDatabaseInfoAsync(snapshotPath, cancellationToken).ConfigureAwait(false);

            List<(string EntryName, string SourcePath)> payloadFiles = CollectFiles(_messagesDirectory, MessagesDirectoryName);
            List<(string EntryName, string SourcePath)> certificateFiles = CollectFiles(_certificatesDirectory, CertificatesDirectoryName);
            List<(string EntryName, string SourcePath)> secretsKeyFiles = [];
            if (includeSecrets && File.Exists(_secretsKeyPath))
            {
                secretsKeyFiles.Add((SecretsKeyEntryName, _secretsKeyPath));
            }
            else if (includeSecrets)
            {
                MailBridgeLog.Warn(
                    "Backup",
                    "The account secrets key was requested for the backup but '" + _secretsKeyPath
                    + "' does not exist; the backup does not include a secrets key.");
            }

            List<(string EntryName, string SourcePath)> settingsFiles = [];
            if (includeSettings && File.Exists(_settingsPath))
            {
                settingsFiles.Add((SettingsEntryName, _settingsPath));
            }
            else if (includeSettings)
            {
                MailBridgeLog.Info(
                    "Backup",
                    "The settings file was requested for the backup but '" + _settingsPath
                    + "' does not exist; the backup does not include settings.");
            }

            int totalFiles = 1 + payloadFiles.Count + certificateFiles.Count + secretsKeyFiles.Count + settingsFiles.Count;
            long totalBytes = GetFileLengthSafe(snapshotPath);
            foreach ((string _, string sourcePath) in payloadFiles)
            {
                totalBytes += GetFileLengthSafe(sourcePath);
            }

            foreach ((string _, string sourcePath) in certificateFiles)
            {
                totalBytes += GetFileLengthSafe(sourcePath);
            }

            foreach ((string _, string sourcePath) in secretsKeyFiles)
            {
                totalBytes += GetFileLengthSafe(sourcePath);
            }

            foreach ((string _, string sourcePath) in settingsFiles)
            {
                totalBytes += GetFileLengthSafe(sourcePath);
            }

            List<BackupEntry> entries = [];
            BackupManifest manifest;
            int filesDone = 0;
            long bytesDone = 0;
            progress?.Report(new BackupProgress("Archiving files", 0, totalFiles, 0, totalBytes));

            await using (FileStream archiveStream = new(
                temporaryArchive,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (ZipArchive archive = new(archiveStream, ZipArchiveMode.Create))
            {
                BackupEntry databaseEntry = await AddFileEntryAsync(archive, DatabaseEntryName, snapshotPath, cancellationToken).ConfigureAwait(false);
                entries.Add(databaseEntry);
                filesDone++;
                bytesDone += databaseEntry.SizeBytes;
                progress?.Report(new BackupProgress("Archiving files", filesDone, totalFiles, bytesDone, totalBytes));

                long blobBytes = 0;
                foreach ((string entryName, string sourcePath) in payloadFiles)
                {
                    BackupEntry entry = await AddFileEntryAsync(archive, entryName, sourcePath, cancellationToken).ConfigureAwait(false);
                    entries.Add(entry);
                    blobBytes += entry.SizeBytes;
                    WarnIfPayloadHashDiffers(entry, sourcePath);
                    filesDone++;
                    bytesDone += entry.SizeBytes;
                    progress?.Report(new BackupProgress("Archiving files", filesDone, totalFiles, bytesDone, totalBytes));
                }

                foreach ((string entryName, string sourcePath) in certificateFiles)
                {
                    BackupEntry entry = await AddFileEntryAsync(archive, entryName, sourcePath, cancellationToken).ConfigureAwait(false);
                    entries.Add(entry);
                    filesDone++;
                    bytesDone += entry.SizeBytes;
                    progress?.Report(new BackupProgress("Archiving files", filesDone, totalFiles, bytesDone, totalBytes));
                }

                foreach ((string entryName, string sourcePath) in secretsKeyFiles)
                {
                    BackupEntry entry = await AddFileEntryAsync(archive, entryName, sourcePath, cancellationToken).ConfigureAwait(false);
                    entries.Add(entry);
                    filesDone++;
                    bytesDone += entry.SizeBytes;
                    progress?.Report(new BackupProgress("Archiving files", filesDone, totalFiles, bytesDone, totalBytes));
                }

                foreach ((string entryName, string sourcePath) in settingsFiles)
                {
                    BackupEntry entry = await AddFileEntryAsync(archive, entryName, sourcePath, cancellationToken).ConfigureAwait(false);
                    entries.Add(entry);
                    filesDone++;
                    bytesDone += entry.SizeBytes;
                    progress?.Report(new BackupProgress("Archiving files", filesDone, totalFiles, bytesDone, totalBytes));
                }

                BackupCounts counts = databaseCounts with
                {
                    BlobFiles = payloadFiles.Count,
                    BlobBytes = blobBytes,
                    CertificateFiles = certificateFiles.Count,
                };
                manifest = new BackupManifest(
                    FormatName,
                    CurrentFormatVersion,
                    DateTimeOffset.UtcNow,
                    applicationVersion,
                    migrations,
                    counts,
                    entries);
                progress?.Report(new BackupProgress("Finalizing archive", filesDone, totalFiles, bytesDone, totalBytes));
                byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, _manifestJson);
                ZipArchiveEntry manifestEntry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                await using Stream manifestStream = manifestEntry.Open();
                await manifestStream.WriteAsync(manifestBytes, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryArchive, target, overwrite: true);
            long archiveBytes = new FileInfo(target).Length;
            MailBridgeLog.Info(
                "Backup",
                "Backup created at " + target + " (" + archiveBytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes, "
                + manifest.Counts.Messages.ToString("N0", CultureInfo.InvariantCulture) + " messages, "
                + manifest.Counts.BlobFiles.ToString("N0", CultureInfo.InvariantCulture) + " payload files"
                + (manifest.IncludesSecretsKey ? ", including the account secrets key" : "")
                + (manifest.IncludesSettings ? ", including the settings file" : "") + ").");
            return new BackupSummary(target, archiveBytes, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            TryDeleteFile(temporaryArchive);
            throw new MailStoreException("BackupManager.CreateAsync failed: " + ex.Message, ex);
        }
        catch
        {
            TryDeleteFile(temporaryArchive);
            throw;
        }
        finally
        {
            TryDeleteDirectory(stagingDirectory);
        }
    }

    /// <summary>
    /// Reads the manifest of an archive without extracting or fully validating it, for listing available
    /// backups quickly. Read errors are reported in the result instead of being thrown.
    /// </summary>
    /// <param name="archivePath">The archive to inspect.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The archive details, or an error describing why the manifest could not be read.</returns>
    public async Task<BackupArchiveInfo> InspectArchiveAsync(string archivePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        string source = Path.GetFullPath(archivePath);
        long sizeBytes = 0;
        DateTimeOffset lastWriteUtc = default;
        try
        {
            FileInfo info = new(source);
            if (info.Exists)
            {
                sizeBytes = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc;
            }
            else
            {
                return new BackupArchiveInfo(source, 0, default, null, "The archive file does not exist.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BackupArchiveInfo(source, 0, default, null, ex.Message);
        }

        try
        {
            using FileStream archiveStream = new(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using ZipArchive archive = new(archiveStream, ZipArchiveMode.Read);
            ZipArchiveEntry? manifestEntry = archive.GetEntry(ManifestEntryName);
            if (manifestEntry is null)
            {
                return new BackupArchiveInfo(source, sizeBytes, lastWriteUtc, null, "The archive does not contain manifest.json.");
            }

            BackupManifest manifest = await ReadManifestAsync(manifestEntry, cancellationToken).ConfigureAwait(false);
            ValidateManifest(manifest);
            return new BackupArchiveInfo(source, sizeBytes, lastWriteUtc, manifest, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is MailStoreException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new BackupArchiveInfo(source, sizeBytes, lastWriteUtc, null, ex.Message);
        }
    }

    /// <summary>
    /// Verifies an archive without changing any data directory: every entry is extracted to a temporary
    /// directory and checked against the manifest checksums and counts, and the database snapshot is
    /// checked for integrity and schema compatibility with this build.
    /// </summary>
    /// <param name="archivePath">The archive to verify.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The verified archive and its manifest.</returns>
    public async Task<BackupSummary> VerifyAsync(string archivePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        string source = Path.GetFullPath(archivePath);
        if (!File.Exists(source))
        {
            throw new MailStoreException("BackupManager.VerifyAsync: archive '" + source + "' does not exist.");
        }

        string stagingDirectory = Path.Combine(
            Path.GetTempPath(),
            "mailbridge-verify-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            BackupManifest manifest = await ExtractAndValidateAsync(source, stagingDirectory, cancellationToken).ConfigureAwait(false);
            return new BackupSummary(source, new FileInfo(source).Length, manifest);
        }
        finally
        {
            TryDeleteDirectory(stagingDirectory);
        }
    }

    /// <summary>
    /// Restores an archive into the manager's data directory. The archive is fully extracted and validated
    /// in a staging directory before the target is touched. When the target already holds data, the
    /// existing database, payloads and certificates are moved into a <c>pre-restore-&lt;timestamp&gt;</c>
    /// directory inside the data directory first; logs and browser profiles are left alone.
    /// </summary>
    /// <param name="archivePath">The archive to restore.</param>
    /// <param name="force">Whether existing data in the target data directory may be replaced.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <param name="progress">Optional progress sink for the validation and restore stages.</param>
    /// <returns>The restored archive and the location of the replaced data, if there was any.</returns>
    /// <remarks>
    /// A <see cref="SqliteMailStore"/> in the same process should be reinitialized with
    /// <see cref="SqliteMailStore.InitializeAsync"/> after a restore when the archive included the account
    /// secrets key, so the store reads the restored key.
    /// </remarks>
    public async Task<RestoreSummary> RestoreAsync(
        string archivePath,
        bool force,
        CancellationToken cancellationToken,
        IProgress<BackupProgress>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        string source = Path.GetFullPath(archivePath);
        if (!File.Exists(source))
        {
            throw new MailStoreException("BackupManager.RestoreAsync: archive '" + source + "' does not exist.");
        }

        EnsureDatabaseNotInUse();
        string? parentDirectory = Path.GetDirectoryName(_dataDirectory);
        if (string.IsNullOrEmpty(parentDirectory))
        {
            throw new MailStoreException(
                "BackupManager.RestoreAsync: the data directory '" + _dataDirectory + "' has no parent directory to stage a restore in.");
        }

        Directory.CreateDirectory(parentDirectory);
        string stagingDirectory = Path.Combine(
            parentDirectory,
            "." + Path.GetFileName(_dataDirectory) + ".restore-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(stagingDirectory);
        string? preRestoreDirectory = null;
        try
        {
            progress?.Report(new BackupProgress("Validating backup archive", 0, 0, 0, 0));
            BackupManifest manifest = await ExtractAndValidateAsync(source, stagingDirectory, cancellationToken, progress).ConfigureAwait(false);
            bool hasExistingData = await HasExistingDataAsync(cancellationToken).ConfigureAwait(false);
            if (hasExistingData && !force)
            {
                throw new MailStoreException(
                    "BackupManager.RestoreAsync: the target data directory '" + _dataDirectory
                    + "' already contains MailBridge data. Pass --force to replace it; the existing data is moved to a pre-restore folder first.");
            }

            Directory.CreateDirectory(_dataDirectory);
            if (hasExistingData)
            {
                preRestoreDirectory = CreatePreRestoreDirectory();
            }

            // Idle pooled connections in this process keep the database and WAL files open on Windows,
            // which makes moving them into the pre-restore directory fail with a sharing violation.
            SqliteConnection.ClearAllPools();

            progress?.Report(new BackupProgress("Replacing local data", manifest.Entries.Count, manifest.Entries.Count, manifest.Counts.BlobBytes, manifest.Counts.BlobBytes));
            ApplyRestore(stagingDirectory, preRestoreDirectory, manifest.IncludesSecretsKey, manifest.IncludesSettings);
            MailBridgeLog.Info(
                "Backup",
                "Backup restored from " + source + " into " + _dataDirectory + " ("
                + manifest.Counts.Messages.ToString("N0", CultureInfo.InvariantCulture) + " messages, "
                + manifest.Counts.BlobFiles.ToString("N0", CultureInfo.InvariantCulture) + " payload files"
                + (manifest.IncludesSecretsKey ? ", account secrets key restored" : "")
                + (manifest.IncludesSettings ? ", settings file restored" : "") + ").");
            return new RestoreSummary(source, manifest, preRestoreDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            CleanupEmptyPreRestore(preRestoreDirectory);
            throw new MailStoreException("BackupManager.RestoreAsync failed: " + ex.Message, ex);
        }
        catch
        {
            CleanupEmptyPreRestore(preRestoreDirectory);
            throw;
        }
        finally
        {
            TryDeleteDirectory(stagingDirectory);
        }
    }

    private void EnsureDatabaseNotInUse()
    {
        if (!File.Exists(_databasePath))
        {
            return;
        }

        try
        {
            using FileStream probe = new(_databasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new MailStoreException(
                "BackupManager.RestoreAsync: the database '" + _databasePath
                + "' is in use. Stop the MailBridge service and dashboard before restoring.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new MailStoreException(
                "BackupManager.RestoreAsync: the database '" + _databasePath + "' could not be opened for writing: " + ex.Message, ex);
        }
    }

    private async Task<bool> HasExistingDataAsync(CancellationToken cancellationToken)
    {
        if (DirectoryHasFiles(_secretsDirectory) || DirectoryHasFiles(_messagesDirectory) || DirectoryHasFiles(_certificatesDirectory))
        {
            return true;
        }

        if (!File.Exists(_databasePath))
        {
            return false;
        }

        if (new FileInfo(_databasePath).Length == 0)
        {
            return false;
        }

        try
        {
            SqliteConnectionStringBuilder builder = new()
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            };
            await using SqliteConnection connection = new(builder.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM accounts)
                    + (SELECT COUNT(*) FROM folders)
                    + (SELECT COUNT(*) FROM messages)
                    + (SELECT COUNT(*) FROM attachments)
                    + (SELECT COUNT(*) FROM outgoing_queue)
                    + (SELECT COUNT(*) FROM forwarding_rules)
                    + (SELECT COUNT(*) FROM sync_state);
                """;
            object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return Convert.ToInt64(result ?? 0L, CultureInfo.InvariantCulture) > 0;
        }
        catch (SqliteException)
        {
            // A database that cannot be read is still data the operator has to keep or explicitly replace.
            return true;
        }
    }

    private string CreatePreRestoreDirectory()
    {
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string candidate = Path.Combine(_dataDirectory, "pre-restore-" + stamp);
        int suffix = 1;
        while (Directory.Exists(candidate) || File.Exists(candidate))
        {
            candidate = Path.Combine(_dataDirectory, "pre-restore-" + stamp + "-" + suffix.ToString(CultureInfo.InvariantCulture));
            suffix++;
        }

        Directory.CreateDirectory(candidate);
        return candidate;
    }

    private void ApplyRestore(string stagingDirectory, string? preRestoreDirectory, bool restoreSecretsKey, bool restoreSettings)
    {
        List<(string Name, string Path)> items =
        [
            (DatabaseEntryName, _databasePath),
            (DatabaseEntryName + "-wal", _databasePath + "-wal"),
            (DatabaseEntryName + "-shm", _databasePath + "-shm"),
            (MessagesDirectoryName, _messagesDirectory),
            (CertificatesDirectoryName, _certificatesDirectory),
        ];
        if (restoreSecretsKey)
        {
            // The archive replaces the per-instance key, so the previous key is preserved with the
            // rest of the replaced data. Archives without the key leave the existing key untouched.
            items.Add((SecretsDirectoryName, _secretsDirectory));
        }

        if (restoreSettings)
        {
            // Likewise, an archive with settings replaces settings.json and preserves the previous file;
            // an archive without settings leaves the current settings.json untouched.
            items.Add((SettingsFileName, _settingsPath));
        }

        List<(string From, string To)> movedOld = [];
        List<(string From, string To)> movedNew = [];
        try
        {
            if (preRestoreDirectory is not null)
            {
                foreach ((string name, string path) in items)
                {
                    if (!File.Exists(path) && !Directory.Exists(path))
                    {
                        continue;
                    }

                    string destination = Path.Combine(preRestoreDirectory, name);
                    MovePath(path, destination);
                    movedOld.Add((path, destination));
                }
            }
            else
            {
                // A fresh data directory may still hold an empty database or empty directories from an
                // earlier initialization; clear those so the restored items can take their place.
                foreach ((string _, string path) in items)
                {
                    if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                    {
                        Directory.Delete(path);
                    }
                    else if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
            }

            string stagedDatabase = Path.Combine(stagingDirectory, DatabaseEntryName);
            if (!File.Exists(stagedDatabase))
            {
                throw new MailStoreException("BackupManager.RestoreAsync: the staged database is missing.");
            }

            MovePath(stagedDatabase, _databasePath);
            movedNew.Add((stagedDatabase, _databasePath));

            List<(string Name, string Path)> directories =
            [
                (MessagesDirectoryName, _messagesDirectory),
                (CertificatesDirectoryName, _certificatesDirectory),
            ];
            if (restoreSecretsKey)
            {
                directories.Add((SecretsDirectoryName, _secretsDirectory));
            }

            foreach ((string name, string path) in directories)
            {
                string staged = Path.Combine(stagingDirectory, name);
                if (!Directory.Exists(staged))
                {
                    if (restoreSecretsKey && string.Equals(name, SecretsDirectoryName, StringComparison.Ordinal))
                    {
                        throw new MailStoreException("BackupManager.RestoreAsync: the staged account secrets key is missing.");
                    }

                    continue;
                }

                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                {
                    Directory.Delete(path);
                }

                MovePath(staged, path);
                movedNew.Add((staged, path));
                if (restoreSecretsKey && string.Equals(name, SecretsDirectoryName, StringComparison.Ordinal))
                {
                    RestrictSecretsPermissions();
                }
            }

            if (restoreSettings)
            {
                string stagedSettings = Path.Combine(stagingDirectory, SettingsDirectoryName, SettingsFileName);
                if (!File.Exists(stagedSettings))
                {
                    throw new MailStoreException("BackupManager.RestoreAsync: the staged settings file is missing.");
                }

                MovePath(stagedSettings, _settingsPath);
                movedNew.Add((stagedSettings, _settingsPath));
            }

            if (!Directory.Exists(_messagesDirectory))
            {
                Directory.CreateDirectory(_messagesDirectory);
            }
        }
        catch
        {
            foreach ((string from, string to) in movedNew.AsEnumerable().Reverse())
            {
                try
                {
                    if (File.Exists(to) || Directory.Exists(to))
                    {
                        MovePath(to, from);
                    }
                }
                catch (IOException)
                {
                    // Best effort rollback; the original failure is more important.
                }
                catch (UnauthorizedAccessException)
                {
                    // Best effort rollback; the original failure is more important.
                }
            }

            foreach ((string from, string to) in movedOld.AsEnumerable().Reverse())
            {
                try
                {
                    if (File.Exists(to) || Directory.Exists(to))
                    {
                        MovePath(to, from);
                    }
                }
                catch (IOException)
                {
                    // Best effort rollback; the original failure is more important.
                }
                catch (UnauthorizedAccessException)
                {
                    // Best effort rollback; the original failure is more important.
                }
            }

            throw;
        }
    }

    private void RestrictSecretsPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(
            _secretsDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(_secretsKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void CleanupEmptyPreRestore(string? preRestoreDirectory)
    {
        if (preRestoreDirectory is null || !Directory.Exists(preRestoreDirectory))
        {
            return;
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(preRestoreDirectory).Any())
            {
                Directory.Delete(preRestoreDirectory);
            }
        }
        catch (IOException)
        {
            // The empty directory is harmless; the restore failure is more important.
        }
        catch (UnauthorizedAccessException)
        {
            // The empty directory is harmless; the restore failure is more important.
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

            // The source runs in WAL mode and the backup copies the header; switching the snapshot to a
            // rollback journal leaves a single self-contained database file in the archive.
            await using SqliteCommand journal = destination.CreateCommand();
            journal.CommandText = "PRAGMA journal_mode=DELETE;";
            await journal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw new MailStoreException("BackupManager: the database could not be snapshotted: " + ex.Message, ex);
        }
    }

    private static async Task<(BackupCounts Counts, IReadOnlyList<string> Migrations)> ReadDatabaseInfoAsync(
        string databasePath,
        CancellationToken cancellationToken)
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

            await using (SqliteCommand check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA quick_check;";
                object? result = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (!string.Equals(result as string, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new MailStoreException(
                        "BackupManager: database quick_check failed: " + (result?.ToString() ?? "no result"));
                }
            }

            await using (SqliteCommand tables = connection.CreateCommand())
            {
                tables.CommandText = """
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE type = 'table' AND name IN (
                        'schema_version', 'accounts', 'folders', 'messages', 'attachments',
                        'message_blobs', 'outgoing_queue');
                    """;
                object? tableCount = await tables.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (Convert.ToInt64(tableCount ?? 0L, CultureInfo.InvariantCulture) != 7)
                {
                    throw new MailStoreException("BackupManager: the database is not a MailBridge metadata database.");
                }
            }

            List<string> migrations = [];
            Dictionary<string, string> embedded = MigrationRunner.GetEmbeddedMigrationInfo()
                .ToDictionary(static migration => migration.Version, static migration => migration.Checksum, StringComparer.Ordinal);
            await using (SqliteCommand selectMigrations = connection.CreateCommand())
            {
                selectMigrations.CommandText = "SELECT version, checksum FROM schema_version ORDER BY version;";
                await using SqliteDataReader reader = await selectMigrations.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    string version = reader.GetString(0);
                    string checksum = reader.GetString(1);
                    if (!embedded.TryGetValue(version, out string? expected))
                    {
                        throw new MailStoreException(
                            "BackupManager: the database records migration '" + version
                            + "', which is not known to this version of MailBridge. The backup was created by a newer build.");
                    }

                    if (!string.Equals(checksum, expected, StringComparison.Ordinal))
                    {
                        throw new MailStoreException(
                            "BackupManager: the database records a different checksum for migration '" + version + "' than this build expects.");
                    }

                    migrations.Add(version);
                }
            }

            if (migrations.Count == 0)
            {
                throw new MailStoreException("BackupManager: the database does not record any schema migration.");
            }

            BackupCounts counts;
            await using (SqliteCommand countCommand = connection.CreateCommand())
            {
                countCommand.CommandText = """
                    SELECT
                        (SELECT COUNT(*) FROM accounts),
                        (SELECT COUNT(*) FROM folders),
                        (SELECT COUNT(*) FROM messages),
                        (SELECT COUNT(*) FROM attachments),
                        (SELECT COUNT(*) FROM outgoing_queue);
                    """;
                await using SqliteDataReader reader = await countCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new MailStoreException("BackupManager: the database counts could not be read.");
                }

                counts = new BackupCounts(
                    checked((int)reader.GetInt64(0)),
                    checked((int)reader.GetInt64(1)),
                    checked((int)reader.GetInt64(2)),
                    checked((int)reader.GetInt64(3)),
                    checked((int)reader.GetInt64(4)),
                    0,
                    0,
                    0);
            }

            return (counts, migrations);
        }
        catch (SqliteException ex)
        {
            throw new MailStoreException("BackupManager: the database could not be validated: " + ex.Message, ex);
        }
    }

    private static async Task<BackupManifest> ExtractAndValidateAsync(
        string archivePath,
        string stagingDirectory,
        CancellationToken cancellationToken,
        IProgress<BackupProgress>? progress = null)
    {
        try
        {
            using FileStream archiveStream = new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using ZipArchive archive = new(archiveStream, ZipArchiveMode.Read);
            Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.Ordinal);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.FullName;
                if (!IsSafeEntryName(name))
                {
                    throw new MailStoreException("Backup archive contains an unsafe entry path '" + name + "'.");
                }

                if (!entries.TryAdd(name, entry))
                {
                    throw new MailStoreException("Backup archive contains duplicate entry '" + name + "'.");
                }
            }

            if (!entries.Remove(ManifestEntryName, out ZipArchiveEntry? manifestEntry))
            {
                throw new MailStoreException("Backup archive does not contain manifest.json.");
            }

            BackupManifest manifest = await ReadManifestAsync(manifestEntry!, cancellationToken).ConfigureAwait(false);
            ValidateManifest(manifest);

            if (entries.Count != manifest.Entries.Count)
            {
                throw new MailStoreException(
                    "Backup archive has " + entries.Count.ToString(CultureInfo.InvariantCulture) + " file entries but the manifest lists "
                    + manifest.Entries.Count.ToString(CultureInfo.InvariantCulture) + ".");
            }

            HashSet<string> declaredPaths = new(StringComparer.Ordinal);
            int totalFiles = manifest.Entries.Count;
            long totalBytes = 0;
            foreach (BackupEntry declared in manifest.Entries)
            {
                totalBytes += declared.SizeBytes;
            }

            int filesDone = 0;
            long bytesDone = 0;
            progress?.Report(new BackupProgress("Validating backup archive", 0, totalFiles, 0, totalBytes));
            foreach (BackupEntry declared in manifest.Entries)
            {
                if (!declaredPaths.Add(declared.Path))
                {
                    throw new MailStoreException("Backup manifest lists entry '" + declared.Path + "' more than once.");
                }

                if (!entries.TryGetValue(declared.Path, out ZipArchiveEntry? zipEntry))
                {
                    throw new MailStoreException("Backup archive is missing entry '" + declared.Path + "'.");
                }

                if (zipEntry.Length != declared.SizeBytes)
                {
                    throw new MailStoreException(
                        "Backup entry '" + declared.Path + "' is " + zipEntry.Length.ToString(CultureInfo.InvariantCulture)
                        + " bytes but the manifest says " + declared.SizeBytes.ToString(CultureInfo.InvariantCulture) + ".");
                }

                string destination = ResolveStagingPath(stagingDirectory, declared.Path);
                string? destinationDirectory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(destinationDirectory))
                {
                    Directory.CreateDirectory(destinationDirectory);
                }

                await using Stream input = zipEntry.Open();
                await using FileStream output = new(
                    destination,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    CopyBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[CopyBufferSize];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > declared.SizeBytes)
                    {
                        throw new MailStoreException(
                            "Backup entry '" + declared.Path + "' is larger than the manifest says.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                if (total != declared.SizeBytes)
                {
                    throw new MailStoreException(
                        "Backup entry '" + declared.Path + "' is " + total.ToString(CultureInfo.InvariantCulture)
                        + " bytes but the manifest says " + declared.SizeBytes.ToString(CultureInfo.InvariantCulture) + ".");
                }

                string actualHash = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(actualHash, declared.Sha256, StringComparison.Ordinal))
                {
                    throw new MailStoreException(
                        "Backup entry '" + declared.Path + "' does not match its SHA-256 checksum.");
                }

                filesDone++;
                bytesDone += declared.SizeBytes;
                progress?.Report(new BackupProgress("Validating backup archive", filesDone, totalFiles, bytesDone, totalBytes));
            }

            string databasePath = Path.Combine(stagingDirectory, DatabaseEntryName);
            if (!File.Exists(databasePath))
            {
                throw new MailStoreException("Backup archive does not contain mailbridge.db.");
            }

            (BackupCounts databaseCounts, IReadOnlyList<string> migrations) = await ReadDatabaseInfoAsync(databasePath, cancellationToken).ConfigureAwait(false);

            int blobFiles = 0;
            long blobBytes = 0;
            int certificateFiles = 0;
            int secretsKeyFiles = 0;
            int settingsFiles = 0;
            foreach (BackupEntry entry in manifest.Entries)
            {
                if (entry.Path.StartsWith(MessagesPrefix, StringComparison.Ordinal))
                {
                    blobFiles++;
                    blobBytes += entry.SizeBytes;
                }
                else if (entry.Path.StartsWith(CertificatesPrefix, StringComparison.Ordinal))
                {
                    certificateFiles++;
                }
                else if (string.Equals(entry.Path, SecretsKeyEntryName, StringComparison.Ordinal))
                {
                    secretsKeyFiles++;
                }
                else if (string.Equals(entry.Path, SettingsEntryName, StringComparison.Ordinal))
                {
                    settingsFiles++;
                }
                else if (!string.Equals(entry.Path, DatabaseEntryName, StringComparison.Ordinal))
                {
                    throw new MailStoreException("Backup manifest lists unexpected entry '" + entry.Path + "'.");
                }
            }

            if (secretsKeyFiles > 1)
            {
                throw new MailStoreException("Backup manifest lists the account secrets key more than once.");
            }

            if (settingsFiles > 1)
            {
                throw new MailStoreException("Backup manifest lists the settings file more than once.");
            }

            BackupCounts actualCounts = databaseCounts with
            {
                BlobFiles = blobFiles,
                BlobBytes = blobBytes,
                CertificateFiles = certificateFiles,
            };
            if (actualCounts != manifest.Counts)
            {
                throw new MailStoreException("Backup manifest counts do not match the archive contents.");
            }

            if (!manifest.Migrations.SequenceEqual(migrations, StringComparer.Ordinal))
            {
                throw new MailStoreException("Backup manifest migrations do not match the database snapshot.");
            }

            return manifest;
        }
        catch (InvalidDataException ex)
        {
            throw new MailStoreException("Backup archive is not a valid zip file: " + ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new MailStoreException("Backup archive could not be read: " + ex.Message, ex);
        }
    }

    private static async Task<BackupManifest> ReadManifestAsync(ZipArchiveEntry manifestEntry, CancellationToken cancellationToken)
    {
        if (manifestEntry.Length <= 0 || manifestEntry.Length > MaximumManifestBytes)
        {
            throw new MailStoreException(
                "Backup manifest has an invalid size of " + manifestEntry.Length.ToString(CultureInfo.InvariantCulture) + " bytes.");
        }

        await using Stream stream = manifestEntry.Open();
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        try
        {
            BackupManifest? manifest = JsonSerializer.Deserialize<BackupManifest>(buffer.ToArray(), _manifestJson);
            return manifest ?? throw new MailStoreException("Backup manifest is empty.");
        }
        catch (JsonException ex)
        {
            throw new MailStoreException("Backup manifest is not valid JSON: " + ex.Message, ex);
        }
        catch (NotSupportedException ex)
        {
            throw new MailStoreException("Backup manifest could not be read: " + ex.Message, ex);
        }
    }

    private static void ValidateManifest(BackupManifest manifest)
    {
        if (!string.Equals(manifest.Format, FormatName, StringComparison.Ordinal))
        {
            throw new MailStoreException(
                "Backup manifest has format '" + manifest.Format + "' instead of '" + FormatName + "'.");
        }

        if (manifest.FormatVersion != CurrentFormatVersion)
        {
            throw new MailStoreException(
                "Backup format version " + manifest.FormatVersion.ToString(CultureInfo.InvariantCulture)
                + " is not supported by this build (expected " + CurrentFormatVersion.ToString(CultureInfo.InvariantCulture) + ").");
        }

        if (manifest.ApplicationVersion is null || manifest.Migrations is null || manifest.Counts is null || manifest.Entries is null)
        {
            throw new MailStoreException("Backup manifest is incomplete.");
        }

        if (manifest.Counts.Accounts < 0 || manifest.Counts.Folders < 0 || manifest.Counts.Messages < 0
            || manifest.Counts.Attachments < 0 || manifest.Counts.OutgoingMessages < 0
            || manifest.Counts.BlobFiles < 0 || manifest.Counts.BlobBytes < 0 || manifest.Counts.CertificateFiles < 0)
        {
            throw new MailStoreException("Backup manifest counts are invalid.");
        }

        bool hasDatabase = false;
        foreach (BackupEntry entry in manifest.Entries)
        {
            if (entry is null || entry.Path is null || entry.Sha256 is null)
            {
                throw new MailStoreException("Backup manifest contains an incomplete entry.");
            }

            if (!IsSafeEntryName(entry.Path) || string.Equals(entry.Path, ManifestEntryName, StringComparison.Ordinal))
            {
                throw new MailStoreException("Backup manifest lists an unsafe entry path '" + entry.Path + "'.");
            }

            if (entry.SizeBytes < 0 || entry.Sha256.Length != 64 || !IsLowerHex(entry.Sha256))
            {
                throw new MailStoreException("Backup manifest entry '" + entry.Path + "' has an invalid size or checksum.");
            }

            if (string.Equals(entry.Path, SecretsKeyEntryName, StringComparison.Ordinal)
                && entry.SizeBytes != AccountSecretProtector.KeySizeBytes)
            {
                throw new MailStoreException(
                    "Backup manifest entry '" + entry.Path + "' is not a valid account secrets key size.");
            }

            if (string.Equals(entry.Path, DatabaseEntryName, StringComparison.Ordinal))
            {
                hasDatabase = true;
            }
        }

        if (!hasDatabase)
        {
            throw new MailStoreException("Backup manifest does not list mailbridge.db.");
        }
    }

    private static bool IsSafeEntryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 512)
        {
            return false;
        }

        if (name.Contains('\\', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal)
            || name.StartsWith('/') || name.EndsWith('/'))
        {
            return false;
        }

        if (string.Equals(name, ManifestEntryName, StringComparison.Ordinal)
            || string.Equals(name, DatabaseEntryName, StringComparison.Ordinal)
            || string.Equals(name, SecretsKeyEntryName, StringComparison.Ordinal)
            || string.Equals(name, SettingsEntryName, StringComparison.Ordinal))
        {
            return true;
        }

        if (!name.StartsWith(MessagesPrefix, StringComparison.Ordinal) && !name.StartsWith(CertificatesPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string[] segments = name.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }

            foreach (char character in segment)
            {
                if (character < 32 || character == 127 || character == '\\' || character == '/' || character == ':')
                {
                    return false;
                }

                if (OperatingSystem.IsWindows() && Path.GetInvalidFileNameChars().Contains(character))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static string ResolveStagingPath(string stagingDirectory, string entryName)
    {
        string path = stagingDirectory;
        foreach (string segment in entryName.Split('/'))
        {
            path = Path.Combine(path, segment);
        }

        path = Path.GetFullPath(path);
        string rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory)) + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(rootPrefix, comparison))
        {
            throw new MailStoreException("Backup entry '" + entryName + "' escapes the staging directory.");
        }

        return path;
    }

    private static async Task<BackupEntry> AddFileEntryAsync(
        ZipArchive archive,
        string entryName,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream target = entry.Open();
        await using FileStream source = new(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[CopyBufferSize];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total += read;
        }

        return new BackupEntry(entryName, total, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static void WarnIfPayloadHashDiffers(BackupEntry entry, string sourcePath)
    {
        string fileName = Path.GetFileName(sourcePath);
        if (!fileName.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string stem = fileName[..^4];
        if (BlobStore.IsValidHash(stem) && !string.Equals(stem, entry.Sha256, StringComparison.Ordinal))
        {
            MailBridgeLog.Warn(
                "Backup",
                "A stored payload does not match its content hash and was backed up as it is: " + entry.Path + ".");
        }
    }

    private static List<(string EntryName, string SourcePath)> CollectFiles(string rootDirectory, string prefix)
    {
        List<(string EntryName, string SourcePath)> files = [];
        if (!Directory.Exists(rootDirectory))
        {
            return files;
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Length == 0)
            {
                continue;
            }

            files.Add((prefix + "/" + relative, Path.GetFullPath(file)));
        }

        files.Sort(static (left, right) => string.CompareOrdinal(left.EntryName, right.EntryName));
        return files;
    }

    private static bool DirectoryHasFiles(string directory)
    {
        return Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any();
    }

    private static void MovePath(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
        }
        else
        {
            File.Move(source, destination);
        }
    }

    private static bool IsLowerHex(string value)
    {
        foreach (char character in value)
        {
            if (character is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // The temporary file is best effort cleanup; the original failure is more important.
        }
        catch (UnauthorizedAccessException)
        {
            // The temporary file is best effort cleanup; the original failure is more important.
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // The staging directory is best effort cleanup; the original failure is more important.
        }
        catch (UnauthorizedAccessException)
        {
            // The staging directory is best effort cleanup; the original failure is more important.
        }
    }

    private static long GetFileLengthSafe(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
