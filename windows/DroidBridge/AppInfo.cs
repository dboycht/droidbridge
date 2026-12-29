using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media.Imaging;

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

    // Image.Source 默认可能使用 ICO 中的首帧（16px），页头和关于窗口共用最大帧。
    private static readonly Lazy<BitmapSource> Logo = new(() =>
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/App.ico"))!.Stream;
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.MaxBy(image => image.PixelWidth)!;
        frame.Freeze();
        return frame;
    });

    public static BitmapSource HeaderLogo => Logo.Value;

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
