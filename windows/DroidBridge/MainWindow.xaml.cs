using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DroidBridge.Core;
using DroidBridge.Media;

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
    private object? _sessionToken;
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
    private object? _mirrorSessionToken;
    private string? _mirrorProfileLabel;
    private string? _sessionTitle;
    private string? _sessionWelcomeApp;
    private long _lastHeartbeatId;
    private DateTime _lastHeartbeatAt;

    // 拍照与摄像头共用同一互斥协调器（从启动请求到资源释放完成互斥），投屏独立并行。
    private readonly CameraCoordinator _cameraCoordinator = new();
    private int _lensChangeVersion;

    private readonly byte[] _canvasBuffer = new byte[Nv12Canvas.FrameBytes];
    private WebcamPreviewSession? _previewSession;
    private VirtualCameraFrameWriter? _vcWriter;
    private VirtualCameraHost? _vcHost;

    private sealed class WebcamPreviewSession
    {
        public required CameraOperationHandle Operation { get; init; }

        public required LatestFramePreview Pipeline { get; init; }

        public required WriteableBitmap Bitmap { get; init; }

        public required WebcamProfile Profile { get; init; }

        public required string TargetText { get; init; }

        public bool FirstFrameShown { get; set; }

        public int RotationTurns;

        public string? Fault;
    }

    private MirrorProfile SelectedMirrorProfile =>
        MirrorProfileCombo.SelectedItem as MirrorProfile ?? MirrorProfile.Default;

    private WebcamProfile SelectedWebcamProfile =>
        WebcamProfileCombo.SelectedItem as WebcamProfile ?? WebcamProfile.Default;

    public MainWindow()
    {
        InitializeComponent();

        DeviceList.ItemsSource = _devices;
        VersionText.Text = $"v{AppInfo.Version}";
        MirrorProfileCombo.ItemsSource = MirrorProfile.All;
        MirrorProfileCombo.DisplayMemberPath = nameof(MirrorProfile.DisplayName);
        MirrorProfileCombo.SelectedItem = MirrorProfile.Default;
        WebcamProfileCombo.ItemsSource = WebcamProfile.All;
        WebcamProfileCombo.DisplayMemberPath = nameof(WebcamProfile.DisplayName);
        WebcamProfileCombo.SelectedItem = WebcamProfile.Default;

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
            _cameraCoordinator.RequestCancelActive(CameraCancelReason.SessionEnd);
            _previewSession?.Pipeline.Close();
            _connection?.Dispose();
            _mirror?.Terminate();
            _mirror?.Dispose();
            _vcHost?.Dispose();
            _vcWriter?.Dispose();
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
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null || _sessionToken is null)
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
        var profile = SelectedMirrorProfile;
        var sessionToken = _sessionToken;
        try
        {
            var mirror = ScrcpyLauncher.Start(scrcpyPath, _adbClient.AdbPath, _sessionSerial, profile);
            _mirrorStarting = false;
            _mirror = mirror;
            _mirrorSessionToken = sessionToken;
            _mirrorProfileLabel = profile.Label;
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
        var sessionCts = new CancellationTokenSource();
        var sessionToken = new object();
        _sessionCts = sessionCts;
        _sessionToken = sessionToken;
        _lensChangeVersion++;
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
        ShowPhotoMessage(null, PhotoNoticeKind.Info);
        RefreshErrorBanner();
        _phase = SessionPhase.Connecting;

        SetButton("取消连接", true);
        UpdateMirrorButton();
        UpdatePhotoButton();
        UpdateCameraButton();
        SetHint($"正在连接「{device.Title}」…", HintNormal);

        var adb = _adbClient;
        var serial = device.Serial;
        var title = device.Title;
        _sessionTask = RunSessionAsync(adb, serial, title, sessionToken, sessionCts.Token);
    }

    private void CancelSession()
    {
        if (_phase == SessionPhase.Idle)
        {
            return;
        }

        _lensChangeVersion++;
        SetButton(_phase == SessionPhase.Connected ? "正在断开…" : "正在取消…", false);
        _sessionCts?.Cancel();
    }

    private async Task RunSessionAsync(
        AdbClient adb,
        string serial,
        string title,
        object sessionToken,
        CancellationToken cancellationToken)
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
                progress => Dispatcher.InvokeAsync(() =>
                {
                    if (ReferenceEquals(_sessionToken, sessionToken))
                    {
                        ShowConnectProgress(title, progress);
                    }
                }),
                cancellationToken).ConfigureAwait(false);

            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_sessionToken, sessionToken) || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                _connection = connection;
                _phase = SessionPhase.Connected;
                _sessionWelcomeApp = connection.Welcome.App;
                _lastHeartbeatId = 0;
                _lastHeartbeatAt = default;
                SetButton("断开连接", true);
                UpdateMirrorButton();
                UpdatePhotoButton();
                UpdateCameraButton();
                UpdateConnectedHint();
            });

            if (!ReferenceEquals(_sessionToken, sessionToken) || cancellationToken.IsCancellationRequested)
            {
                endMessage = "已取消连接";
                endBrush = HintNormal;
            }
            else
            {
                await connection.HeartbeatLoopAsync(
                    id =>
                    {
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (!ReferenceEquals(_sessionToken, sessionToken) || _phase != SessionPhase.Connected)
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
            // 每项清理独立兜底：任一项异常都不能阻止后续收回相机、投屏、映射与控制连接。
            try
            {
                while (true)
                {
                    var handle = _cameraCoordinator.ActiveHandleForSession(sessionToken);
                    if (handle is null)
                    {
                        break;
                    }

                    handle.RequestCancel(CameraCancelReason.SessionEnd);
                    await handle.Completion.ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 继续清理其余资源。
            }

            try
            {
                await CloseMirrorAsync(sessionToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 继续断开控制与映射。
            }

            try
            {
                if (connection is not null)
                {
                    await connection.DisconnectAsync().ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 连接释放失败不阻塞 UI 状态复位。
            }
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_sessionToken, sessionToken))
            {
                return;
            }

            _connection = null;
            _sessionToken = null;
            _phase = SessionPhase.Idle;
            _sessionSerial = null;
            _sessionTitle = null;
            _sessionWelcomeApp = null;
            _lastHeartbeatId = 0;
            _lastHeartbeatAt = default;
            _mirrorStarting = false;
            _mirrorSessionToken = null;
            _lensChangeVersion++;
            _abortReason = null;
            _sessionStatus = endMessage;
            _sessionStatusBrush = endBrush;
            _previewSession?.Pipeline.Close();
            _previewSession = null;
            WebcamPanel.Visibility = Visibility.Collapsed;
            WebcamImage.Source = null;
            ShowPhotoMessage(null, PhotoNoticeKind.Info);
            RestoreSelection();
            UpdateMirrorButton();
            UpdatePhotoButton();
            UpdateCameraButton();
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
            parts.Add(string.IsNullOrEmpty(_mirrorProfileLabel) ? "投屏中" : $"投屏中（{_mirrorProfileLabel}）");
        }
        else if (_mirrorStarting)
        {
            parts.Add("正在启动投屏");
        }

        if (_cameraCoordinator.ActiveKind == CameraOperationKind.Photo)
        {
            parts.Add("拍照中");
        }

        if (_cameraCoordinator.ActiveKind == CameraOperationKind.Webcam)
        {
            parts.Add("摄像头中");
        }

        SetHint(string.Join(" · ", parts), HintSuccess);
    }

    private void PhotoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null)
        {
            return;
        }

        var active = _cameraCoordinator.ActiveHandle;
        if (active is not null && active.Kind == CameraOperationKind.Photo)
        {
            _lensChangeVersion++;
            active.RequestCancel(CameraCancelReason.User);
            ShowPhotoMessage("正在取消拍照…", PhotoNoticeKind.Info);
            RefreshFeatureButtonsAndHint();
            return;
        }

        StartPhoto();
    }

    private void StartPhoto()
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null ||
            _sessionCts is null || _sessionToken is null)
        {
            return;
        }

        var handle = _cameraCoordinator.TryBegin(CameraOperationKind.Photo, _sessionToken, _sessionCts.Token);
        if (handle is null)
        {
            // 启动前拦截：相机互斥槽仍被占用（含上一请求取消后尚在释放资源）
            ShowPhotoMessage("已有拍照/摄像头请求正在进行或正在释放资源，请稍候…", PhotoNoticeKind.Info);
            RefreshFeatureButtonsAndHint();
            return;
        }

        ShowPhotoMessage("正在启动手机拍照页面…", PhotoNoticeKind.Info);
        RefreshFeatureButtonsAndHint();

        var adb = _adbClient;
        var serial = _sessionSerial;
        _ = RunPhotoAsync(handle, adb, serial, handle.Token);
    }

    private async Task RunPhotoAsync(
        CameraOperationHandle handle,
        AdbClient adb,
        string serial,
        CancellationToken cancellationToken)
    {
        var client = new PhotoClient(adb);
        string? endMessage = null;
        var endKind = PhotoNoticeKind.Info;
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
                progress => _ = Dispatcher.InvokeAsync(() =>
                {
                    if (IsHandleUiRelevant(handle))
                    {
                        ShowPhotoProgress(progress);
                    }
                }),
                cancellationToken).ConfigureAwait(false);

            endMessage = $"已复制到剪贴板（{dimensions}）";
            endKind = PhotoNoticeKind.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            endMessage = "已取消拍照";
            endKind = PhotoNoticeKind.Info;
        }
        catch (Exception ex)
        {
            endMessage = $"拍照失败：{ex.Message}";
            endKind = PhotoNoticeKind.Error;
        }
        finally
        {
            // CaptureAsync 内部 finally 已关闭套接字并移除本次转发；先更新本句柄 UI，再释放互斥槽。
            await SafeInvokeUiAsync(() =>
            {
                if (IsHandleUiRelevant(handle) && endMessage is not null)
                {
                    ShowPhotoMessage(endMessage, endKind);
                }
            });
            _cameraCoordinator.Complete(handle);
            await SafeInvokeUiAsync(RefreshFeatureButtonsAndHint);
        }
    }

    private bool IsHandleUiRelevant(CameraOperationHandle handle) =>
        _phase == SessionPhase.Connected &&
        ReferenceEquals(_sessionToken, handle.SessionToken) &&
        _cameraCoordinator.IsCurrent(handle);

    private async Task SafeInvokeUiAsync(Action action)
    {
        try
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                await Dispatcher.InvokeAsync(action).Task.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 窗口关闭或 Dispatcher 关闭阶段不阻塞收尾。
        }
    }

    private void RefreshFeatureButtonsAndHint()
    {
        UpdatePhotoButton();
        UpdateCameraButton();
        if (_phase == SessionPhase.Connected)
        {
            UpdateConnectedHint();
        }
    }

    private void ShowPhotoProgress(PhotoProgress progress)
    {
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

        var active = _cameraCoordinator.ActiveHandle;
        if (active is not null && active.Kind == CameraOperationKind.Photo)
        {
            PhotoButton.Content = active.CancelRequested ? "正在取消…" : "取消拍照";
            PhotoButton.IsEnabled = !active.CancelRequested;
            return;
        }

        // 摄像头占用或清理期间禁用拍照，直到资源完全释放
        PhotoButton.Content = "拍照";
        PhotoButton.IsEnabled = active is null;
    }

    private void CameraButton_Click(object sender, RoutedEventArgs e)
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null)
        {
            return;
        }

        var active = _cameraCoordinator.ActiveHandle;
        if (active is not null && active.Kind == CameraOperationKind.Webcam)
        {
            // 用户主动停止使未完成的镜头切换重启失效
            _lensChangeVersion++;
            active.RequestCancel(CameraCancelReason.User);
            ShowPhotoMessage("正在停止摄像头…", PhotoNoticeKind.Info);
            RefreshFeatureButtonsAndHint();
            return;
        }

        StartWebcam();
    }

    private async void LensCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _phase != SessionPhase.Connected)
        {
            return;
        }

        var handle = _cameraCoordinator.ActiveHandle;
        if (handle is null || handle.Kind != CameraOperationKind.Webcam)
        {
            return;
        }

        var sessionToken = handle.SessionToken;
        var version = ++_lensChangeVersion;
        handle.RequestCancel(CameraCancelReason.LensSwitch);
        ShowPhotoMessage("正在切换镜头并等待旧会话释放…", PhotoNoticeKind.Info);
        RefreshFeatureButtonsAndHint();

        try
        {
            // 等待旧句柄完整释放套接字/转发/解码器/虚拟摄像头（Completion 在槽位释放后触发）
            await handle.Completion;
        }
        catch (Exception)
        {
            // 忽略旧任务异常，下面按最新版本决定是否重启。
        }

        // 快速切换合并：已被更新的切换请求取代、会话已变或用户主动停止时不重启
        if (version != _lensChangeVersion)
        {
            return;
        }

        if (_phase != SessionPhase.Connected || !ReferenceEquals(_sessionToken, sessionToken) ||
            handle.CancelReason == CameraCancelReason.SessionEnd)
        {
            return;
        }

        StartWebcam(version);
    }

    private void StartWebcam(int? lensSwitchVersion = null)
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null ||
            _sessionCts is null || _sessionToken is null)
        {
            return;
        }

        var handle = _cameraCoordinator.TryBegin(CameraOperationKind.Webcam, _sessionToken, _sessionCts.Token);
        if (handle is null)
        {
            ShowPhotoMessage("已有拍照/摄像头请求正在进行或正在释放资源，请稍候…", PhotoNoticeKind.Info);
            RefreshFeatureButtonsAndHint();
            return;
        }

        ShowPhotoMessage("正在启动手机摄像头页面…", PhotoNoticeKind.Info);
        RefreshFeatureButtonsAndHint();

        var adb = _adbClient;
        var serial = _sessionSerial;
        var lens = LensCombo.SelectedIndex == 1 ? "front" : "back";
        var profile = SelectedWebcamProfile;
        _ = RunWebcamAsync(handle, adb, serial, lens, profile, lensSwitchVersion, handle.Token);
    }

    private async Task RunWebcamAsync(
        CameraOperationHandle handle,
        AdbClient adb,
        string serial,
        string lens,
        WebcamProfile profile,
        int? lensSwitchVersion,
        CancellationToken cancellationToken)
    {
        var client = new WebcamClient(adb);
        WebcamConnection? connection = null;
        FfmpegH264Decoder? decoder = null;
        WebcamPreviewSession? previewSession = null;
        Action<byte[], int, int>? onFrame = null;
        var endMessage = "摄像头已停止";
        var endKind = PhotoNoticeKind.Info;
        string? vcError = null;
        try
        {
            void onProgress(WebcamProgress progress) => _ = Dispatcher.InvokeAsync(() =>
            {
                if (IsHandleUiRelevant(handle))
                {
                    ShowWebcamProgress(progress);
                }
            });

            if (lensSwitchVersion is int expectedVersion)
            {
                var sessionToken = handle.SessionToken;
                connection = await WebcamSessionRetry.ConnectForLensSwitchAsync(
                    ct => client.ConnectAsync(serial, lens, profile, onProgress, ct),
                    shouldContinueRetry: () =>
                        !cancellationToken.IsCancellationRequested &&
                        _cameraCoordinator.IsCurrent(handle) &&
                        ReferenceEquals(_sessionToken, sessionToken) &&
                        Volatile.Read(ref _lensChangeVersion) == expectedVersion,
                    timing: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // 普通启动不经过 ERROR session 重试
                connection = await client.ConnectAsync(
                    serial, lens, profile, onProgress, cancellationToken).ConfigureAwait(false);
            }

            if (!IsHandleUiRelevant(handle))
            {
                return;
            }

            var info = connection.Info;
            var targetText = $"{info.Width}×{info.Height}@{info.Fps}";
            var previewOperation = Dispatcher.InvokeAsync(() => CreateWebcamPreview(handle, info, profile, targetText));
            previewSession = await previewOperation.Task.ConfigureAwait(false);
            if (previewSession is null || !IsHandleUiRelevant(handle))
            {
                return;
            }

            var session = previewSession;
            try
            {
                _vcWriter ??= VirtualCameraFrameWriter.Create();
                _vcWriter.Clear();
                _vcHost ??= new VirtualCameraHost();
                _vcHost.Start();
                vcError = null;
            }
            catch (Exception ex)
            {
                vcError = ex.Message;
                try { _vcHost?.Stop(); } catch (Exception) { }
            }

            decoder = new FfmpegH264Decoder(info.Width, info.Height, info.Fps);
            onFrame = (frame, width, height) => OnDecodedFrame(session, frame, width, height);
            decoder.FrameDecoded += onFrame;
            decoder.Faulted += message =>
            {
                session.Fault = message;
                handle.RequestCancel(CameraCancelReason.User);
            };

            var rateMeter = new FrameRateMeter();
            var streamWatch = Stopwatch.StartNew();
            long receivedBytes = 0;
            double lastStatsAt = 0;
            while (true)
            {
                var packet = await connection.ReadPacketAsync(cancellationToken).ConfigureAwait(false);
                if (packet is null)
                {
                    endMessage = "手机端已关闭摄像头";
                    endKind = PhotoNoticeKind.Info;
                    break;
                }

                var value = packet.Value;
                receivedBytes += value.Payload.Length;
                if (!value.IsConfig)
                {
                    Volatile.Write(ref session.RotationTurns, value.RotationTurns);
                    var elapsed = streamWatch.Elapsed.TotalSeconds;
                    var fps = rateMeter.Record(elapsed);
                    if (fps > 0 && elapsed - lastStatsAt >= 1.0)
                    {
                        var mbps = receivedBytes * 8.0 / elapsed / 1_000_000.0;
                        var turns = value.RotationTurns;
                        lastStatsAt = elapsed;
                        _ = Dispatcher.BeginInvoke(
                            DispatcherPriority.Normal,
                            () =>
                            {
                                if (IsHandleUiRelevant(handle))
                                {
                                    ShowWebcamRunningBanner(session, profile, targetText, fps, mbps, turns, vcError);
                                }
                            });
                    }
                }

                await decoder.WritePacketAsync(value.Payload, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            var fault = sessionFault(previewSession);
            if (fault is not null)
            {
                endMessage = $"摄像头错误：{fault}";
                endKind = PhotoNoticeKind.Error;
            }
            else
            {
                endMessage = "摄像头已停止";
                endKind = PhotoNoticeKind.Info;
            }
        }
        catch (Exception ex)
        {
            endMessage = $"摄像头错误：{ex.Message}";
            endKind = PhotoNoticeKind.Error;
        }
        finally
        {
            // 所有资源先全部释放（含解码器与本次转发），之后才 Complete 释放互斥槽。
            // 槽位释放前新摄像头无法启动，因此这里停止虚拟摄像头不会误伤新会话。
            if (decoder is not null)
            {
                if (onFrame is not null)
                {
                    decoder.FrameDecoded -= onFrame;
                }

                await decoder.DisposeAsync().ConfigureAwait(false);
            }

            if (connection is not null)
            {
                await connection.StopAsync().ConfigureAwait(false);
            }

            try
            {
                _vcWriter?.Clear();
                _vcHost?.Stop();
            }
            catch (Exception)
            {
                // 虚拟摄像头释放失败不阻塞主流程。
            }

            previewSession?.Pipeline.Close();
            await SafeInvokeUiAsync(() =>
            {
                if (ReferenceEquals(_previewSession, previewSession))
                {
                    _previewSession = null;
                    WebcamPanel.Visibility = Visibility.Collapsed;
                    WebcamImage.Source = null;
                }

                if (IsHandleUiRelevant(handle))
                {
                    ShowPhotoMessage(endMessage, endKind);
                }
            });

            _cameraCoordinator.Complete(handle);
            await SafeInvokeUiAsync(RefreshFeatureButtonsAndHint);
        }

        static string? sessionFault(WebcamPreviewSession? session) => session?.Fault;
    }

    private void ShowWebcamProgress(WebcamProgress progress)
    {
        var text = progress switch
        {
            WebcamProgress.Starting => "正在启动手机摄像头页面…",
            WebcamProgress.WaitingForReady => "正在连接摄像头通道…",
            WebcamProgress.WaitingForStart => "请在手机上点按开启摄像头…",
            WebcamProgress.Streaming => "已收到视频规格，正在等待首帧…",
            _ => "摄像头启动中…",
        };
        ShowPhotoMessage(text, PhotoNoticeKind.Info);
    }

    private WebcamPreviewSession? CreateWebcamPreview(
        CameraOperationHandle handle,
        WebcamInfo info,
        WebcamProfile profile,
        string targetText)
    {
        if (!IsHandleUiRelevant(handle))
        {
            return null;
        }

        _previewSession?.Pipeline.Close();
        var bitmap = new WriteableBitmap(
            Nv12Canvas.Width,
            Nv12Canvas.Height,
            96,
            96,
            PixelFormats.Bgra32,
            null);
        WebcamImage.Source = bitmap;
        WebcamPanel.Visibility = Visibility.Visible;
        WebcamPreviewSession? session = null;
        var pipeline = new LatestFramePreview(_ => SchedulePreviewFrame(session!));
        session = new WebcamPreviewSession
        {
            Operation = handle,
            Pipeline = pipeline,
            Bitmap = bitmap,
            Profile = profile,
            TargetText = targetText,
        };
        _previewSession = session;
        ShowPhotoMessage(
            $"摄像头通道已建立（{profile.Label} · 采集目标 {targetText}），等待首帧…",
            PhotoNoticeKind.Info);
        return session;
    }

    /// <summary>解码线程调用：只排队一个 UI 渲染回调，不等待 UI 线程。</summary>
    private void SchedulePreviewFrame(WebcamPreviewSession session)
    {
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                session.Pipeline.Close();
                return;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Render, () => RenderPreviewFrame(session));
        }
        catch (Exception)
        {
            session.Pipeline.Close();
        }
    }

    private void RenderPreviewFrame(WebcamPreviewSession session)
    {
        if (!session.Pipeline.TryTake(out var buffer, out var info))
        {
            return;
        }

        if (!ReferenceEquals(_previewSession, session) || !IsHandleUiRelevant(session.Operation))
        {
            return;
        }

        try
        {
            session.Bitmap.WritePixels(
                new Int32Rect(0, 0, Nv12Canvas.Width, Nv12Canvas.Height),
                buffer,
                Nv12Canvas.Width * 4,
                0);
        }
        catch (Exception ex)
        {
            session.Fault = $"预览写入失败：{ex.Message}";
            session.Operation.RequestCancel(CameraCancelReason.User);
            return;
        }

        if (!session.FirstFrameShown)
        {
            session.FirstFrameShown = true;
            ShowWebcamRunningBanner(session, session.Profile, session.TargetText, 0, 0, info.RotationTurns, null);
        }
    }

    /// <summary>运行中横幅：区分采集目标、实测到帧与码率、固定虚拟输出规格。</summary>
    private void ShowWebcamRunningBanner(
        WebcamPreviewSession session,
        WebcamProfile profile,
        string targetText,
        double fps,
        double mbps,
        int rotationTurns,
        string? vcError)
    {
        if (!ReferenceEquals(_previewSession, session) || !IsHandleUiRelevant(session.Operation))
        {
            return;
        }

        var turns = ((rotationTurns % 4) + 4) % 4;
        var vcNote = _vcHost?.IsRunning == true
            ? " · 虚拟摄像头已开启"
            : string.IsNullOrEmpty(vcError) ? string.Empty : $" · 虚拟摄像头不可用（{vcError}）";
        var stats = fps > 0 ? $"实测 {fps:F1} fps / {mbps:F1} Mbps" : "实测统计中";
        ShowPhotoMessage(
            $"摄像头运行中 · {profile.Label} · 采集目标 {targetText} · {stats} · 输出 1280×720@30 · 旋转 {turns * 90}°{vcNote}",
            PhotoNoticeKind.Success);
    }

    /// <summary>ffmpeg 解码线程回调：虚拟设备立即发布，预览异步交给 UI，不在此处阻塞等待。</summary>
    private void OnDecodedFrame(WebcamPreviewSession preview, byte[] nv12, int width, int height)
    {
        if (preview.Pipeline.IsClosed || preview.Operation.IsCompleted)
        {
            return;
        }

        try
        {
            var turns = Volatile.Read(ref preview.RotationTurns);
            Nv12Canvas.Render(nv12, width, height, turns, _canvasBuffer);
            try
            {
                _vcWriter?.Publish(_canvasBuffer);
            }
            catch (Exception ex)
            {
                preview.Fault ??= ex.Message;
            }

            Nv12Canvas.ToBgra32(_canvasBuffer, preview.Pipeline.ProducerBuffer);
            preview.Pipeline.Submit(turns);
        }
        catch (Exception ex)
        {
            if (!preview.Pipeline.IsClosed && !preview.Operation.IsCompleted)
            {
                preview.Fault = $"预览处理失败：{ex.Message}";
                preview.Operation.RequestCancel(CameraCancelReason.User);
            }
        }
    }

    private void UpdateCameraButton()
    {
        if (_phase != SessionPhase.Connected)
        {
            CameraButton.Content = "摄像头";
            CameraButton.IsEnabled = false;
            LensCombo.IsEnabled = false;
            return;
        }

        var active = _cameraCoordinator.ActiveHandle;
        if (active is not null && active.Kind == CameraOperationKind.Webcam)
        {
            // 切换等待期间仍允许继续切换镜头，由版本号合并为最后一次选择
            LensCombo.IsEnabled = true;
            if (active.CancelRequested)
            {
                CameraButton.Content = active.CancelReason == CameraCancelReason.LensSwitch ? "正在切换…" : "正在停止…";
                CameraButton.IsEnabled = false;
            }
            else
            {
                CameraButton.Content = "停止摄像头";
                CameraButton.IsEnabled = true;
            }

            return;
        }

        // 拍照进行中或释放中：摄像头与镜头切换均禁用
        LensCombo.IsEnabled = active is null;
        CameraButton.Content = "摄像头";
        CameraButton.IsEnabled = active is null;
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
            _mirrorSessionToken = null;
            _mirrorProfileLabel = null;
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

    private async Task CloseMirrorAsync(object? sessionToken = null)
    {
        ScrcpyProcess? mirror = null;
        await Dispatcher.InvokeAsync(() =>
        {
            // 若指定会话，只关闭该会话创建的投屏，不误关新会话投屏
            if (sessionToken is not null && !ReferenceEquals(_mirrorSessionToken, sessionToken))
            {
                return;
            }

            mirror = _mirror;
            _mirror = null;
            _mirrorSessionToken = null;
            _mirrorStarting = false;
            _mirrorProfileLabel = null;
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
