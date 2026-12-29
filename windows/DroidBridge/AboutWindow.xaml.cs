using System.Diagnostics;
using System.Windows;

namespace DroidBridge.App;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();

        VersionText.Text = $"版本 {AppInfo.Version}";
        AuthorText.Text = AppInfo.Author;
        LicenseText.Text = $"{AppInfo.LicenseName}（署名-非商业性使用 4.0 国际）";
        RepoLink.Inlines.Clear();
        RepoLink.Inlines.Add(new System.Windows.Documents.Run(AppInfo.RepositoryUrl));
        VersionSourceText.Text = AppInfo.VersionSource;
    }

    private void RepoLink_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo(AppInfo.RepositoryUrl) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 打开浏览器失败时不影响关于窗口。
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
