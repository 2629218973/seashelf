using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure.Tests;

public sealed class PathsAndConfigTests
{
    [Fact]
    public void CreatesAllApplicationDirectoriesAndCanRunAgain()
    {
        using var directory = new TestDirectory();
        var paths = directory.Paths;
        paths.EnsureDirectories();

        var root = Path.Combine(directory.Root, "SeaShelf");
        Assert.Equal(Path.Combine(root, "data", "library.db"), paths.DatabasePath);
        Assert.Equal(Path.Combine(root, "config", "settings.json"), paths.SettingsPath);
        Assert.Equal(Path.Combine(root, "config", "settings.backup.json"), paths.SettingsBackupPath);
        Assert.Equal(Path.Combine(root, "cache", "artwork"), paths.ArtworkDirectory);
        Assert.Equal(Path.Combine(root, "cache", "thumbs"), paths.ThumbnailsDirectory);
        Assert.Equal(Path.Combine(root, "cache", "subtitles"), paths.SubtitleCacheDirectory);
        Assert.Equal(Path.Combine(root, "cache", "steam"), paths.SteamCoverDirectory);
        Assert.Equal(Path.Combine(root, "cache", "covers"), paths.GameCoverDirectory);
        Assert.All(new[]
        {
            paths.DataDirectory, paths.BackupsDirectory, paths.CacheDirectory, paths.ArtworkDirectory,
            paths.ThumbnailsDirectory, paths.SubtitleCacheDirectory, paths.SteamCoverDirectory,
            paths.GameCoverDirectory, paths.LogsDirectory, paths.ConfigDirectory
        }, path => Assert.True(Directory.Exists(path), path));
        Assert.False(Directory.Exists(paths.InstallDirectory));
    }

    [Fact]
    public void DirectoryPermissionErrorsReachStartup()
    {
        using var directory = new TestDirectory();
        var files = new TestFileSystem { CreatingDirectory = _ => throw new UnauthorizedAccessException() };
        var paths = new AppPaths(new TestSystemDirectories(directory.Root), files);
        Assert.Throws<UnauthorizedAccessException>(paths.EnsureDirectories);
    }

    [Fact]
    public void FirstLoadWritesDefaultConfigAndNoBackup()
    {
        using var directory = new TestDirectory();
        var store = CreateStore(directory.Paths);
        var details = store.LoadWithDetails();

        Assert.Empty(details.Warnings);
        Assert.Equal(80, details.Settings.Playback.DefaultVolume);
        Assert.Equal("zh-CN", details.Settings.Metadata.Language);
        Assert.True(File.Exists(directory.Paths.SettingsPath));
        Assert.False(File.Exists(directory.Paths.SettingsBackupPath));
        Assert.Equal(1, store.Load().Version);
    }

    [Fact]
    public void SavesEncryptedKeysAndRetainsPreviousSuccessfulConfiguration()
    {
        using var directory = new TestDirectory();
        var store = CreateStore(directory.Paths);
        var previous = store.Load();
        store.Save(previous with
        {
            Playback = previous.Playback with { DefaultVolume = 65 },
            Metadata = previous.Metadata with { TmdbApiKey = "private-tmdb-key" },
            Games = previous.Games with { SteamGridDbKey = "private-grid-key" }
        });

        var current = store.Load();
        Assert.Equal("private-tmdb-key", current.Metadata.TmdbApiKey);
        Assert.Equal("private-grid-key", current.Games.SteamGridDbKey);
        var json = File.ReadAllText(directory.Paths.SettingsPath);
        Assert.Contains("\"tmdbApiKeyEnc\"", json, StringComparison.Ordinal);
        Assert.Contains("\"steamGridDbKeyEnc\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private-", json, StringComparison.Ordinal);
        using var backup = JsonDocument.Parse(File.ReadAllText(directory.Paths.SettingsBackupPath));
        Assert.Equal(80, backup.RootElement.GetProperty("playback").GetProperty("defaultVolume").GetInt32());
    }

