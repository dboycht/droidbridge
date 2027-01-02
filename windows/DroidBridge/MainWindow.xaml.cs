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
using PhotoNoticeKind = DroidBridge.Core.FeatureNoticePhase;

namespace DroidBridge.App;

public partial class MainWindow : Window
{
    private enum SessionPhase
    {
        Idle,
        Connecting,
        Connected,
    }

    private static readonly Brush HintNormal = HexBrush("#44556A");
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
    private bool _mirrorClosing;
    private bool _updatingFeatureUi;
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

        public string? LastShownVirtualOutputError { get; set; }

        public volatile VirtualCameraFrameWriter? VirtualOutput;

        public int RotationTurns;

        public volatile string? VirtualOutputError;
        public volatile string? ShareableVirtualFailure;

        public string? Fault;
    }

    private MirrorProfile SelectedMirrorProfile =>
        MirrorProfileCombo.SelectedItem as MirrorProfile ?? MirrorProfile.Default;

    private WebcamProfile SelectedWebcamProfile =>
        WebcamProfileCombo.SelectedItem as WebcamProfile ?? WebcamProfile.Default;

    public MainWindow()
    {
        InitializeComponent();

        // 以逻辑像素约束初始大小，保留任务栏和窗口边框空间。
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        DeviceList.ItemsSource = _devices;
        RefreshFeatureUi();
        MirrorProfileCombo.ItemsSource = MirrorProfile.All;
        MirrorProfileCombo.SelectedItem = MirrorProfile.Default;
        WebcamProfileCombo.ItemsSource = WebcamProfile.All;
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

    private async void MirrorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_phase != SessionPhase.Connected || _adbClient is null || _sessionSerial is null || _sessionToken is null)
        {
            return;
        }

        if (_mirrorClosing || _mirrorStarting)
        {
            return;
        }

        if (_mirror is not null)
        {
            var activeSessionToken = _sessionToken;
            _mirrorClosing = true;
            UpdateMirrorButton();
            UpdateConnectedHint();
            try
            {
                await CloseMirrorAsync(activeSessionToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _mirrorError = $"关闭投屏异常：{ex.Message}";
                    RefreshErrorBanner();
                });
            }
            finally
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _mirrorClosing = false;
                    UpdateMirrorButton();
                    RefreshFeatureUi();
                    if (_phase == SessionPhase.Connected)
                    {
                        UpdateConnectedHint();
                    }
                });
            }

            return;
        }

        var scrcpyPath = ScrcpyLocator.Locate(baseDirectory: AppContext.BaseDirectory);
        if (scrcpyPath is null)
        {
            _mirrorError = "未找到 scrcpy.exe。请使用官方 scrcpy 5.2 发行包，将 scrcpy.exe 放到本程序目录或设置环境变量 DROIDBRIDGE_SCRCPY。";
            RefreshErrorBanner();
            UpdateMirrorButton();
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
            var mirror = ScrcpyLauncher.Start(
                scrcpyPath, _adbClient.AdbPath, _sessionSerial, profile, MirrorSmoothPlayback.IsChecked == true);
            _mirrorStarting = false;
            _mirror = mirror;
            _mirrorSessionToken = sessionToken;
            _mirrorProfileLabel = profile.Label;
            _ = ReadMirrorDisplaySizeAsync(mirror, _adbClient, _sessionSerial, _sessionCts?.Token ?? default);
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

    private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        RefreshFeatureUi();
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
        RefreshFeatureUi();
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
        _mirrorClosing = false;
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
            _mirrorClosing = false;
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
            RefreshFeatureUi();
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

        SetHint($"已连接 {_sessionTitle}，可以开始使用。", HintNormal);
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
            ShowPhotoMessage("正在取消拍照并释放相机资源…", PhotoNoticeKind.Cancelled);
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

        ShowPhotoMessage("正在启动手机拍照页面…", PhotoNoticeKind.Preparing);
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
            endKind = PhotoNoticeKind.Cancelled;
        }
        catch (PhotoCanceledException ex)
        {
            endMessage = ex.Message;
            endKind = PhotoNoticeKind.Cancelled;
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
        RefreshFeatureUi();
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
        ShowPhotoMessage(text, PhotoNoticeKind.Preparing);
    }

    private void ShowPhotoMessage(string? message, PhotoNoticeKind kind)
    {
        if (string.IsNullOrEmpty(message))
        {
            PhotoBanner.Visibility = Visibility.Collapsed;
            PhotoBannerText.Text = string.Empty;
            return;
        }

        var palette = NoticePalette.For(kind);
        PhotoBannerText.Text = message;
        PhotoBanner.Background = HexBrush(palette.BackgroundHex);
        PhotoBanner.BorderBrush = HexBrush(palette.BorderHex);
        PhotoBannerText.Foreground = HexBrush(palette.ForegroundHex);
        ApplyBadgeStyle(NoticePhaseBadge, NoticePhaseText, palette);
        PhotoBanner.Visibility = Visibility.Visible;
    }

    private static void ApplyBadgeStyle(Border badge, TextBlock text, NoticePalette palette, string? badgeOverride = null)
    {
        badge.Background = HexBrush(palette.BadgeBackgroundHex);
        text.Foreground = HexBrush(palette.ForegroundHex);
        text.Text = badgeOverride ?? palette.BadgeText;
    }

    private void UpdatePhotoButton() => RefreshFeatureUi();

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
            ShowPhotoMessage("正在停止摄像头并释放虚拟摄像头资源…", PhotoNoticeKind.Cancelled);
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
            RefreshFeatureUi();
            return;
        }

        var sessionToken = handle.SessionToken;
        var version = ++_lensChangeVersion;
        handle.RequestCancel(CameraCancelReason.LensSwitch);
        ShowPhotoMessage("正在切换镜头并等待旧会话释放…", PhotoNoticeKind.Preparing);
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

        ShowPhotoMessage("正在启动手机摄像头页面…", PhotoNoticeKind.Preparing);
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
            var virtualOutputStage = "准备共享帧";
            try
            {
                _vcWriter ??= VirtualCameraFrameWriter.Create();
                _vcWriter.Clear();
                virtualOutputStage = "启动虚拟摄像头";
                _vcHost ??= new VirtualCameraHost();
                _vcHost.Start();
                session.VirtualOutput = _vcWriter;
            }
            catch (Exception ex)
            {
                var stage = ex is VirtualCameraActivationException activation ? activation.Stage : virtualOutputStage;
                session.ShareableVirtualFailure = $"{stage} 失败（HRESULT 0x{ex.GetBaseException().HResult:X8}）";
                session.VirtualOutputError = $"{virtualOutputStage}失败：{ex.Message}";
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
                    endMessage = "已停止：手机端已关闭摄像头";
                    endKind = PhotoNoticeKind.Cancelled;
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
                                    ShowWebcamRunningBanner(session, fps, mbps, turns);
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
                endMessage = $"摄像头失败：{fault}";
                endKind = PhotoNoticeKind.Error;
            }
            else
            {
                endMessage = handle.CancelReason == CameraCancelReason.LensSwitch ? "旧镜头会话已停止" : "已取消并停止摄像头";
                endKind = PhotoNoticeKind.Cancelled;
            }
        }
        catch (Exception ex)
        {
            endMessage = $"摄像头失败：{ex.Message}";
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

            try { _vcWriter?.Clear(); } catch (Exception) { }
            _vcHost?.Stop();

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
        ShowPhotoMessage(text, PhotoNoticeKind.Preparing);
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
            PhotoNoticeKind.Preparing);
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

        if (!session.FirstFrameShown || session.LastShownVirtualOutputError != session.VirtualOutputError)
        {
            session.FirstFrameShown = true;
            ShowWebcamRunningBanner(session, 0, 0, info.RotationTurns);
        }
    }

    /// <summary>运行中横幅：区分采集目标、实测到帧与码率、固定虚拟输出规格。</summary>
    private void ShowWebcamRunningBanner(
        WebcamPreviewSession session,
        double fps,
        double mbps,
        int rotationTurns)
    {
        if (!session.FirstFrameShown || !ReferenceEquals(_previewSession, session) || !IsHandleUiRelevant(session.Operation))
        {
            return;
        }

        var turns = ((rotationTurns % 4) + 4) % 4;
        var error = session.VirtualOutputError;
        session.LastShownVirtualOutputError = error;
        var vcNote = error is null
            ? "虚拟摄像头已启动 · 输出 1280×720@30"
            : $"虚拟摄像头不可用（{error}）";
        var stats = fps > 0 ? $"实测 {fps:F1} fps / {mbps:F1} Mbps" : "实测统计中";
        ShowPhotoMessage(
            $"本地预览中 · {session.Profile.Label} · 采集目标 {session.TargetText} · {stats} · 旋转 {turns * 90}° · {vcNote}",
            error is null ? PhotoNoticeKind.Running : PhotoNoticeKind.Error);
        RefreshFeatureUi();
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
            if (preview.VirtualOutput is { } output)
            {
                try
                {
                    output.Publish(_canvasBuffer);
                    preview.ShareableVirtualFailure = null;
                    preview.VirtualOutputError = null;
                }
                catch (Exception ex)
                {
                    preview.ShareableVirtualFailure ??= $"写入共享帧失败（HRESULT 0x{ex.GetBaseException().HResult:X8}）";
                    preview.VirtualOutputError ??= $"写入共享帧失败：{ex.Message}";
                }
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

    private void VirtualCameraTools_Click(object sender, RoutedEventArgs e)
    {
        var tools = new VirtualCameraToolsWindow(() =>
        {
            var session = _previewSession;
            if (session is null || !IsHandleUiRelevant(session.Operation) || session.Operation.CancelRequested)
            {
                return new(null, false, null, null);
            }

            return new(session, session.FirstFrameShown, session.VirtualOutput is not null ? _vcHost : null,
                session.ShareableVirtualFailure);
        }) { Owner = this };
        tools.ShowDialog();
    }

    private void UpdateCameraButton() => RefreshFeatureUi();

    private void UpdateMirrorButton() => RefreshFeatureUi();

    private void RefreshFeatureUi()
    {
        if (_updatingFeatureUi)
        {
            return;
        }

        _updatingFeatureUi = true;
        try
        {
            var active = _cameraCoordinator.ActiveHandle;
            var photoActive = active?.Kind == CameraOperationKind.Photo;
            var webcamActive = active?.Kind == CameraOperationKind.Webcam;
            var selected = SelectedDevice();
            var mirrorState = _mirrorClosing
                ? MirrorRunState.Closing
                : _mirrorStarting ? MirrorRunState.Starting : _mirror is not null ? MirrorRunState.Running : MirrorRunState.Off;

            var gate = FeatureGate.Evaluate(new FeatureGateInput(
                _phase switch
                {
                    SessionPhase.Connected => FeatureConnectionPhase.Connected,
                    SessionPhase.Connecting => FeatureConnectionPhase.Connecting,
                    _ => FeatureConnectionPhase.Idle,
                },
                selected is not null,
                selected?.IsAuthorized == true || _devices.Any(d => d.IsAuthorized),
                photoActive,
                photoActive && active!.CancelRequested,
                webcamActive,
                webcamActive && active!.CancelRequested,
                webcamActive && active!.CancelReason == CameraCancelReason.LensSwitch,
                mirrorState));

            ApplyButtonState(MirrorButton, gate.Mirror);
            ApplyButtonState(PhotoButton, gate.Photo);
            ApplyButtonState(CameraButton, gate.Camera);
            LensCombo.IsEnabled = gate.Lens.Enabled;
            LensCombo.ToolTip = gate.Lens.ToolTip;

            if (gate.MutualExclusionBannerText is { Length: > 0 } mutexText)
            {
                FeatureReasonText.Text = mutexText;
                FeatureReasonBanner.Visibility = Visibility.Visible;
            }
            else
            {
                FeatureReasonBanner.Visibility = Visibility.Collapsed;
                FeatureReasonText.Text = string.Empty;
            }

            MirrorProfileCombo.IsEnabled = mirrorState == MirrorRunState.Off;
            MirrorSmoothPlayback.IsEnabled = mirrorState == MirrorRunState.Off;
            WebcamProfileCombo.IsEnabled = !webcamActive;
            MirrorProfileCombo.ToolTip = FeatureGate.MirrorOptionSummary(SelectedMirrorProfile);
            WebcamProfileCombo.ToolTip = FeatureGate.WebcamOptionSummary(SelectedWebcamProfile) + " · 虚拟输出固定 1280×720@30";

            // 卡片阶段徽章与状态摘要
            if (mirrorState == MirrorRunState.Running)
            {
                SetCardBadge(MirrorPhaseBadge, MirrorPhaseText, FeatureNoticePhase.Running, "运行中");
                MirrorCardStatus.Text = $"{_mirrorProfileLabel} · 可同时使用相机功能";
            }
            else if (mirrorState is MirrorRunState.Starting or MirrorRunState.Closing)
            {
                SetCardBadge(MirrorPhaseBadge, MirrorPhaseText, FeatureNoticePhase.Preparing, mirrorState == MirrorRunState.Starting ? "准备" : "关闭中");
                MirrorCardStatus.Text = mirrorState == MirrorRunState.Starting ? "正在启动 scrcpy 投屏窗口…" : "正在关闭投屏窗口并清理…";
            }
            else if (!string.IsNullOrEmpty(_mirrorError))
            {
                SetCardBadge(MirrorPhaseBadge, MirrorPhaseText, FeatureNoticePhase.Error, "失败");
                MirrorCardStatus.Text = "投屏未开启，请查看左侧提示";
            }
            else
            {
                SetCardBadge(MirrorPhaseBadge, MirrorPhaseText, FeatureNoticePhase.Info, "未开启");
                MirrorCardStatus.Text = "在独立窗口中控制手机";
            }

            if (photoActive)
            {
                var cancelling = active!.CancelRequested;
                SetCardBadge(PhotoPhaseBadge, PhotoPhaseText, cancelling ? FeatureNoticePhase.Cancelled : FeatureNoticePhase.Preparing, cancelling ? "取消中" : "进行中");
                PhotoCardStatus.Text = cancelling ? "正在取消并释放照片通道…" : "请在手机上按快门";
            }
            else
            {
                SetCardBadge(PhotoPhaseBadge, PhotoPhaseText, FeatureNoticePhase.Info, "空闲");
                PhotoCardStatus.Text = webcamActive ? "请先停止摄像头" : "将原图复制到 Windows 剪贴板";
            }

            if (webcamActive)
            {
                if (active!.CancelRequested)
                {
                    var switching = active.CancelReason == CameraCancelReason.LensSwitch;
                    SetCardBadge(CameraPhaseBadge, CameraPhaseText, switching ? FeatureNoticePhase.Preparing : FeatureNoticePhase.Cancelled, switching ? "切换中" : "停止中");
                    CameraCardStatus.Text = switching ? "正在等待旧镜头释放并准备新镜头…" : "正在停止解码与虚拟摄像头…";
                }
                else if (_previewSession?.FirstFrameShown == true)
                {
                    var virtualOutputFailed = _previewSession.VirtualOutputError is not null;
                    SetCardBadge(CameraPhaseBadge, CameraPhaseText,
                        virtualOutputFailed ? FeatureNoticePhase.Error : FeatureNoticePhase.Running,
                        virtualOutputFailed ? "仅预览" : "运行中");
                    var lensLabel = LensCombo.SelectedIndex == 1 ? "前置镜头" : "后置镜头";
                    var output = virtualOutputFailed ? "虚拟摄像头不可用" : "虚拟摄像头已启动";
                    CameraCardStatus.Text = $"{lensLabel} · {_previewSession.Profile.Label} 档位 · {output}";
                }
                else
                {
                    SetCardBadge(CameraPhaseBadge, CameraPhaseText, FeatureNoticePhase.Preparing, "准备");
                    CameraCardStatus.Text = "摄像头通道建立中或等待手机开启…";
                }
            }
            else
            {
                SetCardBadge(CameraPhaseBadge, CameraPhaseText, FeatureNoticePhase.Info, "未开启");
                CameraCardStatus.Text = photoActive ? "请先完成或取消拍照" : "将手机用作电脑摄像头";
            }

            var running = new List<string>();
            if (mirrorState == MirrorRunState.Running)
            {
                running.Add("投屏");
            }
            if (webcamActive)
            {
                running.Add("摄像头");
            }
            if (photoActive)
            {
                running.Add("拍照");
            }

            ActiveFeaturesText.Text = running.Count > 0
                ? string.Join(" + ", running)
                : "待机";
        }
        finally
        {
            _updatingFeatureUi = false;
        }
    }

    private static void ApplyButtonState(Button button, FeatureButtonState state)
    {
        button.Content = state.Content;
        button.IsEnabled = state.Enabled;
        button.ToolTip = state.ToolTip;
        ToolTipService.SetShowOnDisabled(button, true);
    }

    private static void SetCardBadge(Border badge, TextBlock text, FeatureNoticePhase phase, string label)
    {
        badge.Visibility = phase == FeatureNoticePhase.Info ? Visibility.Collapsed : Visibility.Visible;
        ApplyBadgeStyle(badge, text, NoticePalette.For(phase), label);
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
            _mirrorClosing = false;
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
                UpdateEmptyState();
                UpdateFooter();
                CheckActiveDevice();
                UpdateHandshakeState();
                return;
            }

            SetAdbError(null);
            // 避免自动刷新打断用户在下拉框中选择设备。
            if (DeviceList.IsDropDownOpen && !showBusy && _phase == SessionPhase.Idle)
            {
                return;
            }
            ReplaceDevices(devices);
            UpdateEmptyState();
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

        DeviceList.Visibility = _devices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_phase == SessionPhase.Idle)
        {
            UpdateSessionStatusCard();
        }

        RefreshFeatureUi();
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
            "完成后点击「刷新」。";
        EmptyTitle.Visibility = Visibility.Visible;

        FooterAdbText.Text = "未找到 adb.exe（已检查 ANDROID_HOME / ANDROID_SDK_ROOT / PATH / LOCALAPPDATA）";
        FooterAdbText.ToolTip = FooterAdbText.Text;
        FooterRefreshText.Text = $"上次刷新 {DateTime.Now:HH:mm:ss}";
        CheckActiveDevice();
        UpdateHandshakeState();
    }

    private void UpdateEmptyState()
    {
        var isEmpty = _devices.Count == 0;
        EmptyTitle.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;

        if (_adbError is not null)
        {
            EmptyTitle.Text = "无法读取设备列表";
            EmptyBody.Text = "请检查 ADB 运行环境后点击「刷新」。";
        }
        else if (isEmpty)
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
            SetButton("连接设备", false);
            SetHint("未找到 ADB 工具", HintNormal);
            return;
        }

        if (_adbError is not null)
        {
            SetButton("连接设备", false);
            SetHint("未能读取 USB 设备，请查看左侧错误信息。", HintError);
            return;
        }

        var selected = SelectedDevice();
        if (selected is null || !selected.IsAuthorized)
        {
            SetButton("连接设备", false);
            var baseHint = selected is null && _devices.Count > 0
                ? "请选择一个已授权设备"
                : "请连接手机并允许 USB 调试。";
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

        SetButton("连接设备", true);
        if (_sessionStatus is not null)
        {
            SetHint(_sessionStatus, _sessionStatusBrush);
        }
        else
        {
            SetHint($"已选择 {selected.Title}，点击「连接设备」开始使用。", HintNormal);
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
        RefreshButton.Content = refreshing ? "刷新中" : "刷新";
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
        HandshakeHint.ToolTip = _phase == SessionPhase.Connected ? null : text;
        UpdateSessionStatusCard(brush);
    }

    private void UpdateSessionStatusCard(Brush? brush = null)
    {
        if (SessionPhaseTitle is null)
        {
            return;
        }

        DeviceList.IsEnabled = _phase == SessionPhase.Idle;
        brush ??= ReferenceEquals(_sessionStatusBrush, HintError) ? HintError : HintNormal;
        if (_phase == SessionPhase.Connected)
        {
            SessionStatusDot.Fill = HintSuccess;
            SessionPhaseTitle.Text = "已连接";
            SessionDeviceText.Text = $"当前设备：{_sessionTitle} · 手机应用 v{_sessionWelcomeApp}";
            SessionHeartbeatText.Text = _lastHeartbeatId > 0 ? $"心跳 #{_lastHeartbeatId} · {_lastHeartbeatAt:HH:mm:ss}" : "等待首次心跳";
            HandshakeButton.Style = (Style)FindResource("SecondaryButtonStyle");
        }
        else if (_phase == SessionPhase.Connecting)
        {
            SessionStatusDot.Fill = HexBrush("#005FB8");
            SessionPhaseTitle.Text = "连接中";
            SessionDeviceText.Text = $"目标设备：{_sessionTitle}";
            SessionHeartbeatText.Text = "握手中";
            HandshakeButton.Style = (Style)FindResource("PrimaryButtonStyle");
        }
        else
        {
            var isError = ReferenceEquals(brush, HintError);
            SessionStatusDot.Fill = isError ? HintError : HexBrush("#94A3B8");
            SessionPhaseTitle.Text = _adbError is not null ? "检测失败" : isError ? "连接失败" : "未连接";
            var selected = SelectedDevice();
            SessionDeviceText.Text = selected is null
                ? "请用 USB 连接手机并选择已授权设备。"
                : $"已选设备：{selected.Title}（{(selected.IsAuthorized ? "已授权" : "未授权")}）";
            SessionHeartbeatText.Text = "心跳：—";
            HandshakeButton.Style = (Style)FindResource("PrimaryButtonStyle");
        }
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
