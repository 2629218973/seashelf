using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure;

public sealed class PhysicalFileSystem : IFileSystem
{
    public bool FileExists(string path) => FindAttributes(path) is { } attributes &&
        !attributes.HasFlag(FileAttributes.Directory);

    public bool DirectoryExists(string path) => FindAttributes(path) is { } attributes &&
        attributes.HasFlag(FileAttributes.Directory);

    public IEnumerable<FileSystemEntry> EnumerateEntries(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            var attributes = entry.Attributes;
            yield return new FileSystemEntry(entry.FullName,
                attributes.HasFlag(FileAttributes.Directory), attributes.HasFlag(FileAttributes.ReparsePoint));
        }
    }

    public FileStamp GetFileStamp(string path)
    {
        var file = new FileInfo(path);
        return new FileStamp(file.Length, file.LastWriteTimeUtc);
    }

    public Stream OpenRead(string path) => new FileStream(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);

    public Stream CreateFile(string path) => new FileStream(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public void MoveFile(string source, string destination, bool overwrite = false) =>
        File.Move(source, destination, overwrite);
    public void ReplaceFile(string source, string destination, string? backupPath) =>
        File.Replace(source, destination, backupPath);
    public void DeleteFile(string path) => File.Delete(path);
    public void DeleteDirectory(string directory, bool recursive = false) => Directory.Delete(directory, recursive);

    private static FileAttributes? FindAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
