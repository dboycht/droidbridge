using System.Runtime.InteropServices;
using System.Windows;
using DroidBridge.Media;

namespace DroidBridge.App;

public partial class App : Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(nint handle);

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(arg => arg is "--version" or "-v"))
        {
            AttachConsole(-1);
            Console.WriteLine(AppInfo.Version);
            Shutdown(0);
            return;
        }

        if (e.Args.Contains("--check-virtual-camera"))
        {
            AttachConsole(-1);
            try
            {
                VirtualCameraHost.CheckSourceRegistration();
                Console.WriteLine("64 位 COM 注册及媒体源文件检查通过。");
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(1);
            }
            return;
        }

        if (e.Args is ["--diagnose-virtual-camera"])
        {
            AttachConsole(-1);
            Shutdown(VirtualCameraDiagnostics.RunAsync(Console.Out).GetAwaiter().GetResult());
            return;
        }

        if (e.Args is ["--test-virtual-camera"])
        {
            if (GetFileType(GetStdHandle(-11)) is 1 or 3)
            {
                Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            }
            else
            {
                AttachConsole(-1);
            }
            Shutdown(Task.Run(() => VirtualCameraSmokeTest.Run(Console.Out)).GetAwaiter().GetResult());
            return;
        }

        if (e.Args.Length == 1 && e.Args[0] is
            "--install-virtual-camera" or "--repair-virtual-camera" or "--uninstall-virtual-camera")
        {
            AttachConsole(-1);
            try
            {
                var action = e.Args[0] switch
                {
                    "--install-virtual-camera" => VirtualCameraSetupAction.Install,
                    "--repair-virtual-camera" => VirtualCameraSetupAction.Repair,
                    _ => VirtualCameraSetupAction.Uninstall,
                };
                VirtualCameraSetup.Run(action);
                Console.WriteLine(action == VirtualCameraSetupAction.Uninstall
                    ? "虚拟摄像头 COM 注册已移除。" : "虚拟摄像头 COM 注册检查通过。");
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(1);
            }
            return;
        }

        base.OnStartup(e);
    }
}
