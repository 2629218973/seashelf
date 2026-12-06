using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Migrations;
using SeaShelf.Data;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Application;

internal sealed class BackupArchive(IFileSystem files)
{
    internal const string DatabaseEntry = "library.db";
    internal const string SettingsEntry = "config/settings.json";
    internal const string ManifestEntry = "manifest.json";
    internal const string ArtworkPrefix = "artwork/";
    private const int FormatVersion = 1;
    private const int MaximumManifestBytes = 8 * 1024 * 1024;
    private const int MaximumSettingsBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] Migrations = typeof(SeaShelfDbContext).Assembly.GetTypes()
        .Where(x => typeof(Migration).IsAssignableFrom(x))
        .Select(x => x.GetCustomAttributes(typeof(MigrationAttribute), false).OfType<MigrationAttribute>().SingleOrDefault()?.Id)
        .OfType<string>().Order(StringComparer.Ordinal).ToArray();
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    public async Task WriteAsync(string archivePath, IReadOnlyDictionary<string, string> sources,
        DateTimeOffset createdAtUtc, int schemaVersion, int itemCount, CancellationToken ct)
    {
        await using var destination = files.CreateFile(archivePath);
        using (var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
        {
            var contents = new Dictionary<string, BackupEntry>(StringComparer.Ordinal);
            foreach (var (name, path) in sources)
            {
                ct.ThrowIfCancellationRequested();
                ValidateName(name);
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                await using var source = files.OpenRead(path);
                await using var compressed = entry.Open();
                contents.Add(name, await CopyAsync(source, compressed, source.Length, ct).ConfigureAwait(false));
            }

            var manifest = archive.CreateEntry(ManifestEntry);
            await using var manifestStream = manifest.Open();
            await JsonSerializer.SerializeAsync(manifestStream,
                new Manifest(FormatVersion, createdAtUtc, schemaVersion, itemCount, contents), JsonOptions, ct)
                .ConfigureAwait(false);
        }

        await destination.FlushAsync(ct).ConfigureAwait(false);
        if (destination is FileStream file)
            file.Flush(flushToDisk: true);
    }

    public async Task<IReadOnlyList<string>> ExtractVerifiedAsync(string archivePath, string stage, CancellationToken ct)
    {
        await using var source = files.OpenRead(archivePath);
        using var archive = new ZipArchive(source, ZipArchiveMode.Read);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            ValidateName(entry.FullName);
            if (!entries.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("备份包含重复路径。");
        }

        if (!entries.Remove(ManifestEntry, out var manifestEntry) || manifestEntry.FullName != ManifestEntry
            || manifestEntry.Length is <= 0 or > MaximumManifestBytes)
            throw new InvalidDataException("备份缺少有效清单。");

        await using var manifestStream = manifestEntry.Open();
        var manifest = await JsonSerializer.DeserializeAsync<Manifest>(manifestStream, JsonOptions, ct).ConfigureAwait(false);
        if (manifest is not { FormatVersion: FormatVersion, ItemCount: >= 0, Files: not null }
            || manifest.SchemaVersion <= 0 || manifest.SchemaVersion > Migrations.Length
            || !manifest.Files.ContainsKey(DatabaseEntry) || !manifest.Files.ContainsKey(SettingsEntry)
            || manifest.Files.Count != entries.Count)
            throw new InvalidDataException("备份清单版本或文件列表无效。");

        foreach (var (name, entry) in entries)
        {
            if (!manifest.Files.TryGetValue(name, out var expected) || expected is null || expected.Length != entry.Length
                || name is SettingsEntry && entry.Length > MaximumSettingsBytes)
                throw new InvalidDataException("备份内容与清单不一致。");

            var destination = StagedPath(stage, name);
            files.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = entry.Open();
            await using var output = files.CreateFile(destination);
            var actual = await CopyAsync(input, output, expected.Length, ct).ConfigureAwait(false);
            if (actual != expected)
                throw new InvalidDataException("备份文件校验失败。");
        }

        await ValidateDatabaseAsync(StagedPath(stage, DatabaseEntry), manifest, ct).ConfigureAwait(false);
        await ValidateSettingsAsync(StagedPath(stage, SettingsEntry), ct).ConfigureAwait(false);
        return entries.Keys.ToArray();
    }

    public static string StagedPath(string stage, string name) => Path.Combine(stage, name.Replace('/', Path.DirectorySeparatorChar));

    private static async Task<BackupEntry> CopyAsync(Stream input, Stream output, long expected, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > expected)
                throw new InvalidDataException("备份文件长度不一致。");

            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }

        if (total != expected)
            throw new InvalidDataException("备份文件长度不一致。");

        return new BackupEntry(total, Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal static void ValidateName(string name)
    {
        if (name is not (DatabaseEntry or SettingsEntry or ManifestEntry) && !name.StartsWith(ArtworkPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("备份包含不支持的文件路径。");

        foreach (var segment in name.Split('/'))
        {
            if (segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')
                || ReservedNames.Contains(segment.Split('.')[0].TrimEnd())
                || segment.Any(c => char.IsControl(c) || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))
                throw new InvalidDataException("备份包含非法文件路径。");
        }
    }

    private static async Task ValidateDatabaseAsync(string path, Manifest manifest, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not "ok")
            throw new InvalidDataException("备份数据库完整性检查失败。");

        command.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != manifest.SchemaVersion)
            throw new InvalidDataException("备份数据库版本与清单不一致。");

        command.CommandText = "SELECT COUNT(*) FROM items;";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != manifest.ItemCount)
            throw new InvalidDataException("备份数据库条目数与清单不一致。");

        command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var applied = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            applied.Add(reader.GetString(0));
        if (!applied.SequenceEqual(Migrations.Take(manifest.SchemaVersion)))
            throw new InvalidDataException("备份数据库迁移记录不兼容。");
    }

    private async Task ValidateSettingsAsync(string path, CancellationToken ct)
    {
        await using var source = files.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(source, cancellationToken: ct).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var schema)
            || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version is < 0 or > 1
            || root.Deserialize<AppSettings>(JsonOptions) is not { } settings)
            throw new InvalidDataException("备份配置版本或结构无效。");

        SettingsService.Validate(settings with { Version = 1 });
        ValidateSecret(root, "metadata", "tmdbApiKey");
        ValidateSecret(root, "games", "steamGridDbKey");
    }

    private static void ValidateSecret(JsonElement settings, string group, string key)
    {
        if (!settings.TryGetProperty(group, out var nested))
            return;

        if (nested.ValueKind != JsonValueKind.Object || nested.TryGetProperty(key, out _)
            || (nested.TryGetProperty(key + "Enc", out var encrypted) && encrypted.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)))
            throw new InvalidDataException("备份配置的密钥字段无效。");
    }

    private sealed record Manifest(int FormatVersion, DateTimeOffset CreatedAtUtc, int SchemaVersion,
        int ItemCount, Dictionary<string, BackupEntry> Files);

    private sealed record BackupEntry(long Length, string Sha256);
}
