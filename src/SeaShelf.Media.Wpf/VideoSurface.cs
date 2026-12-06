using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace SeaShelf.Media.Wpf;

public sealed class VideoSurface : HwndHost
{
    private const uint Child = 0x40000000;
    private const uint Visible = 0x10000000;
    private const uint ClipSiblings = 0x04000000;
    private const uint ClipChildren = 0x02000000;

    public nint WindowHandle { get; private set; }
    public event EventHandler? WindowHandleChanged;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var handle = CreateWindowEx(0, "static", null, Child | Visible | ClipSiblings | ClipChildren,
            0, 0, 1, 1, hwndParent.Handle, 0, 0, 0);
        if (handle == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        WindowHandle = handle;
        try { WindowHandleChanged?.Invoke(this, EventArgs.Empty); }
        catch
        {
            WindowHandle = 0;
            DestroyWindow(handle);
            throw;
        }
        return new HandleRef(this, handle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        WindowHandle = 0;
        try { WindowHandleChanged?.Invoke(this, EventArgs.Empty); }
        finally { DestroyWindow(hwnd.Handle); }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);
}
