using SeaShelf.Domain;

namespace SeaShelf.Application.Abstractions;

public enum ScrapeReason { NewItem, Manual, Retry, Recheck }

public sealed record ScrapeRunSummary(int Succeeded, int Failed, int Pending, bool StoppedOffline);

public sealed record ScrapeQueueStatus(
    int Pending, int Running, int Done, int Failed, bool IsPaused, bool IsOnline, string? LastError);

public interface IScrapeService
{
    Task EnqueueAsync(IReadOnlyCollection<long> itemIds, ScrapeReason reason, CancellationToken ct = default);
    Task<ScrapeQueueStatus> GetStatusAsync(CancellationToken ct = default);
    Task<ScrapeRunSummary> RunNowAsync(CancellationToken ct = default);
    void Pause();
    void Resume();
    Task RetryFailedAsync(CancellationToken ct = default);
    Task SetManualCoverAsync(long itemId, string localImagePath, CancellationToken ct = default);
    Task RestoreAutomaticCoverAsync(long itemId, CancellationToken ct = default);
    event EventHandler<ScrapeProgressEventArgs>? ProgressChanged;
}

public interface ISettingsService
{
    AppSettings Current { get; }
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
    Task ReloadAsync(CancellationToken ct = default);
    event EventHandler<SettingsChangedEventArgs>? Changed;
}

public sealed record BackupResult(bool Success, string? Path, string? Error);

public interface IBackupService
{
    Task<BackupResult> CreateAsync(string targetDirectory, CancellationToken ct = default);
    Task<BackupResult> CreateAsync(string targetDirectory, bool includeArtwork, CancellationToken ct = default);
    Task<OperationResult<string>> RestoreAsync(string backupFilePath, CancellationToken ct = default);
}

public interface IBackupStartup
{
    Task ApplyPendingRestoreAsync(CancellationToken ct = default);
    Task<BackupResult?> RunAutomaticBackupAsync(CancellationToken ct = default);
}
