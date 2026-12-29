using System.IO;
using System.Reflection;

namespace DroidBridge.App;

public static class AppInfo
{
    public const string ProductName = "DroidBridge";
    public const string Description = "通过 USB 调试连接 Android 手机与 Windows 11 电脑";
    public const string Author = "Mizuki";
    public const string LicenseName = "CC BY-NC 4.0";
    public const string RepositoryUrl = "https://github.com/dboycht/droidbridge";
    public const string VersionSource = "仓库根目录 version.txt";

    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DroidBridge.version.txt");
        if (stream is not null)
        {
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd().Trim();
            if (text.Length > 0)
            {
                return text;
            }
        }

        return "0.0.0";
    }
}
