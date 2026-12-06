using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using static SeaShelf.Application.BackupArchive;

namespace SeaShelf.Application;

public sealed class BackupService(IDatabaseMaintenance database, IAppPaths paths, IFileSystem files,
    TimeProvider clock, IAppLogger logger) : IBackupService, IBackupStartup
{
    private const string AutomaticPrefix = "SeaShelf-auto-";
    private const string AutomaticTimeFormat = "yyyyMMdd-HHmmssfffffff";
    private const string WalEntry = DatabaseEntry + "-wal";
    private const string SharedMemoryEntry = DatabaseEntry + "-shm";
    private const string RollbackIndex = "index.json";
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly BackupArchive archive = new(files);
    private string PendingArchive => Path.Combine(paths.BackupsDirectory, "restore-pending.zip");
    private string RollbackDirectory => Path.Combine(paths.BackupsDirectory, "restore-rollback");
    private string RollbackIndexPath => Path.Combine(RollbackDirectory, RollbackIndex);

    public Task<BackupResult> CreateAsync(string targetDirectory, CancellationToken ct = default) =>
        CreateAsync(targetDirectory, includeArtwork: true, ct);

    public async Task<BackupResult> CreateAsync(string targetDirectory, bool includeArtwork, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await CreateCoreAsync(targetDirectory, includeArtwork, automatic: false, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task<BackupResult?> RunAutomaticBackupAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            var previous = AutomaticBackups();
            if (previous.Length != 0 && now - previous[0].CreatedAt < TimeSpan.FromHours(24))
            {
                TrimAutomaticBackups(previous);
                return null;
            }

            var result = await CreateCoreAsync(paths.BackupsDirectory, includeArtwork: false, automatic: true, ct)
                .ConfigureAwait(false);
            if (result.Success)
                TrimAutomaticBackups(AutomaticBackups());
            return result;
        }
        catch (Exception ex) when (IsBackupError(ex))
        {
            logger.Error(ex, "自动备份失败");
            return new BackupResult(false, null, "自动备份失败，请查看日志。");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OperationResult<string>> RestoreAsync(string backupFilePath, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        var temporary = Path.Combine(paths.BackupsDirectory, $"restore-{Guid.NewGuid():N}.tmp");
        var stage = NewWorkspace();
        try
        {
            if (files.FileExists(RollbackIndexPath))
                return new(OperationStatus.Failed, null, "请先重新启动并完成上次恢复。");

            if (!files.FileExists(backupFilePath))
                return new(OperationStatus.NotFound, null, "找不到备份文件。");

            files.CreateDirectory(paths.BackupsDirectory);
            await CopyFileAsync(backupFilePath, temporary, ct).ConfigureAwait(false);
            await archive.ExtractVerifiedAsync(temporary, stage, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            files.MoveFile(temporary, PendingArchive, overwrite: true);
            return new(OperationStatus.Success, PendingArchive);
        }
        catch (Exception ex) when (IsBackupError(ex))
        {
            logger.Error(ex, "登记备份恢复失败");
            return new(OperationStatus.Failed, null, "备份文件无效、损坏或无法读取。");
        }
        finally
        {
            CleanFile(temporary);
            CleanDirectory(stage);
            gate.Release();
        }
    }

    public async Task ApplyPendingRestoreAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        var stage = NewWorkspace();
        try
        {
            if (!files.FileExists(PendingArchive))
            {
                CleanDirectory(RollbackDirectory);
                return;
            }

            if (files.FileExists(RollbackIndexPath))
                await RollBackAsync().ConfigureAwait(false);
            CleanDirectory(RollbackDirectory);

            var entries = await archive.ExtractVerifiedAsync(PendingArchive, stage, ct).ConfigureAwait(false);
            var affected = entries.Append(WalEntry).Append(SharedMemoryEntry).ToArray();
            await PreserveCurrentFilesAsync(affected, ct).ConfigureAwait(false);
            try
            {
                foreach (var name in affected)
                {
                    ct.ThrowIfCancellationRequested();
                    var destination = ResolveTarget(name);
                    if (name is WalEntry or SharedMemoryEntry)
                        files.DeleteFile(destination);
                    else
                        await InstallFileAsync(StagedPath(stage, name), destination, ct).ConfigureAwait(false);
                }

                files.DeleteFile(PendingArchive);
            }
            catch (Exception applyError)
            {
                try { await RollBackAsync().ConfigureAwait(false); }
                catch (Exception rollbackError)
                {
                    throw new AggregateException("恢复失败，已保留当前库的安全副本。", applyError, rollbackError);
                }

                throw;
            }

            CleanDirectory(RollbackDirectory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Error(ex, "启动时恢复备份失败");
            throw new IOException("恢复备份失败，请查看日志或选择其他备份。", ex);
        }
        finally
        {
            CleanDirectory(stage);
            gate.Release();
        }
    }

    private async Task<BackupResult> CreateCoreAsync(string directory, bool includeArtwork, bool automatic, CancellationToken ct)
    {
        var stage = NewWorkspace();
        string? temporary = null;
        try
        {
            var now = clock.GetUtcNow();
            files.CreateDirectory(directory);
            files.CreateDirectory(stage);
            var snapshotPath = Path.Combine(stage, DatabaseEntry);
            var snapshot = await database.CreateSnapshotAsync(snapshotPath, ct).ConfigureAwait(false);
            var sources = new Dictionary<string, string>
            {
                [DatabaseEntry] = snapshotPath,
                [SettingsEntry] = paths.SettingsPath
            };

            if (includeArtwork)
            {
                AddArtwork(sources, paths.ArtworkDirectory, ArtworkPrefix, ct);
                AddArtwork(sources, paths.GameCoverDirectory, ArtworkPrefix + "covers/", ct);
                AddArtwork(sources, paths.SteamCoverDirectory, ArtworkPrefix + "steam/", ct);
            }

            var name = automatic ? AutomaticPrefix + now.ToString(AutomaticTimeFormat, CultureInfo.InvariantCulture)
                : "SeaShelf-backup-" + now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            var output = Path.Combine(Path.GetFullPath(directory), name + ".zip");
            if (files.FileExists(output))
                output = Path.Combine(Path.GetFullPath(directory), $"{name}-{Guid.NewGuid():N}.zip");
            temporary = output + $".{Guid.NewGuid():N}.tmp";
            await archive.WriteAsync(temporary, sources, now, snapshot.SchemaVersion, snapshot.ItemCount, ct)
                .ConfigureAwait(false);
            await archive.ExtractVerifiedAsync(temporary, Path.Combine(stage, "verify"), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            files.MoveFile(temporary, output);
            return new BackupResult(true, output, null);
        }
        catch (Exception ex) when (IsBackupError(ex))
        {
            logger.Error(ex, "创建 SeaShelf 备份失败");
            return new BackupResult(false, null, "无法创建备份，请查看日志。");
        }
        finally
        {
            if (temporary is not null)
                CleanFile(temporary);
            CleanDirectory(stage);
        }
    }

    private async Task PreserveCurrentFilesAsync(string[] entries, CancellationToken ct)
    {
        files.CreateDirectory(RollbackDirectory);
        var safety = Path.Combine(paths.BackupsDirectory, $"pre-restore-{Guid.NewGuid():N}");
        foreach (var name in entries)
        {
            var source = ResolveTarget(name);
            if (!files.FileExists(source))
                continue;

            await CopyFileAsync(source, StagedPath(RollbackDirectory, name), ct).ConfigureAwait(false);
            if (name is DatabaseEntry or WalEntry or SharedMemoryEntry or SettingsEntry)
                await CopyFileAsync(StagedPath(RollbackDirectory, name), StagedPath(safety, name), ct).ConfigureAwait(false);
        }

        var temporary = RollbackIndexPath + ".tmp";
        await using (var output = files.CreateFile(temporary))
        {
            await JsonSerializer.SerializeAsync(output, entries, cancellationToken: ct).ConfigureAwait(false);
            await FlushAsync(output, ct).ConfigureAwait(false);
        }

        files.MoveFile(temporary, RollbackIndexPath);
    }

    private async Task RollBackAsync()
    {
        string[] entries;
        await using (var input = files.OpenRead(RollbackIndexPath))
            entries = await JsonSerializer.DeserializeAsync<string[]>(input).ConfigureAwait(false)
                ?? throw new InvalidDataException("恢复回滚记录无效。");

        foreach (var name in entries)
        {
            var destination = ResolveTarget(name);
            var preserved = StagedPath(RollbackDirectory, name);
            if (files.FileExists(preserved))
                await InstallFileAsync(preserved, destination, CancellationToken.None).ConfigureAwait(false);
            else if (files.FileExists(destination))
                files.DeleteFile(destination);
        }

        files.DeleteFile(RollbackIndexPath);
    }

    private string ResolveTarget(string name)
    {
        if (name == WalEntry)
            return CheckedPath(paths.DataDirectory, Path.GetFileName(paths.DatabasePath) + "-wal");
        if (name == SharedMemoryEntry)
            return CheckedPath(paths.DataDirectory, Path.GetFileName(paths.DatabasePath) + "-shm");

        ValidateName(name);
        if (name == DatabaseEntry)
            return CheckedPath(paths.DataDirectory, Path.GetFileName(paths.DatabasePath));
        if (name == SettingsEntry)
            return CheckedPath(paths.ConfigDirectory, Path.GetFileName(paths.SettingsPath));
        if (name.StartsWith(ArtworkPrefix + "covers/", StringComparison.Ordinal))
            return CheckedPath(paths.GameCoverDirectory, name[(ArtworkPrefix.Length + "covers/".Length)..]);
        if (name.StartsWith(ArtworkPrefix + "steam/", StringComparison.Ordinal))
            return CheckedPath(paths.SteamCoverDirectory, name[(ArtworkPrefix.Length + "steam/".Length)..]);
        if (name.StartsWith(ArtworkPrefix, StringComparison.Ordinal))
            return CheckedPath(paths.ArtworkDirectory, name[ArtworkPrefix.Length..]);

        throw new InvalidDataException("恢复路径无效。");
    }

    private string CheckedPath(string root, string relative)
    {
        var parent = Path.GetDirectoryName(root);
        if (parent is not null)
            RejectReparsePoint(parent, root);

        var current = root;
        foreach (var segment in relative.Split('/'))
        {
            var next = Path.Combine(current, segment);
            RejectReparsePoint(current, next);
            current = next;
        }

        return current;
    }

    private void RejectReparsePoint(string parent, string path)
    {
        if (files.DirectoryExists(parent) && files.EnumerateEntries(parent).Any(x => x.IsReparsePoint
            && string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("恢复目标包含文件系统链接。");
    }

    private async Task InstallFileAsync(string source, string destination, CancellationToken ct)
    {
        var temporary = destination + $".restore-{Guid.NewGuid():N}.tmp";
        try
        {
            await CopyFileAsync(source, temporary, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            files.MoveFile(temporary, destination, overwrite: true);
        }
        finally
        {
            CleanFile(temporary);
        }
    }

    private async Task CopyFileAsync(string source, string destination, CancellationToken ct)
    {
        files.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using var input = files.OpenRead(source);
        await using var output = files.CreateFile(destination);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
        await FlushAsync(output, ct).ConfigureAwait(false);
    }

    private static async Task FlushAsync(Stream output, CancellationToken ct)
    {
        await output.FlushAsync(ct).ConfigureAwait(false);
        if (output is FileStream file)
            file.Flush(flushToDisk: true);
    }

    private void AddArtwork(Dictionary<string, string> entries, string directory, string prefix, CancellationToken ct)
    {
        if (!files.DirectoryExists(directory))
            return;

        foreach (var entry in files.EnumerateEntries(directory).Where(x => !x.IsReparsePoint))
        {
            ct.ThrowIfCancellationRequested();
            var name = prefix + Path.GetFileName(entry.Path);
            if (entry.IsDirectory)
                AddArtwork(entries, entry.Path, name + "/", ct);
            else
                entries.Add(name, entry.Path);
        }
    }

    private AutomaticBackup[] AutomaticBackups()
    {
        if (!files.DirectoryExists(paths.BackupsDirectory))
            return [];

        var backups = new List<AutomaticBackup>();
        foreach (var entry in files.EnumerateEntries(paths.BackupsDirectory).Where(x => !x.IsDirectory && !x.IsReparsePoint))
        {
            var name = Path.GetFileName(entry.Path);
            if (name.StartsWith(AutomaticPrefix, StringComparison.Ordinal) && name.EndsWith(".zip", StringComparison.Ordinal)
                && DateTimeOffset.TryParseExact(name[AutomaticPrefix.Length..^4], AutomaticTimeFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt))
                backups.Add(new AutomaticBackup(entry.Path, createdAt));
        }

        return backups.OrderByDescending(x => x.CreatedAt).ToArray();
    }

    private void TrimAutomaticBackups(AutomaticBackup[] backups)
    {
        foreach (var excess in backups.Skip(7))
            CleanFile(excess.Path);
    }

    private string NewWorkspace() => Path.Combine(paths.BackupsDirectory, $"backup-work-{Guid.NewGuid():N}");

    private void CleanFile(string path)
    {
        try { if (files.FileExists(path)) files.DeleteFile(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { logger.Error(ex, "清理备份文件失败"); }
    }

    private void CleanDirectory(string path)
    {
        try { if (files.DirectoryExists(path)) files.DeleteDirectory(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { logger.Error(ex, "清理备份临时目录失败"); }
    }

    private static bool IsBackupError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or SqliteException or ArgumentException or NotSupportedException;

    private sealed record AutomaticBackup(string Path, DateTimeOffset CreatedAt);
}
