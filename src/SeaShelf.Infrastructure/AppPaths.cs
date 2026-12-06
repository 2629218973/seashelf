using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure;

public interface ISystemDirectories
{
    string LocalApplicationData { get; }
    string InstallDirectory { get; }
}

public sealed class SystemDirectories : ISystemDirectories
{
    public string LocalApplicationData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string InstallDirectory => AppContext.BaseDirectory;
}

public sealed class AppPaths : IAppPaths
{
    private readonly IFileSystem fileSystem;

    public AppPaths(ISystemDirectories directories, IFileSystem fileSystem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directories.LocalApplicationData);
        this.fileSystem = fileSystem;
        InstallDirectory = Path.GetFullPath(directories.InstallDirectory);
        var root = Path.Combine(Path.GetFullPath(directories.LocalApplicationData), "SeaShelf");
        DataDirectory = Path.Combine(root, "data");
        CacheDirectory = Path.Combine(root, "cache");
        LogsDirectory = Path.Combine(root, "logs");
        ConfigDirectory = Path.Combine(root, "config");
    }

    public string InstallDirectory { get; }
    public string DataDirectory { get; }
    public string DatabasePath => Path.Combine(DataDirectory, "library.db");
    public string BackupsDirectory => Path.Combine(DataDirectory, "backups");
    public string CacheDirectory { get; }
    public string ArtworkDirectory => Path.Combine(CacheDirectory, "artwork");
    public string ThumbnailsDirectory => Path.Combine(CacheDirectory, "thumbs");
    public string SubtitleCacheDirectory => Path.Combine(CacheDirectory, "subtitles");
    public string SteamCoverDirectory => Path.Combine(CacheDirectory, "steam");
    public string GameCoverDirectory => Path.Combine(CacheDirectory, "covers");
    public string LogsDirectory { get; }
    public string ConfigDirectory { get; }
    public string SettingsPath => Path.Combine(ConfigDirectory, "settings.json");
    public string SettingsBackupPath => Path.Combine(ConfigDirectory, "settings.backup.json");

    public void EnsureDirectories()
    {
        foreach (var directory in new[]
        {
            DataDirectory, BackupsDirectory, CacheDirectory, ArtworkDirectory, ThumbnailsDirectory,
            SubtitleCacheDirectory, SteamCoverDirectory, GameCoverDirectory, LogsDirectory, ConfigDirectory
        })
        {
            fileSystem.CreateDirectory(directory);
        }
    }
}
