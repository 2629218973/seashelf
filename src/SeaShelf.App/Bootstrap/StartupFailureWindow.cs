using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace SeaShelf.App.Bootstrap;

internal sealed class StartupFailureWindow : Window
{
    private readonly AppBootstrap host;
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
    private bool restoring;

    public StartupFailureWindow(AppBootstrap host)
    {
        this.host = host;
        Title = "海上书架启动失败";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Closing += (_, e) => e.Cancel = restoring;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock
        {
            FontSize = 22,
            Text = host.Stage switch
            {
                StartupStage.Restore => "无法应用备份恢复",
                StartupStage.Configuration => "无法加载配置",
                StartupStage.Database => "无法初始化或迁移媒体库",
                StartupStage.Window => "无法打开主窗口",
                StartupStage.Services => "无法初始化应用服务",
                _ => "无法访问应用数据目录"
            }
        });

        status.Text = host.LogsDirectory is { } logs
            ? $"应用已停止启动。日志目录为 {logs}。"
            : "应用已停止启动。请检查当前账户对本地应用数据目录的访问权限。";
        panel.Children.Add(status);
        panel.Children.Add(actions);
        AddAction("查看日志", (_, _) => OpenLogs(), Directory.Exists(host.LogsDirectory));
        AddAction("选择备份恢复", async (_, _) => await RestoreAsync(), host.LogsDirectory is not null);
        if (host.Stage == StartupStage.Configuration)
            AddAction("重置配置", (_, _) => ResetConfig());
        AddAction("退出", (_, _) => Close());
        Content = panel;
    }

    private void AddAction(string title, RoutedEventHandler action, bool enabled = true)
    {
        var button = new Button
        {
            Content = title,
            IsEnabled = enabled,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(14, 7, 14, 7)
        };
        button.Click += action;
        actions.Children.Add(button);
    }

    private void OpenLogs()
    {
        if (host.LogsDirectory is not { } directory)
            return;

        try { using var process = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            host.LogError(ex, nameof(OpenLogs));
            status.Text = $"无法打开日志目录 {directory}。";
        }
    }

    private async Task RestoreAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = host.Stage == StartupStage.Configuration
                ? "SeaShelf 备份 (*.zip;*.json)|*.zip;*.json"
                : "SeaShelf 备份 (*.zip)|*.zip",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;
        if (MessageBox.Show(this, "应用将登记或恢复所选备份，然后重新尝试启动。继续吗？", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        restoring = true;
        actions.IsEnabled = false;
        try
        {
            await host.RestoreAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            host.LogError(ex, nameof(RestoreAsync));
            status.Text = "无法使用所选备份。请检查备份文件或查看日志。";
            return;
        }
        finally
        {
            restoring = false;
            actions.IsEnabled = true;
        }

        DialogResult = true;
    }

    private void ResetConfig()
    {
        if (MessageBox.Show(this, "现有配置将存档，并使用默认配置重新启动。继续吗？", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            host.ResetConfig();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            host.LogError(ex, nameof(ResetConfig));
            status.Text = "无法重置配置。请查看日志。";
        }
    }
}
