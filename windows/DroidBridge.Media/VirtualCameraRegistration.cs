using Microsoft.Win32;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DroidBridge.Media;

public enum VirtualCameraSetupAction { Install, Repair, Uninstall }

internal sealed class VirtualCameraRegistration
{
    internal const string HostFileName = "DroidBridge.VcamSource.comhost.dll";
    private const string Activator = "DroidBridge.VcamSource.Activator";
    private const string Classes = @"SOFTWARE\Classes\";
    private const string Clsid = "{" + VirtualCameraIds.SourceClsid + "}";
    private const string ClassKey = Classes + @"CLSID\" + Clsid;
    private const string ServerKey = ClassKey + @"\InprocServer32";
    private const string ProgIdKey = Classes + Activator;

    // Match the .NET 9 COM host layout without loading the package into an administrator process.
    // The activator's registration callbacks only emit diagnostics.
    private static readonly string[] Paths = [ClassKey, ServerKey, ClassKey + @"\ProgID", ProgIdKey, ProgIdKey + @"\CLSID"];

    internal Dictionary<string, Dictionary<string, string>> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? HostPath => Keys.GetValueOrDefault(ServerKey)?.GetValueOrDefault("");

    internal static VirtualCameraRegistration ForHost(string hostPath)
    {
        var snapshot = new VirtualCameraRegistration();
        snapshot.Keys.Add(ClassKey, new(StringComparer.OrdinalIgnoreCase) { [""] = Activator });
        snapshot.Keys.Add(ServerKey, new(StringComparer.OrdinalIgnoreCase) { [""] = hostPath, ["ThreadingModel"] = "Both" });
        snapshot.Keys.Add(Paths[2], new(StringComparer.OrdinalIgnoreCase) { [""] = Activator });
        snapshot.Keys.Add(ProgIdKey, new(StringComparer.OrdinalIgnoreCase) { [""] = Activator });
        snapshot.Keys.Add(Paths[4], new(StringComparer.OrdinalIgnoreCase) { [""] = Clsid });
        return snapshot;
    }

    internal static VirtualCameraRegistration Read(RegistryKey root)
    {
        var snapshot = new VirtualCameraRegistration();
        foreach (var path in Paths)
        {
            using var key = root.OpenSubKey(path);
            if (key is null)
            {
                continue;
            }

            if (key.GetSubKeyNames().Any(name => !Paths.Contains(path + "\\" + name, StringComparer.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"COM 注册冲突：{key.Name} 包含其他子键。");
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValueKind(name) != RegistryValueKind.String || key.GetValue(name) is not string value)
                {
                    throw new InvalidOperationException($"COM 注册冲突：{key.Name} 包含其他值类型。");
                }

                values.Add(name, value);
            }

            snapshot.Keys.Add(path, values);
        }

        return snapshot;
    }

    internal static bool HasClass(RegistryKey root, bool checkProgId = true)
    {
        using var clsid = root.OpenSubKey(ClassKey);
        using var progId = checkProgId ? root.OpenSubKey(ProgIdKey) : null;
        return clsid is not null || progId is not null;
    }

