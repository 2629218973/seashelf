using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using Microsoft.Win32;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.App.Bootstrap;

internal sealed class WindowsProcessExecutor : IProcessExecutor
{
    public async Task<ProcessOutput> ExecuteAsync(ProcessRequest request, TimeSpan timeout, CancellationToken ct = default)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(request.FileName)
        {
            WorkingDirectory = request.WorkingDirectory ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in request.Arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法创建媒体工具进程。");
        var output = process.StandardOutput.ReadToEndAsync(cancellation.Token);
        var errors = process.StandardError.ReadToEndAsync(cancellation.Token);
        var completion = Task.WhenAll(process.WaitForExitAsync(), output, errors);
        try
        {
            await completion.WaitAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("媒体工具进程执行超时。");
        }

        return new ProcessOutput(process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
    }
}

internal sealed class WindowsProcessLauncher : IProcessLauncher
{
    public OperationResult<bool> Start(string target, string? workingDirectory, bool useShell)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(target)
            {
                WorkingDirectory = workingDirectory ?? string.Empty,
                UseShellExecute = useShell
            });
            // The Steam protocol can be accepted by an existing process without returning a process handle.
            return process != null || useShell
                ? new(OperationStatus.Success, true)
                : new(OperationStatus.Failed, false, "无法启动游戏进程。");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or ArgumentException)
        {
            return new(OperationStatus.Failed, false, "无法启动游戏。请检查可执行文件或 Steam 是否可用。");
        }
    }
}

internal sealed class WindowsProcessReader : IProcessReader
{
    public IReadOnlyList<RunningProcess> GetProcesses()
    {
        var result = new List<RunningProcess>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    var name = process.ProcessName;
                    var path = ReadPath(process);
                    result.Add(new RunningProcess(process.Id, name, path));
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }

        return result;
    }

    private static string? ReadPath(Process process)
    {
        try { return process.MainModule?.FileName; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { return null; }
    }
}

internal sealed class WindowsSteamInstallLocator : ISteamInstallLocator
{
    public IReadOnlyList<string> GetInstallPaths()
    {
        string?[] candidates =
        [
            ReadPath(RegistryHive.CurrentUser, RegistryView.Default, "SteamPath"),
            ReadPath(RegistryHive.LocalMachine, RegistryView.Registry32, "InstallPath"),
            ReadPath(RegistryHive.LocalMachine, RegistryView.Registry64, "InstallPath")
        ];
        return candidates.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? ReadPath(RegistryHive hive, RegistryView view, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var steam = root.OpenSubKey(@"SOFTWARE\Valve\Steam");
            return steam?.GetValue(name) as string;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
