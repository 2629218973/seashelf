using System.Windows;
using System.Windows.Interop;
using SeaShelf.Infrastructure;

namespace SeaShelf.App;

public partial class MainWindow : Window
{
    private nint handle;

    public MainWindow(IServiceProvider services)
    {
        InitializeComponent();
        InitializeShell(services);
    }

    partial void InitializeShell(IServiceProvider services);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        handle = new WindowInteropHelper(this).Handle;
        WindowsWindowActivator.RegisterWindow(handle);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (handle != 0)
            WindowsWindowActivator.UnregisterWindow(handle);
        base.OnClosed(e);
    }
}
