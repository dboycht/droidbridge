using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using DirectN;
using Microsoft.Win32;

namespace DroidBridge.Media;

/// <summary>虚拟摄像头源 COM 类 CLSID（与 DroidBridge.VcamSource/Shared.cs 一致）。</summary>
public static class VirtualCameraIds
{
    public const string SourceClsid = "d5b7b8f3-4b0e-4e2f-9c1a-7d3a6f5c2e11";
    public const string FriendlyName = "DroidBridge";
}

/// <summary>把 1280×720 NV12 最新帧写入跨进程共享文件（序列锁），供虚拟摄像头媒体源读取。</summary>
public sealed class VirtualCameraFrameWriter : IDisposable
{
    public const int HeaderBytes = 64;
    public static readonly string FrameFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DroidBridge", "vcam-frame.bin");

    private readonly FileStream _stream;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte[] _black = new byte[Nv12Canvas.FrameBytes];
    private long _sequence;
    private int _disposed;

    private VirtualCameraFrameWriter(bool smokeTest)
    {
        var directory = Path.GetDirectoryName(FrameFilePath)!;
        Directory.CreateDirectory(directory);
        if (smokeTest && ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
            new FileInfo(FrameFilePath).LinkTarget is not null))
        {
            throw new InvalidOperationException("共享帧路径指向重解析点。");
        }

        _stream = new FileStream(FrameFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            smokeTest ? FileShare.Read : FileShare.ReadWrite);
        try
        {
            var total = HeaderBytes + Nv12Canvas.FrameBytes;
            if (_stream.Length < total)
            {
                _stream.SetLength(total);
            }

            _map = MemoryMappedFile.CreateFromFile(_stream, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            _view = _map.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
            _view.Write(16, 0L);
            _view.Write(0, (byte)'D');
            _view.Write(1, (byte)'C');
            _view.Write(2, (byte)'V');
            _view.Write(3, (byte)'1');
            _view.Write(4, Nv12Canvas.Width);
            _view.Write(8, Nv12Canvas.Height);
            _view.Write(12, Nv12Canvas.Width);
            Array.Fill(_black, (byte)16, 0, Nv12Canvas.Width * Nv12Canvas.Height);
            Array.Fill(_black, (byte)128, Nv12Canvas.Width * Nv12Canvas.Height, Nv12Canvas.Height * Nv12Canvas.Width / 2);
            if (!smokeTest)
            {
                EnsureReaderAccess(directory);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static VirtualCameraFrameWriter Create() => new(smokeTest: false);

    internal static VirtualCameraFrameWriter CreateForSmokeTest() => new(smokeTest: true);

    public void Publish(byte[] canvas)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (canvas.Length < Nv12Canvas.FrameBytes)
        {
            throw new ArgumentException("画幅缓冲区过小。", nameof(canvas));
        }

        var seq = _sequence + 1;
        _view.Write(16, seq);
        _view.WriteArray(HeaderBytes, canvas, 0, Nv12Canvas.FrameBytes);
        _view.Write(16, seq + 1);
        _sequence = seq + 1;
    }

    public void Clear()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var seq = _sequence + 1;
        _view.Write(16, seq);
        _view.WriteArray(HeaderBytes, _black, 0, Nv12Canvas.FrameBytes);
        _view.Write(16, seq + 1);
        _sequence = seq + 1;
    }

    private static void EnsureReaderAccess(string directory)
    {
        try
        {
            // 让 Frame Server 等本地服务进程可读共享帧（LocalService / LocalSystem / Everyone 只读）。
            var psi = new ProcessStartInfo
            {
                FileName = "icacls.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(directory);
            psi.ArgumentList.Add("/grant");
            psi.ArgumentList.Add("*S-1-5-19:(OI)(CI)RX");
            psi.ArgumentList.Add("*S-1-5-18:(OI)(CI)F");
            psi.ArgumentList.Add("*S-1-1-0:(OI)(CI)RX");
            using var process = Process.Start(psi);
            process?.WaitForExit(3000);
        }
        catch (Exception)
        {
            // 权限收紧环境下共享文件可能不可读，虚拟摄像头会退回黑帧。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _view.Dispose(); } catch (Exception) { }
        try { _map.Dispose(); } catch (Exception) { }
        try { _stream.Dispose(); } catch (Exception) { }
    }
}

public sealed class VirtualCameraActivationException : InvalidOperationException
{
    internal VirtualCameraActivationException(string stage, string hint, Exception cause)
        : base($"{stage} 失败（0x{cause.HResult:X8}）。{hint} {cause.Message}", cause)
    {
        Stage = stage;
    }

    public string Stage { get; }
}

/// <summary>通过 MFCreateVirtualCamera 注册/启动本会话的 Media Foundation 虚拟摄像头。</summary>
public sealed class VirtualCameraHost : IDisposable
{
    private const string SourceAssembly = "DroidBridge.VcamSource";
    private IMFVirtualCamera? _camera;
    private volatile string? _deviceLink;

    public bool IsRunning => _camera is not null;
    internal string? DeviceLink => _deviceLink;

    public bool? CheckSystemEnumeration()
    {
        var link = _deviceLink;
        if (string.IsNullOrEmpty(link))
        {
            return null;
        }

        var found = CheckSystemEnumeration(link);
        return string.Equals(link, _deviceLink, StringComparison.OrdinalIgnoreCase) ? found : null;
    }

    internal static bool CheckSystemEnumeration(string link)
    {
        MFFunctions.MFStartup();
        try
        {
            using var attributes = MFFunctions.MFCreateAttributes(1);
            attributes.Object.SetGUID(MFConstants.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE,
                MFConstants.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID).ThrowOnError();
            var found = false;
            foreach (var device in attributes.EnumDeviceSources())
            {
                using (device)
                {
                    var candidate = device.Object.GetString(MFConstants.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, string.Empty);
                    found |= string.Equals(link, candidate, StringComparison.OrdinalIgnoreCase);
                }
            }

            return found;
        }
        finally
        {
            MFFunctions.MFShutdown();
        }
    }

    public static void CheckSourceRegistration()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            throw new PlatformNotSupportedException("虚拟摄像头需要 Windows 11（内部版本 22000 或更高）。");
        }

        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var server = machine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{{{VirtualCameraIds.SourceClsid}}}\InprocServer32");
        if (server?.GetValue(null) is not string path || string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("未找到虚拟摄像头的 64 位 COM 注册。请按 README 注册 VcamSource。");
        }

        path = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("COM 注册指向的媒体源文件已移动或无法访问。请从固定目录重新注册 VcamSource。");
        }

        var directory = Path.GetDirectoryName(path)!;
        foreach (var file in new[] { SourceAssembly + ".dll", SourceAssembly + ".deps.json",
                     SourceAssembly + ".runtimeconfig.json", "DirectNCore.dll" })
        {
            if (!File.Exists(Path.Combine(directory, file)))
            {
                throw new FileNotFoundException($"已注册的媒体源目录缺少或无法读取 {file}。请完整解压 VcamSource 后重新注册。");
            }
        }
    }

