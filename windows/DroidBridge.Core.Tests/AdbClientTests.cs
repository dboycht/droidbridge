using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class AdbClientTests
{
    private sealed class FakeAdbClient(AdbCommandResult result) : AdbClient("fake-adb")
    {
        public IReadOnlyList<string>? LastArguments { get; private set; }

        public override Task<AdbCommandResult> ExecuteAsync(
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            LastArguments = arguments;
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task List_devices_runs_devices_dash_l_and_parses_output()
    {
        var client = new FakeAdbClient(new AdbCommandResult(
            0,
            "List of devices attached\nR3CX1234567 device product:a52q model:SM_A526B transport_id:1\n",
            string.Empty,
            false));

        var devices = await client.ListDevicesAsync();

        Assert.Equal(["devices", "-l"], client.LastArguments);
        var device = Assert.Single(devices);
        Assert.Equal("R3CX1234567", device.Serial);
        Assert.Equal(AdbDeviceState.Authorized, device.State);
    }

    [Fact]
    public async Task List_devices_throws_with_stderr_on_failure()
    {
        var client = new FakeAdbClient(new AdbCommandResult(1, string.Empty, "error: cannot connect to daemon", false));

        var ex = await Assert.ThrowsAsync<AdbException>(() => client.ListDevicesAsync());
        Assert.Contains("cannot connect to daemon", ex.Message);
    }

    [Fact]
    public async Task List_devices_exit_five_without_output_suggests_normal_launch()
    {
        var client = new FakeAdbClient(new AdbCommandResult(5, string.Empty, string.Empty, false));
        var ex = await Assert.ThrowsAsync<AdbException>(() => client.ListDevicesAsync());
        Assert.Contains("退出码 5", ex.Message);
        Assert.Contains("资源管理器", ex.Message);
    }

    [Fact]
    public async Task List_devices_throws_on_timeout()
    {
        var client = new FakeAdbClient(new AdbCommandResult(-1, string.Empty, string.Empty, true));

        var ex = await Assert.ThrowsAsync<AdbException>(() => client.ListDevicesAsync());
        Assert.Contains("超时", ex.Message);
    }

    [Fact]
    public async Task Get_version_parses_version_number()
    {
        var client = new FakeAdbClient(new AdbCommandResult(
            0,
            "Android Debug Bridge version 1.0.41\nVersion 36.0.0-13206524\nInstalled as D:\\Android\\platform-tools\\adb.exe\n",
            string.Empty,
            false));

        var version = await client.GetVersionAsync();

        Assert.Equal(["version"], client.LastArguments);
        Assert.Equal("1.0.41", version.Number);
    }

    [Theory]
    [InlineData("Android Debug Bridge version 1.0.41", "1.0.41")]
    [InlineData("Android Debug Bridge version 1.0.39\nVersion 28.0.2", "1.0.39")]
    [InlineData("", "")]
    [InlineData("unrelated output", "")]
    public void Parse_version_number(string output, string expected)
    {
        Assert.Equal(expected, AdbClient.ParseVersionNumber(output));
    }
}