    internal VirtualCameraRegistration Plan(VirtualCameraSetupAction action, string hostPath)
    {
        var expected = ForHost(hostPath);
        ValidateOwnership(expected);
        var samePath = string.Equals(HostPath, hostPath, StringComparison.OrdinalIgnoreCase);

        return action switch
        {
            VirtualCameraSetupAction.Install when Keys.Count == 0 || samePath => expected,
            VirtualCameraSetupAction.Install => throw new InvalidOperationException("已有其他目录或不完整的 DroidBridge 注册。请使用修复入口。"),
            VirtualCameraSetupAction.Repair => expected,
            VirtualCameraSetupAction.Uninstall when Keys.Count == 0 || samePath => new(),
            VirtualCameraSetupAction.Uninstall => throw new InvalidOperationException("当前注册属于其他路径。请从已注册的包卸载，或从新位置修复后卸载。"),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
    }

    private void ValidateOwnership(VirtualCameraRegistration expected)
    {
        foreach (var (path, values) in Keys)
        {
            if (!expected.Keys.TryGetValue(path, out var knownValues))
            {
                throw new InvalidOperationException("COM 注册冲突：出现未知项。");
            }

            foreach (var (name, value) in values)
            {
                var recognized = path == ServerKey && name == ""
                    ? Path.IsPathFullyQualified(value) && string.Equals(Path.GetFileName(value), HostFileName, StringComparison.OrdinalIgnoreCase)
                    : knownValues.TryGetValue(name, out var known) && string.Equals(value, known, StringComparison.OrdinalIgnoreCase);
                if (!recognized)
                {
                    throw new InvalidOperationException("COM 注册冲突：CLSID 或 ProgID 包含无法识别的值。");
                }
            }
        }
    }

    internal static void Change(VirtualCameraSetupAction action, string hostPath,
        Func<VirtualCameraRegistration> read, Action<VirtualCameraRegistration, VirtualCameraRegistration> apply)
    {
        var before = read();
        var after = before.Plan(action, hostPath);
        try
        {
            apply(before, after);
            if (!read().Matches(after))
            {
                throw new InvalidOperationException("注册写入后的核对失败。");
            }
        }
        catch (Exception ex)
        {
            try
            {
                var current = read();
                if (!current.IsIntermediate(before, after))
                {
                    throw new InvalidOperationException("检测到其他注册写入，已停止自动回滚。");
                }
                apply(current, before);
                if (!read().Matches(before))
                {
                    throw new InvalidOperationException("回滚后的注册与原状态不一致。");
                }
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException("注册变更和回滚均失败。请保留原媒体源目录。", ex, rollbackError);
            }

            throw new InvalidOperationException($"注册变更失败，原注册键值已恢复。{ex.Message}", ex);
        }
    }

    internal bool Matches(VirtualCameraRegistration other) =>
        Keys.Count == other.Keys.Count && Keys.All(entry =>
            other.Keys.TryGetValue(entry.Key, out var values) && entry.Value.Count == values.Count &&
            entry.Value.All(value => values.TryGetValue(value.Key, out var actual) &&
                string.Equals(value.Value, actual, StringComparison.OrdinalIgnoreCase)));

    private bool IsIntermediate(VirtualCameraRegistration before, VirtualCameraRegistration after)
    {
        foreach (var (path, values) in Keys)
        {
            var previous = before.Keys.GetValueOrDefault(path);
            var desired = after.Keys.GetValueOrDefault(path);
            if (previous is null && desired is null || values.Any(entry =>
                !string.Equals(entry.Value, previous?.GetValueOrDefault(entry.Key), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(entry.Value, desired?.GetValueOrDefault(entry.Key), StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    internal static void Apply(RegistryKey root, VirtualCameraRegistration current, VirtualCameraRegistration target)
    {
        var deletes = Paths.Reverse().Where(path => current.Keys.ContainsKey(path) && !target.Keys.ContainsKey(path)).ToArray();
        if (deletes.Length > 0)
        {
            using var identity = WindowsIdentity.GetCurrent();
            foreach (var path in deletes)
            {
                using var key = root.OpenSubKey(path) ?? throw new InvalidOperationException("注册在变更期间已被修改。");
                var security = key.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                if (security.AreAccessRulesProtected || !Equals(security.GetOwner(typeof(SecurityIdentifier)), identity.Owner) ||
                    security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Count > 0)
                {
                    throw new InvalidOperationException("注册使用自定义访问权限或所有者，已拒绝自动删除。");
                }
            }
        }

        foreach (var path in deletes)
        {
            root.DeleteSubKey(path);
        }

        foreach (var path in Paths)
        {
            if (!target.Keys.TryGetValue(path, out var values))
            {
                continue;
            }

            var oldValues = current.Keys.GetValueOrDefault(path);
            var remove = oldValues?.Keys.Except(values.Keys, StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
            var write = values.Where(entry => oldValues?.GetValueOrDefault(entry.Key) != entry.Value).ToArray();
            if (oldValues is not null && remove.Length == 0 && write.Length == 0)
            {
                continue;
            }

            using var key = root.CreateSubKey(path);
            foreach (var name in remove)
            {
                key.DeleteValue(name);
            }
            foreach (var (name, value) in write)
            {
                key.SetValue(name, value, RegistryValueKind.String);
            }
        }
    }
}
