using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SeaShelf.Data;
using SeaShelf.Domain;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class BackupServiceTests
{
    [Fact]
    public async Task BacksUpWalAndRestoresOnStartupWithArtworkAndSecretWarnings()
    {
        using var f = await BackupFixture.CreateAsync();
        await using var connection = new SqliteConnection($"Data Source={f.Paths.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE items SET title = 'WAL title';";
        await command.ExecuteNonQueryAsync();
        Assert.True(File.Exists(f.Paths.DatabasePath + "-wal"));

        var image = Path.Combine(f.Paths.ArtworkDirectory, "cover.jpg");
        await File.WriteAllTextAsync(image, "old artwork");
        var settings = f.Config(new SecretProtector("original"));
        settings.Save(new AppSettings { Metadata = new MetadataSettings { TmdbApiKey = "using-another-account" } });
        var result = await f.Service.CreateAsync(f.Paths.BackupsDirectory);
        Assert.True(result.Success, result.Error);
        await connection.CloseAsync();

        using (var zip = ZipFile.OpenRead(result.Path!))
        {
            Assert.NotNull(zip.GetEntry("artwork/cover.jpg"));
            using var reader = new StreamReader(zip.GetEntry("config/settings.json")!.Open());
            var json = await reader.ReadToEndAsync();
            Assert.Contains("tmdbApiKeyEnc", json, StringComparison.Ordinal);
            Assert.DoesNotContain("using-another-account", json, StringComparison.Ordinal);
        }

        await f.SetTitleAsync("Current title");
        await File.WriteAllTextAsync(image, "new artwork");
        Assert.True((await f.Service.RestoreAsync(result.Path!)).IsSuccess);
        Assert.Equal("Current title", await f.GetTitleAsync());
        Assert.Equal("new artwork", await File.ReadAllTextAsync(image));

        await f.Service.ApplyPendingRestoreAsync();
        Assert.Equal("WAL title", await f.GetTitleAsync());
        Assert.Equal("old artwork", await File.ReadAllTextAsync(image));
        var safety = Assert.Single(Directory.GetDirectories(f.Paths.BackupsDirectory, "pre-restore-*"));
        Assert.True(File.Exists(Path.Combine(safety, "library.db")));
        var config = f.Config(new SecretProtector("current"));
        var service = new SettingsService(config, new AppMessenger());
        await service.ReloadAsync();
        Assert.Null(service.Current.Metadata.TmdbApiKey);
        Assert.Contains(ConfigLoadWarning.TmdbKeyUnavailable, service.Warnings);
        await f.Service.ApplyPendingRestoreAsync();
        Assert.Single(Directory.GetDirectories(f.Paths.BackupsDirectory, "pre-restore-*"));
    }

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("artwork/../escaped.txt")]
    [InlineData("artwork/CON.jpg")]
    [InlineData("artwork/image.png:secret")]
    [InlineData("artwork/extra.jpg")]
    public async Task RejectsIllegalAndUnexpectedEntries(string entryName)
    {
        using var f = await BackupFixture.CreateAsync();
        var result = await f.Service.CreateAsync(f.Paths.BackupsDirectory);
        Assert.True(result.Success, result.Error);
        using (var zip = ZipFile.Open(result.Path!, ZipArchiveMode.Update))
        using (var writer = new StreamWriter(zip.CreateEntry(entryName).Open()))
            await writer.WriteAsync("refuse to extract");

        var restored = await f.Service.RestoreAsync(result.Path!);
        Assert.Equal(OperationStatus.Failed, restored.Status);
        Assert.False(File.Exists(Path.Combine(f.Paths.BackupsDirectory, "restore-pending.zip")));
    }

    [Fact]
    public async Task RejectsCorruptZipAndAFileWithMatchingLengthButInvalidHash()
    {
        using var f = await BackupFixture.CreateAsync();
        var corrupt = Path.Combine(f.Paths.BackupsDirectory, "corrupt.zip");
        await File.WriteAllTextAsync(corrupt, "bad zip");
        Assert.False((await f.Service.RestoreAsync(corrupt)).IsSuccess);

        var result = await f.Service.CreateAsync(f.Paths.BackupsDirectory);
        Assert.True(result.Success, result.Error);
        using (var zip = ZipFile.Open(result.Path!, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("config/settings.json")!;
            var length = entry.Length;
            entry.Delete();
            using var output = zip.CreateEntry("config/settings.json").Open();
            await output.WriteAsync(new byte[(int)length]);
        }

        Assert.False((await f.Service.RestoreAsync(result.Path!)).IsSuccess);
    }

    [Fact]
    public async Task RollsBackPartialRestoreAndRetriesOnTheNextStartup()
    {
        using var f = await BackupFixture.CreateAsync();
        var result = await f.Service.CreateAsync(f.Paths.BackupsDirectory);
        Assert.True(result.Success, result.Error);
        await f.SetTitleAsync("Current database");
        var currentSettings = f.Config(new SecretProtector("original"));
        currentSettings.Save(new AppSettings { Playback = new PlaybackSettings { DefaultVolume = 27 } });
        Assert.True((await f.Service.RestoreAsync(result.Path!)).IsSuccess);

        f.Files.FailNextMoveTo = f.Paths.SettingsPath;
        await Assert.ThrowsAsync<IOException>(() => f.Service.ApplyPendingRestoreAsync());
        Assert.Equal("Current database", await f.GetTitleAsync());
        Assert.Equal(27, currentSettings.Load().Playback.DefaultVolume);
        await f.Service.ApplyPendingRestoreAsync();
        Assert.Equal("Original database", await f.GetTitleAsync());
        Assert.Equal(80, currentSettings.Load().Playback.DefaultVolume);
    }

    [Fact]
    public async Task AutomaticBackupsAreAtLeastTwentyFourHoursApartAndKeepTheNewestSeven()
    {
        using var f = await BackupFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(f.Paths.ArtworkDirectory, "cover.jpg"), "image");
        var manual = await f.Service.CreateAsync(f.Paths.BackupsDirectory);
        Assert.True(manual.Success, manual.Error);
        var first = Assert.IsType<SeaShelf.Application.Abstractions.BackupResult>(await f.Service.RunAutomaticBackupAsync());
        Assert.True(first.Success, first.Error);
        using (var zip = ZipFile.OpenRead(first.Path!))
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName.StartsWith("artwork/", StringComparison.Ordinal));

        f.Clock.Advance(TimeSpan.FromHours(23));
        Assert.Null(await f.Service.RunAutomaticBackupAsync());
        f.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True((await f.Service.RunAutomaticBackupAsync())?.Success);
        for (var day = 2; day < 9; day++)
        {
            f.Clock.Advance(TimeSpan.FromDays(1));
            Assert.True((await f.Service.RunAutomaticBackupAsync())?.Success);
        }

        Assert.Equal(7, Directory.GetFiles(f.Paths.BackupsDirectory, "SeaShelf-auto-*.zip").Length);
        Assert.False(File.Exists(first.Path));
        Assert.True(File.Exists(manual.Path));
    }

    private sealed class BackupFixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("seashelf-backup-test-").FullName;
        private readonly DbWriteGate gate = new();
        private readonly DatabaseMaintenance database;

        private BackupFixture()
        {
            Paths = new AppPaths(new LocalDirectories(root), Files);
            Paths.EnsureDirectories();
            var factory = new SqliteDbContextFactory(Paths.DatabasePath);
            database = new DatabaseMaintenance(factory, gate, Paths.BackupsDirectory);
            Service = new BackupService(database, Paths, Files, Clock, CoreTestLogger.Instance);
            Libraries = new LibraryRepository(factory, gate, Clock);
            Recognition = new RecognitionRepository(factory, gate, Clock);
        }

        public IAppPaths Paths { get; }
        public ServiceTestClock Clock { get; } = new();
        public BackupService Service { get; }
        public FaultFileSystem Files { get; } = new();
        private LibraryRepository Libraries { get; }
        private RecognitionRepository Recognition { get; }

        public ConfigStore Config(ISecretProtector protector) => new(Paths, Files, protector, CoreTestLogger.Instance);

        public static async Task<BackupFixture> CreateAsync()
        {
            var f = new BackupFixture();
            try
            {
                f.Config(new SecretProtector("original")).Load();
                await f.database.InitializeAsync();
                var library = await f.Libraries.AddLibraryAsync(LibraryType.Video, f.root);
                await f.Recognition.CreateItemAsync(library.Id, ItemType.Movie, "Original database", null, null, null);
                return f;
            }
            catch
            {
                f.Dispose();
                throw;
            }
        }

        public Task<object?> SetTitleAsync(string title) => SqlAsync("UPDATE items SET title = $title;", title);
        public Task<object?> GetTitleAsync() => SqlAsync("SELECT title FROM items LIMIT 1;");

        private async Task<object?> SqlAsync(string sql, string? title = null)
        {
            await using var db = new SqliteConnection($"Data Source={Paths.DatabasePath};Pooling=False");
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = sql;
            if (title is not null)
                command.Parameters.AddWithValue("$title", title);
            return await command.ExecuteScalarAsync();
        }

        public void Dispose()
        {
            gate.Dispose();
            Directory.Delete(root, recursive: true);
        }

        private sealed record LocalDirectories(string Root) : ISystemDirectories
        {
            public string LocalApplicationData => Root;
            public string InstallDirectory => Root;
        }
    }

    private sealed class SecretProtector(string user) : ISecretProtector
    {
        public string Protect(string plaintext) => user + ":" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));
        public string Unprotect(string ciphertext) => ciphertext.StartsWith(user + ":", StringComparison.Ordinal)
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext[(user.Length + 1)..]))
            : throw new CryptographicException();
    }

    private sealed class FaultFileSystem : IFileSystem
    {
        private readonly PhysicalFileSystem physical = new();
        public string? FailNextMoveTo { get; set; }
        public bool FileExists(string path) => physical.FileExists(path);
        public bool DirectoryExists(string path) => physical.DirectoryExists(path);
        public IEnumerable<FileSystemEntry> EnumerateEntries(string directory) => physical.EnumerateEntries(directory);
        public FileStamp GetFileStamp(string path) => physical.GetFileStamp(path);
        public Stream OpenRead(string path) => physical.OpenRead(path);
        public Stream CreateFile(string path) => physical.CreateFile(path);
        public void CreateDirectory(string path) => physical.CreateDirectory(path);
        public void MoveFile(string source, string destination, bool overwrite = false)
        {
            if (destination == FailNextMoveTo)
            {
                FailNextMoveTo = null;
                throw new IOException("Simulated restore failure");
            }

            physical.MoveFile(source, destination, overwrite);
        }

        public void ReplaceFile(string source, string destination, string? backupPath) => physical.ReplaceFile(source, destination, backupPath);
        public void DeleteFile(string path) => physical.DeleteFile(path);
        public void DeleteDirectory(string directory, bool recursive = false) => physical.DeleteDirectory(directory, recursive);
    }
}
