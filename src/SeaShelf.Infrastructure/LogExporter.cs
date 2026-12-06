using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure;

public sealed partial class LogExporter(
    IAppPaths paths, IFileSystem fileSystem, IAppLogger logger, TimeProvider clock) : ILogExporter
{
    public async Task<OperationResult<string>> ExportAsync(
        string destinationDirectory, bool hideUserName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string? temporary = null;
        try
        {
            var stamp = clock.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var destination = Path.Combine(destinationDirectory, $"SeaShelf-logs-{stamp}-{Guid.NewGuid():N}.zip");
            temporary = destination + ".tmp";
            fileSystem.CreateDirectory(destinationDirectory);
            using (var stream = fileSystem.CreateFile(temporary))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var entry in fileSystem.EnumerateEntries(paths.LogsDirectory))
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(entry.Path);
                    if (entry.IsDirectory || entry.IsReparsePoint || !LogFileName().IsMatch(name))
                    {
                        continue;
                    }

                    using var source = fileSystem.OpenRead(entry.Path);
                    using var copy = archive.CreateEntry(name).Open();
                    if (hideUserName)
                    {
                        await CopyWithoutUserNamesAsync(source, copy, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await source.CopyToAsync(copy, ct).ConfigureAwait(false);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            fileSystem.MoveFile(temporary, destination);
            return new OperationResult<string>(OperationStatus.Success, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.Error(ex, "导出日志失败");
            return new OperationResult<string>(OperationStatus.Failed, null, "无法导出日志。请检查目标目录及访问权限。");
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    fileSystem.DeleteFile(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.Warn("无法清理临时日志压缩包");
                }
            }
        }
    }

    private static async Task CopyWithoutUserNamesAsync(Stream source, Stream target, CancellationToken ct)
    {
        using var reader = new StreamReader(source);
        await using var writer = new StreamWriter(target, leaveOpen: true);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var clean = UserProfilePath().Replace(line, "$1" + LogRedactor.Redacted);
            await writer.WriteLineAsync(clean.AsMemory(), ct).ConfigureAwait(false);
        }
    }

    [GeneratedRegex("^seashelf-[0-9]{8}(?:_[0-9]+)?[.]log$", RegexOptions.IgnoreCase)]
    private static partial Regex LogFileName();

    [GeneratedRegex("""(?i)((?:[a-z]:|file:)[\\/]+users[\\/]+)[^\\"/<>|\r\n]+?(?=[\\"/<>|\r\n]|$)""")]
    private static partial Regex UserProfilePath();
}
