namespace DroidBridge.Core;

/// <summary>按固定优先级查找本机 adb.exe。</summary>
public static class AdbLocator
{
    private static string ExecutableName => OperatingSystem.IsWindows() ? "adb.exe" : "adb";

    /// <summary>
    /// 查找顺序：显式路径 → ANDROID_HOME → ANDROID_SDK_ROOT → PATH → %LOCALAPPDATA%\Android\Sdk。
    /// 环境变量读取与文件存在判断可注入，便于单测。
    /// </summary>
    public static string? Locate(
        string? explicitPath = null,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string, bool>? fileExists = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var candidate = Environment.ExpandEnvironmentVariables(explicitPath.Trim().Trim('"'));
            return fileExists(candidate) ? Path.GetFullPath(candidate) : null;
        }

        foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var root = getEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var candidate = Path.Combine(root.Trim().Trim('"'), "platform-tools", ExecutableName);
            if (fileExists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        var path = getEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var rawDirectory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var directory = rawDirectory.Trim().Trim('"');
                if (directory.Length == 0)
                {
                    continue;
                }

                string candidate;
                try
                {
                    candidate = Path.Combine(directory, ExecutableName);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (fileExists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        var localAppData = getEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var candidate = Path.Combine(localAppData, "Android", "Sdk", "platform-tools", ExecutableName);
            if (fileExists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }
}
