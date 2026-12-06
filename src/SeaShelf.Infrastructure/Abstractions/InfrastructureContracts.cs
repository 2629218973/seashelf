using SeaShelf.Domain;

namespace SeaShelf.Infrastructure.Abstractions;

public interface IAppPaths
{
    string InstallDirectory { get; }
    string DataDirectory { get; }
    string DatabasePath { get; }
    string BackupsDirectory { get; }
    string CacheDirectory { get; }
    string ArtworkDirectory { get; }
    string ThumbnailsDirectory { get; }
    string SubtitleCacheDirectory { get; }
    string SteamCoverDirectory { get; }
    string GameCoverDirectory { get; }
    string LogsDirectory { get; }
    string ConfigDirectory { get; }
    string SettingsPath { get; }
    string SettingsBackupPath { get; }
    void EnsureDirectories();
}

public interface IConfigStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}

public enum ConfigLoadWarning { RecoveredBackup, TmdbKeyUnavailable, SteamGridDbKeyUnavailable }

public sealed record ConfigLoadDetails(AppSettings Settings, IReadOnlyList<ConfigLoadWarning> Warnings)
{
    public IReadOnlyList<ConfigLoadWarning> Warnings { get; } = Array.AsReadOnly(Warnings.ToArray());
}

public interface IConfigRecovery
{
    ConfigLoadDetails LoadWithDetails();
    AppSettings Reset();
}

public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

public interface INetworkMonitor
{
    bool IsOnline { get; }
    Task RefreshAsync(CancellationToken ct = default);
    event EventHandler<bool>? OnlineChanged;
}

public interface IConnectivityFailureReporter
{
    Task ReportConnectivityFailureAsync(CancellationToken ct = default);
}

public interface IAppLogger
{
    void Info(string template, params object?[] args);
    void Warn(string template, params object?[] args);
    void Error(Exception ex, string template, params object?[] args);
}

public interface ILogExporter
{
    Task<OperationResult<string>> ExportAsync(
        string destinationDirectory, bool hideUserName, CancellationToken ct = default);
}

public sealed record FileSystemEntry(string Path, bool IsDirectory, bool IsReparsePoint);

public sealed record FileStamp(long SizeBytes, DateTimeOffset ModifiedAtUtc);

public interface IFileSystem
{
    bool FileExists(string path);
    bool DirectoryExists(string path);
    IEnumerable<FileSystemEntry> EnumerateEntries(string directory);
    FileStamp GetFileStamp(string path);
    Stream OpenRead(string path);
    Stream CreateFile(string path);
    void CreateDirectory(string path);
    void MoveFile(string source, string destination, bool overwrite = false);
    void ReplaceFile(string source, string destination, string? backupPath);
    void DeleteFile(string path);
    void DeleteDirectory(string directory, bool recursive = false);
}

public interface IProcessExecutor
{
    Task<ProcessOutput> ExecuteAsync(ProcessRequest request, TimeSpan timeout, CancellationToken ct = default);
}

public sealed record ProcessRequest(
    string FileName, IReadOnlyList<string> Arguments, string? WorkingDirectory = null)
{
    public IReadOnlyList<string> Arguments { get; } = Array.AsReadOnly(Arguments.ToArray());
}

public sealed record ProcessOutput(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessLauncher
{
    OperationResult<bool> Start(string target, string? workingDirectory, bool useShell);
}

public sealed record RunningProcess(int Id, string Name, string? ExecutablePath);

public interface IProcessReader
{
    IReadOnlyList<RunningProcess> GetProcesses();
}

public interface ISteamInstallLocator
{
    IReadOnlyList<string> GetInstallPaths();
}

public interface ILifecycleParticipant
{
    Task StopAsync(CancellationToken ct = default);
}

public interface ISingleInstance : IDisposable
{
    bool TryAcquire();
    void ActivateExistingWindow();
}
