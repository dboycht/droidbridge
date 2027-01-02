using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class ScrcpyTests
{
    private static string ExeName => OperatingSystem.IsWindows() ? "scrcpy.exe" : "scrcpy";

    [Fact]
    public void Build_arguments_match_protocol_mirror_v1()
    {
        var args = ScrcpyLauncher.BuildArguments("SERIAL123");
        Assert.Equal(
            [
                "--serial", "SERIAL123",
                "--no-audio",
                "--video-codec=h264",
                "--max-fps=60",
                "--video-bit-rate=12M",
                "--print-fps",
                "--verbosity=info",
                "--window-title=DroidBridge 投屏",
                "--video-buffer=0",
                "--max-size=1920",
            ],
            args);
    }

    [Fact]
    public void Native_mode_uses_unscaled_rendering_and_optional_jitter_buffer()
    {
        var args = ScrcpyLauncher.BuildArguments("SERIAL123", MirrorProfile.Native, smoothPlayback: true);
        Assert.Contains("--video-buffer=40", args);
        Assert.Contains("--render-fit=unscaled", args);
        Assert.Contains("--min-size-alignment=1", args);
        Assert.Contains("--ignore-video-encoder-constraints", args);
        Assert.Contains("--no-downsize-on-error", args);
        Assert.DoesNotContain(args, option => option.StartsWith("--max-size=", StringComparison.Ordinal));
        Assert.Contains("--max-fps=60", args);
        Assert.Contains("--video-bit-rate=24M", args);
    }

    [Fact]
    public void Start_wraps_missing_executable_in_control_exception()
    {
        var missing = Path.Combine(AppContext.BaseDirectory, "no-such-scrcpy.exe");
        var ex = Assert.Throws<ControlException>(() => ScrcpyLauncher.Start(missing, "adb.exe", "SERIAL"));
        Assert.Contains("scrcpy", ex.Message);
    }

    [Fact]
    public void Locate_prefers_explicit_path()
    {
        var explicitPath = Path.Combine("D:", "tools", ExeName);
        var envPath = Path.Combine("D:", "env", ExeName);
        var found = ScrcpyLocator.Locate(
            explicitPath,
            "D:\\app",
            name => name == ScrcpyLocator.EnvironmentVariable ? envPath : null,
            candidate => candidate == explicitPath || candidate == envPath);

        Assert.Equal(Path.GetFullPath(explicitPath), found);
    }

    [Fact]
    public void Locate_uses_environment_variable_when_set()
    {
        var envPath = Path.Combine("D:", "env", ExeName);
        var baseAdb = Path.Combine("D:\\app", ExeName);
        var found = ScrcpyLocator.Locate(
            null,
            "D:\\app",
            name => name == ScrcpyLocator.EnvironmentVariable ? envPath : name == "PATH" ? baseAdb : null,
            candidate => candidate == envPath || candidate == baseAdb);

        Assert.Equal(Path.GetFullPath(envPath), found);
    }

    [Fact]
    public void Locate_returns_null_when_configured_path_missing_without_fallback()
    {
        var missing = Path.Combine("D:", "missing", ExeName);
        var baseAdb = Path.Combine("D:\\app", ExeName);
        var found = ScrcpyLocator.Locate(
            null,
            "D:\\app",
            name => name == ScrcpyLocator.EnvironmentVariable ? missing : null,
            candidate => candidate == baseAdb);

        Assert.Null(found);
    }

    [Fact]
    public void Locate_checks_app_directory_then_scrcpy_subdirectory()
    {
        var baseDir = "D:\\app";
        var subDirAdb = Path.Combine(baseDir, "scrcpy", ExeName);
        var found = ScrcpyLocator.Locate(
            null,
            baseDir,
            _ => null,
            candidate => candidate == subDirAdb);

        Assert.Equal(Path.GetFullPath(subDirAdb), found);

        var rootAdb = Path.Combine(baseDir, ExeName);
        var foundRoot = ScrcpyLocator.Locate(
            null,
            baseDir,
            _ => null,
            candidate => candidate == rootAdb || candidate == subDirAdb);

        Assert.Equal(Path.GetFullPath(rootAdb), foundRoot);
    }

    [Fact]
    public void Locate_falls_back_to_path()
    {
        var pathDir = Path.Combine("D:", "bin");
        var pathAdb = Path.Combine(pathDir, ExeName);
        var found = ScrcpyLocator.Locate(
            null,
            "D:\\app",
            name => name == "PATH" ? pathDir : null,
            candidate => candidate == pathAdb);

        Assert.Equal(Path.GetFullPath(pathAdb), found);
    }

    [Fact]
    public void Locate_returns_null_when_nothing_found()
    {
        Assert.Null(ScrcpyLocator.Locate(null, "D:\\app", _ => null, _ => false));
    }
}
