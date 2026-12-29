using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using DirectN;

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

    private VirtualCameraFrameWriter()
    {
        var directory = Path.GetDirectoryName(FrameFilePath)!;
        Directory.CreateDirectory(directory);
        _stream = new FileStream(FrameFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        var total = HeaderBytes + Nv12Canvas.FrameBytes;
        if (_stream.Length < total)
        {
            _stream.SetLength(total);
        }

        _map = MemoryMappedFile.CreateFromFile(_stream, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        _view = _map.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
        _view.Write(0, (byte)'D');
        _view.Write(1, (byte)'C');
        _view.Write(2, (byte)'V');
        _view.Write(3, (byte)'1');
        _view.Write(4, Nv12Canvas.Width);
        _view.Write(8, Nv12Canvas.Height);
        _view.Write(12, Nv12Canvas.Width);
        _view.Write(16, 0);
        Array.Fill(_black, (byte)16, 0, Nv12Canvas.Width * Nv12Canvas.Height);
        Array.Fill(_black, (byte)128, Nv12Canvas.Width * Nv12Canvas.Height, Nv12Canvas.Height * Nv12Canvas.Width / 2);
        EnsureReaderAccess(directory);
    }

    public static VirtualCameraFrameWriter Create() => new();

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

/// <summary>通过 MFCreateVirtualCamera 注册/启动本会话的 Media Foundation 虚拟摄像头。</summary>
public sealed class VirtualCameraHost : IDisposable
{
    private IMFVirtualCamera? _camera;

    public bool IsRunning => _camera is not null;

    public void Start()
    {
        if (_camera is not null)
        {
            return;
        }

        var sourceId = "{" + VirtualCameraIds.SourceClsid + "}";
        var hr = Functions.MFCreateVirtualCamera(
            0,
            0,
            0,
            VirtualCameraIds.FriendlyName,
            sourceId,
            null,
            0,
            out var camera);
        hr.ThrowOnError();
        try
        {
            camera.Start(null).ThrowOnError();
        }
        catch
        {
            try { camera.Shutdown(); } catch (Exception) { }
            throw;
        }

        _camera = camera;
    }

    public void Stop()
    {
        var camera = _camera;
        if (camera is null)
        {
            return;
        }

        _camera = null;
        try { camera.Stop(); } catch (Exception) { }
        try { camera.Shutdown(); } catch (Exception) { }
    }

    public void Dispose() => Stop();
}
