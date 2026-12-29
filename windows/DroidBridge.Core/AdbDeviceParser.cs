namespace DroidBridge.Core;

/// <summary>解析 `adb devices -l` 的文本输出。</summary>
public static class AdbDeviceParser
{
    private static readonly char[] Whitespace = [' ', '\t', '\r', '\n'];

    public static IReadOnlyList<AdbDevice> ParseDevices(string? output)
    {
        var devices = new List<AdbDevice>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return devices;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            // 守护进程启动提示：* daemon not running; starting now at tcp:5037
            if (line.StartsWith('*'))
            {
                continue;
            }

            if (line.StartsWith("List of devices attached", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.StartsWith("adb server", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var device = ParseLine(line);
            if (device is not null)
            {
                devices.Add(device);
            }
        }

        return devices;
    }

    private static AdbDevice? ParseLine(string line)
    {
        var split = line.IndexOfAny(Whitespace);
        if (split <= 0)
        {
            return null;
        }

        var serial = line[..split];
        var rest = line[split..].TrimStart();
        if (rest.Length == 0)
        {
            return null;
        }

        string rawState;
        string[] attributes;

        if (rest.StartsWith("no permissions", StringComparison.OrdinalIgnoreCase))
        {
            rawState = "no permissions";
            attributes = rest.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        }
        else
        {
            var tokens = rest.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return null;
            }

            rawState = tokens[0];
            attributes = tokens.Skip(1).ToArray();
        }

        string? model = null;
        string? product = null;
        string? deviceName = null;
        int? transportId = null;
        string? usb = null;

        foreach (var attribute in attributes)
        {
            var colon = attribute.IndexOf(':');
            if (colon <= 0 || colon == attribute.Length - 1)
            {
                continue;
            }

            var key = attribute[..colon].ToLowerInvariant();
            var value = attribute[(colon + 1)..];

            switch (key)
            {
                case "model":
                    model = value;
                    break;
                case "product":
                    product = value;
                    break;
                case "device":
                    deviceName = value;
                    break;
                case "transport_id":
                    if (int.TryParse(value, out var id))
                    {
                        transportId = id;
                    }
                    break;
                case "usb":
                    usb = value;
                    break;
            }
        }

        return new AdbDevice(
            serial,
            MapState(rawState),
            rawState,
            model,
            product,
            deviceName,
            transportId,
            usb);
    }

    private static AdbDeviceState MapState(string rawState) => rawState.ToLowerInvariant() switch
    {
        "device" => AdbDeviceState.Authorized,
        "unauthorized" => AdbDeviceState.Unauthorized,
        "offline" => AdbDeviceState.Offline,
        "authorizing" => AdbDeviceState.Authorizing,
        "no permissions" => AdbDeviceState.NoPermissions,
        "recovery" => AdbDeviceState.Recovery,
        "sideload" => AdbDeviceState.Sideload,
        "bootloader" => AdbDeviceState.Bootloader,
        _ => AdbDeviceState.Unknown,
    };
}
