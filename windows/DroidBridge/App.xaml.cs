using System.Runtime.InteropServices;
using System.Windows;
using DroidBridge.Media;

namespace DroidBridge.App;

public partial class App : Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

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

        base.OnStartup(e);
    }
}
