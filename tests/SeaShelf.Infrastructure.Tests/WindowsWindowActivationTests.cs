using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Xunit.Abstractions;

namespace SeaShelf.Infrastructure.Tests;

public sealed class InteractiveWindowsFactAttribute : FactAttribute
{
    public InteractiveWindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive ||
            Environment.GetEnvironmentVariable("SEASHELF_TEST_INTERACTIVE_WINDOW") != "1")
        {
            Skip = "Requires an interactive Windows session and SEASHELF_TEST_INTERACTIVE_WINDOW=1.";
        }
    }
}

public sealed class WindowsWindowActivationTests(ITestOutputHelper testOutput)
{
    [InteractiveWindowsFact]
    [Trait("Category", "InteractiveWindowsIntegration")]
    public async Task DetectsAndRestoresMinimizedWindowInAnotherWindowsProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // The helper is isolated from the actual SeaShelf window.
        var script = """
            $ErrorActionPreference = 'Stop'
            Add-Type -AssemblyName PresentationFramework
            $window = [Windows.Window]::new()
            $window.Title = 'SeaShelf window activation test'
            $window.Width = 260
            $window.Height = 120
            $window.ShowActivated = $false
            $window.ShowInTaskbar = $false
            $window.WindowState = [Windows.WindowState]::Minimized
            $window.Show()
            [Console]::WriteLine(([Windows.Interop.WindowInteropHelper]::new($window)).Handle.ToInt64())
            $timer = [Windows.Threading.DispatcherTimer]::new()
            $timer.Interval = [TimeSpan]::FromMilliseconds(100)
            $timer.Add_Tick({ if ([IO.File]::Exists($env:SEASHELF_TEST_WINDOW_EXIT)) { $window.Close() } })
            $timer.Start()
            $application = [Windows.Application]::new()
            [void]$application.Run()
            """;
        using var directory = new TestDirectory();
        var exitSignal = Path.Combine(directory.Root, "stop");
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["SEASHELF_TEST_WINDOW_EXIT"] = exitSignal;
        foreach (var argument in new[] { "-Sta", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        {
            start.ArgumentList.Add(argument);
        }

        using var helper = Process.Start(start)!;
        var property = $"SeaShelf.Tests.MainWindow.{Guid.NewGuid():N}";
        nint handle = 0;
        try
        {
            var output = await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(long.TryParse(output, out var rawHandle));
            handle = (nint)rawHandle;
            Assert.True(IsIconic(handle));
            WindowsWindowActivator.RegisterWindow(handle, property);

            var activator = new WindowsWindowActivator(property);
            var failure = Record.Exception(activator.Activate);

            Assert.True(SpinWait.SpinUntil(() => !IsIconic(handle), TimeSpan.FromSeconds(3)));
            if (failure is null)
            {
                Assert.True(SpinWait.SpinUntil(() => GetForegroundWindow() == handle, TimeSpan.FromSeconds(3)));
                testOutput.WriteLine("The helper window was restored and became the Windows foreground window.");
            }
            else
            {
                Assert.Contains("切换到前台", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
                testOutput.WriteLine("The helper window was restored. Windows declined the foreground request from the test runner.");
            }
        }
        finally
        {
            if (handle != 0)
            {
                WindowsWindowActivator.UnregisterWindow(handle, property);
            }

            File.WriteAllText(exitSignal, string.Empty);
            try
            {
                await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                helper.Kill();
                await helper.WaitForExitAsync();
            }
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