    [Fact]
    public void RecoveredBackupSurvivesSavingOverCorruptPrimary()
    {
        using var directory = new TestDirectory();
        var paths = directory.Paths;
        var store = CreateStore(paths);
        var defaults = store.Load();
        store.Save(defaults with { Playback = defaults.Playback with { DefaultVolume = 65 } });
        File.WriteAllText(paths.SettingsPath, "{invalid");
        var details = store.LoadWithDetails();
        Assert.Equal([ConfigLoadWarning.RecoveredBackup], details.Warnings);
        Assert.Equal(80, details.Settings.Playback.DefaultVolume);
        var oldBackup = File.ReadAllText(paths.SettingsBackupPath);

        store.Save(details.Settings with { Playback = defaults.Playback with { DefaultVolume = 78 } });

        Assert.Equal(oldBackup, File.ReadAllText(paths.SettingsBackupPath));
        Assert.Equal(78, store.Load().Playback.DefaultVolume);
    }

    [Fact]
    public void DoubleCorruptionLeavesFilesIntactUntilExplicitReset()
    {
        using var directory = new TestDirectory();
        var paths = directory.Paths;
        const string primaryContents = "{bad-primary";
        const string backupContents = "{bad-backup";
        File.WriteAllText(paths.SettingsPath, primaryContents);
        File.WriteAllText(paths.SettingsBackupPath, backupContents);
        var store = CreateStore(paths);

        Assert.Throws<ConfigRecoveryRequiredException>(store.Load);
        Assert.Throws<ConfigRecoveryRequiredException>(() => store.Save(new AppSettings()));
        Assert.Equal(primaryContents, File.ReadAllText(paths.SettingsPath));
        Assert.Equal(backupContents, File.ReadAllText(paths.SettingsBackupPath));

        Assert.Equal(80, store.Reset().Playback.DefaultVolume);
        Assert.False(File.Exists(paths.SettingsBackupPath));
        Assert.Equal(primaryContents, File.ReadAllText(Assert.Single(
            Directory.GetFiles(paths.ConfigDirectory, "settings.json.preserved-*"))));
        Assert.Equal(backupContents, File.ReadAllText(Assert.Single(
            Directory.GetFiles(paths.ConfigDirectory, "settings.backup.json.preserved-*"))));
        Assert.Empty(store.LoadWithDetails().Warnings);
    }

    [Fact]
    public void RestoresExternalConfigurationAndMigratesVersionZero()
    {
        using var directory = new TestDirectory();
        var paths = directory.Paths;
        File.WriteAllText(paths.SettingsPath, "{bad-primary");
        File.WriteAllText(paths.SettingsBackupPath, "{bad-backup");
        var store = CreateStore(paths);
        using var invalid = new MemoryStream("{"u8.ToArray());
        Assert.Throws<JsonException>(() => store.RestoreFrom(invalid));
        Assert.Equal("{bad-primary", File.ReadAllText(paths.SettingsPath));

        using var external = new MemoryStream("""{"version":0,"playback":{"defaultVolume":30}}"""u8.ToArray());
        Assert.Equal([ConfigLoadWarning.RecoveredBackup], store.RestoreFrom(external).Warnings);
        var current = store.Load();
        Assert.Equal(1, current.Version);
        Assert.Equal(30, current.Playback.DefaultVolume);
        Assert.Equal("zh-CN", current.Metadata.Language);
        Assert.Equal("{bad-backup", File.ReadAllText(paths.SettingsBackupPath));
        Assert.Equal("{bad-primary", File.ReadAllText(Assert.Single(
            Directory.GetFiles(paths.ConfigDirectory, "settings.json.preserved-*"))));
    }

