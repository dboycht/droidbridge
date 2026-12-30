using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using DroidBridge.Media;

namespace DroidBridge.App;

internal sealed record VirtualCameraSnapshot(object? Session, bool FirstFrame, VirtualCameraHost? Host, string? Failure);

public partial class VirtualCameraToolsWindow : Window
{
    private readonly Func<VirtualCameraSnapshot> _snapshot;

    internal VirtualCameraToolsWindow(Func<VirtualCameraSnapshot> snapshot)
    {
        _snapshot = snapshot;
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        RefreshButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
        Feedback.Text = "正在检查注册、设备枚举和共享帧…";
        var start = _snapshot();
        var (checks, enumeration) = await Task.Run(async () =>
        {
            using var output = new StringWriter();
            try
            {
                await VirtualCameraDiagnostics.RunAsync(output, shareable: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                output.WriteLine($"系统检查失败（HRESULT 0x{ex.GetBaseException().HResult:X8}）");
            }

            string enumeration;
            try
            {
                enumeration = start.Host?.CheckSystemEnumeration() switch
                {
                    true => "已枚举到本会话的 DroidBridge 虚拟摄像头",
                    false => "未枚举到本会话的虚拟摄像头，请在目标应用复查",
                    null => "待确认，请开启虚拟摄像头后重新检查",
                };
            }
            catch (Exception ex)
            {
                enumeration = $"检查失败（HRESULT 0x{ex.GetBaseException().HResult:X8}）";
            }
            return (output.ToString(), enumeration);
        });
        if (!IsLoaded)
        {
            return;
        }

        var current = _snapshot();
        if (!ReferenceEquals(start.Session, current.Session) || !ReferenceEquals(start.Host, current.Host))
        {
            Report.Text = "摄像头会话在检查过程中发生变化。请重新检查。";
        }
        else
        {
            var preview = current.FirstFrame ? "已显示本地首帧" : "尚无本地首帧";
            var output = current.Failure ?? (current.Host is null ? "尚未启动" : "Media Foundation 启动成功");
            Report.Text = $"DroidBridge {AppInfo.Version}{Environment.NewLine}本地预览：{preview}{Environment.NewLine}" +
                $"虚拟输出：{output}{Environment.NewLine}系统枚举：{enumeration}{Environment.NewLine}" +
                $"实际取帧：待在目标应用选择 DroidBridge 并确认连续非黑画面。{Environment.NewLine}{Environment.NewLine}{checks}";
            CopyButton.IsEnabled = true;
        }
        Feedback.Text = "检查完成。报告省略本机路径、设备标识和原始异常消息。";
        RefreshButton.IsEnabled = true;
    }

    private void Setup_Click(object sender, RoutedEventArgs e)
    {
        var option = (string)((Button)sender).Tag;
        var (action, location) = option switch
        {
            "Install" => ("--install-virtual-camera", "首次安装。请在新包的解压目录执行。"),
            "Repair" => ("--repair-virtual-camera", "修复或升级。请在希望启用的包目录执行，并保留上一套文件。"),
            "Restore" => ("--repair-virtual-camera", "切回上一包。请在上一包的保留目录执行。该包须提供修复入口。"),
            "Uninstall" => ("--uninstall-virtual-camera", "卸载注册。请在当前注册所指向的包目录执行。"),
            _ => throw new ArgumentOutOfRangeException(nameof(sender)),
        };
        if (MessageBox.Show(this, $"{location}\n\n复制命令后请退出 DroidBridge，再在相应目录的管理员 PowerShell 执行。是否复制？",
            "确认复制管理员命令", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            Copy($"(Start-Process -FilePath '.\\DroidBridge.exe' -ArgumentList '{action}' -NoNewWindow -Wait -PassThru).ExitCode",
                "命令已复制。退出 DroidBridge 后执行，完成后重新打开本窗口检查。");
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => Copy(Report.Text, "脱敏诊断已复制。");

    private void Copy(string text, string success)
    {
        try
        {
            Clipboard.SetText(text);
            Feedback.Text = success;
        }
        catch (ExternalException)
        {
            Feedback.Text = "剪贴板暂不可用，请重试。";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
