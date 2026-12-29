using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class AdbLocatorTests
{
    private static string AdbName => OperatingSystem.IsWindows() ? "adb.exe" : "adb";

    private static Dictionary<string, string?> Env(params (string Key, string? Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Explicit_path_wins_when_file_exists()
    {
        var explicitPath = Path.Combine("X:", "custom", AdbName);
        var found = AdbLocator.Locate(
            explicitPath,
            _ => null,
            candidate => candidate == explicitPath);

        Assert.Equal(Path.GetFullPath(explicitPath), found);
    }

    [Fact]
    public void Explicit_path_that_does_not_exist_returns_null_without_falling_back()
    {
        var explicitPath = Path.Combine("X:", "missing", AdbName);
        var sdk = Path.Combine("D:", "sdk");
        var expected = Path.Combine(sdk, "platform-tools", AdbName);

        var found = AdbLocator.Locate(
            explicitPath,
            name => name == "ANDROID_HOME" ? sdk : null,
            candidate => candidate == expected);

        Assert.Null(found);
    }

    [Fact]
    public void Android_home_is_preferred_over_sdk_root_and_path()
    {
        var home = Path.Combine("D:", "home-sdk");
        var root = Path.Combine("D:", "root-sdk");
        var pathDir = Path.Combine("D:", "path-bin");
        var homeAdb = Path.Combine(home, "platform-tools", AdbName);
        var rootAdb = Path.Combine(root, "platform-tools", AdbName);
        var pathAdb = Path.Combine(pathDir, AdbName);

        var found = AdbLocator.Locate(
            null,
            name => name switch
            {
                "ANDROID_HOME" => home,
                "ANDROID_SDK_ROOT" => root,
                "PATH" => pathDir,
                _ => null,
            },
            candidate => candidate == homeAdb || candidate == rootAdb || candidate == pathAdb);

        Assert.Equal(Path.GetFullPath(homeAdb), found);
    }

    [Fact]
    public void Sdk_root_is_used_when_android_home_is_absent()
    {
        var root = Path.Combine("D:", "root-sdk");
        var rootAdb = Path.Combine(root, "platform-tools", AdbName);

        var found = AdbLocator.Locate(
            null,
            name => name switch
            {
                "ANDROID_SDK_ROOT" => root,
                "PATH" => null,
                _ => null,
            },
            candidate => candidate == rootAdb);

        Assert.Equal(Path.GetFullPath(rootAdb), found);
    }

    [Fact]
    public void Path_entries_are_scanned_with_quotes_and_empty_segments()
    {
        var goodDir = Path.Combine("D:", "tools", "platform-tools");
        var goodAdb = Path.Combine(goodDir, AdbName);
        var pathValue = $"\"{Path.Combine("C:", "nope")}\"{Path.PathSeparator}{Path.PathSeparator}\"{goodDir}\"";

        var found = AdbLocator.Locate(
            null,
            name => name == "PATH" ? pathValue : null,
            candidate => candidate == goodAdb);

        Assert.Equal(Path.GetFullPath(goodAdb), found);
    }

    [Fact]
    public void Local_app_data_sdk_is_last_resort()
    {
        var localAppData = Path.Combine("C:", "Users", "someone", "AppData", "Local");
        var expected = Path.Combine(localAppData, "Android", "Sdk", "platform-tools", AdbName);

        var found = AdbLocator.Locate(
            null,
            name => name == "LOCALAPPDATA" ? localAppData : null,
            candidate => candidate == expected);

        Assert.Equal(Path.GetFullPath(expected), found);
    }

    [Fact]
    public void Returns_null_when_nothing_found()
    {
        var found = AdbLocator.Locate(null, _ => null, _ => false);
        Assert.Null(found);
    }
}
