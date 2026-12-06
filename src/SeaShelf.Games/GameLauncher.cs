using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Games;

public sealed class GameLauncher(IProcessLauncher processLauncher, IFileSystem fileSystem) : IGameLauncher
{
    public Task<LaunchResult> LaunchAsync(GameSource source, string launchTarget, string? workingDirectory,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (source == GameSource.Steam)
            {
                if (launchTarget.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
                    launchTarget = launchTarget["steam://rungameid/".Length..];
                return Task.FromResult(SteamLibraryReader.IsAppId(launchTarget)
                    ? Launch($"steam://rungameid/{launchTarget}", null, useShell: true)
                    : new LaunchResult(false, "Steam 应用 ID 无效。"));
            }

            if (source != GameSource.Manual || string.IsNullOrWhiteSpace(launchTarget)
                || !Path.GetExtension(launchTarget).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new LaunchResult(false, "无可用的游戏可执行文件。"));

            var executable = Path.GetFullPath(launchTarget);
            if (!fileSystem.FileExists(executable))
                return Task.FromResult(new LaunchResult(false, "游戏可执行文件不存在。"));

            var directory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetDirectoryName(executable)! : Path.GetFullPath(workingDirectory);
            if (!fileSystem.DirectoryExists(directory))
                return Task.FromResult(new LaunchResult(false, "游戏工作目录不存在。"));

            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Launch(executable, directory, useShell: false));
        }
        catch (IOException) { return Task.FromResult(new LaunchResult(false, "无法访问游戏或工作目录。")); }
        catch (UnauthorizedAccessException) { return Task.FromResult(new LaunchResult(false, "无法访问游戏或工作目录。")); }
        catch (ArgumentException) { return Task.FromResult(new LaunchResult(false, "游戏启动路径无效。")); }
        catch (System.ComponentModel.Win32Exception) { return Task.FromResult(new LaunchResult(false, "无法启动游戏。")); }
    }

    private LaunchResult Launch(string target, string? directory, bool useShell)
    {
        var started = processLauncher.Start(target, directory, useShell);
        return started is { IsSuccess: true, Value: true }
            ? new LaunchResult(true, null) : new LaunchResult(false, started.Error ?? "无法启动游戏。");
    }
}