    [Fact]
    public void FailedResetReturnsBackupToOriginalFileName()
    {
        using var directory = new TestDirectory();
        var paths = directory.Paths;
        File.WriteAllText(paths.SettingsPath, "{broken-main");
        File.WriteAllText(paths.SettingsBackupPath, "{broken-backup");
        var files = new TestFileSystem { ReplacingFile = () => throw new IOException("Interrupted reset") };
        var store = CreateStore(paths, files);

        Assert.Throws<IOException>(store.Reset);
        Assert.Equal("{broken-main", File.ReadAllText(paths.SettingsPath));
        Assert.Equal("{broken-backup", File.ReadAllText(paths.SettingsBackupPath));
        Assert.Empty(Directory.GetFiles(paths.ConfigDirectory, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedSaveLeavesCurrentAndBackupFilesUntouched(bool invalidateTemporaryFile)
    {
        using var directory = new TestDirectory();
        var paths = directory.Paths;
        var files = new TestFileSystem();
        var store = CreateStore(paths, files);
        store.Load();
        store.Save(new AppSettings { Playback = new PlaybackSettings { DefaultVolume = 60 } });
        var primary = File.ReadAllText(paths.SettingsPath);
        var backup = File.ReadAllText(paths.SettingsBackupPath);
        if (invalidateTemporaryFile)
        {
            files.ReadingFile = path => path.EndsWith(".tmp", StringComparison.Ordinal) ? new MemoryStream() : null;
        }
        else
        {
            files.ReplacingFile = () => throw new IOException("Interrupted replacement");
        }

        var error = Record.Exception(() => store.Save(new AppSettings()));
        if (invalidateTemporaryFile)
        {
            Assert.IsAssignableFrom<JsonException>(error);
        }
        else
        {
            Assert.IsType<IOException>(error);
        }
        Assert.Equal(primary, File.ReadAllText(paths.SettingsPath));
        Assert.Equal(backup, File.ReadAllText(paths.SettingsBackupPath));
        Assert.Empty(Directory.GetFiles(paths.ConfigDirectory, "*.tmp"));
    }

    [Fact]
    public void FailedDecryptionOnlyClearsAffectedKeyAndLogsNoSecret()
    {
        using var directory = new TestDirectory();
        var paths = directory.Paths;
        var logger = new TestLogger();
        var store = CreateStore(paths, logger: logger);
        var settings = new AppSettings
        {
            Metadata = new MetadataSettings { TmdbApiKey = "private-decryption-failure" },
            Games = new GameSettings { SteamGridDbKey = "private-available" }
        };
        store.Save(settings);

        var details = store.LoadWithDetails();

        Assert.Equal([ConfigLoadWarning.TmdbKeyUnavailable], details.Warnings);
        Assert.Null(details.Settings.Metadata.TmdbApiKey);
        Assert.Equal("private-available", details.Settings.Games.SteamGridDbKey);
        Assert.DoesNotContain("private-", string.Join(" ", logger.Messages), StringComparison.Ordinal);
        Assert.Empty(logger.Errors);
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void CurrentUserDpapiEncryptsAndDecryptsUnicodeKey()
    {
        if (OperatingSystem.IsWindows())
        {
            var protector = new DpapiSecretProtector();
            const string plaintext = "实际 Windows DPAPI 密钥";
            var ciphertext = protector.Protect(plaintext);
            Assert.NotEqual(plaintext, ciphertext);
            Assert.Equal(plaintext, protector.Unprotect(ciphertext));
        }
    }

    private static ConfigStore CreateStore(IAppPaths paths, IFileSystem? files = null, IAppLogger? logger = null) =>
        new(paths, files ?? new PhysicalFileSystem(), new TestProtector(), logger ?? new TestLogger());

    private sealed class TestProtector : ISecretProtector
    {
        public string Protect(string plaintext) => Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string Unprotect(string ciphertext)
        {
            var plaintext = Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext));
            if (plaintext == "private-decryption-failure")
            {
                throw new CryptographicException(plaintext);
            }

            return plaintext;
        }
    }
}
