using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DroidBridge.Core;

namespace DroidBridge.App;

public partial class MainWindow : Window
{
    private enum SessionPhase
    {
        Idle,
        Connecting,
        Connected,
    }

    private enum PhotoNoticeKind
    {
        Info,
        Success,
        Error,
    }

    private static readonly Brush HintNormal = HexBrush("#8A94A6");
    private static readonly Brush HintSuccess = HexBrush("#15803D");
    private static readonly Brush HintError = HexBrush("#B91C1C");

    private readonly ObservableCollection<DeviceItem> _devices = [];
    private readonly DispatcherTimer _refreshTimer;
    private AdbClient? _adbClient;
    private string? _adbNumber;
    private bool _refreshing;
    private bool _updatingDevices;
    private bool _allowClose;

    private SessionPhase _phase = SessionPhase.Idle;
    private CancellationTokenSource? _sessionCts;
    private ControlConnection? _connection;
    private Task? _sessionTask;
    private string? _selectedSerial;
    private string? _sessionSerial;
    private volatile string? _abortReason;
    private string? _sessionStatus;
    private Brush _sessionStatusBrush = HintNormal;

    private string? _adbError;
    private string? _mirrorError;
    private ScrcpyProcess? _mirror;
    private bool _mirrorStarting;
    private string? _sessionTitle;
    private string? _sessionWelcomeApp;
    private long _lastHeartbeatId;
    private DateTime _lastHeartbeatAt;
    private CancellationTokenSource? _photoCts;
    private Task? _photoTask;
    private bool _photoActive;
    private string? _photoAbortReason;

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
        Closing += MainWindow_Closing;
        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            _sessionCts?.Cancel();
            _photoCts?.Cancel();
            _connection?.Dispose();
            _mirror?.Terminate();
            _mirror?.Dispose();
            _sessionCts?.Dispose();
        };
    }

    private void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        new AboutWindow { Owner = this }.ShowDialog();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync(rediscover: true, showBusy: true);
    }

    private void HandshakeButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_phase)
        {
            case SessionPhase.Idle:
                StartSession();
                break;
            case SessionPhase.Connecting:
            case SessionPhase.Connected:
                CancelSession();
                break;
        }
    }

    private void MirrorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null)
        {
            return;
        }

        if (_mirror is not null || _mirrorStarting)
        {
            return;
        }

        var scrcpyPath = ScrcpyLocator.Locate();
        if (scrcpyPath is null)
        {
            _mirrorError = "未找到 scrcpy.exe。请使用 scrcpy 官方发行包，将 scrcpy.exe 放到本程序目录或设置环境变量 DROIDBRIDGE_SCRCPY。";
            RefreshErrorBanner();
            return;
        }

        _mirrorError = null;
        RefreshErrorBanner();
        _mirrorStarting = true;
        UpdateMirrorButton();
        UpdateConnectedHint();
        try
        {
            var mirror = ScrcpyLauncher.Start(scrcpyPath, _adbClient.AdbPath, _sessionSerial);
            _mirrorStarting = false;
            _mirror = mirror;
            UpdateMirrorButton();
            UpdateConnectedHint();
            _ = MonitorMirrorAsync(mirror);
        }
        catch (Exception ex)
        {
            _mirrorStarting = false;
            _mirrorError = $"投屏启动失败：{ex.Message}";
            RefreshErrorBanner();
            UpdateMirrorButton();
            UpdateConnectedHint();
        }
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDevices)
        {
            return;
        }

        if (_phase != SessionPhase.Idle)
        {
            RestoreSelection();
            return;
        }

        _selectedSerial = (DeviceList.SelectedItem as DeviceItem)?.Serial;
        _sessionStatus = null;
        _sessionStatusBrush = HintNormal;
        UpdateHandshakeState();
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || (_phase == SessionPhase.Idle && _connection is null))
        {
            return;
        }

        e.Cancel = true;
        _sessionCts?.Cancel();
        if (_sessionTask is not null)
        {
            try
            {
                await _sessionTask;
            }
            catch (Exception)
            {
                // 会话任务自行处理异常，这里只等待清理完成。
            }
        }

        _allowClose = true;
        Close();
    }

    private void StartSession()
    {
        if (_phase != SessionPhase.Idle || _adbClient is null)
        {
            return;
        }

        var device = SelectedDevice();
        if (device is null || !device.IsAuthorized)
        {
            return;
        }

        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        _connection = null;
        _abortReason = null;
        _sessionStatus = null;
        _sessionStatusBrush = HintNormal;
        _sessionSerial = device.Serial;
        _sessionTitle = device.Title;
        _sessionWelcomeApp = null;
        _lastHeartbeatId = 0;
        _lastHeartbeatAt = default;
        _mirrorError = null;
        _photoActive = false;
        _photoAbortReason = null;
        ShowPhotoMessage(null, PhotoNoticeKind.Info);
        RefreshErrorBanner();
        _phase = SessionPhase.Connecting;

        SetButton("取消连接", true);
        UpdateMirrorButton();
        UpdatePhotoButton();
        SetHint($"正在连接「{device.Title}」…", HintNormal);

        var adb = _adbClient;
        var serial = device.Serial;
        var title = device.Title;
        _sessionTask = RunSessionAsync(adb, serial, title, _sessionCts.Token);
    }

    private void CancelSession()
    {
        if (_phase == SessionPhase.Idle)
        {
            return;
        }

        SetButton(_phase == SessionPhase.Connected ? "正在断开…" : "正在取消…", false);
        _sessionCts?.Cancel();
    }

    private async Task RunSessionAsync(AdbClient adb, string serial, string title, CancellationToken cancellationToken)
    {
        var connector = new ControlConnector(adb);
        ControlConnection? connection = null;
        string endMessage;
        Brush endBrush;

        try
        {
            connection = await connector.ConnectAsync(
                serial,
                AppInfo.Version,
                progress => Dispatcher.InvokeAsync(() => ShowConnectProgress(title, progress)),
                cancellationToken).ConfigureAwait(false);

            await Dispatcher.InvokeAsync(() =>
            {
                _connection = connection;
                _phase = SessionPhase.Connected;
                _sessionWelcomeApp = connection.Welcome.App;
                _lastHeartbeatId = 0;
                _lastHeartbeatAt = default;
                SetButton("断开连接", true);
                UpdateMirrorButton();
                UpdatePhotoButton();
                UpdateConnectedHint();
            });

            await connection.HeartbeatLoopAsync(
                id =>
                {
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (_phase != SessionPhase.Connected)
                        {
                            return;
                        }

                        _lastHeartbeatId = id;
                        _lastHeartbeatAt = DateTime.Now;
                        UpdateConnectedHint();
                    });
                },
                cancellationToken).ConfigureAwait(false);

            endMessage = "已断开连接";
            endBrush = HintNormal;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (_abortReason is not null)
            {
                endMessage = _abortReason;
                endBrush = HintError;
            }
            else if (connection is not null)
            {
                endMessage = "已断开连接";
                endBrush = HintNormal;
            }
            else
            {
                endMessage = "已取消连接";
                endBrush = HintNormal;
            }
        }
        catch (Exception ex)
        {
            var detail = DescribeException(ex);
            endMessage = connection is null ? $"握手失败：{detail}" : $"连接已断开：{detail}";
            endBrush = HintError;
        }
        finally
        {
            _photoCts?.Cancel();
            var photoTask = _photoTask;
            if (photoTask is not null)
            {
                try
                {
                    await photoTask.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 照片任务内部已处理异常，这里等待清理完成。
                }
            }

            await CloseMirrorAsync().ConfigureAwait(false);
            if (connection is not null)
            {
                await connection.DisconnectAsync().ConfigureAwait(false);
            }
        }

        await Dispatcher.InvokeAsync(() =>
        {
            _connection = null;
            _phase = SessionPhase.Idle;
            _sessionSerial = null;
            _sessionTitle = null;
            _sessionWelcomeApp = null;
            _lastHeartbeatId = 0;
            _lastHeartbeatAt = default;
            _mirrorStarting = false;
            _photoActive = false;
            _photoAbortReason = null;
            _photoTask = null;
            _abortReason = null;
            _sessionStatus = endMessage;
            _sessionStatusBrush = endBrush;
            ShowPhotoMessage(null, PhotoNoticeKind.Info);
            RestoreSelection();
            UpdateMirrorButton();
            UpdatePhotoButton();
            UpdateHandshakeState();
        });
    }

    private void ShowConnectProgress(string title, ControlConnectProgress progress)
    {
        if (_phase != SessionPhase.Connecting)
        {
            return;
        }

        var stage = progress.Stage switch
        {
            ControlConnectStage.LaunchingActivity => "正在启动手机端页面",
            ControlConnectStage.CreatingForward => "正在创建端口转发",
            ControlConnectStage.ConnectingSocket => "正在连接本机转发端口",
            ControlConnectStage.Handshaking => "正在握手",
            ControlConnectStage.WaitingRetry => "等待重试",
            _ => "连接中",
        };
        var counter = progress.Stage switch
        {
            ControlConnectStage.LaunchingActivity => string.Empty,
            ControlConnectStage.WaitingRetry => $"（第 {progress.Attempt + 1}/{progress.MaxAttempts} 次尝试前等待）",
            _ => $"（第 {progress.Attempt}/{progress.MaxAttempts} 次）",
        };
        SetHint($"正在连接「{title}」· {stage}{counter}", HintNormal);
    }

    private void UpdateConnectedHint()
    {
        if (_phase != SessionPhase.Connected || _sessionTitle is null)
        {
            return;
        }

        var parts = new List<string>
        {
            $"已连接「{_sessionTitle}」",
            $"手机应用 v{_sessionWelcomeApp}",
            _lastHeartbeatId > 0 ? $"心跳 #{_lastHeartbeatId} {_lastHeartbeatAt:HH:mm:ss}" : "等待首次心跳",
        };
        if (_mirror is not null)
        {
            parts.Add("投屏中");
        }
        else if (_mirrorStarting)
        {
            parts.Add("正在启动投屏");
        }

        if (_photoActive)
        {
            parts.Add("拍照中");
        }

        SetHint(string.Join(" · ", parts), HintSuccess);
    }

    private void PhotoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null)
        {
            return;
        }

        if (_photoActive)
        {
            ShowPhotoMessage("正在取消拍照…", PhotoNoticeKind.Info);
            _photoCts?.Cancel();
            return;
        }

        StartPhoto();
    }

    private void StartPhoto()
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null || _photoActive || _sessionCts is null)
        {
            return;
        }

        _photoActive = true;
        _photoAbortReason = null;
        _photoCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        ShowPhotoMessage("正在启动手机拍照页面…", PhotoNoticeKind.Info);
        UpdatePhotoButton();
        UpdateConnectedHint();

        var adb = _adbClient;
        var serial = _sessionSerial;
        _photoTask = RunPhotoAsync(adb, serial, _photoCts.Token);
    }

    private async Task RunPhotoAsync(AdbClient adb, string serial, CancellationToken cancellationToken)
    {
        var client = new PhotoClient(adb);
        try
        {
            string? dimensions = null;
            await client.CaptureAsync(
                serial,
                async (jpeg, token) =>
                {
                    var size = await PhotoImageProcessor.CopyJpegToClipboardAsync(jpeg, token).ConfigureAwait(false);
                    dimensions = $"{size.Width}×{size.Height}";
                },
                progress => Dispatcher.InvokeAsync(() => ShowPhotoProgress(progress)),
                cancellationToken).ConfigureAwait(false);

            await Dispatcher.InvokeAsync(() =>
            {
                if (_phase != SessionPhase.Connected)
                {
                    return;
                }

                ShowPhotoMessage($"已复制到剪贴板（{dimensions}）", PhotoNoticeKind.Success);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_phase == SessionPhase.Connected)
                {
                    ShowPhotoMessage(
                        _photoAbortReason ?? "已取消拍照",
                        _photoAbortReason is null ? PhotoNoticeKind.Info : PhotoNoticeKind.Error);
                }
                else
                {
                    ShowPhotoMessage(null, PhotoNoticeKind.Info);
                }
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_phase == SessionPhase.Connected)
                {
                    ShowPhotoMessage($"拍照失败：{ex.Message}", PhotoNoticeKind.Error);
                }
                else
                {
                    ShowPhotoMessage(null, PhotoNoticeKind.Info);
                }
            });
        }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _photoActive = false;
                _photoTask = null;
                _photoCts?.Dispose();
                _photoCts = null;
                UpdatePhotoButton();
                UpdateConnectedHint();
            });
        }
    }

    private void ShowPhotoProgress(PhotoProgress progress)
    {
        if (!_photoActive || _phase != SessionPhase.Connected)
        {
            return;
        }

        var text = progress switch
        {
            PhotoProgress.Starting => "正在启动手机拍照页面…",
            PhotoProgress.WaitingForReady => "正在连接照片通道…",
            PhotoProgress.WaitingForShutter => "请在手机上允许相机权限并按快门拍照…",
            PhotoProgress.ReceivingJpeg => "正在接收原图…",
            PhotoProgress.WritingClipboard => "正在写入剪贴板…",
            PhotoProgress.WritingReceipt => "正在发送回执…",
            _ => "拍照中…",
        };
        ShowPhotoMessage(text, PhotoNoticeKind.Info);
    }

    private void ShowPhotoMessage(string? message, PhotoNoticeKind kind)
    {
        if (string.IsNullOrEmpty(message))
        {
            PhotoBanner.Visibility = Visibility.Collapsed;
            PhotoBannerText.Text = string.Empty;
            return;
        }

        PhotoBannerText.Text = message;
        switch (kind)
        {
            case PhotoNoticeKind.Success:
                PhotoBanner.Background = HexBrush("#ECFDF3");
                PhotoBanner.BorderBrush = HexBrush("#BBF7D0");
                PhotoBannerText.Foreground = HexBrush("#166534");
                break;
            case PhotoNoticeKind.Error:
                PhotoBanner.Background = HexBrush("#FEF2F2");
                PhotoBanner.BorderBrush = HexBrush("#FECACA");
                PhotoBannerText.Foreground = HexBrush("#B91C1C");
                break;
            default:
                PhotoBanner.Background = HexBrush("#EFF6FF");
                PhotoBanner.BorderBrush = HexBrush("#BFDBFE");
                PhotoBannerText.Foreground = HexBrush("#1D4ED8");
                break;
        }

        PhotoBanner.Visibility = Visibility.Visible;
    }

    private void UpdatePhotoButton()
    {
        if (_phase != SessionPhase.Connected)
        {
            PhotoButton.Content = "拍照";
            PhotoButton.IsEnabled = false;
            return;
        }

        if (_photoActive)
        {
            PhotoButton.Content = "取消拍照";
            PhotoButton.IsEnabled = true;
            return;
        }

        PhotoButton.Content = "拍照";
        PhotoButton.IsEnabled = true;
    }

    private void UpdateMirrorButton()
    {
        if (_phase != SessionPhase.Connected)
        {
            MirrorButton.Content = "投屏";
            MirrorButton.IsEnabled = false;
            return;
        }

        if (_mirror is not null || _mirrorStarting)
        {
            MirrorButton.Content = "投屏中…";
            MirrorButton.IsEnabled = false;
            return;
        }

        MirrorButton.Content = "投屏";
        MirrorButton.IsEnabled = true;
    }

    private async Task MonitorMirrorAsync(ScrcpyProcess mirror)
    {
        var exitCode = await mirror.ExitTask.ConfigureAwait(false);
        var detail = exitCode == 0 ? string.Empty : await mirror.ReadErrorSummaryAsync().ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_mirror, mirror))
            {
                return;
            }

            _mirror = null;
            mirror.Dispose();
            if (exitCode != 0)
            {
                _mirrorError = string.IsNullOrEmpty(detail)
                    ? $"投屏已异常退出（退出码 {exitCode}）。"
                    : $"投屏已异常退出（退出码 {exitCode}）：{detail}";
                RefreshErrorBanner();
            }

            UpdateMirrorButton();
            UpdateConnectedHint();
        });
    }

    private async Task CloseMirrorAsync()
    {
        ScrcpyProcess? mirror = null;
        await Dispatcher.InvokeAsync(() =>
        {
            mirror = _mirror;
            _mirror = null;
            _mirrorStarting = false;
        });

        if (mirror is not null)
        {
            await mirror.CloseAsync().ConfigureAwait(false);
        }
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
                ReplaceDevices([]);
                SetAdbError(ex.Message);
                UpdateEmptyState(adbMissing: false);
                UpdateFooter();
                CheckActiveDevice();
                UpdateHandshakeState();
                return;
            }

            SetAdbError(null);
            ReplaceDevices(devices);
            UpdateEmptyState(adbMissing: false);
            UpdateFooter();
            CheckActiveDevice();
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

    private void ReplaceDevices(IReadOnlyList<AdbDevice> devices)
    {
        _updatingDevices = true;
        try
        {
            _devices.Clear();
            foreach (var device in devices)
            {
                _devices.Add(DeviceItem.FromDevice(device));
            }

            var selected = _selectedSerial is null
                ? null
                : _devices.FirstOrDefault(item => item.Serial == _selectedSerial);
            selected ??= _devices.FirstOrDefault(item => item.IsAuthorized) ?? _devices.FirstOrDefault();
            DeviceList.SelectedItem = selected;
            _selectedSerial = selected?.Serial;
        }
        finally
        {
            _updatingDevices = false;
        }
    }

    private void RestoreSelection()
    {
        _updatingDevices = true;
        try
        {
            DeviceList.SelectedItem = _selectedSerial is null
                ? null
                : _devices.FirstOrDefault(item => item.Serial == _selectedSerial);
        }
        finally
        {
            _updatingDevices = false;
        }
    }

    private void CheckActiveDevice()
    {
        if (_phase == SessionPhase.Idle || _sessionSerial is null)
        {
            return;
        }

        var current = _devices.FirstOrDefault(item => item.Serial == _sessionSerial);
        if (current is not null && current.IsAuthorized)
        {
            return;
        }

        _abortReason = current is null ? "设备已离线，会话已停止" : "设备已未授权或离线，会话已停止";
        _sessionCts?.Cancel();
    }

    private DeviceItem? SelectedDevice() =>
        _selectedSerial is null
            ? null
            : _devices.FirstOrDefault(item => item.Serial == _selectedSerial);

    private void ApplyNoAdb()
    {
        ReplaceDevices([]);
        SetAdbError(null);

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
        CheckActiveDevice();
        UpdateHandshakeState();
    }

    private void UpdateEmptyState(bool adbMissing)
    {
        var isEmpty = _devices.Count == 0;
        EmptyPanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        DeviceList.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;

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
        if (_phase != SessionPhase.Idle)
        {
            return;
        }

        if (_adbClient is null)
        {
            SetButton("发起握手", false);
            SetHint("未找到 ADB 工具", HintNormal);
            return;
        }

        var selected = SelectedDevice();
        if (selected is null || !selected.IsAuthorized)
        {
            SetButton("发起握手", false);
            var baseHint = selected is null && _devices.Count > 0
                ? "请选择一个已授权设备"
                : "连接并授权设备后可发起握手";
            if (_sessionStatus is not null)
            {
                SetHint(_sessionStatus, _sessionStatusBrush);
            }
            else
            {
                SetHint(baseHint, HintNormal);
            }

            return;
        }

        SetButton("发起握手", true);
        if (_sessionStatus is not null)
        {
            SetHint(_sessionStatus, _sessionStatusBrush);
        }
        else
        {
            SetHint($"已就绪，可对「{selected.Title}」发起握手", HintNormal);
        }
    }

    private void SetAdbError(string? message)
    {
        _adbError = message;
        RefreshErrorBanner();
    }

    private void RefreshErrorBanner()
    {
        ShowError(_adbError ?? _mirrorError);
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

    private void SetButton(string text, bool enabled)
    {
        HandshakeButton.Content = text;
        HandshakeButton.IsEnabled = enabled;
    }

    private void SetHint(string text, Brush brush)
    {
        HandshakeHint.Text = text;
        HandshakeHint.Foreground = brush;
    }

    private static string DescribeException(Exception exception)
    {
        if (exception is ControlRemoteErrorException remote)
        {
            var meaning = remote.Code switch
            {
                "unsupported_version" => "协议版本不支持",
                "busy" => "手机端已有其他会话",
                "bad_message" => "消息格式错误",
                _ => "未知错误",
            };
            return $"手机端返回错误 {remote.Code}（{meaning}）";
        }

        return exception.Message;
    }

    private static Brush HexBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
