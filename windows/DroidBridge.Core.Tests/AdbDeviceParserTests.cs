using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class AdbDeviceParserTests
{
    [Fact]
    public void Parses_standard_mixed_output_and_skips_daemon_banner()
    {
        const string output =
            "* daemon not running; starting now at tcp:5037\n" +
            "* daemon started successfully\n" +
            "List of devices attached\n" +
            "R3CX1234567            device product:a52q model:SM_A526B device:a52q transport_id:1\n" +
            "emulator-5554          device product:sdk_gphone64_x86_64 model:sdk_gphone64_x86_64 device:emu64xa transport_id:2\n" +
            "192.168.1.5:5555       offline transport_id:3\n" +
            "9A221FDH20045          unauthorized usb:1-1 transport_id:4\n" +
            "\n";

        var devices = AdbDeviceParser.ParseDevices(output);

        Assert.Equal(4, devices.Count);

        Assert.Equal("R3CX1234567", devices[0].Serial);
        Assert.Equal(AdbDeviceState.Authorized, devices[0].State);
        Assert.Equal("SM_A526B", devices[0].Model);
        Assert.Equal("SM A526B", devices[0].DisplayModel);
        Assert.Equal("a52q", devices[0].Product);
        Assert.Equal("a52q", devices[0].DeviceName);
        Assert.Equal(1, devices[0].TransportId);
        Assert.True(devices[0].IsAuthorized);

        Assert.Equal("emulator-5554", devices[1].Serial);
        Assert.Equal(AdbDeviceState.Authorized, devices[1].State);
        Assert.Equal("sdk_gphone64_x86_64", devices[1].Model);
        Assert.Equal(2, devices[1].TransportId);

        Assert.Equal("192.168.1.5:5555", devices[2].Serial);
        Assert.Equal(AdbDeviceState.Offline, devices[2].State);
        Assert.Equal("offline", devices[2].RawState);
        Assert.Equal(3, devices[2].TransportId);

        Assert.Equal("9A221FDH20045", devices[3].Serial);
        Assert.Equal(AdbDeviceState.Unauthorized, devices[3].State);
        Assert.Equal("1-1", devices[3].Usb);
        Assert.Equal(4, devices[3].TransportId);
        Assert.False(devices[3].IsAuthorized);
    }

    [Fact]
    public void Parses_no_permissions_line()
    {
        const string output =
            "List of devices attached\n" +
            "????????????           no permissions (user in plugdev group; are your udev rules wrong?); see [http://developer.android.com/tools/device.html]\n";

        var devices = AdbDeviceParser.ParseDevices(output);

        var device = Assert.Single(devices);
        Assert.Equal("????????????", device.Serial);
        Assert.Equal(AdbDeviceState.NoPermissions, device.State);
        Assert.Equal("no permissions", device.RawState);
    }

    [Theory]
    [InlineData("recovery", AdbDeviceState.Recovery)]
    [InlineData("sideload", AdbDeviceState.Sideload)]
    [InlineData("bootloader", AdbDeviceState.Bootloader)]
    [InlineData("authorizing", AdbDeviceState.Authorizing)]
    [InlineData("host", AdbDeviceState.Unknown)]
    public void Maps_remaining_states(string rawState, AdbDeviceState expected)
    {
        var devices = AdbDeviceParser.ParseDevices($"List of devices attached\nSERIAL123\t{rawState}\n");

        var device = Assert.Single(devices);
        Assert.Equal(expected, device.State);
        Assert.Equal(rawState, device.RawState);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("List of devices attached\n")]
    [InlineData("* daemon started successfully\nList of devices attached\n\n")]
    public void Empty_or_header_only_output_returns_no_devices(string? output)
    {
        Assert.Empty(AdbDeviceParser.ParseDevices(output));
    }

    [Fact]
    public void Handles_crlf_line_endings()
    {
        const string output = "List of devices attached\r\nR3CX1234567\tdevice model:Pixel_9_Pro_XL transport_id:7\r\n";

        var device = Assert.Single(AdbDeviceParser.ParseDevices(output));
        Assert.Equal("R3CX1234567", device.Serial);
        Assert.Equal(AdbDeviceState.Authorized, device.State);
        Assert.Equal("Pixel 9 Pro XL", device.DisplayModel);
        Assert.Equal(7, device.TransportId);
    }

    [Fact]
    public void Model_falls_back_to_serial_when_missing()
    {
        var device = Assert.Single(AdbDeviceParser.ParseDevices("List of devices attached\nabc device\n"));
        Assert.Equal("abc", device.DisplayModel);
    }
}
