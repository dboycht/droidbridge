using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using DroidBridge.Core;

namespace DroidBridge.App;

public partial class MainWindow : Window
{
    // protocol/ 目录尚未有握手协议草案（Mac 端负责起草）。协议落地后在此接入握手服务并改为 true。
    private static readonly bool HandshakeProtocolAvailable = false;

    private readonly ObservableCollection<DeviceItem> _devices = [];
    private readonly DispatcherTimer _refreshTimer;
    private AdbClient? _adbClient;
    private string? _adbNumber;
    private bool _refreshing;

    public MainWindow()
    {
        InitializeComponent();

        DeviceList.ItemsSource = _devices;
        VersionText.Text = $"v{AppInfo.Version}";

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _refreshTimer.Tick += async (_, _) => await RefreshAsync(rediscover: false, showBusy: false);

        Loaded += async (_, _) =>
        {
            _refreshTimer.Start();
            await RefreshAsync(rediscover: true, showBusy: false);
        };
        Activated += async (_, _) => await RefreshAsync(rediscover: false, showBusy: false);
        Closed += (_, _) => _refreshTimer.Stop();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync(rediscover: true, showBusy: true);
    }

    private void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        new AboutWindow { Owner = this }.ShowDialog();
    }

    private async Task RefreshAsync(bool rediscover, bool showBusy)
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        if (showBusy)
        {
            SetRefreshingUi(true);
        }

        try
        {
            if (rediscover)
            {
                _adbClient = null;
                _adbNumber = null;
            }

            if (_adbClient is null)
            {
                var adbPath = AdbLocator.Locate();
                if (adbPath is null)
                {
                    ApplyNoAdb();
                    return;
                }

                _adbClient = new AdbClient(adbPath);
            }

            if (_adbNumber is null)
            {
                try
                {
                    _adbNumber = (await _adbClient.GetVersionAsync()).Number;
                }
                catch (AdbException)
                {
                    _adbNumber = string.Empty;
                }
            }

            IReadOnlyList<AdbDevice> devices;
            try
            {
                devices = await _adbClient.ListDevicesAsync();
            }
            catch (AdbException ex)
            {
                _devices.Clear();
                ShowError(ex.Message);
                UpdateEmptyState(adbMissing: false);
                UpdateFooter();
                UpdateHandshakeState();
                return;
            }

            ShowError(null);
            _devices.Clear();
            foreach (var device in devices)
            {
                _devices.Add(DeviceItem.FromDevice(device));
            }

            UpdateEmptyState(adbMissing: false);
            UpdateFooter();
            UpdateHandshakeState();
        }
        finally
        {
            _refreshing = false;
            if (showBusy)
            {
                SetRefreshingUi(false);
            }
        }
    }

    private void ApplyNoAdb()
    {
        _devices.Clear();
        ShowError(null);

        EmptyTitle.Text = "未找到 ADB 工具";
        EmptyBody.Text =
            "DroidBridge 依赖 Android platform-tools 中的 adb.exe。\n" +
            "• 安装 platform-tools 并把所在目录加入 PATH\n" +
            "• 或设置 ANDROID_HOME 环境变量指向 Android SDK 目录\n" +
            "完成后点击「刷新设备」。";
        EmptyPanel.Visibility = Visibility.Visible;

        FooterAdbText.Text = "未找到 adb.exe（已检查 ANDROID_HOME / ANDROID_SDK_ROOT / PATH / LOCALAPPDATA）";
        FooterAdbText.ToolTip = FooterAdbText.Text;
        FooterRefreshText.Text = $"上次刷新 {DateTime.Now:HH:mm:ss}";
        UpdateHandshakeState();
    }

    private void UpdateEmptyState(bool adbMissing)
    {
        var isEmpty = _devices.Count == 0;
        EmptyPanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        DeviceScroll.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;

        if (isEmpty && !adbMissing)
        {
            EmptyTitle.Text = "未检测到 Android 设备";
            EmptyBody.Text =
                "1. 用 USB 数据线连接手机与电脑\n" +
                "2. 在手机「开发者选项」中打开「USB 调试」\n" +
                "3. 手机上弹出授权提示时选择「允许」\n\n" +
                "连接后设备会自动出现在这里。";
        }
    }

    private void UpdateFooter()
    {
        if (_adbClient is not null)
        {
            var version = string.IsNullOrEmpty(_adbNumber) ? "ADB" : $"ADB {_adbNumber}";
            FooterAdbText.Text = $"{version} · {_adbClient.AdbPath}";
            FooterAdbText.ToolTip = FooterAdbText.Text;
        }

        FooterRefreshText.Text = $"上次刷新 {DateTime.Now:HH:mm:ss}";
    }

    private void UpdateHandshakeState()
    {
        if (_adbClient is null)
        {
            HandshakeButton.IsEnabled = false;
            HandshakeHint.Text = "未找到 ADB 工具";
            return;
        }

        if (!_devices.Any(device => device.IsAuthorized))
        {
            HandshakeButton.IsEnabled = false;
            HandshakeHint.Text = "连接并授权设备后可发起握手";
            return;
        }

        if (!HandshakeProtocolAvailable)
        {
            HandshakeButton.IsEnabled = false;
            HandshakeHint.Text = "握手协议尚未提交，暂不可发起";
            return;
        }

        HandshakeButton.IsEnabled = true;
        HandshakeHint.Text = "已就绪，可对已授权设备发起握手";
    }

    private void ShowError(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            ErrorText.Text = string.Empty;
            return;
        }

        ErrorText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void SetRefreshingUi(bool refreshing)
    {
        RefreshButton.IsEnabled = !refreshing;
        RefreshButton.Content = refreshing ? "正在刷新…" : "刷新设备";
    }
}
