using System.Security.Cryptography;
using System.Text.Json;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using static SeaShelf.Infrastructure.SettingsJson;

namespace SeaShelf.Infrastructure;

public sealed class ConfigRecoveryRequiredException : IOException
{
    public ConfigRecoveryRequiredException()
        : base("无法读取配置及其备份。请选择外部备份进行恢复，或重置配置。")
    {
    }
}

public sealed class ConfigStore(
    IAppPaths paths,
    IFileSystem fileSystem,
    ISecretProtector protector,
    IAppLogger logger,
    LogRedactor? redactor = null) : IConfigStore, IConfigRecovery
{
    private readonly object gate = new();

    public AppSettings Load() => LoadWithDetails().Settings;

    public ConfigLoadDetails LoadWithDetails()
    {
        lock (gate)
        {
            var primary = TryRead(paths.SettingsPath, out var primaryExists);
            if (primary is not null)
            {
                return Decode(primary, recovered: false);
            }

            var backup = TryRead(paths.SettingsBackupPath, out var backupExists);
            if (backup is not null)
            {
                logger.Warn("从备份读取应用配置");
                return Decode(backup, recovered: true);
            }

            if (primaryExists || backupExists)
            {
                logger.Warn("无法读取应用配置及其备份");
                throw new ConfigRecoveryRequiredException();
            }

            var defaults = new AppSettings();
            Publish(Encode(defaults), preservePrimary: false);
            return new ConfigLoadDetails(defaults, []);
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (gate)
        {
            var validPrimary = TryRead(paths.SettingsPath, out var primaryExists) is not null;
            if (!validPrimary && TryRead(paths.SettingsBackupPath, out var backupExists) is null &&
                (primaryExists || backupExists))
            {
                throw new ConfigRecoveryRequiredException();
            }

            Publish(Encode(settings), preservePrimary: validPrimary);
        }
    }

    public AppSettings Reset()
    {
        lock (gate)
        {
            Archive(paths.SettingsPath);
            var backupArchive = Archive(paths.SettingsBackupPath);
            var defaults = new AppSettings();
            if (backupArchive is not null)
            {
                fileSystem.DeleteFile(paths.SettingsBackupPath);
            }

            try
            {
                Publish(Encode(defaults), preservePrimary: false);
            }
            catch
            {
                if (backupArchive is not null)
                {
                    RestoreResetBackup(backupArchive);
                }

                throw;
            }

            return defaults;
        }
    }

    public ConfigLoadDetails RestoreFrom(string settingsBackupPath)
    {
        using var source = fileSystem.OpenRead(settingsBackupPath);
        return RestoreFrom(source);
    }

    public ConfigLoadDetails RestoreFrom(Stream source)
    {
        lock (gate)
        {
            var restored = Read(source);
            var details = Decode(restored, recovered: true);
            var validPrimary = TryRead(paths.SettingsPath, out _) is not null;
            if (!validPrimary)
            {
                Archive(paths.SettingsPath);
            }

            Publish(restored, preservePrimary: validPrimary);
            return details;
        }
    }

    private SettingsFile? TryRead(string path, out bool exists)
    {
        exists = true;
        try
        {
            using var stream = fileSystem.OpenRead(path);
            return Read(stream);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            exists = false;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.Warn("应用配置文件不可读 {ConfigFile}", Path.GetFileName(path));
            return null;
        }
    }

    private void Publish(SettingsFile settings, bool preservePrimary)
    {
        var temporary = Path.Combine(paths.ConfigDirectory, $"settings-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = fileSystem.CreateFile(temporary))
            {
                Write(stream, settings);
                FlushToDisk(stream);
            }

            using (var check = fileSystem.OpenRead(temporary))
            {
                Read(check);
            }

            if (fileSystem.FileExists(paths.SettingsPath))
            {
                fileSystem.ReplaceFile(temporary, paths.SettingsPath, preservePrimary ? paths.SettingsBackupPath : null);
            }
            else
            {
                fileSystem.MoveFile(temporary, paths.SettingsPath);
            }
        }
        finally
        {
            CleanTemporaryFile(temporary);
        }
    }

    private string? Archive(string path)
    {
        if (!fileSystem.FileExists(path))
        {
            return null;
        }

        var archived = $"{path}.preserved-{Guid.NewGuid():N}";
        try
        {
            using var source = fileSystem.OpenRead(path);
            using var copy = fileSystem.CreateFile(archived);
            source.CopyTo(copy);
            FlushToDisk(copy);
            return archived;
        }
        catch
        {
            CleanTemporaryFile(archived);
            throw;
        }
    }

    private void RestoreResetBackup(string archived)
    {
        try
        {
            fileSystem.MoveFile(archived, paths.SettingsBackupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Warn("无法还原配置备份文件名，已留存文件副本");
        }
    }

    private static void FlushToDisk(Stream stream)
    {
        if (stream is FileStream file)
        {
            file.Flush(flushToDisk: true);
        }
        else
        {
            stream.Flush();
        }
    }

    private void CleanTemporaryFile(string temporary)
    {
        try
        {
            fileSystem.DeleteFile(temporary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Warn("无法清理临时配置文件");
        }
    }

    private SettingsFile Encode(AppSettings settings)
    {
        if (settings.Version != CurrentVersion)
        {
            throw new ArgumentException("配置版本无效。", nameof(settings));
        }

        return new SettingsFile
        {
            Version = CurrentVersion,
            Playback = settings.Playback,
            Metadata = new MetadataFile
            {
                TmdbApiKeyEnc = Protect(settings.Metadata.TmdbApiKey),
                Language = settings.Metadata.Language,
                FallbackLanguage = settings.Metadata.FallbackLanguage,
                Proxy = settings.Metadata.Proxy,
                Concurrency = settings.Metadata.Concurrency
            },
            Scan = settings.Scan,
            Games = new GameFile
            {
                SteamRoot = settings.Games.SteamRoot,
                SteamGridDbKeyEnc = Protect(settings.Games.SteamGridDbKey),
                PollIntervalSeconds = settings.Games.PollIntervalSeconds
            },
            Ui = settings.Ui,
            Logging = settings.Logging
        };
    }

    private string? Protect(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        redactor?.RegisterSecret(secret);
        return protector.Protect(secret);
    }

    private ConfigLoadDetails Decode(SettingsFile data, bool recovered)
    {
        List<ConfigLoadWarning> warnings = [];
        if (recovered)
        {
            warnings.Add(ConfigLoadWarning.RecoveredBackup);
        }

        var settings = new AppSettings
        {
            Version = CurrentVersion,
            Playback = data.Playback,
            Metadata = new MetadataSettings
            {
                TmdbApiKey = Unprotect(data.Metadata.TmdbApiKeyEnc, ConfigLoadWarning.TmdbKeyUnavailable, warnings),
                Language = data.Metadata.Language,
                FallbackLanguage = data.Metadata.FallbackLanguage,
                Proxy = data.Metadata.Proxy,
                Concurrency = data.Metadata.Concurrency
            },
            Scan = data.Scan,
            Games = new GameSettings
            {
                SteamRoot = data.Games.SteamRoot,
                SteamGridDbKey = Unprotect(data.Games.SteamGridDbKeyEnc, ConfigLoadWarning.SteamGridDbKeyUnavailable, warnings),
                PollIntervalSeconds = data.Games.PollIntervalSeconds
            },
            Ui = data.Ui,
            Logging = data.Logging
        };
        return new ConfigLoadDetails(settings, warnings);
    }

    private string? Unprotect(string? ciphertext, ConfigLoadWarning warning, List<ConfigLoadWarning> warnings)
    {
        if (ciphertext is null)
        {
            return null;
        }

        try
        {
            var secret = protector.Unprotect(ciphertext);
            redactor?.RegisterSecret(secret);
            return secret;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            warnings.Add(warning);
            logger.Warn("无法解密存储的密钥 {WarningCode}", warning);
            return null;
        }
    }
}
