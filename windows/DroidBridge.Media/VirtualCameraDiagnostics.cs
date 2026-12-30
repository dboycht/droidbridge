using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace DroidBridge.Media;

public static class VirtualCameraDiagnostics
{
    public static async Task<int> RunAsync(TextWriter report, bool shareable = false)
    {
        report.WriteLine($"Windows {Environment.OSVersion.Version} · OS {RuntimeInformation.OSArchitecture} · 进程 {RuntimeInformation.ProcessArchitecture}");
        var registered = ReportCheck(report, "64 位 COM 注册", shareable, () =>
        {
            VirtualCameraHost.CheckSourceRegistration();
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            var registration = VirtualCameraRegistration.Read(root);
            var path = registration.HostPath ?? throw new InvalidOperationException("注册缺少 COM 宿主路径。");
            VirtualCameraSetup.CheckX64Dll(path);
            if (!registration.Matches(VirtualCameraRegistration.ForHost(path)))
            {
                throw new InvalidOperationException("CLSID、线程模型或 ProgID 注册不完整。");
            }

            var bundled = Path.Combine(AppContext.BaseDirectory, "VcamSource", VirtualCameraRegistration.HostFileName);
            var samePackage = path.Equals(bundled, StringComparison.OrdinalIgnoreCase);
            report.WriteLine($"  当前来源：{(shareable ? samePackage ? "本包" : "其他目录" : path)}");
            if (!samePackage)
            {
                report.WriteLine("  当前注册使用其他目录。移动或升级后可从所需目录执行修复。");
            }
        });
        var conflictFree = ReportCheck(report, "当前用户与 32 位注册视图", shareable, VirtualCameraSetup.CheckRegistrationConflicts);
        var bundle = ReportCheck(report, "本包 x64 COM 宿主及 SHA-256", shareable, () =>
            VirtualCameraSetup.CheckPayload(Path.Combine(AppContext.BaseDirectory, "VcamSource")));
        var runtime = ReportCheck(report, "系统 .NET 9 x64 运行时", shareable, VirtualCameraSetup.CheckMachineRuntime);

        report.WriteLine($"Frame Server 服务：{ReadFrameServerState()}");
        report.WriteLine("媒体源格式：NV12 1280×720 @ 30 fps。实际协商结果需由 Windows 采集应用确认。");
        var framePath = VirtualCameraFrameWriter.FrameFilePath;
        if (!shareable)
        {
            report.WriteLine($"共享帧文件：{framePath}");
        }
        try
        {
            var before = ReadSequence(framePath);
            await Task.Delay(350).ConfigureAwait(false);
            var after = ReadSequence(framePath);
            report.WriteLine(before != after && before % 2 == 0 && after > 0 && after % 2 == 0
                ? "共享帧头有效，观察到写端提交新帧。"
                : "共享帧头有效。本次未观察到两个稳定序号，请在摄像头推流期间复查。");

            var rules = new FileInfo(framePath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            var reads = rules.OfType<FileSystemAccessRule>()
                .Where(rule => !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                    (rule.FileSystemRights & FileSystemRights.ReadData) != 0).ToArray();
            report.WriteLine($"Local Service 的文件读取 ACL 项：{DescribeAccess(reads, WellKnownSidType.LocalServiceSid)}。实际服务访问需结合取帧和 ETW 确认。");
            report.WriteLine($"Everyone 的文件读取 ACL 项：{DescribeAccess(reads, WellKnownSidType.WorldSid)}。");
        }
        catch (Exception ex)
        {
            report.WriteLine($"共享帧检查：{FormatFailure(ex, shareable)}");
        }

        return registered && conflictFree && bundle && runtime ? 0 : 1;
    }

    private static string DescribeAccess(FileSystemAccessRule[] rules, WellKnownSidType type) =>
        string.Join(", ", rules.Where(rule => rule.IdentityReference is SecurityIdentifier sid && sid.IsWellKnown(type))
            .Select(rule => rule.AccessControlType.ToString()).Distinct().DefaultIfEmpty("无直接匹配项"));

    private static bool ReportCheck(TextWriter report, string label, bool shareable, Action check)
    {
        try
        {
            check();
            report.WriteLine($"{label}：通过");
            return true;
        }
        catch (Exception ex)
        {
            report.WriteLine($"{label}：{FormatFailure(ex, shareable)}");
            return false;
        }
    }

    internal static string FormatFailure(Exception error, bool shareable)
    {
        if (!shareable)
        {
            return error.Message;
        }

        var cause = error.GetBaseException();
        var reason = cause switch
        {
            FileNotFoundException or DirectoryNotFoundException => "文件缺失",
            UnauthorizedAccessException => "访问被拒绝",
            InvalidDataException or BadImageFormatException => "内容或格式无效",
            PlatformNotSupportedException => "平台不支持",
            _ => "检查失败",
        };
        return $"{reason}（HRESULT 0x{cause.HResult:X8}）";
    }

    private static long ReadSequence(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> header = stackalloc byte[24];
        file.ReadExactly(header);
        return ParseSequence(header, file.Length);
    }

    internal static long ParseSequence(ReadOnlySpan<byte> header, long fileLength)
    {
        if (header.Length < 24 || fileLength < VirtualCameraFrameWriter.HeaderBytes + Nv12Canvas.FrameBytes ||
            !header[..4].SequenceEqual("DCV1"u8) || BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != Nv12Canvas.Width ||
            BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != Nv12Canvas.Height ||
            BinaryPrimitives.ReadInt32LittleEndian(header[12..]) != Nv12Canvas.Width)
        {
            throw new InvalidDataException("共享帧头不是 DCV1 1280×720 NV12，或文件长度不足。");
        }

        return BinaryPrimitives.ReadInt64LittleEndian(header[16..]);
    }

    private static string ReadFrameServerState()
    {
        var manager = OpenSCManager(null, null, 1);
        if (manager == 0) return $"查询失败（Win32 {Marshal.GetLastWin32Error()}）";
        try
        {
            var service = OpenService(manager, "FrameServer", 4);
            if (service == 0) return $"查询失败（Win32 {Marshal.GetLastWin32Error()}）";
            try
            {
                var status = new uint[7];
                return QueryServiceStatus(service, status) ? status[1] switch
                {
                    1 => "已停止",
                    2 => "正在启动",
                    3 => "正在停止",
                    4 => "运行中",
                    _ => $"状态 {status[1]}",
                } : $"查询失败（Win32 {Marshal.GetLastWin32Error()}）";
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenService(nint manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(nint service, [Out] uint[] status);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint handle);
}