    public void Start() => Start(VirtualCameraIds.FriendlyName);

    internal void Start(string friendlyName)
    {
        if (_camera is not null)
        {
            return;
        }

        CheckSourceRegistration();
        IMFVirtualCamera camera;
        try
        {
            Functions.MFCreateVirtualCamera(
                0,
                0,
                0,
                friendlyName,
                "{" + VirtualCameraIds.SourceClsid + "}",
                null,
                0,
                out camera).ThrowOnError();
        }
        catch (Exception ex)
        {
            var hint = ex.HResult == unchecked((int)0x80070005) ? "请检查 Windows 相机隐私设置。" : string.Empty;
            throw new VirtualCameraActivationException("MFCreateVirtualCamera", hint, ex);
        }

        try
        {
            camera.Start(null).ThrowOnError();
        }
        catch (Exception ex)
        {
            try { camera.Shutdown(); } catch (Exception) { }
            throw new VirtualCameraActivationException("IMFVirtualCamera.Start", string.Empty, ex);
        }

        _camera = camera;
        try
        {
            _deviceLink = camera.GetString(MFConstants.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, string.Empty);
        }
        catch (Exception)
        {
            // The session can still stream if its enumeration identity is unavailable.
        }
    }

    public void Stop()
    {
        try { StopAndCheck(); } catch (Exception) { }
    }

    internal void StopAndCheck()
    {
        var camera = _camera;
        if (camera is null)
        {
            return;
        }

        _camera = null;
        _deviceLink = null;
        try
        {
            var stopHr = camera.Stop();
            // 消费端先关闭时，会话虚拟摄像头已随 Media Foundation 关闭，Stop 返回 MF_E_SHUTDOWN。
            if (stopHr.Value != unchecked((int)0xC00D3E85))
            {
                stopHr.ThrowOnError();
            }
        }
        finally
        {
            camera.Shutdown().ThrowOnError();
        }
    }

    public void Dispose() => Stop();
}
