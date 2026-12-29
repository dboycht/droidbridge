namespace DroidBridge.Core;

/// <summary>查找本机 scrcpy.exe：显式路径 → DROIDBRIDGE_SCRCPY → 程序目录 → 程序目录\scrcpy → PATH。</summary>
public static class ScrcpyLocator
{
    public const string EnvironmentVariable = "DROIDBRIDGE_SCRCPY";

    private static string ExecutableName => OperatingSystem.IsWindows() ? "scrcpy.exe" : "scrcpy";

    public static string? Locate(
        string? explicitPath = null,
        string? baseDirectory = null,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string, bool>? fileExists = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return ResolveConfigured(explicitPath, fileExists);
        }

        var configured = getEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ResolveConfigured(configured, fileExists);
        }

        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            foreach (var directory in new[] { baseDirectory, Path.Combine(baseDirectory, "scrcpy") })
            {
                var candidate = Path.Combine(directory, ExecutableName);
                if (fileExists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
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

        return null;
    }

    private static string? ResolveConfigured(string configuredPath, Func<string, bool> fileExists)
    {
        var candidate = Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"'));
        return fileExists(candidate) ? Path.GetFullPath(candidate) : null;
    }
}
