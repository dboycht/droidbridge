using System.Runtime.InteropServices;
using System.Windows;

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

        base.OnStartup(e);
    }
}
