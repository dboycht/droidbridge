using System.Windows;
using System.Windows.Media;
using DroidBridge.Core;

namespace DroidBridge.App;

public sealed class DeviceItem
{
    public required string Serial { get; init; }
    public required string Title { get; init; }
    public string SelectionTitle => Title == Serial || Serial.Length < 4
        ? Title
        : $"{Title} · …{Serial[^4..]}";
    public required string DetailLine { get; init; }
    public required string StateText { get; init; }
    public required string Hint { get; init; }
    public required Brush BadgeBackground { get; init; }
    public required Brush BadgeForeground { get; init; }
    public required Brush HintBrush { get; init; }
    public required Brush StatusBrush { get; init; }
    public bool IsAuthorized { get; init; }

    public Visibility HintVisibility => string.IsNullOrEmpty(Hint) ? Visibility.Collapsed : Visibility.Visible;

    public static DeviceItem FromDevice(AdbDevice device)
    {
        var title = string.IsNullOrWhiteSpace(device.Model) ? device.Serial : device.DisplayModel;

        var parts = new List<string>();
        if (!string.Equals(title, device.Serial, StringComparison.Ordinal))
        {
            parts.Add(device.Serial);
        }

        if (!string.IsNullOrWhiteSpace(device.Usb))
        {
            parts.Add($"USB {device.Usb}");
        }

        if (device.TransportId is int transportId)
        {
            parts.Add($"transport {transportId}");
        }

        if (!string.IsNullOrWhiteSpace(device.Product))
        {
            parts.Add($"product {device.Product}");
        }

        var (stateText, hint, badgeBackground, badgeForeground, statusBrush, hintBrush) = device.State switch
        {
            AdbDeviceState.Authorized => (
                "已授权",
                string.Empty,
                "#DCFCE7",
                "#15803D",
                "#22C55E",
                "#15803D"),
            AdbDeviceState.Unauthorized => (
                "未授权",
                "请在手机上确认「允许 USB 调试」，勾选「始终允许使用这台计算机进行调试」。",
                "#FEF3C7",
                "#B45309",
                "#F59E0B",
                "#B45309"),
            AdbDeviceState.Offline => (
                "离线",
                "设备当前离线，请重新插拔 USB 数据线或重新开关 USB 调试。",
                "#F1F5F9",
                "#475569",
                "#94A3B8",
                "#475569"),
            AdbDeviceState.Authorizing => (
                "授权中",
                "正在等待手机端确认调试授权。",
                "#FEF3C7",
                "#B45309",
                "#F59E0B",
                "#B45309"),
            AdbDeviceState.NoPermissions => (
                "无权限",
                "系统未授予访问该 USB 设备的权限，请检查驱动或设备访问规则。",
                "#FEE2E2",
                "#B91C1C",
                "#EF4444",
                "#B91C1C"),
            AdbDeviceState.Recovery or AdbDeviceState.Sideload or AdbDeviceState.Bootloader => (
                "特殊模式",
                $"设备处于 {device.RawState} 模式，不是正常系统状态。",
                "#EDE9FE",
                "#6D28D9",
                "#8B5CF6",
                "#6D28D9"),
            _ => (
                string.IsNullOrWhiteSpace(device.RawState) ? "未知" : device.RawState,
                $"未识别的 adb 设备状态：{device.RawState}",
                "#F1F5F9",
                "#475569",
                "#94A3B8",
                "#475569"),
        };

        return new DeviceItem
        {
            Serial = device.Serial,
            Title = title,
            DetailLine = string.Join(" · ", parts),
            StateText = stateText,
            Hint = hint,
            BadgeBackground = HexBrush(badgeBackground),
            BadgeForeground = HexBrush(badgeForeground),
            HintBrush = HexBrush(hintBrush),
            StatusBrush = HexBrush(statusBrush),
            IsAuthorized = device.IsAuthorized,
        };
    }

    private static Brush HexBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
