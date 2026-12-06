using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Games;

public sealed class ExeScanner(IFileSystem fileSystem) : IExeScanner
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CommonRedist", "CommonRedist", "Redist", "Redistributables", "Prerequisites",
        "DirectX", "Installers", "Installer", "CrashReporter"
    };
    private static readonly HashSet<string> ExcludedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup", "install", "installer", "update", "updater", "launcher", "steam", "steamservice",
        "steamwebhelper", "dxsetup", "unitycrashhandler32", "unitycrashhandler64", "crashreportclient"
    };

    public Task<IReadOnlyList<string>> FindExecutablesAsync(string directory, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(directory));
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in fileSystem.EnumerateEntries(current))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsReparsePoint)
                        continue;
                    if (entry.IsDirectory)
                    {
                        if (!ExcludedDirectories.Contains(Path.GetFileName(entry.Path)))
                            pending.Push(entry.Path);
                    }
                    else if (Path.GetExtension(entry.Path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                        && !IsNoise(Path.GetFileNameWithoutExtension(entry.Path)))
                    {
                        found.Add(entry.Path);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return Task.FromResult<IReadOnlyList<string>>(found.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static bool IsNoise(string fileName) => ExcludedExecutables.Contains(fileName)
        || fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("vcredist", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("vc_redist", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("UEPrereqSetup", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("UE4PrereqSetup", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("dotnet-runtime", StringComparison.OrdinalIgnoreCase);
}
