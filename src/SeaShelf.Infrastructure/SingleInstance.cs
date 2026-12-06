using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure;

public interface IInstanceMutex : IDisposable
{
    bool TryAcquire();
}

public interface IWindowActivator
{
    void Activate();
}

public sealed class SingleInstance(IInstanceMutex mutex, IWindowActivator window) : ISingleInstance
{
    public bool TryAcquire() => mutex.TryAcquire();
    public void ActivateExistingWindow() => window.Activate();
    public void Dispose() => mutex.Dispose();
}

public sealed class NamedInstanceMutex(string name = @"Global\SeaShelf.SingleInstance") : IInstanceMutex
{
    private readonly object gate = new();
    private Mutex? mutex;
    private bool disposed;

    public bool TryAcquire()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (mutex is not null)
            {
                return true;
            }

            // Keep the named kernel object alive for the process lifetime. Closing the handle
            // can then run on any thread, including after asynchronous shutdown.
            var candidate = new Mutex(initiallyOwned: false, name, out var created);
            if (created)
            {
                mutex = candidate;
                return true;
            }

            candidate.Dispose();
            return false;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            mutex?.Dispose();
            mutex = null;
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsWindowActivator(string windowProperty = WindowsWindowActivator.MainWindowProperty) : IWindowActivator
{
    private const string MainWindowProperty = "SeaShelf.MainWindow";
    private const int RestoreWindow = 9;

    public static void RegisterWindow(nint handle) => RegisterWindow(handle, MainWindowProperty);

    public static void RegisterWindow(nint handle, string windowProperty)
    {
        if (!SetProp(handle, windowProperty, 1))
        {
            throw new Win32Exception();
        }
    }

    public static void UnregisterWindow(nint handle) => UnregisterWindow(handle, MainWindowProperty);

    public static void UnregisterWindow(nint handle, string windowProperty) => RemoveProp(handle, windowProperty);

    public void Activate()
    {
        // The mutex is created before the primary instance builds its main window.
        var timer = Stopwatch.StartNew();
        var handle = FindWindow();
        while (handle == 0 && timer.Elapsed < TimeSpan.FromSeconds(3))
        {
            Thread.Sleep(50);
            handle = FindWindow();
        }

        if (handle == 0)
        {
            throw new InvalidOperationException("无法找到已运行的 SeaShelf 窗口。");
        }

        if (IsIconic(handle))
        {
            ShowWindowAsync(handle, RestoreWindow);
            SpinWait.SpinUntil(() => !IsIconic(handle), TimeSpan.FromMilliseconds(500));
        }

        if (GetForegroundWindow() != handle && !SetForegroundWindow(handle))
        {
            FlashWindow(handle, true);
            throw new InvalidOperationException("Windows 未能将已运行的 SeaShelf 窗口切换到前台。");
        }
    }

    private nint FindWindow()
    {
        nint handle = 0;
        EnumWindows((candidate, _) =>
        {
            if (GetProp(candidate, windowProperty) == 0)
            {
                return true;
            }

            handle = candidate;
            return false;
        }, 0);
        return handle;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool WindowCallback(nint handle, nint parameter);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProp(nint handle, string name, nint value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetProp(nint handle, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint RemoveProp(nint handle, string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint handle, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindow(nint handle, [MarshalAs(UnmanagedType.Bool)] bool invert);
}
