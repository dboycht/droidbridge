using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace DroidBridge.Media;

public static class VirtualCameraSetup
{
    internal static readonly string[] PayloadFiles =
    [
        VirtualCameraRegistration.HostFileName,
        "DroidBridge.VcamSource.dll", "DroidBridge.VcamSource.deps.json",
        "DroidBridge.VcamSource.runtimeconfig.json", "DirectNCore.dll",
    ];
    private const string ManifestFile = "SHA256SUMS";
    private const FileSystemRights ModifyRights = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    public static void Run(VirtualCameraSetupAction action)
    {
        CheckPlatform();
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new UnauthorizedAccessException("请在管理员 PowerShell 中显式运行安装、修复或卸载命令。");
        }

        var directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "VcamSource"));
        var hostPath = Path.Combine(directory, VirtualCameraRegistration.HostFileName);
        if (action != VirtualCameraSetupAction.Uninstall)
        {
            CheckProtectedLocation(directory);
            CheckPayload(directory);
            CheckMachineRuntime();
        }

        using var mutex = new Mutex(false, @"Global\DroidBridge.VirtualCamera.Setup");
        try
        {
            if (!mutex.WaitOne(0))
            {
                throw new InvalidOperationException("另一个虚拟摄像头安装操作仍在运行。");
            }
        }
        catch (AbandonedMutexException)
        {
            // The registry is read and checked again below after an interrupted setup.
        }

        try
        {
            CheckDesktopClosed();
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            CheckRegistrationConflicts();
            VirtualCameraRegistration.Change(action, hostPath,
                () => VirtualCameraRegistration.Read(machine),
                (from, to) => VirtualCameraRegistration.Apply(machine, from, to));
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal static void CheckDesktopClosed()
    {
        var running = Process.GetProcessesByName("DroidBridge");
        try
        {
            if (running.Any(process => process.Id != Environment.ProcessId))
            {
                throw new InvalidOperationException("请先退出正在运行的 DroidBridge，再变更虚拟摄像头注册。");
            }
        }
        finally
        {
            foreach (var process in running) process.Dispose();
        }
    }

    internal static void CheckPlatform()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException("虚拟摄像头需要 Windows 11 x64 和 x64 DroidBridge。");
        }
    }

    internal static void CheckRegistrationConflicts()
    {
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var user32 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
        using var machine32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        if (VirtualCameraRegistration.HasClass(user))
        {
            throw new InvalidOperationException("发现当前用户的同 CLSID 或 ProgID 注册。请先确认它的来源。");
        }
        if (VirtualCameraRegistration.HasClass(machine32, checkProgId: false) ||
            VirtualCameraRegistration.HasClass(user32, checkProgId: false))
        {
            throw new InvalidOperationException("发现 32 位注册视图中的同 CLSID。请先确认它的来源。");
        }
    }

    internal static void CheckPayload(string directory)
    {
        var expected = PayloadFiles.Append(ManifestFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!expected.SetEquals(new DirectoryInfo(directory).EnumerateFileSystemInfos().Select(entry => entry.Name)))
        {
            throw new InvalidDataException("VcamSource 包含未知文件或缺少必要文件。请完整解压到新目录。");
        }

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(Path.Combine(directory, ManifestFile)))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !hashes.TryAdd(parts[1], parts[0]))
            {
                throw new InvalidDataException("虚拟摄像头校验清单格式错误。");
            }
        }
        if (hashes.Count != PayloadFiles.Length || PayloadFiles.Any(file => !hashes.ContainsKey(file)))
        {
            throw new InvalidDataException("虚拟摄像头校验清单与媒体源文件列表不匹配。");
        }

        foreach (var file in PayloadFiles)
        {
            using var stream = File.OpenRead(Path.Combine(directory, file));
            if (stream.Length == 0 ||
                !Convert.ToHexString(SHA256.HashData(stream)).Equals(hashes[file], StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"虚拟摄像头文件校验失败：{file}。");
            }
        }

        CheckX64Dll(Path.Combine(directory, VirtualCameraRegistration.HostFileName));
    }

    internal static void CheckMachineRuntime()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var install = root.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64");
        var location = install?.GetValue("InstallLocation") as string ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        var shared = Path.Combine(location, "shared", "Microsoft.NETCore.App");
        if (Directory.Exists(shared))
        {
            foreach (var path in Directory.EnumerateDirectories(shared, "9.0.*"))
            {
                var runtime = Path.Combine(path, "coreclr.dll");
                if (Version.TryParse(Path.GetFileName(path), out _) && File.Exists(runtime))
                {
                    CheckX64Dll(runtime);
                    return;
                }
            }
        }

        throw new InvalidOperationException("未找到机器级 .NET 9 x64 运行时。");
    }

    internal static void CheckX64Dll(string path)
    {
        using var host = new PEReader(File.OpenRead(path));
        if (host.PEHeaders.PEHeader?.Magic != PEMagic.PE32Plus ||
            host.PEHeaders.CoffHeader.Machine != Machine.Amd64 ||
            !host.PEHeaders.CoffHeader.Characteristics.HasFlag(Characteristics.Dll))
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} 不是 x64 DLL。");
        }
    }

    private static void CheckProtectedLocation(string directory)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrEmpty(programFiles) ||
            !directory.StartsWith(Path.TrimEndingDirectorySeparator(programFiles) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("请先将完整 ZIP 解压到 Program Files 下的独立受保护目录。");
        }

        for (var parent = new DirectoryInfo(directory); parent is not null; parent = parent.Parent)
        {
            CheckAccess(parent, parent.GetAccessControl());
            if (parent.FullName.Equals(programFiles, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        foreach (var name in PayloadFiles.Append(ManifestFile))
        {
            var file = new FileInfo(Path.Combine(directory, name));
            CheckAccess(file, file.GetAccessControl());
        }
    }

    private static void CheckAccess(FileSystemInfo entry, FileSystemSecurity acl)
    {
        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrusted(owner))
        {
            throw new InvalidOperationException($"安装路径包含链接或非受信所有者：{entry.Name}。");
        }

        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                (rule.FileSystemRights & ModifyRights) != 0 && !IsTrusted((SecurityIdentifier)rule.IdentityReference))
            {
                throw new InvalidOperationException($"安装路径允许普通账户修改：{entry.Name}。");
            }
        }
    }

    private static bool IsTrusted(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller
}
