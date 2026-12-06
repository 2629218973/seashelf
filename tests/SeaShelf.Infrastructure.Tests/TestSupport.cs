using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure.Tests;

internal sealed class TestDirectory : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"SeaShelf-tests-{Guid.NewGuid():N}");
    public IAppPaths Paths { get; }

    public TestDirectory()
    {
        Paths = new AppPaths(new TestSystemDirectories(Root), new PhysicalFileSystem());
        Paths.EnsureDirectories();
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

internal sealed record TestSystemDirectories(string LocalApplicationData) : ISystemDirectories
{
    public string InstallDirectory => Path.Combine(LocalApplicationData, "install");
}

internal sealed class TestFileSystem : IFileSystem
{
    private readonly PhysicalFileSystem files = new();

    public Action<string>? CreatingDirectory { get; set; }
    public Action? ReplacingFile { get; set; }
    public Func<string, Stream?>? ReadingFile { get; set; }

    public bool FileExists(string path) => files.FileExists(path);
    public bool DirectoryExists(string path) => files.DirectoryExists(path);
    public IEnumerable<FileSystemEntry> EnumerateEntries(string directory) => files.EnumerateEntries(directory);
    public FileStamp GetFileStamp(string path) => files.GetFileStamp(path);
    public Stream OpenRead(string path) => ReadingFile?.Invoke(path) ?? files.OpenRead(path);
    public Stream CreateFile(string path) => files.CreateFile(path);

    public void CreateDirectory(string path)
    {
        CreatingDirectory?.Invoke(path);
        files.CreateDirectory(path);
    }

    public void MoveFile(string source, string destination, bool overwrite = false) =>
        files.MoveFile(source, destination, overwrite);

    public void ReplaceFile(string source, string destination, string? backupPath)
    {
        ReplacingFile?.Invoke();
        files.ReplaceFile(source, destination, backupPath);
    }

    public void DeleteFile(string path) => files.DeleteFile(path);
    public void DeleteDirectory(string directory, bool recursive = false) => files.DeleteDirectory(directory, recursive);
}

internal sealed class TestLogger : IAppLogger
{
    public List<string> Messages { get; } = [];
    public List<Exception> Errors { get; } = [];

    public void Info(string template, params object?[] args) => Messages.Add(template + string.Join(", ", args));
    public void Warn(string template, params object?[] args) => Messages.Add(template + string.Join(", ", args));

    public void Error(Exception ex, string template, params object?[] args)
    {
        Errors.Add(ex);
        Messages.Add(template + string.Join(", ", args));
    }
}
